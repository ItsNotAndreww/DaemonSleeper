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
    public void TriggerReopenDuringCooldown_CancelsCooldownAndWakesServices()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        sm.OnTriggerStarted(1001, T0);
        sm.OnTriggerStopped(1001, T0.AddSeconds(10));
        Assert.Equal(ProfileState.Cooldown, sm.State);

        StateTransitionResult reopen = sm.OnTriggerStarted(1003, T0.AddSeconds(40));
        Assert.Equal(ProfileState.Cooldown, reopen.PreviousState);
        Assert.Equal(ProfileState.Awake, reopen.NewState);
        Assert.Equal(ProfileAction.WakeServices, reopen.Action);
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
        Assert.Equal(ProfileAction.WakeServices, reopen.Action);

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
    public void RespawnWhileSleeping_Enters15SecondGraceCooldown_NotImmediateSleep_AndMultipleRespawnsDoNotResetTimer()
    {
        var sm = new ProfileStateMachine("ea-app", cooldownDuration: TimeSpan.FromSeconds(60), hasIoGuardedProcesses: false);

        StateTransitionResult r1 = sm.OnManagedProcessRespawned(T0);
        Assert.Equal(ProfileState.Sleeping, r1.PreviousState);
        Assert.Equal(ProfileState.Cooldown, r1.NewState);
        Assert.Equal(ProfileAction.None, r1.Action);
        Assert.Equal(T0.AddSeconds(15), sm.CooldownEndsAt);

        // Multiple managed-process starts during active grace must NOT extend timer or double-count strikes.
        StateTransitionResult r2 = sm.OnManagedProcessRespawned(T0.AddSeconds(5));
        Assert.Equal(ProfileState.Cooldown, r2.NewState);
        Assert.Equal(ProfileAction.None, r2.Action);
        Assert.Equal(T0.AddSeconds(15), sm.CooldownEndsAt);

        StateTransitionResult r3 = sm.OnManagedProcessRespawned(T0.AddSeconds(10));
        Assert.Equal(ProfileState.Cooldown, r3.NewState);
        Assert.Equal(ProfileAction.None, r3.Action);
        Assert.Equal(T0.AddSeconds(15), sm.CooldownEndsAt);

        // At T0 + 14s, still in grace window.
        Assert.Equal(ProfileState.Cooldown, sm.OnTick(T0.AddSeconds(14)).NewState);

        // At T0 + 15s, expires with only 1 strike (not 3) -> executes re-sleep, NOT LoopBroken.
        StateTransitionResult expired = sm.OnTick(T0.AddSeconds(15));
        Assert.Equal(ProfileState.Cooldown, expired.PreviousState);
        Assert.Equal(ProfileState.Sleeping, expired.NewState);
        Assert.Equal(ProfileAction.ExecuteSleep, expired.Action);

        // Shorter profile cooldown (< 15s) caps grace duration to Math.Min(cooldownSeconds, 15).
        var shortSm = new ProfileStateMachine("short", cooldownDuration: TimeSpan.FromSeconds(10), hasIoGuardedProcesses: false);
        StateTransitionResult shortRespawn = shortSm.OnManagedProcessRespawned(T0);
        Assert.Equal(ProfileState.Cooldown, shortRespawn.NewState);
        Assert.Equal(ProfileAction.None, shortRespawn.Action);
        Assert.Equal(T0.AddSeconds(10), shortSm.CooldownEndsAt);
    }

    [Fact]
    public void RespawnWhileSleeping_UsesCustom45SecondRespawnGrace_AndZeroStrikesWhenTriggerOpensWithin45Seconds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ProfileStateMachine(
                "bad-grace",
                cooldownDuration: TimeSpan.FromSeconds(45),
                respawnGraceDuration: TimeSpan.FromSeconds(-1)));

        var sm = new ProfileStateMachine(
            "overwolf",
            cooldownDuration: TimeSpan.FromSeconds(45),
            hasIoGuardedProcesses: false,
            respawnGraceDuration: TimeSpan.FromSeconds(45));

        Assert.Equal(TimeSpan.FromSeconds(45), sm.RespawnGraceDuration);
        Assert.Equal(TimeSpan.FromMinutes(10), sm.LoopBreakerWindow);

        // 1. Respawn while Sleeping -> enters 45s grace: must NOT sleep at 16s or 44s; wakes with 0 strikes if trigger opens at 30s.
        DateTimeOffset now = T0;
        for (uint i = 1; i <= 3; i++)
        {
            StateTransitionResult respawn = sm.OnManagedProcessRespawned(now);
            Assert.Equal(ProfileState.Sleeping, respawn.PreviousState);
            Assert.Equal(ProfileState.Cooldown, respawn.NewState);
            Assert.Equal(ProfileAction.None, respawn.Action);
            Assert.Equal(now.AddSeconds(45), sm.CooldownEndsAt);

            // Must NOT sleep at 16s (past the 15s default grace).
            StateTransitionResult at16 = sm.OnTick(now.AddSeconds(16));
            Assert.Equal(ProfileState.Cooldown, at16.NewState);
            Assert.Equal(ProfileAction.None, at16.Action);

            // Trigger opens at 30s (within 45s grace) -> cancels grace, wakes services, records 0 strikes.
            now = now.AddSeconds(30);
            StateTransitionResult wake = sm.OnTriggerStarted(9000 + i, now);
            Assert.Equal(ProfileState.Cooldown, wake.PreviousState);
            Assert.Equal(ProfileState.Awake, wake.NewState);
            Assert.Equal(ProfileAction.WakeServices, wake.Action);
            Assert.Null(sm.CooldownEndsAt);

            now = now.AddSeconds(5);
            Assert.Equal(ProfileState.Cooldown, sm.OnTriggerStopped(9000 + i, now).NewState);
            Assert.Equal(now.AddSeconds(45), sm.CooldownEndsAt);

            // Normal 45s close-to-tray cooldown: still Cooldown at 44s, sleeps at 45s.
            Assert.Equal(ProfileState.Cooldown, sm.OnTick(now.AddSeconds(44)).NewState);
            now = now.AddSeconds(45);
            StateTransitionResult slept = sm.OnTick(now);
            Assert.Equal(ProfileState.Sleeping, slept.NewState);
            Assert.Equal(ProfileAction.ExecuteSleep, slept.Action);
            now = now.AddSeconds(5);
        }

        // 2. No trigger appears during 45s grace -> does NOT sleep at 16s or 44s, sleeps at 45s.
        //    0 strikes were accumulated above, so 2 expired 45s cycles re-sleep cleanly and the 3rd (3x45s = 135s < 600s) trips LoopBroken.
        for (int strike = 1; strike <= 2; strike++)
        {
            Assert.Equal(ProfileState.Cooldown, sm.OnManagedProcessRespawned(now).NewState);
            Assert.Equal(now.AddSeconds(45), sm.CooldownEndsAt);
            Assert.Equal(ProfileState.Cooldown, sm.OnTick(now.AddSeconds(16)).NewState);
            Assert.Equal(ProfileState.Cooldown, sm.OnTick(now.AddSeconds(44)).NewState);

            now = now.AddSeconds(45);
            StateTransitionResult resleep = sm.OnTick(now);
            Assert.Equal(ProfileState.Sleeping, resleep.NewState);
            Assert.Equal(ProfileAction.ExecuteSleep, resleep.Action);
            now = now.AddSeconds(5);
        }

        Assert.Equal(ProfileState.Cooldown, sm.OnManagedProcessRespawned(now).NewState);
        Assert.Equal(ProfileState.Cooldown, sm.OnTick(now.AddSeconds(16)).NewState);
        Assert.Equal(ProfileState.Cooldown, sm.OnTick(now.AddSeconds(44)).NewState);

        now = now.AddSeconds(45);
        StateTransitionResult loopBroken = sm.OnTick(now);
        Assert.Equal(ProfileState.LoopBroken, loopBroken.NewState);
        Assert.Equal(ProfileAction.EnterLoopBroken, loopBroken.Action);
    }

    [Fact]
    public void TriggerStartDuringRespawnGrace_CancelsGraceWakesServicesAndRecordsZeroStrikes()
    {
        var sm = new ProfileStateMachine("curseforge-overwolf", cooldownDuration: TimeSpan.FromSeconds(15), hasIoGuardedProcesses: false);
        DateTimeOffset now = T0;

        // Launch 5 times where helper starts before trigger during the 15s grace window.
        // None of these should record loop-breaker strikes.
        for (uint i = 1; i <= 5; i++)
        {
            StateTransitionResult respawn = sm.OnManagedProcessRespawned(now);
            Assert.Equal(ProfileState.Cooldown, respawn.NewState);
            Assert.Equal(ProfileAction.None, respawn.Action);
            Assert.Equal(now.AddSeconds(15), sm.CooldownEndsAt);

            now = now.AddSeconds(3);
            StateTransitionResult trigger = sm.OnTriggerStarted(5000 + i, now);
            Assert.Equal(ProfileState.Cooldown, trigger.PreviousState);
            Assert.Equal(ProfileState.Awake, trigger.NewState);
            Assert.Equal(ProfileAction.WakeServices, trigger.Action);
            Assert.Null(sm.CooldownEndsAt);

            now = now.AddSeconds(5);
            Assert.Equal(ProfileState.Cooldown, sm.OnTriggerStopped(5000 + i, now).NewState);

            now = now.AddSeconds(15);
            StateTransitionResult slept = sm.OnTick(now);
            Assert.Equal(ProfileState.Sleeping, slept.NewState);
            Assert.Equal(ProfileAction.ExecuteSleep, slept.Action);

            now = now.AddSeconds(5);
        }

        // Still zero strikes: 2 expired grace cycles must re-sleep cleanly, and only the 3rd triggers LoopBroken.
        for (int strike = 1; strike <= 2; strike++)
        {
            Assert.Equal(ProfileState.Cooldown, sm.OnManagedProcessRespawned(now).NewState);
            now = now.AddSeconds(15);
            StateTransitionResult resleep = sm.OnTick(now);
            Assert.Equal(ProfileState.Sleeping, resleep.NewState);
            Assert.Equal(ProfileAction.ExecuteSleep, resleep.Action);
            now = now.AddSeconds(5);
        }

        Assert.Equal(ProfileState.Cooldown, sm.OnManagedProcessRespawned(now).NewState);
        now = now.AddSeconds(15);
        StateTransitionResult loopBroken = sm.OnTick(now);
        Assert.Equal(ProfileState.LoopBroken, loopBroken.NewState);
        Assert.Equal(ProfileAction.EnterLoopBroken, loopBroken.Action);
    }

    [Fact]
    public void RespawnGraceExpiry_WithIoGuardedProcesses_RespectsIoGuardBeforeSleeping()
    {
        var sm = new ProfileStateMachine("adobe-cc", cooldownDuration: TimeSpan.FromSeconds(60), hasIoGuardedProcesses: true);

        StateTransitionResult respawn = sm.OnManagedProcessRespawned(T0);
        Assert.Equal(ProfileState.Cooldown, respawn.NewState);
        Assert.Equal(ProfileAction.None, respawn.Action);
        Assert.Equal(T0.AddSeconds(15), sm.CooldownEndsAt);

        StateTransitionResult expired = sm.OnTick(T0.AddSeconds(15));
        Assert.Equal(ProfileState.SyncDeferred, expired.NewState);
        Assert.Equal(ProfileAction.BeginIoGuard, expired.Action);

        StateTransitionResult passed = sm.OnIoGuardPassed(T0.AddSeconds(25));
        Assert.Equal(ProfileState.Sleeping, passed.NewState);
        Assert.Equal(ProfileAction.ExecuteSleep, passed.Action);
    }

    [Fact]
    public void LoopBreaker_ThreeExpiredRespawnCyclesWithin10Minutes_TriggersLoopBroken()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: true);
        Assert.Equal(TimeSpan.FromMinutes(10), sm.LoopBreakerWindow);

        DateTimeOffset now = T0;

        // Expired respawn grace cycles #1 and #2 record strikes and re-sleep (via IoGuard).
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            StateTransitionResult respawn = sm.OnManagedProcessRespawned(now);
            Assert.Equal(ProfileState.Sleeping, respawn.PreviousState);
            Assert.Equal(ProfileState.Cooldown, respawn.NewState);
            Assert.Equal(ProfileAction.None, respawn.Action);
            Assert.Equal(now.AddSeconds(15), sm.CooldownEndsAt);

            now = now.AddSeconds(15);
            StateTransitionResult tick = sm.OnTick(now);
            Assert.Equal(ProfileState.SyncDeferred, tick.NewState);
            Assert.Equal(ProfileAction.BeginIoGuard, tick.Action);

            now = now.AddSeconds(15);
            StateTransitionResult slept = sm.OnIoGuardPassed(now);
            Assert.Equal(ProfileState.Sleeping, slept.NewState);
            Assert.Equal(ProfileAction.ExecuteSleep, slept.Action);

            now = now.AddSeconds(10);
        }

        // Cycle #3 within 10 minutes: enters 15s grace, then on grace expiry with no trigger trips LoopBroken.
        StateTransitionResult thirdRespawn = sm.OnManagedProcessRespawned(now);
        Assert.Equal(ProfileState.Cooldown, thirdRespawn.NewState);
        Assert.Equal(ProfileAction.None, thirdRespawn.Action);

        now = now.AddSeconds(15);
        StateTransitionResult tripped = sm.OnTick(now);
        Assert.Equal(ProfileState.Cooldown, tripped.PreviousState);
        Assert.Equal(ProfileState.LoopBroken, tripped.NewState);
        Assert.Equal(ProfileAction.EnterLoopBroken, tripped.Action);

        // Once LoopBroken, subsequent ticks/respawns do not schedule sleep.
        Assert.Equal(ProfileState.LoopBroken, sm.OnTick(now.AddMinutes(5)).NewState);
        Assert.Equal(ProfileState.LoopBroken, sm.OnManagedProcessRespawned(now.AddMinutes(6)).NewState);
    }

    [Fact]
    public void LoopBreaker_RespawnsSpreadBeyond10Minutes_DoNotTripLoopBroken()
    {
        var sm = new ProfileStateMachine("adobe-cc", hasIoGuardedProcesses: false);
        DateTimeOffset now = T0;

        // 4 expired respawn cycles spaced 6 minutes apart -> at most 2 strikes in any 10-minute window.
        for (int i = 0; i < 4; i++)
        {
            StateTransitionResult respawn = sm.OnManagedProcessRespawned(now);
            Assert.Equal(ProfileState.Cooldown, respawn.NewState);
            Assert.Equal(ProfileAction.None, respawn.Action);

            // 15s grace expires -> Sleeping
            StateTransitionResult slept = sm.OnTick(now.AddSeconds(15));
            Assert.Equal(ProfileState.Sleeping, slept.NewState);
            Assert.Equal(ProfileAction.ExecuteSleep, slept.Action);

            now = now.AddMinutes(6);
        }

        Assert.Equal(ProfileState.Sleeping, sm.State);
    }

    [Fact]
    public void OnTriggerStarted_ZeroToOne_EmitsWakeServicesFromAllStates_AndNotOnOneToTwo()
    {
        // 1. Sleeping -> Awake + WakeServices
        var fromSleeping = new ProfileStateMachine("ea-app", initialState: ProfileState.Sleeping);
        StateTransitionResult trSleeping = fromSleeping.OnTriggerStarted(101, T0);
        Assert.Equal(ProfileState.Awake, trSleeping.NewState);
        Assert.Equal(ProfileAction.WakeServices, trSleeping.Action);
        Assert.Equal(ProfileAction.None, fromSleeping.OnTriggerStarted(102, T0.AddSeconds(1)).Action);

        // 2. Cooldown -> Awake + WakeServices
        var fromCooldown = new ProfileStateMachine("ea-app", initialState: ProfileState.Sleeping);
        fromCooldown.BeginCooldownIfIdle(T0);
        StateTransitionResult trCooldown = fromCooldown.OnTriggerStarted(201, T0.AddSeconds(5));
        Assert.Equal(ProfileState.Awake, trCooldown.NewState);
        Assert.Equal(ProfileAction.WakeServices, trCooldown.Action);
        Assert.Equal(ProfileAction.None, fromCooldown.OnTriggerStarted(202, T0.AddSeconds(6)).Action);

        // 3. SyncDeferred -> Awake + WakeServices
        var fromSyncDeferred = new ProfileStateMachine("ea-app", hasIoGuardedProcesses: true, initialState: ProfileState.Sleeping);
        fromSyncDeferred.ForceSyncDeferred();
        StateTransitionResult trSyncDeferred = fromSyncDeferred.OnTriggerStarted(301, T0);
        Assert.Equal(ProfileState.Awake, trSyncDeferred.NewState);
        Assert.Equal(ProfileAction.WakeServices, trSyncDeferred.Action);

        // 4. SyncDeferredTimeout -> Awake + WakeServices
        var fromTimeout = new ProfileStateMachine("ea-app", hasIoGuardedProcesses: true, initialState: ProfileState.Sleeping);
        fromTimeout.ForceSyncDeferred();
        fromTimeout.OnIoGuardTimedOut(T0.AddMinutes(10));
        StateTransitionResult trTimeout = fromTimeout.OnTriggerStarted(401, T0.AddMinutes(11));
        Assert.Equal(ProfileState.Awake, trTimeout.NewState);
        Assert.Equal(ProfileAction.WakeServices, trTimeout.Action);

        // 5. LoopBroken (0 -> 1) -> stays LoopBroken (auto-sleep stays paused) + WakeServices; 1 -> 2 returns None
        var fromLoopBroken = new ProfileStateMachine("ea-app", initialState: ProfileState.LoopBroken);
        StateTransitionResult trLoopBroken = fromLoopBroken.OnTriggerStarted(501, T0);
        Assert.Equal(ProfileState.LoopBroken, trLoopBroken.NewState);
        Assert.Equal(ProfileAction.WakeServices, trLoopBroken.Action);
        Assert.Equal(ProfileAction.None, fromLoopBroken.OnTriggerStarted(502, T0.AddSeconds(1)).Action);

        // 6. Awake with 0 prior triggers (e.g. initial Awake or after ForceAwake) -> Awake + WakeServices; 1 -> 2 returns None
        var fromAwake = new ProfileStateMachine("ea-app", initialState: ProfileState.Awake);
        Assert.Equal(0, fromAwake.ActiveTriggerCount);
        StateTransitionResult trAwake = fromAwake.OnTriggerStarted(601, T0);
        Assert.Equal(ProfileState.Awake, trAwake.NewState);
        Assert.Equal(ProfileAction.WakeServices, trAwake.Action);
        Assert.Equal(ProfileAction.None, fromAwake.OnTriggerStarted(602, T0.AddSeconds(1)).Action);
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
        Assert.Equal(ProfileAction.WakeServices, cancelled.Action);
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

        // Respawn #1 -> leaves Sleeping for 15s grace Cooldown -> RamSavedBytes MUST reset immediately to 0
        StateTransitionResult r1 = sm.OnManagedProcessRespawned(now);
        Assert.Equal(ProfileState.Cooldown, r1.NewState);
        Assert.Equal(0UL, sm.RamSavedBytes);

        // Grace expires -> Sleeping; pass #2 frees 45 MB (MUST replace, never accumulate to 165 MB)
        now = now.AddSeconds(15);
        Assert.Equal(ProfileAction.ExecuteSleep, sm.OnTick(now).Action);
        Assert.Equal(0UL, sm.RamSavedBytes);
        sm.RecordSleepPassFreedBytes(45UL * 1024 * 1024);
        Assert.Equal(45UL * 1024 * 1024, sm.RamSavedBytes);

        // Respawn #2 cycle -> resets on Cooldown and replaces on sleep
        now = now.AddSeconds(10);
        Assert.Equal(ProfileState.Cooldown, sm.OnManagedProcessRespawned(now).NewState);
        Assert.Equal(0UL, sm.RamSavedBytes);

        now = now.AddSeconds(15);
        Assert.Equal(ProfileAction.ExecuteSleep, sm.OnTick(now).Action);
        sm.RecordSleepPassFreedBytes(30UL * 1024 * 1024);
        Assert.Equal(30UL * 1024 * 1024, sm.RamSavedBytes);

        // Respawn #3 within 10 minutes -> enters grace (resets RAM), grace expiry trips LoopBroken -> RamSavedBytes stays 0
        now = now.AddSeconds(10);
        Assert.Equal(ProfileState.Cooldown, sm.OnManagedProcessRespawned(now).NewState);
        Assert.Equal(0UL, sm.RamSavedBytes);

        now = now.AddSeconds(15);
        StateTransitionResult tripped = sm.OnTick(now);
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
