using System.Windows;
using System.Windows.Threading;
using DeskSplit.App.ViewModels;
using DeskSplit.Core.Audio;
using DeskSplit.Core.Contracts;
using DeskSplit.Core.Desktops;
using DeskSplit.Core.Logging;
using DeskSplit.Core.Recovery;
using DeskSplit.Core.Storage;

namespace DeskSplit.App;

public partial class App : Application
{
    private IDeskSplitLogger? _logger;
    private IAudioControlService? _audioService;
    private ISessionCoordinator? _sessionCoordinator;
    private MainViewModel? _viewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            var logger = new FileDeskSplitLogger();
            _logger = logger;
            logger.Info("App", "DeskSplit starting up in standard user mode (asInvoker).");

            IProfileStore profileStore = new JsonProfileStore(logger);
            profileStore.EnsureDefaultProfiles();

            IRecoveryJournalStore journalStore = new JsonRecoveryJournalStore(logger);

            var audioService = new WasapiAudioControlService(logger);
            _audioService = audioService;

            IVirtualDesktopService virtualDesktopService = new SafeVirtualDesktopService(logger);

            var coordinator = new SessionCoordinator(audioService, virtualDesktopService, journalStore, logger);
            _sessionCoordinator = coordinator;

            var viewModel = new MainViewModel(
                audioService,
                virtualDesktopService,
                profileStore,
                journalStore,
                coordinator,
                logger);
            _viewModel = viewModel;

            var mainWindow = new MainWindow(viewModel, coordinator, logger);
            MainWindow = mainWindow;
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            _logger?.Error("App", "Fatal error during DeskSplit startup.", ex);
            MessageBox.Show(
                $"DeskSplit could not start cleanly:\n\n{ex.Message}\n\n" +
                $"Diagnostic logs (if created) are located in:\n{DeskSplitPaths.DefaultDataDirectory}",
                "DeskSplit Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        try
        {
            _viewModel?.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.Warning("App", $"Error while disposing MainViewModel: {ex.Message}");
        }

        try
        {
            _audioService?.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.Warning("App", $"Error while disposing WasapiAudioControlService: {ex.Message}");
        }

        _logger?.Info("App", "DeskSplit exited cleanly.");
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error("App", "Unhandled UI exception occurred.", e.Exception);

        var recoveryHint = _sessionCoordinator?.HasActiveSession == true || _sessionCoordinator?.HasPendingRecovery == true
            ? "\n\nYour previous configuration is safely saved in the DeskSplit recovery journal. Use \"Restore Previous Configuration\" or reopen DeskSplit to restore."
            : string.Empty;

        MessageBox.Show(
            $"Something unexpected happened, but DeskSplit caught the error so you don't lose your settings:\n\n{e.Exception.Message}{recoveryHint}\n\n" +
            $"Logs are saved in:\n{DeskSplitPaths.DefaultDataDirectory}",
            "DeskSplit Unexpected Error",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);

        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        _logger?.Error("App", "Unhandled AppDomain exception occurred.", ex);

        MessageBox.Show(
            $"DeskSplit encountered a critical error and needs to close:\n\n{ex?.Message ?? "Unknown error"}\n\n" +
            $"Any active session changes remain recorded in:\n{DeskSplitPaths.DefaultDataDirectory}\n" +
            "Reopen DeskSplit to safely restore your previous configuration.",
            "DeskSplit Critical Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger?.Error("App", "Unobserved background task exception occurred.", e.Exception);
        e.SetObserved();
    }
}
