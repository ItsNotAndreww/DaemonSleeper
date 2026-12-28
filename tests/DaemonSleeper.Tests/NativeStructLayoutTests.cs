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
    public void ProcessMemoryCountersEx_MatchesExactWindowsX64AbiSizeAndOffsets()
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
    }

    [Fact]
    public void ProcessMemoryHelper_ReadsCurrentProcessPrivateUsageBytes()
    {
        using Process current = Process.GetCurrentProcess();
        bool ok = ProcessMemoryHelper.TryGetPrivateUsageBytes(current.Handle, out ulong privateBytes);

        Assert.True(ok);
        Assert.True(privateBytes > 0, "Expected non-zero PrivateUsage for current test process.");

        Assert.False(ProcessMemoryHelper.TryGetPrivateUsageBytes(0, out ulong invalidZero));
        Assert.Equal(0UL, invalidZero);
        Assert.False(ProcessMemoryHelper.TryGetPrivateUsageBytes(-1, out ulong invalidMinusOne));
        Assert.Equal(0UL, invalidMinusOne);

        Assert.True(ProcessMemoryHelper.TryGetWorkingSetBytes(current.Handle, out ulong wsByHandle));
        Assert.True(wsByHandle > 0, "Expected non-zero WorkingSetSize for current test process.");
        Assert.True(ProcessMemoryHelper.TryGetWorkingSetBytes((uint)current.Id, out ulong wsByPid));
        Assert.True(wsByPid > 0, "Expected non-zero WorkingSetSize by PID for current test process.");
        Assert.False(ProcessMemoryHelper.TryGetWorkingSetBytes(0u, out ulong invalidWsPid));
        Assert.Equal(0UL, invalidWsPid);
        Assert.False(ProcessMemoryHelper.TryGetWorkingSetBytes(0, out ulong invalidWsHandle));
        Assert.Equal(0UL, invalidWsHandle);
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
        Assert.Equal(13, profile.TriggerProcesses.Count);
        Assert.Equal(2, profile.ManagedServices.Count);
        Assert.Contains(profile.ManagedServices, s => s.Name == "AdobeUpdateService" && s.StartOnWake);
        Assert.Contains(profile.ManagedServices, s => s.Name == "AdobeARMservice" && !s.StartOnWake);
        Assert.DoesNotContain(profile.ManagedServices, s => s.Name.Equals("AGSService", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(profile.ManagedServices, s => s.Name.Equals("AGMService", StringComparison.OrdinalIgnoreCase));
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
