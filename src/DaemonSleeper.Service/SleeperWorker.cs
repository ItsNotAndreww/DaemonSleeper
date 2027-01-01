using System.Runtime.InteropServices;
using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.Safety;
using DaemonSleeper.Core.Serialization;
using DaemonSleeper.Core.State;
using DaemonSleeper.Service.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DaemonSleeper.Service;

public sealed record SleeperOptions(bool DryRun, bool ConsoleMode, string? ProfilesDirectory = null);

public sealed partial class SleeperWorker : BackgroundService, ISleeperController
{
    internal const uint WindowTriggerSentinelPid = uint.MaxValue;
    internal static readonly TimeSpan WindowTriggerLeaseTimeout = TimeSpan.FromSeconds(20);
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private static readonly TimeSpan InstallDetectionCacheTtl = TimeSpan.FromSeconds(30);

    private readonly SleeperOptions _options;
    private readonly BaselineStore _baselineStore;
    private readonly SettingsStore _settingsStore;
    private readonly IServiceControlManager _scm;
    private readonly IoGuard _ioGuard;
    private readonly EtwProcessWatcher _etwWatcher;
    private readonly IHostApplicationLifetime _hostLifetime;
    private readonly ILogger<SleeperWorker> _logger;
    private readonly Func<IReadOnlyDictionary<uint, string>> _getRunningProcesses;
    private readonly Func<uint, string, string?, ProcessTerminationOutcome> _terminateProcess;
    private readonly Func<uint, string?> _queryFullImagePath;
    private readonly Func<uint, long?> _queryProcessCreationTime;
    private readonly SemaphoreSlim _restoreGate = new(1, 1);
    private volatile ProfileRuntime[] _profiles = [];

    public SleeperWorker(
        SleeperOptions options,
        BaselineStore baselineStore,
        SettingsStore settingsStore,
        IServiceControlManager scm,
        IoGuard ioGuard,
        EtwProcessWatcher etwWatcher,
        IHostApplicationLifetime hostLifetime,
        ILogger<SleeperWorker> logger)
        : this(
            options,
            baselineStore,
            settingsStore,
            scm,
            ioGuard,
            etwWatcher,
            hostLifetime,
            logger,
            getRunningProcesses: null,
            terminateProcess: null,
            queryFullImagePath: null)
    {
    }

    internal SleeperWorker(
        SleeperOptions options,
        BaselineStore baselineStore,
        SettingsStore settingsStore,
        IServiceControlManager scm,
        IoGuard ioGuard,
        EtwProcessWatcher etwWatcher,
        IHostApplicationLifetime hostLifetime,
        ILogger<SleeperWorker> logger,
        Func<IReadOnlyDictionary<uint, string>>? getRunningProcesses,
        Func<uint, string, string?, ProcessTerminationOutcome>? terminateProcess,
        Func<uint, string?>? queryFullImagePath = null,
        Func<uint, long?>? queryProcessCreationTime = null)
    {
        _options = options;
        _baselineStore = baselineStore;
        _settingsStore = settingsStore;
        _scm = scm;
        _ioGuard = ioGuard;
        _etwWatcher = etwWatcher;
        _hostLifetime = hostLifetime;
        _logger = logger;
        _getRunningProcesses = getRunningProcesses ?? _etwWatcher.GetTrackedProcessesSnapshot;
        _terminateProcess = terminateProcess ?? DefaultTerminateProcess;
        _queryFullImagePath = queryFullImagePath ?? TryQueryFullImagePath;
        _queryProcessCreationTime = queryProcessCreationTime ?? TryQueryProcessCreationTime;
    }

    private static ProcessTerminationOutcome DefaultTerminateProcess(uint pid, string exeName, string? pathContains)
    {
        bool terminated = TryTerminateWhitelistedProcess(pid, exeName, pathContains, out ulong freedBytes);
        return new ProcessTerminationOutcome(terminated, freedBytes);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.DryRun)
        {
            try
            {
                _baselineStore.EnsureSecureDirectory();
                _settingsStore.EnsureSecureDirectory();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not harden ProgramData\\DaemonSleeper directory ACL on startup.");
            }
        }

        LoadProfiles();
        if (_profiles.Length == 0)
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
                _profiles.Length,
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
                TickProfiles(DateTimeOffset.UtcNow, stoppingToken);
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

            await DrainProfilesAsync(cancelFirst: true, TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            _etwWatcher.Dispose();
            _logger.LogInformation("DaemonSleeper stopped cleanly.");
        }
    }

    internal void TickProfiles(DateTimeOffset now, CancellationToken stoppingToken)
    {
        foreach (ProfileRuntime runtime in _profiles)
        {
            if (!runtime.IsEnabled)
            {
                continue;
            }

            if (runtime.HasWindowTriggers &&
                runtime.TryExpireWindowTriggerLease(now, WindowTriggerLeaseTimeout, out StateTransitionResult expiredLease))
            {
                _logger.LogWarning(
                    "Profile '{Id}' window-trigger lease expired after >{Seconds}s without heartbeat: {Prev} -> {Next}.",
                    runtime.Profile.Id,
                    (int)WindowTriggerLeaseTimeout.TotalSeconds,
                    expiredLease.PreviousState,
                    expiredLease.NewState);
            }

            StateTransitionResult result = runtime.StateMachine.OnTick(now);
            if (result.Action != ProfileAction.None)
            {
                if (result.Action is ProfileAction.BeginIoGuard or ProfileAction.ExecuteSleep &&
                    !GetIsInstalled(runtime, now))
                {
                    _ = runtime.StateMachine.TryForceSleeping();
                    _logger.LogInformation(
                        "Skipping auto-sleep for profile '{Id}': application is not installed.",
                        runtime.Profile.Id);
                    continue;
                }

                HandleAction(runtime, result, stoppingToken);
            }
        }
    }

    internal async Task DrainProfilesAsync(bool cancelFirst, TimeSpan timeout)
    {
        ProfileRuntime[] profiles = _profiles;
        if (cancelFirst)
        {
            foreach (ProfileRuntime runtime in profiles)
            {
                runtime.CancelAll();
            }
        }

        await Task.WhenAll(profiles.Select(p => p.DrainAsync(timeout))).ConfigureAwait(false);
    }

    public ServiceStatusSnapshot GetStatusSnapshot()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ProfileRuntime[] profiles = _profiles;
        List<ProfileStatusDto> items = new(profiles.Length);
        List<string>? windowTriggerExes = null;
        HashSet<string>? seenWindowTriggerExes = null;
        ulong totalRamSaved = 0;

        foreach (ProfileRuntime runtime in profiles)
        {
            bool enabled = runtime.IsEnabled;
            if (enabled && runtime.HasWindowTriggers)
            {
                windowTriggerExes ??= [];
                seenWindowTriggerExes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string exe in runtime.Profile.WindowTriggerProcesses)
                {
                    if (seenWindowTriggerExes.Add(exe))
                    {
                        windowTriggerExes.Add(exe);
                    }
                }
            }

            ProfileState smState = runtime.StateMachine.State;
            DateTimeOffset? cooldownEnds = runtime.StateMachine.CooldownEndsAt;
            int cooldownRemaining = enabled && smState == ProfileState.Cooldown && cooldownEnds.HasValue
                ? Math.Max(0, (int)Math.Ceiling((cooldownEnds.Value - now).TotalSeconds))
                : 0;

            bool isInstalled = GetIsInstalled(runtime, now);
            ulong ramSaved = enabled && smState == ProfileState.Sleeping
                ? runtime.StateMachine.RamSavedBytes
                : 0;
            totalRamSaved += ramSaved;

            items.Add(new ProfileStatusDto
            {
                Id = runtime.Profile.Id,
                DisplayName = runtime.Profile.DisplayName,
                DefaultEnabled = runtime.Profile.DefaultEnabled,
                Enabled = enabled,
                IsInstalled = isInstalled,
                UiWarning = runtime.Profile.UiWarning,
                State = enabled ? smState.ToString() : "Disabled",
                ActiveTriggerCount = enabled ? runtime.StateMachine.ActiveTriggerCount : 0,
                CooldownRemainingSeconds = cooldownRemaining,
                RamSavedBytes = ramSaved
            });
        }

        return new ServiceStatusSnapshot
        {
            DryRun = _options.DryRun,
            ServerTimestampUtc = now,
            TotalRamSavedBytes = totalRamSaved,
            Profiles = items,
            WindowTriggerExes = windowTriggerExes ?? (IReadOnlyList<string>)[]
        };
    }

    public IpcResponse ReportWindowTriggers(IReadOnlyList<string> activeWindowExes) =>
        ReportWindowTriggers(activeWindowExes, DateTimeOffset.UtcNow);

    internal IpcResponse ReportWindowTriggers(IReadOnlyList<string> activeWindowExes, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(activeWindowExes);

        foreach (ProfileRuntime runtime in _profiles)
        {
            if (!runtime.HasWindowTriggers || !runtime.IsEnabled)
            {
                continue;
            }

            bool matched = runtime.MatchesAnyWindowTriggerExe(activeWindowExes);
            if (!runtime.ApplyWindowTriggerReport(matched, now, out StateTransitionResult transition))
            {
                continue;
            }

            if (matched)
            {
                if (transition.PreviousState != transition.NewState || transition.Action != ProfileAction.None)
                {
                    _logger.LogInformation(
                        "Profile '{Id}' visible window trigger active: {Prev} -> {Next} (Action={Action}).",
                        runtime.Profile.Id,
                        transition.PreviousState,
                        transition.NewState,
                        transition.Action);
                    HandleAction(runtime, transition, _hostLifetime.ApplicationStopping);
                }
            }
            else if (transition.PreviousState != transition.NewState)
            {
                _logger.LogInformation(
                    "Profile '{Id}' visible window trigger cleared: {Prev} -> {Next} ({Cooldown}s cooldown).",
                    runtime.Profile.Id,
                    transition.PreviousState,
                    transition.NewState,
                    runtime.Profile.CooldownSeconds);
            }
        }

        return new IpcResponse { Ok = true };
    }

    public async Task<IpcResponse> SetProfileEnabledAsync(
        string profileId,
        bool enabled,
        CancellationToken cancellationToken)
    {
        ProfileRuntime? runtime = FindProfile(profileId);
        if (runtime is null)
        {
            return new IpcResponse { Ok = false, Error = $"Unknown profile '{profileId}'." };
        }

        if (!enabled)
        {
            // Prompt any active wake/sleep/IoGuard pass to yield ActionGate quickly.
            runtime.CancelAll();
        }

        await runtime.ActionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!enabled)
            {
                if (!_options.DryRun)
                {
                    _settingsStore.SetProfileEnabled(runtime.Profile.Id, enabled: false);
                }

                runtime.SetEnabled(false);
                runtime.ClearWindowTriggerLease();
                runtime.CancelAll();
                runtime.StateMachine.Reset(ProfileState.Sleeping);

                _logger.LogInformation(
                    "{Prefix}Profile '{Id}' disabled via IPC.",
                    _options.DryRun ? "[DRY-RUN] " : string.Empty,
                    runtime.Profile.Id);
                return new IpcResponse { Ok = true, Status = GetStatusSnapshot() };
            }

            if (!_options.DryRun)
            {
                _settingsStore.SetProfileEnabled(runtime.Profile.Id, enabled: true);
            }

            if (!runtime.IsEnabled)
            {
                runtime.ClearWindowTriggerLease();
                IReadOnlyDictionary<uint, string> preSnapshot = _getRunningProcesses();
                InitializeProfileFromSnapshot(runtime, preSnapshot, DateTimeOffset.UtcNow);
                runtime.SetEnabled(true);

                // Reconcile triggers that exited or started between preSnapshot and flipping IsEnabled.
                IReadOnlyDictionary<uint, string> postSnapshot = _getRunningProcesses();
                DateTimeOffset postEnableNow = DateTimeOffset.UtcNow;

                foreach (KeyValuePair<uint, string> proc in preSnapshot)
                {
                    if (runtime.HasTriggerExeName(proc.Value) && !postSnapshot.ContainsKey(proc.Key))
                    {
                        runtime.StateMachine.OnTriggerStopped(proc.Key, postEnableNow);
                    }
                }

                foreach (KeyValuePair<uint, string> proc in postSnapshot)
                {
                    if (!preSnapshot.ContainsKey(proc.Key) &&
                        runtime.MatchesTrigger(proc.Key, proc.Value, _queryFullImagePath))
                    {
                        runtime.MarkTriggerObservedInSession(postEnableNow);
                        StateTransitionResult tr = runtime.StateMachine.OnTriggerStarted(proc.Key, postEnableNow);
                        if (tr.Action != ProfileAction.None)
                        {
                            HandleAction(runtime, tr, _hostLifetime.ApplicationStopping);
                        }
                    }
                }

                _logger.LogInformation(
                    "{Prefix}Profile '{Id}' re-enabled via IPC.",
                    _options.DryRun ? "[DRY-RUN] " : string.Empty,
                    runtime.Profile.Id);
            }
        }
        finally
        {
            runtime.ActionGate.Release();
        }

        return new IpcResponse { Ok = true, Status = GetStatusSnapshot() };
    }

    public async Task<IpcResponse> ManualWakeAsync(string profileId, CancellationToken cancellationToken)
    {
        ProfileRuntime? runtime = FindProfile(profileId);
        if (runtime is null)
        {
            return new IpcResponse { Ok = false, Error = $"Unknown profile '{profileId}'." };
        }

        if (!runtime.IsEnabled)
        {
            return new IpcResponse
            {
                Ok = false,
                Error = $"Profile '{runtime.Profile.DisplayName}' is disabled. Enable it first.",
                Status = GetStatusSnapshot()
            };
        }

        runtime.CancelIoGuard();
        runtime.CancelSleep();

        CancellationTokenSource wakeCts = runtime.ResetWakeTokenSource(
            _hostLifetime.ApplicationStopping,
            cancellationToken);
        (bool ok, string? error) = await ExecuteWakeAsync(runtime, wakeCts, forceAwake: true).ConfigureAwait(false);

        if (ok)
        {
            _logger.LogInformation("Profile '{Id}' woken manually via IPC.", runtime.Profile.Id);
        }

        return new IpcResponse { Ok = ok, Error = error, Status = GetStatusSnapshot() };
    }

    public async Task<IpcResponse> ManualSleepAsync(string profileId, CancellationToken cancellationToken)
    {
        ProfileRuntime? runtime = FindProfile(profileId);
        if (runtime is null)
        {
            return new IpcResponse { Ok = false, Error = $"Unknown profile '{profileId}'." };
        }

        await runtime.ActionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!runtime.IsEnabled)
            {
                return new IpcResponse
                {
                    Ok = false,
                    Error = $"Profile '{runtime.Profile.DisplayName}' is disabled. Enable it first.",
                    Status = GetStatusSnapshot()
                };
            }

            if (runtime.StateMachine.ActiveTriggerCount > 0 || HasRunningTriggerProcess(runtime))
            {
                return new IpcResponse
                {
                    Ok = false,
                    Error = $"Close {runtime.Profile.DisplayName} first before sleeping.",
                    Status = GetStatusSnapshot()
                };
            }

            runtime.CancelIoGuard();
            runtime.CancelSleep();

            bool hasRunningIoGuarded = runtime.HasIoGuardedProcesses && GetMatchingIoGuardedProcesses(runtime).Count > 0;
            if (hasRunningIoGuarded)
            {
                if (!runtime.StateMachine.TryForceSyncDeferred())
                {
                    return new IpcResponse
                    {
                        Ok = false,
                        Error = $"Close {runtime.Profile.DisplayName} first before sleeping.",
                        Status = GetStatusSnapshot()
                    };
                }

                runtime.CancelWake();
                StartIoGuard(runtime, _hostLifetime.ApplicationStopping, isManual: true);
                _logger.LogInformation("Profile '{Id}' manual sleep skipped cooldown and entered IoGuard via IPC.", runtime.Profile.Id);
                return new IpcResponse { Ok = true, Status = GetStatusSnapshot() };
            }

            if (!runtime.StateMachine.TryForceSleeping())
            {
                return new IpcResponse
                {
                    Ok = false,
                    Error = $"Close {runtime.Profile.DisplayName} first before sleeping.",
                    Status = GetStatusSnapshot()
                };
            }

            runtime.CancelWake();
            CancellationTokenSource sleepCts = runtime.ResetSleepTokenSource(
                _hostLifetime.ApplicationStopping,
                cancellationToken);
            runtime.BeginSleepPass();
            (bool ok, string? error) = await ExecuteSleepCoreAsync(runtime, sleepCts, isManual: true).ConfigureAwait(false);
            if (ok)
            {
                _logger.LogInformation("Profile '{Id}' manual sleep executed immediately via IPC.", runtime.Profile.Id);
            }

            return new IpcResponse { Ok = ok, Error = error, Status = GetStatusSnapshot() };
        }
        finally
        {
            runtime.ActionGate.Release();
        }
    }

    public async Task<IpcResponse> RestoreAllInPlaceAsync(CancellationToken cancellationToken)
    {
        await _restoreGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        ProfileRuntime[] profiles = _profiles;
        List<ProfileRuntime> acquired = new(profiles.Length);

        try
        {
            foreach (ProfileRuntime runtime in profiles)
            {
                runtime.SetEnabled(false);
                runtime.CancelAll();
            }

            foreach (ProfileRuntime runtime in profiles)
            {
                await runtime.ActionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired.Add(runtime);
                runtime.ClearWindowTriggerLease();
                runtime.StateMachine.Reset(ProfileState.Sleeping);
            }

            if (_options.DryRun)
            {
                const string dryRunSummary = "Dry-run: paused all profiles in memory; skipped settings.json and SCM mutations.";
                _logger.LogInformation("[DRY-RUN] RestoreAllInPlace: {Summary}", dryRunSummary);
                return new IpcResponse
                {
                    Ok = true,
                    Status = GetStatusSnapshot(),
                    RestoreResult = new RestoreAllResult { Summary = dryRunSummary }
                };
            }

            try
            {
                _settingsStore.SetProfilesEnabled(profiles.Select(p => p.Profile.Id), enabled: false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to persist disabled overrides to '{Path}' during RestoreAll; continuing baseline service restore.",
                    _settingsStore.FilePath);
            }

            var allowedServices = new HashSet<string>(
                profiles.SelectMany(p => p.Profile.ManagedServices).Select(s => s.Name),
                StringComparer.OrdinalIgnoreCase);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                _hostLifetime.ApplicationStopping,
                cancellationToken);
            RestoreAllResult restoreResult = await BaselineRestorer
                .RestoreAllAsync(
                    _baselineStore,
                    _scm,
                    msg => _logger.LogInformation("RestoreAll: {Message}", msg),
                    linkedCts.Token,
                    allowedServiceNames: allowedServices)
                .ConfigureAwait(false);

            bool ok = restoreResult.FailedServices == 0;
            return new IpcResponse
            {
                Ok = ok,
                Error = ok ? null : $"{restoreResult.FailedServices} service(s) failed to restore.",
                Status = GetStatusSnapshot(),
                RestoreResult = restoreResult
            };
        }
        finally
        {
            foreach (ProfileRuntime runtime in acquired)
            {
                runtime.ActionGate.Release();
            }

            _restoreGate.Release();
        }
    }

    private ProfileRuntime? FindProfile(string profileId)
    {
        foreach (ProfileRuntime runtime in _profiles)
        {
            if (runtime.Profile.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase))
            {
                return runtime;
            }
        }

        return null;
    }

    private bool HasRunningTriggerProcess(ProfileRuntime runtime)
    {
        IReadOnlyDictionary<uint, string> snapshot = _getRunningProcesses();
        foreach (KeyValuePair<uint, string> proc in snapshot)
        {
            if (runtime.MatchesTrigger(proc.Key, proc.Value, _queryFullImagePath))
            {
                return true;
            }
        }

        return false;
    }

    private bool GetIsInstalled(ProfileRuntime runtime, DateTimeOffset now)
    {
        if (runtime.HasObservedTriggerInSession)
        {
            return true;
        }

        if (runtime.StateMachine.ActiveTriggerCount > 0)
        {
            runtime.MarkTriggerObservedInSession(now);
            return true;
        }

        if (runtime.TryGetCachedIsInstalled(now, InstallDetectionCacheTtl, out bool cached))
        {
            return cached;
        }

        if (HasRunningTriggerProcess(runtime))
        {
            runtime.MarkTriggerObservedInSession(now);
            return true;
        }

        bool detected = ProfileInstallationDetector.IsInstalled(
            runtime.Profile,
            _scm,
            hasRunningTriggerProcess: false);
        runtime.UpdateInstallCache(detected, now);
        return detected;
    }

    private IReadOnlyList<(uint Pid, string ExeName)> GetMatchingIoGuardedProcesses(ProfileRuntime runtime)
    {
        IReadOnlyDictionary<uint, string> snapshot = _getRunningProcesses();
        List<(uint Pid, string ExeName)> matches = [];
        foreach (KeyValuePair<uint, string> proc in snapshot)
        {
            if (runtime.MatchesIoGuardedProcess(proc.Key, proc.Value, _queryFullImagePath))
            {
                matches.Add((proc.Key, proc.Value));
            }
        }

        return matches;
    }

    private static string? TryQueryFullImagePath(uint pid) =>
        ProcessPathHelper.TryGetFullImagePath(pid, out string fullPath) ? fullPath : null;

    private DaemonSettings LoadSettingsSafe()
    {
        try
        {
            return _settingsStore.Load();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load settings from '{Path}'; falling back to profile defaults.", _settingsStore.FilePath);
            return new DaemonSettings();
        }
    }

    internal static string GetProfilesDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "profiles");

    internal void LoadProfiles()
    {
        string profilesDir = string.IsNullOrWhiteSpace(_options.ProfilesDirectory)
            ? GetProfilesDirectory()
            : _options.ProfilesDirectory;
        if (!Directory.Exists(profilesDir))
        {
            _profiles = [];
            return;
        }

        DaemonSettings settings = LoadSettingsSafe();
        List<ProfileRuntime> loaded = [];
        HashSet<string> seenIds = new(StringComparer.OrdinalIgnoreCase);

        foreach (string path in Directory.EnumerateFiles(profilesDir, "*.json").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                SuiteProfile? profile = DaemonJsonContext.DeserializeUtf8(bytes, DaemonJsonContext.Default.SuiteProfile);
                ProfileValidationResult validation = ProfileValidator.ValidateAndSanitize(profile);
                if (!validation.IsValid || validation.SanitizedProfile is null)
                {
                    _logger.LogError(
                        "Rejected invalid profile file '{Path}': {Error}",
                        path,
                        validation.Error ?? "Unknown validation failure.");
                    continue;
                }

                SuiteProfile sanitized = validation.SanitizedProfile;
                if (!seenIds.Add(sanitized.Id))
                {
                    _logger.LogWarning("Skipping duplicate profile id '{Id}' in '{Path}'.", sanitized.Id, path);
                    continue;
                }

                foreach (string deniedService in validation.BlockedDeniedServices)
                {
                    _logger.LogCritical(
                        "Blocked denied service '{Service}' while loading profile '{Profile}'.",
                        deniedService,
                        sanitized.Id);
                }

                foreach (string deniedProcess in validation.BlockedDeniedProcesses)
                {
                    _logger.LogCritical(
                        "Blocked denied process '{Process}' while loading profile '{Profile}'.",
                        deniedProcess,
                        sanitized.Id);
                }

                bool initialEnabled = settings.ProfileEnabledOverrides.TryGetValue(sanitized.Id, out bool enabledOverride)
                    ? enabledOverride
                    : sanitized.DefaultEnabled;
                var runtime = new ProfileRuntime(sanitized, initialEnabled);
                loaded.Add(runtime);
                _logger.LogInformation(
                    "Loaded profile '{Id}' ({DisplayName}): Enabled={Enabled} (Default={DefaultEnabled}), {Triggers} triggers, {Services} services, {Processes} processes, cooldown {Cooldown}s, respawnGrace {RespawnGrace}s.",
                    sanitized.Id,
                    sanitized.DisplayName,
                    initialEnabled,
                    sanitized.DefaultEnabled,
                    sanitized.TriggerProcesses.Count,
                    sanitized.ManagedServices.Count,
                    sanitized.ManagedProcesses.Count,
                    sanitized.CooldownSeconds,
                    (int)runtime.StateMachine.RespawnGraceDuration.TotalSeconds);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to parse profile '{Path}'.", path);
            }
        }

        loaded.Sort((a, b) => string.Compare(a.Profile.DisplayName, b.Profile.DisplayName, StringComparison.OrdinalIgnoreCase));
        _profiles = [.. loaded];
    }

    internal void InitializeProfilesFromSnapshot(IReadOnlyDictionary<uint, string> snapshot)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        foreach (ProfileRuntime runtime in _profiles)
        {
            if (!runtime.IsEnabled)
            {
                _logger.LogInformation(
                    "Profile '{Id}' initialized in Disabled state ({Reason}).",
                    runtime.Profile.Id,
                    runtime.Profile.DefaultEnabled ? "persisted override" : "default disabled or persisted override");
                continue;
            }

            InitializeProfileFromSnapshot(runtime, snapshot, now);
        }
    }

    private void InitializeProfileFromSnapshot(
        ProfileRuntime runtime,
        IReadOnlyDictionary<uint, string> snapshot,
        DateTimeOffset now)
    {
        List<uint> activeTriggerPids = [];
        bool anyManagedProcessRunning = false;

        foreach (KeyValuePair<uint, string> proc in snapshot)
        {
            if (runtime.MatchesTrigger(proc.Key, proc.Value, _queryFullImagePath))
            {
                activeTriggerPids.Add(proc.Key);
            }
            else if (runtime.MatchesManagedProcess(proc.Key, proc.Value, _queryFullImagePath))
            {
                anyManagedProcessRunning = true;
            }
        }

        bool isInstalled;
        if (activeTriggerPids.Count > 0)
        {
            runtime.MarkTriggerObservedInSession(now);
            isInstalled = true;
        }
        else
        {
            isInstalled = GetIsInstalled(runtime, now);
        }

        if (!isInstalled)
        {
            runtime.StateMachine.ReinitializeFromSnapshot(
                activeTriggerPids: [],
                hasActiveBackgroundDaemons: false,
                now);
            _logger.LogInformation(
                "Profile '{Id}' is not installed; skipping auto-sleep initialization.",
                runtime.Profile.Id);
            return;
        }

        bool anyActiveNonDisabledService = false;
        if (activeTriggerPids.Count == 0 && !anyManagedProcessRunning)
        {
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
        }

        ProfileState initializedState = runtime.StateMachine.ReinitializeFromSnapshot(
            activeTriggerPids,
            hasActiveBackgroundDaemons: anyManagedProcessRunning || anyActiveNonDisabledService,
            now);

        switch (initializedState)
        {
            case ProfileState.Awake:
                _logger.LogInformation(
                    "Profile '{Id}' initialized in Awake state ({Count} active trigger process(es)).",
                    runtime.Profile.Id,
                    runtime.StateMachine.ActiveTriggerCount);
                break;

            case ProfileState.Cooldown:
                _logger.LogInformation(
                    "Profile '{Id}' detected active background daemons with no trigger open; state Cooldown ({Cooldown}s cooldown).",
                    runtime.Profile.Id,
                    runtime.Profile.CooldownSeconds);
                break;

            default:
                _logger.LogInformation("Profile '{Id}' initialized in Sleeping state.", runtime.Profile.Id);
                break;
        }
    }

    internal void OnProcessStarted(uint pid, string exeName)
    {
        _logger.LogTrace("ETW Start: PID={Pid} Image={ExeName}", pid, exeName);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (ProfileRuntime runtime in _profiles)
        {
            if (!runtime.IsEnabled)
            {
                continue;
            }

            if (runtime.MatchesTrigger(pid, exeName, _queryFullImagePath))
            {
                runtime.MarkTriggerObservedInSession(now);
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
            else if (runtime.MatchesManagedProcess(pid, exeName, _queryFullImagePath))
            {
                // Suppress respawn counting while an active sleep pass is tearing down services/processes
                // or when the profile's app is not installed on this system.
                if (runtime.IsSleepPassActive || !GetIsInstalled(runtime, now))
                {
                    continue;
                }

                StateTransitionResult result = runtime.StateMachine.OnManagedProcessRespawned(now);
                if (result.PreviousState != result.NewState || result.Action != ProfileAction.None)
                {
                    _logger.LogWarning(
                        "Profile '{Id}' managed process '{Exe}' (PID {Pid}) respawned while Sleeping: {Prev} -> {Next} ({Grace}s grace, Action={Action}).",
                        runtime.Profile.Id,
                        exeName,
                        pid,
                        result.PreviousState,
                        result.NewState,
                        (int)runtime.StateMachine.RespawnGraceDuration.TotalSeconds,
                        result.Action);
                    HandleAction(runtime, result, _hostLifetime.ApplicationStopping);
                }
            }
        }
    }

    internal void OnProcessStopped(uint pid, string exeName)
    {
        _logger.LogTrace("ETW Stop: PID={Pid} Image={ExeName}", pid, exeName);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (ProfileRuntime runtime in _profiles)
        {
            if (!runtime.IsEnabled)
            {
                continue;
            }

            if (runtime.HasTriggerExeName(exeName))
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
                runtime.CancelIoGuard();
                runtime.CancelSleep();
                CancellationTokenSource wakeCts = runtime.ResetWakeTokenSource(stoppingToken);
                runtime.RunTracked(() => ExecuteWakeAsync(runtime, wakeCts, forceAwake: false));
                break;

            case ProfileAction.CancelIoGuard:
                runtime.CancelIoGuard();
                break;

            case ProfileAction.BeginIoGuard:
                StartIoGuard(runtime, stoppingToken, isManual: false);
                break;

            case ProfileAction.ExecuteSleep:
                ScheduleSleepPass(runtime, stoppingToken, isManual: false);
                break;

            case ProfileAction.EnterLoopBroken:
                runtime.CancelAll();
                _logger.LogError(
                    "Profile '{Id}' entered LoopBroken state ({Strikes} expired respawn cycles in {Minutes} minutes). Automatic sleeping disabled until restart.",
                    runtime.Profile.Id,
                    ProfileStateMachine.DefaultMaxRespawnsInWindow,
                    runtime.StateMachine.LoopBreakerWindow.TotalMinutes);
                break;
        }
    }

    private void ScheduleSleepPass(ProfileRuntime runtime, CancellationToken stoppingToken, bool isManual)
    {
        CancellationTokenSource sleepCts = runtime.ResetSleepTokenSource(stoppingToken);
        runtime.BeginSleepPass();
        runtime.RunTracked(() => ExecuteSleepAsync(runtime, sleepCts, isManual));
    }

    private void StartIoGuard(ProfileRuntime runtime, CancellationToken stoppingToken, bool isManual)
    {
        (CancellationTokenSource ioCts, long generation) = runtime.ResetIoGuardTokenSource(stoppingToken);
        runtime.RunTracked(async () =>
        {
            try
            {
                IoGuardResult result;
                bool wasCancelled;
                try
                {
                    _logger.LogInformation("Profile '{Id}' waiting for I/O idle on guarded processes...", runtime.Profile.Id);
                    result = await _ioGuard.WaitUntilIdleAsync(
                        () => GetMatchingIoGuardedProcesses(runtime),
                        ioCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    wasCancelled = ioCts.IsCancellationRequested;
                    runtime.ReleaseIoGuardTokenSource(ioCts);
                }

                if (wasCancelled || !runtime.IsEnabled || !runtime.IsCurrentIoGuardGeneration(generation))
                {
                    _logger.LogInformation(
                        "Profile '{Id}' I/O guard result ({Result}) ignored because guard was superseded, cancelled, or disabled.",
                        runtime.Profile.Id,
                        result);
                    return;
                }

                DateTimeOffset now = DateTimeOffset.UtcNow;
                switch (result)
                {
                    case IoGuardResult.Idle:
                        if (!isManual && !GetIsInstalled(runtime, now))
                        {
                            _ = runtime.StateMachine.TryForceSleeping();
                            _logger.LogInformation(
                                "Skipping auto-sleep after I/O guard for profile '{Id}': application is not installed.",
                                runtime.Profile.Id);
                            return;
                        }

                        StateTransitionResult pass = runtime.StateMachine.OnIoGuardPassed(now);
                        if (pass.Action == ProfileAction.ExecuteSleep)
                        {
                            CancellationTokenSource sleepCts = runtime.ResetSleepTokenSource(stoppingToken);
                            runtime.BeginSleepPass();
                            await ExecuteSleepAsync(runtime, sleepCts, isManual).ConfigureAwait(false);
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

    private async Task<(bool Ok, string? Error)> ExecuteWakeAsync(
        ProfileRuntime runtime,
        CancellationTokenSource wakeCts,
        bool forceAwake)
    {
        CancellationToken ct = wakeCts.Token;
        bool gateAcquired = false;
        int failedStarts = 0;
        try
        {
            await runtime.ActionGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;

            if (!runtime.IsEnabled)
            {
                return (false, $"Profile '{runtime.Profile.DisplayName}' is disabled. Enable it first.");
            }

            if (forceAwake)
            {
                runtime.StateMachine.ForceAwake();
            }

            BaselineSnapshot? baselineSnapshot = null;
            if (_baselineStore.Exists)
            {
                if (_options.DryRun)
                {
                    try
                    {
                        baselineSnapshot = _baselineStore.Load();
                    }
                    catch
                    {
                        baselineSnapshot = null;
                    }
                }
                else
                {
                    baselineSnapshot = _baselineStore.Load();
                }
            }

            foreach (ManagedServiceSpec svc in runtime.Profile.ManagedServices)
            {
                bool canWake = runtime.StateMachine.State == ProfileState.Awake ||
                               (runtime.StateMachine.State == ProfileState.LoopBroken && runtime.StateMachine.ActiveTriggerCount > 0);
                if (ct.IsCancellationRequested || !runtime.IsEnabled || !canWake)
                {
                    return (false, "Wake cancelled.");
                }

                if (ImmutableDenyList.IsDenied(svc.Name))
                {
                    continue;
                }

                if (baselineSnapshot is not null &&
                    baselineSnapshot.Services.TryGetValue(svc.Name, out ServiceBaselineEntry? baselineEntry) &&
                    baselineEntry.OriginalStartType == ServiceStartMode.Disabled)
                {
                    _logger.LogInformation(
                        "Skipping baseline-disabled service '{Service}' on wake for profile '{Id}'.",
                        svc.Name,
                        runtime.Profile.Id);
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

                if (startRes.Status is not (ServiceOperationStatus.Success or ServiceOperationStatus.AlreadyInDesiredState))
                {
                    failedStarts++;
                }
            }

            return failedStarts == 0
                ? (true, null)
                : (false, $"Failed to start {failedStarts} service(s) for '{runtime.Profile.DisplayName}'.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "Wake cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during WakeServices for profile '{Id}'.", runtime.Profile.Id);
            return (false, $"Error waking profile '{runtime.Profile.DisplayName}'.");
        }
        finally
        {
            if (gateAcquired)
            {
                runtime.ActionGate.Release();
            }

            runtime.ReleaseWakeTokenSource(wakeCts);
        }
    }

    private async Task ExecuteSleepAsync(ProfileRuntime runtime, CancellationTokenSource sleepCts, bool isManual)
    {
        CancellationToken ct = sleepCts.Token;
        bool gateAcquired = false;
        bool coreStarted = false;
        try
        {
            await runtime.ActionGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;
            coreStarted = true;
            _ = await ExecuteSleepCoreAsync(runtime, sleepCts, isManual).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Sleep pass cancelled for profile '{Id}' (trigger woke or stopping).", runtime.Profile.Id);
        }
        finally
        {
            if (!coreStarted)
            {
                runtime.StateMachine.ClearRamSavedBytes();
                runtime.EndSleepPass();
                runtime.ReleaseSleepTokenSource(sleepCts);
            }

            if (gateAcquired)
            {
                runtime.ActionGate.Release();
            }
        }
    }

    private async Task<(bool Ok, string? Error)> ExecuteSleepCoreAsync(ProfileRuntime runtime, CancellationTokenSource sleepCts, bool isManual)
    {
        CancellationToken ct = sleepCts.Token;
        bool completedCleanly = false;
        string? error = null;
        SleepExecutionResult sleepResult = default;
        try
        {
            bool isInstalled = isManual || GetIsInstalled(runtime, DateTimeOffset.UtcNow);
            sleepResult = await SleepExecutor.ExecuteAsync(
                profile: runtime.Profile,
                dryRun: _options.DryRun,
                scm: _scm,
                baselineStore: _baselineStore,
                getRunningProcesses: _getRunningProcesses,
                queryFullImagePath: _queryFullImagePath,
                terminateProcess: _terminateProcess,
                shouldContinue: () => runtime.IsEnabled && runtime.StateMachine.State == ProfileState.Sleeping,
                logInfo: msg => _logger.LogInformation("{Message}", msg),
                logWarning: msg => _logger.LogWarning("{Message}", msg),
                cancellationToken: ct,
                isInstalled: isInstalled,
                isManual: isManual,
                queryProcessCreationTime: _queryProcessCreationTime).ConfigureAwait(false);

            completedCleanly = !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error = "Sleep cancelled.";
            _logger.LogInformation("Sleep pass cancelled for profile '{Id}' (trigger woke or stopping).", runtime.Profile.Id);
        }
        catch (Exception ex)
        {
            error = $"Error sleeping profile '{runtime.Profile.DisplayName}'.";
            _logger.LogError(ex, "Error during ExecuteSleep for profile '{Id}'.", runtime.Profile.Id);
        }
        finally
        {
            if (completedCleanly && !ct.IsCancellationRequested && runtime.IsEnabled && runtime.StateMachine.State == ProfileState.Sleeping)
            {
                runtime.StateMachine.RecordSleepPassFreedBytes(sleepResult.FreedBytes);
            }
            else
            {
                runtime.StateMachine.ClearRamSavedBytes();
            }

            runtime.EndSleepPass();
            runtime.ReleaseSleepTokenSource(sleepCts);
        }

        if (error is not null)
        {
            return (false, error);
        }

        if (!completedCleanly || !runtime.IsEnabled || runtime.StateMachine.State != ProfileState.Sleeping)
        {
            return (false, "Sleep cancelled.");
        }

        return (true, null);
    }

    private static bool TryTerminateWhitelistedProcess(
        uint pid,
        string expectedExeName,
        string? pathContains,
        out ulong freedPrivateWorkingSetBytes)
    {
        freedPrivateWorkingSetBytes = 0;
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
            if (!ProcessPathHelper.TryGetFullImagePath(hProcess, out string actualPath))
            {
                return false;
            }

            string actualBasename = Path.GetFileName(actualPath);
            if (!actualBasename.Equals(expectedExeName, StringComparison.OrdinalIgnoreCase) ||
                ImmutableDenyList.IsDenied(actualBasename) ||
                !ProcessMatcher.MatchesPathContains(actualPath, pathContains))
            {
                return false;
            }

            bool hasMemory = ProcessMemoryHelper.TryGetPrivateWorkingSetBytes(hProcess, out ulong privateWorkingSetBytes);
            if (!TerminateProcess(hProcess, 0))
            {
                return false;
            }

            freedPrivateWorkingSetBytes = hasMemory ? privateWorkingSetBytes : 0;
            return true;
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    private static long? TryQueryProcessCreationTime(uint pid)
    {
        nint hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProcess == 0)
        {
            return null;
        }

        try
        {
            return GetProcessTimes(hProcess, out long creationTime, out _, out _, out _)
                ? creationTime
                : null;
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
    private static partial bool GetProcessTimes(
        nint hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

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
        private readonly Lock _installGate = new();
        private readonly Lock _windowTriggerGate = new();
        private readonly HashSet<Task> _inflightTasks = [];
        private readonly Dictionary<string, List<TriggerProcessSpec>> _triggersByExe;
        private readonly HashSet<string> _windowTriggerExes;
        private readonly Dictionary<string, List<ManagedProcessSpec>> _managedByExe;
        private readonly Dictionary<string, List<ManagedProcessSpec>> _ioGuardedByExe;
        private CancellationTokenSource? _ioGuardCts;
        private CancellationTokenSource? _sleepCts;
        private CancellationTokenSource? _wakeCts;
        private long _ioGuardGeneration;
        private int _sleepPassActive;
        private int _enabled;
        private bool _hasObservedTriggerInSession;
        private bool _hasCachedInstall;
        private bool _cachedIsInstalled;
        private DateTimeOffset _lastInstallCheckUtc;
        private bool _windowTriggerActive;
        private DateTimeOffset? _windowTriggerLeaseUtc;

        public ProfileRuntime(SuiteProfile profile, bool initialEnabled)
        {
            Profile = profile;
            _enabled = initialEnabled ? 1 : 0;

            _triggersByExe = new Dictionary<string, List<TriggerProcessSpec>>(StringComparer.OrdinalIgnoreCase);
            foreach (TriggerProcessSpec trigger in profile.TriggerProcesses)
            {
                if (!_triggersByExe.TryGetValue(trigger.ExecutableName, out List<TriggerProcessSpec>? list))
                {
                    list = [];
                    _triggersByExe[trigger.ExecutableName] = list;
                }

                list.Add(trigger);
            }

            _windowTriggerExes = new HashSet<string>(profile.WindowTriggerProcesses, StringComparer.OrdinalIgnoreCase);

            _managedByExe = new Dictionary<string, List<ManagedProcessSpec>>(StringComparer.OrdinalIgnoreCase);
            _ioGuardedByExe = new Dictionary<string, List<ManagedProcessSpec>>(StringComparer.OrdinalIgnoreCase);
            foreach (ManagedProcessSpec proc in profile.ManagedProcesses)
            {
                if (!_managedByExe.TryGetValue(proc.ExecutableName, out List<ManagedProcessSpec>? list))
                {
                    list = [];
                    _managedByExe[proc.ExecutableName] = list;
                }

                list.Add(proc);

                if (proc.RequireIoIdle)
                {
                    if (!_ioGuardedByExe.TryGetValue(proc.ExecutableName, out List<ManagedProcessSpec>? ioList))
                    {
                        ioList = [];
                        _ioGuardedByExe[proc.ExecutableName] = ioList;
                    }

                    ioList.Add(proc);
                }
            }

            HasIoGuardedProcesses = _ioGuardedByExe.Count > 0;
            TimeSpan? respawnGraceDuration = profile.RespawnGraceSeconds is int graceSeconds
                ? TimeSpan.FromSeconds(graceSeconds)
                : null;
            StateMachine = new ProfileStateMachine(
                profile.Id,
                TimeSpan.FromSeconds(Math.Max(0, profile.CooldownSeconds)),
                hasIoGuardedProcesses: HasIoGuardedProcesses,
                initialState: ProfileState.Sleeping,
                respawnGraceDuration: respawnGraceDuration);
        }

        public SuiteProfile Profile { get; }
        public bool HasIoGuardedProcesses { get; }
        public bool HasWindowTriggers => _windowTriggerExes.Count > 0;
        public ProfileStateMachine StateMachine { get; }
        public SemaphoreSlim ActionGate { get; } = new(1, 1);
        public bool IsSleepPassActive => Volatile.Read(ref _sleepPassActive) > 0;
        public bool IsEnabled => Volatile.Read(ref _enabled) != 0;

        public bool HasObservedTriggerInSession
        {
            get
            {
                lock (_installGate)
                {
                    return _hasObservedTriggerInSession;
                }
            }
        }

        public bool MatchesAnyWindowTriggerExe(IReadOnlyList<string> activeWindowExes)
        {
            if (_windowTriggerExes.Count == 0 || activeWindowExes.Count == 0)
            {
                return false;
            }

            foreach (string exe in activeWindowExes)
            {
                if (!string.IsNullOrWhiteSpace(exe) && _windowTriggerExes.Contains(exe))
                {
                    return true;
                }
            }

            return false;
        }

        public bool ApplyWindowTriggerReport(bool matched, DateTimeOffset now, out StateTransitionResult transition)
        {
            lock (_windowTriggerGate)
            {
                if (!IsEnabled)
                {
                    _windowTriggerActive = false;
                    _windowTriggerLeaseUtc = null;
                    transition = default;
                    return false;
                }

                if (matched)
                {
                    _windowTriggerLeaseUtc = now;
                    if (_windowTriggerActive)
                    {
                        transition = default;
                        return false;
                    }

                    _windowTriggerActive = true;
                    MarkTriggerObservedInSession(now);
                    transition = StateMachine.OnTriggerStarted(WindowTriggerSentinelPid, now);
                    return true;
                }

                if (!_windowTriggerActive)
                {
                    _windowTriggerLeaseUtc = null;
                    transition = default;
                    return false;
                }

                _windowTriggerActive = false;
                _windowTriggerLeaseUtc = null;
                transition = StateMachine.OnTriggerStopped(WindowTriggerSentinelPid, now);
                return true;
            }
        }

        public bool TryExpireWindowTriggerLease(
            DateTimeOffset now,
            TimeSpan leaseTimeout,
            out StateTransitionResult transition)
        {
            lock (_windowTriggerGate)
            {
                if (!IsEnabled || !_windowTriggerActive || _windowTriggerLeaseUtc is not { } leaseUtc)
                {
                    transition = default;
                    return false;
                }

                if ((now - leaseUtc) <= leaseTimeout)
                {
                    transition = default;
                    return false;
                }

                _windowTriggerActive = false;
                _windowTriggerLeaseUtc = null;
                transition = StateMachine.OnTriggerStopped(WindowTriggerSentinelPid, now);
                return true;
            }
        }

        public void ClearWindowTriggerLease()
        {
            lock (_windowTriggerGate)
            {
                _windowTriggerActive = false;
                _windowTriggerLeaseUtc = null;
            }
        }

        public bool HasTriggerExeName(string exeName) =>
            !string.IsNullOrWhiteSpace(exeName) && _triggersByExe.ContainsKey(exeName);

        public bool MatchesTrigger(uint pid, string exeName, Func<uint, string?> queryFullImagePath)
        {
            if (string.IsNullOrWhiteSpace(exeName) || !_triggersByExe.TryGetValue(exeName, out List<TriggerProcessSpec>? specs))
            {
                return false;
            }

            string? cachedPath = null;
            bool pathQueried = false;
            foreach (TriggerProcessSpec spec in specs)
            {
                if (ProcessMatcher.Matches(spec.ExecutableName, spec.PathContains, exeName, () =>
                {
                    if (!pathQueried)
                    {
                        cachedPath = queryFullImagePath(pid);
                        pathQueried = true;
                    }

                    return cachedPath;
                }))
                {
                    return true;
                }
            }

            return false;
        }

        public bool MatchesManagedProcess(uint pid, string exeName, Func<uint, string?> queryFullImagePath) =>
            MatchesManagedSpecs(_managedByExe, pid, exeName, queryFullImagePath);

        public bool MatchesIoGuardedProcess(uint pid, string exeName, Func<uint, string?> queryFullImagePath) =>
            MatchesManagedSpecs(_ioGuardedByExe, pid, exeName, queryFullImagePath);

        private static bool MatchesManagedSpecs(
            Dictionary<string, List<ManagedProcessSpec>> lookup,
            uint pid,
            string exeName,
            Func<uint, string?> queryFullImagePath)
        {
            if (string.IsNullOrWhiteSpace(exeName) || !lookup.TryGetValue(exeName, out List<ManagedProcessSpec>? specs))
            {
                return false;
            }

            string? cachedPath = null;
            bool pathQueried = false;
            foreach (ManagedProcessSpec spec in specs)
            {
                if (ProcessMatcher.Matches(spec.ExecutableName, spec.PathContains, exeName, () =>
                {
                    if (!pathQueried)
                    {
                        cachedPath = queryFullImagePath(pid);
                        pathQueried = true;
                    }

                    return cachedPath;
                }))
                {
                    return true;
                }
            }

            return false;
        }

        public bool TryGetCachedIsInstalled(DateTimeOffset now, TimeSpan ttl, out bool isInstalled)
        {
            lock (_installGate)
            {
                if (_hasObservedTriggerInSession)
                {
                    isInstalled = true;
                    return true;
                }

                if (_hasCachedInstall && (now - _lastInstallCheckUtc) < ttl)
                {
                    isInstalled = _cachedIsInstalled;
                    return true;
                }

                isInstalled = false;
                return false;
            }
        }

        public void MarkTriggerObservedInSession(DateTimeOffset now)
        {
            lock (_installGate)
            {
                _hasObservedTriggerInSession = true;
                _hasCachedInstall = true;
                _cachedIsInstalled = true;
                _lastInstallCheckUtc = now;
            }
        }

        public void UpdateInstallCache(bool isInstalled, DateTimeOffset now)
        {
            lock (_installGate)
            {
                _hasCachedInstall = true;
                _cachedIsInstalled = isInstalled || _hasObservedTriggerInSession;
                _lastInstallCheckUtc = now;
            }
        }

        public void SetEnabled(bool enabled) => Volatile.Write(ref _enabled, enabled ? 1 : 0);

        public void BeginSleepPass() => Interlocked.Increment(ref _sleepPassActive);
        public void EndSleepPass() => Interlocked.Decrement(ref _sleepPassActive);

        public (CancellationTokenSource Cts, long Generation) ResetIoGuardTokenSource(CancellationToken stoppingToken)
        {
            CancellationTokenSource? previous;
            CancellationTokenSource next = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            long generation;
            lock (_ctsGate)
            {
                previous = _ioGuardCts;
                _ioGuardCts = next;
                generation = ++_ioGuardGeneration;
            }

            CancelSafe(previous);
            return (next, generation);
        }

        public bool IsCurrentIoGuardGeneration(long generation)
        {
            lock (_ctsGate)
            {
                return _ioGuardGeneration == generation;
            }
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

        public CancellationTokenSource ResetSleepTokenSource(
            CancellationToken stoppingToken,
            CancellationToken extraToken = default)
        {
            CancellationTokenSource? previous;
            CancellationTokenSource next = extraToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, extraToken)
                : CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_ctsGate)
            {
                previous = _sleepCts;
                _sleepCts = next;
            }

            CancelSafe(previous);
            return next;
        }

        public void ReleaseSleepTokenSource(CancellationTokenSource cts)
        {
            lock (_ctsGate)
            {
                if (ReferenceEquals(_sleepCts, cts))
                {
                    _sleepCts = null;
                }
            }

            cts.Dispose();
        }

        public CancellationTokenSource ResetWakeTokenSource(
            CancellationToken stoppingToken,
            CancellationToken extraToken = default)
        {
            CancellationTokenSource? previous;
            CancellationTokenSource next = extraToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, extraToken)
                : CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_ctsGate)
            {
                previous = _wakeCts;
                _wakeCts = next;
            }

            CancelSafe(previous);
            return next;
        }

        public void ReleaseWakeTokenSource(CancellationTokenSource cts)
        {
            lock (_ctsGate)
            {
                if (ReferenceEquals(_wakeCts, cts))
                {
                    _wakeCts = null;
                }
            }

            cts.Dispose();
        }

        public void CancelIoGuard()
        {
            CancellationTokenSource? current;
            lock (_ctsGate)
            {
                current = _ioGuardCts;
                _ioGuardCts = null;
                _ioGuardGeneration++;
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

            // ExecuteSleepAsync's finally block owns disposal of sleepCts so concurrent cancellation cannot race Dispose.
            CancelSafe(current);
        }

        public void CancelWake()
        {
            CancellationTokenSource? current;
            lock (_ctsGate)
            {
                current = _wakeCts;
                _wakeCts = null;
            }

            // ExecuteWakeAsync's finally block owns disposal of wakeCts so concurrent cancellation cannot race Dispose.
            CancelSafe(current);
        }

        public void CancelAll()
        {
            CancelIoGuard();
            CancelSleep();
            CancelWake();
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
    }
}
