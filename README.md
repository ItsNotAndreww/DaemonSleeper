# DaemonSleeper

[![Latest Release](https://img.shields.io/github/v/release/ItsNotAndreww/DaemonSleeper)](https://github.com/ItsNotAndreww/DaemonSleeper/releases/latest)
![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20x64-blue)
[![License: MIT](https://img.shields.io/badge/License-MIT-green)](LICENSE)
[![Build Provenance](https://img.shields.io/badge/SLSA-GitHub%20Attestations-blue)](https://github.com/ItsNotAndreww/DaemonSleeper/attestations)

DaemonSleeper puts idle background services and helper processes for heavy desktop suites and game launchers to sleep once you close the main app. It wakes them on demand via real-time ETW process monitoring the moment you reopen the app, without permanently disabling services or touching anti-cheats.

`C# / .NET 10 | 100% user-mode (zero kernel drivers) | Zero telemetry | MIT licensed`

[Download Latest](https://github.com/ItsNotAndreww/DaemonSleeper/releases/latest) | [Supported Profiles](#supported-profiles-v10) | [Safety & Anti-Cheat](#safety-and-anti-cheat-compatibility) | [SmartScreen Note](#unsigned-binaries-and-smartscreen)

![DaemonSleeper sleeping Overwolf and freeing 278 MB Private Working Set](assets/before-after.gif)

*Live capture on Windows 10 x64: closing Overwolf to tray triggers the cooldown (recorded with a 15s cooldown, sped up 4x) and frees 278.1 MB Private Working Set automatically, matching Windows Task Manager.*

## Why This Exists

Closing Adobe Creative Cloud, Overwolf/CurseForge, or modern game launchers still leaves background daemons, Chromium helpers, and Windows services sitting in memory all day. Manual `taskkill` scripts or one-off service tweaks can interrupt cloud syncs or leave services stuck as `Disabled` when you need them again.

1. **Real-time ETW monitor:** Watches process start and exit events directly through Windows ETW with zero polling.
2. **Cooldown and `IoGuard` check:** After the profile cooldown expires, `IoGuard` checks `GetProcessIoCounters` so I/O-guarded helpers must stay below 8 KB/s across 3 consecutive 5-second windows before sleeping.
3. **Safe sleep with rollback baseline:** Records each managed service's original startup mode atomically in `baseline.json`, sets managed services to `Manual` (never `Disabled`), and stops whitelisted idle helpers.
4. **On-demand wake:** Reopening the app immediately wakes any managed services marked `startOnWake`.

## Supported Profiles (v1.0)

All 9 shipped JSON profiles in `src/DaemonSleeper.Service/profiles/` (copied to `profiles/` in release builds) are verified end-to-end on Windows 10 x64. Uninstalled apps are separated into a Not Installed section and skipped by auto-sleep so they never touch unrelated processes or inflate saved memory totals.

Memory savings are measured strictly as real **Private Working Set** (`PrivateWorkingSetSize`), matching Windows Task Manager 1:1. For example, Overwolf / Outplayed frees ~280-315 MB Private Working Set 45s after closing to tray.



| Profile | Default | Triggers | Managed Services & Helpers | Notes |
| --- | --- | --- | --- | --- |
| **Adobe Creative Cloud** (`adobe-cc`) | ON | `Photoshop.exe`, `Illustrator.exe`, `Adobe Premiere Pro.exe`, `AfterFX.exe`, `InDesign.exe`, `Lightroom.exe`, `LightroomCC.exe`, `Acrobat.exe`, `AcroRd32.exe`, `Adobe Media Encoder.exe`, `Adobe Audition.exe`, `Bridge.exe` (plus visible `Creative Cloud.exe` window) | `AdobeUpdateService`, `AdobeARMservice`, plus 16 helpers (`Creative Cloud.exe`, `CoreSync.exe`, `CCLibrary.exe`, path-filtered `node.exe`, etc.) | Pauses cloud sync and font updates after closing to tray until reopened. Genuine Service (`AGSService`/`AGMService`) is never touched. |
| **Battle.net** (`battle-net`) | ON | `Battle.net.exe`, `Battle.net Launcher.exe` | `battlenet_helpersvc`, path-filtered `Agent.exe` and `AgentHelper.exe`, `Battle.net Helper.exe` | Stops Battle.net Update Agent after patching finishes. Call of Duty RICOCHET anti-cheat is never touched. |
| **CurseForge** (`curseforge`) | ON | Visible `CurseForge.exe` window | `CurseForge.exe` (standalone Electron processes, I/O-guarded) | Sleeps standalone CurseForge background Electron processes 15s after closing to tray; pauses background mod updates until reopened. |
| **EA App** (`ea-app`) | ON | `EADesktop.exe`, `EALauncher.exe`, `EAUpdater.exe`, `Link2EA.exe` | `EABackgroundService`, `EALocalHostSvc.exe`, `EAConnect_microsoft.exe` | Stops `EABackgroundService` after cloud saves settle. EA Javelin anti-cheat is never touched. |
| **Epic Games Launcher** (`epic-games`) | ON | `EpicGamesLauncher.exe` | `EpicOnlineServices`, `EpicWebHelper.exe` | Keeps `EpicOnlineServices` set to `Manual` so cross-play titles can still launch it on demand. |
| **GOG Galaxy** (`gog-galaxy`) | ON | `GalaxyClient.exe` | `GalaxyClientService`, `GalaxyCommunication`, `GalaxyClient Helper.exe` | Stops Galaxy services and Chromium helpers once cloud save syncs complete. |
| **Overwolf / Outplayed** (`overwolf`) | **OFF** | Visible `Overwolf.exe` or `OverwolfBrowser.exe` windows | `OverwolfUpdater`, `Overwolf.exe`, `OverwolfBrowser.exe`, `OverwolfHelper.exe`, `OverwolfHelper64.exe`, `OverwolfLauncher.exe` | Default OFF. Stays active while any Overwolf window is open and sleeps 45s after closing to tray; launch Outplayed directly or leave OFF for headless tray/overlay use (auto-clipping or in-game overlays). |
| **Rockstar Games Launcher** (`rockstar-launcher`) | ON | Path-filtered `Launcher.exe` and `LauncherPatcher.exe` (`\Rockstar Games\Launcher\`) | `Rockstar Service`, `SocialClubHelper.exe` | Stops Rockstar background helpers after exit. BattlEye and Windows WebView2 are never touched. |
| **Ubisoft Connect** (`ubisoft-connect`) | ON | `UbisoftConnect.exe`, `upc.exe`, `UbisoftGameLauncher.exe`, `UbisoftConnectUpdater.exe` | `UpcElevationService`, `UplayService.exe`, `UplayWebCore.exe`, `UbisoftExtension.exe` | Stops `UpcElevationService` and Chromium helpers after exit and cloud save sync. |

Adobe Creative Cloud (`Creative Cloud.exe`), CurseForge (`CurseForge.exe`), and Overwolf / Outplayed (`Overwolf.exe`, `OverwolfBrowser.exe`) use Session-1 visible-window tracking from the tray host so their windows stay Active while open and sleep automatically after closing to tray. Minimize-to-tray game launchers like EA App and Ubisoft Connect remain pure process triggers and stay Active until you exit them from the tray so games and downloads aren't interrupted.

## Footprint & Architecture

DaemonSleeper splits its background work from the desktop window so idle RAM stays tiny all day. Measured on Windows 10 x64 with all 8 profiles loaded:

| Binary | Packaging | Size | Idle Working Set | Idle Private Memory | Role |
| --- | --- | --- | --- | --- | --- |
| `DaemonSleeper.Service.exe` | NativeAOT | 4.89 MB | ~32.9 MB WS | ~24.2 MB Private | LocalSystem service (ETW watcher, SCM control, named-pipe IPC) |
| `DaemonSleeper.Tray.exe` | NativeAOT Win32 | 2.70 MB | ~2.1 MB WS (capped < 10 MB) | ~3.6 MB Private (0 handle drift) | 24/7 native tray icon, dark popup menu, notifications, Session-1 window tracker |
| `DaemonSleeper.UI.exe` | Single-file WinForms | 49.39 MB | **0 MB** (when closed) | **0 MB** (when closed) | On-demand status window; exits completely when closed |

## Install

Official builds are published only on [GitHub Releases](https://github.com/ItsNotAndreww/DaemonSleeper/releases). Both downloads are zero-dependency for Windows 10 and Windows 11 (x64) and don't require an installed .NET runtime.

| Package | Best For | Install / Uninstall |
| --- | --- | --- |
| `DaemonSleeper-Setup-v1.0.1.exe` | **Recommended** Inno Setup installer | Guided wizard; uninstall via Windows Settings |
| `DaemonSleeper-v1.0.1-win-x64.zip` | Portable ZIP with `install.ps1` / `uninstall.ps1` | Elevated PowerShell scripts (supports `-KeepConfig`) |

WinGet package submission is planned right after v1.0.1.

### Option 1: Windows Installer (Recommended)

1. Download `DaemonSleeper-Setup-v1.0.1.exe` from [GitHub Releases](https://github.com/ItsNotAndreww/DaemonSleeper/releases/latest) and run it.
2. Follow the setup wizard. It installs the `DaemonSleeper` Windows service (`auto` startup with bounded crash recovery), registers `DaemonSleeper.Tray.exe` under `HKLM\...\Run`, adds a Start Menu shortcut, and launches the tray host de-elevated.

Re-running the installer cleanly stops running processes and performs an in-place upgrade. To uninstall and automatically restore all managed services back to their original startup modes, use **Windows Settings -> Apps -> Installed apps -> DaemonSleeper**.

### Option 2: Portable ZIP (PowerShell)

1. Download `DaemonSleeper-v1.0.1-win-x64.zip` from [GitHub Releases](https://github.com/ItsNotAndreww/DaemonSleeper/releases/latest) and extract it.
2. Open PowerShell as Administrator in the extracted folder and run:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

`install.ps1` copies `DaemonSleeper.Service.exe`, `DaemonSleeper.Tray.exe`, `DaemonSleeper.UI.exe`, and `profiles\` to `C:\Program Files\DaemonSleeper`, sets up the Windows service, creates a Start Menu shortcut, registers tray autostart, and launches the tray host de-elevated via `explorer.exe`.

To uninstall and restore all managed services back to their original startup modes:

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
```

Pass `-KeepConfig` to preserve `%ProgramData%\DaemonSleeper` (`baseline.json` and `settings.json`). If `--restore` exits non-zero, `uninstall.ps1` prints manual recovery instructions and preserves `baseline.json` automatically.

### Verify Your Download

Every release publishes `SHA256SUMS.txt` alongside GitHub SLSA build provenance attestations. Verify the installer or portable ZIP in PowerShell before running it:

```powershell
# Compare SHA-256 hash against SHA256SUMS.txt
(Get-FileHash .\DaemonSleeper-Setup-v1.0.1.exe -Algorithm SHA256).Hash.ToLowerInvariant()
Get-Content .\SHA256SUMS.txt

# Verify SLSA build provenance attestation (requires GitHub CLI)
gh attestation verify .\DaemonSleeper-Setup-v1.0.1.exe -R ItsNotAndreww/DaemonSleeper
```

## Safety and Anti-Cheat Compatibility

DaemonSleeper runs strictly in user mode with zero kernel drivers and zero permanent system changes. Every sleep cycle runs through multiple guardrails before touching a service or process:

- **49-entry `ImmutableDenyList`:** A hardcoded `FrozenSet` blocks kernel anti-cheats (Vanguard, EAC, BattlEye, FACEIT, EA AntiCheat, PunkBuster, RICOCHET, HoYoKProtect, GameGuard, XIGNCODE), DRM/licensing services (`AGSService`, `AGMService`, `AdobeGCClient`, `AdskLicensingService`, `AdskNLM`), display/audio/gaming OS services (`NVDisplay.ContainerLocalSystem`, `AMD External Events Utility`, `ClickToRunSvc`, `GamingServices`, `SteelSeriesSonar`, `WavelinkSEService`), and critical Windows OS/Defender processes.
- **SCM `Manual` only (never `Disabled`):** Before switching a service to `Manual`, the service records its original startup mode atomically in `%ProgramData%\DaemonSleeper\baseline.json`. Services already set to `Disabled` in SCM or `baseline.json` are skipped untouched, and active service-host PIDs are never terminated.
- **`pathContains` path verification:** Generic executable names (`node.exe`, `Agent.exe`, `AgentHelper.exe`, `Launcher.exe`) require a full-path substring match via `QueryFullProcessImageNameW`. If the path can't be read, the process is skipped safely.
- **`IoGuard` I/O check:** Processes marked `requireIoIdle: true` must drop below 8 KB/s across 3 consecutive 5-second windows (`GetProcessIoCounters`) before sleeping. A 10-minute deferral cap (`SyncDeferredTimeout`) aborts the sleep pass instead of killing an active sync.
- **`Loop-Breaker` & Respawn Grace:** When a managed helper spawns while a profile is sleeping, a 15-second default grace window (45s for Overwolf / Outplayed) lets launching apps start their main trigger and wake services with zero strikes. If 3 grace windows expire without a trigger inside 10 minutes, the profile enters `LoopBroken` and pauses automatic sleeping until restart.
- **Hardened Named Pipe IPC:** The service listens on `\\.\pipe\DaemonSleeper.Ipc` with `FILE_FLAG_FIRST_PIPE_INSTANCE`, explicitly denies `NetworkSid`, grants `InteractiveSid` read/write only (no `CreateNewInstance`), and enforces a 4 KB request cap. The Medium-IL tray and UI clients connect with `TokenImpersonationLevel.Anonymous`.
- **1-Click Restore & `--restore` CLI:** Click **1-Click Restore All** in the status window or tray menu to pause all profiles in-place and restore every recorded service back to its original startup mode. From an elevated shell, `DaemonSleeper.Service.exe --restore` stops the `DaemonSleeper` service first and restores every recorded service from `baseline.json` without editing `settings.json`.

### What DaemonSleeper Does Not Do

- **Not a Windows debloater or OS optimizer:** It never modifies core Windows components, Windows Defender, Windows Update, or system registry policies.
- **No artificial RAM trimming:** It never calls `EmptyWorkingSet` on other apps and never flushes the Windows Standby file cache.
- **No magic FPS claims:** On systems with plenty of free RAM, sleeping idle helpers won't magically raise game FPS. The benefit is stopping idle third-party daemons from holding private memory and burning background CPU or disk I/O.
- **Zero kernel or game interference:** It never loads `.sys` kernel drivers, never injects DLLs, and never touches anti-cheats or active games.

## Unsigned Binaries and SmartScreen

- **Windows SmartScreen:** Initial releases aren't signed with a paid EV code-signing certificate, so SmartScreen may show an "Unknown publisher" prompt on first run. After verifying the checksum or attestation, select **More info -> Run anyway**.
- **Windows 11 Smart App Control:** Systems with Smart App Control enforced (`On`) may block unsigned binaries. Check your current status in PowerShell with `Get-MpComputerStatus | Select-Object SmartAppControlState`.
- **Antivirus and Microsoft WDSI:** Every release links to VirusTotal scan results in the Release Notes and is submitted to Microsoft WDSI before public announcement. Never disable Windows Defender to run DaemonSleeper; verify hashes and attestations or build from source instead.
- **Code signing roadmap:** A SignPath Foundation free open-source code signing application is planned once the project builds initial release history. See [SECURITY.md](SECURITY.md) for security boundaries and vulnerability reporting.

## Contributing a Profile

In the source repository, profiles live in `src/DaemonSleeper.Service/profiles/*.json` (copied to `profiles/` in the release archive) and are validated at startup and in CI. Every profile must keep `triggerProcesses` and `managedProcesses` strictly disjoint, exclude all deny-listed entries, and order `managedProcesses` parent-before-child.

```json
{
  "id": "example-suite",
  "displayName": "Example Suite",
  "defaultEnabled": true,
  "cooldownSeconds": 60,
  "uiWarning": "Stops Example Suite background updater and helper after exit.",
  "detectServices": [
    "ExampleUpdaterSvc"
  ],
  "detectPaths": [
    "%ProgramFiles%\\Example Suite"
  ],
  "triggerProcesses": [
    "ExampleApp.exe",
    {
      "executableName": "Launcher.exe",
      "pathContains": "\\Example Suite\\"
    }
  ],
  "managedServices": [
    {
      "name": "ExampleUpdaterSvc",
      "startOnWake": true
    }
  ],
  "managedProcesses": [
    {
      "executableName": "ExampleSync.exe",
      "requireIoIdle": true
    },
    {
      "executableName": "ExampleHelper.exe",
      "requireIoIdle": false,
      "pathContains": "\\Example Suite\\"
    }
  ]
}
```

Include a concise `uiWarning` explaining any side effects (for example, paused overlays or auto-clipping), and set `defaultEnabled` to `false` if sleeping can disrupt active gaming or recording workflows.

## Building & Verifying from Source

Prerequisites on Windows x64:
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Visual Studio 2022 (or Build Tools) with the **Desktop development with C++** workload (MSVC x64 linker + Windows 10/11 SDK for NativeAOT)

Build and run unit tests:

```powershell
dotnet build DaemonSleeper.sln -c Release -warnaserror
dotnet test DaemonSleeper.sln -c Release --no-build --filter "Category!=Integration"
```

Publish all three release binaries:

```powershell
dotnet publish src/DaemonSleeper.Service -c Release -r win-x64 -warnaserror
dotnet publish src/DaemonSleeper.Tray -c Release -r win-x64 -warnaserror
dotnet publish src/DaemonSleeper.UI -c Release -r win-x64 -warnaserror
```

Test safely without touching SCM or processes from an elevated PowerShell prompt:

```powershell
.\src\DaemonSleeper.Service\bin\Release\net10.0-windows\win-x64\publish\DaemonSleeper.Service.exe --console --dry-run
```

## License

MIT. See [LICENSE](LICENSE).
