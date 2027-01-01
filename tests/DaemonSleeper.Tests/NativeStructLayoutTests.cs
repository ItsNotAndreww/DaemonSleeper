using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.Serialization;
using DaemonSleeper.Tray;

namespace DaemonSleeper.Tests;

public sealed class NativeStructLayoutTests
{
    [Fact]
    public void EtwStructs_MatchExactWindowsX64AbiSizesAndOffsets()
    {
        Assert.True(Environment.Is64BitProcess, "DaemonSleeper targets x64 only.");

        Assert.Equal(48, Unsafe.SizeOf<EtwProcessWatcher.WNODE_HEADER>());
        Assert.Equal(120, Unsafe.SizeOf<EtwProcessWatcher.EVENT_TRACE_PROPERTIES>());
        Assert.Equal(0x68, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_PROPERTIES>(nameof(EtwProcessWatcher.EVENT_TRACE_PROPERTIES.LoggerThreadId)));
        Assert.Equal(0x70, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_PROPERTIES>(nameof(EtwProcessWatcher.EVENT_TRACE_PROPERTIES.LogFileNameOffset)));
        Assert.Equal(0x74, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_PROPERTIES>(nameof(EtwProcessWatcher.EVENT_TRACE_PROPERTIES.LoggerNameOffset)));

        Assert.Equal(448, Unsafe.SizeOf<EtwProcessWatcher.EVENT_TRACE_LOGFILEW>());
        Assert.Equal(0x000, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_LOGFILEW>(nameof(EtwProcessWatcher.EVENT_TRACE_LOGFILEW.LogFileName)));
        Assert.Equal(0x008, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_LOGFILEW>(nameof(EtwProcessWatcher.EVENT_TRACE_LOGFILEW.LoggerName)));
        Assert.Equal(0x01C, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_LOGFILEW>(nameof(EtwProcessWatcher.EVENT_TRACE_LOGFILEW.ProcessTraceMode)));
        Assert.Equal(0x190, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_LOGFILEW>(nameof(EtwProcessWatcher.EVENT_TRACE_LOGFILEW.BufferCallback)));
        Assert.Equal(0x1A8, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_LOGFILEW>(nameof(EtwProcessWatcher.EVENT_TRACE_LOGFILEW.EventRecordCallback)));
        Assert.Equal(0x1B0, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_LOGFILEW>(nameof(EtwProcessWatcher.EVENT_TRACE_LOGFILEW.IsKernelTrace)));
        Assert.Equal(0x1B8, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_TRACE_LOGFILEW>(nameof(EtwProcessWatcher.EVENT_TRACE_LOGFILEW.Context)));

        Assert.Equal(16, Unsafe.SizeOf<EtwProcessWatcher.EVENT_DESCRIPTOR>());
        Assert.Equal(80, Unsafe.SizeOf<EtwProcessWatcher.EVENT_HEADER>());
        Assert.Equal(4, Unsafe.SizeOf<EtwProcessWatcher.ETW_BUFFER_CONTEXT>());
        Assert.Equal(112, Unsafe.SizeOf<EtwProcessWatcher.EVENT_RECORD>());
        Assert.Equal(0x58, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_RECORD>(nameof(EtwProcessWatcher.EVENT_RECORD.ExtendedData)));
        Assert.Equal(0x60, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_RECORD>(nameof(EtwProcessWatcher.EVENT_RECORD.UserData)));
        Assert.Equal(0x68, (int)Marshal.OffsetOf<EtwProcessWatcher.EVENT_RECORD>(nameof(EtwProcessWatcher.EVENT_RECORD.UserContext)));

        Assert.Equal(16, Unsafe.SizeOf<EtwProcessWatcher.PROPERTY_DATA_DESCRIPTOR>());
        Assert.Equal(568, Unsafe.SizeOf<EtwProcessWatcher.PROCESSENTRY32W>());
        Assert.Equal(0x10, (int)Marshal.OffsetOf<EtwProcessWatcher.PROCESSENTRY32W>(nameof(EtwProcessWatcher.PROCESSENTRY32W.th32DefaultHeapID)));
    }

    [Fact]
    public void IoAndScmStructs_MatchExactWindowsX64AbiSizesAndOffsets()
    {
        Assert.Equal(48, Unsafe.SizeOf<IoGuard.IO_COUNTERS>());

        Assert.Equal(64, Unsafe.SizeOf<ServiceControlManager.QUERY_SERVICE_CONFIGW>());
        Assert.Equal(0x10, (int)Marshal.OffsetOf<ServiceControlManager.QUERY_SERVICE_CONFIGW>(nameof(ServiceControlManager.QUERY_SERVICE_CONFIGW.lpBinaryPathName)));
        Assert.Equal(0x28, (int)Marshal.OffsetOf<ServiceControlManager.QUERY_SERVICE_CONFIGW>(nameof(ServiceControlManager.QUERY_SERVICE_CONFIGW.lpDependencies)));

        Assert.Equal(4, Unsafe.SizeOf<ServiceControlManager.SERVICE_DELAYED_AUTO_START_INFO>());
        Assert.Equal(28, Unsafe.SizeOf<ServiceControlManager.SERVICE_STATUS>());
        Assert.Equal(36, Unsafe.SizeOf<ServiceControlManager.SERVICE_STATUS_PROCESS>());
    }

    [Fact]
    public void ProcessMemoryCountersStructs_MatchExactWindowsX64AbiSizesAndOffsets()
    {
        Assert.True(Environment.Is64BitProcess, "DaemonSleeper targets x64 only.");

        Assert.Equal(80, Unsafe.SizeOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX>());
        Assert.Equal(0x00, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX.cb)));
        Assert.Equal(0x04, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX.PageFaultCount)));
        Assert.Equal(0x08, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX.PeakWorkingSetSize)));
        Assert.Equal(0x10, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX.WorkingSetSize)));
        Assert.Equal(0x38, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX.PagefileUsage)));
        Assert.Equal(0x40, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX.PeakPagefileUsage)));
        Assert.Equal(0x48, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX.PrivateUsage)));

        Assert.Equal(96, Unsafe.SizeOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2>());
        Assert.Equal(0x00, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2.cb)));
        Assert.Equal(0x04, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2.PageFaultCount)));
        Assert.Equal(0x08, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2.PeakWorkingSetSize)));
        Assert.Equal(0x10, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2.WorkingSetSize)));
        Assert.Equal(0x48, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2.PrivateUsage)));
        Assert.Equal(0x50, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize)));
        Assert.Equal(0x58, (int)Marshal.OffsetOf<ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2>(nameof(ProcessMemoryHelper.PROCESS_MEMORY_COUNTERS_EX2.SharedCommitUsage)));

        Assert.Equal(112, Unsafe.SizeOf<ProcessMemoryHelper.VM_COUNTERS_EX2>());
        Assert.Equal(0x00, (int)Marshal.OffsetOf<ProcessMemoryHelper.VM_COUNTERS_EX2>(nameof(ProcessMemoryHelper.VM_COUNTERS_EX2.PeakVirtualSize)));
        Assert.Equal(0x10, (int)Marshal.OffsetOf<ProcessMemoryHelper.VM_COUNTERS_EX2>(nameof(ProcessMemoryHelper.VM_COUNTERS_EX2.PageFaultCount)));
        Assert.Equal(0x18, (int)Marshal.OffsetOf<ProcessMemoryHelper.VM_COUNTERS_EX2>(nameof(ProcessMemoryHelper.VM_COUNTERS_EX2.PeakWorkingSetSize)));
        Assert.Equal(0x20, (int)Marshal.OffsetOf<ProcessMemoryHelper.VM_COUNTERS_EX2>(nameof(ProcessMemoryHelper.VM_COUNTERS_EX2.WorkingSetSize)));
        Assert.Equal(0x58, (int)Marshal.OffsetOf<ProcessMemoryHelper.VM_COUNTERS_EX2>(nameof(ProcessMemoryHelper.VM_COUNTERS_EX2.PrivateUsage)));
        Assert.Equal(0x60, (int)Marshal.OffsetOf<ProcessMemoryHelper.VM_COUNTERS_EX2>(nameof(ProcessMemoryHelper.VM_COUNTERS_EX2.PrivateWorkingSetSize)));
        Assert.Equal(0x68, (int)Marshal.OffsetOf<ProcessMemoryHelper.VM_COUNTERS_EX2>(nameof(ProcessMemoryHelper.VM_COUNTERS_EX2.SharedCommitUsage)));
    }

    [Fact]
    public void ProcessMemoryHelper_ReadsCurrentProcessPrivateWorkingSetBytes_AcrossPrimaryAndFallbackPaths()
    {
        using Process current = Process.GetCurrentProcess();

        Assert.True(ProcessMemoryHelper.TryGetPrivateWorkingSetBytes(current.Handle, out ulong pwsByHandle));
        Assert.True(pwsByHandle > 0, "Expected non-zero PrivateWorkingSetSize by handle.");
        current.Refresh();
        ulong totalWorkingSetBytes = (ulong)current.WorkingSet64;
        Assert.True(totalWorkingSetBytes > 0);
        Assert.True(
            pwsByHandle <= totalWorkingSetBytes,
            $"Expected PrivateWorkingSet ({pwsByHandle}) <= TotalWorkingSet ({totalWorkingSetBytes}).");

        Assert.True(ProcessMemoryHelper.TryGetPrivateWorkingSetBytes((uint)current.Id, out ulong pwsByPid));
        Assert.True(pwsByPid > 0, "Expected non-zero PrivateWorkingSetSize by PID.");
        current.Refresh();
        Assert.True(
            pwsByPid <= (ulong)current.WorkingSet64,
            $"Expected PrivateWorkingSet by PID ({pwsByPid}) <= TotalWorkingSet ({current.WorkingSet64}).");

        // Verify primary path (K32GetProcessMemoryInfo -> PROCESS_MEMORY_COUNTERS_EX2) directly;
        // pre-2023 Win10 builds without EX2 support may return false with 0 and fall through to NtQueryInformationProcess.
        if (ProcessMemoryHelper.TryQueryPrivateWorkingSetViaEx2(current.Handle, out ulong pwsEx2))
        {
            Assert.True(pwsEx2 > 0, "Expected non-zero PrivateWorkingSetSize from PROCESS_MEMORY_COUNTERS_EX2.");
            current.Refresh();
            Assert.True(pwsEx2 <= (ulong)current.PeakWorkingSet64);
        }
        else
        {
            Assert.Equal(0UL, pwsEx2);
        }

        // Verify fallback 1 (NtQueryInformationProcess ProcessVmCounters -> VM_COUNTERS_EX2) directly.
        Assert.True(ProcessMemoryHelper.TryQueryPrivateWorkingSetViaNtVmCountersEx2(current.Handle, out ulong pwsNt));
        Assert.True(pwsNt > 0, "Expected non-zero PrivateWorkingSetSize from NtQueryInformationProcess VM_COUNTERS_EX2.");
        current.Refresh();
        Assert.True(pwsNt <= (ulong)current.PeakWorkingSet64);

        // Verify fallback 2 (PROCESS_MEMORY_COUNTERS_EX -> Min(WorkingSetSize, PrivateUsage)) directly.
        // Bound against monotonic PeakWorkingSet64 because Min(WS, PrivateUsage) can equal current WS with 0 headroom under parallel GC.
        Assert.True(ProcessMemoryHelper.TryQueryPrivateWorkingSetViaExFallback(current.Handle, out ulong pwsExFallback));
        Assert.True(pwsExFallback > 0, "Expected non-zero fallback estimate from PROCESS_MEMORY_COUNTERS_EX.");
        current.Refresh();
        Assert.True(pwsExFallback <= (ulong)current.PeakWorkingSet64);

        // Invalid handles and PID 0 must return false and zero across public entry points and internal helpers.
        Assert.False(ProcessMemoryHelper.TryGetPrivateWorkingSetBytes(0, out ulong invalidZeroHandle));
        Assert.Equal(0UL, invalidZeroHandle);
        Assert.False(ProcessMemoryHelper.TryGetPrivateWorkingSetBytes(-1, out ulong invalidMinusOneHandle));
        Assert.Equal(0UL, invalidMinusOneHandle);
        Assert.False(ProcessMemoryHelper.TryGetPrivateWorkingSetBytes(0u, out ulong invalidZeroPid));
        Assert.Equal(0UL, invalidZeroPid);

        foreach (nint invalidHandle in new nint[] { 0, -1 })
        {
            Assert.False(ProcessMemoryHelper.TryQueryPrivateWorkingSetViaEx2(invalidHandle, out ulong ex2Invalid));
            Assert.Equal(0UL, ex2Invalid);
            Assert.False(ProcessMemoryHelper.TryQueryPrivateWorkingSetViaNtVmCountersEx2(invalidHandle, out ulong ntInvalid));
            Assert.Equal(0UL, ntInvalid);
            Assert.False(ProcessMemoryHelper.TryQueryPrivateWorkingSetViaExFallback(invalidHandle, out ulong fbInvalid));
            Assert.Equal(0UL, fbInvalid);
        }
    }

    [Fact]
    public void ProcessPathHelper_ReadsCurrentProcessFullImagePath()
    {
        using Process current = Process.GetCurrentProcess();

        Assert.True(ProcessPathHelper.TryGetFullImagePath((uint)current.Id, out string byPid));
        Assert.False(string.IsNullOrWhiteSpace(byPid));
        Assert.True(Path.IsPathRooted(byPid), $"Expected rooted Win32 path, got '{byPid}'.");

        Assert.True(ProcessPathHelper.TryGetFullImagePath(current.Handle, out string byHandle));
        Assert.Equal(byPid, byHandle, StringComparer.OrdinalIgnoreCase);

        Assert.False(ProcessPathHelper.TryGetFullImagePath(0u, out string zeroPidPath));
        Assert.Equal(string.Empty, zeroPidPath);
        Assert.False(ProcessPathHelper.TryGetFullImagePath(0, out string zeroHandlePath));
        Assert.Equal(string.Empty, zeroHandlePath);
        Assert.False(ProcessPathHelper.TryGetFullImagePath(-1, out string invalidHandlePath));
        Assert.Equal(string.Empty, invalidHandlePath);
    }

    [Fact]
    public void EtwStringDecodingAndBasenameExtraction_HandleNtUnicodeAndAnsiFallback()
    {
        byte[] unicodePath = Encoding.Unicode.GetBytes(@"\Device\HarddiskVolume3\Program Files\Adobe\Adobe Premiere Pro.exe" + "\0");
        string decodedUnicode = EtwProcessWatcher.DecodeEtwString(unicodePath, unicodeExpected: true);
        Assert.Equal("Adobe Premiere Pro.exe", EtwProcessWatcher.ExtractExeBasename(decodedUnicode));

        byte[] ansiFallback = Encoding.ASCII.GetBytes("notepad.exe\0");
        string decodedAnsi = EtwProcessWatcher.DecodeEtwString(ansiFallback, unicodeExpected: false);
        Assert.Equal("notepad.exe", EtwProcessWatcher.ExtractExeBasename(decodedAnsi));
    }

    [Fact]
    public async Task IoGuard_RequiresThreeConsecutiveIdleWindowsAndResetsOnSpike()
    {
        // Sequence: initial=1000, win1=+0 (idle 1), win2=+0 (idle 2), win3=+200_000 (spike -> reset!),
        // win4=+0 (idle 1), win5=+0 (idle 2), win6=+0 (idle 3 -> Idle!)
        ulong[] samples = [1000, 1000, 1000, 201_000, 201_000, 201_000, 201_000];
        int callIndex = 0;

        var guard = new IoGuard(
            timeProvider: TimeProvider.System,
            sampleWindow: TimeSpan.FromMilliseconds(20),
            hardDeferralCap: TimeSpan.FromSeconds(5),
            sampler: _ =>
            {
                int idx = Math.Min(callIndex++, samples.Length - 1);
                return new IoReadSample(Exists: true, AccessDenied: false, TotalTransferBytes: samples[idx]);
            });

        IoGuardResult result = await guard.WaitUntilIdleAsync(
            () => [(4242u, "CoreSync.exe")],
            CancellationToken.None);

        Assert.Equal(IoGuardResult.Idle, result);
        Assert.Equal(samples.Length, callIndex);
    }

    [Fact]
    public async Task IoGuard_SustainedActivity_HitsHardDeferralCapWithTimedOut()
    {
        ulong bytes = 0;
        var guard = new IoGuard(
            timeProvider: TimeProvider.System,
            sampleWindow: TimeSpan.FromMilliseconds(20),
            hardDeferralCap: TimeSpan.FromMilliseconds(90),
            sampler: _ =>
            {
                bytes += 500_000; // Well above 8192 B/s every window
                return new IoReadSample(Exists: true, AccessDenied: false, TotalTransferBytes: bytes);
            });

        IoGuardResult result = await guard.WaitUntilIdleAsync(
            () => [(4242u, "CoreSync.exe")],
            CancellationToken.None);

        Assert.Equal(IoGuardResult.TimedOut, result);
    }

    [Fact]
    public async Task IoGuard_NewlySpawnedPidMidWindow_ResetsConsecutiveIdleCounter()
    {
        // Window 0 (initial): PID 4242 only.
        // Windows 1 & 2: PID 4242 idle (consecutive = 1, 2).
        // Window 3: new PID 5050 appears mid-window (0 delta on first sight) -> must reset consecutive to 0!
        // Windows 4, 5, 6: both PIDs idle -> consecutive reaches 1, 2, 3 -> Idle.
        int targetQueries = 0;
        var guard = new IoGuard(
            timeProvider: TimeProvider.System,
            sampleWindow: TimeSpan.FromMilliseconds(20),
            hardDeferralCap: TimeSpan.FromSeconds(5),
            sampler: pid => new IoReadSample(Exists: true, AccessDenied: false, TotalTransferBytes: pid == 5050 ? 500_000UL : 1000UL));

        IoGuardResult result = await guard.WaitUntilIdleAsync(
            () =>
            {
                int q = targetQueries++;
                return q < 3
                    ? [(4242u, "CoreSync.exe")]
                    : [(4242u, "CoreSync.exe"), (5050u, "CoreSync.exe")];
            },
            CancellationToken.None);

        Assert.Equal(IoGuardResult.Idle, result);
        // 1 initial query + 2 idle windows + 1 warm-up reset window + 3 post-warmup idle windows = 7 queries.
        Assert.Equal(7, targetQueries);
    }

    [Fact]
    public void AdobeProfileJson_DeserializesViaAotSourceGeneratorWithExpectedRules()
    {
        string profilePath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "DaemonSleeper.Service", "profiles", "adobe-cc.json"));

        Assert.True(File.Exists(profilePath), $"Expected profile at {profilePath}");
        byte[] bytes = File.ReadAllBytes(profilePath);
        SuiteProfile? profile = JsonSerializer.Deserialize(bytes, DaemonJsonContext.Default.SuiteProfile);

        Assert.NotNull(profile);
        Assert.Equal("adobe-cc", profile.Id);
        Assert.True(profile.DefaultEnabled);
        Assert.Equal(60, profile.CooldownSeconds);
        Assert.Equal(12, profile.TriggerProcesses.Count);
        Assert.DoesNotContain(profile.TriggerProcesses, t => t.ExecutableName.Equals("Creative Cloud.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["Creative Cloud.exe"], profile.WindowTriggerProcesses.ToArray());
        Assert.Equal(2, profile.ManagedServices.Count);
        Assert.Contains(profile.ManagedServices, s => s.Name == "AdobeUpdateService" && s.StartOnWake);
        Assert.Contains(profile.ManagedServices, s => s.Name == "AdobeARMservice" && s.StartOnWake);
        Assert.DoesNotContain(profile.ManagedServices, s => s.Name.Equals("AGSService", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(profile.ManagedServices, s => s.Name.Equals("AGMService", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(profile.ManagedProcesses, p => p.ExecutableName == "Creative Cloud.exe" && p.RequireIoIdle);
        Assert.Contains(profile.ManagedProcesses, p => p.ExecutableName == "CoreSync.exe" && p.RequireIoIdle);
        Assert.Contains(profile.ManagedProcesses, p => p.ExecutableName == "node.exe" && p.PathContains == @"\Adobe\");
    }

    [Fact]
    public void AdobeProfileJson_WithUtf8BomPreamble_DeserializesCleanly()
    {
        string profilePath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "DaemonSleeper.Service", "profiles", "adobe-cc.json"));

        byte[] rawBytes = File.ReadAllBytes(profilePath);
        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] bomPrefixed = new byte[bom.Length + rawBytes.Length];
        bom.CopyTo(bomPrefixed, 0);
        rawBytes.CopyTo(bomPrefixed, bom.Length);

        SuiteProfile? profile = DaemonJsonContext.DeserializeUtf8(bomPrefixed, DaemonJsonContext.Default.SuiteProfile);

        Assert.NotNull(profile);
        Assert.Equal("adobe-cc", profile.Id);
        Assert.Equal("Adobe Creative Cloud", profile.DisplayName);
    }

    [Fact]
    public void EtwProcessWatcher_DisposeIsIdempotentAndBlocksSubsequentStart()
    {
        var watcher = new EtwProcessWatcher();
        watcher.Dispose();
        watcher.Dispose();

        Assert.Throws<ObjectDisposedException>(() => watcher.Start());
    }

    [Fact]
    public void NativeTrayStructs_MatchExactWindowsX64AbiSizesAndOffsets()
    {
        Assert.True(Environment.Is64BitProcess, "DaemonSleeper targets x64 only.");

        Assert.Equal(976, Unsafe.SizeOf<NativeTrayInterop.NOTIFYICONDATAW>());
        Assert.Equal(8, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.hWnd)));
        Assert.Equal(32, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.hIcon)));
        Assert.Equal(40, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.szTip)));
        Assert.Equal(296, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.dwState)));
        Assert.Equal(304, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.szInfo)));
        Assert.Equal(816, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.uTimeoutOrVersion)));
        Assert.Equal(820, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.szInfoTitle)));
        Assert.Equal(948, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.dwInfoFlags)));
        Assert.Equal(952, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.guidItem)));
        Assert.Equal(968, (int)Marshal.OffsetOf<NativeTrayInterop.NOTIFYICONDATAW>(nameof(NativeTrayInterop.NOTIFYICONDATAW.hBalloonIcon)));

        Assert.Equal(80, Unsafe.SizeOf<NativeTrayInterop.WNDCLASSEXW>());
        Assert.Equal(48, Unsafe.SizeOf<NativeTrayInterop.MSG>());
        Assert.Equal(32, Unsafe.SizeOf<NativeTrayInterop.ICONINFO>());
        Assert.Equal(124, Unsafe.SizeOf<NativeTrayInterop.BITMAPV5HEADER>());
        Assert.Equal(16, Unsafe.SizeOf<VisibleWindowScanner.RECT>());
    }

    [Theory]
    [InlineData(false, 0, false, false, 800, 600, false)] // invisible
    [InlineData(true, VisibleWindowScanner.WS_EX_TOOLWINDOW, false, false, 800, 600, false)] // tool window
    [InlineData(true, 0, true, false, 800, 600, false)] // cloaked by DWM
    [InlineData(true, 0, false, false, 1, 1, false)] // 1x1 hidden helper window
    [InlineData(true, 0, false, false, 49, 50, false)] // below 50px width threshold
    [InlineData(true, 0, false, false, 50, 49, false)] // below 50px height threshold
    [InlineData(true, 0, false, false, 50, 50, true)] // minimum visible window
    [InlineData(true, 0, false, false, 1280, 720, true)] // standard visible app window
    [InlineData(true, 0, false, true, 0, 0, true)] // minimized taskbar window stays Active
    [InlineData(true, 0, false, true, -32000, -32000, true)] // minimized window with off-screen rect
    [InlineData(true, VisibleWindowScanner.WS_EX_TOOLWINDOW, false, true, 0, 0, false)] // iconic tool window still excluded
    [InlineData(true, 0, true, true, 0, 0, false)] // cloaked iconic window still excluded
    public void VisibleWindowScanner_ShouldIncludeWindow_FiltersHiddenToolCloakedTinyAndKeepsMinimized(
        bool isVisible,
        int exStyle,
        bool isCloaked,
        bool isIconic,
        int width,
        int height,
        bool expected)
    {
        Assert.Equal(
            expected,
            VisibleWindowScanner.ShouldIncludeWindow(isVisible, exStyle, isCloaked, isIconic, width, height));
    }

    [Fact]
    public void VisibleWindowScanner_ExtractFileName_HandlesWindowsForwardSlashAndBareNames()
    {
        Assert.Equal("Overwolf.exe", VisibleWindowScanner.ExtractFileName(@"C:\Program Files (x86)\Overwolf\Overwolf.exe").ToString());
        Assert.Equal("OverwolfBrowser.exe", VisibleWindowScanner.ExtractFileName("C:/Overwolf/OverwolfBrowser.exe").ToString());
        Assert.Equal("Overwolf.exe", VisibleWindowScanner.ExtractFileName("Overwolf.exe").ToString());
        Assert.Equal(string.Empty, VisibleWindowScanner.ExtractFileName(@"C:\Overwolf\").ToString());
    }

    [Fact]
    public void VisibleWindowScanner_EmptyWatchListReturnsEmpty_AndRepeatedProcessQueriesDoNotLeakHandles()
    {
        var scanner = new VisibleWindowScanner();
        var matches = new List<string> { "Stale.exe" };

        // Empty watch list returns immediately and clears output list without calling EnumWindows.
        scanner.Scan([], matches);
        Assert.Empty(matches);

        // Live desktop scan smoke check with non-matching exe.
        string[] nonMatchingWatched = ["DaemonSleeper_NonExistent_Window_Probe.exe"];
        scanner.Scan(nonMatchingWatched, matches);
        Assert.Empty(matches);

        // Deterministic Win32 OpenProcess + QueryFullProcessImageNameW + CloseHandle check against
        // current PID (runs reliably even on headless CI with 0 visible windows).
        string currentExe = Path.GetFileName(Environment.ProcessPath ?? string.Empty);
        Assert.False(string.IsNullOrWhiteSpace(currentExe));
        string[] matchingWatched = [currentExe.ToUpperInvariant()];
        uint currentPid = (uint)Environment.ProcessId;

        Assert.True(scanner.TryMatchProcessExecutable(currentPid, matchingWatched, out string? matched));
        Assert.Equal(matchingWatched[0], matched);
        Assert.False(scanner.TryMatchProcessExecutable(currentPid, nonMatchingWatched, out _));

        using Process current = Process.GetCurrentProcess();
        current.Refresh();
        int handlesBefore = current.HandleCount;

        // 600 positive + 600 negative = 1,200 OpenProcess/CloseHandle pairs; any real handle leak
        // adds +1,200 handles, easily exceeding parallel xUnit process-wide handle jitter (< 100).
        for (int i = 0; i < 600; i++)
        {
            Assert.True(scanner.TryMatchProcessExecutable(currentPid, matchingWatched, out _));
            Assert.False(scanner.TryMatchProcessExecutable(currentPid, nonMatchingWatched, out _));
        }

        current.Refresh();
        int handlesAfter = current.HandleCount;
        Assert.True(
            handlesAfter - handlesBefore < 100,
            $"Handle count climbed unexpectedly across 1,200 process queries: before={handlesBefore}, after={handlesAfter}.");
    }

    [Fact]
    public void TrayHost_ShouldSendWindowTriggerReport_SendsOnChangeAnd9sKeepalive_SkipsIdleEmpty()
    {
        const long keepaliveMs = 9000;

        // Idle & empty: must NOT send unnecessary pipe traffic.
        Assert.False(TrayHost.ShouldSendWindowTriggerReport([], [], hasReported: false, nowTicksMs: 1000, lastReportTickMs: 0, keepaliveMs));
        Assert.False(TrayHost.ShouldSendWindowTriggerReport([], [], hasReported: true, nowTicksMs: 50000, lastReportTickMs: 1000, keepaliveMs));

        // Transition empty -> non-empty: MUST send immediately.
        Assert.True(TrayHost.ShouldSendWindowTriggerReport(["Overwolf.exe"], [], hasReported: false, nowTicksMs: 1000, lastReportTickMs: 0, keepaliveMs));

        // Unchanged non-empty before 9s keepalive (case-insensitive, order-independent): skip.
        Assert.False(TrayHost.ShouldSendWindowTriggerReport(
            ["overwolf.exe", "OverwolfBrowser.exe"],
            ["OverwolfBrowser.exe", "Overwolf.exe"],
            hasReported: true,
            nowTicksMs: 9999,
            lastReportTickMs: 1000,
            keepaliveMs));

        // Unchanged non-empty at >= 9s keepalive: MUST send lease keepalive.
        Assert.True(TrayHost.ShouldSendWindowTriggerReport(
            ["Overwolf.exe"],
            ["Overwolf.exe"],
            hasReported: true,
            nowTicksMs: 10000,
            lastReportTickMs: 1000,
            keepaliveMs));

        // Transition non-empty -> empty (closed to tray): MUST send immediately.
        Assert.True(TrayHost.ShouldSendWindowTriggerReport([], ["Overwolf.exe"], hasReported: true, nowTicksMs: 4000, lastReportTickMs: 1000, keepaliveMs));
    }

    [Fact]
    public void TrayIconFactory_CreatesValidHiconsForAllStates_AndAppIcoHasFivePngFrames()
    {
        foreach (TrayVisualState state in Enum.GetValues<TrayVisualState>())
        {
            nint hIcon = TrayIconFactory.CreateTrayIcon(16, state);
            Assert.NotEqual(0, hIcon);
            Assert.True(NativeTrayInterop.DestroyIcon(hIcon));
        }

        string icoPath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "assets", "DaemonSleeper.ico"));
        Assert.True(File.Exists(icoPath), $"Expected app icon at {icoPath}");

        byte[] ico = File.ReadAllBytes(icoPath);
        Assert.True(ico.Length > 6 + 16 * 5);
        Assert.Equal(0, BitConverter.ToUInt16(ico, 0));
        Assert.Equal(1, BitConverter.ToUInt16(ico, 2)); // ICO type
        ushort count = BitConverter.ToUInt16(ico, 4);
        Assert.Equal(5, count);

        int[] expectedSizes = [16, 24, 32, 48, 256];
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        for (int i = 0; i < count; i++)
        {
            int entryOffset = 6 + i * 16;
            int w = ico[entryOffset] == 0 ? 256 : ico[entryOffset];
            int h = ico[entryOffset + 1] == 0 ? 256 : ico[entryOffset + 1];
            uint dataSize = BitConverter.ToUInt32(ico, entryOffset + 8);
            uint dataOffset = BitConverter.ToUInt32(ico, entryOffset + 12);

            Assert.Equal(expectedSizes[i], w);
            Assert.Equal(expectedSizes[i], h);
            Assert.True(dataSize > 32);
            Assert.True(ico.AsSpan((int)dataOffset, pngSig.Length).SequenceEqual(pngSig));
        }
    }
}
