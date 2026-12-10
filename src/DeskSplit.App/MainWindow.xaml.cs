using System.ComponentModel;
using System.Windows;
using DeskSplit.App.ViewModels;
using DeskSplit.Core.Contracts;

namespace DeskSplit.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ISessionCoordinator _sessionCoordinator;
    private readonly IDeskSplitLogger _logger;

    public MainWindow(
        MainViewModel viewModel,
        ISessionCoordinator sessionCoordinator,
        IDeskSplitLogger logger)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _sessionCoordinator = sessionCoordinator ?? throw new ArgumentNullException(nameof(sessionCoordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        InitializeComponent();
        DataContext = _viewModel;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_sessionCoordinator.HasActiveSession)
        {
            var choice = MessageBox.Show(
                "A DeskSplit session is currently active.\n\n" +
                "Would you like to End Session & Restore your previous audio and window settings before closing?\n\n" +
                "• Yes: Restore your previous settings and close\n" +
                "• No: Keep current session active and save recovery journal for next launch\n" +
                "• Cancel: Stay open",
                "Active DeskSplit Session",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (choice == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                base.OnClosing(e);
                return;
            }

            if (choice == MessageBoxResult.Yes)
            {
                try
                {
                    var report = _viewModel.EndSessionForWindowClose();
                    if (report.FailedCount > 0)
                    {
                        MessageBox.Show(
                            $"Restored {report.RestoredCount} setting(s), but {report.FailedCount} item(s) could not be restored automatically.\n\n" +
                            "Details have been saved to the DeskSplit log folder.",
                            "Partial Restore on Exit",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error("UI", "Error restoring session during window close.", ex);
                    MessageBox.Show(
                        $"Could not complete restore on exit: {ex.Message}\n\n" +
                        "The recovery journal remains saved so you can restore on next launch.",
                        "Restore Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            else
            {
                _logger.Info("UI", "User closed DeskSplit while keeping recovery journal for next-launch recovery.");
            }
        }

        _viewModel.ClosePrivatePlayerWindow();
        base.OnClosing(e);
    }
}
