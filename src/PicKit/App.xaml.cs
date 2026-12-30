using System.Diagnostics;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;
using PicKit.Controls;
using PicKit.Core.Diagnostics;
using PicKit.Core.Files;
using PicKit.Core.Imaging;
using PicKit.Core.Publik;
using PicKit.Core.Settings;
using PicKit.Core.Shell;
using PicKit.Services;
using PicKit.ViewModels;
using PicKit.Views;

namespace PicKit;

public partial class App : Application
{
    /// <summary>Long enough for Explorer to finish starting one process per selected file.</summary>
    private static readonly TimeSpan GatherDelay = TimeSpan.FromMilliseconds(350);

    private static bool _panelsLoaded;

    private readonly LaunchInbox _inbox;
    private DispatcherTimer? _gather;
    private SettingsStore? _settings;
    private MainViewModel? _viewModel;
    private bool _hasHandledFirstRequest;

    /// <summary>WPF runs startup by itself, so the UI tests need a way to keep this window closed.</summary>
    public bool OpensMainWindow { get; init; } = true;

    public App(LaunchInbox inbox)
    {
        _inbox = inbox;
        DispatcherUnhandledException += OnUnhandledUiException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        SliderSeeking.Register();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ImageDecoder.PlatformDecoder = WicDecoder.TryDecode;
        if (!OpensMainWindow)
        {
            return;
        }

        try
        {
            // Closing the sign-in mustn't end the app before the main window has replaced it.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await StartAsync();
        }
        catch (Exception ex)
        {
            Log.Error("PicKit could not start", ex);
            new DialogService().ShowError("PicKit couldn't start", "Something went wrong while it was opening.", ex.ToString());
            Shutdown(1);
        }
    }

    /// <summary>
    /// Everything here comes after Sign in with publik. Files sent by File Explorer in the
    /// meantime wait in the inbox.
    /// </summary>
    private async Task StartAsync()
    {
        var publik = new PublikClient();
        if (PublikClient.IsSelfTest)
        {
            SelfTestOutput.Write(await publik.SelfTestAsync());
            Shutdown();
            return;
        }

        _settings = new SettingsStore();
        if (_settings.Current.Appearance != AppAppearance.System)
        {
            AppearanceService.Apply(_settings.Current.Appearance);
        }

        var dialogs = new DialogService();
        var report = new ReportBugViewModel(dialogs, publik);
        AddTaskbarTask();

        var signIn = new SignInWindow(publik, report);
        if (!await SignInAsync(publik, signIn))
        {
            Shutdown();
            return;
        }

        _viewModel = new MainViewModel(_settings, dialogs, new ClipboardService(), report: report);
        var window = new MainWindow(_viewModel, _settings);
        MainWindow = window;
        window.ContentRendered += (_, _) => Log.Info($"First paint after {(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds:0} ms");
        window.Show();
        signIn.Finish();
        ShutdownMode = ShutdownMode.OnLastWindowClose;

        _gather = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = GatherDelay };
        _gather.Tick += OnGatherFinished;
        _inbox.RequestArrived += OnRequestArrived;
        OnRequestArrived();

        // Sweeping old temp folders can touch the disk, so it never delays the first paint.
        _ = Task.Run(TempFiles.SweepAbandonedSessions);

        // Started here too, in case it stopped: the hotkey should work whenever PicKit is around.
        if (ShellRegistration.ForCurrentUser(Environment.ProcessPath!).IsBackgroundRegistered)
        {
            new BackgroundControl().Start();
        }
    }

    /// <summary>The gate. Nothing PicKit does is on screen until it returns true.</summary>
    private async Task<bool> SignInAsync(PublikClient publik, SignInWindow window)
    {
        void OnRequest() => Dispatcher.BeginInvoke(() =>
        {
            if (_inbox.TakeReportRequest())
            {
                window.OpenReport();
            }
            else if (window.IsVisible)
            {
                window.Activate();
            }
        });

        // Closing the window while it's still checking has to end the app straight away.
        var dismissed = new TaskCompletionSource<bool>();
        window.Closed += (_, _) => dismissed.TrySetResult(false);
        window.ContentRendered += (_, _) => OnRequest();
        _inbox.RequestArrived += OnRequest;
        try
        {
            var signedIn = await await Task.WhenAny(publik.EnsureSignedInAsync(window), dismissed.Task);
            return signedIn && !window.IsDismissed;
        }
        finally
        {
            _inbox.RequestArrived -= OnRequest;
        }
    }

    /// <summary>Puts Report a Bug on the menu of PicKit's taskbar button.</summary>
    private void AddTaskbarTask()
    {
        try
        {
            var task = new JumpTask
            {
                Title = BugReport.Title,
                Description = BugReport.Title,
                ApplicationPath = Environment.ProcessPath,
                Arguments = LaunchRequest.SwitchFor(ShellAction.ReportBug),
                IconResourcePath = Environment.ProcessPath,
            };
            JumpList.SetJumpList(this, new JumpList([task], showFrequent: false, showRecent: false));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            Log.Warn("Could not add to the taskbar menu", ex);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _settings?.Save();
        TempFiles.DeleteSessionFolder();
        base.OnExit(e);
    }

    /// <summary>Tool panels aren't needed until there's an image, so they don't slow the first paint.</summary>
    public static void EnsurePanelsLoaded()
    {
        if (_panelsLoaded || Current is null)
        {
            return;
        }

        _panelsLoaded = true;
        var dictionaries = Current.Resources.MergedDictionaries;
        dictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/PicKit;component/Views/ToolPanels.xaml") });
        dictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/PicKit;component/Views/Pages.xaml") });
    }

    private static void OnUnhandledUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled UI exception", e.Exception);
        e.Handled = true;
        BugReport.NoteMessage(e.Exception.GetType().Name);

        new DialogService().ShowError(
            "Something went wrong.",
            "PicKit ran into a problem and couldn't finish that action. Your open image hasn't been changed.",
            e.Exception.ToString());
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        Log.Error("Unhandled exception", e.ExceptionObject as Exception);

    private void OnRequestArrived()
    {
        // Requests arrive on the listener thread, and each one restarts the wait, so that a
        // whole selection is handled as one job.
        Dispatcher.BeginInvoke(() =>
        {
            _gather?.Stop();
            _gather?.Start();
        });
    }

    private void OnGatherFinished(object? sender, EventArgs e)
    {
        _gather?.Stop();

        // The first request is this launch itself, and Windows has already placed the window.
        // Pulling it forward would undo a shortcut set to start minimized.
        var bringToFront = _hasHandledFirstRequest;
        _hasHandledFirstRequest = true;

        foreach (var request in _inbox.TakeMerged())
        {
            _viewModel?.Handle(request, bringToFront);
        }
    }
}
