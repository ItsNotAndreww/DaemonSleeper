using DaemonSleeper.Core.Ipc;

namespace DaemonSleeper.Service.Ipc;

public interface ISleeperController
{
    ServiceStatusSnapshot GetStatusSnapshot();
    Task<IpcResponse> SetProfileEnabledAsync(string profileId, bool enabled, CancellationToken cancellationToken);
    Task<IpcResponse> ManualWakeAsync(string profileId, CancellationToken cancellationToken);
    Task<IpcResponse> ManualSleepAsync(string profileId, CancellationToken cancellationToken);
    Task<IpcResponse> RestoreAllInPlaceAsync(CancellationToken cancellationToken);
    IpcResponse ReportWindowTriggers(IReadOnlyList<string> activeWindowExes);
}
