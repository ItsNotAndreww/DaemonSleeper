using System.Globalization;

namespace DaemonSleeper.Core.Ipc;

public static class UiDisplayHelpers
{
    public const string TraySingleInstanceMutexName = @"Local\DaemonSleeper.Tray";
    public const string UiSingleInstanceMutexName = @"Local\DaemonSleeper.UI";
    public const string UiActivateEventName = @"Local\DaemonSleeper.UI.Activate";
    public const string UiActivateWindowMessageName = "DaemonSleeper.UI.Activate";
    public const string UiExecutableFileName = "DaemonSleeper.UI.exe";

    public static string ClampTooltip(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "DaemonSleeper";
        }

        return text.Length <= 63 ? text : string.Concat(text.AsSpan(0, 60), "...");
    }

    public static string FormatMegabytes(ulong bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MB");

    public static string FormatProfileState(ProfileStatusDto profile)
    {
        if (!profile.Enabled || profile.State.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            return "Disabled";
        }

        if (profile.State.Equals("Cooldown", StringComparison.OrdinalIgnoreCase))
        {
            return $"Sleeping in {Math.Max(0, profile.CooldownRemainingSeconds)}s";
        }

        if (profile.State.Equals("SyncDeferred", StringComparison.OrdinalIgnoreCase))
        {
            return "Waiting for I/O...";
        }

        if (profile.State.Equals("SyncDeferredTimeout", StringComparison.OrdinalIgnoreCase))
        {
            return "Skipped (busy >10m)";
        }

        if (profile.State.Equals("LoopBroken", StringComparison.OrdinalIgnoreCase))
        {
            return "Paused (respawn loop)";
        }

        if (profile.State.Equals("Awake", StringComparison.OrdinalIgnoreCase) ||
            profile.State.Equals("Active", StringComparison.OrdinalIgnoreCase))
        {
            return "Active";
        }

        if (profile.State.Equals("Sleeping", StringComparison.OrdinalIgnoreCase))
        {
            return "Sleeping";
        }

        return profile.State;
    }

    public static string FormatProfileSubtext(ProfileStatusDto profile)
    {
        if (!profile.IsInstalled)
        {
            return "Not Installed";
        }

        if (profile.Enabled && profile.State.Equals("SyncDeferred", StringComparison.OrdinalIgnoreCase))
        {
            return "App still busy";
        }

        return profile.RamSavedBytes > 0
            ? $"{FormatMegabytes(profile.RamSavedBytes)} saved"
            : $"{FormatMegabytes(0)} saved";
    }
}
