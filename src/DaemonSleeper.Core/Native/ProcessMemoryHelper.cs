using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DaemonSleeper.Core.Native;

public static partial class ProcessMemoryHelper
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static bool TryGetPrivateUsageBytes(nint processHandle, out ulong privateBytes)
    {
        if (!TryQueryMemoryCounters(processHandle, out PROCESS_MEMORY_COUNTERS_EX counters))
        {
            privateBytes = 0;
            return false;
        }

        privateBytes = counters.PrivateUsage;
        return true;
    }

    public static bool TryGetWorkingSetBytes(nint processHandle, out ulong workingSetBytes)
    {
        if (!TryQueryMemoryCounters(processHandle, out PROCESS_MEMORY_COUNTERS_EX counters))
        {
            workingSetBytes = 0;
            return false;
        }

        workingSetBytes = counters.WorkingSetSize;
        return true;
    }

    public static bool TryGetWorkingSetBytes(uint pid, out ulong workingSetBytes)
    {
        if (pid == 0)
        {
            workingSetBytes = 0;
            return false;
        }

        nint hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProcess == 0)
        {
            workingSetBytes = 0;
            return false;
        }

        try
        {
            return TryGetWorkingSetBytes(hProcess, out workingSetBytes);
        }
        finally
        {
            CloseHandle(hProcess);
        }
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
}
