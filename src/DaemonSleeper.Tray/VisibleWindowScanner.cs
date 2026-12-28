using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DaemonSleeper.Tray;

internal sealed unsafe partial class VisibleWindowScanner
{
    internal const int GWL_EXSTYLE = -20;
    internal const int WS_EX_TOOLWINDOW = 0x00000080;
    internal const uint DWMWA_CLOAKED = 14;
    internal const int MinWindowDimension = 50;

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;
    private const int InitialPidBufferCapacity = 256;
    private const int MaxPidBufferCapacity = 4096;
    private const int StackPathBufferChars = 512;
    private const int MaxPathBufferChars = 32768;

    private uint[] _pidBuffer = new uint[InitialPidBufferCapacity];
    private readonly HashSet<uint> _seenPids = [];
    private char[]? _longPathBuffer;

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private struct EnumWindowsState
    {
        public uint* Pids;
        public int Count;
        public int Capacity;
        public int Overflowed;
    }

    public void Scan(IReadOnlyList<string> watchedExes, List<string> matchedExes)
    {
        ArgumentNullException.ThrowIfNull(matchedExes);
        matchedExes.Clear();

        if (watchedExes is null || watchedExes.Count == 0)
        {
            return;
        }

        int collectedCount = CollectVisibleWindowPids();
        if (collectedCount == 0)
        {
            return;
        }

        _seenPids.Clear();
        for (int i = 0; i < collectedCount; i++)
        {
            _seenPids.Add(_pidBuffer[i]);
        }

        foreach (uint pid in _seenPids)
        {
            if (TryMatchProcessExecutable(pid, watchedExes, out string? matchedExe) &&
                matchedExe is not null &&
                !ContainsIgnoreCase(matchedExes, matchedExe))
            {
                matchedExes.Add(matchedExe);
            }
        }
    }

    internal static bool ShouldIncludeWindow(
        bool isVisible,
        int exStyle,
        bool isCloaked,
        bool isIconic,
        int width,
        int height)
    {
        if (!isVisible)
        {
            return false;
        }

        if ((exStyle & WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }

        if (isCloaked)
        {
            return false;
        }

        if (isIconic)
        {
            return true;
        }

        return width >= MinWindowDimension && height >= MinWindowDimension;
    }

    internal static ReadOnlySpan<char> ExtractFileName(ReadOnlySpan<char> fullPath)
    {
        int lastSep = fullPath.LastIndexOfAny('\\', '/');
        return lastSep >= 0 ? fullPath[(lastSep + 1)..] : fullPath;
    }

    private int CollectVisibleWindowPids()
    {
        while (true)
        {
            EnumWindowsState state;
            fixed (uint* pidPtr = _pidBuffer)
            {
                state = new EnumWindowsState
                {
                    Pids = pidPtr,
                    Count = 0,
                    Capacity = _pidBuffer.Length,
                    Overflowed = 0
                };

                _ = EnumWindows(&EnumWindowsCallback, (nint)(&state));
            }

            if (state.Overflowed != 0 && _pidBuffer.Length < MaxPidBufferCapacity)
            {
                int nextCapacity = Math.Min(_pidBuffer.Length * 2, MaxPidBufferCapacity);
                _pidBuffer = new uint[nextCapacity];
                continue;
            }

            return state.Count;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumWindowsCallback(nint hWnd, nint lParam)
    {
        try
        {
            if (hWnd == 0 || lParam == 0)
            {
                return 1;
            }

            if (!IsWindowVisible(hWnd))
            {
                return 1;
            }

            int exStyle = GetWindowLongW(hWnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0)
            {
                return 1;
            }

            uint cloaked = 0;
            int dwmHr = DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, &cloaked, sizeof(uint));
            bool isCloaked = dwmHr == 0 && cloaked != 0;
            if (isCloaked)
            {
                return 1;
            }

            bool isIconic = IsIconic(hWnd);
            int width = 0;
            int height = 0;
            if (!isIconic)
            {
                if (!GetWindowRect(hWnd, out RECT rect))
                {
                    return 1;
                }

                width = rect.Right - rect.Left;
                height = rect.Bottom - rect.Top;
            }

            if (!ShouldIncludeWindow(
                isVisible: true,
                exStyle: exStyle,
                isCloaked: isCloaked,
                isIconic: isIconic,
                width: width,
                height: height))
            {
                return 1;
            }

            _ = GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0)
            {
                return 1;
            }

            EnumWindowsState* state = (EnumWindowsState*)lParam;
            if (state->Count < state->Capacity)
            {
                state->Pids[state->Count++] = pid;
            }
            else
            {
                state->Overflowed = 1;
            }
        }
        catch
        {
            // Never let a managed exception escape an [UnmanagedCallersOnly] Win32 callback.
        }

        return 1;
    }

    internal bool TryMatchProcessExecutable(
        uint pid,
        IReadOnlyList<string> watchedExes,
        out string? matchedExe)
    {
        matchedExe = null;
        if (pid == 0)
        {
            return false;
        }

        nint hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProcess == 0 || hProcess == -1)
        {
            return false;
        }

        try
        {
            char* stackBuf = stackalloc char[StackPathBufferChars];
            uint len = StackPathBufferChars;
            if (QueryFullProcessImageNameW(hProcess, 0, stackBuf, ref len))
            {
                if (len == 0)
                {
                    return false;
                }

                ReadOnlySpan<char> fileName = ExtractFileName(new ReadOnlySpan<char>(stackBuf, (int)len));
                return TryFindWatchedMatch(fileName, watchedExes, out matchedExe);
            }

            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
            {
                return false;
            }

            _longPathBuffer ??= new char[MaxPathBufferChars];
            fixed (char* heapPtr = _longPathBuffer)
            {
                uint heapLen = (uint)_longPathBuffer.Length;
                if (!QueryFullProcessImageNameW(hProcess, 0, heapPtr, ref heapLen) || heapLen == 0)
                {
                    return false;
                }

                ReadOnlySpan<char> fileName = ExtractFileName(new ReadOnlySpan<char>(heapPtr, (int)heapLen));
                return TryFindWatchedMatch(fileName, watchedExes, out matchedExe);
            }
        }
        finally
        {
            _ = CloseHandle(hProcess);
        }
    }

    private static bool TryFindWatchedMatch(
        ReadOnlySpan<char> fileName,
        IReadOnlyList<string> watchedExes,
        out string? matchedExe)
    {
        if (!fileName.IsEmpty)
        {
            for (int i = 0; i < watchedExes.Count; i++)
            {
                string watched = watchedExes[i];
                if (!string.IsNullOrEmpty(watched) &&
                    fileName.Equals(watched.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    matchedExe = watched;
                    return true;
                }
            }
        }

        matchedExe = null;
        return false;
    }

    private static bool ContainsIgnoreCase(List<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumWindows(
        delegate* unmanaged[Stdcall]<nint, nint, int> lpEnumFunc,
        nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int GetWindowLongW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hWnd, out RECT lpRect);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(
        nint hWnd,
        uint dwAttribute,
        uint* pvAttribute,
        uint cbAttribute);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(
        nint hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
