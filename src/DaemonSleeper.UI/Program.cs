using DaemonSleeper.Core.Ipc;

namespace DaemonSleeper.UI;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        uint wmActivate = NativeDarkChrome.RegisterWindowMessageW(UiDisplayHelpers.UiActivateWindowMessageName);

        Mutex? singleInstance = null;
        bool createdNew;
        try
        {
            singleInstance = new Mutex(
                initiallyOwned: true,
                name: UiDisplayHelpers.UiSingleInstanceMutexName,
                out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            SignalExistingInstance(wmActivate);
            return;
        }

        using (singleInstance)
        {
            if (!createdNew)
            {
                SignalExistingInstance(wmActivate);
                return;
            }

            EventWaitHandle? activateEvent = null;
            try
            {
                activateEvent = new EventWaitHandle(
                    initialState: false,
                    mode: EventResetMode.AutoReset,
                    name: UiDisplayHelpers.UiActivateEventName);
            }
            catch (UnauthorizedAccessException)
            {
                // Fallback to broadcast window message activation if an orphaned elevated handle exists.
            }

            using (activateEvent)
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                NativeDarkChrome.EnableProcessDarkMode();

                using var controller = new StatusWindowController(wmActivate);
                StatusForm form = controller.Form;

                RegisteredWaitHandle? waitHandle = activateEvent is null
                    ? null
                    : ThreadPool.RegisterWaitForSingleObject(
                        activateEvent,
                        static (state, timedOut) =>
                        {
                            if (timedOut || state is not StatusForm targetForm || targetForm.IsDisposed)
                            {
                                return;
                            }

                            try
                            {
                                if (targetForm.IsHandleCreated)
                                {
                                    targetForm.BeginInvoke(targetForm.BringToForeground);
                                }
                            }
                            catch
                            {
                                // Ignore races while closing.
                            }
                        },
                        form,
                        Timeout.Infinite,
                        executeOnlyOnce: false);

                try
                {
                    Application.Run(form);
                }
                finally
                {
                    waitHandle?.Unregister(null);
                }
            }
        }
    }

    private static void SignalExistingInstance(uint wmActivate)
    {
        _ = NativeDarkChrome.AllowSetForegroundWindow(NativeDarkChrome.ASFW_ANY);

        try
        {
            if (EventWaitHandle.TryOpenExisting(UiDisplayHelpers.UiActivateEventName, out EventWaitHandle? existingEvent))
            {
                using (existingEvent)
                {
                    _ = existingEvent.Set();
                    return;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Fall through to broadcast window message.
        }
        catch (IOException)
        {
            // Fall through to broadcast window message.
        }

        if (wmActivate != 0)
        {
            _ = NativeDarkChrome.PostMessageW(NativeDarkChrome.HWND_BROADCAST, wmActivate, 0, 0);
        }
    }
}
