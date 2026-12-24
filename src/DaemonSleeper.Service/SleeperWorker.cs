using System.Runtime.InteropServices;
using System.Text.Json;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.Safety;
using DaemonSleeper.Core.Serialization;
using DaemonSleeper.Core.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DaemonSleeper.Service;

public sealed record SleeperOptions(bool DryRun, bool ConsoleMode);

public sealed partial class SleeperWorker : BackgroundService
{
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly SleeperOptions _options;
    private readonly BaselineStore _baselineStore;
    private readonly ServiceControlManager _scm;
    private readonly IoGuard _ioGuard;
    private readonly EtwProcessWatcher _etwWatcher;
    private readonly IHostApplicationLifetime _hostLifetime;
    private readonly ILogger<SleeperWorker> _logger;
    private readonly List<ProfileRuntime> _profiles = [];

    public SleeperWorker(
        SleeperOptions options,
        BaselineStore baselineStore,
        ServiceControlManager scm,
        IoGuard ioGuard,
        EtwProcessWatcher etwWatcher,
        IHostApplicationLifetime hostLifetime,
        ILogger<SleeperWorker> logger)
    {
        _options = options;
        _baselineStore = baselineStore;
        _scm = scm;
        _ioGuard = ioGuard;
        _etwWatcher = etwWatcher;
        _hostLifetime = hostLifetime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LoadProfiles();
        if (_profiles.Count == 0)
        {
            _logger.LogWarning("No valid profiles found under {ProfilesDir}.", GetProfilesDirectory());
        }

        _etwWatcher.ProcessStarted += OnProcessStarted;
        _etwWatcher.ProcessStopped += OnProcessStopped;

        try
        {
            // Initialize profiles synchronously from the Toolhelp32 snapshot BEFORE ProcessTrace starts
            // delivering live ETW events so trigger start/stop ordering cannot wedge or duplicate.
            _etwWatcher.Start(snapshot => InitializeProfilesFromSnapshot(snapshot));
            _logger.LogInformation(
                "DaemonSleeper started (DryRun={DryRun}, Profiles={Count}, EtwSession={Session}).",
                _options.DryRun,
                _profiles.Count,
                EtwProcessWatcher.SessionName);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogCritical(
                "{Message} Run from an elevated prompt or install as a LocalSystem Windows Service.",
                ex.Message);
            _hostLifetime.StopApplication();
            return;
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Failed to initialize ETW session '{Session}'.", EtwProcessWatcher.SessionName);
            _hostLifetime.StopApplication();
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                foreach (ProfileRuntime runtime in _profiles)
                {
                    StateTransitionResult result = runtime.StateMachine.OnTick(now);
                    if (result.Action != ProfileAction.None)
                    {
                        HandleAction(runtime, result, stoppingToken);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected on graceful service shutdown.
        }
        finally
        {
            _etwWatcher.ProcessStarted -= OnProcessStarted;
            _etwWatcher.ProcessStopped -= OnProcessStopped;

            foreach (ProfileRuntime runtime in _profiles)
            {
                runtime.CancelAll();
            }

            await Task.WhenAll(_profiles.Select(p => p.DrainAsync(TimeSpan.FromSeconds(5)))).ConfigureAwait(false);

            _etwWatcher.Dispose();
            _logger.LogInformation("DaemonSleeper stopped cleanly.");
        }
    }

    private static string GetProfilesDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "profiles");

    private void LoadProfiles()
    {
        string profilesDir = GetProfilesDirectory();
        if (!Directory.Exists(profilesDir))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(profilesDir, "*.json"))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                SuiteProfile? profile = JsonSerializer.Deserialize(bytes, DaemonJsonContext.Default.SuiteProfile);
                if (profile is null || string.IsNullOrWhiteSpace(profile.Id))
                {
                    _logger.LogWarning("Skipping invalid profile file '{Path}'.", path);
                    continue;
                }

                List<ManagedServiceSpec> safeServices = [];
                foreach (ManagedServiceSpec svc in profile.ManagedServices)
                {
                    if (ImmutableDenyList.IsDenied(svc.Name))
                    {
                        _logger.LogCritical(
                            "Blocked denied service '{Service}' while loading profile '{Profile}'.",
                            svc.Name,
                            profile.Id);
                        continue;
                    }

                    safeServices.Add(svc);
                }

                List<ManagedProcessSpec> safeProcesses = [];
                foreach (ManagedProcessSpec proc in profile.ManagedProcesses)
                {
                    if (ImmutableDenyList.IsDenied(proc.ExecutableName))
                    {
                        _logger.LogCritical(
                            "Blocked denied process '{Process}' while loading profile '{Profile}'.",
                            proc.ExecutableName,
                            profile.Id);
                        continue;
                    }

                    safeProcesses.Add(proc);
                }

                SuiteProfile sanitized = profile with
                {
                    ManagedServices = safeServices,
                    ManagedProcesses = safeProcesses
                };

                _profiles.Add(new ProfileRuntime(sanitized));
                _logger.LogInformation(
                    "Loaded profile '{Id}' ({DisplayName}): {Triggers} triggers, {Services} services, {Processes} processes, cooldown {Cooldown}s.",
                    sanitized.Id,
                    sanitized.DisplayName,
                    sanitized.TriggerExecutables.Count,
                    sanitized.ManagedServices.Count,
                    sanitized.ManagedProcesses.Count,
                    sanitized.CooldownSeconds);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to parse profile '{Path}'.", path);
            }
        }
    }

    private void InitializeProfilesFromSnapshot(IReadOnlyDictionary<uint, string> snapshot)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        foreach (ProfileRuntime runtime in _profiles)
        {
            bool anyTriggerRunning = false;
            bool anyManagedProcessRunning = false;

            foreach (KeyValuePair<uint, string> proc in snapshot)
            {
                if (runtime.TriggerExeNames.Contains(proc.Value))
                {
                    anyTriggerRunning = true;
                    runtime.StateMachine.OnTriggerStarted(proc.Key, now);
                }
                else if (runtime.ManagedProcessExeNames.Contains(proc.Value))
                {
                    anyManagedProcessRunning = true;
                }
            }

            if (anyTriggerRunning)
            {
                _logger.LogInformation(
                    "Profile '{Id}' initialized in Awake state ({Count} active trigger process(es)).",
                    runtime.Profile.Id,
                    runtime.StateMachine.ActiveTriggerCount);
                continue;
            }

            bool anyActiveNonDisabledService = false;
            foreach (ManagedServiceSpec svc in runtime.Profile.ManagedServices)
            {
                ServiceConfigInfo cfg = _scm.QueryServiceConfig(svc.Name);
                if (cfg.Status == ServiceOperationStatus.Success &&
                    cfg.StartMode != ServiceStartMode.Disabled &&
                    (cfg.CurrentState == ServiceControlManager.ServiceRunning ||
                     cfg.StartMode is ServiceStartMode.Automatic or ServiceStartMode.AutomaticDelayedStart))
                {
                    anyActiveNonDisabledService = true;
                    break;
                }
            }

            if (anyManagedProcessRunning || anyActiveNonDisabledService)
            {
                StateTransitionResult tr = runtime.StateMachine.BeginCooldownIfIdle(now);
                _logger.LogInformation(
                    "Profile '{Id}' detected active background daemons with no trigger open; state {Prev} -> {Next} ({Cooldown}s cooldown).",
                    runtime.Profile.Id,
                    tr.PreviousState,
                    tr.NewState,
                    runtime.Profile.CooldownSeconds);
            }
            else
            {
                _logger.LogInformation("Profile '{Id}' initialized in Sleeping state.", runtime.Profile.Id);
            }
        }
    }

    private void OnProcessStarted(uint pid, string exeName)
    {
        if (_options.DryRun)
        {
            _logger.LogInformation("ETW Start: PID={Pid} Image={ExeName}", pid, exeName);
        }
        else
        {
            _logger.LogDebug("ETW Start: PID={Pid} Image={ExeName}", pid, exeName);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (ProfileRuntime runtime in _profiles)
        {
            if (runtime.TriggerExeNames.Contains(exeName))
            {
                StateTransitionResult result = runtime.StateMachine.OnTriggerStarted(pid, now);
                if (result.PreviousState != result.NewState || result.Action != ProfileAction.None)
                {
                    _logger.LogInformation(
                        "Profile '{Id}' trigger '{Exe}' (PID {Pid}) started: {Prev} -> {Next} (Action={Action}).",
                        runtime.Profile.Id,
                        exeName,
                        pid,
                        result.PreviousState,
                        result.NewState,
                        result.Action);
                    HandleAction(runtime, result, _hostLifetime.ApplicationStopping);
                }
            }
            else if (runtime.ManagedProcessExeNames.Contains(exeName))
            {
                // Suppress respawn counting while an active sleep pass is tearing down services/processes.
                if (runtime.IsSleepPassActive)
                {
                    continue;
                }

                StateTransitionResult result = runtime.StateMachine.OnManagedProcessRespawned(now);
                if (result.PreviousState != result.NewState || result.Action != ProfileAction.None)
                {
                    _logger.LogWarning(
                        "Profile '{Id}' managed process '{Exe}' (PID {Pid}) respawned while Sleeping: {Prev} -> {Next} (Action={Action}).",
                        runtime.Profile.Id,
                        exeName,
                        pid,
                        result.PreviousState,
                        result.NewState,
                        result.Action);
                    HandleAction(runtime, result, _hostLifetime.ApplicationStopping);
                }
            }
        }
    }

    private void OnProcessStopped(uint pid, string exeName)
    {
        if (_options.DryRun)
        {
            _logger.LogInformation("ETW Stop: PID={Pid} Image={ExeName}", pid, exeName);
        }
        else
        {
            _logger.LogDebug("ETW Stop: PID={Pid} Image={ExeName}", pid, exeName);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (ProfileRuntime runtime in _profiles)
        {
            if (runtime.TriggerExeNames.Contains(exeName))
            {
                StateTransitionResult result = runtime.StateMachine.OnTriggerStopped(pid, now);
                if (result.PreviousState != result.NewState)
                {
                    _logger.LogInformation(
                        "Profile '{Id}' trigger '{Exe}' (PID {Pid}) stopped: {Prev} -> {Next} ({Cooldown}s cooldown).",
                        runtime.Profile.Id,
                        exeName,
                        pid,
                        result.PreviousState,
                        result.NewState,
                        runtime.Profile.CooldownSeconds);
                }
            }
        }
    }

    private void HandleAction(ProfileRuntime runtime, StateTransitionResult transition, CancellationToken stoppingToken)
    {
        switch (transition.Action)
        {
            case ProfileAction.WakeServices:
                runtime.CancelSleep();
                runtime.RunTracked(() => ExecuteWakeAsync(runtime, stoppingToken));
                break;

            case ProfileAction.CancelIoGuard:
                runtime.CancelIoGuard();
                break;

            case ProfileAction.BeginIoGuard:
                StartIoGuard(runtime, stoppingToken);
                break;

            case ProfileAction.ExecuteSleep:
                ScheduleSleepPass(runtime, stoppingToken);
                break;

            case ProfileAction.EnterLoopBroken:
                runtime.CancelAll();
                _logger.LogError(
                    "Profile '{Id}' entered LoopBroken state (>3 respawns in {Minutes} minutes). Automatic sleeping disabled until restart.",
                    runtime.Profile.Id,
                    runtime.StateMachine.LoopBreakerWindow.TotalMinutes);
                break;
        }
    }

    private void ScheduleSleepPass(ProfileRuntime runtime, CancellationToken stoppingToken)
    {
        CancellationToken sleepToken = runtime.ResetSleepToken(stoppingToken);
        runtime.BeginSleepPass();
        runtime.RunTracked(() => ExecuteSleepAsync(runtime, sleepToken));
    }

    private void StartIoGuard(ProfileRuntime runtime, CancellationToken stoppingToken)
    {
        CancellationTokenSource ioCts = runtime.ResetIoGuardTokenSource(stoppingToken);
        runtime.RunTracked(async () =>
        {
            try
            {
                IoGuardResult result;
                try
                {
                    _logger.LogInformation("Profile '{Id}' waiting for I/O idle on guarded processes...", runtime.Profile.Id);
                    result = await _ioGuard.WaitUntilIdleAsync(
                        () => _etwWatcher.GetRunningProcessesMatching(exe => runtime.IoGuardedExeNames.Contains(exe)),
                        ioCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    runtime.ReleaseIoGuardTokenSource(ioCts);
                }

                DateTimeOffset now = DateTimeOffset.UtcNow;
                switch (result)
                {
                    case IoGuardResult.Idle:
                        StateTransitionResult pass = runtime.StateMachine.OnIoGuardPassed(now);
                        if (pass.Action == ProfileAction.ExecuteSleep)
                        {
                            CancellationToken sleepToken = runtime.ResetSleepToken(stoppingToken);
                            runtime.BeginSleepPass();
                            await ExecuteSleepAsync(runtime, sleepToken).ConfigureAwait(false);
                        }
                        break;

                    case IoGuardResult.TimedOut:
                        runtime.StateMachine.OnIoGuardTimedOut(now);
                        _logger.LogWarning(
                            "Profile '{Id}' reached 10-minute I/O deferral cap (SyncDeferredTimeout); skipping sleep without force-killing active sync process.",
                            runtime.Profile.Id);
                        break;

                    case IoGuardResult.Cancelled:
                        _logger.LogInformation("Profile '{Id}' I/O guard cancelled (trigger reopened or stopping).", runtime.Profile.Id);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Unexpected error during I/O guard for profile '{Id}'.", runtime.Profile.Id);
            }
        });
    }

    private async Task ExecuteWakeAsync(ProfileRuntime runtime, CancellationToken ct)
    {
        bool gateAcquired = false;
        try
        {
            await runtime.ActionGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;

            foreach (ManagedServiceSpec svc in runtime.Profile.ManagedServices)
            {
                if (ct.IsCancellationRequested || runtime.StateMachine.State != ProfileState.Awake)
                {
                    return;
                }

                if (ImmutableDenyList.IsDenied(svc.Name))
                {
                    continue;
                }

                ServiceConfigInfo cfg = _scm.QueryServiceConfig(svc.Name);
                if (cfg.Status == ServiceOperationStatus.NotFound)
                {
                    continue;
                }

                if (cfg.Status != ServiceOperationStatus.Success)
                {
                    _logger.LogWarning(
                        "Skipping service '{Service}' on wake for profile '{Id}': QueryServiceConfig returned {Status} (Win32={Err}).",
                        svc.Name,
                        runtime.Profile.Id,
                        cfg.Status,
                        cfg.Win32Error);
                    continue;
                }

                // Respect user-disabled services cleanly on wake.
                if (cfg.StartMode == ServiceStartMode.Disabled)
                {
                    _logger.LogInformation(
                        "Skipping user-disabled service '{Service}' on wake for profile '{Id}'.",
                        svc.Name,
                        runtime.Profile.Id);
                    continue;
                }

                if (_options.DryRun)
                {
                    _logger.LogInformation(
                        "[DRY-RUN] Wake profile '{Id}': service '{Service}' (Current={Mode}, StartOnWake={StartOnWake}).",
                        runtime.Profile.Id,
                        svc.Name,
                        cfg.StartMode,
                        svc.StartOnWake);
                    continue;
                }

                if (!svc.StartOnWake)
                {
                    _logger.LogInformation(
                        "Wake profile '{Id}': leaving service '{Service}' as {Mode} (on-demand; StartOnWake=false).",
                        runtime.Profile.Id,
                        svc.Name,
                        cfg.StartMode);
                    continue;
                }

                ServiceOperationResult startRes = await _scm.StartServiceAsync(svc.Name, cancellationToken: ct)
                    .ConfigureAwait(false);
                _logger.LogInformation(
                    "Wake profile '{Id}': StartService('{Service}') -> {Status} (Win32={Err}).",
                    runtime.Profile.Id,
                    svc.Name,
                    startRes.Status,
                    startRes.Win32Error);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected on shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during WakeServices for profile '{Id}'.", runtime.Profile.Id);
        }
        finally
        {
            if (gateAcquired)
            {
                runtime.ActionGate.Release();
            }
        }
    }

    private async Task ExecuteSleepAsync(ProfileRuntime runtime, CancellationToken ct)
    {
        bool gateAcquired = false;
        try
        {
            await runtime.ActionGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;

            // 1. Set non-disabled managed services to Manual (after first-write-wins baseline capture) and stop via SCM.
            foreach (ManagedServiceSpec svc in runtime.Profile.ManagedServices)
            {
                if (ct.IsCancellationRequested || runtime.StateMachine.State == ProfileState.Awake)
                {
                    return;
                }

                if (ImmutableDenyList.IsDenied(svc.Name))
                {
                    continue;
                }

                ServiceConfigInfo cfg = _scm.QueryServiceConfig(svc.Name);
                if (cfg.Status == ServiceOperationStatus.NotFound)
                {
                    continue;
                }

                if (cfg.Status != ServiceOperationStatus.Success)
                {
                    _logger.LogWarning(
                        "Skipping service '{Service}' on sleep for profile '{Id}': QueryServiceConfig returned {Status} (Win32={Err}).",
                        svc.Name,
                        runtime.Profile.Id,
                        cfg.Status,
                        cfg.Win32Error);
                    continue;
                }

                // Respect user-disabled services cleanly on sleep.
                if (cfg.StartMode == ServiceStartMode.Disabled)
                {
                    _logger.LogInformation(
                        "Skipping user-disabled service '{Service}' on sleep for profile '{Id}'.",
                        svc.Name,
                        runtime.Profile.Id);
                    continue;
                }

                if (_options.DryRun)
                {
                    _logger.LogInformation(
                        "[DRY-RUN] Sleep profile '{Id}': would capture baseline ({Mode}, Delayed={Delayed}), set '{Service}' to Manual, and stop service.",
                        runtime.Profile.Id,
                        cfg.StartMode,
                        cfg.DelayedAutostart,
                        svc.Name);
                    continue;
                }

                if (cfg.StartMode != ServiceStartMode.Unknown)
                {
                    bool captured = _baselineStore.RecordIfAbsent(svc.Name, cfg.StartMode, cfg.DelayedAutostart);
                    if (captured)
                    {
                        _logger.LogInformation(
                            "Captured original baseline for '{Service}': {Mode} (Delayed={Delayed}).",
                            svc.Name,
                            cfg.StartMode,
                            cfg.DelayedAutostart);
                    }

                    if (cfg.StartMode != ServiceStartMode.Manual)
                    {
                        ServiceOperationResult setRes = _scm.SetStartMode(svc.Name, ServiceStartMode.Manual);
                        if (setRes.Status != ServiceOperationStatus.Success)
                        {
                            _logger.LogWarning(
                                "Failed to set '{Service}' to Manual ({Status}, Win32={Err}).",
                                svc.Name,
                                setRes.Status,
                                setRes.Win32Error);
                        }
                    }

                    ServiceOperationResult stopRes = await _scm.StopServiceAsync(svc.Name, cancellationToken: ct)
                        .ConfigureAwait(false);
                    _logger.LogInformation(
                        "Sleep profile '{Id}': StopService('{Service}') -> {Status} (Win32={Err}).",
                        runtime.Profile.Id,
                        svc.Name,
                        stopRes.Status,
                        stopRes.Win32Error);
                }
            }

            // 2. Terminate lingering whitelisted managed processes directly (IoGuard already passed).
            IReadOnlyList<(uint Pid, string ExeName)> lingering = _etwWatcher.GetRunningProcessesMatching(
                exe => runtime.ManagedProcessExeNames.Contains(exe));

            foreach ((uint pid, string exeName) in lingering)
            {
                if (ct.IsCancellationRequested || runtime.StateMachine.State == ProfileState.Awake)
                {
                    return;
                }

                if (ImmutableDenyList.IsDenied(exeName))
                {
                    continue;
                }

                if (_options.DryRun)
                {
                    _logger.LogInformation(
                        "[DRY-RUN] Sleep profile '{Id}': would terminate lingering managed process '{Exe}' (PID {Pid}).",
                        runtime.Profile.Id,
                        exeName,
                        pid);
                    continue;
                }

                bool terminated = TryTerminateWhitelistedProcess(pid, exeName);
                _logger.LogInformation(
                    "Sleep profile '{Id}': TerminateProcess('{Exe}', PID {Pid}) -> {Result}.",
                    runtime.Profile.Id,
                    exeName,
                    pid,
                    terminated ? "Terminated" : "SkippedOrAlreadyExited");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Sleep pass cancelled for profile '{Id}' (trigger woke or stopping).", runtime.Profile.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during ExecuteSleep for profile '{Id}'.", runtime.Profile.Id);
        }
        finally
        {
            runtime.EndSleepPass();
            if (gateAcquired)
            {
                runtime.ActionGate.Release();
            }
        }
    }

    private static unsafe bool TryTerminateWhitelistedProcess(uint pid, string expectedExeName)
    {
        if (ImmutableDenyList.IsDenied(expectedExeName))
        {
            return false;
        }

        nint hProcess = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate, false, pid);
        if (hProcess == 0)
        {
            return false;
        }

        try
        {
            char* pathBuf = stackalloc char[1024];
            uint len = 1024;
            if (!QueryFullProcessImageNameW(hProcess, 0, pathBuf, ref len) || len == 0)
            {
                return false;
            }

            string actualPath = new(pathBuf, 0, (int)len);
            string actualBasename = Path.GetFileName(actualPath);
            if (!actualBasename.Equals(expectedExeName, StringComparison.OrdinalIgnoreCase) ||
                ImmutableDenyList.IsDenied(actualBasename))
            {
                return false;
            }

            return TerminateProcess(hProcess, 0);
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        nint hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint hProcess, uint uExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    private sealed class ProfileRuntime
    {
        private readonly Lock _ctsGate = new();
        private readonly Lock _tasksGate = new();
        private readonly HashSet<Task> _inflightTasks = [];
        private CancellationTokenSource? _ioGuardCts;
        private CancellationTokenSource? _sleepCts;
        private int _sleepPassActive;

        public ProfileRuntime(SuiteProfile profile)
        {
            Profile = profile;
            TriggerExeNames = new HashSet<string>(profile.TriggerExecutables, StringComparer.OrdinalIgnoreCase);
            ManagedProcessExeNames = new HashSet<string>(
                profile.ManagedProcesses.Select(p => p.ExecutableName),
                StringComparer.OrdinalIgnoreCase);
            IoGuardedExeNames = new HashSet<string>(
                profile.ManagedProcesses.Where(p => p.RequireIoIdle).Select(p => p.ExecutableName),
                StringComparer.OrdinalIgnoreCase);
            StateMachine = new ProfileStateMachine(
                profile.Id,
                TimeSpan.FromSeconds(Math.Max(0, profile.CooldownSeconds)),
                hasIoGuardedProcesses: IoGuardedExeNames.Count > 0,
                initialState: ProfileState.Sleeping);
        }

        public SuiteProfile Profile { get; }
        public HashSet<string> TriggerExeNames { get; }
        public HashSet<string> ManagedProcessExeNames { get; }
        public HashSet<string> IoGuardedExeNames { get; }
        public ProfileStateMachine StateMachine { get; }
        public SemaphoreSlim ActionGate { get; } = new(1, 1);
        public bool IsSleepPassActive => Volatile.Read(ref _sleepPassActive) > 0;

        public void BeginSleepPass() => Interlocked.Increment(ref _sleepPassActive);
        public void EndSleepPass() => Interlocked.Decrement(ref _sleepPassActive);

        public CancellationTokenSource ResetIoGuardTokenSource(CancellationToken stoppingToken)
        {
            CancellationTokenSource? previous;
            CancellationTokenSource next = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_ctsGate)
            {
                previous = _ioGuardCts;
                _ioGuardCts = next;
            }

            CancelSafe(previous);
            return next;
        }

        public void ReleaseIoGuardTokenSource(CancellationTokenSource cts)
        {
            lock (_ctsGate)
            {
                if (ReferenceEquals(_ioGuardCts, cts))
                {
                    _ioGuardCts = null;
                }
            }

            cts.Dispose();
        }

        public CancellationToken ResetSleepToken(CancellationToken stoppingToken)
        {
            CancellationTokenSource? previous;
            CancellationTokenSource next = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_ctsGate)
            {
                previous = _sleepCts;
                _sleepCts = next;
            }

            CancelAndDispose(previous);
            return next.Token;
        }

        public void CancelIoGuard()
        {
            CancellationTokenSource? current;
            lock (_ctsGate)
            {
                current = _ioGuardCts;
                _ioGuardCts = null;
            }

            // StartIoGuard's finally block owns disposal of ioCts so concurrent cancellation cannot race Dispose.
            CancelSafe(current);
        }

        public void CancelSleep()
        {
            CancellationTokenSource? current;
            lock (_ctsGate)
            {
                current = _sleepCts;
                _sleepCts = null;
            }

            CancelAndDispose(current);
        }

        public void CancelAll()
        {
            CancelIoGuard();
            CancelSleep();
        }

        public void RunTracked(Func<Task> work)
        {
            TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task tracked = Task.Run(async () =>
            {
                await started.Task.ConfigureAwait(false);
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch
                {
                    // Individual workers log and handle expected exceptions.
                }
            });

            lock (_tasksGate)
            {
                _inflightTasks.Add(tracked);
            }

            _ = tracked.ContinueWith(t =>
            {
                lock (_tasksGate)
                {
                    _inflightTasks.Remove(t);
                }
            }, TaskScheduler.Default);

            started.SetResult();
        }

        public async Task DrainAsync(TimeSpan timeout)
        {
            Task[] snapshot;
            lock (_tasksGate)
            {
                if (_inflightTasks.Count == 0)
                {
                    return;
                }

                snapshot = [.. _inflightTasks];
            }

            try
            {
                await Task.WhenAll(snapshot).WaitAsync(timeout).ConfigureAwait(false);
            }
            catch
            {
                // Bounded drain timeout or cancelled tasks during shutdown.
            }
        }

        private static void CancelSafe(CancellationTokenSource? cts)
        {
            if (cts is null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void CancelAndDispose(CancellationTokenSource? cts)
        {
            if (cts is null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }
    }
}
