using System.Runtime.InteropServices;
using DaemonSleeper.Core.Safety;

namespace DaemonSleeper.Core.Native;

public enum IoGuardResult
{
    Idle,
    TimedOut,
    Cancelled
}

internal readonly record struct IoReadSample(bool Exists, bool AccessDenied, ulong TotalTransferBytes);

public sealed partial class IoGuard
{
    public const double IdleBytesPerSecondThreshold = 8192.0;
    public const int RequiredConsecutiveIdleWindows = 3;
    public static readonly TimeSpan DefaultSampleWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultHardDeferralCap = TimeSpan.FromMinutes(10);

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorAccessDenied = 5;

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _sampleWindow;
    private readonly TimeSpan _hardDeferralCap;
    private readonly Func<uint, IoReadSample> _sampler;

    public IoGuard(TimeProvider? timeProvider = null)
        : this(timeProvider, DefaultSampleWindow, DefaultHardDeferralCap, TryReadProcessIoBytes)
    {
    }

    internal IoGuard(
        TimeProvider? timeProvider,
        TimeSpan sampleWindow,
        TimeSpan hardDeferralCap,
        Func<uint, IoReadSample> sampler)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sampleWindow = sampleWindow;
        _hardDeferralCap = hardDeferralCap;
        _sampler = sampler;
    }

    public async Task<IoGuardResult> WaitUntilIdleAsync(
        Func<IReadOnlyList<(uint Pid, string ExeName)>> getTargetProcesses,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(getTargetProcesses);

        long guardStart = _timeProvider.GetTimestamp();
        Dictionary<uint, ulong> previousBytes = [];

        if (!TrySampleInitial(getTargetProcesses(), previousBytes, out bool anyActiveOrDenied))
        {
            return IoGuardResult.Idle;
        }

        if (!anyActiveOrDenied)
        {
            return IoGuardResult.Idle;
        }

        int consecutiveIdleWindows = 0;

        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return IoGuardResult.Cancelled;
            }

            if (_timeProvider.GetElapsedTime(guardStart) >= _hardDeferralCap)
            {
                return IoGuardResult.TimedOut;
            }

            long windowStart = _timeProvider.GetTimestamp();
            try
            {
                await Task.Delay(_sampleWindow, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return IoGuardResult.Cancelled;
            }

            IReadOnlyList<(uint Pid, string ExeName)> targets = getTargetProcesses();
            if (targets.Count == 0)
            {
                return IoGuardResult.Idle;
            }

            Dictionary<uint, ulong> nextPrevious = [];
            ulong totalDeltaBytes = 0;
            int activeCount = 0;
            bool anyAccessDenied = false;
            bool anyNewPid = false;

            foreach ((uint pid, string exeName) in targets)
            {
                if (ImmutableDenyList.IsDenied(exeName))
                {
                    continue;
                }

                IoReadSample sample = _sampler(pid);
                if (!sample.Exists)
                {
                    continue;
                }

                if (sample.AccessDenied)
                {
                    anyAccessDenied = true;
                    continue;
                }

                activeCount++;
                if (previousBytes.TryGetValue(pid, out ulong prev))
                {
                    if (sample.TotalTransferBytes >= prev)
                    {
                        totalDeltaBytes += sample.TotalTransferBytes - prev;
                    }
                }
                else
                {
                    anyNewPid = true;
                }

                nextPrevious[pid] = sample.TotalTransferBytes;
            }

            if (activeCount == 0 && !anyAccessDenied)
            {
                return IoGuardResult.Idle;
            }

            double elapsedSeconds = Math.Max(0.001, _timeProvider.GetElapsedTime(windowStart).TotalSeconds);
            double bytesPerSecond = totalDeltaBytes / elapsedSeconds;

            if (!anyAccessDenied && !anyNewPid && bytesPerSecond < IdleBytesPerSecondThreshold)
            {
                consecutiveIdleWindows++;
                if (consecutiveIdleWindows >= RequiredConsecutiveIdleWindows)
                {
                    return IoGuardResult.Idle;
                }
            }
            else
            {
                consecutiveIdleWindows = 0;
            }

            previousBytes = nextPrevious;

            if (_timeProvider.GetElapsedTime(guardStart) >= _hardDeferralCap)
            {
                return IoGuardResult.TimedOut;
            }
        }
    }

    private bool TrySampleInitial(
        IReadOnlyList<(uint Pid, string ExeName)> targets,
        Dictionary<uint, ulong> previousBytes,
        out bool anyActiveOrDenied)
    {
        anyActiveOrDenied = false;
        if (targets.Count == 0)
        {
            return false;
        }

        foreach ((uint pid, string exeName) in targets)
        {
            if (ImmutableDenyList.IsDenied(exeName))
            {
                continue;
            }

            IoReadSample sample = _sampler(pid);
            if (!sample.Exists)
            {
                continue;
            }

            anyActiveOrDenied = true;
            if (!sample.AccessDenied)
            {
                previousBytes[pid] = sample.TotalTransferBytes;
            }
        }

        return true;
    }

    internal static IoReadSample TryReadProcessIoBytes(uint pid)
    {
        nint processHandle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (processHandle == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            return error == ErrorAccessDenied
                ? new IoReadSample(Exists: true, AccessDenied: true, TotalTransferBytes: 0)
                : new IoReadSample(Exists: false, AccessDenied: false, TotalTransferBytes: 0);
        }

        try
        {
            if (!GetProcessIoCounters(processHandle, out IO_COUNTERS counters))
            {
                return new IoReadSample(Exists: false, AccessDenied: false, TotalTransferBytes: 0);
            }

            ulong total = counters.ReadTransferCount + counters.WriteTransferCount + counters.OtherTransferCount;
            return new IoReadSample(Exists: true, AccessDenied: false, TotalTransferBytes: total);
        }
        finally
        {
            CloseHandle(processHandle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(
        nint hProcess,
        out IO_COUNTERS lpIoCounters);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
