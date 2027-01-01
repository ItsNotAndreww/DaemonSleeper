using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.Safety;

namespace DaemonSleeper.Core.State;

public readonly record struct SleepExecutionResult(int TerminatedCount, ulong FreedBytes);

public readonly record struct ProcessTerminationOutcome(bool Terminated, ulong FreedBytes);

public static class SleepExecutor
{
    public static async Task<SleepExecutionResult> ExecuteAsync(
        SuiteProfile profile,
        bool dryRun,
        IServiceControlManager scm,
        BaselineStore baselineStore,
        Func<IReadOnlyDictionary<uint, string>> getRunningProcesses,
        Func<uint, string?> queryFullImagePath,
        Func<uint, string, string?, ProcessTerminationOutcome> terminateProcess,
        Func<bool> shouldContinue,
        Action<string>? logInfo = null,
        Action<string>? logWarning = null,
        CancellationToken cancellationToken = default,
        bool isInstalled = true,
        bool isManual = false,
        Func<uint, ulong>? queryServiceWorkingSetBytes = null,
        Func<uint, long?>? queryProcessCreationTime = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(scm);
        ArgumentNullException.ThrowIfNull(baselineStore);
        ArgumentNullException.ThrowIfNull(getRunningProcesses);
        ArgumentNullException.ThrowIfNull(queryFullImagePath);
        ArgumentNullException.ThrowIfNull(terminateProcess);
        ArgumentNullException.ThrowIfNull(shouldContinue);

        if (!isManual && !isInstalled)
        {
            logInfo?.Invoke(
                $"Skipping auto-sleep for profile '{profile.Id}': application is not installed.");
            return new SleepExecutionResult(0, 0);
        }

        Func<uint, ulong> queryServicePrivateWs = queryServiceWorkingSetBytes ?? DefaultQueryServicePrivateWorkingSetBytes;
        BaselineSnapshot? baselineSnapshot = LoadBaselineSafe(baselineStore, dryRun);
        HashSet<uint> protectedServiceHostPids = [];
        HashSet<uint> countedServicePids = [];
        ulong passFreedBytes = 0;

        // 1. Stop managed services via SCM first while keeping Manual start type (never Disabled).
        foreach (ManagedServiceSpec svc in profile.ManagedServices)
        {
            if (cancellationToken.IsCancellationRequested || !shouldContinue())
            {
                return new SleepExecutionResult(0, passFreedBytes);
            }

            if (ImmutableDenyList.IsDenied(svc.Name))
            {
                continue;
            }

            if (IsBaselineDisabled(baselineSnapshot, svc.Name))
            {
                logInfo?.Invoke(
                    $"Skipping service '{svc.Name}' on sleep for profile '{profile.Id}': recorded as Disabled in baseline.json.");
                continue;
            }

            ServiceConfigInfo cfg = scm.QueryServiceConfig(svc.Name);
            if (cfg.Status == ServiceOperationStatus.NotFound)
            {
                continue;
            }

            if (cfg.ProcessId != 0)
            {
                // Never TerminateProcess a Windows service host PID, even during post-stop ETW flush lag.
                protectedServiceHostPids.Add(cfg.ProcessId);
            }

            if (cfg.Status != ServiceOperationStatus.Success)
            {
                logWarning?.Invoke(
                    $"Skipping service '{svc.Name}' on sleep for profile '{profile.Id}': QueryServiceConfig returned {cfg.Status} (Win32={cfg.Win32Error}).");
                continue;
            }

            // Respect user-disabled services cleanly on sleep.
            if (cfg.StartMode == ServiceStartMode.Disabled)
            {
                logInfo?.Invoke($"Skipping user-disabled service '{svc.Name}' on sleep for profile '{profile.Id}'.");
                continue;
            }

            if (dryRun)
            {
                logInfo?.Invoke(
                    $"[DRY-RUN] Sleep profile '{profile.Id}': would capture baseline ({cfg.StartMode}, Delayed={cfg.DelayedAutostart}), set '{svc.Name}' to Manual, and stop service.");
                continue;
            }

            if (cfg.StartMode != ServiceStartMode.Unknown)
            {
                bool captured = baselineStore.RecordIfAbsent(svc.Name, cfg.StartMode, cfg.DelayedAutostart);
                if (captured)
                {
                    logInfo?.Invoke(
                        $"Captured original baseline for '{svc.Name}': {cfg.StartMode} (Delayed={cfg.DelayedAutostart}).");
                }

                if (cfg.StartMode != ServiceStartMode.Manual)
                {
                    ServiceOperationResult setRes = scm.SetStartMode(svc.Name, ServiceStartMode.Manual);
                    if (setRes.Status != ServiceOperationStatus.Success)
                    {
                        logWarning?.Invoke(
                            $"Failed to set '{svc.Name}' to Manual ({setRes.Status}, Win32={setRes.Win32Error}).");
                    }
                }

                ulong preStopServicePrivateWs = 0;
                if (cfg.ProcessId != 0 &&
                    cfg.CurrentState != ServiceControlManager.ServiceStopped &&
                    !cfg.IsSharedServiceProcess &&
                    !countedServicePids.Contains(cfg.ProcessId) &&
                    IsDedicatedServiceProcessImage(queryFullImagePath(cfg.ProcessId)))
                {
                    preStopServicePrivateWs = queryServicePrivateWs(cfg.ProcessId);
                }

                ServiceOperationResult stopRes = await scm
                    .StopServiceAsync(svc.Name, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (stopRes.Status == ServiceOperationStatus.Success &&
                    preStopServicePrivateWs > 0 &&
                    countedServicePids.Add(cfg.ProcessId))
                {
                    passFreedBytes += preStopServicePrivateWs;
                }

                logInfo?.Invoke(
                    FormattableString.Invariant(
                        $"Sleep profile '{profile.Id}': StopService('{svc.Name}') -> {stopRes.Status} (Win32={stopRes.Win32Error}, PrivateWS={preStopServicePrivateWs / (1024.0 * 1024.0):F1} MB)."));

                if (stopRes.Status is not (ServiceOperationStatus.Success or ServiceOperationStatus.AlreadyInDesiredState) &&
                    cfg.ProcessId == 0)
                {
                    ServiceConfigInfo postStopCfg = scm.QueryServiceConfig(svc.Name);
                    if (postStopCfg.ProcessId != 0)
                    {
                        protectedServiceHostPids.Add(postStopCfg.ProcessId);
                    }
                }
            }
        }

        // 2. Terminate lingering managed processes in the EXACT array order declared in JSON (parent before child).
        IReadOnlyDictionary<uint, string> runningProcesses = getRunningProcesses();
        HashSet<uint> handledPids = [];
        int terminatedCount = 0;

        foreach (ManagedProcessSpec spec in profile.ManagedProcesses)
        {
            if (cancellationToken.IsCancellationRequested || !shouldContinue())
            {
                return new SleepExecutionResult(terminatedCount, passFreedBytes);
            }

            if (ImmutableDenyList.IsDenied(spec.ExecutableName))
            {
                continue;
            }

            List<(uint Pid, string ExeName)> candidates = [];
            foreach (KeyValuePair<uint, string> proc in runningProcesses)
            {
                if (handledPids.Contains(proc.Key) || protectedServiceHostPids.Contains(proc.Key))
                {
                    continue;
                }

                if (proc.Value.Equals(spec.ExecutableName, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((proc.Key, proc.Value));
                }
            }

            if (candidates.Count > 1 && queryProcessCreationTime is not null)
            {
                List<(uint Pid, string ExeName, long CreationTime)> timedCandidates = new(candidates.Count);
                foreach ((uint pid, string exeName) in candidates)
                {
                    long creationTime = queryProcessCreationTime(pid) ?? long.MaxValue;
                    timedCandidates.Add((pid, exeName, creationTime));
                }

                timedCandidates.Sort(static (a, b) =>
                {
                    int cmp = a.CreationTime.CompareTo(b.CreationTime);
                    return cmp != 0 ? cmp : a.Pid.CompareTo(b.Pid);
                });

                candidates.Clear();
                foreach ((uint pid, string exeName, _) in timedCandidates)
                {
                    candidates.Add((pid, exeName));
                }
            }
            else
            {
                candidates.Sort(static (a, b) => a.Pid.CompareTo(b.Pid));
            }

            foreach ((uint pid, string exeName) in candidates)
            {
                if (cancellationToken.IsCancellationRequested || !shouldContinue())
                {
                    return new SleepExecutionResult(terminatedCount, passFreedBytes);
                }

                if (ImmutableDenyList.IsDenied(exeName))
                {
                    continue;
                }

                // When pathContains is set, verify full image path read-only before attempting termination
                // so unrelated processes (e.g. non-Adobe node.exe) are skipped without requesting PROCESS_TERMINATE.
                if (!string.IsNullOrWhiteSpace(spec.PathContains) &&
                    !ProcessMatcher.Matches(spec.ExecutableName, spec.PathContains, exeName, () => queryFullImagePath(pid)))
                {
                    continue;
                }

                if (dryRun)
                {
                    handledPids.Add(pid);
                    logInfo?.Invoke(
                        $"[DRY-RUN] Sleep profile '{profile.Id}': would terminate lingering managed process '{exeName}' (PID {pid}).");
                    continue;
                }

                ProcessTerminationOutcome outcome = terminateProcess(pid, spec.ExecutableName, spec.PathContains);
                if (outcome.Terminated)
                {
                    handledPids.Add(pid);
                    terminatedCount++;
                    passFreedBytes += outcome.FreedBytes;
                }

                logInfo?.Invoke(
                    FormattableString.Invariant(
                        $"Sleep profile '{profile.Id}': TerminateProcess('{exeName}', PID {pid}) -> {(outcome.Terminated ? "Terminated" : "SkippedOrAlreadyExited")} (PrivateWS={outcome.FreedBytes / (1024.0 * 1024.0):F1} MB)."));
            }
        }

        return new SleepExecutionResult(terminatedCount, passFreedBytes);
    }

    private static ulong DefaultQueryServicePrivateWorkingSetBytes(uint pid) =>
        ProcessMemoryHelper.TryGetPrivateWorkingSetBytes(pid, out ulong privateWs) ? privateWs : 0;

    private static bool IsDedicatedServiceProcessImage(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        string fileName = Path.GetFileName(fullPath);
        return !string.IsNullOrWhiteSpace(fileName) &&
               !fileName.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static BaselineSnapshot? LoadBaselineSafe(BaselineStore baselineStore, bool dryRun)
    {
        if (!baselineStore.Exists)
        {
            return null;
        }

        if (!dryRun)
        {
            return baselineStore.Load();
        }

        try
        {
            return baselineStore.Load();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsBaselineDisabled(BaselineSnapshot? snapshot, string serviceName) =>
        snapshot is not null &&
        snapshot.Services.TryGetValue(serviceName, out ServiceBaselineEntry? entry) &&
        entry.OriginalStartType == ServiceStartMode.Disabled;
}
