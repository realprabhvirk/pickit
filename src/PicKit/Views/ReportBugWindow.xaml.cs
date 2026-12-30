using System.Windows;
using PicKit.ViewModels;

namespace PicKit.Views;

/// <summary>
/// The Report a Bug page. It has its own window, like Settings, so none of the editor's shortcuts
/// can fire while someone is typing in it.
/// </summary>
public partial class ReportBugWindow : Window
{
    public ReportBugWindow(ReportBugViewModel report)
    {
        InitializeComponent();
        DataContext = report;
        Loaded += (_, _) => DescriptionBox.Focus();
    }

    /// <summary>Opens the page over a window, or brings it forward if it's open already.</summary>
    public static void ShowFor(Window owner, ReportBugViewModel report)
    {
        if (Application.Current.Windows.OfType<ReportBugWindow>().FirstOrDefault() is { } open)
        {
            open.Activate();
            return;
        }

        report.Prepare(owner.ActualWidth, owner.ActualHeight);
        new ReportBugWindow(report) { Owner = owner }.ShowDialog();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
