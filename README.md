# DeskSplit

**Safe, reversible user-mode workspace & audio splitter for Windows 10 & Windows 11.**

DeskSplit helps two-person or dual-task setups (like playing a game or Steam Link on one screen while watching VLC with headphones on another) work cleanly with one click—without touching Windows default devices, installing drivers, or editing the Windows Registry.

---

## What is DeskSplit?

Whether you are sharing a PC (one person gaming or streaming via Steam Link while another watches a movie in VLC on headphones) or switching into deep-focus mode, DeskSplit lets you organize apps and audio safely:

- **Quick Split (2-Program Setup):** Pair **Program 1** (e.g., a Game or Steam Link) and **Program 2** (e.g., VLC) in a clean, beginner-friendly layout.
- **Capture-Hidden Private Player (Single-Screen Mode):** Have only one screen? Play a video in DeskSplit's built-in **Private Player** on top of a **Borderless Windowed** game—your laptop shows the video while Steam Link or screen capture sees only the game underneath, with zero drivers and zero game lag.
- **Move Windows Safely Across Monitors:** Send a secondary window like VLC to **Display 2** when a session starts, and automatically snap it back to its exact original position, size, and maximized/minimized state when the session ends.
- **Control Per-App Audio Safely:** Keep key apps audible, adjust per-app session volumes, or mute background apps without ever changing your Windows default playback device.
- **Live Audio Device Verification:** See in real time which Windows playback device each running app is actually using, paired with a one-click shortcut to Windows' official per-app audio router (`ms-settings:apps-volume`).
- **Automatic Rollback & User-Edit Preservation:** Every change is saved to a local recovery journal *before* it is applied. If you manually move a window, unmute an app, or adjust a volume slider during a session, **DeskSplit respects your manual edit** and will not overwrite it on restore.

---

## Quick Split: Game / Steam Link + VLC (2-Program Layout)

DeskSplit's simplified **Quick Split** view is designed around the most common two-program split-desk workflow:

1. **Program 1 — Primary Screen / Main App (e.g., Game or Steam Link)**
   - Select your primary running app (for example, your game or `steam` / Steam Link).
   - Choose its audio rule during the session (for example, **Keep Audible** or **Leave Untouched**) and keep it on your primary display.
2. **Program 2 — Secondary Screen / Media App (e.g., VLC)**
   - Select your second running app (for example, `vlc`).
   - Choose its audio behavior (for example, **Keep Audible** on your headphones or set a custom volume) and optionally set its window rule to **Move to Monitor → Display 2**.
3. **Start Quick Split & End Session Cleanly**
   - Click **Start Session** to save your original window bounds and audio states to `%LocalAppData%\DeskSplit` first, then apply the split.
   - When you're finished, click **End Session & Restore** to return your apps' volumes, mute states, and exact window positions back to where they started.

> **Need more than 2 apps?** You can still create and customize full multi-app **Profiles** for Focus, Work, or Calls—Quick Split simply makes the 2-program setup instant.

---

## Capture-Hidden Private Player (Single-Screen Mode)

Only have **one physical screen** (for example, a gaming laptop) and want to watch a video locally while someone else plays your game remotely over Steam Link or Parsec—without buying a dummy plug or installing virtual display drivers? Use DeskSplit's **Private Player**.

### Why can't DeskSplit just hide `vlc.exe` on 1 screen?
Windows provides an official display-protection flag called `SetWindowDisplayAffinity` (`WDA_EXCLUDEFROMCAPTURE`) that tells Windows' compositor to leave a window out of screen capture. However, **Windows strictly restricts `SetWindowDisplayAffinity` so an app can only apply it to windows it owns itself.**

To hide an external program like `vlc.exe` on the same screen, a tool would have to force code into VLC's process using **unsafe DLL injection** or API hooking—which can trigger anti-cheat warnings, destabilize apps, and violates DeskSplit's mandatory [SAFETY_POLICY.md](SAFETY_POLICY.md).

### How DeskSplit's built-in Private Player solves this safely
1. **100% Official Windows API (`SetWindowDisplayAffinity`):**  
   Because DeskSplit owns the **Private Player** window itself, DeskSplit legally enables Windows' official `WDA_EXCLUDEFROMCAPTURE` flag (supported on Windows 10 version 2004+ and Windows 11).
2. **Run Your Game in Borderless Windowed Mode:**  
   Set your game to **Borderless Windowed** (instead of Exclusive Fullscreen) so the Private Player can stay visible on top of the game on your laptop screen.
3. **What You See vs. What Capture Sees:**  
   - **On your laptop screen:** You see and control the Private Player video normally.
   - **On Steam Link / OBS / Discord screen capture:** Windows automatically skips the Private Player window and captures **only the Borderless Windowed game underneath**—with **zero extra drivers**, **zero DLL injection**, and **zero game lag**.
4. **Send Private Player Audio to Your Headphones (`ms-settings:apps-volume`):**  
   Once a video is playing inside the Private Player, Windows registers a live audio session for **DeskSplit**:
   - Click **Open App Volume & Device Preferences** inside DeskSplit (opens `ms-settings:apps-volume`).
   - Find **DeskSplit** in the Windows Sound Mixer list and set its output device to **Headphones** (while keeping your game on Speakers / TV / Steam Streaming Speakers).
   - Now the person playing remotely hears and sees only the game, while you watch your video privately with headphone audio—all on a single screen.

---

## How Headphone Audio Separation Works Safely

Many people want **Program 1 (Game / Steam Link)** to play on TV/Speakers while **Program 2 (VLC)** plays only on **Headphones**.

Because Windows does **not** provide a documented public user-mode API for a third-party app to reassign another running app's output device, DeskSplit refuses to use risky workarounds like kernel virtual audio cables or undocumented registry hacks. Instead, DeskSplit combines **official Windows routing** with **live WASAPI verification**:

1. **One-Click Official Routing (`ms-settings:apps-volume`):**  
   Click **Open App Volume & Device Preferences** inside DeskSplit to open Windows' built-in **App volume and device preferences** screen (`ms-settings:apps-volume`). There, set your Game / Steam Link output to your speakers/TV and set VLC's output to your Headphones—handled 100% natively by Windows.
2. **Live Verification in DeskSplit:**  
   DeskSplit continuously queries documented Windows WASAPI interfaces (`MMDeviceEnumerator`, `IAudioSessionManager2`, `ISimpleAudioVolume`) and shows you the live playback device and session volume/mute state for each running app, so you can verify at a glance that VLC is outputting to your Headphones before or during your session.
3. **Safe Per-App Volume & Mute Control:**  
   DeskSplit only adjusts individual app session volume/mute states and **never** changes your system default playback device or master volume.

---

## Multi-Monitor & Virtual Display Guidance

When multiple displays are connected, DeskSplit discovers them using documented Win32 APIs (`EnumDisplayMonitors` / `GetMonitorInfo`) and can safely move a window like VLC onto **Display 2** while recording its exact `WindowPlacementSnapshot` (`Left`, `Top`, `Width`, `Height`, `WasMaximized`, `WasMinimized`) for rollback.

### What if you only have 1 physical monitor?

If you want to push VLC onto a separate screen while streaming a game over Steam Link (or working on your primary monitor) and you only have one physical monitor connected:

- **Why DeskSplit never installs virtual display drivers:**  
  Installing virtual display drivers requires Administrator/UAC elevation and kernel/system driver changes. DeskSplit's safety policy strictly forbids installing drivers, modifying the registry, or requesting elevation without explicit user action—so DeskSplit will **never** install a virtual display driver behind your back.
- **Recommended Solution — HDMI / DisplayPort Dummy Plug:**  
  The cleanest, driver-free way to get a second screen is an inexpensive physical **HDMI or DisplayPort dummy plug** (headless display emulator) plugged into an open GPU port. Windows treats it as a real second monitor with zero extra software, and DeskSplit immediately detects Display 2 for `MoveToMonitor`.
- **Single-Monitor Built-In Option — Capture-Hidden Private Player:**  
  Without a second display or dummy plug, use DeskSplit's built-in **Capture-Hidden Private Player** above to watch local videos privately over a **Borderless Windowed** game on one screen—or use DeskSplit for per-app audio separation verification, volume/mute rules, window minimize/restore rules, and Virtual Desktop inspection. (Advanced users who specifically want a software virtual display can choose to install one independently, but DeskSplit never bundles or installs one.)

---

## Windows Safety & System Integrity Guarantees

DeskSplit is engineered to be completely safe on any Windows PC:

- **No Administrator Rights Required:** Runs as a standard user (`asInvoker`). Never asks for UAC elevation.
- **No Windows Registry Edits:** Never writes to `HKLM` or `HKCU`.
- **No Drivers or Background Services:** Installs zero virtual audio cables, virtual display drivers, kernel drivers, scheduled tasks, or hidden services.
- **Documented User-Mode APIs Only:** Uses only official Windows WASAPI (`MMDeviceEnumerator`, `IAudioSessionManager2`, `ISimpleAudioVolume`), Win32 monitor/window placement APIs (`EnumDisplayMonitors`, `GetWindowPlacement`, `SetWindowPlacement`), `SetWindowDisplayAffinity` (`WDA_EXCLUDEFROMCAPTURE` strictly on DeskSplit's own Private Player window), and the public `IVirtualDesktopManager` COM interface.
- **System Defaults Untouched:** Never changes your default Windows playback device, default display, or master system audio.
- **Automatic Rollback & Crash Recovery:** Original app states (mute, volume, minimize state, and `WindowPlacementSnapshot`) are saved to a local recovery journal *before* changes are applied. If starting a session fails partway (for example, a display disconnects or Windows blocks moving an elevated window), DeskSplit immediately rolls back all prior changes from that start attempt.
- **User-Edit Preservation:** If you manually unmute an app, change its volume, restore a minimized window, or move/resize a window after DeskSplit moved it, DeskSplit detects your manual change and leaves it untouched on restore.
- **Zero System Leftovers:** All settings, profiles, recovery journals, and logs live strictly inside `%LocalAppData%\DeskSplit`.

Read the full rules in [SAFETY_POLICY.md](SAFETY_POLICY.md).

---

## How to Download, Build & Run (Step-by-Step)

Even if you have never built a .NET app before, you can get DeskSplit running in a few minutes:

### 1. Install Prerequisites
- **Windows 10 or Windows 11**
- **[.NET 7 SDK (or newer)](https://dotnet.microsoft.com/download/dotnet/7.0)**  
  After installing, open **PowerShell** or **Command Prompt** and verify:
  ```powershell
  dotnet --version
  ```
- **[Git](https://git-scm.com/downloads)** (or download the repository ZIP from GitHub)

### 2. Clone the Repository
```powershell
git clone https://github.com/Rohit4738/deskspilt.git
cd deskspilt
```

### 3. Build the Solution
```powershell
dotnet build DeskSplit.sln
```

### 4. Run DeskSplit
```powershell
dotnet run --project src/DeskSplit.App
```

### 5. Run the Automated Tests
DeskSplit's test suite has **zero external NuGet dependencies** and runs cleanly offline:
```powershell
dotnet run --project tests/DeskSplit.Tests
```
You should see `PASS` for every test case and an exit code of `0`.

---

## Known Windows Documented-API Boundaries

Because DeskSplit refuses to use undocumented hacks, DLL injection, or custom drivers, four Windows platform rules apply:

1. **Per-App Output Device Routing (`ms-settings:apps-volume`)**  
   Windows does not provide a documented public user-mode API for a third-party app to force another running application onto a different audio output device. DeskSplit verifies live per-app playback devices via WASAPI and gives you a one-click button to open Windows' official **App volume and device preferences** (`ms-settings:apps-volume`) where Windows handles per-app output routing natively.

2. **Virtual Desktop Window Movement (`IVirtualDesktopManager`)**  
   Microsoft's documented `IVirtualDesktopManager` COM interface lets apps inspect which Virtual Desktop any window belongs to, check if it is on the current desktop, and move windows **owned by the app itself**. By Windows security/design rules, `IVirtualDesktopManager` returns an access limitation when asked to move *third-party* windows across Virtual Desktops. DeskSplit respects this boundary honestly—using documented monitor placement APIs for physical/dummy-plug displays (`MoveToMonitor`) and never hooking `explorer.exe` or calling undocumented `IVirtualDesktopManagerInternal` APIs.

3. **Elevated (Administrator) Target Windows (UIPI)**  
   Because DeskSplit runs safely as a standard user (`asInvoker`), Windows User Interface Privilege Isolation (UIPI) prevents DeskSplit from moving or minimizing windows owned by applications running "As Administrator." DeskSplit detects this cleanly, reports it as a supported Windows limitation, and rolls back any earlier session changes if a required rule fails.

4. **Screen Capture Exclusion (`SetWindowDisplayAffinity` / `WDA_EXCLUDEFROMCAPTURE`)**  
   Windows restricts `SetWindowDisplayAffinity` to windows owned by the calling process itself—it cannot be applied to third-party apps like `vlc.exe` without unsafe DLL injection. DeskSplit enforces this ownership boundary in code (`SetOwnWindowExcludeFromCapture`) and applies `WDA_EXCLUDEFROMCAPTURE` exclusively to its own built-in **Private Player** window.

---

## Project Structure

```text
deskspilt/
├── DeskSplit.sln                 # Visual Studio / .NET 7 solution
├── src/
│   ├── DeskSplit.Core/           # Platform-safe core engine (contracts, WASAPI, displays &
│   │                             # Virtual Desktops, session coordinator, recovery journal, profile store)
│   └── DeskSplit.App/            # WPF desktop application (Quick Split & advanced UI, ViewModels, asInvoker manifest)
├── tests/
│   └── DeskSplit.Tests/          # Zero-dependency offline unit test runner
├── .github/workflows/build.yml   # Windows CI build & test workflow
├── SAFETY_POLICY.md              # Mandatory Windows safety & system integrity policy
├── CONTRIBUTING.md               # Contributor guide & PR safety checklist
└── LICENSE                       # MIT License
```

---

## How to Uninstall Cleanly

DeskSplit leaves **zero** registry keys, drivers, services, or startup entries behind. To remove it completely:

1. If a DeskSplit session is active, click **End Session & Restore** (or **Restore Previous Configuration**) first so all apps return to their normal state.
2. Optionally click **Reset All DeskSplit Data** in the app (or delete `%LocalAppData%\DeskSplit` in File Explorer).
3. Delete the `deskspilt` folder (or the DeskSplit executable).

That's it—your Windows system is 100% clean.

---

## Contributing & License

Contributions are warmly welcome! Please read [CONTRIBUTING.md](CONTRIBUTING.md) and check the mandatory Windows Safety Checklist before opening a pull request.

DeskSplit is licensed under the **MIT License** — see [LICENSE](LICENSE).
