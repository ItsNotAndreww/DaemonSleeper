using System.Diagnostics;
using DaemonSleeper.Core.Native;

namespace DaemonSleeper.Tests;

[Trait("Category", "Integration")]
public sealed class NativeIntegrationTests
{
    [Fact]
    public async Task IoGuard_DetectsIdleOnLiveNotepadProcess()
    {
        using Process? notepad = Process.Start(new ProcessStartInfo("notepad.exe")
        {
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Minimized
        });
        Assert.NotNull(notepad);

        try
        {
            uint pid = (uint)notepad.Id;
            await Task.Delay(500);

            var guard = new IoGuard(
                timeProvider: TimeProvider.System,
                sampleWindow: TimeSpan.FromMilliseconds(250),
                hardDeferralCap: TimeSpan.FromSeconds(10),
                sampler: IoGuard.TryReadProcessIoBytes);

            IoGuardResult result = await guard.WaitUntilIdleAsync(
                () => [(pid, "notepad.exe")],
                CancellationToken.None);

            Assert.Equal(IoGuardResult.Idle, result);
        }
        finally
        {
            if (!notepad.HasExited)
            {
                notepad.Kill();
                notepad.WaitForExit(3000);
            }
        }
    }

    [Fact]
    public async Task EtwProcessWatcher_DetectsNotepadStartAndStopInRealTime()
    {
        var startedPids = new System.Collections.Concurrent.ConcurrentDictionary<uint, bool>();
        var stoppedPids = new System.Collections.Concurrent.ConcurrentDictionary<uint, bool>();
        using var eventSignal = new SemaphoreSlim(0);

        using var watcher = new EtwProcessWatcher();
        watcher.ProcessStarted += (pid, exe) =>
        {
            if (exe.Equals("notepad.exe", StringComparison.OrdinalIgnoreCase))
            {
                startedPids[pid] = true;
                eventSignal.Release();
            }
        };

        watcher.ProcessStopped += (pid, exe) =>
        {
            if (exe.Equals("notepad.exe", StringComparison.OrdinalIgnoreCase))
            {
                stoppedPids[pid] = true;
                eventSignal.Release();
            }
        };

        watcher.Start();
        await Task.Delay(300);

        using Process? notepad = Process.Start(new ProcessStartInfo("notepad.exe")
        {
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Minimized
        });
        Assert.NotNull(notepad);
        uint expectedPid = (uint)notepad.Id;

        try
        {
            using var startCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!startedPids.ContainsKey(expectedPid))
            {
                await eventSignal.WaitAsync(startCts.Token);
            }

            Assert.True(startedPids.ContainsKey(expectedPid));

            notepad.Kill();
            notepad.WaitForExit(3000);

            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!stoppedPids.ContainsKey(expectedPid))
            {
                await eventSignal.WaitAsync(stopCts.Token);
            }

            Assert.True(stoppedPids.ContainsKey(expectedPid));
        }
        finally
        {
            if (!notepad.HasExited)
            {
                notepad.Kill();
                notepad.WaitForExit(3000);
            }
        }
    }
}
