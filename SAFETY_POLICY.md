# DeskSplit Windows Safety & System Integrity Policy

DeskSplit is built around one non-negotiable engineering rule: **never risk the stability, configuration, or privacy of a user's Windows PC.**

Every feature, pull request, and dependency in DeskSplit must obey all rules in this policy.

---

## 1. Core System Integrity Guarantees

DeskSplit operates strictly as a **standard user-mode desktop application**:

- **No Administrator / UAC Elevation:** DeskSplit runs with `asInvoker` privileges. It never requests Administrator rights and never modifies protected system areas.
- **No Registry Modifications:** DeskSplit does not write to the Windows Registry (`HKLM` or `HKCU`)—not for settings, not for startup entries, and not for audio/window state.
- **No Drivers or Windows Services:** DeskSplit never installs virtual audio drivers, kernel-mode drivers, scheduled tasks, or background Windows services.
- **No Undocumented Hooks or Injection:** DeskSplit never injects DLLs into other processes, never hooks `explorer.exe` or `dwm.exe`, and never relies on undocumented private COM interfaces.
- **No Process Termination:** DeskSplit never kills or forcibly closes third-party applications.
- **Scoped Local Storage Only:** All profiles, recovery journals, and diagnostic logs are stored exclusively inside `%LocalAppData%\DeskSplit`. Uninstalling or resetting leaves zero system leftovers.

---

## 2. Safe Audio Management

DeskSplit uses only documented, user-mode **Windows Audio Session API (WASAPI)** interfaces (such as `MMDeviceEnumerator`, `IAudioSessionManager2`, and `ISimpleAudioVolume`):

- **Per-App Session Control Only:** DeskSplit may read active playback devices and adjust only the mute state or scalar volume (`0.0` to `1.0`) of individual application audio sessions.
- **Never Alter System Defaults:** DeskSplit must **never** change the Windows default playback/communication device, mute master system volume, or disable/enable audio hardware endpoints.
- **Honest Output Device Routing Boundary:** Windows does not expose a documented public user-mode API for third-party apps to reassign another application's playback endpoint. Rather than using undocumented registry hacks or virtual audio cables, DeskSplit opens Windows' built-in **App volume and device preferences** (`ms-settings:apps-volume`) so the user can route per-app output safely inside Windows Settings.
- **Disconnect Resilience:** Audio devices and application sessions can disappear at any moment (headphone unplug, app exit). Every read/write handles missing or disconnected sessions gracefully without throwing unhandled exceptions.

---

## 3. Safe Virtual Desktop & Window Management

DeskSplit uses only documented user-mode Win32 APIs and the public **`IVirtualDesktopManager`** COM interface:

- **Non-Destructive Window State:** For third-party application windows, DeskSplit only performs safe, reversible visibility actions (`MinimizeDuringSession` / `RestoreVisible`) without terminating or altering window ownership.
- **Respecting Windows Virtual Desktop Boundaries:** Public Windows `IVirtualDesktopManager` allows checking which desktop a window is on, checking whether a window is on the current desktop, and moving windows **owned by the calling process** (`TryMoveOwnWindowToDesktop`). Windows intentionally restricts third-party apps from forcibly moving other applications' windows via public APIs. DeskSplit respects this boundary and never uses undocumented `IVirtualDesktopManagerInternal` interfaces that break across Windows 10/11 updates.

---

## 4. Rollback, Crash Recovery & User-Edit Preservation

Every change DeskSplit makes during a session must be **recorded before it is applied** and **safely reversible**:

1. **Journal-First Execution:** Before mutating any app's mute state, volume, or window minimize state, `SessionCoordinator` writes the original value and target applied value to `RecoveryJournal` (`%LocalAppData%\DeskSplit`).
2. **Atomic Start & Partial-Failure Rollback:** If starting a session fails partway through (for example, a permission/API failure on the second rule), all changes already applied during that start attempt are immediately rolled back.
3. **One Active Session / Pending Recovery Guard:** DeskSplit refuses to start a new session if another session is already active or if an unrecovered journal exists from an unexpected crash.
4. **User-Edit Preservation (Never Overwrite the User):** When restoring on session end (`EndSessionAndRestore`) or recovery (`RestorePreviousConfiguration`), DeskSplit checks each tracked target's live state first. If the live value no longer matches what DeskSplit applied (meaning the user manually unmuted an app, adjusted its volume, or restored a minimized window while DeskSplit was running), DeskSplit **leaves the user's change untouched** and records it under `SkippedUserModifiedCount`.
5. **Graceful Missing-Target Handling:** If an app was closed or an audio device was unplugged before restore, DeskSplit skips that item safely (`SkippedUnavailableCount`) and continues restoring all remaining items.

---

## 5. Clean Uninstall & Data Reset

Because DeskSplit stores no registry keys, drivers, or background services:

- Running **Reset All DeskSplit Data** inside the app (or `DeskSplitPaths.ResetAllDeskSplitData()`) cleanly removes `%LocalAppData%\DeskSplit`.
- Deleting the DeskSplit application folder or executable completely removes the software from Windows with **zero system leftovers**.
