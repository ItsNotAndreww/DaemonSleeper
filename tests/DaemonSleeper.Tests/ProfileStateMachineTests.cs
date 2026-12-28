using DaemonSleeper.Core.State;

namespace DaemonSleeper.Tests;

public sealed class ProfileStateMachineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WakeFromSleeping_TransitionsToAwakeWithWakeAction()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);

        StateTransitionResult tr = sm.OnTriggerStarted(1001, T0);

        Assert.Equal(ProfileState.Sleeping, tr.PreviousState);
        Assert.Equal(ProfileState.Awake, tr.NewState);
        Assert.Equal(ProfileAction.WakeServices, tr.Action);
        Assert.Equal(1, sm.ActiveTriggerCount);
    }

    [Fact]
    public void MultipleTriggers_OnlyEnterCooldownWhenLastTriggerStops()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        sm.OnTriggerStarted(1001, T0);
        sm.OnTriggerStarted(1002, T0.AddSeconds(5));

        StateTransitionResult firstStop = sm.OnTriggerStopped(1001, T0.AddSeconds(10));
        Assert.Equal(ProfileState.Awake, firstStop.NewState);
        Assert.Equal(1, sm.ActiveTriggerCount);

        StateTransitionResult secondStop = sm.OnTriggerStopped(1002, T0.AddSeconds(20));
        Assert.Equal(ProfileState.Cooldown, secondStop.NewState);
        Assert.Equal(ProfileAction.None, secondStop.Action);
        Assert.Equal(T0.AddSeconds(80), sm.CooldownEndsAt);
    }

    [Fact]
    public void TriggerReopenDuringCooldown_CancelsCooldownWithoutReWakingServices()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        sm.OnTriggerStarted(1001, T0);
        sm.OnTriggerStopped(1001, T0.AddSeconds(10));
        Assert.Equal(ProfileState.Cooldown, sm.State);

        StateTransitionResult reopen = sm.OnTriggerStarted(1003, T0.AddSeconds(40));
        Assert.Equal(ProfileState.Cooldown, reopen.PreviousState);
        Assert.Equal(ProfileState.Awake, reopen.NewState);
        Assert.Equal(ProfileAction.None, reopen.Action);
        Assert.Null(sm.CooldownEndsAt);

        // Passing original cooldown expiry must not trigger sleep.
        StateTransitionResult tick = sm.OnTick(T0.AddSeconds(100));
        Assert.Equal(ProfileState.Awake, tick.NewState);
        Assert.Equal(ProfileAction.None, tick.Action);
    }

    [Fact]
    public void CooldownExpiry_WithIoGuardedProcess_EntersSyncDeferredThenSleepsOnPass()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        sm.OnTriggerStarted(1001, T0);
        sm.OnTriggerStopped(1001, T0.AddSeconds(10));

        // 59s elapsed -> still Cooldown
        Assert.Equal(ProfileState.Cooldown, sm.OnTick(T0.AddSeconds(69)).NewState);

        // 60s elapsed -> SyncDeferred + BeginIoGuard
        StateTransitionResult expired = sm.OnTick(T0.AddSeconds(70));
        Assert.Equal(ProfileState.SyncDeferred, expired.NewState);
        Assert.Equal(ProfileAction.BeginIoGuard, expired.Action);

        // IoGuard passes -> Sleeping + ExecuteSleep
        StateTransitionResult passed = sm.OnIoGuardPassed(T0.AddSeconds(85));
        Assert.Equal(ProfileState.Sleeping, passed.NewState);
        Assert.Equal(ProfileAction.ExecuteSleep, passed.Action);
    }

    [Fact]
    public void TriggerReopenDuringSyncDeferred_CancelsIoGuardAndIgnoresStaleIoPass()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        sm.OnTriggerStarted(1001, T0);
        sm.OnTriggerStopped(1001, T0.AddSeconds(10));
        sm.OnTick(T0.AddSeconds(70));
        Assert.Equal(ProfileState.SyncDeferred, sm.State);

        StateTransitionResult reopen = sm.OnTriggerStarted(2002, T0.AddSeconds(75));
        Assert.Equal(ProfileState.Awake, reopen.NewState);
        Assert.Equal(ProfileAction.CancelIoGuard, reopen.Action);

        // Stale IoGuard completion arriving late must be ignored.
        StateTransitionResult stale = sm.OnIoGuardPassed(T0.AddSeconds(76));
        Assert.Equal(ProfileState.Awake, stale.NewState);
        Assert.Equal(ProfileAction.None, stale.Action);
    }

    [Fact]
    public void SyncDeferredTimeout_TransitionsWithoutSleepAndCanWakeAgain()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        sm.OnTriggerStarted(1001, T0);
        sm.OnTriggerStopped(1001, T0.AddSeconds(10));
        sm.OnTick(T0.AddSeconds(70));

        StateTransitionResult timeout = sm.OnIoGuardTimedOut(T0.AddMinutes(11));
        Assert.Equal(ProfileState.SyncDeferred, timeout.PreviousState);
        Assert.Equal(ProfileState.SyncDeferredTimeout, timeout.NewState);
        Assert.Equal(ProfileAction.None, timeout.Action);

        // Reopening app from SyncDeferredTimeout wakes cleanly.
        StateTransitionResult wake = sm.OnTriggerStarted(3003, T0.AddMinutes(12));
        Assert.Equal(ProfileState.Awake, wake.NewState);
        Assert.Equal(ProfileAction.WakeServices, wake.Action);
    }

    [Fact]
    public void RespawnsOutsideSleeping_AreIgnoredAndNeverTripLoopBreaker()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);

        // Awake: ignore 10 managed launches
        sm.OnTriggerStarted(1001, T0);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(ProfileState.Awake, sm.OnManagedProcessRespawned(T0.AddSeconds(i + 1)).NewState);
        }

        // Cooldown: ignore 10 managed launches
        sm.OnTriggerStopped(1001, T0.AddSeconds(20));
        Assert.Equal(ProfileState.Cooldown, sm.State);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(ProfileState.Cooldown, sm.OnManagedProcessRespawned(T0.AddSeconds(21 + i)).NewState);
        }

        // SyncDeferred: ignore 10 managed launches
        sm.OnTick(T0.AddSeconds(80));
        Assert.Equal(ProfileState.SyncDeferred, sm.State);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(ProfileState.SyncDeferred, sm.OnManagedProcessRespawned(T0.AddSeconds(81 + i)).NewState);
        }

        Assert.Equal(ProfileState.SyncDeferred, sm.State);
    }

    [Fact]
    public void LoopBreaker_Respawns1To3ReEnterCooldown_4thWithin10MinutesEntersLoopBroken()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        Assert.Equal(TimeSpan.FromMinutes(10), sm.LoopBreakerWindow);

        DateTimeOffset now = T0;

        // Realistic 75s sleep/respawn cycles (#1, #2, #3 all within 10-minute window):
        // Each respawn in Sleeping transitions to Cooldown -> SyncDeferred -> Sleeping.
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            StateTransitionResult respawn = sm.OnManagedProcessRespawned(now);
            Assert.Equal(ProfileState.Sleeping, respawn.PreviousState);
            Assert.Equal(ProfileState.Cooldown, respawn.NewState);
            Assert.Equal(ProfileAction.None, respawn.Action);

            now = now.AddSeconds(60);
            StateTransitionResult tick = sm.OnTick(now);
            Assert.Equal(ProfileState.SyncDeferred, tick.NewState);
            Assert.Equal(ProfileAction.BeginIoGuard, tick.Action);

            now = now.AddSeconds(15);
            StateTransitionResult slept = sm.OnIoGuardPassed(now);
            Assert.Equal(ProfileState.Sleeping, slept.NewState);
            Assert.Equal(ProfileAction.ExecuteSleep, slept.Action);

            now = now.AddSeconds(10);
        }

        // Total elapsed so far: ~255 seconds (4m15s) < 10 minutes.
        // 4th respawn in Sleeping within 10 minutes trips LoopBroken.
        StateTransitionResult tripped = sm.OnManagedProcessRespawned(now);
        Assert.Equal(ProfileState.Sleeping, tripped.PreviousState);
        Assert.Equal(ProfileState.LoopBroken, tripped.NewState);
        Assert.Equal(ProfileAction.EnterLoopBroken, tripped.Action);

        // Once LoopBroken, subsequent ticks/events do not schedule sleep.
        Assert.Equal(ProfileState.LoopBroken, sm.OnTick(now.AddMinutes(5)).NewState);
        Assert.Equal(ProfileState.LoopBroken, sm.OnManagedProcessRespawned(now.AddMinutes(6)).NewState);
    }

    [Fact]
    public void LoopBreaker_RespawnsSpreadBeyond10Minutes_DoNotTripLoopBroken()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: false);
        DateTimeOffset now = T0;

        // 4 respawns spaced 4 minutes apart -> window from #1 to #4 is 12 minutes (> 10 minutes)
        for (int i = 0; i < 4; i++)
        {
            StateTransitionResult respawn = sm.OnManagedProcessRespawned(now);
            Assert.Equal(ProfileState.Cooldown, respawn.NewState);
            Assert.Equal(ProfileAction.None, respawn.Action);

            // Cooldown expires -> Sleeping
            StateTransitionResult slept = sm.OnTick(now.AddSeconds(60));
            Assert.Equal(ProfileState.Sleeping, slept.NewState);
            Assert.Equal(ProfileAction.ExecuteSleep, slept.Action);

            now = now.AddMinutes(4);
        }

        Assert.Equal(ProfileState.Sleeping, sm.State);
    }

    [Fact]
    public void ReinitializeFromSnapshot_WithActiveTrigger_EntersAwakeAndBlocksSleepUntilTriggerStops()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true, initialState: ProfileState.Sleeping);

        // Simulate profile being re-enabled while Photoshop.exe (PID 4242) is already running.
        ProfileState state = sm.ReinitializeFromSnapshot(
            activeTriggerPids: [4242u],
            hasActiveBackgroundDaemons: true,
            now: T0);

        Assert.Equal(ProfileState.Awake, state);
        Assert.Equal(1, sm.ActiveTriggerCount);
        Assert.Null(sm.CooldownEndsAt);

        // Passing ticks while trigger stays open must never start cooldown or sleep.
        Assert.Equal(ProfileState.Awake, sm.OnTick(T0.AddMinutes(5)).NewState);

        // When that trigger later exits, cooldown begins normally.
        StateTransitionResult stopped = sm.OnTriggerStopped(4242u, T0.AddMinutes(6));
        Assert.Equal(ProfileState.Cooldown, stopped.NewState);
        Assert.Equal(0, sm.ActiveTriggerCount);
    }

    [Fact]
    public void ReinitializeFromSnapshot_WithNoTriggerAndActiveDaemons_EntersCooldown_ElseSleeping()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true, initialState: ProfileState.LoopBroken);

        ProfileState withDaemons = sm.ReinitializeFromSnapshot(
            activeTriggerPids: [],
            hasActiveBackgroundDaemons: true,
            now: T0);
        Assert.Equal(ProfileState.Cooldown, withDaemons);
        Assert.Equal(T0.AddSeconds(60), sm.CooldownEndsAt);

        ProfileState idle = sm.ReinitializeFromSnapshot(
            activeTriggerPids: [],
            hasActiveBackgroundDaemons: false,
            now: T0.AddSeconds(5));
        Assert.Equal(ProfileState.Sleeping, idle);
        Assert.Null(sm.CooldownEndsAt);
    }

    [Fact]
    public void ForceSyncDeferred_PassesToSleep_OrCancelsOnTriggerStart()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true, initialState: ProfileState.Awake);

        sm.ForceSyncDeferred();
        Assert.Equal(ProfileState.SyncDeferred, sm.State);

        StateTransitionResult passed = sm.OnIoGuardPassed(T0.AddSeconds(15));
        Assert.Equal(ProfileState.Sleeping, passed.NewState);
        Assert.Equal(ProfileAction.ExecuteSleep, passed.Action);

        sm.ForceSyncDeferred();
        StateTransitionResult cancelled = sm.OnTriggerStarted(777u, T0.AddSeconds(20));
        Assert.Equal(ProfileState.Awake, cancelled.NewState);
        Assert.Equal(ProfileAction.CancelIoGuard, cancelled.Action);
    }

    [Fact]
    public void TryForceSleepTransitions_RefuseWhenActiveTriggerExists()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true, initialState: ProfileState.Sleeping);
        sm.OnTriggerStarted(4242u, T0);
        Assert.Equal(ProfileState.Awake, sm.State);

        Assert.False(sm.TryForceSyncDeferred());
        Assert.False(sm.TryForceSleeping());
        Assert.Equal(ProfileState.Awake, sm.State);

        sm.OnTriggerStopped(4242u, T0.AddSeconds(5));
        Assert.Equal(ProfileState.Cooldown, sm.State);

        Assert.True(sm.TryForceSyncDeferred());
        Assert.Equal(ProfileState.SyncDeferred, sm.State);

        Assert.True(sm.TryForceSleeping());
        Assert.Equal(ProfileState.Sleeping, sm.State);
    }

    [Fact]
    public void RamSavedBytes_ReplacesPerSleepPass_NeverAccumulatesAcrossRespawnCycles_AndResetsOnCooldownOrLoopBroken()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: false);
        DateTimeOffset now = T0;

        // Initial sleep pass records 120 MB
        sm.RecordSleepPassFreedBytes(120UL * 1024 * 1024);
        Assert.Equal(120UL * 1024 * 1024, sm.RamSavedBytes);

        // Respawn #1 -> leaves Sleeping for Cooldown -> RamSavedBytes MUST reset immediately to 0
        StateTransitionResult r1 = sm.OnManagedProcessRespawned(now);
        Assert.Equal(ProfileState.Cooldown, r1.NewState);
        Assert.Equal(0UL, sm.RamSavedBytes);

        // Cooldown expires -> Sleeping; pass #2 frees 45 MB (MUST replace, never accumulate to 165 MB)
        now = now.AddSeconds(60);
        Assert.Equal(ProfileAction.ExecuteSleep, sm.OnTick(now).Action);
        Assert.Equal(0UL, sm.RamSavedBytes);
        sm.RecordSleepPassFreedBytes(45UL * 1024 * 1024);
        Assert.Equal(45UL * 1024 * 1024, sm.RamSavedBytes);

        // Respawn #2 and #3 cycles -> always reset on Cooldown and replace on sleep
        for (int i = 0; i < 2; i++)
        {
            now = now.AddSeconds(10);
            Assert.Equal(ProfileState.Cooldown, sm.OnManagedProcessRespawned(now).NewState);
            Assert.Equal(0UL, sm.RamSavedBytes);

            now = now.AddSeconds(60);
            Assert.Equal(ProfileAction.ExecuteSleep, sm.OnTick(now).Action);
            sm.RecordSleepPassFreedBytes(30UL * 1024 * 1024);
            Assert.Equal(30UL * 1024 * 1024, sm.RamSavedBytes);
        }

        // Respawn #4 within 10 minutes -> LoopBroken -> RamSavedBytes MUST reset immediately to 0
        now = now.AddSeconds(10);
        StateTransitionResult tripped = sm.OnManagedProcessRespawned(now);
        Assert.Equal(ProfileState.LoopBroken, tripped.NewState);
        Assert.Equal(0UL, sm.RamSavedBytes);

        // Recording freed bytes while not Sleeping must stay 0
        sm.RecordSleepPassFreedBytes(99UL * 1024 * 1024);
        Assert.Equal(0UL, sm.RamSavedBytes);
    }

    [Fact]
    public void RamSavedBytes_ResetsImmediatelyToZero_OnTriggerWake_ManualWake_SyncDeferredTimeout_AndReset()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        const ulong sampleBytes = 100UL * 1024 * 1024;

        // 1. Trigger starts (Sleeping -> Awake)
        sm.RecordSleepPassFreedBytes(sampleBytes);
        Assert.Equal(sampleBytes, sm.RamSavedBytes);
        Assert.Equal(ProfileState.Awake, sm.OnTriggerStarted(1001, T0).NewState);
        Assert.Equal(0UL, sm.RamSavedBytes);
        sm.RecordSleepPassFreedBytes(sampleBytes);
        Assert.Equal(0UL, sm.RamSavedBytes);

        // 2. Manual Wake (ForceAwake)
        sm.Reset(ProfileState.Sleeping);
        sm.RecordSleepPassFreedBytes(sampleBytes);
        Assert.Equal(sampleBytes, sm.RamSavedBytes);
        sm.ForceAwake();
        Assert.Equal(0UL, sm.RamSavedBytes);

        // 3. BeginCooldownIfIdle (Sleeping -> Cooldown)
        sm.Reset(ProfileState.Sleeping);
        sm.RecordSleepPassFreedBytes(sampleBytes);
        sm.BeginCooldownIfIdle(T0);
        Assert.Equal(ProfileState.Cooldown, sm.State);
        Assert.Equal(0UL, sm.RamSavedBytes);

        // 4. SyncDeferred -> SyncDeferredTimeout
        sm.Reset(ProfileState.Sleeping);
        sm.RecordSleepPassFreedBytes(sampleBytes);
        Assert.True(sm.TryForceSyncDeferred());
        Assert.Equal(0UL, sm.RamSavedBytes);
        Assert.Equal(ProfileState.SyncDeferredTimeout, sm.OnIoGuardTimedOut(T0.AddMinutes(10)).NewState);
        Assert.Equal(0UL, sm.RamSavedBytes);

        // 5. Reset (used on Disable and RestoreAll)
        sm.Reset(ProfileState.Sleeping);
        sm.RecordSleepPassFreedBytes(sampleBytes);
        Assert.Equal(sampleBytes, sm.RamSavedBytes);
        sm.Reset(ProfileState.Sleeping);
        Assert.Equal(0UL, sm.RamSavedBytes);

        // 6. ReinitializeFromSnapshot
        sm.RecordSleepPassFreedBytes(sampleBytes);
        sm.ReinitializeFromSnapshot([], hasActiveBackgroundDaemons: false, T0);
        Assert.Equal(0UL, sm.RamSavedBytes);
    }
}
