using System.Runtime.InteropServices;

namespace DaemonSleeper.UI;

internal static unsafe partial class NativeDarkChrome
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int SbHorz = 0;
    internal const uint ASFW_ANY = 0xFFFFFFFF;
    internal const nint HWND_BROADCAST = 0xFFFF;

    internal static void EnableProcessDarkMode()
    {
        if (!NativeLibrary.TryLoad("uxtheme.dll", out nint hUxTheme))
        {
            return;
        }

        try
        {
            // Ordinal #135: SetPreferredAppMode (ForceDark = 2 on Win10 1903+/Win11, TRUE = 1 on 1809)
            nint setModePtr = GetProcAddressByOrdinal(hUxTheme, 135);
            if (setModePtr != 0)
            {
                int mode = Environment.OSVersion.Version.Build >= 18362 ? 2 : 1;
                _ = ((delegate* unmanaged[Stdcall]<int, int>)setModePtr)(mode);
            }

            // Ordinal #136: FlushMenuThemes
            nint flushPtr = GetProcAddressByOrdinal(hUxTheme, 136);
            if (flushPtr != 0)
            {
                ((delegate* unmanaged[Stdcall]<void>)flushPtr)();
            }
        }
        catch
        {
            // Best-effort dark chrome; never fail UI startup if uxtheme ordinals change.
        }
    }

    internal static void ApplyDarkTitleBar(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }

        int enabled = 1;
        int hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        if (hr != 0)
        {
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
        }
    }

    internal static void ApplyDarkExplorerTheme(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }

        try
        {
            _ = SetWindowTheme(hwnd, "DarkMode_Explorer", null);
        }
        catch
        {
            // Fallback gracefully if theme API is unavailable.
        }
    }

    internal static void HideHorizontalScrollBar(nint hwnd)
    {
        if (hwnd != 0)
        {
            _ = ShowScrollBar(hwnd, SbHorz, false);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetProcAddress", SetLastError = true)]
    private static partial nint GetProcAddressByOrdinal(nint hModule, nint ordinal);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(
        nint hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    [LibraryImport("uxtheme.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetWindowTheme(nint hwnd, string? pszSubAppName, string? pszSubIdList);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    internal static partial uint RegisterWindowMessageW(string lpString);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AllowSetForegroundWindow(uint dwProcessId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowScrollBar(
        nint hWnd,
        int wBar,
        [MarshalAs(UnmanagedType.Bool)] bool bShow);
}
