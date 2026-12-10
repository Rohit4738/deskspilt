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

public sealed record QuickDisplayOption(string Key, string Label, WindowRuleAction Action, string? MonitorDeviceName);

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
/// Main ViewModel driving DeskSplit's beginner-friendly Quick Split (Game + VLC),
/// audio routing verification, multi-display placement, profile, and recovery experience.
/// </summary>
public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private const string PlacementKeepKey = "KEEP";
    private const string PlacementMinimizeKey = "MINIMIZE";
    private const string PlacementLeaveKey = "LEAVE";

    private static readonly HashSet<string> SystemNoiseProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "DeskSplit",
        "explorer",
        "ApplicationFrameHost",
        "TextInputHost",
        "ShellExperienceHost",
        "SearchHost",
        "StartMenuExperienceHost",
        "SystemSettings",
        "Taskmgr",
        "svchost",
        "conhost",
        "steamwebhelper"
    };

    private static readonly HashSet<string> NonGameCommonApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "vlc",
        "chrome",
        "msedge",
        "firefox",
        "brave",
        "opera",
        "discord",
        "spotify",
        "ms-teams",
        "teams",
        "zoom",
        "slack",
        "code",
        "devenv",
        "notepad",
        "notepad++"
    };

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
    private string _statusBannerText = "Ready. Choose your two apps below or pick a profile, then start your split.";
    private string _statusBannerKind = "Info";
    private string _journalSummaryText = "No active or pending recovery journal.";

    private string _program1ProcessName = string.Empty;
    private string _selectedProgram1PlacementKey = PlacementKeepKey;
    private string _program1StatusText = "Enter or pick a game / app name above (for example: steam).";
    private string _program1StatusTone = "Muted";

    private string _program2ProcessName = "vlc";
    private string? _selectedHeadphonesDeviceId;
    private string _selectedProgram2PlacementKey = PlacementLeaveKey;
    private bool _keepProgram2Audible = true;
    private string _program2AudioRoutingState = "NoSession";
    private string _program2AudioStatusTitle = "Waiting for active audio from VLC";
    private string _program2AudioStatusDetail = "Start playing a video in VLC and click Refresh to verify it outputs to your Headphones.";
    private string _program2OpenMixerButtonText = "Open Windows Sound Mixer (Send VLC → Headphones)";
    private string _program2WindowStatusText = "No window detected yet";

    private PrivatePlayerWindow? _privatePlayerWindow;
    private string _privatePlayerAudioHintState = "None";
    private string _privatePlayerAudioHintTitle = string.Empty;
    private string _privatePlayerAudioHintDetail = string.Empty;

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
            new WindowActionOption(WindowRuleAction.RestoreVisible, "Restore Visible", "Bring this window back up if it was minimized."),
            new WindowActionOption(WindowRuleAction.MoveToMonitor, "Move to Display", "Move this window to the display configured in your profile.")
        };

        Profiles = new ObservableCollection<SessionProfile>();
        PlaybackDevices = new ObservableCollection<AudioDeviceInfo>();
        AppAudioSessions = new ObservableCollection<AudioSessionRuleItemViewModel>();
        Displays = new ObservableCollection<DisplayMonitorInfo>();
        DesktopGroups = new ObservableCollection<DesktopGroupItemViewModel>();
        AvailableProcessNames = new ObservableCollection<string>();
        Program1PlacementOptions = new ObservableCollection<QuickDisplayOption>();
        Program2PlacementOptions = new ObservableCollection<QuickDisplayOption>();
        JournalChanges = new ObservableCollection<TrackedChangeRecord>();
        RecentLogs = new ObservableCollection<LogEntry>();

        CreateProfileCommand = new RelayCommand(CreateProfile);
        DeleteProfileCommand = new RelayCommand(DeleteProfile, () => SelectedProfile is not null && Profiles.Count > 1 && !HasActiveSession);
        SaveProfileCommand = new RelayCommand(SaveSelectedProfile, () => SelectedProfile is not null);

        StartQuickSplitCommand = new RelayCommand(
            StartQuickSplit,
            () => !HasActiveSession
                  && SelectedProfile is not null
                  && (!string.IsNullOrWhiteSpace(Program1ProcessName) || !string.IsNullOrWhiteSpace(Program2ProcessName)));
        StartSessionCommand = new RelayCommand(StartSession, () => !HasActiveSession && SelectedProfile is not null);
        EndSessionCommand = new RelayCommand(EndSession, () => HasActiveSession);
        RestorePreviousConfigCommand = new RelayCommand(
            RestorePreviousConfig,
            () => HasActiveSession || HasPendingRecovery);
        RefreshCommand = new RelayCommand(RefreshAll);

        OpenWindowsAppVolumeCommand = new RelayCommand(OpenWindowsAppVolumeSettings);
        OpenPrivatePlayerCommand = new RelayCommand(OpenPrivatePlayer);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        ResetAppDataCommand = new RelayCommand(ResetAppData, () => !HasActiveSession);

        _audioService.AudioTopologyChanged += OnAudioTopologyChanged;

        LoadProfiles();
        RefreshAll();
        AutoPickInitialProgram1();
        SyncQuickSplitFromSelectedProfile();
        UpdateQuickSplitLiveStatus();
        EvaluateInitialSessionState();
    }

    public IReadOnlyList<AudioActionOption> AvailableAudioActions { get; }
    public IReadOnlyList<WindowActionOption> AvailableWindowActions { get; }

    public ObservableCollection<SessionProfile> Profiles { get; }
    public ObservableCollection<AudioDeviceInfo> PlaybackDevices { get; }
    public ObservableCollection<AudioSessionRuleItemViewModel> AppAudioSessions { get; }
    public ObservableCollection<DisplayMonitorInfo> Displays { get; }
    public ObservableCollection<DesktopGroupItemViewModel> DesktopGroups { get; }
    public ObservableCollection<string> AvailableProcessNames { get; }
    public ObservableCollection<QuickDisplayOption> Program1PlacementOptions { get; }
    public ObservableCollection<QuickDisplayOption> Program2PlacementOptions { get; }
    public ObservableCollection<TrackedChangeRecord> JournalChanges { get; }
    public ObservableCollection<LogEntry> RecentLogs { get; }

    public RelayCommand CreateProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public RelayCommand StartQuickSplitCommand { get; }
    public RelayCommand StartSessionCommand { get; }
    public RelayCommand EndSessionCommand { get; }
    public RelayCommand RestorePreviousConfigCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand OpenWindowsAppVolumeCommand { get; }
    public RelayCommand OpenPrivatePlayerCommand { get; }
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
                SyncQuickSplitFromSelectedProfile();
                UpdateQuickSplitLiveStatus();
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

    public bool IsSingleDisplay => Displays.Count < 2;

    public string DisplayCountSummaryText => Displays.Count == 1
        ? "1 screen detected"
        : $"{Displays.Count} screens detected";

    public string Program1ProcessName
    {
        get => _program1ProcessName;
        set
        {
            if (SetProperty(ref _program1ProcessName, value ?? string.Empty))
            {
                UpdateQuickSplitLiveStatus();
                RaiseCommandStates();
            }
        }
    }

    public string SelectedProgram1PlacementKey
    {
        get => _selectedProgram1PlacementKey;
        set => SetProperty(ref _selectedProgram1PlacementKey, value ?? PlacementKeepKey);
    }

    public string Program1StatusText
    {
        get => _program1StatusText;
        private set => SetProperty(ref _program1StatusText, value);
    }

    /// <summary>
    /// Visual tone for Program 1 live status: "Success", "Info", or "Muted".
    /// </summary>
    public string Program1StatusTone
    {
        get => _program1StatusTone;
        private set => SetProperty(ref _program1StatusTone, value);
    }

    public string Program2ProcessName
    {
        get => _program2ProcessName;
        set
        {
            if (SetProperty(ref _program2ProcessName, value ?? string.Empty))
            {
                UpdateQuickSplitLiveStatus();
                RaiseCommandStates();
            }
        }
    }

    public string? SelectedHeadphonesDeviceId
    {
        get => _selectedHeadphonesDeviceId;
        set
        {
            if (SetProperty(ref _selectedHeadphonesDeviceId, value))
            {
                OnPropertyChanged(nameof(SelectedHeadphonesDeviceName));
                UpdateQuickSplitLiveStatus();
            }
        }
    }

    public string SelectedHeadphonesDeviceName =>
        PlaybackDevices.FirstOrDefault(d => string.Equals(d.DeviceId, SelectedHeadphonesDeviceId, StringComparison.OrdinalIgnoreCase))?.FriendlyName
        ?? "Headphones";

    public string SelectedProgram2PlacementKey
    {
        get => _selectedProgram2PlacementKey;
        set => SetProperty(ref _selectedProgram2PlacementKey, value ?? PlacementLeaveKey);
    }

    public bool KeepProgram2Audible
    {
        get => _keepProgram2Audible;
        set => SetProperty(ref _keepProgram2Audible, value);
    }

    /// <summary>
    /// Live audio verification state for Program 2: "Matched", "Mismatch", or "NoSession".
    /// </summary>
    public string Program2AudioRoutingState
    {
        get => _program2AudioRoutingState;
        private set => SetProperty(ref _program2AudioRoutingState, value);
    }

    public string Program2AudioStatusTitle
    {
        get => _program2AudioStatusTitle;
        private set => SetProperty(ref _program2AudioStatusTitle, value);
    }

    public string Program2AudioStatusDetail
    {
        get => _program2AudioStatusDetail;
        private set => SetProperty(ref _program2AudioStatusDetail, value);
    }

    public string Program2OpenMixerButtonText
    {
        get => _program2OpenMixerButtonText;
        private set => SetProperty(ref _program2OpenMixerButtonText, value);
    }

    public string Program2WindowStatusText
    {
        get => _program2WindowStatusText;
        private set => SetProperty(ref _program2WindowStatusText, value);
    }

    public bool IsPrivatePlayerOpen => _privatePlayerWindow is not null;

    /// <summary>
    /// Live audio routing hint state for DeskSplit's Capture-Hidden Private Player:
    /// "None", "Waiting", "Matched", or "Mismatch".
    /// </summary>
    public string PrivatePlayerAudioHintState
    {
        get => _privatePlayerAudioHintState;
        private set
        {
            if (SetProperty(ref _privatePlayerAudioHintState, value))
            {
                OnPropertyChanged(nameof(ShowPrivatePlayerAudioHint));
            }
        }
    }

    public bool ShowPrivatePlayerAudioHint =>
        !string.Equals(_privatePlayerAudioHintState, "None", StringComparison.Ordinal);

    public string PrivatePlayerAudioHintTitle
    {
        get => _privatePlayerAudioHintTitle;
        private set => SetProperty(ref _privatePlayerAudioHintTitle, value);
    }

    public string PrivatePlayerAudioHintDetail
    {
        get => _privatePlayerAudioHintDetail;
        private set => SetProperty(ref _privatePlayerAudioHintDetail, value);
    }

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
            RefreshDisplays();
            RefreshVirtualDesktops();
            RefreshAvailableProcessNames();
            UpdateQuickSplitLiveStatus();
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
        var previousHeadphonesId = _selectedHeadphonesDeviceId;

        PlaybackDevices.Clear();
        foreach (var device in _audioService.GetPlaybackDevices())
        {
            PlaybackDevices.Add(device);
        }

        if (!string.IsNullOrWhiteSpace(previousHeadphonesId) &&
            PlaybackDevices.Any(d => string.Equals(d.DeviceId, previousHeadphonesId, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedHeadphonesDeviceId = previousHeadphonesId;
            OnPropertyChanged(nameof(SelectedHeadphonesDeviceId));
            OnPropertyChanged(nameof(SelectedHeadphonesDeviceName));
        }
        else
        {
            AutoPickHeadphonesDevice();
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

    private void RefreshDisplays()
    {
        var previousP1Key = _selectedProgram1PlacementKey;
        var previousP2Key = _selectedProgram2PlacementKey;

        Displays.Clear();
        foreach (var display in _virtualDesktopService.GetDisplays())
        {
            Displays.Add(display);
        }

        OnPropertyChanged(nameof(IsSingleDisplay));
        OnPropertyChanged(nameof(DisplayCountSummaryText));

        Program1PlacementOptions.Clear();
        foreach (var display in Displays)
        {
            var label = display.IsPrimary
                ? $"{display.FriendlyLabel} ({display.WorkAreaWidth}×{display.WorkAreaHeight}) — Recommended for Game"
                : $"Move to {display.FriendlyLabel} ({display.WorkAreaWidth}×{display.WorkAreaHeight})";
            Program1PlacementOptions.Add(new QuickDisplayOption(
                display.DeviceName,
                label,
                WindowRuleAction.MoveToMonitor,
                display.DeviceName));
        }
        Program1PlacementOptions.Add(new QuickDisplayOption(
            PlacementKeepKey,
            "Keep current position",
            WindowRuleAction.LeaveUntouched,
            null));

        Program2PlacementOptions.Clear();
        foreach (var display in Displays)
        {
            var label = display.IsPrimary
                ? $"Move to {display.FriendlyLabel} ({display.WorkAreaWidth}×{display.WorkAreaHeight})"
                : $"Move to {display.FriendlyLabel} ({display.WorkAreaWidth}×{display.WorkAreaHeight}) — Recommended 2nd Screen";
            Program2PlacementOptions.Add(new QuickDisplayOption(
                display.DeviceName,
                label,
                WindowRuleAction.MoveToMonitor,
                display.DeviceName));
        }
        Program2PlacementOptions.Add(new QuickDisplayOption(
            PlacementMinimizeKey,
            "Minimize during session",
            WindowRuleAction.MinimizeDuringSession,
            null));
        Program2PlacementOptions.Add(new QuickDisplayOption(
            PlacementLeaveKey,
            "Leave window where it is",
            WindowRuleAction.LeaveUntouched,
            null));

        if (!string.IsNullOrWhiteSpace(previousP1Key) &&
            Program1PlacementOptions.Any(o => string.Equals(o.Key, previousP1Key, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedProgram1PlacementKey = previousP1Key;
        }
        else
        {
            var primary = Displays.FirstOrDefault(d => d.IsPrimary) ?? Displays.FirstOrDefault();
            SelectedProgram1PlacementKey = primary?.DeviceName ?? PlacementKeepKey;
        }

        if (!string.IsNullOrWhiteSpace(previousP2Key) &&
            Program2PlacementOptions.Any(o => string.Equals(o.Key, previousP2Key, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedProgram2PlacementKey = previousP2Key;
        }
        else
        {
            var secondary = Displays.FirstOrDefault(d => !d.IsPrimary);
            SelectedProgram2PlacementKey = secondary?.DeviceName ?? PlacementLeaveKey;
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

    private void RefreshAvailableProcessNames()
    {
        // Preserve editable ComboBox text across ItemsSource updates.
        var currentP1 = _program1ProcessName;
        var currentP2 = _program2ProcessName;

        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var session in AppAudioSessions)
        {
            if (session.IsSystemSoundSession)
            {
                continue;
            }

            var normalized = NormalizeProcessName(session.ProcessName);
            if (!string.IsNullOrWhiteSpace(normalized) && !string.Equals(normalized, "DeskSplit", StringComparison.OrdinalIgnoreCase))
            {
                discovered.Add(normalized);
            }
        }

        foreach (var window in DesktopGroups.SelectMany(g => g.Windows))
        {
            var normalized = NormalizeProcessName(window.ProcessName);
            if (!string.IsNullOrWhiteSpace(normalized) && !string.Equals(normalized, "DeskSplit", StringComparison.OrdinalIgnoreCase))
            {
                discovered.Add(normalized);
            }
        }

        AvailableProcessNames.Clear();
        foreach (var name in discovered.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            AvailableProcessNames.Add(name);
        }

        _program1ProcessName = currentP1;
        _program2ProcessName = currentP2;
        OnPropertyChanged(nameof(Program1ProcessName));
        OnPropertyChanged(nameof(Program2ProcessName));
    }

    private void AutoPickHeadphonesDevice()
    {
        var preferred = PlaybackDevices.FirstOrDefault(d =>
                            d.FriendlyName.Contains("Headphone", StringComparison.OrdinalIgnoreCase) ||
                            d.FriendlyName.Contains("Headset", StringComparison.OrdinalIgnoreCase) ||
                            d.FriendlyName.Contains("Earphone", StringComparison.OrdinalIgnoreCase) ||
                            d.FriendlyName.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
                            d.FriendlyName.Contains("Buds", StringComparison.OrdinalIgnoreCase))
                        ?? PlaybackDevices.FirstOrDefault(d =>
                            !d.FriendlyName.Contains("Steam Streaming", StringComparison.OrdinalIgnoreCase))
                        ?? PlaybackDevices.FirstOrDefault();

        _selectedHeadphonesDeviceId = preferred?.DeviceId;
        OnPropertyChanged(nameof(SelectedHeadphonesDeviceId));
        OnPropertyChanged(nameof(SelectedHeadphonesDeviceName));
    }

    private void AutoPickInitialProgram1()
    {
        if (!string.IsNullOrWhiteSpace(_program1ProcessName))
        {
            return;
        }

        var profileMatch = SelectedProfile?.AudioRules
            .Select(r => NormalizeProcessName(r.ProcessName))
            .FirstOrDefault(name =>
                !string.IsNullOrWhiteSpace(name) &&
                !string.Equals(name, NormalizeProcessName(Program2ProcessName), StringComparison.OrdinalIgnoreCase) &&
                !NonGameCommonApps.Contains(name));

        if (!string.IsNullOrWhiteSpace(profileMatch))
        {
            Program1ProcessName = profileMatch;
            return;
        }

        var activeGameAudio = AppAudioSessions
            .Where(s => !s.IsSystemSoundSession)
            .Select(s => NormalizeProcessName(s.ProcessName))
            .FirstOrDefault(name =>
                !string.IsNullOrWhiteSpace(name) &&
                !SystemNoiseProcesses.Contains(name) &&
                !NonGameCommonApps.Contains(name));

        if (!string.IsNullOrWhiteSpace(activeGameAudio))
        {
            Program1ProcessName = activeGameAudio;
            return;
        }

        var steamProcess = AvailableProcessNames.FirstOrDefault(
            n => string.Equals(n, "steam", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(steamProcess))
        {
            Program1ProcessName = steamProcess;
        }
    }

    private void SyncQuickSplitFromSelectedProfile()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var p2Normalized = NormalizeProcessName(Program2ProcessName);
        if (!string.IsNullOrWhiteSpace(p2Normalized))
        {
            var p2Audio = FindAudioRule(p2Normalized);
            if (p2Audio is not null)
            {
                KeepProgram2Audible = p2Audio.Action != AudioRuleAction.MuteDuringSession;
            }

            var p2Window = FindWindowRule(p2Normalized);
            if (p2Window is not null)
            {
                ApplyWindowRuleToProgram2Placement(p2Window);
            }
        }

        var p1Normalized = NormalizeProcessName(Program1ProcessName);
        if (!string.IsNullOrWhiteSpace(p1Normalized))
        {
            var p1Window = FindWindowRule(p1Normalized);
            if (p1Window is not null)
            {
                ApplyWindowRuleToProgram1Placement(p1Window);
            }
        }
    }

    private void ApplyWindowRuleToProgram1Placement(AppWindowRule rule)
    {
        if (rule.Action == WindowRuleAction.MoveToMonitor &&
            !string.IsNullOrWhiteSpace(rule.TargetMonitorDeviceName) &&
            Program1PlacementOptions.Any(o => string.Equals(o.Key, rule.TargetMonitorDeviceName, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedProgram1PlacementKey = rule.TargetMonitorDeviceName;
        }
        else if (rule.Action == WindowRuleAction.LeaveUntouched)
        {
            SelectedProgram1PlacementKey = PlacementKeepKey;
        }
    }

    private void ApplyWindowRuleToProgram2Placement(AppWindowRule rule)
    {
        if (rule.Action == WindowRuleAction.MoveToMonitor &&
            !string.IsNullOrWhiteSpace(rule.TargetMonitorDeviceName) &&
            Program2PlacementOptions.Any(o => string.Equals(o.Key, rule.TargetMonitorDeviceName, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedProgram2PlacementKey = rule.TargetMonitorDeviceName;
        }
        else if (rule.Action == WindowRuleAction.MinimizeDuringSession)
        {
            SelectedProgram2PlacementKey = PlacementMinimizeKey;
        }
        else if (rule.Action == WindowRuleAction.LeaveUntouched)
        {
            SelectedProgram2PlacementKey = PlacementLeaveKey;
        }
    }

    private void UpdateQuickSplitLiveStatus()
    {
        UpdateProgram1LiveStatus();
        UpdateProgram2LiveStatus();
    }

    private void UpdateProgram1LiveStatus()
    {
        var p1 = NormalizeProcessName(Program1ProcessName);
        if (string.IsNullOrWhiteSpace(p1))
        {
            Program1StatusText = "Type or select your game / streamed app name above (without .exe).";
            Program1StatusTone = "Muted";
            return;
        }

        var audioMatches = AppAudioSessions
            .Where(s => !s.IsSystemSoundSession && ProcessMatches(s.ProcessName, p1))
            .ToList();

        var windowMatches = DesktopGroups
            .SelectMany(g => g.Windows)
            .Where(w => ProcessMatches(w.ProcessName, p1))
            .ToList();

        if (audioMatches.Count > 0)
        {
            var devices = string.Join(", ", audioMatches.Select(s => s.DeviceFriendlyName).Distinct());
            Program1StatusText = $"Running • Audio playing on: {devices}";
            Program1StatusTone = "Success";
        }
        else if (windowMatches.Count > 0)
        {
            var windowWord = windowMatches.Count == 1 ? "window" : "windows";
            Program1StatusText = $"Running ({windowMatches.Count} {windowWord} open) • No active audio detected yet";
            Program1StatusTone = "Info";
        }
        else
        {
            Program1StatusText = $"\"{p1}\" is not currently detected running (rules will apply if it is open when you start).";
            Program1StatusTone = "Muted";
        }
    }

    private void UpdateProgram2LiveStatus()
    {
        var p2 = NormalizeProcessName(Program2ProcessName);
        var appLabel = string.IsNullOrWhiteSpace(p2) ? "App" : GetFriendlyAppLabel(p2);
        var targetDeviceName = SelectedHeadphonesDeviceName;

        Program2OpenMixerButtonText = $"Open Windows Sound Mixer (Send {appLabel} → Headphones)";

        if (string.IsNullOrWhiteSpace(p2))
        {
            Program2AudioRoutingState = "NoSession";
            Program2AudioStatusTitle = "Choose a companion app (such as vlc)";
            Program2AudioStatusDetail = "Once selected, play audio in the app and click Refresh to verify it goes only to your Headphones.";
            Program2WindowStatusText = "No app selected";
            UpdatePrivatePlayerAudioHint(p2, targetDeviceName, !string.IsNullOrWhiteSpace(SelectedHeadphonesDeviceId));
            return;
        }

        var windowCount = DesktopGroups
            .SelectMany(g => g.Windows)
            .Count(w => ProcessMatches(w.ProcessName, p2));
        Program2WindowStatusText = windowCount > 0
            ? $"Window open ({windowCount}) • Ready for placement"
            : $"No \"{p2}\" window open right now";

        var audioMatches = AppAudioSessions
            .Where(s => !s.IsSystemSoundSession && ProcessMatches(s.ProcessName, p2))
            .ToList();

        bool hasSelectedDevice = !string.IsNullOrWhiteSpace(SelectedHeadphonesDeviceId);

        if (audioMatches.Count == 0)
        {
            Program2AudioRoutingState = "NoSession";
            Program2AudioStatusTitle = $"No active audio session detected for {appLabel}";
            Program2AudioStatusDetail = $"Start playing a video in {appLabel} and click Refresh to verify it outputs to your Headphones.";
            UpdatePrivatePlayerAudioHint(p2, targetDeviceName, hasSelectedDevice);
            return;
        }

        bool allOnSelectedHeadphones = hasSelectedDevice && audioMatches.All(
            s => string.Equals(s.DeviceId, SelectedHeadphonesDeviceId, StringComparison.OrdinalIgnoreCase));

        if (allOnSelectedHeadphones)
        {
            Program2AudioRoutingState = "Matched";
            Program2AudioStatusTitle = $"✓ {appLabel} audio is going ONLY to {targetDeviceName}";
            Program2AudioStatusDetail = "Safe for phone streaming: Steam Link only captures your game/default stream, not your Headphones.";
        }
        else
        {
            var actualDevices = string.Join(", ", audioMatches.Select(s => s.DeviceFriendlyName).Distinct());
            Program2AudioRoutingState = "Mismatch";
            Program2AudioStatusTitle = $"⚠ {appLabel} is playing on {actualDevices} (not {targetDeviceName})";
            Program2AudioStatusDetail = $"In Windows Settings, set {appLabel}'s Output to \"{targetDeviceName}\" so Steam Link on your phone doesn't hear it.";
        }

        UpdatePrivatePlayerAudioHint(p2, targetDeviceName, hasSelectedDevice);
    }

    private void UpdatePrivatePlayerAudioHint(string normalizedProgram2, string targetDeviceName, bool hasSelectedDevice)
    {
        if (ProcessMatches(normalizedProgram2, "DeskSplit"))
        {
            PrivatePlayerAudioHintState = "None";
            PrivatePlayerAudioHintTitle = string.Empty;
            PrivatePlayerAudioHintDetail = string.Empty;
            return;
        }

        var deskSplitAudioMatches = AppAudioSessions
            .Where(s => !s.IsSystemSoundSession && ProcessMatches(s.ProcessName, "DeskSplit"))
            .ToList();

        if (deskSplitAudioMatches.Count > 0)
        {
            bool allOnHeadphones = hasSelectedDevice && deskSplitAudioMatches.All(
                s => string.Equals(s.DeviceId, SelectedHeadphonesDeviceId, StringComparison.OrdinalIgnoreCase));

            if (allOnHeadphones)
            {
                PrivatePlayerAudioHintState = "Matched";
                PrivatePlayerAudioHintTitle = $"✓ Private Player (DeskSplit) audio is going ONLY to {targetDeviceName}";
                PrivatePlayerAudioHintDetail = "Safe for phone streaming: Steam Link only captures your game/default stream, not your Headphones.";
            }
            else
            {
                var actualDevices = string.Join(", ", deskSplitAudioMatches.Select(s => s.DeviceFriendlyName).Distinct());
                PrivatePlayerAudioHintState = "Mismatch";
                PrivatePlayerAudioHintTitle = $"⚠ Private Player (DeskSplit) is playing on {actualDevices} (not {targetDeviceName})";
                PrivatePlayerAudioHintDetail = $"Click \"Open Windows Sound Mixer\" and set DeskSplit's Output to \"{targetDeviceName}\" so Steam Link on your phone doesn't hear it.";
            }

            return;
        }

        if (IsPrivatePlayerOpen)
        {
            PrivatePlayerAudioHintState = "Waiting";
            PrivatePlayerAudioHintTitle = "Private Player is open — waiting for video audio";
            PrivatePlayerAudioHintDetail = $"Start playing a video in the Private Player, then click Refresh to verify DeskSplit outputs to {targetDeviceName}.";
            return;
        }

        PrivatePlayerAudioHintState = "None";
        PrivatePlayerAudioHintTitle = string.Empty;
        PrivatePlayerAudioHintDetail = string.Empty;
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
            r => ProcessMatches(r.ProcessName, processName));
    }

    private AppWindowRule? FindWindowRule(string processName)
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        return SelectedProfile.WindowRules.FirstOrDefault(
            r => ProcessMatches(r.ProcessName, processName));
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
            r => ProcessMatches(r.ProcessName, processName));

        if (action != AudioRuleAction.LeaveUntouched)
        {
            SelectedProfile.AudioRules.Add(new AppAudioRule(processName, action, Math.Clamp(targetVolume, 0f, 1f)));
        }

        SelectedProfile.UpdatedAtUtc = DateTimeOffset.UtcNow;

        foreach (var sibling in AppAudioSessions.Where(s => ProcessMatches(s.ProcessName, processName)))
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

        var existingRule = FindWindowRule(processName);
        var preservedMonitor = action == WindowRuleAction.MoveToMonitor
            ? existingRule?.TargetMonitorDeviceName ?? Displays.FirstOrDefault(d => !d.IsPrimary)?.DeviceName ?? Displays.FirstOrDefault()?.DeviceName
            : null;

        SelectedProfile.WindowRules.RemoveAll(
            r => ProcessMatches(r.ProcessName, processName));

        if (action != WindowRuleAction.LeaveUntouched)
        {
            SelectedProfile.WindowRules.Add(new AppWindowRule(processName, action, preservedMonitor));
        }

        SelectedProfile.UpdatedAtUtc = DateTimeOffset.UtcNow;

        foreach (var group in DesktopGroups)
        {
            foreach (var sibling in group.Windows.Where(w => ProcessMatches(w.ProcessName, processName)))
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

    private void StartQuickSplit()
    {
        if (SelectedProfile is null || HasActiveSession)
        {
            return;
        }

        var p1 = NormalizeProcessName(Program1ProcessName);
        var p2 = NormalizeProcessName(Program2ProcessName);

        if (string.IsNullOrWhiteSpace(p1) && string.IsNullOrWhiteSpace(p2))
        {
            SetBanner("Enter or pick at least one app in Quick Split before starting.", "Warning");
            return;
        }

        if (!string.IsNullOrWhiteSpace(p1) &&
            !string.IsNullOrWhiteSpace(p2) &&
            string.Equals(p1, p2, StringComparison.OrdinalIgnoreCase))
        {
            SetBanner("Program 1 and Program 2 cannot be the same app. Please choose two different apps.", "Warning");
            return;
        }

        // Normalize displayed names without .exe so rules match process names cleanly.
        Program1ProcessName = p1;
        Program2ProcessName = p2;

        if (!string.IsNullOrWhiteSpace(p1))
        {
            UpsertQuickSplitRules(p1, keepAudible: true, SelectedProgram1PlacementKey, Program1PlacementOptions);
        }

        if (!string.IsNullOrWhiteSpace(p2))
        {
            UpsertQuickSplitRules(p2, keepAudible: KeepProgram2Audible, SelectedProgram2PlacementKey, Program2PlacementOptions);
        }

        SelectedProfile.UpdatedAtUtc = DateTimeOffset.UtcNow;
        SyncRulesFromSelectedProfile();
        StartSession();
    }

    private void UpsertQuickSplitRules(
        string processName,
        bool keepAudible,
        string selectedPlacementKey,
        IEnumerable<QuickDisplayOption> placementOptions)
    {
        if (SelectedProfile is null)
        {
            return;
        }

        SelectedProfile.AudioRules.RemoveAll(r => ProcessMatches(r.ProcessName, processName));
        if (keepAudible)
        {
            SelectedProfile.AudioRules.Add(new AppAudioRule(processName, AudioRuleAction.KeepAudible, 1.0f));
        }

        SelectedProfile.WindowRules.RemoveAll(r => ProcessMatches(r.ProcessName, processName));
        var placement = placementOptions.FirstOrDefault(
            o => string.Equals(o.Key, selectedPlacementKey, StringComparison.OrdinalIgnoreCase));

        if (placement is not null && placement.Action != WindowRuleAction.LeaveUntouched)
        {
            SelectedProfile.WindowRules.Add(new AppWindowRule(
                processName,
                placement.Action,
                placement.MonitorDeviceName));
        }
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
                preview += $"{Environment.NewLine}...and {report.Details.Count - 12} more. See Profiles, Recovery & Safety for full details.";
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

    private void OpenPrivatePlayer()
    {
        if (_privatePlayerWindow is not null)
        {
            if (_privatePlayerWindow.WindowState == WindowState.Minimized)
            {
                _privatePlayerWindow.WindowState = WindowState.Normal;
            }

            _privatePlayerWindow.Show();
            _privatePlayerWindow.Activate();
            return;
        }

        var playerWindow = new PrivatePlayerWindow(_virtualDesktopService, _logger);
        playerWindow.Closed += OnPrivatePlayerWindowClosed;
        _privatePlayerWindow = playerWindow;
        OnPropertyChanged(nameof(IsPrivatePlayerOpen));
        UpdateQuickSplitLiveStatus();

        playerWindow.Show();
        _logger.Info("UI", "Opened Capture-Hidden Private Player window.");
    }

    private void OnPrivatePlayerWindowClosed(object? sender, EventArgs e)
    {
        if (_privatePlayerWindow is not null)
        {
            _privatePlayerWindow.Closed -= OnPrivatePlayerWindowClosed;
            _privatePlayerWindow = null;
            OnPropertyChanged(nameof(IsPrivatePlayerOpen));
            UpdateQuickSplitLiveStatus();
        }
    }

    public void ClosePrivatePlayerWindow()
    {
        var window = _privatePlayerWindow;
        if (window is null)
        {
            return;
        }

        _privatePlayerWindow = null;
        window.Closed -= OnPrivatePlayerWindowClosed;
        OnPropertyChanged(nameof(IsPrivatePlayerOpen));

        try
        {
            if (!window.Dispatcher.HasShutdownStarted && window.Dispatcher.CheckAccess())
            {
                window.Close();
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("UI", $"Could not close Private Player window cleanly: {ex.Message}");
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
            RefreshAvailableProcessNames();
            UpdateQuickSplitLiveStatus();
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
        StartQuickSplitCommand.RaiseCanExecuteChanged();
        StartSessionCommand.RaiseCanExecuteChanged();
        EndSessionCommand.RaiseCanExecuteChanged();
        RestorePreviousConfigCommand.RaiseCanExecuteChanged();
        RefreshCommand.RaiseCanExecuteChanged();
        ResetAppDataCommand.RaiseCanExecuteChanged();
    }

    private static string NormalizeProcessName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        var trimmed = rawName.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4].Trim();
        }

        return trimmed;
    }

    private static bool ProcessMatches(string? left, string? right)
    {
        var a = NormalizeProcessName(left);
        var b = NormalizeProcessName(right);
        return !string.IsNullOrWhiteSpace(a)
               && !string.IsNullOrWhiteSpace(b)
               && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetFriendlyAppLabel(string normalizedProcessName)
    {
        if (string.Equals(normalizedProcessName, "vlc", StringComparison.OrdinalIgnoreCase))
        {
            return "VLC";
        }

        return normalizedProcessName;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _audioService.AudioTopologyChanged -= OnAudioTopologyChanged;
        ClosePrivatePlayerWindow();
    }
}
