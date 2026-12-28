using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using DaemonSleeper.Core.Ipc;

namespace DaemonSleeper.Tray;

internal sealed partial class StatusForm : Form
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    private static readonly Color BgWindow = Color.FromArgb(18, 21, 28);
    private static readonly Color BgSurface = Color.FromArgb(26, 31, 43);
    private static readonly Color BgSurfaceMuted = Color.FromArgb(22, 26, 36);
    private static readonly Color BgSelected = Color.FromArgb(35, 43, 60);
    private static readonly Color BgButton = Color.FromArgb(36, 43, 58);
    private static readonly Color BgButtonHover = Color.FromArgb(48, 57, 77);
    private static readonly Color BgDanger = Color.FromArgb(59, 24, 34);
    private static readonly Color BgDangerHover = Color.FromArgb(78, 30, 43);
    private static readonly Color BorderSubtle = Color.FromArgb(45, 54, 72);
    private static readonly Color BorderSelected = Color.FromArgb(56, 189, 248);
    private static readonly Color BorderDanger = Color.FromArgb(185, 68, 82);

    private static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);
    private static readonly Color TextSecondary = Color.FromArgb(156, 171, 192);
    private static readonly Color TextMuted = Color.FromArgb(108, 122, 144);

    private static readonly Color AccentEmerald = Color.FromArgb(16, 185, 129);
    private static readonly Color AccentSky = Color.FromArgb(56, 189, 248);
    private static readonly Color AccentAmber = Color.FromArgb(245, 158, 11);
    private static readonly Color AccentRed = Color.FromArgb(248, 113, 113);

    private readonly Action _onRefresh;
    private readonly Action<string, bool> _onSetEnabled;
    private readonly Action<string> _onWake;
    private readonly Action<string> _onSleep;
    private readonly Action _onRestoreAll;

    private readonly Font _baseFont;
    private readonly Font _titleFont;
    private readonly Font _statusFont;
    private readonly Font _ramCaptionFont;
    private readonly Font _ramValueFont;
    private readonly Font _sectionFont;
    private readonly Font _appNameFont;
    private readonly Font _warningFont;
    private readonly Font _badgeFont;
    private readonly Font _boldButtonFont;

    private readonly Label _statusLabel;
    private readonly Label _freedValueLabel;
    private readonly Button _refreshButton;
    private readonly Label _detectedSectionLabel;
    private readonly CheckBox _showUninstalledCheckBox;
    private readonly DoubleBufferedPanel _listHost;
    private readonly Button _wakeButton;
    private readonly Button _sleepButton;
    private readonly Button _restoreAllButton;
    private readonly Label _feedbackLabel;

    private readonly Dictionary<string, ProfileRowControl> _rowCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Label _emptyStateLabel;
    private readonly Label _uninstalledDividerLabel;

    private bool _serviceOnline;
    private bool _busy;
    private bool _fontsDisposed;
    private ServiceStatusSnapshot? _snapshot;
    private string? _selectedProfileId;
    private List<string> _lastRenderedKeyOrder = [];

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

        Text = "DaemonSleeper";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(820, 600);
        MinimumSize = new Size(720, 480);
        BackColor = BgWindow;
        ForeColor = TextPrimary;
        DoubleBuffered = true;

        _baseFont = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        _titleFont = new Font("Segoe UI", 12.5f, FontStyle.Bold);
        _statusFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        _ramCaptionFont = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        _ramValueFont = new Font("Segoe UI", 13.5f, FontStyle.Bold);
        _sectionFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        _appNameFont = new Font("Segoe UI", 10f, FontStyle.Bold);
        _warningFont = new Font("Segoe UI", 8.5f, FontStyle.Regular);
        _badgeFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        _boldButtonFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        Font = _baseFont;
        Padding = new Padding(16);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = BgWindow,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1. Header banner: brand + status on left, total RAM saved + Refresh on right
        var headerCard = new BorderedPanel(BgSurface, BorderSubtle)
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(14, 12, 14, 12),
            Margin = new Padding(0, 0, 0, 12)
        };

        var headerGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            AutoSize = true,
            BackColor = BgSurface,
            Margin = Padding.Empty
        };
        headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var brandPanel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            BackColor = BgSurface,
            Margin = Padding.Empty
        };

        var titleLabel = new Label
        {
            Text = "DaemonSleeper",
            Font = _titleFont,
            ForeColor = TextPrimary,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 2)
        };

        _statusLabel = new Label
        {
            Text = "● Service Offline",
            Font = _statusFont,
            ForeColor = TextMuted,
            AutoSize = true,
            Margin = Padding.Empty
        };

        brandPanel.Controls.Add(titleLabel);
        brandPanel.Controls.Add(_statusLabel);

        var ramPanel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            BackColor = BgSurface,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(12, 0, 16, 0)
        };

        var ramCaption = new Label
        {
            Text = "TOTAL RAM SAVED",
            Font = _ramCaptionFont,
            ForeColor = TextMuted,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 1)
        };

        _freedValueLabel = new Label
        {
            Text = TrayApplicationContext.FormatMegabytes(0),
            Font = _ramValueFont,
            ForeColor = AccentEmerald,
            AutoSize = true,
            Margin = Padding.Empty
        };

        ramPanel.Controls.Add(ramCaption);
        ramPanel.Controls.Add(_freedValueLabel);

        _refreshButton = CreateDarkButton("Refresh", isDanger: false);
        _refreshButton.Anchor = AnchorStyles.Right;
        _refreshButton.Margin = new Padding(0, 4, 0, 0);
        _refreshButton.Click += (_, _) => _onRefresh();

        headerGrid.Controls.Add(brandPanel, 0, 0);
        headerGrid.Controls.Add(ramPanel, 1, 0);
        headerGrid.Controls.Add(_refreshButton, 2, 0);
        headerCard.Controls.Add(headerGrid);
        root.Controls.Add(headerCard, 0, 0);

        // 2. Section bar: Detected Apps count + "Show uninstalled profiles" toggle
        var sectionBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            BackColor = BgWindow,
            Margin = new Padding(2, 0, 2, 8)
        };
        sectionBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        sectionBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _detectedSectionLabel = new Label
        {
            Text = "DETECTED APPS (0)",
            Font = _sectionFont,
            ForeColor = TextSecondary,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 3, 0, 0)
        };

        _showUninstalledCheckBox = new CheckBox
        {
            Text = "Show uninstalled profiles (0)",
            Checked = false,
            AutoSize = true,
            Font = _warningFont,
            ForeColor = TextSecondary,
            BackColor = BgWindow,
            FlatStyle = FlatStyle.Standard,
            Anchor = AnchorStyles.Right,
            Cursor = Cursors.Hand,
            Margin = Padding.Empty
        };
        _showUninstalledCheckBox.CheckedChanged += (_, _) =>
        {
            RefreshProfileList();
            UpdateActionButtons();
        };

        sectionBar.Controls.Add(_detectedSectionLabel, 0, 0);
        sectionBar.Controls.Add(_showUninstalledCheckBox, 1, 0);
        root.Controls.Add(sectionBar, 0, 1);

        // 3. Scrollable list host for profile cards
        _listHost = new DoubleBufferedPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = BgWindow,
            Margin = new Padding(0, 0, 0, 12),
            Padding = Padding.Empty
        };
        _listHost.SizeChanged += (_, _) => LayoutVisibleRows();
        root.Controls.Add(_listHost, 0, 2);

        _emptyStateLabel = new Label
        {
            Text = "No supported apps detected on this PC.\nCheck 'Show uninstalled profiles' to inspect or pre-configure all built-in profiles.",
            Font = _baseFont,
            ForeColor = TextMuted,
            BackColor = BgSurfaceMuted,
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(16),
            Visible = false
        };

        _uninstalledDividerLabel = new Label
        {
            Text = "NOT INSTALLED (0)",
            Font = _sectionFont,
            ForeColor = TextMuted,
            BackColor = BgWindow,
            AutoSize = false,
            Height = 24,
            TextAlign = ContentAlignment.BottomLeft,
            Visible = false
        };

        // 4. Bottom action bar
        var actions = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            BackColor = BgWindow,
            Margin = new Padding(0, 0, 0, 8)
        };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var leftButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = false,
            BackColor = BgWindow,
            Margin = Padding.Empty
        };

        _wakeButton = CreateDarkButton("Wake Selected", isDanger: false);
        _wakeButton.Margin = new Padding(0, 0, 8, 0);
        _wakeButton.Click += (_, _) =>
        {
            if (GetSelectedProfile() is { } p)
            {
                _onWake(p.Id);
            }
        };

        _sleepButton = CreateDarkButton("Sleep Selected", isDanger: false);
        _sleepButton.Margin = Padding.Empty;
        _sleepButton.Click += (_, _) =>
        {
            if (GetSelectedProfile() is { } p)
            {
                _onSleep(p.Id);
            }
        };

        leftButtons.Controls.Add(_wakeButton);
        leftButtons.Controls.Add(_sleepButton);

        _restoreAllButton = CreateDarkButton("1-Click Restore All", isDanger: true);
        _restoreAllButton.Font = _boldButtonFont;
        _restoreAllButton.Anchor = AnchorStyles.Right;
        _restoreAllButton.Margin = Padding.Empty;
        _restoreAllButton.Click += (_, _) => _onRestoreAll();

        actions.Controls.Add(leftButtons, 0, 0);
        actions.Controls.Add(_restoreAllButton, 1, 0);
        root.Controls.Add(actions, 0, 3);

        // 5. Inline non-modal feedback strip
        _feedbackLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            Font = _warningFont,
            ForeColor = TextMuted,
            Text = "Connecting to DaemonSleeper service...",
            Margin = new Padding(2, 0, 2, 0)
        };
        root.Controls.Add(_feedbackLabel, 0, 4);

        Controls.Add(root);
        UpdateActionButtons();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool ShowUninstalledProfiles
    {
        get => _showUninstalledCheckBox.Checked;
        set => _showUninstalledCheckBox.Checked = value;
    }

    internal IReadOnlyList<string> GetVisibleProfileIds()
    {
        List<string> ids = [];
        foreach (Control ctrl in _listHost.Controls)
        {
            if (ctrl is ProfileRowControl row)
            {
                ids.Add(row.ProfileId);
            }
        }

        return ids;
    }

    internal (bool WakeEnabled, bool SleepEnabled) GetActionButtonStates() =>
        (_wakeButton.Enabled, _sleepButton.Enabled);

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        LayoutVisibleRows();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int enabled = 1;
        _ = DwmSetWindowAttribute(Handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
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
            _statusLabel.Text = "● Service Offline";
            _statusLabel.ForeColor = TextMuted;
            _freedValueLabel.Text = TrayApplicationContext.FormatMegabytes(0);
            _freedValueLabel.ForeColor = TextMuted;
        }
        else
        {
            _statusLabel.Text = snapshot.DryRun
                ? "● Online (Dry-Run)"
                : "● Service Online";
            _statusLabel.ForeColor = snapshot.DryRun ? AccentAmber : AccentEmerald;
            _freedValueLabel.Text = TrayApplicationContext.FormatMegabytes(snapshot.TotalSessionFreedBytes);
            _freedValueLabel.ForeColor = AccentEmerald;
        }

        _feedbackLabel.Text = feedback;
        RefreshProfileList();
        UpdateActionButtons();
    }

    private void RefreshProfileList()
    {
        IReadOnlyList<ProfileStatusDto> allProfiles = _snapshot?.Profiles ?? [];
        List<ProfileStatusDto> installed = [];
        List<ProfileStatusDto> notInstalled = [];

        foreach (ProfileStatusDto profile in allProfiles)
        {
            if (profile.IsInstalled)
            {
                installed.Add(profile);
            }
            else
            {
                notInstalled.Add(profile);
            }
        }

        _detectedSectionLabel.Text = $"DETECTED APPS ({installed.Count})";
        _showUninstalledCheckBox.Text = $"Show uninstalled profiles ({notInstalled.Count})";

        bool showUninstalled = _showUninstalledCheckBox.Checked;
        List<ProfileStatusDto> visibleProfiles = new(installed.Count + (showUninstalled ? notInstalled.Count : 0));
        visibleProfiles.AddRange(installed);
        if (showUninstalled)
        {
            visibleProfiles.AddRange(notInstalled);
        }

        if (_selectedProfileId is null ||
            !visibleProfiles.Any(p => p.Id.Equals(_selectedProfileId, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedProfileId = visibleProfiles.Count > 0 ? visibleProfiles[0].Id : null;
        }

        List<string> newOrder = [];
        if (!_serviceOnline || _snapshot is null)
        {
            newOrder.Add("__empty_offline__");
        }
        else if (installed.Count == 0 && (!showUninstalled || notInstalled.Count == 0))
        {
            newOrder.Add("__empty_none__");
        }
        else
        {
            if (installed.Count == 0)
            {
                newOrder.Add("__empty_none__");
            }
            else
            {
                foreach (ProfileStatusDto p in installed)
                {
                    newOrder.Add(p.Id);
                }
            }

            if (showUninstalled && notInstalled.Count > 0)
            {
                newOrder.Add("__divider_uninstalled__");
                foreach (ProfileStatusDto p in notInstalled)
                {
                    newOrder.Add(p.Id);
                }
            }
        }

        bool structureChanged = !newOrder.SequenceEqual(_lastRenderedKeyOrder, StringComparer.OrdinalIgnoreCase);

        // Update or create row controls for all visible profiles.
        foreach (ProfileStatusDto profile in visibleProfiles)
        {
            if (!_rowCache.TryGetValue(profile.Id, out ProfileRowControl? row))
            {
                row = new ProfileRowControl(
                    _appNameFont,
                    _warningFont,
                    _badgeFont,
                    onSelect: SelectProfile,
                    onToggle: (id, nextEnabled) =>
                    {
                        if (_serviceOnline && !_busy)
                        {
                            _onSetEnabled(id, nextEnabled);
                        }
                    });
                _rowCache[profile.Id] = row;
            }

            bool isSelected = _selectedProfileId is not null &&
                              profile.Id.Equals(_selectedProfileId, StringComparison.OrdinalIgnoreCase);
            row.Bind(profile, isSelected, interactive: _serviceOnline && !_busy);
        }

        _uninstalledDividerLabel.Text = $"NOT INSTALLED ({notInstalled.Count})";

        if (!_serviceOnline || _snapshot is null)
        {
            _emptyStateLabel.Text = "DaemonSleeper service is offline.\nStart the DaemonSleeper service to monitor and sleep background daemons.";
        }
        else if (allProfiles.Count == 0)
        {
            _emptyStateLabel.Text = "No profiles loaded by DaemonSleeper service.";
        }
        else if (showUninstalled)
        {
            _emptyStateLabel.Text = "No supported apps detected on this PC.";
        }
        else
        {
            _emptyStateLabel.Text = "No supported apps detected on this PC.\nCheck 'Show uninstalled profiles' above to inspect or pre-configure all built-in profiles.";
        }

        if (structureChanged)
        {
            _listHost.SuspendLayout();
            try
            {
                _listHost.Controls.Clear();
                foreach (string key in newOrder)
                {
                    if (key is "__empty_offline__" or "__empty_none__")
                    {
                        _emptyStateLabel.Visible = true;
                        _listHost.Controls.Add(_emptyStateLabel);
                    }
                    else if (key == "__divider_uninstalled__")
                    {
                        _uninstalledDividerLabel.Visible = true;
                        _listHost.Controls.Add(_uninstalledDividerLabel);
                    }
                    else if (_rowCache.TryGetValue(key, out ProfileRowControl? row))
                    {
                        row.Visible = true;
                        _listHost.Controls.Add(row);
                    }
                }

                _lastRenderedKeyOrder = newOrder;
            }
            finally
            {
                _listHost.ResumeLayout(performLayout: false);
            }

            LayoutVisibleRows();
        }
    }

    private void LayoutVisibleRows()
    {
        if (_listHost.Controls.Count == 0)
        {
            return;
        }

        int scrollOffsetY = _listHost.AutoScrollPosition.Y;
        int minWidth = ScalePx(420);
        int availWidth = Math.Max(minWidth, _listHost.ClientSize.Width - ScalePx(4));
        int totalHeight = ComputeTotalHeight(availWidth);

        // Reserve vertical scrollbar width only when not already visible so we never double-subtract.
        if (!_listHost.VerticalScroll.Visible && totalHeight > _listHost.ClientSize.Height)
        {
            availWidth = Math.Max(minWidth, _listHost.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - ScalePx(6));
        }

        int rowGap = ScalePx(8);
        int dividerHeight = ScalePx(24);
        int emptyHeight = ScalePx(82);

        _listHost.SuspendLayout();
        try
        {
            int y = scrollOffsetY;
            foreach (Control ctrl in _listHost.Controls)
            {
                if (ctrl is ProfileRowControl row)
                {
                    int rowHeight = row.CalculateHeightForWidth(availWidth);
                    row.SetBounds(0, y, availWidth, rowHeight);
                    y += rowHeight + rowGap;
                }
                else if (ReferenceEquals(ctrl, _uninstalledDividerLabel))
                {
                    y += ScalePx(4);
                    ctrl.SetBounds(ScalePx(2), y, availWidth - ScalePx(4), dividerHeight);
                    y += dividerHeight + ScalePx(6);
                }
                else if (ReferenceEquals(ctrl, _emptyStateLabel))
                {
                    ctrl.SetBounds(0, y, availWidth, emptyHeight);
                    y += emptyHeight + rowGap;
                }
            }
        }
        finally
        {
            _listHost.ResumeLayout(performLayout: true);
        }
    }

    private int ComputeTotalHeight(int width)
    {
        int rowGap = ScalePx(8);
        int dividerTotal = ScalePx(34);
        int emptyTotal = ScalePx(90);
        int total = 0;
        foreach (Control ctrl in _listHost.Controls)
        {
            if (ctrl is ProfileRowControl row)
            {
                total += row.CalculateHeightForWidth(width) + rowGap;
            }
            else if (ReferenceEquals(ctrl, _uninstalledDividerLabel))
            {
                total += dividerTotal;
            }
            else if (ReferenceEquals(ctrl, _emptyStateLabel))
            {
                total += emptyTotal;
            }
        }

        return total;
    }

    private int ScalePx(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void SelectProfile(string profileId)
    {
        if (string.Equals(_selectedProfileId, profileId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _selectedProfileId = profileId;
        foreach (ProfileRowControl row in _rowCache.Values)
        {
            row.SetSelected(row.ProfileId.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        }

        UpdateActionButtons();
    }

    private ProfileStatusDto? GetSelectedProfile()
    {
        if (_snapshot is null || string.IsNullOrEmpty(_selectedProfileId))
        {
            return null;
        }

        foreach (ProfileStatusDto profile in _snapshot.Profiles)
        {
            if (profile.Id.Equals(_selectedProfileId, StringComparison.OrdinalIgnoreCase))
            {
                return profile;
            }
        }

        return null;
    }

    private void UpdateActionButtons()
    {
        ProfileStatusDto? selected = GetSelectedProfile();
        bool hasSelected = _serviceOnline && selected is not null && !_busy;

        _refreshButton.Enabled = !_busy;
        _restoreAllButton.Enabled = _serviceOnline && !_busy;

        if (!hasSelected || selected is null)
        {
            _wakeButton.Enabled = false;
            _sleepButton.Enabled = false;
            return;
        }

        _wakeButton.Enabled = selected.Enabled;
        _sleepButton.Enabled = selected.Enabled && selected.ActiveTriggerCount == 0;
    }

    private Button CreateDarkButton(string text, bool isDanger)
    {
        var btn = new DarkButton(isDanger)
        {
            Text = text,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = isDanger ? BgDanger : BgButton,
            ForeColor = isDanger ? AccentRed : TextPrimary,
            Padding = new Padding(12, 5, 12, 5),
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderSize = 1;
        btn.FlatAppearance.BorderColor = isDanger ? BorderDanger : BorderSubtle;
        btn.FlatAppearance.MouseOverBackColor = isDanger ? BgDangerHover : BgButtonHover;
        btn.FlatAppearance.MouseDownBackColor = isDanger ? BgDanger : BgSelected;
        return btn;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Dispose cached row controls that may not currently be parented in _listHost.
            foreach (ProfileRowControl row in _rowCache.Values)
            {
                if (row.Parent is null && !row.IsDisposed)
                {
                    row.Dispose();
                }
            }

            _rowCache.Clear();

            if (_emptyStateLabel.Parent is null && !_emptyStateLabel.IsDisposed)
            {
                _emptyStateLabel.Dispose();
            }

            if (_uninstalledDividerLabel.Parent is null && !_uninstalledDividerLabel.IsDisposed)
            {
                _uninstalledDividerLabel.Dispose();
            }
        }

        base.Dispose(disposing);

        if (disposing && !_fontsDisposed)
        {
            _fontsDisposed = true;
            _boldButtonFont.Dispose();
            _badgeFont.Dispose();
            _warningFont.Dispose();
            _appNameFont.Dispose();
            _sectionFont.Dispose();
            _ramValueFont.Dispose();
            _ramCaptionFont.Dispose();
            _statusFont.Dispose();
            _titleFont.Dispose();
            _baseFont.Dispose();
        }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(
        nint hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    private sealed class DarkButton : Button
    {
        private readonly bool _isDanger;

        public DarkButton(bool isDanger)
        {
            _isDanger = isDanger;
            DoubleBuffered = true;
        }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            if (Enabled)
            {
                base.OnPaint(pevent);
                return;
            }

            Graphics g = pevent.Graphics;
            Color bg = _isDanger ? Color.FromArgb(40, 22, 28) : Color.FromArgb(27, 32, 44);
            Color border = _isDanger ? Color.FromArgb(95, 45, 56) : Color.FromArgb(39, 47, 63);
            Color textCol = _isDanger ? Color.FromArgb(148, 86, 96) : Color.FromArgb(116, 130, 152);

            using (var bgBrush = new SolidBrush(bg))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }

            using (var pen = new Pen(border, 1f))
            {
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            }

            TextRenderer.DrawText(
                g,
                Text,
                Font,
                ClientRectangle,
                textCol,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
        }
    }

    private sealed class BorderedPanel : Panel
    {
        private readonly Color _borderColor;

        public BorderedPanel(Color backColor, Color borderColor)
        {
            BackColor = backColor;
            _borderColor = borderColor;
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(_borderColor, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    private sealed class ProfileRowControl : Panel
    {
        private const int BaseLeftToggleAreaWidth = 58;
        private const int BaseRightMetricsWidth = 148;
        private const int BaseMiddleRightGap = 14;
        private const int BaseHorizontalPadding = 12;
        private const int BaseVerticalPadding = 10;
        private const int BaseTitleWarningGap = 4;

        private readonly Font _appNameFont;
        private readonly Font _warningFont;
        private readonly Font _badgeFont;
        private readonly Action<string> _onSelect;
        private readonly Action<string, bool> _onToggle;
        private readonly ToggleSwitch _toggle;

        private ProfileStatusDto? _profile;
        private bool _selected;
        private bool _interactive;

        public ProfileRowControl(
            Font appNameFont,
            Font warningFont,
            Font badgeFont,
            Action<string> onSelect,
            Action<string, bool> onToggle)
        {
            _appNameFont = appNameFont;
            _warningFont = warningFont;
            _badgeFont = badgeFont;
            _onSelect = onSelect;
            _onToggle = onToggle;

            DoubleBuffered = true;
            ResizeRedraw = true;
            Cursor = Cursors.Hand;

            _toggle = new ToggleSwitch
            {
                Size = new Size(40, 22),
                Location = new Point(BaseHorizontalPadding, BaseVerticalPadding + 2)
            };
            _toggle.Toggled += (_, nextChecked) =>
            {
                if (_profile is not null && _interactive)
                {
                    _onToggle(_profile.Id, nextChecked);
                }
            };
            Controls.Add(_toggle);

            MouseDown += (_, _) =>
            {
                if (_profile is not null)
                {
                    _onSelect(_profile.Id);
                }
            };
        }

        public string ProfileId => _profile?.Id ?? string.Empty;

        private int ScalePx(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

        public void Bind(ProfileStatusDto profile, bool selected, bool interactive)
        {
            _profile = profile;
            _selected = selected;
            _interactive = interactive;

            _toggle.SetState(profile.Enabled, interactive, muted: !profile.IsInstalled);
            BackColor = GetCurrentBackColor();
            Invalidate();
        }

        public void SetSelected(bool selected)
        {
            if (_selected == selected)
            {
                return;
            }

            _selected = selected;
            BackColor = GetCurrentBackColor();
            Invalidate();
        }

        public int CalculateHeightForWidth(int totalWidth)
        {
            int verticalPadding = ScalePx(BaseVerticalPadding);
            int titleWarningGap = ScalePx(BaseTitleWarningGap);
            int middleWidth = GetMiddleWidth(totalWidth);
            int titleHeight = MeasureSingleLineHeight(_appNameFont);
            int rightMetricsHeight = MeasureSingleLineHeight(_badgeFont) + ScalePx(4) + MeasureSingleLineHeight(_warningFont);

            string warning = GetWarningText();
            Size warningSize = TextRenderer.MeasureText(
                warning,
                _warningFont,
                new Size(middleWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);

            int middleHeight = titleHeight + titleWarningGap + warningSize.Height + ScalePx(4);
            int contentHeight = verticalPadding + Math.Max(middleHeight, rightMetricsHeight) + verticalPadding;
            return Math.Max(ScalePx(78), contentHeight);
        }

        private int GetMiddleWidth(int totalWidth) =>
            Math.Max(
                ScalePx(140),
                totalWidth - ScalePx(BaseLeftToggleAreaWidth) - ScalePx(BaseRightMetricsWidth) - (ScalePx(BaseHorizontalPadding) * 2) - ScalePx(BaseMiddleRightGap));

        private static int MeasureSingleLineHeight(Font font) =>
            TextRenderer.MeasureText("Ag", font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Height;

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            int hPad = ScalePx(BaseHorizontalPadding);
            int vPad = ScalePx(BaseVerticalPadding);
            _toggle.Size = new Size(ScalePx(40), ScalePx(22));
            _toggle.Location = new Point(hPad, Math.Max(vPad, (Height - _toggle.Height) / 2));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_profile is null)
            {
                return;
            }

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color bg = GetCurrentBackColor();
            using (var bgBrush = new SolidBrush(bg))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }

            Color borderColor = _selected ? BorderSelected : BorderSubtle;
            using (var borderPen = new Pen(borderColor, 1f))
            {
                g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
            }

            int hPad = ScalePx(BaseHorizontalPadding);
            int vPad = ScalePx(BaseVerticalPadding);
            int rightMetricsWidth = ScalePx(BaseRightMetricsWidth);
            int middleX = hPad + ScalePx(BaseLeftToggleAreaWidth);
            int rightX = Width - rightMetricsWidth - hPad;
            int middleWidth = GetMiddleWidth(Width);
            int titleHeight = MeasureSingleLineHeight(_appNameFont);
            int titleWarningGap = ScalePx(BaseTitleWarningGap);

            // Title
            Color titleColor = _profile.IsInstalled
                ? (_profile.Enabled ? TextPrimary : TextSecondary)
                : TextSecondary;

            var titleRect = new Rectangle(middleX, vPad, middleWidth, titleHeight + ScalePx(2));
            TextRenderer.DrawText(
                g,
                _profile.DisplayName,
                _appNameFont,
                titleRect,
                titleColor,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Inline 1-sentence uiWarning
            int warningY = vPad + titleHeight + titleWarningGap;
            string warningText = GetWarningText();
            var warningRect = new Rectangle(
                middleX,
                warningY,
                middleWidth,
                Math.Max(ScalePx(32), Height - warningY - vPad + ScalePx(2)));
            TextRenderer.DrawText(
                g,
                warningText,
                _warningFont,
                warningRect,
                _profile.IsInstalled ? TextSecondary : TextMuted,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);

            // Right column: state pill + freed RAM readout
            string stateText = TrayApplicationContext.FormatProfileState(_profile);
            Color stateColor = ResolveStateColor(_profile);
            int stateHeight = MeasureSingleLineHeight(_badgeFont) + ScalePx(2);

            var stateRect = new Rectangle(rightX, vPad + ScalePx(1), rightMetricsWidth, stateHeight);
            TextRenderer.DrawText(
                g,
                stateText,
                _badgeFont,
                stateRect,
                stateColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            string ramText = _profile.SessionFreedBytes > 0
                ? $"{TrayApplicationContext.FormatMegabytes(_profile.SessionFreedBytes)} freed"
                : (_profile.IsInstalled ? $"{TrayApplicationContext.FormatMegabytes(0)} freed" : "Not Installed");
            Color ramColor = _profile.SessionFreedBytes > 0 ? AccentEmerald : TextMuted;
            int ramHeight = MeasureSingleLineHeight(_warningFont) + ScalePx(2);

            var ramRect = new Rectangle(rightX, vPad + stateHeight + ScalePx(4), rightMetricsWidth, ramHeight);
            TextRenderer.DrawText(
                g,
                ramText,
                _warningFont,
                ramRect,
                ramColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        private string GetWarningText()
        {
            if (!string.IsNullOrWhiteSpace(_profile?.UiWarning))
            {
                return _profile.UiWarning;
            }

            return "Sleeps background services and helpers cleanly after the main app closes.";
        }

        private Color GetCurrentBackColor()
        {
            if (_selected)
            {
                return BgSelected;
            }

            return _profile is not null && !_profile.IsInstalled ? BgSurfaceMuted : BgSurface;
        }

        private static Color ResolveStateColor(ProfileStatusDto profile)
        {
            if (!profile.Enabled || profile.State.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            {
                return TextMuted;
            }

            if (profile.State.Equals("LoopBroken", StringComparison.OrdinalIgnoreCase))
            {
                return AccentRed;
            }

            if (profile.State.Equals("SyncDeferredTimeout", StringComparison.OrdinalIgnoreCase) ||
                profile.State.Equals("SyncDeferred", StringComparison.OrdinalIgnoreCase) ||
                profile.State.Equals("Cooldown", StringComparison.OrdinalIgnoreCase))
            {
                return AccentAmber;
            }

            if (profile.State.Equals("Awake", StringComparison.OrdinalIgnoreCase))
            {
                return AccentSky;
            }

            return AccentEmerald;
        }
    }

    private sealed class ToggleSwitch : Control
    {
        private bool _checked;
        private bool _interactive;
        private bool _muted;

        public event EventHandler<bool>? Toggled;

        public ToggleSwitch()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.SupportsTransparentBackColor,
                true);
            TabStop = true;
            Cursor = Cursors.Hand;
            BackColor = Color.Transparent;
        }

        public void SetState(bool isChecked, bool interactive, bool muted)
        {
            bool changed = _checked != isChecked || _interactive != interactive || _muted != muted;
            _checked = isChecked;
            _interactive = interactive;
            _muted = muted;
            Cursor = interactive ? Cursors.Hand : Cursors.Default;
            if (changed)
            {
                Invalidate();
            }
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (_interactive)
            {
                Toggled?.Invoke(this, !_checked);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_interactive && e.KeyCode is Keys.Space or Keys.Enter)
            {
                e.Handled = true;
                Toggled?.Invoke(this, !_checked);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int h = Math.Max(16, Height - 2);
            int w = Math.Max(h + 12, Width - 2);
            var trackRect = new Rectangle(1, 1, w, h);

            Color trackColor = _checked
                ? (_muted ? Color.FromArgb(14, 116, 86) : AccentEmerald)
                : Color.FromArgb(51, 65, 85);

            if (!_interactive)
            {
                trackColor = Color.FromArgb(40, 48, 63);
            }

            using (GraphicsPath path = CreateRoundedRect(trackRect, h / 2))
            using (var trackBrush = new SolidBrush(trackColor))
            {
                g.FillPath(trackBrush, path);
            }

            int knobSize = h - 6;
            int knobX = _checked ? trackRect.Right - knobSize - 3 : trackRect.Left + 3;
            int knobY = trackRect.Top + 3;
            Color knobColor = _checked ? Color.White : Color.FromArgb(203, 213, 225);
            if (!_interactive)
            {
                knobColor = Color.FromArgb(120, 132, 152);
            }

            using (var knobBrush = new SolidBrush(knobColor))
            {
                g.FillEllipse(knobBrush, knobX, knobY, knobSize, knobSize);
            }
        }

        private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
