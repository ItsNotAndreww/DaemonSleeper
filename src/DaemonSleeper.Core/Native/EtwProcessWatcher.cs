using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace DaemonSleeper.Core.Native;

public sealed unsafe partial class EtwProcessWatcher : IDisposable
{
    public const string SessionName = "DaemonSleeper-ProcMon";
    public static readonly Guid KernelProcessProviderGuid = new("22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716");

    private const ulong WineventKeywordProcess = 0x10;
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelInformation = 4;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const ulong InvalidProcessTraceHandle = ulong.MaxValue;
    private const uint Th32csSnapProcess = 0x00000002;
    private const nint InvalidHandleValue = -1;

    private const uint ErrorSuccess = 0;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorWmiInstanceNotFound = 4201;

    private const int LoggerNameTailBytes = 1024;
    private const int PropertiesBufferSize = 120 + LoggerNameTailBytes;

    private const int LifecycleCreated = 0;
    private const int LifecycleStarting = 1;
    private const int LifecycleRunning = 2;
    private const int LifecycleDisposed = 3;

    private readonly Lock _lifecycleLock = new();
    private readonly ConcurrentDictionary<uint, string> _pidToExe = new();
    private int _lifecycleState = LifecycleCreated;
    private ulong _sessionHandle;
    private ulong _traceHandle = InvalidProcessTraceHandle;
    private GCHandle _selfHandle;
    private char* _loggerNameBuffer;
    private Thread? _traceThread;
    private long _snapshotStartQpc;
    private long _snapshotEndQpc;
    private int _stopping;

    public event Action<uint, string>? ProcessStarted;
    public event Action<uint, string>? ProcessStopped;

    public void Start(Action<IReadOnlyDictionary<uint, string>>? onSnapshotReady = null)
    {
        lock (_lifecycleLock)
        {
            if (_lifecycleState == LifecycleDisposed)
            {
                throw new ObjectDisposedException(nameof(EtwProcessWatcher));
            }

            if (_lifecycleState != LifecycleCreated)
            {
                throw new InvalidOperationException("EtwProcessWatcher is already started.");
            }

            _lifecycleState = LifecycleStarting;
        }

        ulong sessionHandle = 0;
        ulong traceHandle = InvalidProcessTraceHandle;
        char* loggerNameBuffer = null;
        GCHandle selfHandle = default;

        try
        {
            byte* propsBuffer = (byte*)NativeMemory.AllocZeroed(PropertiesBufferSize);
            try
            {
                // 1. Stop any orphaned DaemonSleeper-ProcMon session left by a previous crash.
                InitializeTraceProperties(propsBuffer, SessionName);
                uint stopStatus = ControlTraceW(0, SessionName, propsBuffer, EventTraceControlStop);
                if (stopStatus == ErrorAccessDenied)
                {
                    throw new UnauthorizedAccessException(
                        $"Administrator privileges are required to control ETW session '{SessionName}'.");
                }

                if (stopStatus != ErrorSuccess && stopStatus != ErrorWmiInstanceNotFound)
                {
                    throw new Win32Exception((int)stopStatus, $"ControlTraceW(STOP) failed with error {stopStatus}.");
                }

                // 2. Re-zero and re-initialize EVENT_TRACE_PROPERTIES before StartTraceW (never reuse mutated buffer).
                InitializeTraceProperties(propsBuffer, SessionName);
                uint startStatus = StartTraceW(out sessionHandle, SessionName, propsBuffer);
                if (startStatus == ErrorAccessDenied)
                {
                    throw new UnauthorizedAccessException(
                        $"Administrator privileges are required to create ETW session '{SessionName}'.");
                }

                if (startStatus != ErrorSuccess)
                {
                    throw new Win32Exception((int)startStatus, $"StartTraceW failed with error {startStatus}.");
                }
            }
            finally
            {
                NativeMemory.Free(propsBuffer);
            }

            // 3. Enable Microsoft-Windows-Kernel-Process with WINEVENT_KEYWORD_PROCESS (0x10).
            Guid providerGuid = KernelProcessProviderGuid;
            uint enableStatus = EnableTraceEx2(
                sessionHandle,
                in providerGuid,
                EventControlCodeEnableProvider,
                TraceLevelInformation,
                WineventKeywordProcess,
                0,
                0,
                0);
            if (enableStatus != ErrorSuccess)
            {
                throw new Win32Exception((int)enableStatus, $"EnableTraceEx2 failed with error {enableStatus}.");
            }

            // 4. Open real-time trace consumer using blittable UnmanagedCallersOnly callbacks.
            nuint nameByteCount = (nuint)((SessionName.Length + 1) * sizeof(char));
            loggerNameBuffer = (char*)NativeMemory.AllocZeroed(nameByteCount);
            SessionName.AsSpan().CopyTo(new Span<char>(loggerNameBuffer, SessionName.Length));
            loggerNameBuffer[SessionName.Length] = '\0';

            selfHandle = GCHandle.Alloc(this, GCHandleType.Normal);

            EVENT_TRACE_LOGFILEW logfile = default;
            logfile.LoggerName = loggerNameBuffer;
            logfile.ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord;
            logfile.BufferCallback = &OnBufferCallback;
            logfile.EventRecordCallback = &OnEventRecordCallback;
            logfile.Context = GCHandle.ToIntPtr(selfHandle);

            traceHandle = OpenTraceW(ref logfile);
            if (traceHandle == InvalidProcessTraceHandle)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new Win32Exception(err, $"OpenTraceW failed with error {err}.");
            }

            // 5. Populate initial PID -> ExeName map via Toolhelp32 bracketed by QPC timestamps
            //    (matching Wnode.ClientContext = 1) BEFORE starting ProcessTrace.
            _snapshotStartQpc = Stopwatch.GetTimestamp();
            PopulateInitialSnapshot();
            _snapshotEndQpc = Stopwatch.GetTimestamp();

            // 6. Let caller initialize state from the snapshot synchronously before any ETW event is delivered.
            onSnapshotReady?.Invoke(GetProcessSnapshot());

            // 7. Atomically commit handles and launch ProcessTrace thread unless Dispose raced with Start.
            bool disposedDuringStart = false;
            lock (_lifecycleLock)
            {
                if (_lifecycleState == LifecycleDisposed)
                {
                    disposedDuringStart = true;
                }
                else
                {
                    _sessionHandle = sessionHandle;
                    _traceHandle = traceHandle;
                    _selfHandle = selfHandle;
                    _loggerNameBuffer = loggerNameBuffer;

                    ulong capturedTraceHandle = traceHandle;
                    var traceThread = new Thread(() => RunProcessTrace(capturedTraceHandle))
                    {
                        IsBackground = true,
                        Name = "DaemonSleeper-ETW"
                    };
                    _traceThread = traceThread;
                    _lifecycleState = LifecycleRunning;

                    // Start inside the lock so Dispose() can never call Join() on an unstarted Thread.
                    traceThread.Start();
                }
            }

            if (disposedDuringStart)
            {
                CleanupUnstartedResources(sessionHandle, traceHandle, selfHandle, loggerNameBuffer);
            }
        }
        catch
        {
            CleanupUnstartedResources(sessionHandle, traceHandle, selfHandle, loggerNameBuffer);
            lock (_lifecycleLock)
            {
                if (_lifecycleState == LifecycleStarting)
                {
                    _lifecycleState = LifecycleDisposed;
                }
            }

            throw;
        }
    }

    public IReadOnlyDictionary<uint, string> GetTrackedProcessesSnapshot()
    {
        return new Dictionary<uint, string>(_pidToExe);
    }

    public IReadOnlyDictionary<uint, string> GetProcessSnapshot() => GetTrackedProcessesSnapshot();

    public IReadOnlyList<(uint Pid, string ExeName)> GetRunningProcessesMatching(Func<string, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        List<(uint Pid, string ExeName)> matches = [];
        foreach (KeyValuePair<uint, string> pair in _pidToExe)
        {
            if (predicate(pair.Value))
            {
                matches.Add((pair.Key, pair.Value));
            }
        }

        return matches;
    }

    public void Dispose()
    {
        ulong sessionHandle;
        ulong traceHandle;
        Thread? traceThread;
        GCHandle selfHandle;
        char* loggerNameBuffer;

        lock (_lifecycleLock)
        {
            if (_lifecycleState == LifecycleDisposed)
            {
                return;
            }

            Volatile.Write(ref _stopping, 1);

            bool wasRunning = _lifecycleState == LifecycleRunning;
            _lifecycleState = LifecycleDisposed;

            if (!wasRunning)
            {
                // Created (nothing allocated) or Starting (Start() will detect LifecycleDisposed and clean up its locals).
                return;
            }

            sessionHandle = _sessionHandle;
            traceHandle = _traceHandle;
            traceThread = _traceThread;
            selfHandle = _selfHandle;
            loggerNameBuffer = _loggerNameBuffer;

            _sessionHandle = 0;
            _traceHandle = InvalidProcessTraceHandle;
            _traceThread = null;
            _selfHandle = default;
            _loggerNameBuffer = null;
        }

        // Stop the ETW session first so ProcessTrace flushes and exits cleanly without racing CloseTrace.
        if (sessionHandle != 0)
        {
            StopSessionHandle(sessionHandle);
        }

        bool traceThreadExited = traceThread is null || traceThread.Join(TimeSpan.FromSeconds(2));

        if (traceHandle != InvalidProcessTraceHandle)
        {
            CloseTrace(traceHandle);
        }

        if (!traceThreadExited && traceThread is not null)
        {
            traceThreadExited = traceThread.Join(TimeSpan.FromSeconds(3));
        }

        // Only free GCHandle and unmanaged LoggerName buffer after ProcessTrace has actually returned
        // to prevent a native use-after-free if callbacks are still in flight.
        if (traceThreadExited)
        {
            if (selfHandle.IsAllocated)
            {
                selfHandle.Free();
            }

            if (loggerNameBuffer != null)
            {
                NativeMemory.Free(loggerNameBuffer);
            }
        }
    }

    private static void StopSessionHandle(ulong sessionHandle)
    {
        byte* stopProps = (byte*)NativeMemory.AllocZeroed(PropertiesBufferSize);
        try
        {
            InitializeTraceProperties(stopProps, SessionName);
            ControlTraceW(sessionHandle, null, stopProps, EventTraceControlStop);
        }
        finally
        {
            NativeMemory.Free(stopProps);
        }
    }

    private static void CleanupUnstartedResources(
        ulong sessionHandle,
        ulong traceHandle,
        GCHandle selfHandle,
        char* loggerNameBuffer)
    {
        if (sessionHandle != 0)
        {
            StopSessionHandle(sessionHandle);
        }

        if (traceHandle != InvalidProcessTraceHandle)
        {
            CloseTrace(traceHandle);
        }

        if (selfHandle.IsAllocated)
        {
            selfHandle.Free();
        }

        if (loggerNameBuffer != null)
        {
            NativeMemory.Free(loggerNameBuffer);
        }
    }

    private void RunProcessTrace(ulong traceHandle)
    {
        if (traceHandle == InvalidProcessTraceHandle || Volatile.Read(ref _stopping) != 0)
        {
            return;
        }

        ProcessTrace(&traceHandle, 1, 0, 0);
    }

    private void PopulateInitialSnapshot()
    {
        nint snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == InvalidHandleValue || snapshot == 0)
        {
            return;
        }

        try
        {
            PROCESSENTRY32W entry = default;
            entry.dwSize = (uint)sizeof(PROCESSENTRY32W);

            if (!Process32FirstW(snapshot, ref entry))
            {
                return;
            }

            do
            {
                if (entry.th32ProcessID != 0)
                {
                    string exeName = ExtractFixedCharString(entry.szExeFile, 260);
                    if (!string.IsNullOrEmpty(exeName))
                    {
                        _pidToExe[entry.th32ProcessID] = exeName;
                    }
                }
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private void HandleEventRecord(EVENT_RECORD* eventRecord)
    {
        if (eventRecord->EventHeader.ProviderId != KernelProcessProviderGuid)
        {
            return;
        }

        ushort eventId = eventRecord->EventHeader.EventDescriptor.Id;
        if (eventId != 1 && eventId != 2)
        {
            return;
        }

        // Read newly spawned / stopped PID from ETW UserData via TdhGetProperty.
        // EventHeader.ProcessId holds the PARENT PID on Event ID 1 and must NOT be used.
        if (!TryReadUInt32Property(eventRecord, "ProcessID", out uint pid) || pid == 0)
        {
            return;
        }

        long eventQpc = eventRecord->EventHeader.TimeStamp;

        // Suppress stale events buffered between EnableTraceEx2 and PopulateInitialSnapshot.
        if (eventQpc < _snapshotStartQpc)
        {
            return;
        }

        if (eventId == 1)
        {
            if (!TryReadStringProperty(eventRecord, "ImageName", unicodeExpected: true, out string? rawImage))
            {
                return;
            }

            string exeName = ExtractExeBasename(rawImage);
            if (string.IsNullOrEmpty(exeName))
            {
                return;
            }

            if (eventQpc <= _snapshotEndQpc)
            {
                // Process started during the Toolhelp32 scan; emit only if Toolhelp32 missed it.
                if (!_pidToExe.TryAdd(pid, exeName))
                {
                    _pidToExe[pid] = exeName;
                    return;
                }
            }
            else
            {
                _pidToExe[pid] = exeName;
            }

            ProcessStarted?.Invoke(pid, exeName);
        }
        else
        {
            if (!_pidToExe.TryRemove(pid, out string? exeName))
            {
                if (TryReadStringProperty(eventRecord, "ImageName", unicodeExpected: false, out string? fallbackImage))
                {
                    exeName = ExtractExeBasename(fallbackImage);
                }
            }

            if (!string.IsNullOrEmpty(exeName))
            {
                ProcessStopped?.Invoke(pid, exeName);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnBufferCallback(EVENT_TRACE_LOGFILEW* logfile)
    {
        if (logfile == null || logfile->Context == 0)
        {
            return 0;
        }

        try
        {
            if (GCHandle.FromIntPtr(logfile->Context).Target is not EtwProcessWatcher watcher)
            {
                return 0;
            }

            return Volatile.Read(ref watcher._stopping) != 0 ? 0u : 1u;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnEventRecordCallback(EVENT_RECORD* eventRecord)
    {
        if (eventRecord == null || eventRecord->UserContext == 0)
        {
            return;
        }

        try
        {
            if (GCHandle.FromIntPtr(eventRecord->UserContext).Target is not EtwProcessWatcher watcher)
            {
                return;
            }

            if (Volatile.Read(ref watcher._stopping) != 0)
            {
                return;
            }

            watcher.HandleEventRecord(eventRecord);
        }
        catch
        {
            // Never allow a managed exception to cross a native ETW callback boundary.
        }
    }

    private static void InitializeTraceProperties(byte* buffer, string sessionName)
    {
        NativeMemory.Clear(buffer, PropertiesBufferSize);

        var props = (EVENT_TRACE_PROPERTIES*)buffer;
        props->Wnode.BufferSize = PropertiesBufferSize;
        props->Wnode.Guid = default;
        props->Wnode.ClientContext = 1; // QPC timestamps
        props->Wnode.Flags = WnodeFlagTracedGuid;
        props->BufferSize = 64; // KB
        props->LogFileMode = EventTraceRealTimeMode;
        props->FlushTimer = 1; // Flush real-time buffers every 1 second
        props->LogFileNameOffset = 0;
        props->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);

        char* nameDst = (char*)(buffer + sizeof(EVENT_TRACE_PROPERTIES));
        sessionName.AsSpan().CopyTo(new Span<char>(nameDst, sessionName.Length));
        nameDst[sessionName.Length] = '\0';
    }

    private static bool TryReadUInt32Property(EVENT_RECORD* eventRecord, string propertyName, out uint value)
    {
        value = 0;
        fixed (char* namePtr = propertyName)
        {
            PROPERTY_DATA_DESCRIPTOR descriptor = new()
            {
                PropertyName = (ulong)(nuint)namePtr,
                ArrayIndex = uint.MaxValue,
                Reserved = 0
            };

            uint rawValue = 0;
            uint status = TdhGetProperty(
                eventRecord,
                0,
                0,
                1,
                in descriptor,
                sizeof(uint),
                (byte*)&rawValue);
            if (status != ErrorSuccess)
            {
                return false;
            }

            value = rawValue;
            return true;
        }
    }

    private static bool TryReadStringProperty(
        EVENT_RECORD* eventRecord,
        string propertyName,
        bool unicodeExpected,
        out string? value)
    {
        value = null;
        fixed (char* namePtr = propertyName)
        {
            PROPERTY_DATA_DESCRIPTOR descriptor = new()
            {
                PropertyName = (ulong)(nuint)namePtr,
                ArrayIndex = uint.MaxValue,
                Reserved = 0
            };

            uint sizeStatus = TdhGetPropertySize(eventRecord, 0, 0, 1, in descriptor, out uint propSize);
            if (sizeStatus != ErrorSuccess || propSize == 0 || propSize > 65536)
            {
                return false;
            }

            byte[]? rented = null;
            Span<byte> buffer = propSize <= 1024
                ? stackalloc byte[(int)propSize]
                : (rented = ArrayPool<byte>.Shared.Rent((int)propSize)).AsSpan(0, (int)propSize);

            try
            {
                fixed (byte* bufPtr = buffer)
                {
                    uint status = TdhGetProperty(eventRecord, 0, 0, 1, in descriptor, propSize, bufPtr);
                    if (status != ErrorSuccess)
                    {
                        return false;
                    }
                }

                value = DecodeEtwString(buffer, unicodeExpected);
                return !string.IsNullOrEmpty(value);
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
    }

    internal static string DecodeEtwString(ReadOnlySpan<byte> data, bool unicodeExpected)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        bool isUnicode = unicodeExpected
            ? (data.Length >= 2 && (data.Length % 2 == 0))
            : (data.Length >= 4 && (data.Length % 2 == 0) && data[1] == 0 && data[3] == 0);

        if (isUnicode)
        {
            ReadOnlySpan<char> chars = MemoryMarshal.Cast<byte, char>(data);
            int nullIndex = chars.IndexOf('\0');
            if (nullIndex >= 0)
            {
                chars = chars[..nullIndex];
            }

            return new string(chars);
        }

        int zeroIndex = data.IndexOf((byte)0);
        ReadOnlySpan<byte> ansi = zeroIndex >= 0 ? data[..zeroIndex] : data;
        return Encoding.UTF8.GetString(ansi);
    }

    internal static string ExtractExeBasename(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = rawPath.AsSpan().Trim().TrimEnd('\0');
        int lastSep = span.LastIndexOfAny('\\', '/');
        if (lastSep >= 0)
        {
            span = span[(lastSep + 1)..];
        }

        return span.ToString();
    }

    private static string ExtractFixedCharString(char* buffer, int maxLength)
    {
        var span = new ReadOnlySpan<char>(buffer, maxLength);
        int nullIndex = span.IndexOf('\0');
        return nullIndex >= 0 ? new string(span[..nullIndex]) : new string(span);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public nint LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    internal struct EVENT_TRACE_LOGFILEW
    {
        [FieldOffset(0x000)] public char* LogFileName;
        [FieldOffset(0x008)] public char* LoggerName;
        [FieldOffset(0x010)] public long CurrentTime;
        [FieldOffset(0x018)] public uint BuffersRead;
        [FieldOffset(0x01C)] public uint ProcessTraceMode;
        // 0x020..0x077 (88 bytes): EVENT_TRACE CurrentEvent
        // 0x078..0x18F (280 bytes): TRACE_LOGFILE_HEADER LogfileHeader (includes 4-byte x64 pad before BootTime)
        [FieldOffset(0x190)] public delegate* unmanaged[Stdcall]<EVENT_TRACE_LOGFILEW*, uint> BufferCallback;
        [FieldOffset(0x198)] public uint BufferSize;
        [FieldOffset(0x19C)] public uint Filled;
        [FieldOffset(0x1A0)] public uint EventsLost;
        // 0x1A4..0x1A7: 4-byte x64 alignment pad before 8-byte function pointer
        [FieldOffset(0x1A8)] public delegate* unmanaged[Stdcall]<EVENT_RECORD*, void> EventRecordCallback;
        [FieldOffset(0x1B0)] public uint IsKernelTrace;
        // 0x1B4..0x1B7: 4-byte x64 alignment pad before 8-byte Context pointer
        [FieldOffset(0x1B8)] public nint Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ETW_BUFFER_CONTEXT
    {
        public ushort ProcessorIndex;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public nint ExtendedData;
        public nint UserData;
        public nint UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPERTY_DATA_DESCRIPTOR
    {
        public ulong PropertyName;
        public uint ArrayIndex;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint StartTraceW(
        out ulong traceHandle,
        string instanceName,
        byte* properties);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ControlTraceW(
        ulong traceHandle,
        string? instanceName,
        byte* properties,
        uint controlCode);

    [LibraryImport("advapi32.dll")]
    private static partial uint EnableTraceEx2(
        ulong traceHandle,
        in Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        nint enableParameters);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [LibraryImport("advapi32.dll")]
    private static partial uint ProcessTrace(
        ulong* handleArray,
        uint handleCount,
        nint startTime,
        nint endTime);

    [LibraryImport("advapi32.dll")]
    private static partial uint CloseTrace(ulong traceHandle);

    [LibraryImport("tdh.dll")]
    private static partial uint TdhGetPropertySize(
        EVENT_RECORD* pEvent,
        uint tdhContextCount,
        nint pTdhContext,
        uint propertyDataCount,
        in PROPERTY_DATA_DESCRIPTOR pPropertyData,
        out uint pPropertySize);

    [LibraryImport("tdh.dll")]
    private static partial uint TdhGetProperty(
        EVENT_RECORD* pEvent,
        uint tdhContextCount,
        nint pTdhContext,
        uint propertyDataCount,
        in PROPERTY_DATA_DESCRIPTOR pPropertyData,
        uint bufferSize,
        byte* pBuffer);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
