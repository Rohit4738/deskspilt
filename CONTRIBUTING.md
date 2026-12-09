# Contributing to DeskSplit

Thank you for your interest in contributing to **DeskSplit**! Whether you are fixing a typo, improving documentation, adding unit tests, or building new features, you are welcome here.

---

## Getting Started

### Prerequisites

- **Windows 10 or Windows 11**
- **[.NET 7 SDK (or newer)](https://dotnet.microsoft.com/download/dotnet/7.0)** (`dotnet --version` should report `7.0.x` or higher)
- **Git**

### Set Up Your Local Copy

```powershell
git clone https://github.com/Rohit4738/deskspilt.git
cd deskspilt
dotnet build DeskSplit.sln
dotnet run --project tests/DeskSplit.Tests
```

If all tests print `PASS` and the command exits with code `0`, your environment is ready!

### Development Workflow

1. **Create a new branch** from `main` for your change:
   ```powershell
   git checkout -b fix/short-description
   ```
2. **Keep changes focused and small.** Follow the existing architecture:
   - `src/DeskSplit.Core`: Pure C# contracts, safety/rollback coordinator, WASAPI/Win32 services, and JSON storage. No UI dependencies.
   - `src/DeskSplit.App`: WPF user interface consuming `DeskSplit.Core`.
   - `tests/DeskSplit.Tests`: Zero-dependency deterministic unit tests using fakes/mocks.
3. **Run the build and all tests** before opening a pull request:
   ```powershell
   dotnet build DeskSplit.sln --configuration Release
   dotnet run --project tests/DeskSplit.Tests --configuration Release
   ```
4. **Open a Pull Request** describing what you changed, why, and how you tested it.

---

## Mandatory Windows Safety Checklist (Required for Every PR)

Before submitting a pull request, please verify **every** item below against [SAFETY_POLICY.md](SAFETY_POLICY.md). Pull requests that violate any of these rules cannot be merged.

- [ ] **No Admin / UAC Elevation:** The app continues to run strictly as `asInvoker` with no elevation prompts.
- [ ] **No Registry Edits:** No reads/writes to `HKLM` or `HKCU` for persistence, startup, or audio/window hacks.
- [ ] **No Drivers, Services, or Scheduled Tasks:** No kernel/virtual audio drivers, Windows services, or hidden background processes.
- [ ] **Documented User-Mode APIs Only:** Uses only documented WASAPI, Win32, and public `IVirtualDesktopManager` APIs. No `IVirtualDesktopManagerInternal`, DLL injection, or process hooking.
- [ ] **Never Alter System Default Audio Device:** Never changes Windows' default playback/communication device or disables audio endpoints.
- [ ] **Never Terminate Third-Party Processes:** Window management is strictly non-destructive (minimize/restore only).
- [ ] **Journal-First & Rollback Safe:** Any new mutable state is recorded in `RecoveryJournal` *before* being applied, rolls back on partial failure, and preserves independent user edits during restore.
- [ ] **Scoped Storage & Clean Uninstall:** All persistent files live strictly inside `%LocalAppData%\DeskSplit` and are removed by `DeskSplitPaths.ResetAllDeskSplitData()`.
- [ ] **Tests Pass:** `dotnet run --project tests/DeskSplit.Tests` passes with exit code `0`.

---

## Code Style & Quality Notes

- Target `net7.0-windows` with `<Nullable>enable</Nullable>` and `<ImplicitUsings>enable</ImplicitUsings>`.
- Keep `tests/DeskSplit.Tests` free of external NuGet dependencies so any contributor can run tests offline out of the box.
- Document public interfaces and non-obvious Windows API behaviors clearly.
