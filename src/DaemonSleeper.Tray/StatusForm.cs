using DaemonSleeper.Core.Ipc;

namespace DaemonSleeper.Tray;

internal sealed class StatusForm : Form
{
    private readonly Action _onRefresh;
    private readonly Action<string, bool> _onSetEnabled;
    private readonly Action<string> _onWake;
    private readonly Action<string> _onSleep;
    private readonly Action _onRestoreAll;

    private readonly Label _statusLabel;
    private readonly Label _freedLabel;
    private readonly Button _refreshButton;
    private readonly ListView _profileList;
    private readonly Button _toggleButton;
    private readonly Button _wakeButton;
    private readonly Button _sleepButton;
    private readonly Button _restoreAllButton;
    private readonly Label _feedbackLabel;
    private readonly Font _baseFont;
    private readonly Font _headerFont;
    private readonly Font _boldButtonFont;

    private bool _serviceOnline;
    private bool _busy;
    private bool _fontsDisposed;
    private ServiceStatusSnapshot? _snapshot;

    public StatusForm(
        Action onRefresh,
        Action<string, bool> onSetEnabled,
        Action<string> onWake,
        Action<string> onSleep,
        Action onRestoreAll)
    {
        _onRefresh = onRefresh;
        _onSetEnabled = onSetEnabled;
        _onWake = onWake;
        _onSleep = onSleep;
        _onRestoreAll = onRestoreAll;

        Text = "DaemonSleeper — Status";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(740, 380);
        MinimumSize = new Size(660, 320);
        _baseFont = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        _headerFont = new Font("Segoe UI", 10.5f, FontStyle.Bold);
        _boldButtonFont = new Font(_baseFont, FontStyle.Bold);
        Font = _baseFont;
        Padding = new Padding(12);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1. Header bar
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _statusLabel = new Label
        {
            Text = "Service Offline",
            AutoSize = true,
            Font = _headerFont,
            Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Bottom,
            TextAlign = ContentAlignment.MiddleLeft
        };

        _freedLabel = new Label
        {
            Text = "Session Freed: 0.0 MB",
            AutoSize = true,
            Anchor = AnchorStyles.Right | AnchorStyles.Top | AnchorStyles.Bottom,
            TextAlign = ContentAlignment.MiddleRight,
            Margin = new Padding(8, 0, 12, 0)
        };

        _refreshButton = new Button
        {
            Text = "Refresh",
            AutoSize = true,
            Padding = new Padding(10, 3, 10, 3),
            Anchor = AnchorStyles.Right
        };
        _refreshButton.Click += (_, _) => _onRefresh();

        header.Controls.Add(_statusLabel, 0, 0);
        header.Controls.Add(_freedLabel, 1, 0);
        header.Controls.Add(_refreshButton, 2, 0);
        root.Controls.Add(header, 0, 0);

        // 2. Profile ListView
        _profileList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            MultiSelect = false,
            HideSelection = false,
            Margin = new Padding(0, 0, 0, 10)
        };
        _profileList.Columns.Add("Profile", 190);
        _profileList.Columns.Add("State", 160);
        _profileList.Columns.Add("Triggers", 85, HorizontalAlignment.Right);
        _profileList.Columns.Add("Last Freed", 110, HorizontalAlignment.Right);
        _profileList.Columns.Add("Session Freed", 120, HorizontalAlignment.Right);
        _profileList.SelectedIndexChanged += (_, _) => UpdateActionButtons();
        root.Controls.Add(_profileList, 0, 1);

        // 3. Action bar
        var actions = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var leftButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = false,
            Margin = Padding.Empty
        };

        _toggleButton = new Button
        {
            Text = "Disable",
            AutoSize = true,
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 8, 0)
        };
        _toggleButton.Click += (_, _) =>
        {
            if (GetSelectedProfile() is { } p)
            {
                _onSetEnabled(p.Id, !p.Enabled);
            }
        };

        _wakeButton = new Button
        {
            Text = "Wake Now",
            AutoSize = true,
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 8, 0)
        };
        _wakeButton.Click += (_, _) =>
        {
            if (GetSelectedProfile() is { } p)
            {
                _onWake(p.Id);
            }
        };

        _sleepButton = new Button
        {
            Text = "Sleep Now",
            AutoSize = true,
            Padding = new Padding(10, 4, 10, 4),
            Margin = Padding.Empty
        };
        _sleepButton.Click += (_, _) =>
        {
            if (GetSelectedProfile() is { } p)
            {
                _onSleep(p.Id);
            }
        };

        leftButtons.Controls.Add(_toggleButton);
        leftButtons.Controls.Add(_wakeButton);
        leftButtons.Controls.Add(_sleepButton);

        _restoreAllButton = new Button
        {
            Text = "1-Click Restore All",
            AutoSize = true,
            Font = _boldButtonFont,
            Padding = new Padding(12, 4, 12, 4),
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty
        };
        _restoreAllButton.Click += (_, _) => _onRestoreAll();

        actions.Controls.Add(leftButtons, 0, 0);
        actions.Controls.Add(_restoreAllButton, 1, 0);
        root.Controls.Add(actions, 0, 2);

        // 4. Inline non-modal feedback strip
        _feedbackLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Text = "Connecting..."
        };
        root.Controls.Add(_feedbackLabel, 0, 3);

        Controls.Add(root);
        UpdateActionButtons();
    }

    public void UpdateView(
        bool serviceOnline,
        ServiceStatusSnapshot? snapshot,
        string feedback,
        bool busy)
    {
        _serviceOnline = serviceOnline;
        _snapshot = snapshot;
        _busy = busy;

        if (!serviceOnline || snapshot is null)
        {
            _statusLabel.Text = "Service Offline";
            _statusLabel.ForeColor = Color.FromArgb(100, 116, 139);
            _freedLabel.Text = "Session Freed: 0.0 MB";
        }
        else
        {
            _statusLabel.Text = snapshot.DryRun
                ? "Service Online (Dry-Run)"
                : "Service Online";
            _statusLabel.ForeColor = snapshot.DryRun
                ? Color.FromArgb(180, 83, 9)
                : Color.FromArgb(5, 150, 105);
            _freedLabel.Text = $"Session Freed: {TrayApplicationContext.FormatMegabytes(snapshot.TotalSessionFreedBytes)}";
        }

        _feedbackLabel.Text = feedback;
        RefreshListItems(snapshot?.Profiles ?? []);
        UpdateActionButtons();
    }

    private void RefreshListItems(IReadOnlyList<ProfileStatusDto> profiles)
    {
        string? selectedId = GetSelectedProfile()?.Id;

        _profileList.BeginUpdate();
        try
        {
            _profileList.Items.Clear();

            foreach (ProfileStatusDto p in profiles)
            {
                var item = new ListViewItem(p.DisplayName)
                {
                    Tag = p
                };
                item.SubItems.Add(TrayApplicationContext.FormatProfileState(p));
                item.SubItems.Add(p.ActiveTriggerCount.ToString());
                item.SubItems.Add(TrayApplicationContext.FormatMegabytes(p.LastFreedBytes));
                item.SubItems.Add(TrayApplicationContext.FormatMegabytes(p.SessionFreedBytes));

                if (p.State.Equals("LoopBroken", StringComparison.OrdinalIgnoreCase))
                {
                    item.ForeColor = Color.Firebrick;
                }
                else if (p.State.Equals("SyncDeferredTimeout", StringComparison.OrdinalIgnoreCase))
                {
                    item.ForeColor = Color.DarkGoldenrod;
                }
                else if (!p.Enabled)
                {
                    item.ForeColor = SystemColors.GrayText;
                }

                _profileList.Items.Add(item);

                if (selectedId is not null && p.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase))
                {
                    item.Selected = true;
                }
            }

            if (_profileList.SelectedItems.Count == 0 && _profileList.Items.Count > 0)
            {
                _profileList.Items[0].Selected = true;
            }
        }
        finally
        {
            _profileList.EndUpdate();
        }
    }

    private ProfileStatusDto? GetSelectedProfile()
    {
        if (_profileList.SelectedItems.Count == 0)
        {
            return null;
        }

        return _profileList.SelectedItems[0].Tag as ProfileStatusDto;
    }

    private void UpdateActionButtons()
    {
        ProfileStatusDto? selected = GetSelectedProfile();
        bool hasSelected = _serviceOnline && selected is not null && !_busy;

        _refreshButton.Enabled = !_busy;
        _restoreAllButton.Enabled = _serviceOnline && !_busy;

        if (!hasSelected || selected is null)
        {
            _toggleButton.Text = "Disable";
            _toggleButton.Enabled = false;
            _wakeButton.Enabled = false;
            _sleepButton.Enabled = false;
            return;
        }

        _toggleButton.Text = selected.Enabled ? "Disable" : "Enable";
        _toggleButton.Enabled = true;
        _wakeButton.Enabled = selected.Enabled;
        _sleepButton.Enabled = selected.Enabled && selected.ActiveTriggerCount == 0;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing && !_fontsDisposed)
        {
            _fontsDisposed = true;
            _boldButtonFont.Dispose();
            _headerFont.Dispose();
            _baseFont.Dispose();
        }
    }
}
