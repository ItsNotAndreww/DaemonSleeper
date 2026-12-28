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

    public static string FormatProfileState(ProfileStatusDto profile) =>
        profile.Enabled &&
        profile.State.Equals("Cooldown", StringComparison.OrdinalIgnoreCase) &&
        profile.CooldownRemainingSeconds > 0
            ? $"Cooldown ({profile.CooldownRemainingSeconds}s)"
            : profile.State;
}
