using System.Globalization;
using System.Text.Json;
using DeskSplit.Core.Contracts;

namespace DeskSplit.Core.Recovery;

/// <summary>
/// Coordinates DeskSplit session lifecycle with the 4-step rollback rule:
/// (1) record original value, (2) record applied value, (3) persist journal before mutating OS state,
/// and (4) restore original values only if DeskSplit changed them and the user did not edit them independently.
/// </summary>
public sealed class SessionCoordinator : ISessionCoordinator
{
    private const float VolumeComparisonTolerance = 0.01f;
    private const int PlacementComparisonTolerancePixels = 12;

    private readonly object _syncRoot = new();
    private readonly IAudioControlService _audioService;
    private readonly IVirtualDesktopService _desktopService;
    private readonly IRecoveryJournalStore _journalStore;
    private readonly IDeskSplitLogger _logger;

    private RecoveryJournal? _currentJournal;
    private bool _hasActiveSession;
    private bool _hasPendingRecovery;

    /// <summary>
    /// True while a DeskSplit session started in this process is actively running.
    /// </summary>
    public bool HasActiveSession
    {
        get
        {
            lock (_syncRoot)
            {
                return _hasActiveSession;
            }
        }
    }

    /// <summary>
    /// True when an incomplete or partially restored journal from a previous run needs recovery.
    /// </summary>
    public bool HasPendingRecovery
    {
        get
        {
            lock (_syncRoot)
            {
                return _hasPendingRecovery;
            }
        }
    }

    /// <summary>
    /// Current active or pending recovery journal, or null when no session/recovery is pending.
    /// </summary>
    public RecoveryJournal? CurrentJournal
    {
        get
        {
            lock (_syncRoot)
            {
                return _currentJournal;
            }
        }
    }

    /// <summary>
    /// Initializes the coordinator and immediately checks disk for any pending recovery journal
    /// left behind by a crash or unclean shutdown.
    /// </summary>
    public SessionCoordinator(
        IAudioControlService audioService,
        IVirtualDesktopService desktopService,
        IRecoveryJournalStore journalStore,
        IDeskSplitLogger logger)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _desktopService = desktopService ?? throw new ArgumentNullException(nameof(desktopService));
        _journalStore = journalStore ?? throw new ArgumentNullException(nameof(journalStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        RecoveryJournal? loaded = _journalStore.LoadActiveOrPendingJournal();
        if (loaded is not null && (loaded.IsSessionActive || loaded.Changes.Any(c => !c.IsRestored)))
        {
            _currentJournal = loaded;
            _hasActiveSession = false;
            _hasPendingRecovery = true;
            _logger.Warning(
                "Recovery",
                $"Detected pending recovery journal for session '{loaded.ProfileName}' ({loaded.SessionId}) with {loaded.Changes.Count(c => !c.IsRestored)} un-restored change(s).");
        }
    }

    /// <summary>
    /// Applies <paramref name="profile"/> rules to matching running apps and windows after persisting
    /// original and target values to the recovery journal. Rolls back on any error.
    /// </summary>
    public OperationResult StartSession(SessionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        lock (_syncRoot)
        {
            if (_hasActiveSession)
            {
                return new OperationResult(
                    Success: false,
                    Message: "A DeskSplit session is already active. Please End Session before starting a new one.");
            }

            if (_hasPendingRecovery)
            {
                return new OperationResult(
                    Success: false,
                    Message: "A previous session has un-restored changes. Please run Restore Previous Configuration before starting a new session.");
            }

            var journal = new RecoveryJournal
            {
                SessionId = Guid.NewGuid().ToString("N"),
                ProfileName = profile.Name,
                StartedAtUtc = DateTimeOffset.UtcNow,
                IsSessionActive = true
            };

            try
            {
                _journalStore.SaveJournal(journal);

                OperationResult? failure = ApplyAudioRules(profile, journal);
                if (failure is not null)
                {
                    return HandleStartFailure(profile, journal, failure);
                }

                failure = ApplyWindowRules(profile, journal);
                if (failure is not null)
                {
                    return HandleStartFailure(profile, journal, failure);
                }

                _currentJournal = journal;
                _hasActiveSession = true;
                _hasPendingRecovery = false;

                int appliedCount = journal.Changes.Count;
                _logger.Info("Session", $"Started session '{profile.Name}' ({journal.SessionId}) with {appliedCount} tracked change(s).");

                string message = appliedCount == 0
                    ? $"Started session '{profile.Name}'. No matching running apps required changes."
                    : $"Started session '{profile.Name}' and safely applied {appliedCount} change(s).";

                return new OperationResult(Success: true, Message: message);
            }
            catch (Exception ex)
            {
                var unexpectedFailure = new OperationResult(
                    Success: false,
                    Message: ex.Message,
                    Error: ex);

                return HandleStartFailure(profile, journal, unexpectedFailure);
            }
        }
    }

    /// <summary>
    /// Ends the active session and restores tracked settings that were not modified by the user.
    /// </summary>
    public RestoreReport EndSessionAndRestore()
    {
        lock (_syncRoot)
        {
            if (_currentJournal is null)
            {
                return new RestoreReport(
                    AllSucceeded: true,
                    RestoredCount: 0,
                    SkippedUserModifiedCount: 0,
                    SkippedUnavailableCount: 0,
                    FailedCount: 0,
                    Details: new[] { "No active session or pending recovery journal to restore." });
            }

            return RestoreJournalInternal(_currentJournal, "Session end");
        }
    }

    /// <summary>
    /// Restores tracked settings from an active or crash-recovered journal without overwriting user edits.
    /// </summary>
    public RestoreReport RestorePreviousConfiguration()
    {
        lock (_syncRoot)
        {
            if (_currentJournal is null)
            {
                return new RestoreReport(
                    AllSucceeded: true,
                    RestoredCount: 0,
                    SkippedUserModifiedCount: 0,
                    SkippedUnavailableCount: 0,
                    FailedCount: 0,
                    Details: new[] { "No pending configuration changes to restore." });
            }

            return RestoreJournalInternal(_currentJournal, "Manual / crash recovery");
        }
    }

    private OperationResult? ApplyAudioRules(SessionProfile profile, RecoveryJournal journal)
    {
        var ruleByProcess = new Dictionary<string, AppAudioRule>(StringComparer.OrdinalIgnoreCase);
        foreach (AppAudioRule rule in profile.AudioRules)
        {
            if (!string.IsNullOrWhiteSpace(rule.ProcessName))
            {
                ruleByProcess[rule.ProcessName.Trim()] = rule;
            }
        }

        if (ruleByProcess.Count == 0)
        {
            return null;
        }

        IReadOnlyList<AppAudioSessionInfo> sessions = _audioService.GetAppAudioSessions();
        foreach (AppAudioSessionInfo session in sessions)
        {
            if (session.IsSystemSoundSession || string.IsNullOrWhiteSpace(session.ProcessName))
            {
                continue;
            }

            if (!ruleByProcess.TryGetValue(session.ProcessName, out AppAudioRule? rule))
            {
                continue;
            }

            switch (rule.Action)
            {
                case AudioRuleAction.LeaveUntouched:
                    break;

                case AudioRuleAction.KeepAudible:
                    if (session.IsMuted)
                    {
                        var record = CreateAudioRecord(
                            TrackedChangeKind.AppAudioMute,
                            session,
                            bool.TrueString,
                            bool.FalseString);

                        OperationResult? failure = RecordAndApply(
                            journal,
                            record,
                            () => _audioService.SetSessionMute(session.SessionInstanceId, false));

                        if (failure is not null)
                        {
                            return failure;
                        }
                    }
                    break;

                case AudioRuleAction.MuteDuringSession:
                    if (!session.IsMuted)
                    {
                        var record = CreateAudioRecord(
                            TrackedChangeKind.AppAudioMute,
                            session,
                            bool.FalseString,
                            bool.TrueString);

                        OperationResult? failure = RecordAndApply(
                            journal,
                            record,
                            () => _audioService.SetSessionMute(session.SessionInstanceId, true));

                        if (failure is not null)
                        {
                            return failure;
                        }
                    }
                    break;

                case AudioRuleAction.SetSessionVolume:
                    float originalVolume = Math.Clamp(session.Volume, 0.0f, 1.0f);
                    float targetVolume = Math.Clamp(rule.TargetVolume, 0.0f, 1.0f);

                    var volumeRecord = CreateAudioRecord(
                        TrackedChangeKind.AppAudioVolume,
                        session,
                        originalVolume.ToString(CultureInfo.InvariantCulture),
                        targetVolume.ToString(CultureInfo.InvariantCulture));

                    OperationResult? volumeFailure = RecordAndApply(
                        journal,
                        volumeRecord,
                        () => _audioService.SetSessionVolume(session.SessionInstanceId, targetVolume));

                    if (volumeFailure is not null)
                    {
                        return volumeFailure;
                    }
                    break;
            }
        }

        return null;
    }

    private OperationResult? ApplyWindowRules(SessionProfile profile, RecoveryJournal journal)
    {
        var ruleByProcess = new Dictionary<string, AppWindowRule>(StringComparer.OrdinalIgnoreCase);
        foreach (AppWindowRule rule in profile.WindowRules)
        {
            if (!string.IsNullOrWhiteSpace(rule.ProcessName))
            {
                ruleByProcess[rule.ProcessName.Trim()] = rule;
            }
        }

        if (ruleByProcess.Count == 0)
        {
            return null;
        }

        var seenHandles = new HashSet<nint>();
        IReadOnlyList<VirtualDesktopGroup> groups = _desktopService.GetWindowsGroupedByDesktop();

        foreach (VirtualDesktopGroup group in groups)
        {
            foreach (WindowInfo window in group.Windows)
            {
                if (window.Handle == 0 || !seenHandles.Add(window.Handle) || string.IsNullOrWhiteSpace(window.ProcessName))
                {
                    continue;
                }

                if (!ruleByProcess.TryGetValue(window.ProcessName, out AppWindowRule? rule))
                {
                    continue;
                }

                switch (rule.Action)
                {
                    case WindowRuleAction.LeaveUntouched:
                        continue;

                    case WindowRuleAction.MinimizeDuringSession:
                    case WindowRuleAction.RestoreVisible:
                    {
                        bool targetMinimized = rule.Action == WindowRuleAction.MinimizeDuringSession;
                        var record = new TrackedChangeRecord
                        {
                            Kind = TrackedChangeKind.WindowMinimizeState,
                            TargetKey = $"hwnd:{window.Handle}",
                            ProcessName = window.ProcessName,
                            ProcessId = window.ProcessId,
                            WindowHandle = window.Handle,
                            OriginalValue = window.IsMinimized.ToString(),
                            AppliedValue = targetMinimized.ToString(),
                            RecordedAtUtc = DateTimeOffset.UtcNow
                        };

                        OperationResult? failure = RecordAndApply(
                            journal,
                            record,
                            () => _desktopService.SetWindowMinimized(window.Handle, targetMinimized));

                        if (failure is not null)
                        {
                            return failure;
                        }

                        break;
                    }

                    case WindowRuleAction.MoveToMonitor:
                    {
                        if (string.IsNullOrWhiteSpace(rule.TargetMonitorDeviceName))
                        {
                            _logger.Warning(
                                "Session",
                                $"Skipped MoveToMonitor rule for '{window.ProcessName}' because no target monitor was specified.");
                            continue;
                        }

                        WindowPlacementSnapshot? original = _desktopService.TryGetWindowPlacement(window.Handle);
                        if (original is null)
                        {
                            _logger.Warning(
                                "Session",
                                $"Skipped MoveToMonitor rule for '{window.ProcessName}' because window placement could not be read.");
                            continue;
                        }

                        var record = new TrackedChangeRecord
                        {
                            Kind = TrackedChangeKind.WindowPlacement,
                            TargetKey = $"hwnd:{window.Handle}",
                            ProcessName = window.ProcessName,
                            ProcessId = window.ProcessId,
                            WindowHandle = window.Handle,
                            OriginalValue = JsonSerializer.Serialize(original),
                            AppliedValue = string.Empty,
                            RecordedAtUtc = DateTimeOffset.UtcNow
                        };

                        string targetMonitor = rule.TargetMonitorDeviceName;
                        OperationResult? failure = RecordAndApply(
                            journal,
                            record,
                            () => _desktopService.MoveWindowToDisplay(window.Handle, targetMonitor));

                        if (failure is not null)
                        {
                            return failure;
                        }

                        WindowPlacementSnapshot? applied = _desktopService.TryGetWindowPlacement(window.Handle);
                        record.AppliedValue = JsonSerializer.Serialize(applied ?? original);
                        _journalStore.SaveJournal(journal);
                        break;
                    }
                }
            }
        }

        return null;
    }

    private OperationResult? RecordAndApply(
        RecoveryJournal journal,
        TrackedChangeRecord record,
        Func<OperationResult> applyAction)
    {
        // Step 1-3: Persist original and applied values to the journal BEFORE changing OS state.
        journal.Changes.Add(record);
        _journalStore.SaveJournal(journal);

        OperationResult result = applyAction();
        if (result.Success)
        {
            return null;
        }

        // The change failed to apply, so mark it non-pending before rolling back prior changes.
        record.IsRestored = true;
        record.RestoreNote = $"Not applied: {result.Message}";
        return result;
    }

    private OperationResult HandleStartFailure(
        SessionProfile profile,
        RecoveryJournal journal,
        OperationResult failure)
    {
        _logger.Error(
            "Session",
            $"Failed while starting session '{profile.Name}': {failure.Message}. Rolling back applied changes.",
            failure.Error);

        RestoreReport rollbackReport = RestoreJournalInternal(journal, "Start failure rollback");

        string rollbackSummary = rollbackReport.AllSucceeded
            ? "All previously applied changes were safely rolled back."
            : $"Rollback completed with {rollbackReport.FailedCount} failure(s); pending items remain saved for retry.";

        return new OperationResult(
            Success: false,
            Message: $"Could not start session '{profile.Name}': {failure.Message} {rollbackSummary}",
            IsSupportedLimitation: failure.IsSupportedLimitation,
            Error: failure.Error);
    }

    private RestoreReport RestoreJournalInternal(RecoveryJournal journal, string contextLabel)
    {
        int restoredCount = 0;
        int skippedUserModifiedCount = 0;
        int skippedUnavailableCount = 0;
        int failedCount = 0;
        var details = new List<string>();

        for (int i = journal.Changes.Count - 1; i >= 0; i--)
        {
            TrackedChangeRecord change = journal.Changes[i];
            if (change.IsRestored)
            {
                continue;
            }

            RestoreOutcome outcome = RestoreSingleChange(change);
            switch (outcome.Status)
            {
                case RestoreStatus.Restored:
                    restoredCount++;
                    break;
                case RestoreStatus.SkippedUserModified:
                    skippedUserModifiedCount++;
                    break;
                case RestoreStatus.SkippedUnavailable:
                    skippedUnavailableCount++;
                    break;
                case RestoreStatus.Failed:
                    failedCount++;
                    break;
            }

            details.Add(outcome.Detail);
        }

        journal.IsSessionActive = false;

        if (failedCount == 0)
        {
            _journalStore.ArchiveAndClearJournal(journal);
            _currentJournal = null;
            _hasActiveSession = false;
            _hasPendingRecovery = false;
        }
        else
        {
            _journalStore.SaveJournal(journal);
            _currentJournal = journal;
            _hasActiveSession = false;
            _hasPendingRecovery = true;
        }

        _logger.Info(
            "Recovery",
            $"{contextLabel} finished: restored={restoredCount}, preservedUserEdits={skippedUserModifiedCount}, unavailable={skippedUnavailableCount}, failed={failedCount}.");

        return new RestoreReport(
            AllSucceeded: failedCount == 0,
            RestoredCount: restoredCount,
            SkippedUserModifiedCount: skippedUserModifiedCount,
            SkippedUnavailableCount: skippedUnavailableCount,
            FailedCount: failedCount,
            Details: details);
    }

    private RestoreOutcome RestoreSingleChange(TrackedChangeRecord change)
    {
        return change.Kind switch
        {
            TrackedChangeKind.AppAudioMute => RestoreAudioMute(change),
            TrackedChangeKind.AppAudioVolume => RestoreAudioVolume(change),
            TrackedChangeKind.WindowMinimizeState => RestoreWindowMinimize(change),
            TrackedChangeKind.WindowPlacement => RestoreWindowPlacement(change),
            _ => MarkFailed(change, $"Unsupported tracked change kind '{change.Kind}'.")
        };
    }

    private RestoreOutcome RestoreAudioMute(TrackedChangeRecord change)
    {
        if (!bool.TryParse(change.AppliedValue, out bool appliedMute) ||
            !bool.TryParse(change.OriginalValue, out bool originalMute))
        {
            return MarkFailed(change, $"Invalid recorded mute values for '{change.ProcessName}'.");
        }

        bool? liveMute = _audioService.TryGetSessionMute(change.TargetKey);
        if (liveMute is null)
        {
            return MarkUnavailable(change, $"{change.ProcessName} audio session");
        }

        if (liveMute.Value != appliedMute)
        {
            return MarkUserModified(change, $"{change.ProcessName} mute state");
        }

        OperationResult result = _audioService.SetSessionMute(change.TargetKey, originalMute);
        if (!result.Success)
        {
            return MarkFailed(change, $"Failed to restore mute state for '{change.ProcessName}': {result.Message}");
        }

        change.IsRestored = true;
        change.RestoreNote = $"Restored mute state to {originalMute}.";
        return new RestoreOutcome(RestoreStatus.Restored, $"Restored mute state for '{change.ProcessName}' to {originalMute}.");
    }

    private RestoreOutcome RestoreAudioVolume(TrackedChangeRecord change)
    {
        if (!float.TryParse(change.AppliedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float appliedVolume) ||
            !float.TryParse(change.OriginalValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float originalVolume))
        {
            return MarkFailed(change, $"Invalid recorded volume values for '{change.ProcessName}'.");
        }

        float? liveVolume = _audioService.TryGetSessionVolume(change.TargetKey);
        if (liveVolume is null)
        {
            return MarkUnavailable(change, $"{change.ProcessName} audio session");
        }

        if (Math.Abs(liveVolume.Value - appliedVolume) > VolumeComparisonTolerance)
        {
            return MarkUserModified(change, $"{change.ProcessName} volume");
        }

        float clampedOriginal = Math.Clamp(originalVolume, 0.0f, 1.0f);
        OperationResult result = _audioService.SetSessionVolume(change.TargetKey, clampedOriginal);
        if (!result.Success)
        {
            return MarkFailed(change, $"Failed to restore volume for '{change.ProcessName}': {result.Message}");
        }

        change.IsRestored = true;
        change.RestoreNote = $"Restored volume to {clampedOriginal.ToString("P0", CultureInfo.InvariantCulture)}.";
        return new RestoreOutcome(RestoreStatus.Restored, $"Restored volume for '{change.ProcessName}' to {clampedOriginal.ToString("P0", CultureInfo.InvariantCulture)}.");
    }

    private RestoreOutcome RestoreWindowMinimize(TrackedChangeRecord change)
    {
        if (!bool.TryParse(change.AppliedValue, out bool appliedMinimized) ||
            !bool.TryParse(change.OriginalValue, out bool originalMinimized))
        {
            return MarkFailed(change, $"Invalid recorded window minimize values for '{change.ProcessName}'.");
        }

        bool? liveMinimized = _desktopService.TryGetWindowMinimized(change.WindowHandle);
        if (liveMinimized is null)
        {
            return MarkUnavailable(change, $"{change.ProcessName} window");
        }

        if (liveMinimized.Value != appliedMinimized)
        {
            return MarkUserModified(change, $"{change.ProcessName} window state");
        }

        OperationResult result = _desktopService.SetWindowMinimized(change.WindowHandle, originalMinimized);
        if (!result.Success)
        {
            return MarkFailed(change, $"Failed to restore window state for '{change.ProcessName}': {result.Message}");
        }

        change.IsRestored = true;
        change.RestoreNote = $"Restored minimized state to {originalMinimized}.";
        return new RestoreOutcome(RestoreStatus.Restored, $"Restored window state for '{change.ProcessName}' (minimized={originalMinimized}).");
    }

    private RestoreOutcome RestoreWindowPlacement(TrackedChangeRecord change)
    {
        if (!TryDeserializePlacement(change.OriginalValue, out WindowPlacementSnapshot? original) ||
            !TryDeserializePlacement(change.AppliedValue, out WindowPlacementSnapshot? applied))
        {
            return MarkFailed(change, $"Invalid recorded window placement values for '{change.ProcessName}'.");
        }

        WindowPlacementSnapshot? current = _desktopService.TryGetWindowPlacement(change.WindowHandle);
        if (current is null)
        {
            change.IsRestored = true;
            change.RestoreNote = "Window is no longer open.";
            return new RestoreOutcome(RestoreStatus.SkippedUnavailable, "Window is no longer open.");
        }

        if (!ArePlacementsEquivalent(current, applied!))
        {
            change.IsRestored = true;
            change.RestoreNote = "Preserved user's independent window position.";
            return new RestoreOutcome(RestoreStatus.SkippedUserModified, "Preserved user's independent window position.");
        }

        OperationResult result = _desktopService.RestoreWindowPlacement(change.WindowHandle, original!);
        if (!result.Success)
        {
            return MarkFailed(change, $"Failed to restore window placement for '{change.ProcessName}': {result.Message}");
        }

        change.IsRestored = true;
        change.RestoreNote = "Restored original window position.";
        return new RestoreOutcome(RestoreStatus.Restored, $"Restored window position for '{change.ProcessName}'.");
    }

    private static bool TryDeserializePlacement(string json, out WindowPlacementSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            snapshot = JsonSerializer.Deserialize<WindowPlacementSnapshot>(json);
            return snapshot is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ArePlacementsEquivalent(WindowPlacementSnapshot current, WindowPlacementSnapshot applied)
    {
        return current.WasMinimized == applied.WasMinimized &&
               current.WasMaximized == applied.WasMaximized &&
               Math.Abs(current.Left - applied.Left) <= PlacementComparisonTolerancePixels &&
               Math.Abs(current.Top - applied.Top) <= PlacementComparisonTolerancePixels &&
               Math.Abs(current.Width - applied.Width) <= PlacementComparisonTolerancePixels &&
               Math.Abs(current.Height - applied.Height) <= PlacementComparisonTolerancePixels;
    }

    private static RestoreOutcome MarkUnavailable(TrackedChangeRecord change, string targetLabel)
    {
        change.IsRestored = true;
        change.RestoreNote = "App or device no longer active";
        return new RestoreOutcome(RestoreStatus.SkippedUnavailable, $"Skipped {targetLabel}: App or device no longer active.");
    }

    private static RestoreOutcome MarkUserModified(TrackedChangeRecord change, string targetLabel)
    {
        change.IsRestored = true;
        change.RestoreNote = "Preserved user's independent change";
        return new RestoreOutcome(RestoreStatus.SkippedUserModified, $"Skipped {targetLabel}: Preserved user's independent change.");
    }

    private RestoreOutcome MarkFailed(TrackedChangeRecord change, string reason)
    {
        change.IsRestored = false;
        change.RestoreNote = reason;
        _logger.Warning("Recovery", reason);
        return new RestoreOutcome(RestoreStatus.Failed, reason);
    }

    private static TrackedChangeRecord CreateAudioRecord(
        TrackedChangeKind kind,
        AppAudioSessionInfo session,
        string originalValue,
        string appliedValue)
    {
        return new TrackedChangeRecord
        {
            Kind = kind,
            TargetKey = session.SessionInstanceId,
            ProcessName = session.ProcessName,
            ProcessId = session.ProcessId,
            DeviceId = session.DeviceId,
            OriginalValue = originalValue,
            AppliedValue = appliedValue,
            RecordedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private enum RestoreStatus
    {
        Restored,
        SkippedUserModified,
        SkippedUnavailable,
        Failed
    }

    private sealed record RestoreOutcome(RestoreStatus Status, string Detail);
}
