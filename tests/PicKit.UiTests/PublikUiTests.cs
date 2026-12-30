using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using Microsoft.Win32;
using PicKit.Core.Publik;
using PicKit.Core.Settings;
using PicKit.Core.Shell;
using PicKit.Services;
using PicKit.Tests;
using PicKit.ViewModels;
using PicKit.Views;

namespace PicKit.UiTests;

/// <summary>The sign-in window, the bug button and its page, always against a fake publik.</summary>
public class PublikUiTests
{
    private const string Text = "The crop tool jumped to the corner.";

    [Theory]
    [InlineData(1000)]
    [InlineData(0)]
    public void The_bug_button_is_at_the_top_right_and_covers_nothing(double width) => UiHarness.Run(async harness =>
    {
        var window = harness.Window;
        window.Width = Math.Max(width, window.MinWidth);
        harness.Pump();
        var root = (FrameworkElement)window.Content;

        var alone = BoundsOf(window.BugButton, root);
        Assert.Equal("Report a Bug", AutomationProperties.GetName(window.BugButton));
        Assert.Equal(16, root.ActualWidth - alone.Right, 1d);
        harness.Screenshot($"bug-button-home-{window.Width}");

        await TestFiles.OpenPhoto(harness, 1600, 1000);
        harness.Pump();

        var button = BoundsOf(window.BugButton, root);
        var others = Descendants<Control>(root).Where(control => control != window.BugButton && control.IsVisible && control is Button or TextBox or RadioButton);
        Assert.True(button.Right <= root.ActualWidth);
        Assert.All(others.Where(control => !window.BugButton.IsAncestorOf(control)), control =>
        {
            var overlap = Rect.Intersect(button, BoundsOf(control, root));
            Assert.True(overlap.IsEmpty || overlap.Width * overlap.Height < 1, $"It covers {AutomationProperties.GetName(control)} by {overlap.Width:0} px");
        });
        harness.Screenshot($"bug-button-editor-{window.Width}");
    });

    [Theory]
    [InlineData(AppAppearance.Light)]
    [InlineData(AppAppearance.Dark)]
    public void A_report_can_be_written_and_sent(AppAppearance appearance) => UiHarness.Run(async harness =>
    {
        AppearanceService.Apply(appearance);
        using var publik = new FakePublik();
        var report = new ReportBugViewModel(harness.Dialogs, publik.CreateClient());
        report.Prepare(1180, 760);
        var window = OffScreen(new ReportBugWindow(report));
        window.Show();
        harness.Pump();
        try
        {
            Assert.False(window.SendButton.IsEnabled);
            window.DescriptionBox.Text = "Too short";
            harness.Pump();
            Assert.False(window.SendButton.IsEnabled);

            window.DescriptionBox.Text = Text;
            harness.Pump();
            Assert.True(window.SendButton.IsEnabled);
            Assert.Contains("1180 x 760", report.Details);
            Capture(window, $"report-{appearance}");

            await report.SendCommand.ExecuteAsync(null);
            harness.Pump();
            Assert.True(report.IsSent);
            Assert.Empty(report.Description);
            Capture(window, $"report-sent-{appearance}");

            // Everything that went was on the page.
            var sent = Assert.Single(publik.To("/api/report"));
            Assert.Contains(Text, sent.Text);
            Assert.Contains(report.Details, sent.Text);
        }
        finally
        {
            window.Close();
            AppearanceService.Apply(AppAppearance.System);
        }
    });

    [Fact]
    public void A_report_that_fails_keeps_its_text_even_when_closed() => UiHarness.Run(async harness =>
    {
        var publik = new FakePublik();
        var report = new ReportBugViewModel(harness.Dialogs, publik.CreateClient());
        publik.Dispose();
        report.Prepare(1180, 760);
        report.Description = Text;

        await report.SendCommand.ExecuteAsync(null);

        Assert.False(report.IsSent);
        Assert.StartsWith("publik is not reachable.", report.ErrorText);

        report.Prepare(1180, 760);
        Assert.Equal(Text, report.Description);
        Assert.Null(report.ErrorText);
    });

    [Fact]
    public void Report_a_bug_from_the_taskbar_asks_the_window_and_opens_nothing_else() => UiHarness.Run(harness =>
    {
        // The window's own answer is a modal page, so a second view model stands in for it here.
        var viewModel = new MainViewModel(harness.Settings, harness.Dialogs, harness.Clipboard, background: null);
        var asked = 0;
        viewModel.ReportRequested += () => asked++;

        viewModel.Handle(new LaunchRequest(ShellAction.ReportBug, []));

        Assert.Equal(1, asked);
        Assert.Empty(viewModel.Tabs);
    });

    [Fact]
    public void Only_a_bug_report_leaves_the_inbox_before_the_sign_in()
    {
        var inbox = new LaunchInbox();
        inbox.Add(new LaunchRequest(ShellAction.Open, ["a.png"]));
        inbox.Add(new LaunchRequest(ShellAction.ReportBug, []));

        Assert.True(inbox.TakeReportRequest());
        Assert.False(inbox.TakeReportRequest());
        Assert.Equal(["a.png"], Assert.Single(inbox.TakeMerged()).Paths);
    }

    [Fact]
    public void The_sign_in_window_asks_first_and_closing_it_says_no() => UiHarness.Run(async harness =>
    {
        using var publik = new FakePublik();
        var client = publik.CreateClient();
        var window = OffScreen(new SignInWindow(client, new ReportBugViewModel(harness.Dialogs, client)));

        var gate = client.EnsureSignedInAsync(window);
        harness.WaitFor(() => window.ActionButton.IsVisible);

        Assert.Equal("Sign in with publik", window.ActionButton.Content);
        Assert.True(window.BugButton.IsVisible);
        Capture(window, "sign-in");

        window.Close();
        Assert.False(await gate);
        Assert.True(window.IsDismissed);
    });

    [Fact]
    public void Without_a_connection_the_sign_in_window_offers_retry() => UiHarness.Run(async harness =>
    {
        using var publik = new FakePublik { IsClaimed = true };
        publik.SaveCredential();
        var answer = publik.Answers["/api/v1/wallet"];
        publik.Answers["/api/v1/wallet"] = _ => (503, "{}");
        var client = publik.CreateClient();
        var window = OffScreen(new SignInWindow(client, new ReportBugViewModel(harness.Dialogs, client)));

        var gate = client.EnsureSignedInAsync(window);
        harness.WaitFor(() => window.ActionButton.IsVisible);
        Assert.Equal("Retry", window.ActionButton.Content);
        Assert.Equal("publik is not reachable. Check your connection.", window.BodyText.Text);
        Capture(window, "sign-in-unreachable");

        publik.Answers["/api/v1/wallet"] = answer;
        Press(window.ActionButton);
        Assert.True(await gate);

        window.Finish();
        Assert.False(window.IsDismissed);
    });

    [Fact]
    public void Signing_in_happens_inside_the_window_and_then_lets_the_app_open() => UiHarness.Run(async harness =>
    {
        // The page goes to /embed/done by itself, as publik's does at the end of a sign-in.
        using var publik = new FakePublik();
        publik.Answers["/embed/claim/abc"] = _ => (200, "<!doctype html><title>x</title><script>location.href='/embed/done'</script>");
        publik.Answers["/embed/done"] = _ =>
        {
            publik.IsClaimed = true;
            return (200, "<!doctype html><title>done</title>");
        };
        var client = publik.CreateClient();
        var window = OffScreen(new SignInWindow(client, new ReportBugViewModel(harness.Dialogs, client)));

        var gate = client.EnsureSignedInAsync(window);
        harness.WaitFor(() => window.ActionButton.IsVisible);
        Press(window.ActionButton);
        harness.WaitFor(() => gate.IsCompleted, seconds: 45);

        Assert.True(await gate);
        Assert.Single(publik.To("/embed/done"));
        Assert.True(publik.Files.HasSignedIn);
        window.Finish();
    });

    [Fact]
    public void Someone_signed_in_never_sees_the_window() => UiHarness.Run(async harness =>
    {
        using var publik = new FakePublik { IsClaimed = true };
        publik.SaveCredential();
        var client = publik.CreateClient();
        var window = OffScreen(new SignInWindow(client, new ReportBugViewModel(harness.Dialogs, client)));

        Assert.True(await client.EnsureSignedInAsync(window));

        Assert.False(window.IsVisible);
        window.Finish();
    });

    [Fact]
    public void Usage_counts_can_be_turned_off_in_settings() => UiHarness.Run(harness =>
    {
        using var publik = new FakePublik();
        var sandbox = $@"Software\PicKitTests\{Guid.NewGuid():N}";
        using var classes = Registry.CurrentUser.CreateSubKey($@"{sandbox}\Classes");
        using var software = Registry.CurrentUser.CreateSubKey($@"{sandbox}\Software");
        try
        {
            var settings = new SettingsViewModel(
                harness.Settings,
                new RecentFiles(Path.Combine(harness.Folder, "recent.json")),
                new ShellRegistration(classes, software, @"C:\Apps\PicKit.exe"),
                () => { },
                publik: publik.Files);
            Assert.True(settings.ShareUsage);

            settings.ShareUsage = false;

            Assert.False(publik.Files.CountsUsage);
            Assert.Null(settings.StatusText);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(sandbox, throwOnMissingSubKey: false);
        }
    });

    private static T OffScreen<T>(T window)
        where T : Window
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -6000;
        window.Top = -6000;
        return window;
    }

    private static void Press(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static Rect BoundsOf(FrameworkElement element, FrameworkElement root) =>
        element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

    private static IEnumerable<T> Descendants<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var deeper in Descendants<T>(child))
            {
                yield return deeper;
            }
        }
    }

    /// <summary>Draws a window to a file, so its look can be checked by eye.</summary>
    private static void Capture(Window window, string name)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var picture = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)window.ActualWidth, (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var backdrop = new System.Windows.Media.DrawingVisual();
        using (var drawing = backdrop.RenderOpen())
        {
            var area = new Rect(0, 0, window.ActualWidth, window.ActualHeight);
            drawing.DrawRectangle((System.Windows.Media.Brush)window.FindResource("SolidBackgroundFillColorBaseBrush"), null, area);
            drawing.DrawRectangle(new System.Windows.Media.VisualBrush(content) { Stretch = System.Windows.Media.Stretch.None }, null, new Rect(content.RenderSize));
        }

        picture.Render(backdrop);
        var folder = Environment.GetEnvironmentVariable("PICKIT_SHOTS") ?? Path.Combine(Path.GetTempPath(), "PicKitUiShots");
        Directory.CreateDirectory(folder);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(picture));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }
}
