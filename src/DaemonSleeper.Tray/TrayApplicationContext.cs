using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Tray.Ipc;

namespace DaemonSleeper.Tray;

internal sealed partial class TrayApplicationContext : ApplicationContext
{
    private const int ClosedPollIntervalMs = 3000;
    private const int OpenPollIntervalMs = 2000;

    private readonly IpcPipeClient _client = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dictionary<string, string> _lastSeenStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Icon _iconOnline;
    private readonly Icon _iconOffline;
    private readonly Icon _iconAttention;
    private readonly ContextMenuStrip _menu;
    private readonly Font _boldMenuFont;
    private readonly NotifyIcon _notifyIcon;
    private readonly System.Windows.Forms.Timer _pollTimer;

    private StatusForm? _statusForm;
    private ServiceStatusSnapshot? _lastSnapshot;
    private bool _serviceOnline;
    private string _lastFeedback = "Connecting to DaemonSleeper service...";
    private bool _hasCustomFeedback;
    private long _resultSequence;
    private long _appliedSequence;
    private bool _pollInFlight;
    private bool _actionInFlight;
    private bool _disposed;

    public TrayApplicationContext()
    {
        _iconOnline = CreateStatusIcon(Color.FromArgb(16, 185, 129));     // Emerald
        _iconOffline = CreateStatusIcon(Color.FromArgb(100, 116, 139));   // Slate
        _iconAttention = CreateStatusIcon(Color.FromArgb(245, 158, 11));  // Amber

        _menu = new ContextMenuStrip();
        _boldMenuFont = new Font(_menu.Font, FontStyle.Bold);
        _menu.Opening += (_, _) => RebuildMenu();

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconOffline,
            Text = ClampTooltip("DaemonSleeper — Connecting..."),
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.MouseClick += OnTrayMouseClick;

        RebuildMenu();

        _pollTimer = new System.Windows.Forms.Timer { Interval = ClosedPollIntervalMs };
        _pollTimer.Tick += (_, _) => RunUiAsync(() => PollStatusAsync(userInitiated: false));
        _pollTimer.Start();

        RunUiAsync(() => PollStatusAsync(userInitiated: false));
    }

    internal static string ClampTooltip(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "DaemonSleeper";
        }

        return text.Length <= 63 ? text : string.Concat(text.AsSpan(0, 60), "...");
    }

    internal static string FormatMegabytes(ulong bytes) =>
        $"{bytes / (1024.0 * 1024.0):F1} MB";

    internal static string FormatProfileState(ProfileStatusDto profile) =>
        profile.Enabled &&
        profile.State.Equals("Cooldown", StringComparison.OrdinalIgnoreCase) &&
        profile.CooldownRemainingSeconds > 0
            ? $"Cooldown ({profile.CooldownRemainingSeconds}s)"
            : profile.State;

    private void OnTrayMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            OpenOrFocusStatusForm();
        }
    }

    private void OpenOrFocusStatusForm()
    {
        if (_disposed)
        {
            return;
        }

        if (_statusForm is null || _statusForm.IsDisposed)
        {
            _statusForm = new StatusForm(
                onRefresh: () => RunUiAsync(() => PollStatusAsync(userInitiated: true)),
                onSetEnabled: (id, enabled) => RunUiAsync(() => ExecuteProfileToggleAsync(id, enabled)),
                onWake: id => RunUiAsync(() => ExecuteManualWakeAsync(id)),
                onSleep: id => RunUiAsync(() => ExecuteManualSleepAsync(id)),
                onRestoreAll: () => RunUiAsync(() => ExecuteRestoreAllWithConfirmationAsync(_statusForm)));

            _statusForm.FormClosed += (_, _) =>
            {
                _statusForm = null;
                if (!_disposed)
                {
                    _pollTimer.Interval = ClosedPollIntervalMs;
                }
            };

            _statusForm.UpdateView(_serviceOnline, _lastSnapshot, _lastFeedback, _actionInFlight);
            _pollTimer.Interval = OpenPollIntervalMs;
            _statusForm.Show();
            RunUiAsync(() => PollStatusAsync(userInitiated: false));
            return;
        }

        if (_statusForm.WindowState == FormWindowState.Minimized)
        {
            _statusForm.WindowState = FormWindowState.Normal;
        }

        _statusForm.Show();
        _statusForm.BringToFront();
        _statusForm.Activate();
    }

    private async void RunUiAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _lastFeedback = $"Unexpected tray error: {ex.Message}";
                _hasCustomFeedback = true;
                UpdateStatusFormOnly();
            }
        }
    }

    private async Task PollStatusAsync(bool userInitiated = false)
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
        UpdateStatusFormOnly();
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
                UpdateStatusFormOnly();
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
        UpdateStatusFormOnly();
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
                UpdateStatusFormOnly();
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
        UpdateStatusFormOnly();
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
                UpdateStatusFormOnly();
            }
        }
    }

    private async Task ExecuteRestoreAllWithConfirmationAsync(IWin32Window? owner)
    {
        if (_disposed || _actionInFlight)
        {
            return;
        }

        _actionInFlight = true;
        UpdateStatusFormOnly();
        try
        {
            IWin32Window? safeOwner = owner is Control control && control.IsDisposed ? null : owner;
            DialogResult confirm = MessageBox.Show(
                safeOwner,
                "Pause all DaemonSleeper profiles and restore all managed Windows services back to their original baseline startup modes?",
                "DaemonSleeper — 1-Click Restore All",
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
            UpdateStatusFormOnly();

            IpcClientResult result = await _client.RestoreAllAsync(_lifetimeCts.Token).ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            if (!result.ServiceOnline || result.Response is null)
            {
                string err = result.TransportError ?? "Service offline.";
                ApplyClientResult(result, seq, feedbackOnSuccess: null, isBackgroundPoll: false);
                _notifyIcon.ShowBalloonTip(
                    5000,
                    "DaemonSleeper — Restore Failed",
                    err,
                    ToolTipIcon.Error);
                return;
            }

            string summary = result.Response.RestoreResult?.Summary
                ?? result.Response.Error
                ?? (result.Response.Ok ? "Restore completed." : "Restore failed.");

            ApplyClientResult(result, seq, feedbackOnSuccess: summary, isBackgroundPoll: false);

            _notifyIcon.ShowBalloonTip(
                5000,
                result.Response.Ok
                    ? "DaemonSleeper — Restore Complete"
                    : "DaemonSleeper — Restore Completed with Errors",
                summary,
                result.Response.Ok ? ToolTipIcon.Info : ToolTipIcon.Error);
        }
        finally
        {
            _actionInFlight = false;
            if (!_disposed)
            {
                UpdateStatusFormOnly();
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
            UpdateTrayVisuals();
            UpdateStatusFormOnly();
            return;
        }

        _serviceOnline = true;
        if (result.Response.Status is not null)
        {
            _lastSnapshot = result.Response.Status;
            CheckActionableStateTransitions(_lastSnapshot);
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
                ? "Connected (Dry-Run mode — no live service/process changes)."
                : "Connected to DaemonSleeper service.";
            _hasCustomFeedback = false;
        }

        UpdateTrayVisuals();
        UpdateStatusFormOnly();
    }

    private void CheckActionableStateTransitions(ServiceStatusSnapshot snapshot)
    {
        foreach (ProfileStatusDto profile in snapshot.Profiles)
        {
            _lastSeenStates.TryGetValue(profile.Id, out string? previousState);
            _lastSeenStates[profile.Id] = profile.State;

            if (string.Equals(previousState, profile.State, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (profile.State.Equals("SyncDeferredTimeout", StringComparison.OrdinalIgnoreCase))
            {
                _notifyIcon.ShowBalloonTip(
                    5000,
                    "DaemonSleeper — Sync Active",
                    $"{profile.DisplayName} stayed busy syncing for 10 minutes; sleep was skipped safely.",
                    ToolTipIcon.Warning);
            }
            else if (profile.State.Equals("LoopBroken", StringComparison.OrdinalIgnoreCase))
            {
                _notifyIcon.ShowBalloonTip(
                    6000,
                    "DaemonSleeper — Loop Breaker",
                    $"{profile.DisplayName} respawned repeatedly; auto-sleep was paused.",
                    ToolTipIcon.Error);
            }
        }
    }

    private void UpdateTrayVisuals()
    {
        if (!_serviceOnline || _lastSnapshot is null)
        {
            _notifyIcon.Icon = _iconOffline;
            _notifyIcon.Text = ClampTooltip("DaemonSleeper: Service Offline");
        }
        else
        {
            bool anyAttention = _lastSnapshot.Profiles.Any(p =>
                p.State.Equals("SyncDeferredTimeout", StringComparison.OrdinalIgnoreCase) ||
                p.State.Equals("LoopBroken", StringComparison.OrdinalIgnoreCase));

            _notifyIcon.Icon = anyAttention ? _iconAttention : _iconOnline;

            string modeSuffix = _lastSnapshot.DryRun ? " (Dry-Run)" : string.Empty;
            string tooltip = $"DaemonSleeper: Online{modeSuffix} — {FormatMegabytes(_lastSnapshot.TotalSessionFreedBytes)} freed";
            _notifyIcon.Text = ClampTooltip(tooltip);
        }
    }

    private void UpdateStatusFormOnly()
    {
        if (_statusForm is not null && !_statusForm.IsDisposed)
        {
            _statusForm.UpdateView(_serviceOnline, _lastSnapshot, _lastFeedback, _actionInFlight);
        }
    }

    private void RebuildMenu()
    {
        _menu.SuspendLayout();
        try
        {
            while (_menu.Items.Count > 0)
            {
                ToolStripItem item = _menu.Items[0];
                _menu.Items.RemoveAt(0);
                item.Dispose();
            }

            string headerText = !_serviceOnline || _lastSnapshot is null
                ? "DaemonSleeper: Service Offline"
                : $"DaemonSleeper: Online{(_lastSnapshot.DryRun ? " (Dry-Run)" : string.Empty)} — {FormatMegabytes(_lastSnapshot.TotalSessionFreedBytes)} freed";

            var headerItem = new ToolStripMenuItem(headerText) { Enabled = false };
            _menu.Items.Add(headerItem);
            _menu.Items.Add(new ToolStripSeparator());

            IReadOnlyList<ProfileStatusDto> profiles = _lastSnapshot?.Profiles ?? [];
            if (_serviceOnline && profiles.Count > 0)
            {
                List<ProfileStatusDto> installedProfiles = [.. profiles.Where(p => p.IsInstalled)];
                List<ProfileStatusDto> uninstalledProfiles = [.. profiles.Where(p => !p.IsInstalled)];
                IReadOnlyList<ProfileStatusDto> primaryProfiles = installedProfiles.Count > 0 ? installedProfiles : profiles;

                foreach (ProfileStatusDto profile in primaryProfiles)
                {
                    _menu.Items.Add(CreateProfileToggleMenuItem(profile));
                }

                if (installedProfiles.Count > 0 && uninstalledProfiles.Count > 0)
                {
                    var uninstalledMenu = new ToolStripMenuItem($"Not Installed ({uninstalledProfiles.Count})")
                    {
                        Enabled = !_actionInFlight
                    };
                    foreach (ProfileStatusDto profile in uninstalledProfiles)
                    {
                        uninstalledMenu.DropDownItems.Add(CreateProfileToggleMenuItem(profile));
                    }

                    _menu.Items.Add(uninstalledMenu);
                }

                var manualMenu = new ToolStripMenuItem("Sleep / Wake") { Enabled = !_actionInFlight };
                foreach (ProfileStatusDto profile in primaryProfiles)
                {
                    string id = profile.Id;
                    var wakeItem = new ToolStripMenuItem($"Wake {profile.DisplayName}")
                    {
                        Enabled = profile.Enabled && !_actionInFlight
                    };
                    wakeItem.Click += (_, _) => RunUiAsync(() => ExecuteManualWakeAsync(id));

                    var sleepItem = new ToolStripMenuItem($"Sleep {profile.DisplayName}")
                    {
                        Enabled = profile.Enabled && profile.ActiveTriggerCount == 0 && !_actionInFlight
                    };
                    sleepItem.Click += (_, _) => RunUiAsync(() => ExecuteManualSleepAsync(id));

                    manualMenu.DropDownItems.Add(wakeItem);
                    manualMenu.DropDownItems.Add(sleepItem);
                }

                _menu.Items.Add(manualMenu);
            }
            else
            {
                var emptyItem = new ToolStripMenuItem(_serviceOnline ? "(No profiles loaded)" : "(Start DaemonSleeper service)")
                {
                    Enabled = false
                };
                _menu.Items.Add(emptyItem);
            }

            _menu.Items.Add(new ToolStripSeparator());

            var openItem = new ToolStripMenuItem("Open Status")
            {
                Font = _boldMenuFont
            };
            openItem.Click += (_, _) => OpenOrFocusStatusForm();
            _menu.Items.Add(openItem);

            var restoreItem = new ToolStripMenuItem("1-Click Restore All...")
            {
                Enabled = _serviceOnline && !_actionInFlight
            };
            restoreItem.Click += (_, _) => RunUiAsync(() => ExecuteRestoreAllWithConfirmationAsync(owner: null));
            _menu.Items.Add(restoreItem);

            _menu.Items.Add(new ToolStripSeparator());

            var exitItem = new ToolStripMenuItem("Exit Tray");
            exitItem.Click += (_, _) => ExitThread();
            _menu.Items.Add(exitItem);
        }
        finally
        {
            _menu.ResumeLayout();
        }
    }

    private ToolStripMenuItem CreateProfileToggleMenuItem(ProfileStatusDto profile)
    {
        string id = profile.Id;
        bool nextEnabled = !profile.Enabled;
        var toggleItem = new ToolStripMenuItem($"{profile.DisplayName} [{FormatProfileState(profile)}]")
        {
            Checked = profile.Enabled,
            Enabled = !_actionInFlight
        };
        toggleItem.Click += (_, _) => RunUiAsync(() => ExecuteProfileToggleAsync(id, nextEnabled));
        return toggleItem;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _pollTimer.Stop();
            _pollTimer.Dispose();

            _lifetimeCts.Cancel();
            _lifetimeCts.Dispose();

            if (_statusForm is not null && !_statusForm.IsDisposed)
            {
                _statusForm.Close();
                _statusForm.Dispose();
                _statusForm = null;
            }

            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _boldMenuFont.Dispose();
            _iconOnline.Dispose();
            _iconOffline.Dispose();
            _iconAttention.Dispose();
        }

        base.Dispose(disposing);
    }

    private static Icon CreateStatusIcon(Color fillColor)
    {
        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var borderBrush = new SolidBrush(Color.FromArgb(30, 41, 59));
            using var fillBrush = new SolidBrush(fillColor);
            using var moonBrush = new SolidBrush(Color.White);

            g.FillEllipse(borderBrush, 1, 1, 30, 30);
            g.FillEllipse(fillBrush, 4, 4, 24, 24);
            // Subtle crescent emblem to signify sleeper utility
            g.FillEllipse(moonBrush, 10, 9, 12, 12);
            g.FillEllipse(fillBrush, 14, 8, 10, 10);
        }

        nint hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint hIcon);
}
