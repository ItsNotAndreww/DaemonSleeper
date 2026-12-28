using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Safety;

namespace DaemonSleeper.Core.Native;

public enum ServiceOperationStatus
{
    Success,
    NotFound,
    AlreadyInDesiredState,
    TimedOut,
    AccessDenied,
    Failed
}

public readonly record struct ServiceConfigInfo(
    ServiceOperationStatus Status,
    ServiceStartMode StartMode,
    bool DelayedAutostart,
    uint CurrentState,
    int Win32Error = 0,
    uint ProcessId = 0,
    bool IsSharedServiceProcess = false);

public readonly record struct ServiceOperationResult(
    ServiceOperationStatus Status,
    int Win32Error = 0,
    string? Message = null);

public interface IServiceControlManager
{
    ServiceConfigInfo QueryServiceConfig(string serviceName);
    ServiceOperationResult SetStartMode(string serviceName, ServiceStartMode targetMode, bool? explicitDelayedAutostart = null);
    Task<ServiceOperationResult> StopServiceAsync(string serviceName, TimeSpan? timeout = null, CancellationToken cancellationToken = default);
    Task<ServiceOperationResult> StartServiceAsync(string serviceName, TimeSpan? timeout = null, CancellationToken cancellationToken = default);
}

public sealed partial class ServiceControlManager : IServiceControlManager
{
    public static readonly TimeSpan DefaultControlTimeout = TimeSpan.FromSeconds(10);

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;

    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceAutoStart = 0x00000002;
    private const uint ServiceDemandStart = 0x00000003;
    private const uint ServiceDisabled = 0x00000004;
    private const uint ServiceWin32ShareProcess = 0x00000020;

    private const uint ServiceConfigDelayedAutoStartInfo = 3;
    private const int ScStatusProcessInfo = 0;
    private const uint ServiceControlStop = 0x00000001;

    public const uint ServiceStopped = 0x00000001;
    public const uint ServiceStartPending = 0x00000002;
    public const uint ServiceStopPending = 0x00000003;
    public const uint ServiceRunning = 0x00000004;

    private const int ErrorAccessDenied = 5;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceNotActive = 1062;

    public unsafe ServiceConfigInfo QueryServiceConfig(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        nint hScm = OpenSCManagerW(null, null, ScManagerConnect);
        if (hScm == 0)
        {
            int err = Marshal.GetLastPInvokeError();
            return new ServiceConfigInfo(MapError(err), ServiceStartMode.Unknown, false, 0, err);
        }

        try
        {
            nint hService = OpenServiceW(hScm, serviceName, ServiceQueryConfig | ServiceQueryStatus);
            if (hService == 0)
            {
                int err = Marshal.GetLastPInvokeError();
                return new ServiceConfigInfo(MapError(err), ServiceStartMode.Unknown, false, 0, err);
            }

            try
            {
                QueryServiceConfigW(hService, 0, 0, out uint bytesNeeded);
                int queryErr = Marshal.GetLastPInvokeError();
                if (queryErr != ErrorInsufficientBuffer || bytesNeeded < (uint)sizeof(QUERY_SERVICE_CONFIGW))
                {
                    return new ServiceConfigInfo(MapError(queryErr), ServiceStartMode.Unknown, false, 0, queryErr);
                }

                byte[] buffer = new byte[bytesNeeded];
                uint startType;
                uint configServiceType;
                fixed (byte* ptr = buffer)
                {
                    if (!QueryServiceConfigW(hService, (nint)ptr, bytesNeeded, out _))
                    {
                        int err = Marshal.GetLastPInvokeError();
                        return new ServiceConfigInfo(MapError(err), ServiceStartMode.Unknown, false, 0, err);
                    }

                    QUERY_SERVICE_CONFIGW* cfgPtr = (QUERY_SERVICE_CONFIGW*)ptr;
                    startType = cfgPtr->dwStartType;
                    configServiceType = cfgPtr->dwServiceType;
                }

                bool delayedAutostart = false;
                if (startType == ServiceAutoStart)
                {
                    delayedAutostart = ReadDelayedAutostart(hService);
                }

                ServiceStartMode mode = startType switch
                {
                    ServiceAutoStart when delayedAutostart => ServiceStartMode.AutomaticDelayedStart,
                    ServiceAutoStart => ServiceStartMode.Automatic,
                    ServiceDemandStart => ServiceStartMode.Manual,
                    ServiceDisabled => ServiceStartMode.Disabled,
                    _ => ServiceStartMode.Unknown
                };

                uint currentState = 0;
                uint processId = 0;
                uint effectiveServiceType = configServiceType;
                if (QueryServiceStatusEx(
                    hService,
                    ScStatusProcessInfo,
                    out SERVICE_STATUS_PROCESS statusProc,
                    (uint)sizeof(SERVICE_STATUS_PROCESS),
                    out _))
                {
                    currentState = statusProc.dwCurrentState;
                    processId = statusProc.dwProcessId;
                    if (statusProc.dwServiceType != 0)
                    {
                        effectiveServiceType = statusProc.dwServiceType;
                    }
                }

                bool isSharedServiceProcess = (effectiveServiceType & ServiceWin32ShareProcess) != 0;

                return new ServiceConfigInfo(
                    ServiceOperationStatus.Success,
                    mode,
                    delayedAutostart,
                    currentState,
                    0,
                    processId,
                    isSharedServiceProcess);
            }
            finally
            {
                CloseServiceHandle(hService);
            }
        }
        finally
        {
            CloseServiceHandle(hScm);
        }
    }

    public ServiceOperationResult SetStartMode(
        string serviceName,
        ServiceStartMode targetMode,
        bool? explicitDelayedAutostart = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ImmutableDenyList.ThrowIfDenied(serviceName);

        uint dwStartType;
        bool? delayedFlag;
        switch (targetMode)
        {
            case ServiceStartMode.AutomaticDelayedStart:
                dwStartType = ServiceAutoStart;
                delayedFlag = true;
                break;
            case ServiceStartMode.Automatic:
                dwStartType = ServiceAutoStart;
                delayedFlag = explicitDelayedAutostart ?? false;
                break;
            case ServiceStartMode.Manual:
                dwStartType = ServiceDemandStart;
                delayedFlag = null;
                break;
            case ServiceStartMode.Disabled:
                dwStartType = ServiceDisabled;
                delayedFlag = null;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(targetMode), targetMode, "Unsupported start mode.");
        }

        nint hScm = OpenSCManagerW(null, null, ScManagerConnect);
        if (hScm == 0)
        {
            int err = Marshal.GetLastPInvokeError();
            return new ServiceOperationResult(MapError(err), err, "OpenSCManagerW failed.");
        }

        try
        {
            nint hService = OpenServiceW(hScm, serviceName, ServiceChangeConfig);
            if (hService == 0)
            {
                int err = Marshal.GetLastPInvokeError();
                return new ServiceOperationResult(MapError(err), err, "OpenServiceW failed.");
            }

            try
            {
                if (!ChangeServiceConfigW(
                    hService,
                    ServiceNoChange,
                    dwStartType,
                    ServiceNoChange,
                    null,
                    null,
                    0,
                    null,
                    null,
                    null,
                    null))
                {
                    int err = Marshal.GetLastPInvokeError();
                    return new ServiceOperationResult(MapError(err), err, "ChangeServiceConfigW failed.");
                }

                if (delayedFlag.HasValue)
                {
                    var delayedInfo = new SERVICE_DELAYED_AUTO_START_INFO
                    {
                        fDelayedAutostart = delayedFlag.Value ? 1 : 0
                    };

                    if (!ChangeServiceConfig2W(hService, ServiceConfigDelayedAutoStartInfo, ref delayedInfo))
                    {
                        int err = Marshal.GetLastPInvokeError();
                        return new ServiceOperationResult(MapError(err), err, "ChangeServiceConfig2W failed.");
                    }
                }

                return new ServiceOperationResult(ServiceOperationStatus.Success);
            }
            finally
            {
                CloseServiceHandle(hService);
            }
        }
        finally
        {
            CloseServiceHandle(hScm);
        }
    }

    public async Task<ServiceOperationResult> StopServiceAsync(
        string serviceName,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ImmutableDenyList.ThrowIfDenied(serviceName);

        TimeSpan effectiveTimeout = timeout ?? DefaultControlTimeout;

        nint hScm = OpenSCManagerW(null, null, ScManagerConnect);
        if (hScm == 0)
        {
            int err = Marshal.GetLastPInvokeError();
            return new ServiceOperationResult(MapError(err), err, "OpenSCManagerW failed.");
        }

        try
        {
            nint hService = OpenServiceW(hScm, serviceName, ServiceStop | ServiceQueryStatus);
            if (hService == 0)
            {
                int err = Marshal.GetLastPInvokeError();
                return new ServiceOperationResult(MapError(err), err, "OpenServiceW failed.");
            }

            try
            {
                if (!QueryServiceStatusEx(
                    hService,
                    ScStatusProcessInfo,
                    out SERVICE_STATUS_PROCESS status,
                    (uint)Unsafe.SizeOf<SERVICE_STATUS_PROCESS>(),
                    out _))
                {
                    int err = Marshal.GetLastPInvokeError();
                    return new ServiceOperationResult(MapError(err), err, "QueryServiceStatusEx failed.");
                }

                if (status.dwCurrentState == ServiceStopped)
                {
                    return new ServiceOperationResult(ServiceOperationStatus.AlreadyInDesiredState);
                }

                if (status.dwCurrentState != ServiceStopPending)
                {
                    if (!ControlService(hService, ServiceControlStop, out _))
                    {
                        int err = Marshal.GetLastPInvokeError();
                        if (err == ErrorServiceNotActive)
                        {
                            return new ServiceOperationResult(ServiceOperationStatus.AlreadyInDesiredState);
                        }

                        return new ServiceOperationResult(MapError(err), err, "ControlService(STOP) failed.");
                    }
                }

                return await WaitForStateAsync(hService, ServiceStopped, effectiveTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                CloseServiceHandle(hService);
            }
        }
        finally
        {
            CloseServiceHandle(hScm);
        }
    }

    public async Task<ServiceOperationResult> StartServiceAsync(
        string serviceName,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ImmutableDenyList.ThrowIfDenied(serviceName);

        TimeSpan effectiveTimeout = timeout ?? DefaultControlTimeout;

        nint hScm = OpenSCManagerW(null, null, ScManagerConnect);
        if (hScm == 0)
        {
            int err = Marshal.GetLastPInvokeError();
            return new ServiceOperationResult(MapError(err), err, "OpenSCManagerW failed.");
        }

        try
        {
            nint hService = OpenServiceW(hScm, serviceName, ServiceStart | ServiceQueryStatus);
            if (hService == 0)
            {
                int err = Marshal.GetLastPInvokeError();
                return new ServiceOperationResult(MapError(err), err, "OpenServiceW failed.");
            }

            try
            {
                if (!QueryServiceStatusEx(
                    hService,
                    ScStatusProcessInfo,
                    out SERVICE_STATUS_PROCESS status,
                    (uint)Unsafe.SizeOf<SERVICE_STATUS_PROCESS>(),
                    out _))
                {
                    int err = Marshal.GetLastPInvokeError();
                    return new ServiceOperationResult(MapError(err), err, "QueryServiceStatusEx failed.");
                }

                if (status.dwCurrentState == ServiceRunning)
                {
                    return new ServiceOperationResult(ServiceOperationStatus.AlreadyInDesiredState);
                }

                if (status.dwCurrentState != ServiceStartPending)
                {
                    if (!StartServiceW(hService, 0, 0))
                    {
                        int err = Marshal.GetLastPInvokeError();
                        if (err == ErrorServiceAlreadyRunning)
                        {
                            return new ServiceOperationResult(ServiceOperationStatus.AlreadyInDesiredState);
                        }

                        return new ServiceOperationResult(MapError(err), err, "StartServiceW failed.");
                    }
                }

                return await WaitForStateAsync(hService, ServiceRunning, effectiveTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                CloseServiceHandle(hService);
            }
        }
        finally
        {
            CloseServiceHandle(hScm);
        }
    }

    private static unsafe bool ReadDelayedAutostart(nint hService)
    {
        SERVICE_DELAYED_AUTO_START_INFO info = default;
        if (QueryServiceConfig2W(
            hService,
            ServiceConfigDelayedAutoStartInfo,
            (nint)(&info),
            (uint)sizeof(SERVICE_DELAYED_AUTO_START_INFO),
            out uint bytesNeeded))
        {
            return info.fDelayedAutostart != 0;
        }

        int err = Marshal.GetLastPInvokeError();
        if (err == ErrorInsufficientBuffer && bytesNeeded >= (uint)sizeof(SERVICE_DELAYED_AUTO_START_INFO))
        {
            byte[] buf = new byte[bytesNeeded];
            fixed (byte* ptr = buf)
            {
                if (QueryServiceConfig2W(hService, ServiceConfigDelayedAutoStartInfo, (nint)ptr, bytesNeeded, out _))
                {
                    return ((SERVICE_DELAYED_AUTO_START_INFO*)ptr)->fDelayedAutostart != 0;
                }
            }
        }

        return false;
    }

    private static async Task<ServiceOperationResult> WaitForStateAsync(
        nint hService,
        uint desiredState,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            if (!QueryServiceStatusEx(
                hService,
                ScStatusProcessInfo,
                out SERVICE_STATUS_PROCESS status,
                (uint)Unsafe.SizeOf<SERVICE_STATUS_PROCESS>(),
                out _))
            {
                int err = Marshal.GetLastPInvokeError();
                return new ServiceOperationResult(MapError(err), err, "QueryServiceStatusEx failed during wait.");
            }

            if (status.dwCurrentState == desiredState)
            {
                return new ServiceOperationResult(ServiceOperationStatus.Success);
            }

            if (TimeProvider.System.GetElapsedTime(start) >= timeout)
            {
                return new ServiceOperationResult(
                    ServiceOperationStatus.TimedOut,
                    Message: $"Timed out waiting for service state {desiredState} (current: {status.dwCurrentState}).");
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ServiceOperationStatus MapError(int win32Error) =>
        win32Error switch
        {
            ErrorServiceDoesNotExist => ServiceOperationStatus.NotFound,
            ErrorAccessDenied => ServiceOperationStatus.AccessDenied,
            _ => ServiceOperationStatus.Failed
        };

    [StructLayout(LayoutKind.Sequential)]
    internal struct QUERY_SERVICE_CONFIGW
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public nint lpBinaryPathName;
        public nint lpLoadOrderGroup;
        public uint dwTagId;
        public nint lpDependencies;
        public nint lpServiceStartName;
        public nint lpDisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SERVICE_DELAYED_AUTO_START_INFO
    {
        public int fDelayedAutostart;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenSCManagerW(
        string? lpMachineName,
        string? lpDatabaseName,
        uint dwDesiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenServiceW(
        nint hSCManager,
        string lpServiceName,
        uint dwDesiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceConfigW(
        nint hService,
        nint lpServiceConfig,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceConfig2W(
        nint hService,
        uint dwInfoLevel,
        nint lpBuffer,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfigW(
        nint hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        nint lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfig2W(
        nint hService,
        uint dwInfoLevel,
        ref SERVICE_DELAYED_AUTO_START_INFO lpInfo);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(
        nint hService,
        int infoLevel,
        out SERVICE_STATUS_PROCESS lpBuffer,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ControlService(
        nint hService,
        uint dwControl,
        out SERVICE_STATUS lpServiceStatus);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceW(
        nint hService,
        uint dwNumServiceArgs,
        nint lpServiceArgVectors);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint hSCObject);
}
