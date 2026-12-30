using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PicKit.Core.Imaging;
using PicKit.Core.Publik;
using PicKit.Services;

namespace PicKit.ViewModels;

/// <summary>A picture chosen for a report, already made smaller and stripped of its details.</summary>
public sealed record ReportScreenshot(string Name, byte[] Data, ImageSource Preview);

/// <summary>
/// What's on the Report a Bug page. One is shared by the sign-in and the main window, so the text
/// is still there after the page has been closed, until it's sent.
/// </summary>
public sealed partial class ReportBugViewModel : ObservableObject
{
    private const int PreviewWidth = 160;

    private readonly DialogService _dialogs;
    private readonly PublikClient _publik;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _email = string.Empty;

    [ObservableProperty]
    private string _details = string.Empty;

    [ObservableProperty]
    private string? _accountNote;

    [ObservableProperty]
    private string? _errorText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SendLabel))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private bool _isSending;

    [ObservableProperty]
    private bool _isSent;

    public ReportBugViewModel(DialogService dialogs, PublikClient? publik = null)
    {
        _dialogs = dialogs;
        _publik = publik ?? new PublikClient();
        Screenshots.CollectionChanged += (_, _) => AddScreenshotsCommand.NotifyCanExecuteChanged();
    }

    public string Title => BugReport.Title;

    public int MaxLength => BugReport.MaxLength;

    public ObservableCollection<ReportScreenshot> Screenshots { get; } = [];

    public string SendLabel => IsSending ? "Sending..." : "Send Report";

    public bool CanEdit => !IsSending;

    private bool CanSend => !IsSending && Description.Trim().Length >= BugReport.MinLength;

    private bool CanAddScreenshots => Screenshots.Count < BugReport.MaxScreenshots;

    /// <summary>Called as the page opens, so what it says will be sent is up to date.</summary>
    public void Prepare(double windowWidth, double windowHeight)
    {
        IsSent = false;
        ErrorText = null;
        Details = BugReport.Details((int)windowWidth, (int)windowHeight);
        AccountNote = _publik.HasKey ? "PicKit's publik key on this PC, so the report belongs to your publik account." : null;
    }

    [RelayCommand(CanExecute = nameof(CanAddScreenshots))]
    private async Task AddScreenshotsAsync()
    {
        ErrorText = null;
        foreach (var path in _dialogs.PickImages().Take(BugReport.MaxScreenshots - Screenshots.Count))
        {
            try
            {
                var data = await Task.Run(() => BugReport.Shrink(path));
                Screenshots.Add(new ReportScreenshot($"Screenshot {Screenshots.Count + 1}", data, PreviewOf(data)));
            }
            catch (ImageException)
            {
                ErrorText = "This picture does not open. Use a PNG, JPEG or WebP file.";
            }
        }
    }

    [RelayCommand]
    private void RemoveScreenshot(ReportScreenshot screenshot) => Screenshots.Remove(screenshot);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        IsSending = true;
        ErrorText = null;
        try
        {
            var problem = await BugReport.SendAsync(_publik, Description, Details, Email, [.. Screenshots.Select(picture => picture.Data)]);
            if (problem is not null)
            {
                ErrorText = $"{problem} Your text stays here.";
                return;
            }

            Description = string.Empty;
            Screenshots.Clear();
            IsSent = true;
        }
        finally
        {
            IsSending = false;
        }
    }

    private static BitmapImage PreviewOf(byte[] data)
    {
        var preview = new BitmapImage();
        preview.BeginInit();
        preview.CacheOption = BitmapCacheOption.OnLoad;
        preview.DecodePixelWidth = PreviewWidth;
        preview.StreamSource = new MemoryStream(data);
        preview.EndInit();
        preview.Freeze();
        return preview;
    }
}
