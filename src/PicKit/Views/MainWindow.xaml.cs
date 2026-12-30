using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PicKit.Core.Background;
using PicKit.Core.Publik;
using PicKit.Core.Rendering;
using PicKit.Core.Settings;
using PicKit.Core.Shell;
using PicKit.ViewModels;
using PicKit.ViewModels.Tools;

namespace PicKit.Views;

public partial class MainWindow : Window
{
    private const double ScrollStep = 40;
    private const double PageOverlap = 0.9;

    private readonly MainViewModel _viewModel;
    private readonly SettingsStore _settings;
    private MarkupToolViewModel? _textTool;
    private bool _closeConfirmed;

    public MainWindow(MainViewModel viewModel, SettingsStore settings)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        _settings = settings;
        RestorePlacement();
        BindCanvasShortcuts();
        Drop += OnDrop;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        viewModel.Editor.RedrawRequested += Canvas.Redraw;
        Canvas.ViewChanged += OnCanvasViewChanged;
        viewModel.Editor.Markup.PropertyChanged += OnMarkupToolChanged;
        viewModel.Editor.Text.PropertyChanged += OnMarkupToolChanged;
        Deactivated += (_, _) => Canvas.IsPanModifierHeld = false;
        Activated += (_, _) =>
        {
            viewModel.RefreshClipboardState();
            viewModel.ShowWaitingImages();
        };
        viewModel.ActivationRequested += BringToFront;
        viewModel.ReportRequested += OpenReport;
        NotePagesForReports();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || !_viewModel.HasUnsavedChanges)
        {
            _viewModel.CancelBackgroundWork();
            SavePlacement();
            return;
        }

        // Closing has to wait for the answer, so hold it here and close again if it's safe.
        e.Cancel = true;
        await System.Windows.Threading.Dispatcher.Yield();
        if (await _viewModel.ResolveUnsavedChangesAsync())
        {
            _closeConfirmed = true;
            Close();
        }
    }

    /// <summary>Keeps the names of the last few places visited, which a bug report can include.</summary>
    private void NotePagesForReports()
    {
        BugReport.NotePage("Home");
        _viewModel.Editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EditorViewModel.ActiveTool) && _viewModel.Editor.ActiveTool is { } tool)
            {
                BugReport.NotePage(tool.Name);
            }
        };
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Page) && _viewModel.Page is { } page)
            {
                BugReport.NotePage(page is RenameViewModel ? "Rename all" : "Many images");
            }
        };
    }

    private void BindCanvasShortcuts()
    {
        void Bind(ICommand command, params Key[] keys)
        {
            foreach (var key in keys)
            {
                InputBindings.Add(new KeyBinding(command, key, ModifierKeys.Control));
            }
        }

        Bind(Canvas.ZoomInCommand, Key.OemPlus, Key.Add);
        Bind(Canvas.ZoomOutCommand, Key.OemMinus, Key.Subtract);
        Bind(Canvas.FitCommand, Key.D0, Key.NumPad0);
        Bind(Canvas.ActualSizeCommand, Key.D1, Key.NumPad1);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Space belongs to whatever button or text box has focus; it only pans over the canvas.
        if (e.Key == Key.Space && Keyboard.FocusedElement is not (System.Windows.Controls.TextBox or ButtonBase))
        {
            Canvas.IsPanModifierHeld = true;
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            Canvas.IsPanModifierHeld = false;
        }
    }

    private void OnCanvasViewChanged()
    {
        UpdateScrollBar(HorizontalBar, Canvas.View.HorizontalScroll);
        UpdateScrollBar(VerticalBar, Canvas.View.VerticalScroll);
    }

    private void UpdateScrollBar(ScrollBar bar, ScrollAxis axis)
    {
        var isNeeded = _viewModel.HasImage && axis.Maximum > 0;
        bar.Visibility = isNeeded ? Visibility.Visible : Visibility.Collapsed;
        if (isNeeded)
        {
            bar.Maximum = axis.Maximum;
            bar.ViewportSize = axis.Viewport;
            bar.LargeChange = axis.Viewport * PageOverlap;
            bar.SmallChange = ScrollStep;
            bar.Value = axis.Value;
        }
    }

    private void OnScrollBarMoved(object sender, ScrollEventArgs e)
    {
        var view = Canvas.View;
        var horizontal = ReferenceEquals(sender, HorizontalBar) ? e.NewValue : view.HorizontalScroll.Value;
        var vertical = ReferenceEquals(sender, VerticalBar) ? e.NewValue : view.VerticalScroll.Value;
        Canvas.ScrollTo(horizontal, vertical);
    }

    private void OnTabSelected(object sender, SelectionChangedEventArgs e)
    {
        if (TabStrip.SelectedItem is { } tab)
        {
            TabStrip.ScrollIntoView(tab);
        }
    }

    private void OnRenameBarKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitRename();
            Canvas.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            RefreshRenameBar();
            Canvas.Focus();
            e.Handled = true;
        }
    }

    private void OnRenameBarLostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitRename();

    private void CommitRename()
    {
        _viewModel.RenameCurrent(RenameBar.Text);
        RefreshRenameBar();
    }

    /// <summary>Puts the real name back, in case what was typed couldn't be used.</summary>
    private void RefreshRenameBar() => RenameBar.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        BugReport.NotePage("Settings");
        var settings = new SettingsWindow { Owner = this, DataContext = _viewModel.CreateSettings() };
        settings.ShowDialog();
    }

    private void OnReportBug(object sender, RoutedEventArgs e) => OpenReport();

    private void OpenReport() => ReportBugWindow.ShowFor(this, _viewModel.Report);

    private void BringToFront()
    {
        // Tests run an off-screen window that must never take focus from the desktop.
        if (!ShowActivated)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void OnDropDownMenu(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.DataContext = DataContext;
            menu.IsOpen = true;
        }
    }

    private void OnMarkupToolChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MarkupToolViewModel tool)
        {
            return;
        }

        if (e.PropertyName == nameof(MarkupToolViewModel.TextEdit))
        {
            _textTool = tool;
            ShowTextEntry(tool);
        }
        else if (tool.TextEdit is not null
            && e.PropertyName is nameof(MarkupToolViewModel.FontSize) or nameof(MarkupToolViewModel.FontFamily) or nameof(MarkupToolViewModel.Color))
        {
            StyleTextEntry(tool);
        }
    }

    /// <summary>Places a real text box exactly where the finished text will be drawn.</summary>
    private void ShowTextEntry(MarkupToolViewModel tool)
    {
        if (tool.TextEdit is not { } session)
        {
            TextEntry.Visibility = Visibility.Collapsed;
            return;
        }

        var view = Canvas.View;
        var scale = view.DeviceScale;
        var position = view.ImageToView(session.Position);

        System.Windows.Controls.Canvas.SetLeft(TextEntry, position.X / scale);
        System.Windows.Controls.Canvas.SetTop(TextEntry, position.Y / scale);

        StyleTextEntry(tool);
        TextEntry.Text = session.Existing?.Text ?? string.Empty;
        TextEntry.Visibility = Visibility.Visible;
        TextEntry.Focus();
        TextEntry.SelectAll();
    }

    /// <summary>Makes the box match what would be drawn, so changes show while typing.</summary>
    private void StyleTextEntry(MarkupToolViewModel tool)
    {
        var view = Canvas.View;
        TextEntry.FontFamily = new FontFamily(tool.FontFamily);
        TextEntry.FontSize = tool.FontSizeInImagePixels * view.Zoom / view.DeviceScale;
        TextEntry.Foreground = new SolidColorBrush(tool.Color);
        TextEntry.CaretBrush = TextEntry.Foreground;
    }

    private void FinishTextEntry(bool cancel)
    {
        var tool = _textTool;
        if (tool?.TextEdit is null)
        {
            return;
        }

        var text = TextEntry.Text;
        TextEntry.Visibility = Visibility.Collapsed;
        tool.CommitTextEdit(text, cancel);
        Canvas.Focus();
    }

    private void OnTextEntryChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_textTool is { } tool)
        {
            tool.PendingText = TextEntry.Text;
        }
    }

    private void OnTextEntryKeyDown(object sender, KeyEventArgs e)
    {
        // Enter makes a new line, as in any text box; Ctrl+Enter finishes, Escape abandons.
        if (e.Key == Key.Escape)
        {
            FinishTextEntry(cancel: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            FinishTextEntry(cancel: false);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None && DeleteRemovesWholeText())
        {
            _textTool?.DeleteSelected();
            Canvas.Focus();
            e.Handled = true;
        }
    }

    /// <summary>
    /// With everything selected, or nothing after the caret, Delete has no single character
    /// to remove, so it takes the whole text instead of leaving it to be backspaced away.
    /// </summary>
    private bool DeleteRemovesWholeText() =>
        TextEntry.SelectionLength == TextEntry.Text.Length
        || (TextEntry.SelectionLength == 0 && TextEntry.CaretIndex == TextEntry.Text.Length);

    private void OnTextEntryLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Reaching for the size, colour or font mustn't end the typing they're changing, and
        // nor should a colour dialog or a look at another app.
        if (e.NewFocus is null || (e.NewFocus is Visual target && ToolPanel.IsAncestorOf(target)))
        {
            return;
        }

        FinishTextEntry(cancel: false);
    }

    /// <summary>Clicking away while typing only finishes the text, leaving it selected.</summary>
    private void OnCanvasPressed(object sender, MouseButtonEventArgs e)
    {
        if (_textTool?.TextEdit is not null)
        {
            FinishTextEntry(cancel: false);
            e.Handled = true;
        }
    }

    /// <summary>Hands the keyboard back after a panel click, so typing can carry straight on.</summary>
    private void OnToolPanelMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_textTool?.TextEdit is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (_textTool?.TextEdit is not null)
                {
                    TextEntry.Focus();
                }
            });
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data is System.Runtime.InteropServices.ComTypes.IDataObject data)
        {
            await _viewModel.OpenDroppedAsync(DropReader.Read(data));
        }
    }

    private void RestorePlacement()
    {
        var saved = _settings.Current.Window;
        if (!_settings.Current.RememberWindow || saved is null || saved.Width <= 0 || saved.Height <= 0)
        {
            return;
        }

        // A saved position may belong to a monitor that is no longer attached.
        var visible = saved.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80
            && saved.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80
            && saved.Left + saved.Width > SystemParameters.VirtualScreenLeft + 80
            && saved.Top >= SystemParameters.VirtualScreenTop;

        Width = saved.Width;
        Height = saved.Height;
        if (visible)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = saved.Left;
            Top = saved.Top;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (saved.IsMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SavePlacement()
    {
        if (!_settings.Current.RememberWindow)
        {
            return;
        }

        var bounds = RestoreBounds;
        _settings.Current.Window = new WindowPlacementSettings
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            IsMaximized = WindowState == WindowState.Maximized,
        };
    }
}
