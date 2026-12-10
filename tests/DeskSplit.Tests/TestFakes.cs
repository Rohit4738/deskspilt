using DeskSplit.Core.Contracts;

namespace DeskSplit.Tests;

internal static class TestAssert
{
    public static void True(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Assertion failed: {message}");
        }
    }

    public static void False(bool condition, string message)
    {
        if (condition)
        {
            throw new InvalidOperationException($"Assertion failed (expected false): {message}");
        }
    }

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Assertion failed: {message}. Expected '{expected}', got '{actual}'.");
        }
    }

    public static void Near(float expected, float actual, float tolerance, string message)
    {
        if (Math.Abs(expected - actual) > tolerance)
        {
            throw new InvalidOperationException(
                $"Assertion failed: {message}. Expected '{expected:F3}' +/- {tolerance:F3}, got '{actual:F3}'.");
        }
    }

    public static void NotNull<T>(T? value, string message) where T : class
    {
        if (value is null)
        {
            throw new InvalidOperationException($"Assertion failed (expected non-null): {message}");
        }
    }

    public static void Null<T>(T? value, string message) where T : class
    {
        if (value is not null)
        {
            throw new InvalidOperationException($"Assertion failed (expected null): {message}");
        }
    }
}

internal sealed class FakeAudioSessionState
{
    public required string SessionInstanceId { get; init; }
    public string DeviceId { get; init; } = "device-1";
    public string DeviceFriendlyName { get; init; } = "Headphones";
    public int ProcessId { get; init; }
    public required string ProcessName { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public float Volume { get; set; } = 1.0f;
    public bool IsMuted { get; set; }
    public bool IsSystemSoundSession { get; init; }
    public bool IsAvailable { get; set; } = true;
}

internal sealed class FakeAudioControlService : IAudioControlService
{
    private readonly Dictionary<string, FakeAudioSessionState> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler<string>? AudioTopologyChanged
    {
        add { }
        remove { }
    }

    public HashSet<string> FailNextMuteForSessionIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> FailNextVolumeForSessionIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Action<string>? OnMutationAttempt { get; set; }

    public void AddOrUpdateSession(FakeAudioSessionState state)
    {
        _sessions[state.SessionInstanceId] = state;
    }

    public FakeAudioSessionState GetState(string sessionInstanceId) => _sessions[sessionInstanceId];

    public void DisconnectSession(string sessionInstanceId)
    {
        if (_sessions.TryGetValue(sessionInstanceId, out FakeAudioSessionState? state))
        {
            state.IsAvailable = false;
        }
    }

    public IReadOnlyList<AudioDeviceInfo> GetPlaybackDevices()
    {
        return new[]
        {
            new AudioDeviceInfo("device-1", "Headphones", IsDefaultPlaybackDevice: true, IsActive: true)
        };
    }

    public IReadOnlyList<AppAudioSessionInfo> GetAppAudioSessions()
    {
        return _sessions.Values
            .Where(s => s.IsAvailable)
            .Select(s => new AppAudioSessionInfo(
                s.SessionInstanceId,
                s.DeviceId,
                s.DeviceFriendlyName,
                s.ProcessId,
                s.ProcessName,
                string.IsNullOrWhiteSpace(s.DisplayName) ? s.ProcessName : s.DisplayName,
                s.Volume,
                s.IsMuted,
                s.IsSystemSoundSession))
            .ToList();
    }

    public bool? TryGetSessionMute(string sessionInstanceId)
    {
        if (_sessions.TryGetValue(sessionInstanceId, out FakeAudioSessionState? state) && state.IsAvailable)
        {
            return state.IsMuted;
        }

        return null;
    }

    public float? TryGetSessionVolume(string sessionInstanceId)
    {
        if (_sessions.TryGetValue(sessionInstanceId, out FakeAudioSessionState? state) && state.IsAvailable)
        {
            return state.Volume;
        }

        return null;
    }

    public OperationResult SetSessionMute(string sessionInstanceId, bool mute)
    {
        OnMutationAttempt?.Invoke($"mute:{sessionInstanceId}={mute}");

        if (FailNextMuteForSessionIds.Remove(sessionInstanceId))
        {
            return new OperationResult(false, $"Simulated mute failure for '{sessionInstanceId}'.");
        }

        if (!_sessions.TryGetValue(sessionInstanceId, out FakeAudioSessionState? state) || !state.IsAvailable)
        {
            return new OperationResult(false, $"Audio session '{sessionInstanceId}' is unavailable.");
        }

        state.IsMuted = mute;
        return new OperationResult(true, "Mute updated.");
    }

    public OperationResult SetSessionVolume(string sessionInstanceId, float volume)
    {
        OnMutationAttempt?.Invoke($"volume:{sessionInstanceId}={volume}");

        if (FailNextVolumeForSessionIds.Remove(sessionInstanceId))
        {
            return new OperationResult(false, $"Simulated volume failure for '{sessionInstanceId}'.");
        }

        if (!_sessions.TryGetValue(sessionInstanceId, out FakeAudioSessionState? state) || !state.IsAvailable)
        {
            return new OperationResult(false, $"Audio session '{sessionInstanceId}' is unavailable.");
        }

        state.Volume = Math.Clamp(volume, 0.0f, 1.0f);
        return new OperationResult(true, "Volume updated.");
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeWindowState
{
    public required nint Handle { get; init; }
    public int ProcessId { get; init; }
    public required string ProcessName { get; init; }
    public string Title { get; init; } = "Window";
    public Guid? VirtualDesktopId { get; init; } = Guid.Empty;
    public bool IsOnCurrentVirtualDesktop { get; init; } = true;
    public bool IsMinimized { get; set; }
    public bool IsAvailable { get; set; } = true;
}

internal sealed class FakeVirtualDesktopService : IVirtualDesktopService
{
    private readonly Dictionary<nint, FakeWindowState> _windows = new();
    private readonly Dictionary<nint, WindowPlacementSnapshot> _placements = new();
    private readonly Dictionary<nint, bool> _captureExclusions = new();

    public List<DisplayMonitorInfo> Displays { get; } = new()
    {
        new DisplayMonitorInfo(@"\\.\DISPLAY1", 1, "Display 1 (Primary)", true, 0, 0, 1920, 1040),
        new DisplayMonitorInfo(@"\\.\DISPLAY2", 2, "Display 2", false, 1920, 0, 1920, 1040)
    };

    public IReadOnlyDictionary<nint, WindowPlacementSnapshot> Placements => _placements;
    public HashSet<nint> FailNextMinimizeForHandles { get; } = new();
    public HashSet<nint> FailNextMoveForHandles { get; } = new();
    public HashSet<nint> FailNextRestorePlacementForHandles { get; } = new();
    public HashSet<nint> FailNextExcludeFromCaptureForHandles { get; } = new();
    public bool FailNextMoveWithSupportedLimitation { get; set; }
    public Action<string>? OnMutationAttempt { get; set; }

    public void AddWindow(FakeWindowState window, WindowPlacementSnapshot? initialPlacement = null)
    {
        _windows[window.Handle] = window;
        _placements[window.Handle] = initialPlacement ?? new WindowPlacementSnapshot(
            Left: 100,
            Top: 100,
            Width: 1280,
            Height: 720,
            WasMaximized: false,
            WasMinimized: window.IsMinimized);
        _captureExclusions[window.Handle] = false;
    }

    public FakeWindowState GetWindow(nint handle) => _windows[handle];

    public WindowPlacementSnapshot GetPlacement(nint handle) => _placements[handle];

    public bool IsExcludedFromCapture(nint handle) =>
        _captureExclusions.TryGetValue(handle, out bool excluded) && excluded;

    public void SetWindowPlacement(nint handle, WindowPlacementSnapshot placement)
    {
        _placements[handle] = placement;
        if (_windows.TryGetValue(handle, out FakeWindowState? window))
        {
            window.IsMinimized = placement.WasMinimized;
        }
    }

    public void CloseWindow(nint handle)
    {
        if (_windows.TryGetValue(handle, out FakeWindowState? window))
        {
            window.IsAvailable = false;
        }
    }

    public IReadOnlyList<VirtualDesktopGroup> GetWindowsGroupedByDesktop()
    {
        var visible = _windows.Values
            .Where(w => w.IsAvailable)
            .Select(w => new WindowInfo(
                w.Handle,
                w.ProcessId,
                w.ProcessName,
                w.Title,
                w.VirtualDesktopId,
                w.IsOnCurrentVirtualDesktop,
                w.IsMinimized))
            .ToList();

        return new[]
        {
            new VirtualDesktopGroup(Guid.Empty, "Desktop 1 (Current)", true, visible)
        };
    }

    public bool? TryGetWindowMinimized(nint windowHandle)
    {
        if (_windows.TryGetValue(windowHandle, out FakeWindowState? window) && window.IsAvailable)
        {
            return window.IsMinimized;
        }

        return null;
    }

    public OperationResult SetWindowMinimized(nint windowHandle, bool minimize)
    {
        OnMutationAttempt?.Invoke($"window:{windowHandle}={minimize}");

        if (FailNextMinimizeForHandles.Remove(windowHandle))
        {
            return new OperationResult(false, $"Simulated window failure for handle {windowHandle}.");
        }

        if (!_windows.TryGetValue(windowHandle, out FakeWindowState? window) || !window.IsAvailable)
        {
            return new OperationResult(false, $"Window {windowHandle} is no longer available.");
        }

        window.IsMinimized = minimize;
        if (_placements.TryGetValue(windowHandle, out WindowPlacementSnapshot? current))
        {
            _placements[windowHandle] = current with { WasMinimized = minimize };
        }

        return new OperationResult(true, "Window state updated.");
    }

    public OperationResult TryMoveOwnWindowToDesktop(nint windowHandle, Guid targetDesktopId)
    {
        return new OperationResult(
            false,
            "Windows IVirtualDesktopManager only allows moving windows owned by the calling process.",
            IsSupportedLimitation: true);
    }

    public IReadOnlyList<DisplayMonitorInfo> GetDisplays()
    {
        return Displays.ToList();
    }

    public WindowPlacementSnapshot? TryGetWindowPlacement(nint windowHandle)
    {
        if (_windows.TryGetValue(windowHandle, out FakeWindowState? window) &&
            window.IsAvailable &&
            _placements.TryGetValue(windowHandle, out WindowPlacementSnapshot? placement))
        {
            return placement;
        }

        return null;
    }

    public OperationResult MoveWindowToDisplay(nint windowHandle, string monitorDeviceName)
    {
        OnMutationAttempt?.Invoke($"move:{windowHandle}->{monitorDeviceName}");

        if (FailNextMoveForHandles.Remove(windowHandle))
        {
            bool isSupportedLimitation = FailNextMoveWithSupportedLimitation;
            FailNextMoveWithSupportedLimitation = false;
            return new OperationResult(
                false,
                $"Simulated display move failure for handle {windowHandle}.",
                IsSupportedLimitation: isSupportedLimitation);
        }

        if (!_windows.TryGetValue(windowHandle, out FakeWindowState? window) || !window.IsAvailable)
        {
            return new OperationResult(false, $"Window {windowHandle} is no longer available.");
        }

        DisplayMonitorInfo? targetDisplay = Displays.FirstOrDefault(d =>
            string.Equals(d.DeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase));
        if (targetDisplay is null)
        {
            return new OperationResult(false, $"Display '{monitorDeviceName}' is not connected.");
        }

        WindowPlacementSnapshot current = _placements.TryGetValue(windowHandle, out WindowPlacementSnapshot? existing)
            ? existing
            : new WindowPlacementSnapshot(100, 100, 1280, 720, false, window.IsMinimized);

        int width = Math.Clamp(current.Width, 200, Math.Max(200, targetDisplay.WorkAreaWidth));
        int height = Math.Clamp(current.Height, 200, Math.Max(200, targetDisplay.WorkAreaHeight));

        _placements[windowHandle] = new WindowPlacementSnapshot(
            Left: targetDisplay.WorkAreaLeft,
            Top: targetDisplay.WorkAreaTop,
            Width: width,
            Height: height,
            WasMaximized: current.WasMaximized,
            WasMinimized: false);
        window.IsMinimized = false;

        return new OperationResult(true, $"Moved window {windowHandle} to {targetDisplay.DeviceName}.");
    }

    public OperationResult RestoreWindowPlacement(nint windowHandle, WindowPlacementSnapshot snapshot)
    {
        OnMutationAttempt?.Invoke($"restorePlacement:{windowHandle}");

        if (FailNextRestorePlacementForHandles.Remove(windowHandle))
        {
            return new OperationResult(false, $"Simulated placement restore failure for handle {windowHandle}.");
        }

        if (!_windows.TryGetValue(windowHandle, out FakeWindowState? window) || !window.IsAvailable)
        {
            return new OperationResult(false, $"Window {windowHandle} is no longer available.");
        }

        _placements[windowHandle] = snapshot;
        window.IsMinimized = snapshot.WasMinimized;
        return new OperationResult(true, "Window placement restored.");
    }

    public OperationResult SetOwnWindowExcludeFromCapture(nint windowHandle, bool exclude)
    {
        OnMutationAttempt?.Invoke($"excludeFromCapture:{windowHandle}={exclude}");

        if (FailNextExcludeFromCaptureForHandles.Remove(windowHandle))
        {
            return new OperationResult(
                false,
                $"Simulated capture exclusion failure for handle {windowHandle}.",
                IsSupportedLimitation: true);
        }

        if (windowHandle == 0 || !_windows.TryGetValue(windowHandle, out FakeWindowState? window) || !window.IsAvailable)
        {
            return new OperationResult(false, $"Window {windowHandle} is no longer available.");
        }

        _captureExclusions[windowHandle] = exclude;
        return new OperationResult(
            true,
            exclude
                ? "Window is now hidden from Windows screen capture (WDA_EXCLUDEFROMCAPTURE)."
                : "Window screen capture visibility restored.");
    }
}

internal sealed class InMemoryRecoveryJournalStore : IRecoveryJournalStore
{
    public RecoveryJournal? ActiveJournal { get; set; }
    public List<RecoveryJournal> ArchivedJournals { get; } = new();
    public List<int> SavedChangeCountsHistory { get; } = new();
    public Action<RecoveryJournal>? OnSave { get; set; }

    public RecoveryJournal? LoadActiveOrPendingJournal()
    {
        return ActiveJournal is null ? null : CloneJournal(ActiveJournal);
    }

    public void SaveJournal(RecoveryJournal journal)
    {
        ActiveJournal = CloneJournal(journal);
        SavedChangeCountsHistory.Add(journal.Changes.Count);
        OnSave?.Invoke(CloneJournal(journal));
    }

    public void ArchiveAndClearJournal(RecoveryJournal journal)
    {
        ArchivedJournals.Add(CloneJournal(journal));
        ActiveJournal = null;
    }

    private static RecoveryJournal CloneJournal(RecoveryJournal source)
    {
        return new RecoveryJournal
        {
            SessionId = source.SessionId,
            ProfileName = source.ProfileName,
            StartedAtUtc = source.StartedAtUtc,
            IsSessionActive = source.IsSessionActive,
            Changes = source.Changes.Select(c => new TrackedChangeRecord
            {
                ChangeId = c.ChangeId,
                Kind = c.Kind,
                TargetKey = c.TargetKey,
                ProcessName = c.ProcessName,
                ProcessId = c.ProcessId,
                DeviceId = c.DeviceId,
                WindowHandle = c.WindowHandle,
                OriginalValue = c.OriginalValue,
                AppliedValue = c.AppliedValue,
                RecordedAtUtc = c.RecordedAtUtc,
                IsRestored = c.IsRestored,
                RestoreNote = c.RestoreNote
            }).ToList()
        };
    }
}

internal sealed class MemoryLogger : IDeskSplitLogger
{
    public string LogDirectory => string.Empty;
    public List<LogEntry> Entries { get; } = new();

    public IReadOnlyList<LogEntry> GetRecentEntries(int maxCount = 200)
    {
        return Entries.TakeLast(maxCount).Reverse().ToList();
    }

    public void Info(string category, string message) =>
        Entries.Add(new LogEntry(DateTimeOffset.UtcNow, "INFO", category, message));

    public void Warning(string category, string message) =>
        Entries.Add(new LogEntry(DateTimeOffset.UtcNow, "WARN", category, message));

    public void Error(string category, string message, Exception? ex = null) =>
        Entries.Add(new LogEntry(DateTimeOffset.UtcNow, "ERROR", category, message, ex?.Message));
}
