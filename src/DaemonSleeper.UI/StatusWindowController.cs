using DaemonSleeper.Core.Ipc;

namespace DaemonSleeper.UI;

internal sealed class StatusWindowController : IDisposable
{
    private const int PollIntervalMs = 2000;

    private readonly IpcPipeClient _client = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly System.Windows.Forms.Timer _pollTimer;

    private ServiceStatusSnapshot? _lastSnapshot;
    private bool _serviceOnline;
    private string _lastFeedback = "Connecting to DaemonSleeper service...";
    private bool _hasCustomFeedback;
    private long _resultSequence;
    private long _appliedSequence;
    private bool _pollInFlight;
    private bool _actionInFlight;
    private bool _disposed;

    public StatusForm Form { get; }

    public StatusWindowController(uint activateWindowMessage)
    {
        Form = new StatusForm(
            onRefresh: () => RunUiAsync(() => PollStatusAsync(userInitiated: true)),
            onSetEnabled: (id, enabled) => RunUiAsync(() => ExecuteProfileToggleAsync(id, enabled)),
            onWake: id => RunUiAsync(() => ExecuteManualWakeAsync(id)),
            onSleep: id => RunUiAsync(() => ExecuteManualSleepAsync(id)),
            onRestoreAll: () => RunUiAsync(ExecuteRestoreAllWithConfirmationAsync),
            activateWindowMessage: activateWindowMessage);

        Form.UpdateView(_serviceOnline, _lastSnapshot, _lastFeedback, _actionInFlight);

        _pollTimer = new System.Windows.Forms.Timer { Interval = PollIntervalMs };
        _pollTimer.Tick += (_, _) => RunUiAsync(() => PollStatusAsync(userInitiated: false));

        Form.Shown += (_, _) =>
        {
            if (!_disposed)
            {
                _pollTimer.Start();
                RunUiAsync(() => PollStatusAsync(userInitiated: false));
            }
        };
    }

    private async void RunUiAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (!_disposed && !Form.IsDisposed)
            {
                _lastFeedback = $"Unexpected UI error: {ex.Message}";
                _hasCustomFeedback = true;
                UpdateView();
            }
        }
    }

    private async Task PollStatusAsync(bool userInitiated)
    {
        if (_disposed || _pollInFlight || _actionInFlight)
        {
            return;
        }

        _pollInFlight = true;
        long seq = ++_resultSequence;
        try
        {
            IpcClientResult result = await _client.GetStatusAsync(_lifetimeCts.Token).ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            ApplyClientResult(result, seq, feedbackOnSuccess: null, isBackgroundPoll: !userInitiated);
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    private async Task ExecuteProfileToggleAsync(string profileId, bool enabled)
    {
        if (_disposed || _actionInFlight)
        {
            return;
        }

        _actionInFlight = true;
        long seq = ++_resultSequence;
        UpdateView();
        try
        {
            IpcClientResult result = await _client
                .SetProfileEnabledAsync(profileId, enabled, _lifetimeCts.Token)
                .ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            ApplyClientResult(
                result,
                seq,
                feedbackOnSuccess: enabled
                    ? $"Enabled profile '{profileId}'."
                    : $"Disabled profile '{profileId}'.",
                isBackgroundPoll: false);
        }
        finally
        {
            _actionInFlight = false;
            if (!_disposed)
            {
                UpdateView();
            }
        }
    }

    private async Task ExecuteManualWakeAsync(string profileId)
    {
        if (_disposed || _actionInFlight)
        {
            return;
        }

        _actionInFlight = true;
        long seq = ++_resultSequence;
        _lastFeedback = $"Waking '{profileId}'...";
        _hasCustomFeedback = true;
        UpdateView();
        try
        {
            IpcClientResult result = await _client
                .WakeProfileAsync(profileId, _lifetimeCts.Token)
                .ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            ApplyClientResult(result, seq, feedbackOnSuccess: $"Woke profile '{profileId}'.", isBackgroundPoll: false);
        }
        finally
        {
            _actionInFlight = false;
            if (!_disposed)
            {
                UpdateView();
            }
        }
    }

    private async Task ExecuteManualSleepAsync(string profileId)
    {
        if (_disposed || _actionInFlight)
        {
            return;
        }

        _actionInFlight = true;
        long seq = ++_resultSequence;
        _lastFeedback = $"Requesting sleep for '{profileId}'...";
        _hasCustomFeedback = true;
        UpdateView();
        try
        {
            IpcClientResult result = await _client
                .SleepProfileAsync(profileId, _lifetimeCts.Token)
                .ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            ApplyClientResult(result, seq, feedbackOnSuccess: $"Sleep requested for '{profileId}'.", isBackgroundPoll: false);
        }
        finally
        {
            _actionInFlight = false;
            if (!_disposed)
            {
                UpdateView();
            }
        }
    }

    private async Task ExecuteRestoreAllWithConfirmationAsync()
    {
        if (_disposed || _actionInFlight || Form.IsDisposed)
        {
            return;
        }

        _actionInFlight = true;
        UpdateView();
        try
        {
            DialogResult confirm = MessageBox.Show(
                Form,
                "Pause all DaemonSleeper profiles and restore all managed Windows services back to their original baseline startup modes?",
                "DaemonSleeper - 1-Click Restore All",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (_disposed || confirm != DialogResult.Yes)
            {
                return;
            }

            long seq = ++_resultSequence;
            _lastFeedback = "Restoring baseline service configuration...";
            _hasCustomFeedback = true;
            UpdateView();

            IpcClientResult result = await _client.RestoreAllAsync(_lifetimeCts.Token).ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            if (!result.ServiceOnline || result.Response is null)
            {
                ApplyClientResult(result, seq, feedbackOnSuccess: null, isBackgroundPoll: false);
                return;
            }

            string summary = result.Response.RestoreResult?.Summary
                ?? result.Response.Error
                ?? (result.Response.Ok ? "Restore completed." : "Restore failed.");

            ApplyClientResult(result, seq, feedbackOnSuccess: summary, isBackgroundPoll: false);
        }
        finally
        {
            _actionInFlight = false;
            if (!_disposed)
            {
                UpdateView();
            }
        }
    }

    private void ApplyClientResult(
        IpcClientResult result,
        long sequence,
        string? feedbackOnSuccess,
        bool isBackgroundPoll)
    {
        if (sequence < _appliedSequence)
        {
            return;
        }

        _appliedSequence = sequence;
        bool wasOnline = _serviceOnline;

        if (!result.ServiceOnline || result.Response is null)
        {
            _serviceOnline = false;
            _lastSnapshot = null;
            _lastFeedback = result.TransportError ?? "Service offline.";
            _hasCustomFeedback = false;
            UpdateView();
            return;
        }

        _serviceOnline = true;
        if (result.Response.Status is not null)
        {
            _lastSnapshot = result.Response.Status;
        }

        if (!result.Response.Ok)
        {
            _lastFeedback = result.Response.Error ?? "Command failed.";
            _hasCustomFeedback = true;
        }
        else if (feedbackOnSuccess is not null)
        {
            _lastFeedback = feedbackOnSuccess;
            _hasCustomFeedback = true;
        }
        else if (_lastSnapshot is not null && (!isBackgroundPoll || !wasOnline || !_hasCustomFeedback))
        {
            _lastFeedback = _lastSnapshot.DryRun
                ? "Connected (Dry-Run mode: no live service or process changes)."
                : "Connected to DaemonSleeper service.";
            _hasCustomFeedback = false;
        }

        UpdateView();
    }

    private void UpdateView()
    {
        if (!_disposed && !Form.IsDisposed)
        {
            Form.UpdateView(_serviceOnline, _lastSnapshot, _lastFeedback, _actionInFlight);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pollTimer.Stop();
        _pollTimer.Dispose();
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        if (!Form.IsDisposed)
        {
            Form.Dispose();
        }
    }
}
