# DeskSplit

**Safe, reversible user-mode workspace splitter for Windows 10 & Windows 11.**

DeskSplit helps you focus by turning your open apps and audio into clean, one-click workspace sessions—without touching system defaults, drivers, or the Windows Registry.

---

## What is DeskSplit?

When you switch between work, study, gaming, or a call, you often want a specific setup:
- Mute distracting background apps (like chat or music) or lower their volume during a focus session.
- Minimize clutter windows safely without closing or losing your work.
- Inspect which apps are open across your **Windows Virtual Desktops** and see active per-app audio sessions at a glance.
- Save those rules as reusable **Profiles**, start a session with one click, and **restore everything back to how it was** when you're done.

And if you manually unmute an app, adjust a slider, or restore a window yourself while a session is active, **DeskSplit respects your manual change** and will not overwrite it when the session ends.

---

## Windows Safety & System Integrity Guarantees

DeskSplit is engineered to be completely safe on any Windows PC:

- **No Administrator Rights Required:** Runs as a standard user (`asInvoker`). Never asks for UAC elevation.
- **No Windows Registry Edits:** Never writes to `HKLM` or `HKCU`.
- **No Drivers or Background Services:** Installs zero virtual audio cables, kernel drivers, scheduled tasks, or hidden services.
- **Documented User-Mode APIs Only:** Uses only official Windows WASAPI (`MMDeviceEnumerator`, `IAudioSessionManager2`, `ISimpleAudioVolume`), Win32 window APIs, and the public `IVirtualDesktopManager` COM interface.
- **System Defaults Untouched:** Never changes your default Windows playback device or mutes master system audio.
- **Automatic Rollback & Crash Recovery:** Original app states are saved to a local recovery journal *before* changes are applied. If starting a session fails partway, or if your PC shuts down unexpectedly, DeskSplit safely restores your previous state.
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

Because DeskSplit refuses to use undocumented hacks, DLL injection, or custom drivers, two Windows platform rules apply:

1. **Per-App Output Device Routing (`ms-settings:apps-volume`)**  
   Windows does not provide a documented public user-mode API for a third-party app to force another running application onto a different audio output device (for example, sending a browser to speakers and a game to headphones). Instead of risky workarounds, DeskSplit gives you a one-click button to open Windows' official **App volume and device preferences** (`ms-settings:apps-volume`) where Windows handles per-app output routing natively.

2. **Virtual Desktop Window Movement (`IVirtualDesktopManager`)**  
   Microsoft's documented `IVirtualDesktopManager` COM interface lets apps inspect which Virtual Desktop any window belongs to, check if it is on the current desktop, and move windows **owned by the app itself**. By Windows security/design rules, `IVirtualDesktopManager` returns an access limitation when asked to move *third-party* windows across desktops. DeskSplit respects this boundary honestly—grouping and minimizing/restoring third-party windows safely without hooking `explorer.exe` or calling undocumented `IVirtualDesktopManagerInternal` APIs.

---

## Project Structure

```text
deskspilt/
├── DeskSplit.sln                 # Visual Studio / .NET 7 solution
├── src/
│   ├── DeskSplit.Core/           # Platform-safe core engine (contracts, WASAPI, Virtual Desktops,
│   │                             # session coordinator, recovery journal, JSON profile store)
│   └── DeskSplit.App/            # WPF desktop application (UI, ViewModels, asInvoker manifest)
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
