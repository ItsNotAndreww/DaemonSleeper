namespace DaemonSleeper.Core.State;

public enum ProfileState
{
    Sleeping,
    Awake,
    Cooldown,
    SyncDeferred,
    SyncDeferredTimeout,
    LoopBroken
}

public enum ProfileAction
{
    None,
    WakeServices,
    BeginIoGuard,
    CancelIoGuard,
    ExecuteSleep,
    EnterLoopBroken
}

public readonly record struct StateTransitionResult(
    ProfileState PreviousState,
    ProfileState NewState,
    ProfileAction Action);

public sealed class ProfileStateMachine
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultRespawnGrace = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultLoopBreakerWindow = TimeSpan.FromMinutes(10);
    public const int DefaultMaxRespawnsInWindow = 3;

    private readonly Lock _gate = new();
    private readonly HashSet<uint> _activeTriggerPids = [];
    private readonly Queue<DateTimeOffset> _respawnTimestamps = [];
    private readonly bool _hasIoGuardedProcesses;
    private readonly int _maxRespawnsInWindow;
    private ProfileState _state;
    private DateTimeOffset? _cooldownEndsAt;
    private bool _isRespawnGrace;
    private ulong _ramSavedBytes;

    public ProfileStateMachine(
        string profileId,
        TimeSpan? cooldownDuration = null,
        bool hasIoGuardedProcesses = false,
        ProfileState initialState = ProfileState.Sleeping,
        TimeSpan? loopBreakerWindow = null,
        int maxRespawnsInWindow = DefaultMaxRespawnsInWindow,
        TimeSpan? respawnGraceDuration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        if (cooldownDuration.HasValue && cooldownDuration.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldownDuration));
        }

        if (respawnGraceDuration.HasValue && respawnGraceDuration.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(respawnGraceDuration));
        }

        if (loopBreakerWindow.HasValue && loopBreakerWindow.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(loopBreakerWindow));
        }

        if (maxRespawnsInWindow < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRespawnsInWindow));
        }

        ProfileId = profileId;
        CooldownDuration = cooldownDuration ?? DefaultCooldown;
        RespawnGraceDuration = respawnGraceDuration ??
            (CooldownDuration < DefaultRespawnGrace ? CooldownDuration : DefaultRespawnGrace);
        LoopBreakerWindow = loopBreakerWindow ?? DefaultLoopBreakerWindow;
        _hasIoGuardedProcesses = hasIoGuardedProcesses;
        _maxRespawnsInWindow = maxRespawnsInWindow;
        _state = initialState;
    }

    public string ProfileId { get; }
    public TimeSpan CooldownDuration { get; }
    public TimeSpan RespawnGraceDuration { get; }
    public TimeSpan LoopBreakerWindow { get; }

    public ProfileState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public int ActiveTriggerCount
    {
        get
        {
            lock (_gate)
            {
                return _activeTriggerPids.Count;
            }
        }
    }

    public DateTimeOffset? CooldownEndsAt
    {
        get
        {
            lock (_gate)
            {
                return _cooldownEndsAt;
            }
        }
    }

    public ulong RamSavedBytes
    {
        get
        {
            lock (_gate)
            {
                return _state == ProfileState.Sleeping ? _ramSavedBytes : 0;
            }
        }
    }

    public void RecordSleepPassFreedBytes(ulong freedBytes)
    {
        lock (_gate)
        {
            _ramSavedBytes = _state == ProfileState.Sleeping ? freedBytes : 0;
        }
    }

    public void ClearRamSavedBytes()
    {
        lock (_gate)
        {
            _ramSavedBytes = 0;
        }
    }

    public StateTransitionResult BeginCooldownIfIdle(DateTimeOffset now)
    {
        lock (_gate)
        {
            ProfileState previous = _state;
            if (_state == ProfileState.Sleeping && _activeTriggerPids.Count == 0)
            {
                _ramSavedBytes = 0;
                _isRespawnGrace = false;
                _cooldownEndsAt = now + CooldownDuration;
                _state = ProfileState.Cooldown;
                return new StateTransitionResult(previous, _state, ProfileAction.None);
            }

            return new StateTransitionResult(previous, _state, ProfileAction.None);
        }
    }

    public StateTransitionResult OnTriggerStarted(uint pid, DateTimeOffset now)
    {
        lock (_gate)
        {
            bool becameActive = _activeTriggerPids.Count == 0;
            _activeTriggerPids.Add(pid);
            ProfileState previous = _state;
            _ramSavedBytes = 0;
            _cooldownEndsAt = null;
            _isRespawnGrace = false;

            switch (_state)
            {
                case ProfileState.Sleeping:
                case ProfileState.Cooldown:
                case ProfileState.SyncDeferred:
                case ProfileState.SyncDeferredTimeout:
                    _state = ProfileState.Awake;
                    return new StateTransitionResult(
                        previous,
                        _state,
                        becameActive ? ProfileAction.WakeServices : ProfileAction.None);

                case ProfileState.Awake:
                case ProfileState.LoopBroken:
                    return new StateTransitionResult(
                        previous,
                        _state,
                        becameActive ? ProfileAction.WakeServices : ProfileAction.None);

                default:
                    return new StateTransitionResult(previous, _state, ProfileAction.None);
            }
        }
    }

    public StateTransitionResult OnTriggerStopped(uint pid, DateTimeOffset now)
    {
        lock (_gate)
        {
            ProfileState previous = _state;
            if (!_activeTriggerPids.Remove(pid))
            {
                return new StateTransitionResult(previous, _state, ProfileAction.None);
            }

            if (_activeTriggerPids.Count == 0 && _state == ProfileState.Awake)
            {
                _ramSavedBytes = 0;
                _isRespawnGrace = false;
                _cooldownEndsAt = now + CooldownDuration;
                _state = ProfileState.Cooldown;
                return new StateTransitionResult(previous, _state, ProfileAction.None);
            }

            return new StateTransitionResult(previous, _state, ProfileAction.None);
        }
    }

    public StateTransitionResult OnTick(DateTimeOffset now)
    {
        lock (_gate)
        {
            ProfileState previous = _state;
            if (_state != ProfileState.Cooldown || _cooldownEndsAt is not { } endsAt || now < endsAt)
            {
                return new StateTransitionResult(previous, _state, ProfileAction.None);
            }

            bool wasRespawnGrace = _isRespawnGrace;
            _isRespawnGrace = false;
            _cooldownEndsAt = null;
            _ramSavedBytes = 0;

            if (wasRespawnGrace)
            {
                while (_respawnTimestamps.Count > 0 && (now - _respawnTimestamps.Peek()) > LoopBreakerWindow)
                {
                    _respawnTimestamps.Dequeue();
                }

                _respawnTimestamps.Enqueue(now);
                if (_respawnTimestamps.Count >= _maxRespawnsInWindow)
                {
                    _state = ProfileState.LoopBroken;
                    return new StateTransitionResult(previous, _state, ProfileAction.EnterLoopBroken);
                }
            }

            if (_hasIoGuardedProcesses)
            {
                _state = ProfileState.SyncDeferred;
                return new StateTransitionResult(previous, _state, ProfileAction.BeginIoGuard);
            }

            _state = ProfileState.Sleeping;
            return new StateTransitionResult(previous, _state, ProfileAction.ExecuteSleep);
        }
    }

    public StateTransitionResult OnIoGuardPassed(DateTimeOffset now)
    {
        lock (_gate)
        {
            ProfileState previous = _state;
            if (_state != ProfileState.SyncDeferred)
            {
                return new StateTransitionResult(previous, _state, ProfileAction.None);
            }

            _ramSavedBytes = 0;
            _state = ProfileState.Sleeping;
            return new StateTransitionResult(previous, _state, ProfileAction.ExecuteSleep);
        }
    }

    public StateTransitionResult OnIoGuardTimedOut(DateTimeOffset now)
    {
        lock (_gate)
        {
            ProfileState previous = _state;
            if (_state != ProfileState.SyncDeferred)
            {
                return new StateTransitionResult(previous, _state, ProfileAction.None);
            }

            _ramSavedBytes = 0;
            _state = ProfileState.SyncDeferredTimeout;
            return new StateTransitionResult(previous, _state, ProfileAction.None);
        }
    }

    public StateTransitionResult OnManagedProcessRespawned(DateTimeOffset now)
    {
        lock (_gate)
        {
            ProfileState previous = _state;
            if (_state != ProfileState.Sleeping)
            {
                return new StateTransitionResult(previous, _state, ProfileAction.None);
            }

            _ramSavedBytes = 0;
            _isRespawnGrace = true;
            _cooldownEndsAt = now + RespawnGraceDuration;
            _state = ProfileState.Cooldown;
            return new StateTransitionResult(previous, _state, ProfileAction.None);
        }
    }

    public void Reset(ProfileState state = ProfileState.Sleeping)
    {
        lock (_gate)
        {
            _activeTriggerPids.Clear();
            _respawnTimestamps.Clear();
            _cooldownEndsAt = null;
            _isRespawnGrace = false;
            _ramSavedBytes = 0;
            _state = state;
        }
    }

    public ProfileState ReinitializeFromSnapshot(
        IEnumerable<uint> activeTriggerPids,
        bool hasActiveBackgroundDaemons,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(activeTriggerPids);

        lock (_gate)
        {
            _activeTriggerPids.Clear();
            _respawnTimestamps.Clear();
            _cooldownEndsAt = null;
            _isRespawnGrace = false;
            _ramSavedBytes = 0;

            foreach (uint pid in activeTriggerPids)
            {
                _activeTriggerPids.Add(pid);
            }

            if (_activeTriggerPids.Count > 0)
            {
                _state = ProfileState.Awake;
            }
            else if (hasActiveBackgroundDaemons)
            {
                _cooldownEndsAt = now + CooldownDuration;
                _state = ProfileState.Cooldown;
            }
            else
            {
                _state = ProfileState.Sleeping;
            }

            return _state;
        }
    }

    public void ForceAwake()
    {
        lock (_gate)
        {
            _cooldownEndsAt = null;
            _isRespawnGrace = false;
            _respawnTimestamps.Clear();
            _ramSavedBytes = 0;
            _state = ProfileState.Awake;
        }
    }

    public void ForceSyncDeferred()
    {
        lock (_gate)
        {
            _cooldownEndsAt = null;
            _isRespawnGrace = false;
            _ramSavedBytes = 0;
            _state = ProfileState.SyncDeferred;
        }
    }

    public bool TryForceSyncDeferred()
    {
        lock (_gate)
        {
            if (_activeTriggerPids.Count > 0)
            {
                return false;
            }

            _cooldownEndsAt = null;
            _isRespawnGrace = false;
            _respawnTimestamps.Clear();
            _ramSavedBytes = 0;
            _state = ProfileState.SyncDeferred;
            return true;
        }
    }

    public void ForceSleeping()
    {
        lock (_gate)
        {
            _cooldownEndsAt = null;
            _isRespawnGrace = false;
            _ramSavedBytes = 0;
            _state = ProfileState.Sleeping;
        }
    }

    public bool TryForceSleeping()
    {
        lock (_gate)
        {
            if (_activeTriggerPids.Count > 0)
            {
                return false;
            }

            _cooldownEndsAt = null;
            _isRespawnGrace = false;
            _respawnTimestamps.Clear();
            _ramSavedBytes = 0;
            _state = ProfileState.Sleeping;
            return true;
        }
    }
}
