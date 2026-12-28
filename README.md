# DaemonSleeper

DaemonSleeper is a lightweight Windows utility that puts idle background services and helper processes for heavy desktop suites and game launchers to sleep once you close the main app. It wakes them back up via real-time ETW process monitoring the moment you reopen the app, without permanently disabling services or touching anti-cheats.

<!-- TODO: assets/before-after.gif -->

## Supported Profiles (v1.0)

DaemonSleeper ships with 9 audited JSON profiles in `profiles/`. Uninstalled apps stay hidden in the tray status window until detected or toggled visible.

| Profile | Default | Triggers | Managed Services & Helpers | Notes |
| --- | --- | --- | --- | --- |
| **Adobe Creative Cloud** (`adobe-cc`) | ON | `Creative Cloud.exe`, `Photoshop.exe`, `Illustrator.exe`, `Adobe Premiere Pro.exe`, `AfterFX.exe`, `InDesign.exe`, `Lightroom.exe`, `LightroomCC.exe`, `Acrobat.exe`, `AcroRd32.exe`, `Adobe Media Encoder.exe`, `Adobe Audition.exe`, `Bridge.exe` | `AdobeUpdateService`, `AdobeARMservice`, plus 15 helpers (`CoreSync.exe`, `CCLibrary.exe`, path-filtered `node.exe`, etc.) | Pauses cloud sync and font updates until reopened. Genuine Service (`AGSService`/`AGMService`) is never touched. |
| **Autodesk Suite** (`autodesk-suite`) | ON | `acad.exe`, `Fusion360.exe`, `FusionLauncher.exe` | `Autodesk Access Service Host`, `Autodesk Content Service`, plus 6 helpers (including path-filtered `streamer.exe`) | Stops updater, WebView2 UI hosts, and analytics after CAD closes. `AdskLicensingService` and SSO are never touched. |
| **Battle.net** (`battle-net`) | ON | `Battle.net.exe` | `battlenet_helpersvc`, path-filtered `Agent.exe`, `Battle.net Helper.exe` | Stops Battle.net Update Agent after patching finishes. Call of Duty RICOCHET anti-cheat is never touched. |
| **CurseForge / Overwolf** (`curseforge-overwolf`) | **OFF** | `CurseForge.exe` | `OverwolfUpdater`, `Overwolf.exe`, `OverwolfBrowser.exe`, `OverwolfHelper.exe`, `OverwolfLauncher.exe` | Default OFF. Leave OFF if you rely on Outplayed auto-clipping or in-game Overwolf overlays. |
| **EA App** (`ea-app`) | ON | `EADesktop.exe`, `EALauncher.exe` | `EABackgroundService`, `EALocalHostSvc.exe`, `EAConnect_microsoft.exe`, `Link2EA.exe` | Stops `EABackgroundService` after cloud saves settle. EA Javelin anti-cheat is never touched. |
| **Epic Games Launcher** (`epic-games`) | ON | `EpicGamesLauncher.exe` | `EpicOnlineServices`, `EpicWebHelper.exe` | Keeps `EpicOnlineServices` set to `Manual` so cross-play titles can still launch it on demand. |
| **GOG Galaxy** (`gog-galaxy`) | ON | `GalaxyClient.exe` | `GalaxyClientService`, `GalaxyCommunication`, `GalaxyClient Helper.exe` | Stops Galaxy services and Chromium helpers once cloud save syncs complete. |
| **Rockstar Games Launcher** (`rockstar-launcher`) | ON | Path-filtered `Launcher.exe` (`\Rockstar Games\Launcher\`) | `Rockstar Service`, `SocialClubHelper.exe`, `LauncherPatcher.exe` | Stops Rockstar background helpers after exit. BattlEye and Windows WebView2 are never touched. |
| **Ubisoft Connect** (`ubisoft-connect`) | ON | `UbisoftConnect.exe`, `upc.exe`, `UbisoftGameLauncher.exe` | `UpcElevationService`, `UplayService.exe`, `UplayWebCore.exe`, `UbisoftExtension.exe` | Stops `UpcElevationService` and Chromium helpers after exit and cloud save sync. |

## Safety Architecture

DaemonSleeper runs strictly in user mode with zero kernel drivers and zero permanent system changes. Every sleep cycle runs through multiple guardrails before touching a service or process:

- **49-entry `ImmutableDenyList`:** A hardcoded `FrozenSet` blocks kernel anti-cheats (Vanguard, EAC, BattlEye, FACEIT, EA AntiCheat, PunkBuster, RICOCHET, HoYoKProtect, GameGuard, XIGNCODE), DRM/licensing services (`AGSService`, `AGMService`, `AdobeGCClient`, `AdskLicensingService`, `AdskNLM`), display/audio/gaming OS services (`NVDisplay.ContainerLocalSystem`, `AMD External Events Utility`, `ClickToRunSvc`, `GamingServices`, `SteelSeriesSonar`, `WavelinkSEService`), and critical Windows OS/Defender processes.
- **SCM `Manual` only (never `Disabled`):** Before switching a service to `Manual`, the service records its original startup mode in `%ProgramData%\DaemonSleeper\baseline.json`. Services already set to `Disabled` in SCM or `baseline.json` are skipped untouched, and active service-host PIDs are never terminated.
- **`pathContains` path verification:** Generic executable names (`node.exe`, `Agent.exe`, `streamer.exe`, `Launcher.exe`) require a full-path substring match via `QueryFullProcessImageNameW`. If the path can't be read, the process is skipped safely.
- **`IoGuard` I/O check:** Processes marked `requireIoIdle: true` must drop below 8 KB/s across 3 consecutive 5-second windows (`GetProcessIoCounters`) before sleeping. A 10-minute deferral cap (`SyncDeferredTimeout`) aborts the sleep pass instead of killing an active sync.
- **`Loop-Breaker`:** If managed processes for a sleeping profile respawn more than 3 times inside 10 minutes, the profile enters `LoopBroken` and pauses automatic sleeping until restart.
- **Hardened Named Pipe IPC:** The service listens on `\\.\pipe\DaemonSleeper.Ipc` with `FILE_FLAG_FIRST_PIPE_INSTANCE`, explicitly denies `NetworkSid`, grants `InteractiveSid` read/write only (no `CreateNewInstance`), and enforces a 4 KB request cap. The Medium-IL tray client connects with `TokenImpersonationLevel.Anonymous`.
- **1-Click Restore & `--restore` CLI:** Click **1-Click Restore All** in the tray window to pause all profiles in-place and restore every recorded service back to its original startup mode. From an elevated shell, `DaemonSleeper.Service.exe --restore` stops the `DaemonSleeper` service first and restores every recorded service from `baseline.json` without editing `settings.json`.

## Quick Start

Release archives are zero-dependency for Windows 10 and Windows 11 (x64) and don't require an installed .NET runtime.

1. Download and extract `DaemonSleeper-v1.0.0-win-x64.zip` (verify against `SHA256SUMS.txt` if desired).
2. Open PowerShell as Administrator in the extracted folder and run:

```powershell
.\install.ps1
```

`install.ps1` copies binaries and `profiles\` to `C:\Program Files\DaemonSleeper`, creates or updates the `DaemonSleeper` Windows service (`delayed-auto` with bounded crash recovery), registers `DaemonSleeper.Tray.exe` under `HKLM\...\Run`, starts the service, and launches the tray app de-elevated via `explorer.exe`. Re-running `install.ps1` cleanly stops existing processes and performs an in-place upgrade.

To uninstall and restore all managed services back to their original startup modes:

```powershell
.\uninstall.ps1
```

Pass `-KeepConfig` to preserve `%ProgramData%\DaemonSleeper` (`baseline.json` and `settings.json`). If `--restore` exits non-zero, `uninstall.ps1` prints manual recovery instructions and preserves `baseline.json` automatically.

## Contributing a Profile

Profiles live in `src/DaemonSleeper.Service/profiles/*.json` and are validated at startup and in CI. Every profile must keep `triggerProcesses` and `managedProcesses` strictly disjoint, exclude all deny-listed entries, and order `managedProcesses` parent-before-child.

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

Publish release binaries:

```powershell
dotnet publish src/DaemonSleeper.Service -c Release -r win-x64 -warnaserror
dotnet publish src/DaemonSleeper.Tray -c Release -r win-x64 -warnaserror
```

Test safely without touching SCM or processes from an elevated PowerShell prompt:

```powershell
.\src\DaemonSleeper.Service\bin\Release\net10.0-windows\win-x64\publish\DaemonSleeper.Service.exe --console --dry-run
```

## License

MIT. See [LICENSE](LICENSE).
