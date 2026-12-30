using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicKit.Core.Diagnostics;
using PicKit.Core.Files;
using static PicKit.Core.Publik.PublikFolder;

namespace PicKit.Core.Publik;

// Sign in with publik, and usage counting. publik has no C# module, so this is a port of its Rust
// one, https://publikhq.com/sdk/publik.rs.md, without the parts that are only for apps that use AI.
// publik's scan reads this one file, so the slug, the endpoints and the event names stay in it.

/// <summary>publik couldn't be reached or refused, with a message that can be shown.</summary>
public sealed class PublikException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>What the sign-in gate is asking for.</summary>
public enum GateQuestion
{
    SignIn,
    Unreachable,
}

/// <summary>The window the gate is shown in. Kept apart so the gate can be tested without one.</summary>
public interface IPublikGateUi
{
    void ShowChecking();

    /// <summary>Returns true once the button is pressed, or false if the window was closed.</summary>
    Task<bool> AskAsync(GateQuestion question, string message);

    /// <summary>Shows publik's sign-in page inside the app, until it finishes or is left.</summary>
    Task SignInAsync(Uri page);
}

/// <summary>
/// The files every publik app on this PC shares, and the one that holds PicKit's own key. The
/// background helper uses this too, so nothing here may load the networking library.
/// </summary>
public sealed class PublikFolder(string root)
{
    private const string InstallId = "install_id";
    private const string SignedIn = "signed_in";

    /// <summary>Tests point this at a scratch folder, so they never touch the user's own sign-in.</summary>
    public static string DefaultRoot { get; internal set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "publik");

    public static PublikFolder Default => new(DefaultRoot);

    public string CredentialPath => Path.Combine(root, "apps", $"{PublikClient.APP_SLUG}.json");

    private string ConsentPath => Path.Combine(root, "consent.json");

    private string TelemetryPath => Path.Combine(root, "telemetry.json");

    /// <summary>
    /// Whether someone has signed in here before. It's only a note on this PC, so the background
    /// helper can ask without a network request. The app itself always checks with publik.
    /// </summary>
    public bool HasSignedIn => ReadCredential()?[SignedIn] is JsonValue value && value.TryGetValue(out bool signedIn) && signedIn;

    /// <summary>On unless it was turned off here, in another publik app, or for this PC.</summary>
    public bool CountsUsage
    {
        get => !IsOptedOutByEnvironment() && ConsentToUsage();
        set
        {
            var consent = Read(ConsentPath) ?? [];
            consent["usage"] = value;
            Write(ConsentPath, consent);
        }
    }

    internal JsonObject? ReadCredential() =>
        Read(CredentialPath) is { } credential && Text(credential["key"])?.StartsWith("pk_", StringComparison.Ordinal) == true
            ? credential
            : null;

    internal void WriteCredential(JsonObject credential) => Write(CredentialPath, credential);

    internal void MarkSignedIn()
    {
        if (HasSignedIn || ReadCredential() is not { } credential)
        {
            return;
        }

        try
        {
            credential[SignedIn] = true;
            WriteCredential(credential);
        }
        catch (PublikException ex)
        {
            // publik knows, which is what counts. The helper just asks again next time.
            Log.Warn("Could not note the publik sign-in", ex);
        }
    }

    internal void ForgetCredential() => SafeFile.TryDelete(CredentialPath);

    /// <summary>One random ID per Windows account, shared by every publik app.</summary>
    internal string UsageId()
    {
        if (SavedUsageId() is { } saved)
        {
            return saved;
        }

        var fresh = Guid.NewGuid().ToString();
        try
        {
            Directory.CreateDirectory(root);
            using var file = new FileStream(TelemetryPath, FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(file, new JsonObject
            {
                [InstallId] = fresh,
                ["created_at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            });
            return fresh;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another publik app may have saved one first. If not, this ID lasts for this run only.
            return SavedUsageId() ?? fresh;
        }
    }

    internal static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && text.Length > 0 ? text : null;

    private static bool IsOptedOutByEnvironment()
    {
        static string Variable(string name) => (Environment.GetEnvironmentVariable(name) ?? string.Empty).Trim().ToLowerInvariant();
        return Variable("DO_NOT_TRACK") is not ("" or "0" or "false") || Variable("PUBLIK_TELEMETRY") is "0" or "false" or "off";
    }

    private static JsonObject? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"Could not read {Path.GetFileName(path)} for publik", ex);
            return null;
        }
    }

    private static void Write(string path, JsonObject content)
    {
        try
        {
            SafeFile.WriteAllText(path, content.ToJsonString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PublikException("PicKit couldn't save your publik sign-in on this PC. Check there's space, then try again.", ex);
        }
    }

    private bool ConsentToUsage() =>
        Read(ConsentPath)?["usage"] is not JsonValue value || !value.TryGetValue(out bool allowed) || allowed;

    private string? SavedUsageId() =>
        Text(Read(TelemetryPath)?[InstallId]) is { } id && Guid.TryParseExact(id, "D", out var parsed) && parsed.Version == 4
            ? parsed.ToString()
            : null;
}

/// <summary>Talks to publik: this PC's key, the sign-in, and the usage counts.</summary>
public sealed class PublikClient
{
    public const string APP_SLUG = "pickit";

    /// <summary>PicKit calls no AI service, so it never offers a plan or asks for a key.</summary>
    public const bool USES_AI = false;

    public const string UnreachableMessage = "publik is not reachable. Check your connection.";

    private const string TokenResource = "PicKit.Core.publik-app-token.txt";

    private static readonly TimeSpan InstallTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WalletTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CountTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CountInterval = TimeSpan.FromMinutes(30);

    // A redirect is never followed, so the key can't be carried anywhere else.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly string _appToken;
    private int _isCounting;

    public PublikClient(Uri? origin = null, PublikFolder? folder = null, string? appToken = null)
    {
        Origin = origin ?? DefaultOrigin;
        Folder = folder ?? PublikFolder.Default;
        _appToken = (appToken ?? BuiltInToken()).Trim();
    }

    /// <summary>PUBLIK_ORIGIN and the setter are for tests, which must never reach the real publik.</summary>
    public static Uri DefaultOrigin { get; internal set; } = new(Variable("PUBLIK_ORIGIN") ?? "https://publikhq.com");

    public static string AppVersion { get; } = typeof(PublikClient).Assembly.GetName().Version!.ToString(3);

    /// <summary>Set by whoever builds PicKit, to check that a finished build really has the gate.</summary>
    public static bool IsSelfTest => Variable("PUBLIK_SELF_TEST") is not null;

    public Uri Origin { get; }

    public PublikFolder Folder { get; }

    /// <summary>This PC's publik key, if it has one. It's never logged or shown.</summary>
    internal string? Key => Variable("PUBLIK_API_KEY") ?? Text(Folder.ReadCredential()?["key"]);

    /// <summary>Whether a request can say which publik install it came from.</summary>
    public bool HasKey => Key is not null;

    /// <summary>
    /// The gate every start of the app goes through. Returns true once publik says this PC is
    /// signed in, or false if the window was closed. There is no other way past it.
    /// </summary>
    public async Task<bool> EnsureSignedInAsync(IPublikGateUi ui)
    {
        var hasReplacedKey = false;
        while (true)
        {
            ui.ShowChecking();
            Wallet wallet;
            try
            {
                var key = Key ?? await ProvisionAsync();
                wallet = await ReadWalletAsync(key);
            }
            catch (PublikException ex)
            {
                if (!await ui.AskAsync(GateQuestion.Unreachable, ex.Message))
                {
                    return false;
                }

                hasReplacedKey = false;
                continue;
            }

            if (wallet.Status == HttpStatusCode.Unauthorized && !hasReplacedKey && Variable("PUBLIK_API_KEY") is null)
            {
                // The key was revoked, so this PC starts again as a new one. Only once, or a
                // server that refuses every key would be asked for them without end.
                hasReplacedKey = true;
                Folder.ForgetCredential();
                continue;
            }

            if (wallet.IsClaimed)
            {
                Folder.MarkSignedIn();
                StartCounting();
                return true;
            }

            if (!wallet.IsValid || SignInPage(wallet) is not { } page)
            {
                if (!await ui.AskAsync(GateQuestion.Unreachable, wallet.Message ?? UnreachableMessage))
                {
                    return false;
                }

                hasReplacedKey = false;
                continue;
            }

            if (!await ui.AskAsync(GateQuestion.SignIn, "This app uses your publik account. Click Sign in with publik and sign in here. No browser opens."))
            {
                return false;
            }

            await ui.SignInAsync(page);
        }
    }

    /// <summary>The one line publik's setup looks for, after a real answer from publik.</summary>
    public async Task<string> SelfTestAsync()
    {
        try
        {
            var wallet = await ReadWalletAsync(await ProvisionAsync());
            return wallet.IsValid
                ? $"publik self-test: ok {APP_SLUG} {AppVersion}"
                : $"publik self-test: failed: {wallet.Message ?? $"GET /wallet answered {(int)wallet.Status}"}";
        }
        catch (PublikException ex)
        {
            return $"publik self-test: failed: {ex.Message}";
        }
    }

    /// <summary>Whether a page belongs to publik's sign-in, and so may be opened inside the app.</summary>
    public bool IsSignInPage(Uri page) => IsOnPublik(page, "/embed/");

    public bool IsSignInDone(Uri page) => IsOnPublik(page, "/embed/done");

    /// <summary>Sends one event with nothing in it but the app, its version and the kind of PC.</summary>
    internal async Task CountAsync(string name)
    {
        if (!Folder.CountsUsage)
        {
            return;
        }

        try
        {
            var body = new JsonObject
            {
                ["v"] = 1,
                ["app"] = APP_SLUG,
                ["install_id"] = Folder.UsageId(),
                ["event"] = name,
                ["app_version"] = AppVersion,
                ["os"] = "windows",
            };
            AddArchitecture(body);

            var (status, _) = await SendAsync(HttpMethod.Post, "/api/v1/telemetry", Key, body, CountTimeout).ConfigureAwait(false);
            Log.Info($"Usage count {name}: {(int)status}");
        }
        catch (PublikException)
        {
            // A count that can't be sent is dropped. It never matters to the person using PicKit.
        }
    }

    private static string? Variable(string name) =>
        Environment.GetEnvironmentVariable(name) is { } value && value.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    /// <summary>
    /// The app's own token, public by design: all it can do is register an install of PicKit. The
    /// file is at the root of the repository, and is built into this library.
    /// </summary>
    private static string BuiltInToken()
    {
        if (Variable("PUBLIK_APP_TOKEN") is { } token)
        {
            return token;
        }

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(TokenResource);
        return stream is null ? string.Empty : new StreamReader(stream).ReadToEnd();
    }

    private static void AddArchitecture(JsonObject body)
    {
        switch (RuntimeInformation.ProcessArchitecture)
        {
            case Architecture.X64:
                body["arch"] = "x64";
                break;
            case Architecture.Arm64:
                body["arch"] = "arm64";
                break;
        }
    }

    private void StartCounting()
    {
        if (Interlocked.Exchange(ref _isCounting, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await CountAsync("app_opened");
            using var timer = new PeriodicTimer(CountInterval);
            while (await timer.WaitForNextTickAsync())
            {
                await CountAsync("active_session");
            }
        });
    }

    /// <summary>Gets this PC a key of its own, and saves it before anything else uses it.</summary>
    private async Task<string> ProvisionAsync()
    {
        if (!_appToken.StartsWith("pat_", StringComparison.Ordinal))
        {
            throw new PublikException("This build has no publik app token. Ask the developer for a new build.");
        }

        var prior = Folder.ReadCredential() ?? [];
        var installId = Text(prior["install_id"]) ?? Guid.NewGuid().ToString();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var body = new JsonObject
            {
                ["app_token"] = _appToken,
                ["app_slug"] = APP_SLUG,
                ["app_version"] = AppVersion,
                ["os"] = "windows",

                // publik's own modules send the PC's name, which often holds a person's name.
                ["device_name"] = string.Empty,
                ["install_id"] = installId,
                ["disclosure_version"] = 1,
                ["dialects"] = new JsonArray("chat_completions"),
            };
            AddArchitecture(body);

            var (status, answer) = await SendAsync(HttpMethod.Post, "/api/v1/installs", null, body, InstallTimeout);
            var priorKey = Text(prior["key"]);
            var key = Text(answer["key"]) ?? (status == HttpStatusCode.OK ? priorKey : null);
            if (status is HttpStatusCode.OK or HttpStatusCode.Created && key is not null)
            {
                var credential = new JsonObject
                {
                    ["key"] = key,
                    ["base_url"] = Text(answer["base_url"]) ?? new Uri(Origin, "/api/v1").ToString(),
                    ["install_id"] = Text(answer["install_id"]) ?? installId,
                    ["claim_url"] = Text(answer["claim_url"]),
                    ["embed_url"] = Text(answer["embed_url"]),
                };

                if (key == priorKey && Folder.HasSignedIn)
                {
                    credential["signed_in"] = true;
                }

                Folder.WriteCredential(credential);
                return key;
            }

            if (status != HttpStatusCode.OK && Text((answer["error"] as JsonObject)?["type"]) != "install_revoked")
            {
                throw new PublikException(ErrorMessage(answer) ?? $"publik could not set up this computer ({(int)status}).");
            }

            installId = Guid.NewGuid().ToString();
            prior = [];
        }

        throw new PublikException("publik could not set up this computer.");
    }

    private async Task<Wallet> ReadWalletAsync(string key)
    {
        var (status, answer) = await SendAsync(HttpMethod.Get, "/api/v1/wallet", key, null, WalletTimeout);
        var claim = status == HttpStatusCode.OK ? Text(answer["claim_state"]) : null;
        return new Wallet(status, claim, Text(answer["embed_url"]), Text(answer["claim_url"]), ErrorMessage(answer));
    }

    private Uri? SignInPage(Wallet wallet)
    {
        var saved = Folder.ReadCredential();
        var page = wallet.EmbedUrl
            ?? Text(saved?["embed_url"])
            ?? (wallet.ClaimUrl ?? Text(saved?["claim_url"]))?.Replace("/claim/", "/embed/claim/", StringComparison.Ordinal);
        return Uri.TryCreate(page, UriKind.Absolute, out var address) && IsSignInPage(address) ? address : null;
    }

    private bool IsOnPublik(Uri page, string path) =>
        page.IsAbsoluteUri
        && Uri.Compare(page, Origin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0
        && page.AbsolutePath.StartsWith(path, StringComparison.Ordinal);

    private static string? ErrorMessage(JsonObject answer) => Text((answer["error"] as JsonObject)?["message"]);

    private async Task<(HttpStatusCode Status, JsonObject Answer)> SendAsync(HttpMethod method, string path, string? key, JsonObject? body, TimeSpan timeout)
    {
        using var request = new HttpRequestMessage(method, new Uri(Origin, path));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return await SendAsync(request, key, timeout).ConfigureAwait(false);
    }

    /// <summary>Every request PicKit makes to publik goes through here.</summary>
    internal static async Task<(HttpStatusCode Status, JsonObject Answer)> SendAsync(HttpRequestMessage request, string? key, TimeSpan timeout)
    {
        request.Headers.UserAgent.ParseAdd($"PicKit/{AppVersion} (Windows)");
        request.Headers.Authorization = key is null ? null : new AuthenticationHeaderValue("Bearer", key);

        using var limit = new CancellationTokenSource(timeout);
        try
        {
            using var response = await Http.SendAsync(request, limit.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            return (response.StatusCode, Parse(text));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            Log.Warn($"publik did not answer {request.RequestUri?.AbsolutePath}", ex);
            throw new PublikException(UnreachableMessage, ex);
        }
    }

    private static JsonObject Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed record Wallet(HttpStatusCode Status, string? ClaimState, string? EmbedUrl, string? ClaimUrl, string? Message)
    {
        public bool IsValid => ClaimState is not null;

        public bool IsClaimed => ClaimState == "claimed";
    }
}
