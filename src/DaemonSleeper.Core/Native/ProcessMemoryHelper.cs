using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DaemonSleeper.Core.Native;

public static partial class ProcessMemoryHelper
{
    public static bool TryGetPrivateUsageBytes(nint processHandle, out ulong privateBytes)
    {
        if (processHandle == 0 || processHandle == -1)
        {
            privateBytes = 0;
            return false;
        }

        PROCESS_MEMORY_COUNTERS_EX counters = new()
        {
            cb = (uint)Unsafe.SizeOf<PROCESS_MEMORY_COUNTERS_EX>()
        };

        if (!K32GetProcessMemoryInfo(processHandle, ref counters, counters.cb))
        {
            privateBytes = 0;
            return false;
        }

        privateBytes = counters.PrivateUsage;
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool K32GetProcessMemoryInfo(
        nint process,
        ref PROCESS_MEMORY_COUNTERS_EX ppsmemCounters,
        uint cb);
}
