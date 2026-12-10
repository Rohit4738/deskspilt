namespace DeskSplit.Core.Contracts;

/// <summary>
/// Represents an active Windows audio playback device discovered via documented WASAPI APIs.
/// </summary>
public sealed record AudioDeviceInfo(
    string DeviceId,
    string FriendlyName,
    bool IsDefaultPlaybackDevice,
    bool IsActive);

/// <summary>
/// Represents an active per-application audio session on a playback device.
/// </summary>
public sealed record AppAudioSessionInfo(
    string SessionInstanceId,
    string DeviceId,
    string DeviceFriendlyName,
    int ProcessId,
    string ProcessName,
    string DisplayName,
    float Volume,
    bool IsMuted,
    bool IsSystemSoundSession);

/// <summary>
/// Safe per-application audio action applied during a DeskSplit session.
/// DeskSplit never changes the system default playback device or disables devices.
/// </summary>
public enum AudioRuleAction
{
    LeaveUntouched = 0,
    KeepAudible = 1,
    MuteDuringSession = 2,
    SetSessionVolume = 3
}

/// <summary>
/// Saved audio preference for a specific application inside a DeskSplit profile.
/// </summary>
public sealed record AppAudioRule(
    string ProcessName,
    AudioRuleAction Action,
    float TargetVolume = 1.0f);

/// <summary>
/// Safe non-destructive window action for a DeskSplit session.
/// </summary>
public enum WindowRuleAction
{
    LeaveUntouched = 0,
    MinimizeDuringSession = 1,
    RestoreVisible = 2,
    MoveToMonitor = 3
}

/// <summary>
/// Represents an active Windows monitor/display discovered via documented Win32 APIs.
/// </summary>
public sealed record DisplayMonitorInfo(
    string DeviceName,
    int Index,
    string FriendlyLabel,
    bool IsPrimary,
    int WorkAreaLeft,
    int WorkAreaTop,
    int WorkAreaWidth,
    int WorkAreaHeight);

/// <summary>
/// Captures a window's reversible bounds and state before DeskSplit moves it across monitors.
/// </summary>
public sealed record WindowPlacementSnapshot(
    int Left,
    int Top,
    int Width,
    int Height,
    bool WasMaximized,
    bool WasMinimized);

/// <summary>
/// Represents a visible top-level application window and its Virtual Desktop association.
/// </summary>
public sealed record WindowInfo(
    nint Handle,
    int ProcessId,
    string ProcessName,
    string Title,
    Guid? VirtualDesktopId,
    bool IsOnCurrentVirtualDesktop,
    bool IsMinimized);

/// <summary>
/// Groups windows by their Windows Virtual Desktop ID for display in DeskSplit.
/// </summary>
public sealed record VirtualDesktopGroup(
    Guid? DesktopId,
    string DisplayLabel,
    bool IsCurrentDesktop,
    IReadOnlyList<WindowInfo> Windows);

/// <summary>
/// Saved rule for a window's process inside a DeskSplit profile.
/// </summary>
public sealed record AppWindowRule(
    string ProcessName,
    WindowRuleAction Action,
    string? TargetMonitorDeviceName = null);

/// <summary>
/// User-created or preset DeskSplit workspace profile.
/// </summary>
public sealed class SessionProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Profile";
    public string Description { get; set; } = string.Empty;
    public List<AppAudioRule> AudioRules { get; set; } = new();
    public List<AppWindowRule> WindowRules { get; set; } = new();
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Identifies what kind of user-mode setting DeskSplit tracked for rollback.
/// </summary>
public enum TrackedChangeKind
{
    AppAudioMute = 0,
    AppAudioVolume = 1,
    WindowMinimizeState = 2,
    WindowPlacement = 3
}

/// <summary>
/// Records both the original value and the value applied by DeskSplit so changes
/// can be safely reversed without overwriting independent user edits.
/// </summary>
public sealed class TrackedChangeRecord
{
    public string ChangeId { get; set; } = Guid.NewGuid().ToString("N");
    public TrackedChangeKind Kind { get; set; }
    public string TargetKey { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public nint WindowHandle { get; set; }
    public string OriginalValue { get; set; } = string.Empty;
    public string AppliedValue { get; set; } = string.Empty;
    public DateTimeOffset RecordedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool IsRestored { get; set; }
    public string? RestoreNote { get; set; }
}

/// <summary>
/// Persistent recovery journal saved inside %LocalAppData%\DeskSplit.
/// Enables safe rollback on session end, manual restore, or crash recovery.
/// </summary>
public sealed class RecoveryJournal
{
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");
    public string ProfileName { get; set; } = string.Empty;
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool IsSessionActive { get; set; }
    public List<TrackedChangeRecord> Changes { get; set; } = new();
}

/// <summary>
/// Standard result wrapper with clear, user-friendly explanation and limitation flags.
/// </summary>
public sealed record OperationResult(
    bool Success,
    string Message,
    bool IsSupportedLimitation = false,
    Exception? Error = null);

/// <summary>
/// Detailed summary returned when ending a session or running Restore Previous Configuration.
/// </summary>
public sealed record RestoreReport(
    bool AllSucceeded,
    int RestoredCount,
    int SkippedUserModifiedCount,
    int SkippedUnavailableCount,
    int FailedCount,
    IReadOnlyList<string> Details);

/// <summary>
/// Structured diagnostic log entry stored locally for troubleshooting.
/// </summary>
public sealed record LogEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string Category,
    string Message,
    string? ExceptionSummary = null);
