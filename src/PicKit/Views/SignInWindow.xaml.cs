using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PicKit.Core.Diagnostics;
using PicKit.Core.Publik;
using PicKit.ViewModels;

namespace PicKit.Views;

/// <summary>
/// Sign in with publik, shown before any other window. Someone who's already signed in only sees
/// it if publik is slow to answer or can't be reached.
/// </summary>
public partial class SignInWindow : Window, IPublikGateUi
{
    private const string WebViewDownload = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    /// <summary>A normal check is quicker than this, so it doesn't flash a window up.</summary>
    private static readonly TimeSpan QuietTime = TimeSpan.FromMilliseconds(900);

    private readonly PublikClient _publik;
    private readonly ReportBugViewModel _report;
    private readonly DispatcherTimer _reveal;
    private TaskCompletionSource<bool>? _answer;
    private TaskCompletionSource? _signIn;
    private bool _isFinished;

    public SignInWindow(PublikClient publik, ReportBugViewModel report)
    {
        InitializeComponent();
        _publik = publik;
        _report = report;
        _reveal = new DispatcherTimer { Interval = QuietTime };
        _reveal.Tick += (_, _) => Reveal();
        Closed += OnClosed;
    }

    /// <summary>True once the person has closed it, which means they don't want to sign in.</summary>
    public bool IsDismissed { get; private set; }

    /// <summary>Closes it because the app is about to open.</summary>
    public void Finish()
    {
        _isFinished = true;
        _reveal.Stop();
        Close();
    }

    public void OpenReport()
    {
        Reveal();
        ReportBugWindow.ShowFor(this, _report);
    }

    void IPublikGateUi.ShowChecking()
    {
        ShowMessage("Checking your publik sign-in...", null);
        if (!IsVisible && !IsDismissed)
        {
            _reveal.Start();
        }
    }

    Task<bool> IPublikGateUi.AskAsync(GateQuestion question, string message)
    {
        BugReport.NotePage("Sign in");
        if (question == GateQuestion.Unreachable)
        {
            BugReport.NoteMessage(message);
        }

        return AskAsync(message, question == GateQuestion.SignIn ? "Sign in with publik" : "Retry");
    }

    async Task IPublikGateUi.SignInAsync(Uri page)
    {
        if (IsDismissed)
        {
            return;
        }

        _signIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowWebPage(true);
        try
        {
            await RunSignInAsync(page, _signIn);
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            Log.Warn("WebView2 isn't installed", ex);
            ShowWebPage(false);
            if (await AskAsync("PicKit needs Microsoft Edge WebView2 to show the sign-in, and it isn't on this PC. Install it from Microsoft, then sign in again.", "Get WebView2"))
            {
                using var browser = Process.Start(new ProcessStartInfo(WebViewDownload) { UseShellExecute = true });
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("The sign-in page could not open", ex);
            ShowWebPage(false);
            await AskAsync("The sign-in page couldn't open. Try again, or restart PicKit.", "Retry");
        }
        finally
        {
            _signIn = null;
            ShowWebPage(false);
        }
    }

    private Task<bool> AskAsync(string message, string action)
    {
        if (IsDismissed)
        {
            return Task.FromResult(false);
        }

        _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowMessage(message, action);
        Reveal();
        return _answer.Task;
    }

    /// <summary>
    /// Shows publik's page in a view that keeps nothing once it closes. It can't open other
    /// windows, start other apps or download anything.
    /// </summary>
    private async Task RunSignInAsync(Uri page, TaskCompletionSource finished)
    {
        using var view = new WebView2();
        System.Windows.Automation.AutomationProperties.SetName(view, "Sign in with publik");
        WebHost.Child = view;
        try
        {
            var data = Path.Combine(AppPaths.SessionTemp, "publik-sign-in");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: data);
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await view.EnsureCoreWebView2Async(environment, options);
            if (finished.Task.IsCompleted)
            {
                return;
            }

            var web = view.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            web.DownloadStarting += (_, e) => e.Cancel = true;
            web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            web.NavigationStarting += (_, e) => e.Cancel = !IsWebPage(e.Uri);
            web.ProcessFailed += (_, e) =>
            {
                Log.Warn($"The sign-in page stopped: {e.ProcessFailedKind}");
                finished.TrySetResult();
            };

            void CheckIfDone()
            {
                if (Uri.TryCreate(web.Source, UriKind.Absolute, out var current) && _publik.IsSignInDone(current))
                {
                    finished.TrySetResult();
                }
            }

            // Waits for the done page to load, because publik may still be finishing its work.
            web.NavigationCompleted += (_, _) => CheckIfDone();
            web.SourceChanged += (_, e) =>
            {
                if (!e.IsNewDocument)
                {
                    CheckIfDone();
                }
            };

            web.Navigate(page.AbsoluteUri);
            await finished.Task;
        }
        finally
        {
            WebHost.Child = null;
        }
    }

    private static bool IsWebPage(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "about" or "blob" or "data";

    private void ShowMessage(string message, string? action)
    {
        BodyText.Text = message;
        ActionButton.Content = action;
        ActionButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowWebPage(bool isShown)
    {
        WebHost.Visibility = isShown ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = WebHost.Visibility;
        MessagePanel.Visibility = isShown ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Reveal()
    {
        _reveal.Stop();
        if (!IsVisible && !IsDismissed && !_isFinished)
        {
            Show();
        }
    }

    private void OnAction(object sender, RoutedEventArgs e) => _answer?.TrySetResult(true);

    private void OnBack(object sender, RoutedEventArgs e) => _signIn?.TrySetResult();

    private void OnReportBug(object sender, RoutedEventArgs e) => OpenReport();

    private void OnClosed(object? sender, EventArgs e)
    {
        IsDismissed = !_isFinished;
        _reveal.Stop();
        _signIn?.TrySetResult();
        _answer?.TrySetResult(false);
    }
}
