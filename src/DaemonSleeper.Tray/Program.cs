using DaemonSleeper.Core.Ipc;

namespace DaemonSleeper.Tray;

internal static class Program
{
    private static void Main()
    {
        Mutex? singleInstance = null;
        bool createdNew;
        try
        {
            singleInstance = new Mutex(
                initiallyOwned: true,
                name: UiDisplayHelpers.TraySingleInstanceMutexName,
                out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // Another instance already owns the Local\ mutex under a higher privilege level.
            return;
        }

        using (singleInstance)
        {
            if (!createdNew)
            {
                return;
            }

            NativeTrayInterop.EnablePerMonitorDpiAwareness();
            NativeTrayInterop.EnableDarkModeForMenus();
            TrayHost.Run();
        }
    }
}
