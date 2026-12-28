using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.Safety;

namespace DaemonSleeper.Core.State;

public static class BaselineRestorer
{
    public static async Task<RestoreAllResult> RestoreAllAsync(
        BaselineStore baselineStore,
        IServiceControlManager scm,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        ISet<string>? allowedServiceNames = null)
    {
        ArgumentNullException.ThrowIfNull(baselineStore);
        ArgumentNullException.ThrowIfNull(scm);

        if (!baselineStore.Exists)
        {
            const string msg = "No baseline.json found; nothing to restore.";
            log?.Invoke(msg);
            return new RestoreAllResult { Summary = msg };
        }

        BaselineSnapshot snapshot = baselineStore.Load();
        if (snapshot.Services.Count == 0)
        {
            const string msg = "Baseline store contains no service entries.";
            log?.Invoke(msg);
            return new RestoreAllResult { Summary = msg };
        }

        int restored = 0;
        int skipped = 0;
        int failed = 0;

        foreach (ServiceBaselineEntry entry in snapshot.Services.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ImmutableDenyList.IsDenied(entry.ServiceName))
            {
                log?.Invoke($"[SKIP] '{entry.ServiceName}' is on the immutable deny list.");
                skipped++;
                continue;
            }

            if (allowedServiceNames is not null && !allowedServiceNames.Contains(entry.ServiceName))
            {
                log?.Invoke($"[SKIP] '{entry.ServiceName}' is not managed by any loaded profile.");
                skipped++;
                continue;
            }

            if (entry.OriginalStartType == ServiceStartMode.Unknown)
            {
                log?.Invoke($"[SKIP] '{entry.ServiceName}' has unknown original start type.");
                skipped++;
                continue;
            }

            if (entry.OriginalStartType == ServiceStartMode.Disabled)
            {
                log?.Invoke($"[SKIP] '{entry.ServiceName}' was already Disabled in baseline; leaving untouched.");
                skipped++;
                continue;
            }

            ServiceOperationResult configResult = scm.SetStartMode(
                entry.ServiceName,
                entry.OriginalStartType,
                entry.OriginalDelayedAutostart);

            if (configResult.Status == ServiceOperationStatus.NotFound)
            {
                log?.Invoke($"[SKIP] '{entry.ServiceName}' no longer exists on this system.");
                skipped++;
                continue;
            }

            if (configResult.Status != ServiceOperationStatus.Success)
            {
                log?.Invoke(
                    $"[FAIL] Could not restore StartType for '{entry.ServiceName}' -> {entry.OriginalStartType} ({configResult.Status}, Win32={configResult.Win32Error}).");
                failed++;
                continue;
            }

            log?.Invoke(
                $"[OK] Restored '{entry.ServiceName}' StartType -> {entry.OriginalStartType} (Delayed={entry.OriginalDelayedAutostart}).");

            if (entry.OriginalStartType is ServiceStartMode.Automatic or ServiceStartMode.AutomaticDelayedStart)
            {
                ServiceOperationResult startResult = await scm
                    .StartServiceAsync(entry.ServiceName, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (startResult.Status is ServiceOperationStatus.Success or ServiceOperationStatus.AlreadyInDesiredState)
                {
                    log?.Invoke($"[OK] Service '{entry.ServiceName}' is running ({startResult.Status}).");
                    restored++;
                }
                else
                {
                    log?.Invoke(
                        $"[WARN] Restored StartType for '{entry.ServiceName}', but failed to start service ({startResult.Status}, Win32={startResult.Win32Error}).");
                    failed++;
                }
            }
            else
            {
                restored++;
            }
        }

        string summary = $"Restored {restored} service(s), skipped {skipped}, failed {failed}.";
        return new RestoreAllResult
        {
            RestoredServices = restored,
            SkippedServices = skipped,
            FailedServices = failed,
            Summary = summary
        };
    }
}
