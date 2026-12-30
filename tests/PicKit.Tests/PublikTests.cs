using System.IO;

using System.Text.Json.Nodes;
using PicKit.Core.Imaging;
using PicKit.Core.Publik;

namespace PicKit.Tests;

public class PublikGateTests
{
    [Fact]
    public async Task A_new_PC_has_to_sign_in_before_the_app_opens()
    {
        using var publik = new FakePublik();
        var ui = new ScriptedGate { OnSignIn = () => publik.IsClaimed = true };

        Assert.False(publik.Files.HasSignedIn);
        Assert.True(await publik.CreateClient().EnsureSignedInAsync(ui));

        Assert.Equal([GateQuestion.SignIn], ui.Questions);
        Assert.Equal(new Uri(publik.Origin, "/embed/claim/abc"), Assert.Single(ui.Pages));
        Assert.True(publik.Files.HasSignedIn);
    }

    [Fact]
    public async Task Leaving_the_sign_in_page_does_not_get_past_the_gate()
    {
        using var publik = new FakePublik();
        var ui = new ScriptedGate { Presses = 2 };

        Assert.False(await publik.CreateClient().EnsureSignedInAsync(ui));

        Assert.Equal(3, ui.Questions.Count);
        Assert.Equal(2, ui.Pages.Count);
        Assert.False(publik.Files.HasSignedIn);
    }

    [Fact]
    public async Task Someone_already_signed_in_is_asked_nothing()
    {
        using var publik = new FakePublik { IsClaimed = true };
        publik.SaveCredential();
        var ui = new ScriptedGate();

        Assert.True(await publik.CreateClient().EnsureSignedInAsync(ui));

        Assert.Empty(ui.Questions);
        Assert.Empty(publik.To("/api/v1/installs"));
        Assert.Equal("Bearer pk_saved", publik.To("/api/v1/wallet")[0].Authorization);
    }

    [Fact]
    public async Task Without_a_connection_it_offers_to_try_again()
    {
        string folder;
        Uri origin;
        using (var publik = new FakePublik())
        {
            folder = publik.Folder;
            origin = publik.Origin;
        }

        var ui = new ScriptedGate { Presses = 1 };
        Assert.False(await new PublikClient(origin, new PublikFolder(folder), FakePublik.Token).EnsureSignedInAsync(ui));

        Assert.Equal([GateQuestion.Unreachable, GateQuestion.Unreachable], ui.Questions);
        Assert.Equal("publik is not reachable. Check your connection.", ui.Messages[0]);
    }

    [Fact]
    public async Task A_revoked_key_is_replaced_once_and_not_for_ever()
    {
        using var publik = new FakePublik();
        publik.SaveCredential();
        publik.Answers["/api/v1/wallet"] = _ => (401, """{"error":{"message":"This key was revoked."}}""");
        var ui = new ScriptedGate();

        Assert.False(await publik.CreateClient().EnsureSignedInAsync(ui));

        Assert.Single(publik.To("/api/v1/installs"));
        Assert.Equal(["This key was revoked."], ui.Messages);
    }

    [Theory]
    [InlineData("https://evil.example/embed/claim/abc")]
    [InlineData("file:///C:/Windows/embed/claim")]
    public async Task Only_a_page_of_publiks_own_is_ever_opened(string address)
    {
        using var publik = new FakePublik();
        publik.Answers["/api/v1/wallet"] = _ => (200, $$"""{"claim_state":"anonymous","embed_url":"{{address}}"}""");
        var ui = new ScriptedGate { Presses = 1 };

        Assert.False(await publik.CreateClient().EnsureSignedInAsync(ui));

        Assert.Empty(ui.Pages);
    }

    [Fact]
    public async Task Setting_up_sends_what_publik_needs_and_not_the_name_of_the_PC()
    {
        using var publik = new FakePublik { IsClaimed = true };

        Assert.True(await publik.CreateClient().EnsureSignedInAsync(new ScriptedGate()));

        var sent = Assert.Single(publik.To("/api/v1/installs"));
        Assert.Equal(FakePublik.Token, (string?)sent.Json["app_token"]);
        Assert.Equal("pickit", (string?)sent.Json["app_slug"]);
        Assert.Equal(PublikClient.AppVersion, (string?)sent.Json["app_version"]);
        Assert.Equal(string.Empty, (string?)sent.Json["device_name"]);
        Assert.DoesNotContain(Environment.MachineName, sent.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_build_without_a_token_says_so()
    {
        using var publik = new FakePublik();
        var ui = new ScriptedGate();

        Assert.False(await publik.CreateClient(token: "").EnsureSignedInAsync(ui));

        Assert.StartsWith("This build has no publik app token.", Assert.Single(ui.Messages));
        Assert.Empty(publik.Requests);
    }

    [Fact]
    public async Task The_self_test_passes_only_after_a_real_answer()
    {
        using var publik = new FakePublik();
        Assert.Equal($"publik self-test: ok pickit {PublikClient.AppVersion}", await publik.CreateClient().SelfTestAsync());

        publik.Answers["/api/v1/wallet"] = _ => (500, "not json");
        Assert.Equal("publik self-test: failed: GET /wallet answered 500", await publik.CreateClient().SelfTestAsync());
    }

    [Fact]
    public void The_done_page_only_counts_on_publik()
    {
        var client = new PublikClient(new Uri("https://publikhq.com"), new PublikFolder("unused"), FakePublik.Token);

        Assert.True(client.IsSignInDone(new Uri("https://publikhq.com/embed/done?x=1")));
        Assert.False(client.IsSignInDone(new Uri("https://publikhq.com/embed/claim/done")));
        Assert.False(client.IsSignInDone(new Uri("https://publikhq.com.example/embed/done")));
        Assert.False(client.IsSignInDone(new Uri("http://publikhq.com/embed/done")));
    }

    private sealed class ScriptedGate : IPublikGateUi
    {
        public int Presses { get; set; } = int.MaxValue;

        public Action? OnSignIn { get; init; }

        public List<GateQuestion> Questions { get; } = [];

        public List<string> Messages { get; } = [];

        public List<Uri> Pages { get; } = [];

        public void ShowChecking()
        {
        }

        public Task<bool> AskAsync(GateQuestion question, string message)
        {
            Questions.Add(question);
            Messages.Add(message);
            var pressed = OnSignIn is not null || (Presses != int.MaxValue && Questions.Count <= Presses);
            return Task.FromResult(pressed);
        }

        public Task SignInAsync(Uri page)
        {
            Pages.Add(page);
            OnSignIn?.Invoke();
            return Task.CompletedTask;
        }
    }
}

public class UsageCountTests
{
    [Fact]
    public async Task A_count_carries_only_the_fields_publik_lists()
    {
        using var publik = new FakePublik();
        publik.SaveCredential();

        await publik.CreateClient().CountAsync("app_opened");
        await publik.CreateClient().CountAsync("active_session");

        var sent = publik.To("/api/v1/telemetry");
        Assert.Equal(2, sent.Count);
        Assert.Equal(
            ["app", "app_version", "arch", "event", "install_id", "os", "v"],
            sent[0].Json.Select(field => field.Key).Order());
        Assert.Equal("pickit", (string?)sent[0].Json["app"]);
        Assert.Equal("app_opened", (string?)sent[0].Json["event"]);
        Assert.Equal("Bearer pk_saved", sent[0].Authorization);

        // The ID is random, and the same each time.
        Assert.Equal((string?)sent[0].Json["install_id"], (string?)sent[1].Json["install_id"]);
        Assert.Equal(4, Guid.Parse((string)sent[0].Json["install_id"]!).Version);
    }

    [Fact]
    public async Task Turned_off_it_sends_nothing_and_makes_no_ID()
    {
        using var publik = new FakePublik();
        publik.SaveCredential();
        var files = publik.Files;
        Assert.True(files.CountsUsage);

        files.CountsUsage = false;
        await publik.CreateClient().CountAsync("app_opened");

        Assert.False(publik.Files.CountsUsage);
        Assert.Empty(publik.Requests);
        Assert.False(File.Exists(Path.Combine(publik.Folder, "telemetry.json")));
    }

    [Fact]
    public void Turning_it_off_keeps_what_other_publik_apps_saved()
    {
        using var publik = new FakePublik();
        Directory.CreateDirectory(publik.Folder);
        var path = Path.Combine(publik.Folder, "consent.json");
        File.WriteAllText(path, """{"other":"kept","usage":true}""");

        publik.Files.CountsUsage = false;

        var saved = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("kept", (string?)saved["other"]);
        Assert.False((bool)saved["usage"]!);
    }

    [Fact]
    public async Task A_count_that_cannot_be_sent_is_ignored()
    {
        PublikClient client;
        using (var publik = new FakePublik())
        {
            client = publik.CreateClient();
        }

        await client.CountAsync("app_opened");
    }
}

public class BugReportTests
{
    private const string Text = "The crop tool jumped to the corner.";

    [Fact]
    public void The_slug_is_the_same_everywhere() =>
        Assert.Equal(PublikClient.APP_SLUG, BugReport.APP_SLUG);

    [Fact]
    public async Task A_report_sends_exactly_what_the_page_showed()
    {
        using var publik = new FakePublik();
        publik.SaveCredential();

        Assert.Null(await BugReport.SendAsync(publik.CreateClient(), Text, "PicKit on Windows", "a@b.example", [[1, 2, 3]]));

        var sent = Assert.Single(publik.To("/api/report"));
        Assert.Equal("Bearer pk_saved", sent.Authorization);
        Assert.StartsWith("multipart/form-data; boundary=publik-", sent.ContentType);
        Assert.Equal("pickit", Field(sent, "appSlug"));
        Assert.Equal("in_app", Field(sent, "surface"));
        Assert.Equal("windows", Field(sent, "platform"));
        Assert.Equal(PublikClient.AppVersion, Field(sent, "appVersion"));
        Assert.Equal($"{Text}\n\nPicKit on Windows", Field(sent, "description"));
        Assert.Equal("a@b.example", Field(sent, "email"));
        Assert.Contains("name=\"screenshots\"; filename=\"screenshot-1.jpg\"", sent.Text);
    }

    [Fact]
    public async Task An_old_key_does_not_stop_a_report()
    {
        using var publik = new FakePublik();
        publik.SaveCredential();
        publik.Answers["/api/report"] = request => request.Authorization is null ? (200, """{"ok":true}""") : (401, """{"ok":false}""");

        Assert.Null(await BugReport.SendAsync(publik.CreateClient(), Text, "", "", []));
        Assert.Equal(2, publik.To("/api/report").Count);
    }

    [Theory]
    [InlineData("""{"ok":false,"error":"Too many reports. Try again in an hour."}""", "Too many reports. Try again in an hour.")]
    [InlineData("""{"ok":false,"error":"invalid_app"}""", "publik could not take the report. Try again in a few minutes.")]
    [InlineData("<html>", "publik could not take the report. Try again in a few minutes.")]
    public async Task A_failure_is_one_plain_sentence(string answer, string expected)
    {
        using var publik = new FakePublik();
        publik.Answers["/api/report"] = _ => (429, answer);

        Assert.Equal(expected, await BugReport.SendAsync(publik.CreateClient(), Text, "", "", []));
    }

    [Theory]
    [InlineData(@"Could not open C:\Users\Anna Smith\cat photo.png", "Could not open [path]")]
    [InlineData(@"\\server\share\x failed", "[path]")]
    [InlineData("holiday.jpg is damaged", "[file] is damaged")]
    [InlineData("Failed for \"My cat\"", "Failed for [name]")]
    [InlineData("Key pk_live_abc123 refused", "Key [key] refused")]
    [InlineData("Write to anna@mail.example now", "Write to [mail] now")]
    [InlineData("Couldn't copy", "Couldn't copy")]
    public void Messages_lose_anything_personal(string text, string expected) =>
        Assert.Equal(expected, BugReport.Clean(text));

    [Fact]
    public void Details_hold_the_last_pages_and_messages()
    {
        BugReport.ClearNotes();
        for (var i = 0; i < 12; i++)
        {
            BugReport.NotePage($"Page{i}");
        }

        BugReport.NoteMessage("Couldn't copy");
        BugReport.NoteMessage("Couldn't copy");
        var details = BugReport.Details(1180, 760).Split('\n');
        BugReport.ClearNotes();

        Assert.StartsWith($"PicKit {PublikClient.AppVersion} on Windows ", details[0]);
        Assert.EndsWith("1180 x 760", details[0]);
        Assert.Equal("Pages: Page4 > Page5 > Page6 > Page7 > Page8 > Page9 > Page10 > Page11", details[1]);
        Assert.Equal("Messages: Couldn't copy", details[2]);
    }

    [Fact]
    public void Screenshots_are_made_smaller_and_lose_their_details()
    {
        var folder = TestImages.TempFolder();
        var path = Path.Combine(folder, "big.png");
        using (var big = ImageBuffer.Create(3200, 1000))
        {
            File.WriteAllBytes(path, ImageEncoder.Encode(big, new EncodeOptions(ImageFormat.Png)));
        }

        var data = BugReport.Shrink(path);

        using var small = ImageDecoder.Decode(data);
        Assert.Equal(ImageFormat.Jpeg, small.Format);
        Assert.Equal((1600, 500), (small.Pixels.Width, small.Pixels.Height));
    }

    [Fact]
    public void The_token_is_built_in_as_publik_expects_it()
    {
        using var stream = typeof(PublikClient).Assembly.GetManifestResourceStream("PicKit.Core.publik-app-token.txt");
        Assert.NotNull(stream);
        Assert.True(new StreamReader(stream).ReadToEnd().StartsWith("pat_", StringComparison.Ordinal), "The built-in token isn't an app token.");
    }

    private static string Field(FakePublik.Request sent, string name)
    {
        var start = $"name=\"{name}\"\r\n\r\n";
        var from = sent.Text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"{name} is missing");
        from += start.Length;
        return sent.Text[from..sent.Text.IndexOf("\r\n--publik-", from, StringComparison.Ordinal)];
    }
}
