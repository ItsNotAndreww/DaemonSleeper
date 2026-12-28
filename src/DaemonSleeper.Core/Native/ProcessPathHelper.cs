using System.Runtime.InteropServices;

namespace DaemonSleeper.Core.Native;

public static partial class ProcessPathHelper
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;

    public static bool TryGetFullImagePath(uint pid, out string fullPath)
    {
        fullPath = string.Empty;
        if (pid == 0)
        {
            return false;
        }

        nint hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProcess == 0)
        {
            return false;
        }

        try
        {
            return TryGetFullImagePath(hProcess, out fullPath);
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    public static unsafe bool TryGetFullImagePath(nint processHandle, out string fullPath)
    {
        fullPath = string.Empty;
        if (processHandle == 0 || processHandle == -1)
        {
            return false;
        }

        char* stackBuf = stackalloc char[1024];
        uint len = 1024;
        if (QueryFullProcessImageNameW(processHandle, 0, stackBuf, ref len))
        {
            if (len == 0)
            {
                return false;
            }

            fullPath = new string(stackBuf, 0, (int)len);
            return true;
        }

        if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
        {
            return false;
        }

        uint heapCapacity = 32768;
        char[] heapBuf = new char[heapCapacity];
        fixed (char* heapPtr = heapBuf)
        {
            uint heapLen = heapCapacity;
            if (!QueryFullProcessImageNameW(processHandle, 0, heapPtr, ref heapLen) || heapLen == 0)
            {
                return false;
            }

            fullPath = new string(heapPtr, 0, (int)heapLen);
            return true;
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
    private static partial bool CloseHandle(nint hObject);
}
