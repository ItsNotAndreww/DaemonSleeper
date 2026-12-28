using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DaemonSleeper.Core.Ipc;

namespace DaemonSleeper.Tray;

internal sealed class TrayHost : IDisposable
{
    private const string WindowClassName = "DaemonSleeperTrayHostWnd";
    private const uint TrayIconId = 1;
    private const uint WmTrayIcon = NativeTrayInterop.WM_APP + 1;
    private const uint WmDrainQueue = NativeTrayInterop.WM_APP + 2;
    private const nuint TimerIdPoll = 1;
    private const nuint TimerIdWindowScan = 2;
    private const uint IdlePollIntervalMs = 5000;
    private const uint WindowScanIntervalMs = 3000;
    private const long WindowTriggerKeepaliveIntervalMs = 9000;

    private static TrayHost? s_instance;

    private readonly IpcPipeClient _client;
    private readonly uint _pollIntervalMs;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly ConcurrentQueue<Action> _uiQueue = new();
    private readonly Dictionary<string, string> _lastSeenStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly VisibleWindowScanner _windowScanner = new();
    private readonly List<string> _matchedWindowExesBuffer = [];

    private nint _hInstance;
    private nint _hWnd;
    private uint _wmTaskbarCreated;
    private uint _wmActivateUi;
    private nint _iconOnline;
    private nint _iconOffline;
    private nint _iconAttention;
    private nint _currentIcon;
    private string _currentTooltip = UiDisplayHelpers.ClampTooltip("DaemonSleeper - Connecting...");

    private ServiceStatusSnapshot? _lastSnapshot;
    private bool _serviceOnline;
    private bool _hasFormattedTooltipState;
    private bool _lastFormattedOnline;
    private bool _lastFormattedDryRun;
    private bool _lastFormattedAttention;
    private ulong _lastFormattedRamSavedBytes;
    private long _resultSequence;
    private long _appliedSequence;
    private bool _pollInFlight;
    private bool _actionInFlight;
    private bool _menuOpen;
    private bool _dialogOpen;
    private bool _trayAdded;
    private bool _startupWorkingSetTrimmed;
    private long _lastUiLaunchTickMs;
    private string[] _watchedWindowExes = [];
    private string[] _lastReportedWindowExes = [];
    private bool _windowScanTimerActive;
    private bool _windowReportInFlight;
    private bool _hasReportedWindowTriggers;
    private long _lastWindowReportTickMs;
    private bool _disposed;

    public TrayHost()
        : this(new IpcPipeClient(), IdlePollIntervalMs)
    {
    }

    internal TrayHost(IpcPipeClient client, uint pollIntervalMs = IdlePollIntervalMs)
    {
        _client = client;
        _pollIntervalMs = pollIntervalMs;
    }

    public static void Run()
    {
        using var host = new TrayHost();
        host.RunMessageLoop();
    }

    internal unsafe void RunMessageLoop()
    {
        s_instance = this;
        _hInstance = NativeTrayInterop.GetModuleHandleW(null);
        _wmTaskbarCreated = NativeTrayInterop.RegisterWindowMessageW("TaskbarCreated");
        _wmActivateUi = NativeTrayInterop.RegisterWindowMessageW(UiDisplayHelpers.UiActivateWindowMessageName);

        fixed (char* classNamePtr = WindowClassName)
        {
            NativeTrayInterop.WNDCLASSEXW wc = new()
            {
                cbSize = (uint)Unsafe.SizeOf<NativeTrayInterop.WNDCLASSEXW>(),
                lpfnWndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&WndProc,
                hInstance = _hInstance,
                lpszClassName = classNamePtr
            };

            if (NativeTrayInterop.RegisterClassExW(ref wc) == 0)
            {
                return;
            }
        }

        // Invisible top-level window (NOT HWND_MESSAGE) so broadcast WM_TASKBARCREATED reaches us
        // if explorer.exe restarts.
        nint createdHwnd = NativeTrayInterop.CreateWindowExW(
            dwExStyle: 0,
            lpClassName: WindowClassName,
            lpWindowName: "DaemonSleeper Tray",
            dwStyle: 0,
            x: 0,
            y: 0,
            nWidth: 0,
            nHeight: 0,
            hWndParent: 0,
            hMenu: 0,
            hInstance: _hInstance,
            lpParam: 0);
        Volatile.Write(ref _hWnd, createdHwnd);

        if (createdHwnd == 0)
        {
            return;
        }

        int iconSize = ResolveTrayIconSize(createdHwnd);
        _iconOnline = TrayIconFactory.CreateTrayIcon(iconSize, TrayVisualState.Online);
        _iconOffline = TrayIconFactory.CreateTrayIcon(iconSize, TrayVisualState.Offline);
        _iconAttention = TrayIconFactory.CreateTrayIcon(iconSize, TrayVisualState.Attention);
        _currentIcon = _iconOffline;

        AddOrUpdateTrayIcon(add: true);

        _ = NativeTrayInterop.SetTimer(_hWnd, TimerIdPoll, _pollIntervalMs, 0);
        StartPollStatus();

        while (NativeTrayInterop.GetMessageW(out NativeTrayInterop.MSG msg, 0, 0, 0) > 0)
        {
            _ = NativeTrayInterop.TranslateMessage(ref msg);
            _ = NativeTrayInterop.DispatchMessageW(ref msg);
        }
    }

    private static int ResolveTrayIconSize(nint hWnd)
    {
        try
        {
            uint dpi = NativeTrayInterop.GetDpiForWindow(hWnd);
            if (dpi >= 96)
            {
                int dpiSize = NativeTrayInterop.GetSystemMetricsForDpi(NativeTrayInterop.SM_CXSMICON, dpi);
                if (dpiSize >= 16)
                {
                    return dpiSize;
                }
            }
        }
        catch
        {
            // Fallback below on older Windows builds.
        }

        int fallback = NativeTrayInterop.GetSystemMetrics(NativeTrayInterop.SM_CXSMICON);
        return fallback >= 16 ? fallback : 16;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            TrayHost? host = s_instance;
            if (host is not null && Volatile.Read(ref host._hWnd) == hWnd)
            {
                if (msg == WmTrayIcon)
                {
                    host.HandleTrayIconMessage((uint)lParam);
                    return 0;
                }

                if (msg == WmDrainQueue)
                {
                    host.DrainUiQueue();
                    return 0;
                }

                if (msg == NativeTrayInterop.WM_TIMER)
                {
                    if (wParam == TimerIdPoll)
                    {
                        host.StartPollStatus();
                        return 0;
                    }

                    if (wParam == TimerIdWindowScan)
                    {
                        host.ScanAndReportWindowTriggers();
                        return 0;
                    }
                }

                if (host._wmTaskbarCreated != 0 && msg == host._wmTaskbarCreated)
                {
                    host.AddOrUpdateTrayIcon(add: true);
                    return 0;
                }

                if (msg == NativeTrayInterop.WM_CLOSE)
                {
                    NativeTrayInterop.DestroyWindow(hWnd);
                    return 0;
                }

                if (msg == NativeTrayInterop.WM_DESTROY)
                {
                    host.CleanupWindowResources();
                    NativeTrayInterop.PostQuitMessage(0);
                    return 0;
                }
            }
        }
        catch
        {
            // Never let a managed exception escape an [UnmanagedCallersOnly] Win32 callback (CLR FailFast).
            return 0;
        }

        return NativeTrayInterop.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void HandleTrayIconMessage(uint mouseMsg)
    {
        if (_disposed)
        {
            return;
        }

        if (mouseMsg == NativeTrayInterop.WM_LBUTTONUP)
        {
            LaunchOrFocusUi();
        }
        else if (mouseMsg is NativeTrayInterop.WM_RBUTTONUP or NativeTrayInterop.WM_CONTEXTMENU)
        {
            ShowContextMenu();
        }
    }

    private void PostToUiThread(Action action)
    {
        nint hWnd = Volatile.Read(ref _hWnd);
        if (_disposed || hWnd == 0)
        {
            return;
        }

        _uiQueue.Enqueue(action);
        _ = NativeTrayInterop.PostMessageW(hWnd, WmDrainQueue, 0, 0);
    }

    private void DrainUiQueue()
    {
        while (!_disposed && _uiQueue.TryDequeue(out Action? action))
        {
            try
            {
                action();
            }
            catch
            {
                // Keep message loop alive if a single UI callback throws.
            }
        }
    }

    private void StartPollStatus()
    {
        if (_disposed || _pollInFlight || _actionInFlight)
        {
            return;
        }

        _pollInFlight = true;
        long seq = ++_resultSequence;
        CancellationToken ct = _lifetimeCts.Token;

        _ = Task.Run(async () =>
        {
            IpcClientResult result = await SafeInvokeIpcAsync(() => _client.GetStatusAsync(ct)).ConfigureAwait(false);
            PostToUiThread(() =>
            {
                _pollInFlight = false;
                ApplyClientResult(result, seq);
            });
        });
    }

    private void StartProfileToggle(string profileId, bool enabled)
    {
        if (_disposed || _actionInFlight)
        {
            return;
        }

        _actionInFlight = true;
        long seq = ++_resultSequence;
        CancellationToken ct = _lifetimeCts.Token;

        _ = Task.Run(async () =>
        {
            IpcClientResult result = await SafeInvokeIpcAsync(
                () => _client.SetProfileEnabledAsync(profileId, enabled, ct)).ConfigureAwait(false);
            PostToUiThread(() =>
            {
                _actionInFlight = false;
                ApplyClientResult(result, seq);
            });
        });
    }

    private void StartManualWake(string profileId)
    {
        if (_disposed || _actionInFlight)
        {
            return;
        }

        _actionInFlight = true;
        long seq = ++_resultSequence;
        CancellationToken ct = _lifetimeCts.Token;

        _ = Task.Run(async () =>
        {
            IpcClientResult result = await SafeInvokeIpcAsync(
                () => _client.WakeProfileAsync(profileId, ct)).ConfigureAwait(false);
            PostToUiThread(() =>
            {
                _actionInFlight = false;
                ApplyClientResult(result, seq);
            });
        });
    }

    private void StartManualSleep(string profileId)
    {
        if (_disposed || _actionInFlight)
        {
            return;
        }

        _actionInFlight = true;
        long seq = ++_resultSequence;
        CancellationToken ct = _lifetimeCts.Token;

        _ = Task.Run(async () =>
        {
            IpcClientResult result = await SafeInvokeIpcAsync(
                () => _client.SleepProfileAsync(profileId, ct)).ConfigureAwait(false);
            PostToUiThread(() =>
            {
                _actionInFlight = false;
                ApplyClientResult(result, seq);
            });
        });
    }

    private static async Task<IpcClientResult> SafeInvokeIpcAsync(Func<Task<IpcClientResult>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new IpcClientResult(ServiceOnline: false, Response: null, TransportError: ex.Message);
        }
    }

    private void ExecuteRestoreAllWithConfirmation()
    {
        if (_disposed || _actionInFlight || _dialogOpen)
        {
            return;
        }

        _actionInFlight = true;
        _dialogOpen = true;
        int confirm;
        try
        {
            confirm = NativeTrayInterop.MessageBoxW(
                _hWnd,
                "Pause all DaemonSleeper profiles and restore all managed Windows services back to their original baseline startup modes?",
                "DaemonSleeper - 1-Click Restore All",
                NativeTrayInterop.MB_YESNO |
                NativeTrayInterop.MB_ICONWARNING |
                NativeTrayInterop.MB_DEFBUTTON2 |
                NativeTrayInterop.MB_SETFOREGROUND);
        }
        finally
        {
            _dialogOpen = false;
        }

        if (_disposed || confirm != NativeTrayInterop.IDYES)
        {
            _actionInFlight = false;
            return;
        }

        long seq = ++_resultSequence;
        CancellationToken ct = _lifetimeCts.Token;

        _ = Task.Run(async () =>
        {
            IpcClientResult result = await SafeInvokeIpcAsync(() => _client.RestoreAllAsync(ct)).ConfigureAwait(false);
            PostToUiThread(() =>
            {
                _actionInFlight = false;
                if (_disposed)
                {
                    return;
                }

                if (!result.ServiceOnline || result.Response is null)
                {
                    string err = result.TransportError ?? "Service offline.";
                    ApplyClientResult(result, seq);
                    ShowBalloonTip("DaemonSleeper - Restore Failed", err, NativeTrayInterop.NIIF_ERROR);
                    return;
                }

                string summary = result.Response.RestoreResult?.Summary
                    ?? result.Response.Error
                    ?? (result.Response.Ok ? "Restore completed." : "Restore failed.");

                ApplyClientResult(result, seq);
                ShowBalloonTip(
                    result.Response.Ok
                        ? "DaemonSleeper - Restore Complete"
                        : "DaemonSleeper - Restore Completed with Errors",
                    summary,
                    result.Response.Ok ? NativeTrayInterop.NIIF_INFO : NativeTrayInterop.NIIF_ERROR);
            });
        });
    }

    private void ApplyClientResult(IpcClientResult result, long sequence)
    {
        if (_disposed || sequence < _appliedSequence)
        {
            return;
        }

        _appliedSequence = sequence;

        if (!result.ServiceOnline || result.Response is null)
        {
            _serviceOnline = false;
            _lastSnapshot = null;
            UpdateWatchedWindowExes([]);
            UpdateTrayVisuals();
            return;
        }

        _serviceOnline = true;
        if (result.Response.Status is not null)
        {
            _lastSnapshot = result.Response.Status;
            CheckActionableStateTransitions(_lastSnapshot);
            UpdateWatchedWindowExes(_lastSnapshot.WindowTriggerExes);
        }

        UpdateTrayVisuals();
    }

    internal static bool ShouldSendWindowTriggerReport(
        IReadOnlyList<string> currentMatches,
        IReadOnlyList<string> lastReportedMatches,
        bool hasReported,
        long nowTicksMs,
        long lastReportTickMs,
        long keepaliveIntervalMs)
    {
        if (!AreExeSetsEqual(currentMatches, lastReportedMatches))
        {
            return true;
        }

        if (currentMatches.Count == 0)
        {
            return false;
        }

        return !hasReported || (nowTicksMs - lastReportTickMs) >= keepaliveIntervalMs;
    }

    private static bool AreExeSetsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        for (int i = 0; i < left.Count; i++)
        {
            if (!ContainsIgnoreCase(right, left[i]))
            {
                return false;
            }
        }

        for (int i = 0; i < right.Count; i++)
        {
            if (!ContainsIgnoreCase(left, right[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsIgnoreCase(IReadOnlyList<string> items, string value)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void UpdateWatchedWindowExes(IReadOnlyList<string> nextWatched)
    {
        if (nextWatched.Count == 0)
        {
            if (_watchedWindowExes.Length > 0 || _windowScanTimerActive)
            {
                _watchedWindowExes = [];
                _lastReportedWindowExes = [];
                _hasReportedWindowTriggers = false;
                _lastWindowReportTickMs = 0;

                if (_windowScanTimerActive && _hWnd != 0)
                {
                    _ = NativeTrayInterop.KillTimer(_hWnd, TimerIdWindowScan);
                    _windowScanTimerActive = false;
                }
            }

            return;
        }

        bool changed = !AreExeSetsEqual(_watchedWindowExes, nextWatched);
        if (changed)
        {
            _watchedWindowExes = [.. nextWatched];
        }

        if (!_windowScanTimerActive && _hWnd != 0)
        {
            if (NativeTrayInterop.SetTimer(_hWnd, TimerIdWindowScan, WindowScanIntervalMs, 0) != 0)
            {
                _windowScanTimerActive = true;
            }

            ScanAndReportWindowTriggers();
        }
        else if (changed)
        {
            ScanAndReportWindowTriggers();
        }
    }

    private void ScanAndReportWindowTriggers()
    {
        if (_disposed || !_serviceOnline || _watchedWindowExes.Length == 0 || _windowReportInFlight)
        {
            return;
        }

        _windowScanner.Scan(_watchedWindowExes, _matchedWindowExesBuffer);
        long nowTicks = Environment.TickCount64;

        if (!ShouldSendWindowTriggerReport(
            _matchedWindowExesBuffer,
            _lastReportedWindowExes,
            _hasReportedWindowTriggers,
            nowTicks,
            _lastWindowReportTickMs,
            WindowTriggerKeepaliveIntervalMs))
        {
            return;
        }

        string[] payload = _matchedWindowExesBuffer.Count == 0 ? [] : [.. _matchedWindowExesBuffer];
        string[] watchedAtDispatch = _watchedWindowExes;
        _windowReportInFlight = true;
        CancellationToken ct = _lifetimeCts.Token;

        _ = Task.Run(async () =>
        {
            IpcClientResult result = await SafeInvokeIpcAsync(
                () => _client.ReportWindowTriggersAsync(payload, ct)).ConfigureAwait(false);
            PostToUiThread(() =>
            {
                _windowReportInFlight = false;
                if (_disposed ||
                    !_serviceOnline ||
                    _watchedWindowExes.Length == 0 ||
                    !ReferenceEquals(_watchedWindowExes, watchedAtDispatch))
                {
                    return;
                }

                if (result.ServiceOnline && result.Response is { Ok: true })
                {
                    _lastReportedWindowExes = payload;
                    _hasReportedWindowTriggers = true;
                    _lastWindowReportTickMs = nowTicks;
                }
            });
        });
    }

    private void CheckActionableStateTransitions(ServiceStatusSnapshot snapshot)
    {
        foreach (ProfileStatusDto profile in snapshot.Profiles)
        {
            _lastSeenStates.TryGetValue(profile.Id, out string? previousState);
            _lastSeenStates[profile.Id] = profile.State;

            if (string.Equals(previousState, profile.State, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (profile.State.Equals("SyncDeferredTimeout", StringComparison.OrdinalIgnoreCase))
            {
                ShowBalloonTip(
                    "DaemonSleeper - Sync Active",
                    $"{profile.DisplayName} stayed busy syncing for 10 minutes; sleep was skipped safely.",
                    NativeTrayInterop.NIIF_WARNING);
            }
            else if (profile.State.Equals("LoopBroken", StringComparison.OrdinalIgnoreCase))
            {
                ShowBalloonTip(
                    "DaemonSleeper - Loop Breaker",
                    $"{profile.DisplayName} respawned repeatedly; auto-sleep was paused.",
                    NativeTrayInterop.NIIF_ERROR);
            }
        }
    }

    private void UpdateTrayVisuals()
    {
        bool online = _serviceOnline && _lastSnapshot is not null;
        bool dryRun = online && _lastSnapshot!.DryRun;
        bool anyAttention = online && _lastSnapshot!.Profiles.Any(p =>
            p.State.Equals("SyncDeferredTimeout", StringComparison.OrdinalIgnoreCase) ||
            p.State.Equals("LoopBroken", StringComparison.OrdinalIgnoreCase));
        ulong totalRamSaved = online ? _lastSnapshot!.TotalRamSavedBytes : 0;

        bool visualStateChanged =
            !_hasFormattedTooltipState ||
            online != _lastFormattedOnline ||
            dryRun != _lastFormattedDryRun ||
            anyAttention != _lastFormattedAttention ||
            totalRamSaved != _lastFormattedRamSavedBytes;

        if (visualStateChanged || !_trayAdded)
        {
            _hasFormattedTooltipState = true;
            _lastFormattedOnline = online;
            _lastFormattedDryRun = dryRun;
            _lastFormattedAttention = anyAttention;
            _lastFormattedRamSavedBytes = totalRamSaved;

            nint nextIcon;
            string nextTooltip;

            if (!online)
            {
                nextIcon = _iconOffline;
                nextTooltip = UiDisplayHelpers.ClampTooltip("DaemonSleeper: Service Offline");
            }
            else
            {
                nextIcon = anyAttention ? _iconAttention : _iconOnline;
                string modeSuffix = dryRun ? " (Dry-Run)" : string.Empty;
                string tooltip = $"DaemonSleeper: Online{modeSuffix} - {UiDisplayHelpers.FormatMegabytes(totalRamSaved)} saved";
                nextTooltip = UiDisplayHelpers.ClampTooltip(tooltip);
            }

            if (!_trayAdded || nextIcon != _currentIcon || !string.Equals(nextTooltip, _currentTooltip, StringComparison.Ordinal))
            {
                _currentIcon = nextIcon;
                _currentTooltip = nextTooltip;
                AddOrUpdateTrayIcon(add: !_trayAdded);
            }
        }

        if (!_startupWorkingSetTrimmed)
        {
            _startupWorkingSetTrimmed = true;
            // Release one-time startup pages (shell32/uxtheme init, icon SDF rendering) once the
            // tray icon and first status snapshot are live; active poll pages remain resident.
            _ = NativeTrayInterop.SetProcessWorkingSetSizeEx(
                NativeTrayInterop.GetCurrentProcess(),
                unchecked((nuint)(-1)),
                unchecked((nuint)(-1)),
                0);
        }
    }

    private unsafe void AddOrUpdateTrayIcon(bool add)
    {
        if (_hWnd == 0)
        {
            return;
        }

        NativeTrayInterop.NOTIFYICONDATAW nid = new()
        {
            cbSize = (uint)Unsafe.SizeOf<NativeTrayInterop.NOTIFYICONDATAW>(),
            hWnd = _hWnd,
            uID = TrayIconId,
            uFlags = NativeTrayInterop.NIF_MESSAGE | NativeTrayInterop.NIF_ICON | NativeTrayInterop.NIF_TIP,
            uCallbackMessage = WmTrayIcon,
            hIcon = _currentIcon
        };

        NativeTrayInterop.CopyToFixedBuffer(_currentTooltip, nid.szTip, 128);

        if (add)
        {
            if (NativeTrayInterop.Shell_NotifyIconW(NativeTrayInterop.NIM_ADD, ref nid))
            {
                _trayAdded = true;
            }
        }
        else
        {
            if (!NativeTrayInterop.Shell_NotifyIconW(NativeTrayInterop.NIM_MODIFY, ref nid))
            {
                if (NativeTrayInterop.Shell_NotifyIconW(NativeTrayInterop.NIM_ADD, ref nid))
                {
                    _trayAdded = true;
                }
            }
        }
    }

    private unsafe void ShowBalloonTip(string title, string body, uint infoFlags)
    {
        if (_disposed || _hWnd == 0 || !_trayAdded)
        {
            return;
        }

        NativeTrayInterop.NOTIFYICONDATAW nid = new()
        {
            cbSize = (uint)Unsafe.SizeOf<NativeTrayInterop.NOTIFYICONDATAW>(),
            hWnd = _hWnd,
            uID = TrayIconId,
            uFlags = NativeTrayInterop.NIF_INFO,
            dwInfoFlags = infoFlags,
            uTimeoutOrVersion = 5000
        };

        NativeTrayInterop.CopyToFixedBuffer(title, nid.szInfoTitle, 64);
        NativeTrayInterop.CopyToFixedBuffer(body, nid.szInfo, 256);
        _ = NativeTrayInterop.Shell_NotifyIconW(NativeTrayInterop.NIM_MODIFY, ref nid);
    }

    private void LaunchOrFocusUi()
    {
        if (_disposed)
        {
            return;
        }

        // Fast path: if DaemonSleeper.UI.exe is already running, grant foreground permission and wake its event.
        try
        {
            if (EventWaitHandle.TryOpenExisting(UiDisplayHelpers.UiActivateEventName, out EventWaitHandle? activateEvent))
            {
                using (activateEvent)
                {
                    _ = NativeTrayInterop.AllowSetForegroundWindow(NativeTrayInterop.ASFW_ANY);
                    _ = activateEvent.Set();
                    return;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // UI instance already exists under an elevated token; signal via broadcast message without spawning a duplicate.
            BroadcastActivateUi();
            return;
        }
        catch (IOException)
        {
            // Fall through to mutex/launch checks.
        }

        // Secondary check: UI might be starting up (mutex held before event exists) or elevated.
        try
        {
            if (Mutex.TryOpenExisting(UiDisplayHelpers.UiSingleInstanceMutexName, out Mutex? existingMutex))
            {
                using (existingMutex)
                {
                    BroadcastActivateUi();
                    return;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            BroadcastActivateUi();
            return;
        }
        catch (IOException)
        {
            // Fall through to launch.
        }

        // Brief debounce prevents rapid double-clicks from spawning multiple cold-starting single-file UI processes.
        long nowTicks = Environment.TickCount64;
        if (nowTicks - _lastUiLaunchTickMs < 1000)
        {
            return;
        }

        string uiExePath = Path.Combine(AppContext.BaseDirectory, UiDisplayHelpers.UiExecutableFileName);
        if (!File.Exists(uiExePath))
        {
            ShowBalloonTip(
                "DaemonSleeper - UI Missing",
                $"Could not find {UiDisplayHelpers.UiExecutableFileName} next to DaemonSleeper.Tray.exe.",
                NativeTrayInterop.NIIF_WARNING);
            return;
        }

        try
        {
            using Process? proc = Process.Start(new ProcessStartInfo
            {
                FileName = uiExePath,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false
            });
            _lastUiLaunchTickMs = nowTicks;
        }
        catch (Exception ex)
        {
            ShowBalloonTip(
                "DaemonSleeper - UI Launch Failed",
                $"Could not launch {UiDisplayHelpers.UiExecutableFileName}: {ex.Message}",
                NativeTrayInterop.NIIF_ERROR);
        }
    }

    private void BroadcastActivateUi()
    {
        if (_wmActivateUi != 0)
        {
            _ = NativeTrayInterop.AllowSetForegroundWindow(NativeTrayInterop.ASFW_ANY);
            _ = NativeTrayInterop.PostMessageW(NativeTrayInterop.HWND_BROADCAST, _wmActivateUi, 0, 0);
        }
    }

    private void ShowContextMenu()
    {
        if (_disposed || _menuOpen || _dialogOpen || _hWnd == 0)
        {
            return;
        }

        _menuOpen = true;
        nint hMenu = NativeTrayInterop.CreatePopupMenu();
        if (hMenu == 0)
        {
            _menuOpen = false;
            return;
        }

        Dictionary<uint, Action> actions = [];
        uint nextCmdId = 1000;

        uint RegisterCommand(Action handler)
        {
            uint id = nextCmdId++;
            actions[id] = handler;
            return id;
        }

        Action? selectedAction = null;
        try
        {
            string headerText = !_serviceOnline || _lastSnapshot is null
                ? "DaemonSleeper: Service Offline"
                : $"DaemonSleeper: Online{(_lastSnapshot.DryRun ? " (Dry-Run)" : string.Empty)} - {UiDisplayHelpers.FormatMegabytes(_lastSnapshot.TotalRamSavedBytes)} saved";

            _ = NativeTrayInterop.AppendMenuW(hMenu, NativeTrayInterop.MF_STRING | NativeTrayInterop.MF_GRAYED, 0, headerText);
            _ = NativeTrayInterop.AppendMenuW(hMenu, NativeTrayInterop.MF_SEPARATOR, 0, null);

            IReadOnlyList<ProfileStatusDto> profiles = _lastSnapshot?.Profiles ?? [];
            if (_serviceOnline && profiles.Count > 0)
            {
                List<ProfileStatusDto> installedProfiles = [.. profiles.Where(p => p.IsInstalled)];
                List<ProfileStatusDto> uninstalledProfiles = [.. profiles.Where(p => !p.IsInstalled)];
                IReadOnlyList<ProfileStatusDto> primaryProfiles = installedProfiles.Count > 0 ? installedProfiles : profiles;

                foreach (ProfileStatusDto profile in primaryProfiles)
                {
                    AppendProfileToggleMenuItem(hMenu, profile, RegisterCommand);
                }

                if (installedProfiles.Count > 0 && uninstalledProfiles.Count > 0)
                {
                    nint uninstalledSub = NativeTrayInterop.CreatePopupMenu();
                    if (uninstalledSub != 0)
                    {
                        foreach (ProfileStatusDto profile in uninstalledProfiles)
                        {
                            AppendProfileToggleMenuItem(uninstalledSub, profile, RegisterCommand);
                        }

                        uint subFlags = NativeTrayInterop.MF_POPUP | (_actionInFlight ? NativeTrayInterop.MF_GRAYED : 0u);
                        if (!NativeTrayInterop.AppendMenuW(
                            hMenu,
                            subFlags,
                            (nuint)uninstalledSub,
                            $"Not Installed ({uninstalledProfiles.Count})"))
                        {
                            _ = NativeTrayInterop.DestroyMenu(uninstalledSub);
                        }
                    }
                }

                nint manualSub = NativeTrayInterop.CreatePopupMenu();
                if (manualSub != 0)
                {
                    foreach (ProfileStatusDto profile in primaryProfiles)
                    {
                        string id = profile.Id;
                        uint wakeFlags = NativeTrayInterop.MF_STRING |
                                         (profile.Enabled && !_actionInFlight ? 0u : NativeTrayInterop.MF_GRAYED);
                        uint wakeCmd = RegisterCommand(() => StartManualWake(id));
                        _ = NativeTrayInterop.AppendMenuW(manualSub, wakeFlags, wakeCmd, $"Wake {profile.DisplayName}");

                        uint sleepFlags = NativeTrayInterop.MF_STRING |
                                          (profile.Enabled && profile.ActiveTriggerCount == 0 && !_actionInFlight ? 0u : NativeTrayInterop.MF_GRAYED);
                        uint sleepCmd = RegisterCommand(() => StartManualSleep(id));
                        _ = NativeTrayInterop.AppendMenuW(manualSub, sleepFlags, sleepCmd, $"Sleep {profile.DisplayName}");
                    }

                    uint manualFlags = NativeTrayInterop.MF_POPUP | (_actionInFlight ? NativeTrayInterop.MF_GRAYED : 0u);
                    if (!NativeTrayInterop.AppendMenuW(hMenu, manualFlags, (nuint)manualSub, "Sleep / Wake"))
                    {
                        _ = NativeTrayInterop.DestroyMenu(manualSub);
                    }
                }
            }
            else
            {
                string emptyHint = _serviceOnline ? "(No profiles loaded)" : "(Start DaemonSleeper service)";
                _ = NativeTrayInterop.AppendMenuW(hMenu, NativeTrayInterop.MF_STRING | NativeTrayInterop.MF_GRAYED, 0, emptyHint);
            }

            _ = NativeTrayInterop.AppendMenuW(hMenu, NativeTrayInterop.MF_SEPARATOR, 0, null);

            uint openCmd = RegisterCommand(LaunchOrFocusUi);
            _ = NativeTrayInterop.AppendMenuW(hMenu, NativeTrayInterop.MF_STRING, openCmd, "Open Status");
            _ = NativeTrayInterop.SetMenuDefaultItem(hMenu, openCmd, fByPos: false);

            uint restoreFlags = NativeTrayInterop.MF_STRING |
                                (_serviceOnline && !_actionInFlight ? 0u : NativeTrayInterop.MF_GRAYED);
            uint restoreCmd = RegisterCommand(ExecuteRestoreAllWithConfirmation);
            _ = NativeTrayInterop.AppendMenuW(hMenu, restoreFlags, restoreCmd, "1-Click Restore All...");

            _ = NativeTrayInterop.AppendMenuW(hMenu, NativeTrayInterop.MF_SEPARATOR, 0, null);

            uint exitCmd = RegisterCommand(() => NativeTrayInterop.DestroyWindow(_hWnd));
            _ = NativeTrayInterop.AppendMenuW(hMenu, NativeTrayInterop.MF_STRING, exitCmd, "Exit Tray");

            _ = NativeTrayInterop.SetForegroundWindow(_hWnd);
            _ = NativeTrayInterop.GetCursorPos(out NativeTrayInterop.POINT pt);

            uint selectedCmd = NativeTrayInterop.TrackPopupMenuEx(
                hMenu,
                NativeTrayInterop.TPM_RIGHTBUTTON | NativeTrayInterop.TPM_RETURNCMD | NativeTrayInterop.TPM_NONOTIFY,
                pt.X,
                pt.Y,
                _hWnd,
                0);

            _ = NativeTrayInterop.PostMessageW(_hWnd, NativeTrayInterop.WM_NULL, 0, 0);

            if (selectedCmd != 0)
            {
                actions.TryGetValue(selectedCmd, out selectedAction);
            }
        }
        finally
        {
            _menuOpen = false;
            // Destroying the parent popup menu recursively destroys attached submenus.
            _ = NativeTrayInterop.DestroyMenu(hMenu);
        }

        selectedAction?.Invoke();
    }

    private void AppendProfileToggleMenuItem(nint menu, ProfileStatusDto profile, Func<Action, uint> registerCommand)
    {
        string id = profile.Id;
        bool nextEnabled = !profile.Enabled;
        uint flags = NativeTrayInterop.MF_STRING |
                     (profile.Enabled ? NativeTrayInterop.MF_CHECKED : 0u) |
                     (_actionInFlight ? NativeTrayInterop.MF_GRAYED : 0u);
        uint cmdId = registerCommand(() => StartProfileToggle(id, nextEnabled));
        string label = $"{profile.DisplayName} [{UiDisplayHelpers.FormatProfileState(profile)}]";
        _ = NativeTrayInterop.AppendMenuW(menu, flags, cmdId, label);
    }

    private void CleanupWindowResources()
    {
        nint hWnd = Volatile.Read(ref _hWnd);
        if (hWnd == 0)
        {
            return;
        }

        Volatile.Write(ref _hWnd, 0);
        _ = NativeTrayInterop.KillTimer(hWnd, TimerIdPoll);
        if (_windowScanTimerActive)
        {
            _ = NativeTrayInterop.KillTimer(hWnd, TimerIdWindowScan);
            _windowScanTimerActive = false;
        }

        if (_trayAdded)
        {
            NativeTrayInterop.NOTIFYICONDATAW nid = new()
            {
                cbSize = (uint)Unsafe.SizeOf<NativeTrayInterop.NOTIFYICONDATAW>(),
                hWnd = hWnd,
                uID = TrayIconId
            };
            _ = NativeTrayInterop.Shell_NotifyIconW(NativeTrayInterop.NIM_DELETE, ref nid);
            _trayAdded = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();

        if (_hWnd != 0)
        {
            nint hwndToDestroy = _hWnd;
            CleanupWindowResources();
            _ = NativeTrayInterop.DestroyWindow(hwndToDestroy);
        }

        if (_hInstance != 0)
        {
            _ = NativeTrayInterop.UnregisterClassW(WindowClassName, _hInstance);
        }

        DestroyIconSafe(ref _iconOnline);
        DestroyIconSafe(ref _iconOffline);
        DestroyIconSafe(ref _iconAttention);

        if (ReferenceEquals(s_instance, this))
        {
            s_instance = null;
        }
    }

    private static void DestroyIconSafe(ref nint hIcon)
    {
        if (hIcon != 0)
        {
            _ = NativeTrayInterop.DestroyIcon(hIcon);
            hIcon = 0;
        }
    }
}
