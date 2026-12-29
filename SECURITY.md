# Security Policy

## Supported Versions

Only the current `1.0.x` release line on Windows 10 and Windows 11 (x64) receives security updates.

| Version | Supported |
| --- | --- |
| `1.0.x` | Yes |
| `< 1.0.0` | No |

## Reporting a Vulnerability

Please report security issues through GitHub Private Vulnerability Reporting (**Security** tab -> **Advisories** -> **Report a vulnerability**). If private reporting isn't available, open a minimal issue asking for private contact without posting exploit details.

We target acknowledgment within 72 hours and follow up with a remediation plan once confirmed.

## Security and Privacy Boundaries

DaemonSleeper is built to minimize privilege exposure and stay strictly local:

- **100% user-mode:** Zero kernel drivers (`.sys`) and zero DLL injection. DaemonSleeper uses documented Win32 APIs (ETW, SCM, `QueryFullProcessImageNameW`, `GetProcessIoCounters`, and named pipes).
- **Zero telemetry and zero outbound network calls:** The service, tray host, and UI make no outbound network requests and collect no analytics or crash data.
- **49-entry `ImmutableDenyList`:** A hardcoded `FrozenSet` prevents DaemonSleeper from stopping or reconfiguring kernel anti-cheats, DRM/licensing services, critical display/audio/gaming OS services, and core Windows OS or Defender processes.
- **Reversible SCM changes:** Managed services are only switched to `Manual` (never `Disabled`) after saving their original startup modes atomically to `%ProgramData%\DaemonSleeper\baseline.json`, which is protected with admin-only write ACLs (read-only for standard users) and reparse-point checks.
- **Hardened Named Pipe IPC:** The service claims `\\.\pipe\DaemonSleeper.Ipc` with `FILE_FLAG_FIRST_PIPE_INSTANCE`, explicitly denies `NetworkSid`, grants `InteractiveSid` read/write only (no `CreateNewInstance`), and enforces a 4 KB request cap. The Medium-IL tray and UI clients connect with `TokenImpersonationLevel.Anonymous`.

## Unsigned Binaries, SmartScreen, and False Positives

Release binaries are built publicly from source in GitHub Actions, published with `SHA256SUMS.txt` and SLSA build provenance attestations, and submitted to Microsoft WDSI before public announcement. Because initial releases aren't signed with a paid EV certificate, Windows SmartScreen or heuristic scanners may still flag them.

Never disable Windows Defender to run DaemonSleeper. Verify the SHA-256 checksums and GitHub attestations (`gh attestation verify`), check the VirusTotal links in the Release Notes, or build every binary from source. An application for free open-source code signing through the SignPath Foundation is planned once the project has initial release history.
