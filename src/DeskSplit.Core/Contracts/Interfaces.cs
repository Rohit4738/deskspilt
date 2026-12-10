namespace DeskSplit.Core.Contracts;

/// <summary>
/// Manages per-application audio sessions using documented user-mode WASAPI APIs.
/// </summary>
public interface IAudioControlService : IDisposable
{
    /// <summary>
    /// Fired when an audio playback device is added, removed, or changes state.
    /// </summary>
    event EventHandler<string>? AudioTopologyChanged;

    /// <summary>
    /// Lists active playback devices without modifying system defaults.
    /// </summary>
    IReadOnlyList<AudioDeviceInfo> GetPlaybackDevices();

    /// <summary>
    /// Lists active per-application audio sessions across active playback devices.
    /// </summary>
    IReadOnlyList<AppAudioSessionInfo> GetAppAudioSessions();

    /// <summary>
    /// Reads the current mute state of a specific app audio session, or null if gone/disconnected.
    /// </summary>
    bool? TryGetSessionMute(string sessionInstanceId);

    /// <summary>
    /// Reads the current scalar volume (0.0 to 1.0) of a specific app audio session, or null if gone.
    /// </summary>
    float? TryGetSessionVolume(string sessionInstanceId);

    /// <summary>
    /// Sets only the specified application's audio mute state.
    /// </summary>
    OperationResult SetSessionMute(string sessionInstanceId, bool mute);

    /// <summary>
    /// Sets only the specified application's audio scalar volume (0.0 to 1.0).
    /// </summary>
    OperationResult SetSessionVolume(string sessionInstanceId, float volume);
}

/// <summary>
/// Inspects Windows Virtual Desktops and manages non-destructive window state
/// using only documented user-mode Windows APIs.
/// </summary>
public interface IVirtualDesktopService
{
    /// <summary>
    /// Lists visible top-level application windows grouped by their Virtual Desktop ID.
    /// </summary>
    IReadOnlyList<VirtualDesktopGroup> GetWindowsGroupedByDesktop();

    /// <summary>
    /// Returns true if the window is currently minimized, false if not, or null if the handle is invalid.
    /// </summary>
    bool? TryGetWindowMinimized(nint windowHandle);

    /// <summary>
    /// Minimizes or restores a window safely without terminating its process.
    /// </summary>
    OperationResult SetWindowMinimized(nint windowHandle, bool minimize);

    /// <summary>
    /// Moves a window owned by DeskSplit itself to a target Virtual Desktop via IVirtualDesktopManager.
    /// Returns an explicit limitation result for third-party windows restricted by Windows.
    /// </summary>
    OperationResult TryMoveOwnWindowToDesktop(nint windowHandle, Guid targetDesktopId);

    /// <summary>
    /// Lists connected Windows monitors/displays using documented EnumDisplayMonitors / GetMonitorInfo APIs.
    /// </summary>
    IReadOnlyList<DisplayMonitorInfo> GetDisplays();

    /// <summary>
    /// Reads the current reversible bounds and state of a window, or null if invalid.
    /// </summary>
    WindowPlacementSnapshot? TryGetWindowPlacement(nint windowHandle);

    /// <summary>
    /// Safely moves a window onto the specified monitor's work area without terminating processes or installing drivers.
    /// </summary>
    OperationResult MoveWindowToDisplay(nint windowHandle, string monitorDeviceName);

    /// <summary>
    /// Restores a window back to its previously recorded bounds and state.
    /// </summary>
    OperationResult RestoreWindowPlacement(nint windowHandle, WindowPlacementSnapshot snapshot);

    /// <summary>
    /// Applies or removes documented Windows capture exclusion (WDA_EXCLUDEFROMCAPTURE) on a window
    /// owned by DeskSplit itself. Refuses third-party windows without DLL injection.
    /// </summary>
    OperationResult SetOwnWindowExcludeFromCapture(nint windowHandle, bool exclude);
}

/// <summary>
/// Persists and loads DeskSplit's local rollback journal inside %LocalAppData%\DeskSplit.
/// </summary>
public interface IRecoveryJournalStore
{
    RecoveryJournal? LoadActiveOrPendingJournal();
    void SaveJournal(RecoveryJournal journal);
    void ArchiveAndClearJournal(RecoveryJournal journal);
}

/// <summary>
/// Persists and loads user session profiles inside %LocalAppData%\DeskSplit.
/// </summary>
public interface IProfileStore
{
    IReadOnlyList<SessionProfile> LoadProfiles();
    void SaveProfile(SessionProfile profile);
    void DeleteProfile(string profileId);
    void EnsureDefaultProfiles();
}

/// <summary>
/// Coordinates starting a DeskSplit session, tracking changes before applying them,
/// rolling back safely on error, and restoring previous configuration without overwriting user edits.
/// </summary>
public interface ISessionCoordinator
{
    bool HasActiveSession { get; }
    bool HasPendingRecovery { get; }
    RecoveryJournal? CurrentJournal { get; }

    OperationResult StartSession(SessionProfile profile);
    RestoreReport EndSessionAndRestore();
    RestoreReport RestorePreviousConfiguration();
}

/// <summary>
/// Writes structured troubleshooting logs strictly to DeskSplit's local app data folder.
/// </summary>
public interface IDeskSplitLogger
{
    string LogDirectory { get; }
    IReadOnlyList<LogEntry> GetRecentEntries(int maxCount = 200);
    void Info(string category, string message);
    void Warning(string category, string message);
    void Error(string category, string message, Exception? ex = null);
}
