using DeskSplit.Core.Contracts;
using DeskSplit.Core.Desktops;
using DeskSplit.Core.Logging;
using DeskSplit.Core.Recovery;
using DeskSplit.Core.Storage;

namespace DeskSplit.Tests;

internal static class Program
{
    private static int Main()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("StartSession records original values in RecoveryJournal BEFORE applying changes", Test_StartSession_RecordsJournalBeforeApplying),
            ("StartSession rejects when a session is already active", Test_StartSession_RejectsWhenSessionAlreadyActive),
            ("StartSession rejects when a pending recovery journal exists", Test_StartSession_RejectsWhenPendingRecoveryExists),
            ("StartSession rolls back previously applied changes on partial failure", Test_StartSession_RollsBackOnPartialFailure),
            ("EndSessionAndRestore accurately restores mute, volume, and window minimize states", Test_EndSessionAndRestore_RestoresAllTrackedChanges),
            ("EndSessionAndRestore preserves independent user edits without overwriting", Test_EndSessionAndRestore_PreservesUserEdits),
            ("RestorePreviousConfiguration preserves independent user edits after crash recovery", Test_RestorePreviousConfiguration_PreservesUserEdits),
            ("Restore handles unavailable/disconnected apps and audio devices gracefully", Test_Restore_HandlesUnavailableAppsAndDevicesGracefully),
            ("JsonProfileStore saves, updates, deletes, and seeds defaults cleanly", Test_JsonProfileStore_Lifecycle),
            ("JsonRecoveryJournalStore saves, loads, and archives journals cleanly", Test_JsonRecoveryJournalStore_Lifecycle),
            ("DeskSplitPaths.ResetAllDeskSplitData cleans isolated temp folder and protects system folders", Test_DeskSplitPaths_ResetAllData),
            ("MoveToMonitor records original WindowPlacementSnapshot and restores exact bounds on EndSessionAndRestore", Test_MoveToMonitor_RecordsAndRestoresOriginalPlacement),
            ("MoveToMonitor preserves user-moved/resized window on EndSessionAndRestore", Test_MoveToMonitor_PreservesUserMovedWindow),
            ("MoveToMonitor failure rolls back prior audio rule cleanly on StartSession", Test_MoveToMonitor_FailureRollsBackPriorAudioChanges),
            ("SetOwnWindowExcludeFromCapture enforces ownership guard and FakeVirtualDesktopService tracks toggle", Test_SetOwnWindowExcludeFromCapture_SafetyGuardAndFakeToggle)
        };

        int passed = 0;
        int failed = 0;

        Console.WriteLine("DeskSplit Automated Unit Test Runner");
        Console.WriteLine("====================================");

        foreach ((string name, Action run) in tests)
        {
            try
            {
                run();
                passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"[FAIL] {name}");
                Console.WriteLine($"       {ex.Message}");
            }
        }

        Console.WriteLine("------------------------------------");
        Console.WriteLine($"Total: {tests.Length}, Passed: {passed}, Failed: {failed}");

        return failed == 0 ? 0 : 1;
    }

    private static void Test_StartSession_RecordsJournalBeforeApplying()
    {
        var audio = new FakeAudioControlService();
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-discord",
            ProcessId = 101,
            ProcessName = "Discord",
            IsMuted = false,
            Volume = 0.85f
        });

        var desktop = new FakeVirtualDesktopService();
        desktop.AddWindow(new FakeWindowState
        {
            Handle = 1001,
            ProcessId = 101,
            ProcessName = "Discord",
            IsMinimized = false
        });

        var journalStore = new InMemoryRecoveryJournalStore();
        var logger = new MemoryLogger();
        var eventLog = new List<string>();

        journalStore.OnSave = j =>
        {
            if (j.Changes.Count > 0)
            {
                TrackedChangeRecord latest = j.Changes[^1];
                eventLog.Add($"save:{latest.Kind}:{latest.OriginalValue}->{latest.AppliedValue}");
            }
        };
        audio.OnMutationAttempt = op => eventLog.Add($"apply:{op}");
        desktop.OnMutationAttempt = op => eventLog.Add($"apply:{op}");

        var coordinator = new SessionCoordinator(audio, desktop, journalStore, logger);
        var profile = new SessionProfile
        {
            Name = "Deep Focus",
            AudioRules = new List<AppAudioRule>
            {
                new("Discord", AudioRuleAction.MuteDuringSession)
            },
            WindowRules = new List<AppWindowRule>
            {
                new("Discord", WindowRuleAction.MinimizeDuringSession)
            }
        };

        OperationResult result = coordinator.StartSession(profile);

        TestAssert.True(result.Success, "StartSession should succeed.");
        TestAssert.True(coordinator.HasActiveSession, "Coordinator should mark session active.");
        TestAssert.NotNull(coordinator.CurrentJournal, "CurrentJournal should exist.");
        TestAssert.Equal(2, coordinator.CurrentJournal!.Changes.Count, "Two changes should be recorded.");

        // Verify journal persistence always precedes the OS mutation call.
        int muteSaveIdx = eventLog.FindIndex(e => e.StartsWith("save:AppAudioMute:False->True", StringComparison.Ordinal));
        int muteApplyIdx = eventLog.FindIndex(e => e.StartsWith("apply:mute:sess-discord=True", StringComparison.Ordinal));
        TestAssert.True(muteSaveIdx >= 0 && muteApplyIdx > muteSaveIdx, "Mute change must be journaled before applying.");

        int winSaveIdx = eventLog.FindIndex(e => e.StartsWith("save:WindowMinimizeState:False->True", StringComparison.Ordinal));
        int winApplyIdx = eventLog.FindIndex(e => e.StartsWith("apply:window:1001=True", StringComparison.Ordinal));
        TestAssert.True(winSaveIdx >= 0 && winApplyIdx > winSaveIdx, "Window change must be journaled before applying.");

        TestAssert.True(audio.GetState("sess-discord").IsMuted, "Discord audio should now be muted.");
        TestAssert.True(desktop.GetWindow(1001).IsMinimized, "Discord window should now be minimized.");
    }

    private static void Test_StartSession_RejectsWhenSessionAlreadyActive()
    {
        var audio = new FakeAudioControlService();
        var desktop = new FakeVirtualDesktopService();
        var journalStore = new InMemoryRecoveryJournalStore();
        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());

        OperationResult first = coordinator.StartSession(new SessionProfile { Name = "First" });
        OperationResult second = coordinator.StartSession(new SessionProfile { Name = "Second" });

        TestAssert.True(first.Success, "First session should start.");
        TestAssert.False(second.Success, "Second StartSession must be rejected while first is active.");
        TestAssert.True(coordinator.HasActiveSession, "First session should remain active.");
    }

    private static void Test_StartSession_RejectsWhenPendingRecoveryExists()
    {
        var audio = new FakeAudioControlService();
        var desktop = new FakeVirtualDesktopService();
        var journalStore = new InMemoryRecoveryJournalStore
        {
            ActiveJournal = new RecoveryJournal
            {
                SessionId = "crashed-session",
                ProfileName = "Crashed Session",
                IsSessionActive = true,
                Changes = new List<TrackedChangeRecord>
                {
                    new()
                    {
                        Kind = TrackedChangeKind.AppAudioMute,
                        TargetKey = "sess-1",
                        ProcessName = "Spotify",
                        OriginalValue = bool.FalseString,
                        AppliedValue = bool.TrueString,
                        IsRestored = false
                    }
                }
            }
        };

        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());

        TestAssert.True(coordinator.HasPendingRecovery, "Coordinator should detect pending recovery on startup.");
        TestAssert.False(coordinator.HasActiveSession, "Crashed session should not be considered active in new process.");

        OperationResult result = coordinator.StartSession(new SessionProfile { Name = "New Session" });
        TestAssert.False(result.Success, "StartSession must reject when pending recovery exists.");
    }

    private static void Test_StartSession_RollsBackOnPartialFailure()
    {
        var audio = new FakeAudioControlService();
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-spotify",
            ProcessId = 201,
            ProcessName = "Spotify",
            IsMuted = false,
            Volume = 0.70f
        });
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-browser",
            ProcessId = 202,
            ProcessName = "msedge",
            IsMuted = false,
            Volume = 0.80f
        });

        var desktop = new FakeVirtualDesktopService();
        desktop.AddWindow(new FakeWindowState
        {
            Handle = 2001,
            ProcessId = 201,
            ProcessName = "Spotify",
            IsMinimized = false
        });
        // Simulate failure when minimizing Spotify's window AFTER audio changes already succeeded.
        desktop.FailNextMinimizeForHandles.Add(2001);

        var journalStore = new InMemoryRecoveryJournalStore();
        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());

        var profile = new SessionProfile
        {
            Name = "Partial Fail Profile",
            AudioRules = new List<AppAudioRule>
            {
                new("Spotify", AudioRuleAction.MuteDuringSession),
                new("msedge", AudioRuleAction.SetSessionVolume, 0.25f)
            },
            WindowRules = new List<AppWindowRule>
            {
                new("Spotify", WindowRuleAction.MinimizeDuringSession)
            }
        };

        OperationResult result = coordinator.StartSession(profile);

        TestAssert.False(result.Success, "StartSession should fail when window minimize fails.");
        TestAssert.False(coordinator.HasActiveSession, "No session should remain active after rollback.");
        TestAssert.False(coordinator.HasPendingRecovery, "Clean rollback should leave no pending recovery.");
        TestAssert.Null(journalStore.ActiveJournal, "Active journal should be cleared after clean rollback.");

        // Both prior audio changes must be rolled back to their original values.
        TestAssert.False(audio.GetState("sess-spotify").IsMuted, "Spotify mute must be rolled back to unmuted.");
        TestAssert.Near(0.80f, audio.GetState("sess-browser").Volume, 0.001f, "Edge volume must be rolled back to 0.80.");
        TestAssert.False(desktop.GetWindow(2001).IsMinimized, "Failed window should remain unminimized.");
    }

    private static void Test_EndSessionAndRestore_RestoresAllTrackedChanges()
    {
        var audio = new FakeAudioControlService();
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-chat",
            ProcessId = 301,
            ProcessName = "Discord",
            IsMuted = false,
            Volume = 0.90f
        });
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-music",
            ProcessId = 302,
            ProcessName = "Spotify",
            IsMuted = true,
            Volume = 0.65f
        });

        var desktop = new FakeVirtualDesktopService();
        desktop.AddWindow(new FakeWindowState
        {
            Handle = 3001,
            ProcessId = 301,
            ProcessName = "Discord",
            IsMinimized = false
        });

        var journalStore = new InMemoryRecoveryJournalStore();
        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());

        var profile = new SessionProfile
        {
            Name = "Work Mode",
            AudioRules = new List<AppAudioRule>
            {
                new("Discord", AudioRuleAction.MuteDuringSession),
                new("Spotify", AudioRuleAction.SetSessionVolume, 0.20f)
            },
            WindowRules = new List<AppWindowRule>
            {
                new("Discord", WindowRuleAction.MinimizeDuringSession)
            }
        };

        OperationResult start = coordinator.StartSession(profile);
        TestAssert.True(start.Success, "Session should start cleanly.");
        TestAssert.True(audio.GetState("sess-chat").IsMuted, "Discord should be muted during session.");
        TestAssert.Near(0.20f, audio.GetState("sess-music").Volume, 0.001f, "Spotify volume should be lowered to 0.20.");
        TestAssert.True(desktop.GetWindow(3001).IsMinimized, "Discord window should be minimized during session.");

        RestoreReport report = coordinator.EndSessionAndRestore();

        TestAssert.True(report.AllSucceeded, "Restore should succeed without failures.");
        TestAssert.Equal(3, report.RestoredCount, "All 3 tracked changes should be restored.");
        TestAssert.Equal(0, report.SkippedUserModifiedCount, "No user edits occurred.");
        TestAssert.Equal(0, report.SkippedUnavailableCount, "All targets remained available.");
        TestAssert.Equal(0, report.FailedCount, "Zero failures expected.");

        TestAssert.False(audio.GetState("sess-chat").IsMuted, "Discord mute should be restored to false.");
        TestAssert.Near(0.65f, audio.GetState("sess-music").Volume, 0.001f, "Spotify volume should be restored to 0.65.");
        TestAssert.False(desktop.GetWindow(3001).IsMinimized, "Discord window should be restored to non-minimized.");
        TestAssert.False(coordinator.HasActiveSession, "Session should no longer be active.");
        TestAssert.Equal(1, journalStore.ArchivedJournals.Count, "Completed journal should be archived.");
    }

    private static void Test_EndSessionAndRestore_PreservesUserEdits()
    {
        var audio = new FakeAudioControlService();
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-discord",
            ProcessId = 401,
            ProcessName = "Discord",
            IsMuted = false,
            Volume = 0.80f
        });
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-music",
            ProcessId = 402,
            ProcessName = "Spotify",
            IsMuted = false,
            Volume = 0.90f
        });

        var desktop = new FakeVirtualDesktopService();
        desktop.AddWindow(new FakeWindowState
        {
            Handle = 4001,
            ProcessId = 401,
            ProcessName = "Discord",
            IsMinimized = false
        });

        var journalStore = new InMemoryRecoveryJournalStore();
        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());

        var profile = new SessionProfile
        {
            Name = "Focus",
            AudioRules = new List<AppAudioRule>
            {
                new("Discord", AudioRuleAction.MuteDuringSession),
                new("Spotify", AudioRuleAction.SetSessionVolume, 0.25f)
            },
            WindowRules = new List<AppWindowRule>
            {
                new("Discord", WindowRuleAction.MinimizeDuringSession)
            }
        };

        TestAssert.True(coordinator.StartSession(profile).Success, "Session should start.");

        // User independently unmutes Discord, adjusts Spotify volume to 0.55, and restores Discord window!
        audio.GetState("sess-discord").IsMuted = false;
        audio.GetState("sess-music").Volume = 0.55f;
        desktop.GetWindow(4001).IsMinimized = false;

        RestoreReport report = coordinator.EndSessionAndRestore();

        TestAssert.True(report.AllSucceeded, "Restore should succeed while preserving user edits.");
        TestAssert.Equal(0, report.RestoredCount, "None of the user-edited items should be overwritten.");
        TestAssert.Equal(3, report.SkippedUserModifiedCount, "All 3 user-modified items should be preserved.");
        TestAssert.Equal(0, report.FailedCount, "Zero failures expected.");

        // Live state must stay exactly what the user set!
        TestAssert.False(audio.GetState("sess-discord").IsMuted, "User's unmute must be preserved.");
        TestAssert.Near(0.55f, audio.GetState("sess-music").Volume, 0.001f, "User's volume 0.55 must not be overwritten.");
        TestAssert.False(desktop.GetWindow(4001).IsMinimized, "User's restored window must stay open.");
    }

    private static void Test_RestorePreviousConfiguration_PreservesUserEdits()
    {
        var audio = new FakeAudioControlService();
        // Discord was muted by DeskSplit (False -> True), then user manually unmuted it (False).
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-discord",
            ProcessId = 501,
            ProcessName = "Discord",
            IsMuted = false,
            Volume = 0.80f
        });
        // Spotify volume was lowered by DeskSplit (0.90 -> 0.20) and untouched by user (still 0.20).
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-spotify",
            ProcessId = 502,
            ProcessName = "Spotify",
            IsMuted = false,
            Volume = 0.20f
        });

        var desktop = new FakeVirtualDesktopService();
        // Window was minimized by DeskSplit (False -> True), then user manually restored it (False).
        desktop.AddWindow(new FakeWindowState
        {
            Handle = 5001,
            ProcessId = 501,
            ProcessName = "Discord",
            IsMinimized = false
        });

        var journalStore = new InMemoryRecoveryJournalStore
        {
            ActiveJournal = new RecoveryJournal
            {
                SessionId = "recover-1",
                ProfileName = "Recovered Session",
                IsSessionActive = true,
                Changes = new List<TrackedChangeRecord>
                {
                    new()
                    {
                        Kind = TrackedChangeKind.AppAudioMute,
                        TargetKey = "sess-discord",
                        ProcessName = "Discord",
                        OriginalValue = bool.FalseString,
                        AppliedValue = bool.TrueString
                    },
                    new()
                    {
                        Kind = TrackedChangeKind.AppAudioVolume,
                        TargetKey = "sess-spotify",
                        ProcessName = "Spotify",
                        OriginalValue = "0.9",
                        AppliedValue = "0.2"
                    },
                    new()
                    {
                        Kind = TrackedChangeKind.WindowMinimizeState,
                        TargetKey = "hwnd:5001",
                        WindowHandle = 5001,
                        ProcessName = "Discord",
                        OriginalValue = bool.FalseString,
                        AppliedValue = bool.TrueString
                    }
                }
            }
        };

        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());
        TestAssert.True(coordinator.HasPendingRecovery, "Pending recovery should be detected.");

        RestoreReport report = coordinator.RestorePreviousConfiguration();

        TestAssert.True(report.AllSucceeded, "Recovery restore should succeed.");
        TestAssert.Equal(1, report.RestoredCount, "Only untouched Spotify volume should be restored.");
        TestAssert.Equal(2, report.SkippedUserModifiedCount, "Discord mute and window edits by user must be preserved.");
        TestAssert.Near(0.90f, audio.GetState("sess-spotify").Volume, 0.001f, "Spotify volume should restore to 0.90.");
        TestAssert.False(audio.GetState("sess-discord").IsMuted, "Discord mute should remain as user set it.");
        TestAssert.False(desktop.GetWindow(5001).IsMinimized, "Discord window should remain as user left it.");
        TestAssert.False(coordinator.HasPendingRecovery, "Pending recovery flag should clear after restore.");
    }

    private static void Test_Restore_HandlesUnavailableAppsAndDevicesGracefully()
    {
        var audio = new FakeAudioControlService();
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-gone",
            ProcessId = 601,
            ProcessName = "VLC",
            IsMuted = false,
            Volume = 0.75f
        });
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-still-here",
            ProcessId = 602,
            ProcessName = "Spotify",
            IsMuted = false,
            Volume = 0.80f
        });

        var desktop = new FakeVirtualDesktopService();
        desktop.AddWindow(new FakeWindowState
        {
            Handle = 6001,
            ProcessId = 601,
            ProcessName = "VLC",
            IsMinimized = false
        });

        var journalStore = new InMemoryRecoveryJournalStore();
        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());

        var profile = new SessionProfile
        {
            Name = "Media Session",
            AudioRules = new List<AppAudioRule>
            {
                new("VLC", AudioRuleAction.MuteDuringSession),
                new("Spotify", AudioRuleAction.MuteDuringSession)
            },
            WindowRules = new List<AppWindowRule>
            {
                new("VLC", WindowRuleAction.MinimizeDuringSession)
            }
        };

        TestAssert.True(coordinator.StartSession(profile).Success, "Session should start.");

        // Simulate VLC exiting and its audio device disconnecting while Spotify remains active.
        audio.DisconnectSession("sess-gone");
        desktop.CloseWindow(6001);

        RestoreReport report = coordinator.EndSessionAndRestore();

        TestAssert.True(report.AllSucceeded, "Disconnected device / exited app must not cause restore failure.");
        TestAssert.Equal(2, report.SkippedUnavailableCount, "VLC audio session and window should be counted as unavailable.");
        TestAssert.Equal(1, report.RestoredCount, "Spotify should still be restored.");
        TestAssert.Equal(0, report.FailedCount, "Zero failures expected.");
        TestAssert.False(audio.GetState("sess-still-here").IsMuted, "Spotify should be unmuted on restore.");
    }

    private static void Test_JsonProfileStore_Lifecycle()
    {
        string tempDir = CreateIsolatedTempDir();
        try
        {
            var logger = new FileDeskSplitLogger(tempDir);
            var store = new JsonProfileStore(logger, tempDir);

            TestAssert.Equal(0, store.LoadProfiles().Count, "New isolated folder should start with 0 profiles.");

            store.EnsureDefaultProfiles();
            IReadOnlyList<SessionProfile> defaults = store.LoadProfiles();
            TestAssert.Equal(3, defaults.Count, "EnsureDefaultProfiles should seed 3 default profiles.");
            TestAssert.True(
                defaults.Any(p => p.Name == "Steam Link / Game + VLC Split"),
                "Default profiles should include Steam Link / Game + VLC Split.");

            // Calling EnsureDefaultProfiles again must not overwrite or duplicate existing profiles.
            store.EnsureDefaultProfiles();
            TestAssert.Equal(3, store.LoadProfiles().Count, "EnsureDefaultProfiles must be idempotent.");

            var custom = new SessionProfile
            {
                Id = "custom-stream",
                Name = "Streaming",
                Description = "Keeps OBS audible",
                AudioRules = new List<AppAudioRule> { new("obs64", AudioRuleAction.KeepAudible) }
            };
            store.SaveProfile(custom);

            IReadOnlyList<SessionProfile> afterSave = store.LoadProfiles();
            TestAssert.Equal(4, afterSave.Count, "Custom profile should be saved alongside defaults.");

            // Update custom profile by ID.
            custom.Name = "Streaming Updated";
            store.SaveProfile(custom);
            IReadOnlyList<SessionProfile> afterUpdate = store.LoadProfiles();
            TestAssert.Equal(4, afterUpdate.Count, "Updating existing profile ID should not duplicate it.");
            TestAssert.True(
                afterUpdate.Any(p => p.Id == "custom-stream" && p.Name == "Streaming Updated"),
                "Updated profile name should persist.");

            store.DeleteProfile("custom-stream");
            TestAssert.Equal(3, store.LoadProfiles().Count, "Deleted profile should be removed.");
        }
        finally
        {
            DeskSplitPaths.ResetAllDeskSplitData(tempDir);
        }
    }

    private static void Test_JsonRecoveryJournalStore_Lifecycle()
    {
        string tempDir = CreateIsolatedTempDir();
        try
        {
            var logger = new FileDeskSplitLogger(tempDir);
            var store = new JsonRecoveryJournalStore(logger, tempDir);

            TestAssert.Null(store.LoadActiveOrPendingJournal(), "No journal should exist initially.");

            var journal = new RecoveryJournal
            {
                SessionId = "test-session-123",
                ProfileName = "Test Profile",
                IsSessionActive = true,
                Changes = new List<TrackedChangeRecord>
                {
                    new()
                    {
                        Kind = TrackedChangeKind.WindowMinimizeState,
                        TargetKey = "hwnd:9999",
                        WindowHandle = 9999,
                        ProcessName = "notepad",
                        OriginalValue = bool.FalseString,
                        AppliedValue = bool.TrueString
                    }
                }
            };

            store.SaveJournal(journal);
            RecoveryJournal? loaded = store.LoadActiveOrPendingJournal();
            TestAssert.NotNull(loaded, "Saved journal should load cleanly from disk.");
            TestAssert.Equal("test-session-123", loaded!.SessionId, "SessionId should round-trip.");
            TestAssert.Equal((nint)9999, loaded.Changes[0].WindowHandle, "WindowHandle (nint) should round-trip.");

            store.ArchiveAndClearJournal(loaded);
            TestAssert.Null(store.LoadActiveOrPendingJournal(), "Active journal.json should be cleared after archiving.");

            string archiveDir = DeskSplitPaths.GetJournalArchiveDirectory(tempDir);
            TestAssert.True(Directory.Exists(archiveDir), "Archive directory should exist.");
            TestAssert.Equal(1, Directory.GetFiles(archiveDir, "*.json").Length, "One archived journal snapshot should exist.");
        }
        finally
        {
            DeskSplitPaths.ResetAllDeskSplitData(tempDir);
        }
    }

    private static void Test_DeskSplitPaths_ResetAllData()
    {
        string tempDir = CreateIsolatedTempDir();
        Directory.CreateDirectory(DeskSplitPaths.GetLogsDirectory(tempDir));
        File.WriteAllText(DeskSplitPaths.GetProfilesFilePath(tempDir), "[]");

        TestAssert.True(Directory.Exists(tempDir), "Isolated temp directory should exist before reset.");

        OperationResult resetResult = DeskSplitPaths.ResetAllDeskSplitData(tempDir);
        TestAssert.True(resetResult.Success, $"ResetAllDeskSplitData should succeed: {resetResult.Message}");
        TestAssert.False(Directory.Exists(tempDir), "Isolated temp directory should be completely removed after reset.");

        // Idempotent when called on non-existent directory.
        OperationResult secondReset = DeskSplitPaths.ResetAllDeskSplitData(tempDir);
        TestAssert.True(secondReset.Success, "ResetAllDeskSplitData should succeed cleanly when directory is already absent.");

        // Safety guard: must refuse to delete system / user root folders like %TEMP% itself.
        OperationResult unsafeReset = DeskSplitPaths.ResetAllDeskSplitData(Path.GetTempPath());
        TestAssert.False(unsafeReset.Success, "ResetAllDeskSplitData must refuse to delete Path.GetTempPath().");
    }

    private static void Test_MoveToMonitor_RecordsAndRestoresOriginalPlacement()
    {
        var audio = new FakeAudioControlService();
        var desktop = new FakeVirtualDesktopService();
        var originalPlacement = new WindowPlacementSnapshot(
            Left: 120,
            Top: 140,
            Width: 1280,
            Height: 720,
            WasMaximized: false,
            WasMinimized: false);

        desktop.AddWindow(
            new FakeWindowState
            {
                Handle = 7001,
                ProcessId = 701,
                ProcessName = "vlc",
                Title = "VLC media player",
                IsMinimized = false
            },
            originalPlacement);

        var journalStore = new InMemoryRecoveryJournalStore();
        var eventLog = new List<string>();
        journalStore.OnSave = j =>
        {
            if (j.Changes.Count > 0)
            {
                TrackedChangeRecord latest = j.Changes[^1];
                eventLog.Add($"save:{latest.Kind}:{latest.TargetKey}");
            }
        };
        desktop.OnMutationAttempt = op => eventLog.Add($"apply:{op}");

        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());
        var profile = new SessionProfile
        {
            Name = "Quick Split",
            WindowRules = new List<AppWindowRule>
            {
                new("vlc", WindowRuleAction.MoveToMonitor, @"\\.\DISPLAY2")
            }
        };

        OperationResult start = coordinator.StartSession(profile);

        TestAssert.True(start.Success, $"StartSession should succeed: {start.Message}");
        TestAssert.True(coordinator.HasActiveSession, "Session should be active.");
        TestAssert.NotNull(coordinator.CurrentJournal, "CurrentJournal should be present.");

        int saveIdx = eventLog.FindIndex(e => e.StartsWith("save:WindowPlacement:", StringComparison.Ordinal));
        int moveIdx = eventLog.FindIndex(e => e.Equals(@"apply:move:7001->\\.\DISPLAY2", StringComparison.Ordinal));
        TestAssert.True(saveIdx >= 0 && moveIdx > saveIdx, "WindowPlacement must be journaled before MoveWindowToDisplay is called.");

        WindowPlacementSnapshot? movedPlacement = desktop.TryGetWindowPlacement(7001);
        TestAssert.NotNull(movedPlacement, "Moved window placement should be inspectable.");
        TestAssert.Equal(1920, movedPlacement!.Left, "Window should be moved to Display 2 work area Left (1920).");
        TestAssert.Equal(0, movedPlacement.Top, "Window should be moved to Display 2 work area Top (0).");

        RestoreReport report = coordinator.EndSessionAndRestore();

        TestAssert.True(report.AllSucceeded, "Restore should succeed cleanly.");
        TestAssert.Equal(1, report.RestoredCount, "Window placement change should be restored.");
        TestAssert.Equal(0, report.SkippedUserModifiedCount, "No user edits occurred.");
        TestAssert.Equal(0, report.FailedCount, "Zero failures expected.");

        WindowPlacementSnapshot? restoredPlacement = desktop.TryGetWindowPlacement(7001);
        TestAssert.Equal(originalPlacement, restoredPlacement, "Original WindowPlacementSnapshot must be restored exactly.");
        TestAssert.False(coordinator.HasActiveSession, "Session should no longer be active.");
        TestAssert.Equal(1, journalStore.ArchivedJournals.Count, "Journal should be archived after restore.");
    }

    private static void Test_MoveToMonitor_PreservesUserMovedWindow()
    {
        var audio = new FakeAudioControlService();
        var desktop = new FakeVirtualDesktopService();
        var originalPlacement = new WindowPlacementSnapshot(
            Left: 100,
            Top: 100,
            Width: 1280,
            Height: 720,
            WasMaximized: false,
            WasMinimized: false);

        desktop.AddWindow(
            new FakeWindowState
            {
                Handle = 7002,
                ProcessId = 702,
                ProcessName = "vlc",
                Title = "VLC media player",
                IsMinimized = false
            },
            originalPlacement);

        var journalStore = new InMemoryRecoveryJournalStore();
        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());
        var profile = new SessionProfile
        {
            Name = "Quick Split",
            WindowRules = new List<AppWindowRule>
            {
                new("vlc", WindowRuleAction.MoveToMonitor, @"\\.\DISPLAY2")
            }
        };

        OperationResult start = coordinator.StartSession(profile);
        TestAssert.True(start.Success, $"StartSession should succeed: {start.Message}");
        TestAssert.Equal(1920, desktop.GetPlacement(7002).Left, "VLC should initially move to Display 2.");

        // User manually moves and resizes VLC on Display 2 during the active session.
        var userMovedPlacement = new WindowPlacementSnapshot(
            Left: 2150,
            Top: 180,
            Width: 960,
            Height: 640,
            WasMaximized: false,
            WasMinimized: false);
        desktop.SetWindowPlacement(7002, userMovedPlacement);

        RestoreReport report = coordinator.EndSessionAndRestore();

        TestAssert.True(report.AllSucceeded, "Restore should succeed while preserving user's window move.");
        TestAssert.Equal(0, report.RestoredCount, "User-moved window must not be snapped back.");
        TestAssert.Equal(1, report.SkippedUserModifiedCount, "SkippedUserModifiedCount must increment for user-moved window.");
        TestAssert.Equal(0, report.FailedCount, "Zero failures expected.");
        TestAssert.Equal(userMovedPlacement, desktop.TryGetWindowPlacement(7002), "Window must stay where the user put it.");
    }

    private static void Test_MoveToMonitor_FailureRollsBackPriorAudioChanges()
    {
        var audio = new FakeAudioControlService();
        audio.AddOrUpdateSession(new FakeAudioSessionState
        {
            SessionInstanceId = "sess-game",
            ProcessId = 801,
            ProcessName = "steam_game",
            IsMuted = false,
            Volume = 0.85f
        });

        var desktop = new FakeVirtualDesktopService();
        var originalPlacement = new WindowPlacementSnapshot(
            Left: 100,
            Top: 100,
            Width: 1280,
            Height: 720,
            WasMaximized: false,
            WasMinimized: false);

        desktop.AddWindow(
            new FakeWindowState
            {
                Handle = 8001,
                ProcessId = 802,
                ProcessName = "vlc",
                Title = "VLC media player",
                IsMinimized = false
            },
            originalPlacement);

        // Simulate display move failure (e.g., disconnected display or UIPI limitation) AFTER audio mute succeeds.
        desktop.FailNextMoveForHandles.Add(8001);
        desktop.FailNextMoveWithSupportedLimitation = true;

        var journalStore = new InMemoryRecoveryJournalStore();
        var coordinator = new SessionCoordinator(audio, desktop, journalStore, new MemoryLogger());
        var profile = new SessionProfile
        {
            Name = "Quick Split",
            AudioRules = new List<AppAudioRule>
            {
                new("steam_game", AudioRuleAction.MuteDuringSession)
            },
            WindowRules = new List<AppWindowRule>
            {
                new("vlc", WindowRuleAction.MoveToMonitor, @"\\.\DISPLAY2")
            }
        };

        OperationResult result = coordinator.StartSession(profile);

        TestAssert.False(result.Success, "StartSession should fail when MoveToMonitor fails.");
        TestAssert.True(result.IsSupportedLimitation, "Supported limitation flag should propagate from MoveWindowToDisplay.");
        TestAssert.False(coordinator.HasActiveSession, "No session should remain active after rollback.");
        TestAssert.False(coordinator.HasPendingRecovery, "Clean rollback should leave no pending recovery.");
        TestAssert.Null(journalStore.ActiveJournal, "Active journal should be cleared after clean rollback.");

        TestAssert.False(audio.GetState("sess-game").IsMuted, "Prior audio mute must be cleanly rolled back to unmuted.");
        TestAssert.Equal(originalPlacement, desktop.TryGetWindowPlacement(8001), "Failed window should stay at original placement.");
    }

    private static void Test_SetOwnWindowExcludeFromCapture_SafetyGuardAndFakeToggle()
    {
        var realDesktopService = new SafeVirtualDesktopService(new MemoryLogger());

        // Passing 0 handle must fail cleanly without crashing or throwing.
        OperationResult zeroEnable = realDesktopService.SetOwnWindowExcludeFromCapture(0, true);
        TestAssert.False(zeroEnable.Success, "SetOwnWindowExcludeFromCapture(0, true) must fail cleanly.");
        TestAssert.True(!string.IsNullOrWhiteSpace(zeroEnable.Message), "Zero handle failure should include a clear message.");

        OperationResult zeroDisable = realDesktopService.SetOwnWindowExcludeFromCapture(0, false);
        TestAssert.False(zeroDisable.Success, "SetOwnWindowExcludeFromCapture(0, false) must fail cleanly.");

        // If any third-party window exists in the current desktop session, verify the ownership safety guard.
        WindowInfo? thirdPartyWindow = realDesktopService
            .GetWindowsGroupedByDesktop()
            .SelectMany(group => group.Windows)
            .FirstOrDefault(window => window.Handle != 0 && window.ProcessId != Environment.ProcessId);

        if (thirdPartyWindow is not null)
        {
            OperationResult thirdPartyExclude = realDesktopService.SetOwnWindowExcludeFromCapture(thirdPartyWindow.Handle, true);
            TestAssert.False(thirdPartyExclude.Success, "SetOwnWindowExcludeFromCapture must refuse third-party windows.");
            TestAssert.True(
                thirdPartyExclude.IsSupportedLimitation,
                "Refusing third-party capture exclusion must be flagged as a supported Windows limitation.");

            OperationResult thirdPartyMove = realDesktopService.TryMoveOwnWindowToDesktop(thirdPartyWindow.Handle, Guid.NewGuid());
            TestAssert.False(thirdPartyMove.Success, "TryMoveOwnWindowToDesktop must refuse third-party windows.");
            TestAssert.True(
                thirdPartyMove.IsSupportedLimitation,
                "Refusing third-party Virtual Desktop move must be flagged as a supported Windows limitation.");
        }

        // Verify FakeVirtualDesktopService tracks exclusion state per handle.
        var fakeDesktop = new FakeVirtualDesktopService();
        const nint playerHandle = 9001;
        const nint otherHandle = 9002;

        fakeDesktop.AddWindow(new FakeWindowState
        {
            Handle = playerHandle,
            ProcessId = Environment.ProcessId,
            ProcessName = "DeskSplit.App",
            Title = "DeskSplit Private Player"
        });
        fakeDesktop.AddWindow(new FakeWindowState
        {
            Handle = otherHandle,
            ProcessId = Environment.ProcessId,
            ProcessName = "DeskSplit.App",
            Title = "DeskSplit Main Window"
        });

        TestAssert.False(fakeDesktop.IsExcludedFromCapture(playerHandle), "Window should start visible to capture.");
        TestAssert.False(fakeDesktop.IsExcludedFromCapture(otherHandle), "Second window should start visible to capture.");

        OperationResult enableResult = fakeDesktop.SetOwnWindowExcludeFromCapture(playerHandle, true);
        TestAssert.True(enableResult.Success, $"Enabling capture exclusion should succeed: {enableResult.Message}");
        TestAssert.True(fakeDesktop.IsExcludedFromCapture(playerHandle), "Player handle should now be excluded from capture.");
        TestAssert.False(fakeDesktop.IsExcludedFromCapture(otherHandle), "Other window handle exclusion state must remain independent.");

        OperationResult disableResult = fakeDesktop.SetOwnWindowExcludeFromCapture(playerHandle, false);
        TestAssert.True(disableResult.Success, $"Disabling capture exclusion should succeed: {disableResult.Message}");
        TestAssert.False(fakeDesktop.IsExcludedFromCapture(playerHandle), "Player handle should be visible to capture again.");

        OperationResult fakeZeroResult = fakeDesktop.SetOwnWindowExcludeFromCapture(0, true);
        TestAssert.False(fakeZeroResult.Success, "FakeVirtualDesktopService should reject 0 handle cleanly.");

        fakeDesktop.CloseWindow(playerHandle);
        OperationResult closedResult = fakeDesktop.SetOwnWindowExcludeFromCapture(playerHandle, true);
        TestAssert.False(closedResult.Success, "FakeVirtualDesktopService should reject closed window handle.");
    }

    private static string CreateIsolatedTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"DeskSplit_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
