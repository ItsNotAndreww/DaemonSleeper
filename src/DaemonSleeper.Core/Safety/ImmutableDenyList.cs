using System.Collections.Frozen;

namespace DaemonSleeper.Core.Safety;

public static class ImmutableDenyList
{
    private static readonly FrozenSet<string> DeniedNames = new[]
    {
        // Kernel anti-cheat drivers, services, and tray helpers
        "vgk",
        "vgc",
        "vgtray",
        "EasyAntiCheat",
        "EasyAntiCheat_EOS",
        "BEService",
        "BEDaisy",
        "FACEITService",
        "faceitclient",
        "EAAntiCheatService",
        "EAAntiCheat.GameService",
        "PnkBstrA",
        "PnkBstrB",
        "randgrid",
        "atvi-randgrid_sr",
        "atvi-randgrid_msstore",
        "mhyprot2",
        "mhyprot3",
        "HoYoKProtect",
        "GameGuard",
        "xhunter1",

        // DRM and licensing services / processes
        "AGSService",
        "AGMService",
        "AdobeGCClient",
        "AdskLicensingService",
        "AdskNLM",

        // Critical Display / Audio / Gaming OS services and processes
        "NVDisplay.ContainerLocalSystem",
        "AMD External Events Utility",
        "ClickToRunSvc",
        "GamingServices",
        "GamingServicesNet",
        "SteelSeriesSonar",
        "WavelinkSEService",

        // Critical Windows OS and security services / processes
        "System",
        "Registry",
        "smss",
        "csrss",
        "wininit",
        "winlogon",
        "services",
        "lsass",
        "svchost",
        "dwm",
        "explorer",
        "audiodg",
        "MsMpEng",
        "WinDefend",
        "Sense",
        "SecurityHealthService"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlySet<string> Entries => DeniedNames;

    public static bool IsDenied(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath))
        {
            return false;
        }

        ReadOnlySpan<char> span = nameOrPath.AsSpan().Trim();
        int lastSep = span.LastIndexOfAny('\\', '/');
        if (lastSep >= 0)
        {
            span = span[(lastSep + 1)..];
        }

        if (span.IsEmpty)
        {
            return false;
        }

        string candidate = span.ToString();
        if (DeniedNames.Contains(candidate))
        {
            return true;
        }

        if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            candidate.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
        {
            return DeniedNames.Contains(candidate[..^4]);
        }

        return false;
    }

    public static void ThrowIfDenied(string nameOrPath)
    {
        if (IsDenied(nameOrPath))
        {
            throw new InvalidOperationException(
                $"Operation blocked: '{nameOrPath}' is protected by the immutable deny list.");
        }
    }
}
