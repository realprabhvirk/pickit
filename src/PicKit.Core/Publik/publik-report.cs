using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PicKit.Core.Imaging;
using SkiaSharp;

namespace PicKit.Core.Publik;

// The bug button's request, as described in https://publikhq.com/skills/bug-button.md. publik has
// no C# version. The file name, the slug, the address and the title are what its scan looks for.

/// <summary>Builds a bug report out of what the person can see on the report page, and sends it.</summary>
public static partial class BugReport
{
    public const string Title = "Report a Bug";
    public const int MinLength = 10;
    public const int MaxLength = 4000;
    public const int MaxScreenshots = 3;

    internal const string APP_SLUG = "pickit";

    private const string Address = "/api/report";
    private const string Unavailable = "publik could not take the report. Try again in a few minutes.";
    private const int MaxDetailsLength = 950;
    private const int MaxNoteLength = 160;
    private const int MaxPages = 8;
    private const int MaxMessages = 5;
    private const int LongestSide = 1600;

    /// <summary>publik takes 4 MB in all, so three of these always fit.</summary>
    private const int MaxScreenshotBytes = 1_200_000;

    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(60);
    private static readonly int[] Qualities = [80, 60, 40, 20];
    private static readonly object Gate = new();
    private static readonly List<string> Pages = [];
    private static readonly List<string> Messages = [];

    /// <summary>Notes where the person went. Only ever a fixed name, never one of theirs.</summary>
    public static void NotePage(string name) => Note(Pages, name, MaxPages);

    /// <summary>Notes the heading of an error that was shown. The detail under it stays on this PC.</summary>
    public static void NoteMessage(string heading) => Note(Messages, Clean(heading), MaxMessages);

    /// <summary>Everything that goes with the report. The page shows it word for word.</summary>
    public static string Details(int width, int height)
    {
        var text = new StringBuilder($"PicKit {PublikClient.AppVersion} on {Computer()}, {width} x {height}");
        lock (Gate)
        {
            if (Pages.Count > 0)
            {
                text.Append("\nPages: ").AppendJoin(" > ", Pages);
            }

            if (Messages.Count > 0)
            {
                text.Append("\nMessages: ").AppendJoin(" | ", Messages);
            }
        }

        return Cut(text.ToString(), MaxDetailsLength);
    }

    /// <summary>A smaller JPEG of a picture, with no name, location or camera details in it.</summary>
    public static byte[] Shrink(string path)
    {
        using var image = ImageDecoder.Decode(path);
        var pixels = image.Pixels;
        var scale = Math.Min(1, (double)LongestSide / Math.Max(pixels.Width, pixels.Height));
        using var small = ImageOps.Resize(
            pixels,
            Math.Max(1, (int)Math.Round(pixels.Width * scale)),
            Math.Max(1, (int)Math.Round(pixels.Height * scale)));

        byte[] data = [];
        foreach (var quality in Qualities)
        {
            data = ImageEncoder.Encode(small, new EncodeOptions(ImageFormat.Jpeg, quality, SKColors.White));
            if (data.Length <= MaxScreenshotBytes)
            {
                break;
            }
        }

        return data;
    }

    /// <summary>Sends the report. Returns null once it's in, or a sentence about what went wrong.</summary>
    public static async Task<string?> SendAsync(PublikClient publik, string text, string details, string email, IReadOnlyList<byte[]> screenshots)
    {
        try
        {
            var (status, answer) = await PostAsync(publik, publik.Key, text, details, email, screenshots).ConfigureAwait(false);
            if (status == System.Net.HttpStatusCode.Unauthorized && publik.Key is not null)
            {
                // An old key must never stop a report.
                (_, answer) = await PostAsync(publik, null, text, details, email, screenshots).ConfigureAwait(false);
            }

            if (answer["ok"] is JsonValue ok && ok.TryGetValue(out bool sent) && sent)
            {
                return null;
            }

            // A short code such as invalid_app means nothing to the person reading it.
            return PublikFolder.Text(answer["error"]) is { } error && error.Contains(' ') ? error : Unavailable;
        }
        catch (PublikException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Takes out keys, folders, file names and addresses, in case a message ever has one.</summary>
    internal static string Clean(string text)
    {
        text = Secrets().Replace(text, "[key]");
        text = Paths().Replace(text, "[path]");
        text = Emails().Replace(text, "[mail]");
        text = Quoted().Replace(text, "[name]");
        return FileName().Replace(text, "[file]");
    }

    internal static void ClearNotes()
    {
        lock (Gate)
        {
            Pages.Clear();
            Messages.Clear();
        }
    }

    private static Task<(System.Net.HttpStatusCode Status, JsonObject Answer)> PostAsync(
        PublikClient publik, string? key, string text, string details, string email, IReadOnlyList<byte[]> screenshots)
    {
        var boundary = $"publik-{Guid.NewGuid():N}";
        var form = new MultipartFormDataContent(boundary);

        // The quotes .NET puts around the boundary are valid, but not every server expects them.
        form.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");

        void Add(string name, string value)
        {
            var content = new StringContent(value, Encoding.UTF8);
            content.Headers.ContentType = null;
            form.Add(content, $"\"{name}\"");
        }

        Add("appSlug", APP_SLUG);
        Add("surface", "in_app");
        Add("appVersion", PublikClient.AppVersion);
        Add("platform", "windows");
        Add("description", $"{text.Trim()}\n\n{details}");
        if (email.Trim() is { Length: > 0 } address)
        {
            Add("email", address);
        }

        for (var i = 0; i < screenshots.Count; i++)
        {
            var picture = new ByteArrayContent(screenshots[i]);
            picture.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(picture, "\"screenshots\"", $"\"screenshot-{i + 1}.jpg\"");
        }

        return SendFormAsync(new Uri(publik.Origin, Address), form, key);
    }

    private static async Task<(System.Net.HttpStatusCode Status, JsonObject Answer)> SendFormAsync(Uri address, HttpContent form, string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = form };
        return await PublikClient.SendAsync(request, key, SendTimeout).ConfigureAwait(false);
    }

    private static void Note(List<string> notes, string text, int most)
    {
        text = Cut(text.ReplaceLineEndings(" ").Trim(), MaxNoteLength);
        lock (Gate)
        {
            if (text.Length == 0 || (notes.Count > 0 && notes[^1] == text))
            {
                return;
            }

            notes.Add(text);
            if (notes.Count > most)
            {
                notes.RemoveAt(0);
            }
        }
    }

    private static string Cut(string text, int most) => text.Length <= most ? text : text[..most];

    private static string Computer()
    {
        var system = $"Windows {Environment.OSVersion.Version.ToString(3)}";
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return bios?.GetValue("SystemProductName") is string { Length: > 0 } model ? $"{system}, {Cut(model.Trim(), 80)}" : system;
    }

    [GeneratedRegex(@"\b(?:pk_|pat_|pbt_|sk-)\S+|\bBearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Secrets();

    /// <summary>A folder can have spaces in its name, so a path runs to the end of the line or a quote.</summary>
    [GeneratedRegex(@"(?:\b[a-z]:[\\/]|\\\\|file:)[^""'<>|\r\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex Paths();

    [GeneratedRegex(@"[^\s@]+@[^\s@]+\.[a-z]+", RegexOptions.IgnoreCase)]
    private static partial Regex Emails();

    [GeneratedRegex("\"[^\"]*\"|“[^”]*”")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\S+\.(?:png|jpe?g|webp|gif|bmp|ico|tiff?|heic|heif|avif|svg|pdf|txt|json|exe|dll)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FileName();
}
