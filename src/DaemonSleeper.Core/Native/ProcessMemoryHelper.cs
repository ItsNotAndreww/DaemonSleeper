using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DaemonSleeper.Core.Native;

public static partial class ProcessMemoryHelper
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessVmCounters = 3;

    public static bool TryGetPrivateWorkingSetBytes(nint processHandle, out ulong privateWorkingSetBytes)
    {
        if (processHandle == 0 || processHandle == -1)
        {
            privateWorkingSetBytes = 0;
            return false;
        }

        if (TryQueryPrivateWorkingSetViaEx2(processHandle, out privateWorkingSetBytes))
        {
            return true;
        }

        if (TryQueryPrivateWorkingSetViaNtVmCountersEx2(processHandle, out privateWorkingSetBytes))
        {
            return true;
        }

        return TryQueryPrivateWorkingSetViaExFallback(processHandle, out privateWorkingSetBytes);
    }

    public static bool TryGetPrivateWorkingSetBytes(uint pid, out ulong privateWorkingSetBytes)
    {
        if (pid == 0)
        {
            privateWorkingSetBytes = 0;
            return false;
        }

        nint hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProcess == 0 || hProcess == -1)
        {
            privateWorkingSetBytes = 0;
            return false;
        }

        try
        {
            return TryGetPrivateWorkingSetBytes(hProcess, out privateWorkingSetBytes);
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    internal static bool TryQueryPrivateWorkingSetViaEx2(nint processHandle, out ulong privateWorkingSetBytes)
    {
        if (processHandle == 0 || processHandle == -1)
        {
            privateWorkingSetBytes = 0;
            return false;
        }

        uint expectedSize = (uint)Unsafe.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>();
        PROCESS_MEMORY_COUNTERS_EX2 counters = new() { cb = expectedSize };

        if (!K32GetProcessMemoryInfo(processHandle, ref counters, expectedSize) ||
            counters.cb < expectedSize)
        {
            privateWorkingSetBytes = 0;
            return false;
        }

        privateWorkingSetBytes = counters.PrivateWorkingSetSize;
        return true;
    }

    internal static bool TryQueryPrivateWorkingSetViaNtVmCountersEx2(nint processHandle, out ulong privateWorkingSetBytes)
    {
        if (processHandle == 0 || processHandle == -1)
        {
            privateWorkingSetBytes = 0;
            return false;
        }

        uint structSize = (uint)Unsafe.SizeOf<VM_COUNTERS_EX2>();
        VM_COUNTERS_EX2 counters = default;
        int status = NtQueryInformationProcess(
            processHandle,
            ProcessVmCounters,
            ref counters,
            structSize,
            out uint returnLength);

        if (status != 0 || (returnLength != 0 && returnLength < structSize))
        {
            privateWorkingSetBytes = 0;
            return false;
        }

        privateWorkingSetBytes = counters.PrivateWorkingSetSize;
        return true;
    }

    internal static bool TryQueryPrivateWorkingSetViaExFallback(nint processHandle, out ulong privateWorkingSetBytes)
    {
        if (!TryQueryMemoryCounters(processHandle, out PROCESS_MEMORY_COUNTERS_EX counters))
        {
            privateWorkingSetBytes = 0;
            return false;
        }

        privateWorkingSetBytes = Math.Min((ulong)counters.WorkingSetSize, (ulong)counters.PrivateUsage);
        return true;
    }

    private static bool TryQueryMemoryCounters(nint processHandle, out PROCESS_MEMORY_COUNTERS_EX counters)
    {
        if (processHandle == 0 || processHandle == -1)
        {
            counters = default;
            return false;
        }

        counters = new PROCESS_MEMORY_COUNTERS_EX
        {
            cb = (uint)Unsafe.SizeOf<PROCESS_MEMORY_COUNTERS_EX>()
        };

        if (!K32GetProcessMemoryInfo(processHandle, ref counters, counters.cb))
        {
            counters = default;
            return false;
        }

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_MEMORY_COUNTERS_EX
    {
        public uint cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
        public nuint PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VM_COUNTERS_EX2
    {
        public nuint PeakVirtualSize;
        public nuint VirtualSize;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
        public nuint PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool K32GetProcessMemoryInfo(
        nint process,
        ref PROCESS_MEMORY_COUNTERS_EX ppsmemCounters,
        uint cb);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool K32GetProcessMemoryInfo(
        nint process,
        ref PROCESS_MEMORY_COUNTERS_EX2 ppsmemCounters,
        uint cb);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(
        nint processHandle,
        int processInformationClass,
        ref VM_COUNTERS_EX2 processInformation,
        uint processInformationLength,
        out uint returnLength);
}
