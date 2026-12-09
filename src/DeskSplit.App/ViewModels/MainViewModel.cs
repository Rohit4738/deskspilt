using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using DeskSplit.Core.Contracts;
using DeskSplit.Core.Storage;

namespace DeskSplit.App.ViewModels;

public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

public sealed record AudioActionOption(AudioRuleAction Action, string Label, string Description);

public sealed record WindowActionOption(WindowRuleAction Action, string Label, string Description);

public sealed class AudioSessionRuleItemViewModel : ViewModelBase
{
    private readonly Action<string, AudioRuleAction, float> _onRuleChanged;
    private AudioRuleAction _selectedAction;
    private double _targetVolumePercent;
    private bool _suppressCallbacks;

    public AudioSessionRuleItemViewModel(
        AppAudioSessionInfo session,
        AudioRuleAction initialAction,
        float initialTargetVolume,
        Action<string, AudioRuleAction, float> onRuleChanged)
    {
        Session = session;
        _onRuleChanged = onRuleChanged;
        _selectedAction = initialAction;
        _targetVolumePercent = Math.Clamp(Math.Round(initialTargetVolume * 100.0), 0, 100);
    }

    public AppAudioSessionInfo Session { get; }
    public string SessionInstanceId => Session.SessionInstanceId;
    public string DeviceId => Session.DeviceId;
    public string DeviceFriendlyName => Session.DeviceFriendlyName;
    public int ProcessId => Session.ProcessId;
    public string ProcessName => Session.ProcessName;
    public string DisplayName => string.IsNullOrWhiteSpace(Session.DisplayName) ? Session.ProcessName : Session.DisplayName;
    public bool IsSystemSoundSession => Session.IsSystemSoundSession;
    public string CurrentStateText => Session.IsMuted
        ? "Muted"
        : $"{Math.Clamp((int)Math.Round(Session.Volume * 100f), 0, 100)}%";

    public bool IsVolumeSliderEnabled => SelectedAction == AudioRuleAction.SetSessionVolume;

    public AudioRuleAction SelectedAction
    {
        get => _selectedAction;
        set
        {
            if (SetProperty(ref _selectedAction, value))
            {
                OnPropertyChanged(nameof(IsVolumeSliderEnabled));
                if (!_suppressCallbacks)
                {
                    _onRuleChanged(ProcessName, value, (float)(TargetVolumePercent / 100.0));
                }
            }
        }
    }

    public double TargetVolumePercent
    {
        get => _targetVolumePercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (SetProperty(ref _targetVolumePercent, clamped))
            {
                OnPropertyChanged(nameof(TargetVolumeText));
                if (!_suppressCallbacks && SelectedAction == AudioRuleAction.SetSessionVolume)
                {
                    _onRuleChanged(ProcessName, SelectedAction, (float)(clamped / 100.0));
                }
            }
        }
    }

    public string TargetVolumeText => $"{(int)TargetVolumePercent}%";

    public void ApplyRuleSilently(AudioRuleAction action, float targetVolume)
    {
        _suppressCallbacks = true;
        try
        {
            SelectedAction = action;
            TargetVolumePercent = Math.Clamp(Math.Round(targetVolume * 100.0), 0, 100);
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }
}

public sealed class WindowRuleItemViewModel : ViewModelBase
{
    private readonly Action<string, WindowRuleAction> _onRuleChanged;
    private WindowRuleAction _selectedAction;
    private bool _suppressCallbacks;

    public WindowRuleItemViewModel(
        WindowInfo window,
        WindowRuleAction initialAction,
        Action<string, WindowRuleAction> onRuleChanged)
    {
        Window = window;
        _onRuleChanged = onRuleChanged;
        _selectedAction = initialAction;
    }

    public WindowInfo Window { get; }
    public nint Handle => Window.Handle;
    public int ProcessId => Window.ProcessId;
    public string ProcessName => Window.ProcessName;
    public string Title => string.IsNullOrWhiteSpace(Window.Title) ? "(Untitled Window)" : Window.Title;
    public bool IsOnCurrentVirtualDesktop => Window.IsOnCurrentVirtualDesktop;
    public bool IsMinimized => Window.IsMinimized;
    public string StateText => Window.IsMinimized ? "Minimized" : "Visible";

    public WindowRuleAction SelectedAction
    {
        get => _selectedAction;
        set
        {
            if (SetProperty(ref _selectedAction, value) && !_suppressCallbacks)
            {
                _onRuleChanged(ProcessName, value);
            }
        }
    }

    public void ApplyRuleSilently(WindowRuleAction action)
    {
        _suppressCallbacks = true;
        try
        {
            SelectedAction = action;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }
}

public sealed class DesktopGroupItemViewModel
{
    public DesktopGroupItemViewModel(VirtualDesktopGroup group, IEnumerable<WindowRuleItemViewModel> windows)
    {
        DesktopId = group.DesktopId;
        DisplayLabel = group.DisplayLabel;
        IsCurrentDesktop = group.IsCurrentDesktop;
        Windows = new ObservableCollection<WindowRuleItemViewModel>(windows);
    }

    public Guid? DesktopId { get; }
    public string DisplayLabel { get; }
    public bool IsCurrentDesktop { get; }
    public string DesktopBadgeText => IsCurrentDesktop ? "Current Desktop" : "Virtual Desktop";
    public ObservableCollection<WindowRuleItemViewModel> Windows { get; }
    public string WindowCountText => Windows.Count == 1 ? "1 window" : $"{Windows.Count} windows";
}

/// <summary>
/// Main ViewModel driving DeskSplit's beginner-friendly audio, virtual desktop,
/// profile, and recovery experience.
/// </summary>
public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly IAudioControlService _audioService;
    private readonly IVirtualDesktopService _virtualDesktopService;
    private readonly IProfileStore _profileStore;
    private readonly IRecoveryJournalStore _journalStore;
    private readonly ISessionCoordinator _sessionCoordinator;
    private readonly IDeskSplitLogger _logger;

    private SessionProfile? _selectedProfile;
    private string _newProfileName = string.Empty;
    private bool _hasActiveSession;
    private bool _hasPendingRecovery;
    private string _statusBannerText = "Ready. Choose a profile and configure app rules, then click Start Session.";
    private string _statusBannerKind = "Info";
    private string _journalSummaryText = "No active or pending recovery journal.";
    private bool _disposed;

    public MainViewModel(
        IAudioControlService audioService,
        IVirtualDesktopService virtualDesktopService,
        IProfileStore profileStore,
        IRecoveryJournalStore journalStore,
        ISessionCoordinator sessionCoordinator,
        IDeskSplitLogger logger)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _virtualDesktopService = virtualDesktopService ?? throw new ArgumentNullException(nameof(virtualDesktopService));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _journalStore = journalStore ?? throw new ArgumentNullException(nameof(journalStore));
        _sessionCoordinator = sessionCoordinator ?? throw new ArgumentNullException(nameof(sessionCoordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        AvailableAudioActions = new[]
        {
            new AudioActionOption(AudioRuleAction.LeaveUntouched, "Leave Untouched", "Do not modify this app's audio."),
            new AudioActionOption(AudioRuleAction.KeepAudible, "Keep Audible", "Ensure this app is unmuted during the session."),
            new AudioActionOption(AudioRuleAction.MuteDuringSession, "Mute During Session", "Temporarily mute this app while the session is active."),
            new AudioActionOption(AudioRuleAction.SetSessionVolume, "Set Volume", "Set this app to a specific volume level during the session.")
        };

        AvailableWindowActions = new[]
        {
            new WindowActionOption(WindowRuleAction.LeaveUntouched, "Leave Untouched", "Keep this window exactly as it is."),
            new WindowActionOption(WindowRuleAction.MinimizeDuringSession, "Minimize During Session", "Safely minimize this window while the session runs."),
            new WindowActionOption(WindowRuleAction.RestoreVisible, "Restore Visible", "Bring this window back up if it was minimized.")
        };

        Profiles = new ObservableCollection<SessionProfile>();
        PlaybackDevices = new ObservableCollection<AudioDeviceInfo>();
        AppAudioSessions = new ObservableCollection<AudioSessionRuleItemViewModel>();
        DesktopGroups = new ObservableCollection<DesktopGroupItemViewModel>();
        JournalChanges = new ObservableCollection<TrackedChangeRecord>();
        RecentLogs = new ObservableCollection<LogEntry>();

        CreateProfileCommand = new RelayCommand(CreateProfile);
        DeleteProfileCommand = new RelayCommand(DeleteProfile, () => SelectedProfile is not null && Profiles.Count > 1 && !HasActiveSession);
        SaveProfileCommand = new RelayCommand(SaveSelectedProfile, () => SelectedProfile is not null);

        StartSessionCommand = new RelayCommand(StartSession, () => !HasActiveSession && SelectedProfile is not null);
        EndSessionCommand = new RelayCommand(EndSession, () => HasActiveSession);
        RestorePreviousConfigCommand = new RelayCommand(
            RestorePreviousConfig,
            () => HasActiveSession || HasPendingRecovery);
        RefreshCommand = new RelayCommand(RefreshAll);

        OpenWindowsAppVolumeCommand = new RelayCommand(OpenWindowsAppVolumeSettings);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        ResetAppDataCommand = new RelayCommand(ResetAppData, () => !HasActiveSession);

        _audioService.AudioTopologyChanged += OnAudioTopologyChanged;

        LoadProfiles();
        RefreshAll();
        EvaluateInitialSessionState();
    }

    public IReadOnlyList<AudioActionOption> AvailableAudioActions { get; }
    public IReadOnlyList<WindowActionOption> AvailableWindowActions { get; }

    public ObservableCollection<SessionProfile> Profiles { get; }
    public ObservableCollection<AudioDeviceInfo> PlaybackDevices { get; }
    public ObservableCollection<AudioSessionRuleItemViewModel> AppAudioSessions { get; }
    public ObservableCollection<DesktopGroupItemViewModel> DesktopGroups { get; }
    public ObservableCollection<TrackedChangeRecord> JournalChanges { get; }
    public ObservableCollection<LogEntry> RecentLogs { get; }

    public RelayCommand CreateProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public RelayCommand StartSessionCommand { get; }
    public RelayCommand EndSessionCommand { get; }
    public RelayCommand RestorePreviousConfigCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand OpenWindowsAppVolumeCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand ResetAppDataCommand { get; }

    public SessionProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                SyncRulesFromSelectedProfile();
                RaiseCommandStates();
            }
        }
    }

    public string NewProfileName
    {
        get => _newProfileName;
        set => SetProperty(ref _newProfileName, value);
    }

    public bool HasActiveSession
    {
        get => _hasActiveSession;
        private set
        {
            if (SetProperty(ref _hasActiveSession, value))
            {
                OnPropertyChanged(nameof(CanEditProfileRules));
                RaiseCommandStates();
            }
        }
    }

    public bool HasPendingRecovery
    {
        get => _hasPendingRecovery;
        private set
        {
            if (SetProperty(ref _hasPendingRecovery, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool CanEditProfileRules => !HasActiveSession;

    public string StatusBannerText
    {
        get => _statusBannerText;
        private set => SetProperty(ref _statusBannerText, value);
    }

    /// <summary>
    /// Visual tone for the status banner: "Info", "Active", "Warning", "Success", or "Error".
    /// </summary>
    public string StatusBannerKind
    {
        get => _statusBannerKind;
        private set => SetProperty(ref _statusBannerKind, value);
    }

    public string JournalSummaryText
    {
        get => _journalSummaryText;
        private set => SetProperty(ref _journalSummaryText, value);
    }

    public string DataDirectoryPath => DeskSplitPaths.DefaultDataDirectory;

    public RestoreReport EndSessionForWindowClose()
    {
        var report = _sessionCoordinator.EndSessionAndRestore();
        SyncCoordinatorFlags();
        RefreshDiagnostics();
        return report;
    }

    private void EvaluateInitialSessionState()
    {
        SyncCoordinatorFlags();

        if (HasPendingRecovery)
        {
            var profileName = _sessionCoordinator.CurrentJournal?.ProfileName;
            var label = string.IsNullOrWhiteSpace(profileName) ? "a previous session" : $"profile \"{profileName}\"";
            SetBanner(
                $"Recovery available: Changes from {label} were not restored before DeskSplit last closed. Click \"Restore Previous Configuration\" to safely undo them.",
                "Warning");
        }
        else if (HasActiveSession)
        {
            var profileName = _sessionCoordinator.CurrentJournal?.ProfileName ?? "Current Profile";
            SetBanner($"Session active using \"{profileName}\". Click \"End Session & Restore\" when finished.", "Active");
        }
        else
        {
            SetBanner("Ready. DeskSplit only uses standard Windows user-mode APIs and records every change for safe rollback.", "Info");
        }
    }

    private void LoadProfiles(string? preferProfileId = null)
    {
        _profileStore.EnsureDefaultProfiles();
        var loaded = _profileStore.LoadProfiles();

        Profiles.Clear();
        foreach (var profile in loaded)
        {
            Profiles.Add(profile);
        }

        if (!string.IsNullOrWhiteSpace(preferProfileId))
        {
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == preferProfileId) ?? Profiles.FirstOrDefault();
        }
        else
        {
            SelectedProfile = Profiles.FirstOrDefault();
        }
    }

    private void RefreshAll()
    {
        try
        {
            RefreshAudio();
            RefreshVirtualDesktops();
            SyncCoordinatorFlags();
            RefreshDiagnostics();
        }
        catch (Exception ex)
        {
            _logger.Error("UI", "Failed to refresh DeskSplit live state.", ex);
            SetBanner($"Could not refresh some Windows information: {ex.Message}", "Error");
        }
    }

    private void RefreshAudio()
    {
        PlaybackDevices.Clear();
        foreach (var device in _audioService.GetPlaybackDevices())
        {
            PlaybackDevices.Add(device);
        }

        AppAudioSessions.Clear();
        var sessions = _audioService.GetAppAudioSessions();
        foreach (var session in sessions)
        {
            var rule = FindAudioRule(session.ProcessName);
            var item = new AudioSessionRuleItemViewModel(
                session,
                rule?.Action ?? AudioRuleAction.LeaveUntouched,
                rule?.TargetVolume ?? session.Volume,
                OnAudioRuleChanged);
            AppAudioSessions.Add(item);
        }
    }

    private void RefreshVirtualDesktops()
    {
        DesktopGroups.Clear();
        var groups = _virtualDesktopService.GetWindowsGroupedByDesktop();
        foreach (var group in groups)
        {
            var windowItems = group.Windows.Select(w =>
            {
                var rule = FindWindowRule(w.ProcessName);
                return new WindowRuleItemViewModel(
                    w,
                    rule?.Action ?? WindowRuleAction.LeaveUntouched,
                    OnWindowRuleChanged);
            });

            DesktopGroups.Add(new DesktopGroupItemViewModel(group, windowItems));
        }
    }

    private void RefreshDiagnostics()
    {
        JournalChanges.Clear();
        var journal = _sessionCoordinator.CurrentJournal ?? _journalStore.LoadActiveOrPendingJournal();
        if (journal is not null)
        {
            foreach (var change in journal.Changes)
            {
                JournalChanges.Add(change);
            }

            var statusLabel = journal.IsSessionActive ? "Active / Pending Recovery" : "Archived";
            JournalSummaryText = $"Profile: {journal.ProfileName}  |  Started: {journal.StartedAtUtc.ToLocalTime():g}  |  Status: {statusLabel}  |  Tracked changes: {journal.Changes.Count}";
        }
        else
        {
            JournalSummaryText = "No active or pending recovery journal. All settings are clean.";
        }

        RecentLogs.Clear();
        foreach (var entry in _logger.GetRecentEntries(200))
        {
            RecentLogs.Add(entry);
        }
    }

    private void SyncCoordinatorFlags()
    {
        HasActiveSession = _sessionCoordinator.HasActiveSession;
        HasPendingRecovery = _sessionCoordinator.HasPendingRecovery;
    }

    private AppAudioRule? FindAudioRule(string processName)
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        return SelectedProfile.AudioRules.FirstOrDefault(
            r => string.Equals(r.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
    }

    private AppWindowRule? FindWindowRule(string processName)
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        return SelectedProfile.WindowRules.FirstOrDefault(
            r => string.Equals(r.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
    }

    private void SyncRulesFromSelectedProfile()
    {
        foreach (var sessionVm in AppAudioSessions)
        {
            var rule = FindAudioRule(sessionVm.ProcessName);
            sessionVm.ApplyRuleSilently(
                rule?.Action ?? AudioRuleAction.LeaveUntouched,
                rule?.TargetVolume ?? sessionVm.Session.Volume);
        }

        foreach (var group in DesktopGroups)
        {
            foreach (var windowVm in group.Windows)
            {
                var rule = FindWindowRule(windowVm.ProcessName);
                windowVm.ApplyRuleSilently(rule?.Action ?? WindowRuleAction.LeaveUntouched);
            }
        }
    }

    private void OnAudioRuleChanged(string processName, AudioRuleAction action, float targetVolume)
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        SelectedProfile.AudioRules.RemoveAll(
            r => string.Equals(r.ProcessName, processName, StringComparison.OrdinalIgnoreCase));

        if (action != AudioRuleAction.LeaveUntouched)
        {
            SelectedProfile.AudioRules.Add(new AppAudioRule(processName, action, Math.Clamp(targetVolume, 0f, 1f)));
        }

        SelectedProfile.UpdatedAtUtc = DateTimeOffset.UtcNow;

        foreach (var sibling in AppAudioSessions.Where(
                     s => string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase)))
        {
            sibling.ApplyRuleSilently(action, targetVolume);
        }
    }

    private void OnWindowRuleChanged(string processName, WindowRuleAction action)
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        SelectedProfile.WindowRules.RemoveAll(
            r => string.Equals(r.ProcessName, processName, StringComparison.OrdinalIgnoreCase));

        if (action != WindowRuleAction.LeaveUntouched)
        {
            SelectedProfile.WindowRules.Add(new AppWindowRule(processName, action));
        }

        SelectedProfile.UpdatedAtUtc = DateTimeOffset.UtcNow;

        foreach (var group in DesktopGroups)
        {
            foreach (var sibling in group.Windows.Where(
                         w => string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase)))
            {
                sibling.ApplyRuleSilently(action);
            }
        }
    }

    private void CreateProfile()
    {
        var trimmed = NewProfileName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            SetBanner("Please enter a profile name before clicking Create Profile.", "Warning");
            return;
        }

        if (Profiles.Any(p => string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            SetBanner($"A profile named \"{trimmed}\" already exists. Choose a different name.", "Warning");
            return;
        }

        var profile = new SessionProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = trimmed,
            Description = "Custom DeskSplit workspace profile.",
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        _profileStore.SaveProfile(profile);
        NewProfileName = string.Empty;
        LoadProfiles(profile.Id);
        SetBanner($"Created and selected profile \"{profile.Name}\".", "Success");
    }

    private void SaveSelectedProfile()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        SelectedProfile.UpdatedAtUtc = DateTimeOffset.UtcNow;
        _profileStore.SaveProfile(SelectedProfile);
        RefreshDiagnostics();
        SetBanner($"Saved profile \"{SelectedProfile.Name}\" to local app data.", "Success");
    }

    private void DeleteProfile()
    {
        if (SelectedProfile is null || Profiles.Count <= 1 || HasActiveSession)
        {
            return;
        }

        var target = SelectedProfile;
        var confirm = MessageBox.Show(
            $"Delete profile \"{target.Name}\"? This only removes the saved DeskSplit profile.",
            "Delete Profile",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _profileStore.DeleteProfile(target.Id);
        LoadProfiles();
        SetBanner($"Deleted profile \"{target.Name}\".", "Info");
    }

    private void StartSession()
    {
        if (SelectedProfile is null || HasActiveSession)
        {
            return;
        }

        if (HasPendingRecovery)
        {
            var choice = MessageBox.Show(
                "DeskSplit detected un-restored changes from a previous session that did not close cleanly.\n\n" +
                "Would you like to restore those previous settings first? (Recommended)",
                "Pending Recovery Detected",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (choice == MessageBoxResult.Cancel)
            {
                return;
            }

            if (choice == MessageBoxResult.Yes)
            {
                RestorePreviousConfig();
                return;
            }
        }

        _profileStore.SaveProfile(SelectedProfile);
        var result = _sessionCoordinator.StartSession(SelectedProfile);

        RefreshAll();

        if (!result.Success)
        {
            SetBanner(result.Message, "Error");
            return;
        }

        if (result.IsSupportedLimitation)
        {
            SetBanner(result.Message, "Warning");
            return;
        }

        SetBanner(result.Message, "Active");
    }

    private void EndSession()
    {
        if (!HasActiveSession)
        {
            return;
        }

        var report = _sessionCoordinator.EndSessionAndRestore();
        RefreshAll();
        PresentRestoreReport("Session ended", report);
    }

    private void RestorePreviousConfig()
    {
        var report = _sessionCoordinator.RestorePreviousConfiguration();
        RefreshAll();
        PresentRestoreReport("Restore complete", report);
    }

    private void PresentRestoreReport(string prefix, RestoreReport report)
    {
        var summary =
            $"{prefix}: {report.RestoredCount} restored, " +
            $"{report.SkippedUserModifiedCount} kept (you changed them manually), " +
            $"{report.SkippedUnavailableCount} skipped (app closed), " +
            $"{report.FailedCount} failed.";

        SetBanner(summary, report.AllSucceeded ? "Success" : "Warning");

        if (report.Details.Count > 0 && (!report.AllSucceeded || report.SkippedUserModifiedCount > 0))
        {
            var preview = string.Join(Environment.NewLine, report.Details.Take(12));
            if (report.Details.Count > 12)
            {
                preview += $"{Environment.NewLine}...and {report.Details.Count - 12} more. See Profiles & Recovery for full details.";
            }

            MessageBox.Show(
                $"{summary}{Environment.NewLine}{Environment.NewLine}{preview}",
                "DeskSplit Restore Summary",
                MessageBoxButton.OK,
                report.AllSucceeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
    }

    private void OpenWindowsAppVolumeSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:apps-volume")
            {
                UseShellExecute = true
            });
            _logger.Info("UI", "Opened Windows App Volume and Device Preferences (ms-settings:apps-volume).");
        }
        catch (Exception ex)
        {
            _logger.Error("UI", "Failed to open ms-settings:apps-volume.", ex);
            SetBanner($"Could not open Windows Settings automatically: {ex.Message}", "Error");
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(DeskSplitPaths.DefaultDataDirectory);
            Process.Start(new ProcessStartInfo(DeskSplitPaths.DefaultDataDirectory)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Error("UI", "Failed to open DeskSplit data folder.", ex);
            SetBanner($"Could not open folder {DeskSplitPaths.DefaultDataDirectory}: {ex.Message}", "Error");
        }
    }

    private void ResetAppData()
    {
        if (HasActiveSession)
        {
            SetBanner("Please end your active session before resetting DeskSplit data.", "Warning");
            return;
        }

        var confirm = MessageBox.Show(
            $"This will delete all saved profiles, recovery journals, and logs inside:\n{DeskSplitPaths.DefaultDataDirectory}\n\n" +
            "Windows system settings and other apps are NOT affected, and default DeskSplit profiles will be recreated.\n\nContinue?",
            "Reset DeskSplit Local Data",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            var result = DeskSplitPaths.ResetAllDeskSplitData();
            if (!result.Success)
            {
                _logger.Warning("UI", $"ResetAppData returned failure: {result.Message}");
                SetBanner(result.Message, "Warning");
                return;
            }

            LoadProfiles();
            RefreshAll();
            SetBanner($"{result.Message} Default DeskSplit profiles have been recreated.", "Info");
        }
        catch (Exception ex)
        {
            _logger.Error("UI", "Failed to reset DeskSplit local data.", ex);
            SetBanner($"Could not reset all local files (some may still be in use): {ex.Message}", "Error");
        }
    }

    private void OnAudioTopologyChanged(object? sender, string reason)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            _logger.Info("AudioUI", $"Audio topology changed: {reason}");
            RefreshAudio();
        });
    }

    private void SetBanner(string text, string kind)
    {
        StatusBannerText = text;
        StatusBannerKind = kind;
    }

    private void RaiseCommandStates()
    {
        CreateProfileCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
        SaveProfileCommand.RaiseCanExecuteChanged();
        StartSessionCommand.RaiseCanExecuteChanged();
        EndSessionCommand.RaiseCanExecuteChanged();
        RestorePreviousConfigCommand.RaiseCanExecuteChanged();
        RefreshCommand.RaiseCanExecuteChanged();
        ResetAppDataCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _audioService.AudioTopologyChanged -= OnAudioTopologyChanged;
    }
}
