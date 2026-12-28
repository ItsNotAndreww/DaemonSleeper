using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Reflection;
using DaemonSleeper.Core.Ipc;

namespace DaemonSleeper.UI;

internal sealed class StatusForm : Form
{
    // Native Windows 11 neutral dark palette (no navy/Tailwind tint)
    private static readonly Color BgWindow = Color.FromArgb(28, 28, 28);         // #1C1C1C
    private static readonly Color BgSurface = Color.FromArgb(36, 36, 36);        // #242424
    private static readonly Color BgSurfaceHover = Color.FromArgb(43, 43, 43);   // #2B2B2B
    private static readonly Color BgSurfaceMuted = Color.FromArgb(32, 32, 32);   // #202020
    private static readonly Color BgSelected = Color.FromArgb(42, 42, 42);       // #2A2A2A
    private static readonly Color BgButton = Color.FromArgb(45, 45, 45);         // #2D2D2D
    private static readonly Color BgButtonHover = Color.FromArgb(56, 56, 56);    // #383838
    private static readonly Color BgButtonPressed = Color.FromArgb(37, 37, 37);  // #252525
    private static readonly Color BgDanger = Color.FromArgb(54, 34, 34);         // #362222
    private static readonly Color BgDangerHover = Color.FromArgb(72, 40, 40);    // #482828
    private static readonly Color BorderSubtle = Color.FromArgb(53, 53, 53);     // #353535
    private static readonly Color BorderSelected = Color.FromArgb(76, 194, 255); // #4CC2FF
    private static readonly Color BorderDanger = Color.FromArgb(163, 61, 59);    // #A33D3B

    private static readonly Color TextPrimary = Color.FromArgb(243, 243, 243);   // #F3F3F3
    private static readonly Color TextSecondary = Color.FromArgb(158, 158, 158); // #9E9E9E
    private static readonly Color TextMuted = Color.FromArgb(118, 118, 118);     // #767676

    private static readonly Color AccentBlue = Color.FromArgb(76, 194, 255);     // #4CC2FF
    private static readonly Color AccentGreen = Color.FromArgb(63, 185, 80);     // #3FB950
    private static readonly Color AccentAmber = Color.FromArgb(210, 153, 34);    // #D29922
    private static readonly Color AccentRed = Color.FromArgb(248, 81, 73);       // #F85149

    private readonly Action _onRefresh;
    private readonly Action<string, bool> _onSetEnabled;
    private readonly Action<string> _onWake;
    private readonly Action<string> _onSleep;
    private readonly Action _onRestoreAll;
    private readonly uint _activateWindowMessage;

    private readonly Icon? _appIcon;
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
    private readonly DarkCheckBox _showUninstalledCheckBox;
    private readonly DarkScrollPanel _listHost;
    private readonly Button _wakeButton;
    private readonly Button _sleepButton;
    private readonly Button _restoreAllButton;
    private readonly Label _feedbackLabel;

    private readonly Dictionary<string, ProfileRowControl> _rowCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Label _emptyStateLabel;
    private readonly SectionDividerControl _uninstalledDivider;

    private bool _serviceOnline;
    private bool _busy;
    private bool _inLayout;
    private bool _resourcesDisposed;
    private ServiceStatusSnapshot? _snapshot;
    private string? _selectedProfileId;
    private List<string> _lastRenderedKeyOrder = [];

    public StatusForm(
        Action onRefresh,
        Action<string, bool> onSetEnabled,
        Action<string> onWake,
        Action<string> onSleep,
        Action onRestoreAll,
        uint activateWindowMessage = 0)
    {
        _onRefresh = onRefresh;
        _onSetEnabled = onSetEnabled;
        _onWake = onWake;
        _onSleep = onSleep;
        _onRestoreAll = onRestoreAll;
        _activateWindowMessage = activateWindowMessage;

        Text = "DaemonSleeper";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(840, 624);
        MinimumSize = new Size(720, 480);
        BackColor = BgWindow;
        ForeColor = TextPrimary;
        DoubleBuffered = true;

        _appIcon = LoadEmbeddedAppIcon();
        if (_appIcon is not null)
        {
            Icon = _appIcon;
        }

        _baseFont = new Font("Segoe UI", 9f, FontStyle.Regular);
        _titleFont = new Font("Segoe UI", 11f, FontStyle.Bold);
        _statusFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        _ramCaptionFont = new Font("Segoe UI", 7.25f, FontStyle.Bold);
        _ramValueFont = new Font("Segoe UI", 12.5f, FontStyle.Bold);
        _sectionFont = new Font("Segoe UI", 8f, FontStyle.Bold);
        _appNameFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        _warningFont = new Font("Segoe UI", 8.25f, FontStyle.Regular);
        _badgeFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        _boldButtonFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        Font = _baseFont;
        Padding = new Padding(14, 12, 14, 14);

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

        // 1. Compact header bar
        var headerCard = new BorderedPanel(BgSurface, BorderSubtle)
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(12, 8, 12, 8),
            Margin = new Padding(0, 0, 0, 10)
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
            Margin = new Padding(0, 0, 0, 1)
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
            Margin = new Padding(12, 0, 14, 0)
        };

        var ramCaption = new Label
        {
            Text = "RAM SAVED (SLEEPING)",
            Font = _ramCaptionFont,
            ForeColor = TextMuted,
            AutoSize = true,
            Margin = Padding.Empty
        };

        _freedValueLabel = new Label
        {
            Text = UiDisplayHelpers.FormatMegabytes(0),
            Font = _ramValueFont,
            ForeColor = TextMuted,
            AutoSize = true,
            Margin = Padding.Empty
        };

        ramPanel.Controls.Add(ramCaption);
        ramPanel.Controls.Add(_freedValueLabel);

        _refreshButton = CreateDarkButton("Refresh", isDanger: false);
        _refreshButton.Anchor = AnchorStyles.Right;
        _refreshButton.Margin = new Padding(0, 3, 0, 0);
        _refreshButton.Click += (_, _) => _onRefresh();

        headerGrid.Controls.Add(brandPanel, 0, 0);
        headerGrid.Controls.Add(ramPanel, 1, 0);
        headerGrid.Controls.Add(_refreshButton, 2, 0);
        headerCard.Controls.Add(headerGrid);
        root.Controls.Add(headerCard, 0, 0);

        // 2. Section bar
        var sectionBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            BackColor = BgWindow,
            Margin = new Padding(2, 0, 2, 6)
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
            Margin = new Padding(0, 2, 0, 0)
        };

        _showUninstalledCheckBox = new DarkCheckBox
        {
            Text = "Show uninstalled profiles (0)",
            Checked = false,
            AutoSize = true,
            Font = _warningFont,
            ForeColor = TextSecondary,
            BackColor = BgWindow,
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

        // 3. Scrollable list host with native dark vertical scrollbar only (horizontal scroll permanently disabled)
        _listHost = new DarkScrollPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = BgWindow,
            Margin = new Padding(0, 0, 0, 10),
            Padding = Padding.Empty
        };
        _listHost.DisableHorizontalScroll();
        _listHost.SizeChanged += (_, _) => LayoutVisibleRows();
        root.Controls.Add(_listHost, 0, 2);

        _emptyStateLabel = new Label
        {
            Text = "No supported apps detected on this PC.\nCheck 'Show uninstalled profiles' to inspect or pre-configure all built-in profiles.",
            Font = _baseFont,
            ForeColor = TextMuted,
            BackColor = BgSurfaceMuted,
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(12),
            Visible = false
        };

        _uninstalledDivider = new SectionDividerControl(_sectionFont, TextMuted, BorderSubtle, BgWindow)
        {
            Title = "NOT INSTALLED (0)",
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
            Margin = new Padding(0, 0, 0, 6)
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

        // 5. Inline non-modal feedback strip (extra bottom padding prevents descender clipping)
        _feedbackLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            Font = _warningFont,
            ForeColor = TextMuted,
            Text = "Connecting to DaemonSleeper service...",
            Padding = new Padding(0, 1, 0, 2),
            Margin = new Padding(2, 2, 2, 4)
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

    internal bool IsHorizontalScrollBarVisible => _listHost.HorizontalScroll.Visible;

    internal void BringToForeground()
    {
        if (IsDisposed)
        {
            return;
        }

        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }

        Show();
        BringToFront();
        Activate();
        if (IsHandleCreated)
        {
            _ = NativeDarkChrome.SetForegroundWindow(Handle);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        LayoutVisibleRows();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeDarkChrome.ApplyDarkTitleBar(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (_activateWindowMessage != 0 && m.Msg == _activateWindowMessage)
        {
            BringToForeground();
            m.Result = 0;
            return;
        }

        base.WndProc(ref m);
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
            _freedValueLabel.Text = UiDisplayHelpers.FormatMegabytes(0);
            _freedValueLabel.ForeColor = TextMuted;
        }
        else
        {
            _statusLabel.Text = snapshot.DryRun
                ? "● Online (Dry-Run)"
                : "● Service Online";
            _statusLabel.ForeColor = snapshot.DryRun ? AccentAmber : AccentGreen;
            _freedValueLabel.Text = UiDisplayHelpers.FormatMegabytes(snapshot.TotalRamSavedBytes);
            _freedValueLabel.ForeColor = snapshot.TotalRamSavedBytes > 0 ? AccentGreen : TextSecondary;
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

        bool anyHeightChanged = false;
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

            int prevHeight = row.Height;
            bool isSelected = _selectedProfileId is not null &&
                              profile.Id.Equals(_selectedProfileId, StringComparison.OrdinalIgnoreCase);
            row.Bind(profile, isSelected, interactive: _serviceOnline && !_busy);
            if (!structureChanged && row.Width > 0 && row.CalculateHeightForWidth(row.Width) != prevHeight)
            {
                anyHeightChanged = true;
            }
        }

        _uninstalledDivider.Title = $"NOT INSTALLED ({notInstalled.Count})";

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
                _listHost.AutoScrollPosition = Point.Empty;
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
                        _uninstalledDivider.Visible = true;
                        _listHost.Controls.Add(_uninstalledDivider);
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
        else if (anyHeightChanged)
        {
            LayoutVisibleRows();
        }
    }

    private void LayoutVisibleRows()
    {
        if (_inLayout)
        {
            return;
        }

        _inLayout = true;
        try
        {
            LayoutVisibleRowsPass();

            // If vertical scrollbar visibility toggled during ResumeLayout(true), ClientSize.Width
            // changed; snap card widths once more to the final client width with zero horizontal overflow.
            LayoutVisibleRowsPass();
        }
        finally
        {
            _inLayout = false;
        }
    }

    private void LayoutVisibleRowsPass()
    {
        if (_listHost.Controls.Count == 0)
        {
            _listHost.AutoScrollMinSize = Size.Empty;
            _listHost.DisableHorizontalScroll();
            return;
        }

        int innerWidth = _listHost.ClientSize.Width - _listHost.Padding.Horizontal;
        if (innerWidth <= 0)
        {
            return;
        }

        int clientH = _listHost.ClientSize.Height;
        int rightGutter = ScalePx(2);
        int scrollGutter = ScalePx(4);
        int availWidth = Math.Max(1, innerWidth - rightGutter);
        int totalHeight = ComputeTotalHeight(availWidth);

        bool vScrollVisible = _listHost.VerticalScroll.Visible;
        bool needsVScroll = totalHeight > clientH;

        if (!vScrollVisible && needsVScroll)
        {
            // Reserve scrollbar width before WinForms enables the vertical scrollbar so cards never
            // momentarily overflow horizontally and spawn a horizontal scrollbar.
            availWidth = Math.Max(1, innerWidth - SystemInformation.VerticalScrollBarWidth - scrollGutter);
            totalHeight = ComputeTotalHeight(availWidth);
            needsVScroll = totalHeight > clientH;
        }
        else if (vScrollVisible && needsVScroll)
        {
            // ClientSize.Width already excludes the visible vertical scrollbar; keep a crisp gutter.
            availWidth = Math.Max(1, innerWidth - scrollGutter);
            totalHeight = ComputeTotalHeight(availWidth);
            needsVScroll = totalHeight > clientH;
        }

        int rowGap = ScalePx(4);
        int dividerTopGap = ScalePx(6);
        int dividerHeight = _uninstalledDivider.PreferredDividerHeight;
        int dividerBottomGap = ScalePx(4);
        int emptyHeight = ScalePx(72);

        int maxScrollY = needsVScroll ? Math.Max(0, totalHeight - clientH) : 0;
        int currentScrollY = needsVScroll ? Math.Clamp(-_listHost.AutoScrollPosition.Y, 0, maxScrollY) : 0;
        int scrollOffsetY = -currentScrollY;
        int leftX = _listHost.Padding.Left;

        _listHost.SuspendLayout();
        try
        {
            _listHost.DisableHorizontalScroll();

            if (!needsVScroll && _listHost.AutoScrollPosition != Point.Empty)
            {
                _listHost.AutoScrollPosition = Point.Empty;
            }

            int y = _listHost.Padding.Top + scrollOffsetY;
            foreach (Control ctrl in _listHost.Controls)
            {
                if (ctrl is ProfileRowControl row)
                {
                    int rowHeight = row.CalculateHeightForWidth(availWidth);
                    row.SetBounds(leftX, y, availWidth, rowHeight);
                    y += rowHeight + rowGap;
                }
                else if (ReferenceEquals(ctrl, _uninstalledDivider))
                {
                    y += dividerTopGap;
                    ctrl.SetBounds(leftX, y, availWidth, dividerHeight);
                    y += dividerHeight + dividerBottomGap;
                }
                else if (ReferenceEquals(ctrl, _emptyStateLabel))
                {
                    ctrl.SetBounds(leftX, y, availWidth, emptyHeight);
                    y += emptyHeight + rowGap;
                }
            }

            _listHost.AutoScrollMinSize = needsVScroll ? new Size(0, totalHeight) : Size.Empty;
        }
        finally
        {
            _listHost.ResumeLayout(performLayout: true);
        }

        _listHost.DisableHorizontalScroll();
    }

    private int ComputeTotalHeight(int width)
    {
        int rowGap = ScalePx(4);
        int dividerTotal = ScalePx(6) + _uninstalledDivider.PreferredDividerHeight + ScalePx(4);
        int emptyTotal = ScalePx(72) + rowGap;
        int total = 0;

        foreach (Control ctrl in _listHost.Controls)
        {
            if (ctrl is ProfileRowControl row)
            {
                total += row.CalculateHeightForWidth(width) + rowGap;
            }
            else if (ReferenceEquals(ctrl, _uninstalledDivider))
            {
                total += dividerTotal;
            }
            else if (ReferenceEquals(ctrl, _emptyStateLabel))
            {
                total += emptyTotal;
            }
        }

        // Small bottom breathing room so the last card border is never clipped at max scroll.
        return total > 0 ? total + ScalePx(2) : 0;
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
            Padding = new Padding(11, 4, 11, 4),
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderSize = 1;
        btn.FlatAppearance.BorderColor = isDanger ? BorderDanger : BorderSubtle;
        btn.FlatAppearance.MouseOverBackColor = isDanger ? BgDangerHover : BgButtonHover;
        btn.FlatAppearance.MouseDownBackColor = isDanger ? BgDanger : BgButtonPressed;
        return btn;
    }

    private static Icon? LoadEmbeddedAppIcon()
    {
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DaemonSleeper.ico");
            if (stream is not null)
            {
                return new Icon(stream);
            }
        }
        catch
        {
            // Fallback gracefully if resource missing.
        }

        return null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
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

            if (_uninstalledDivider.Parent is null && !_uninstalledDivider.IsDisposed)
            {
                _uninstalledDivider.Dispose();
            }
        }

        base.Dispose(disposing);

        if (disposing && !_resourcesDisposed)
        {
            _resourcesDisposed = true;
            _appIcon?.Dispose();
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
            Color bg = _isDanger ? Color.FromArgb(40, 26, 26) : Color.FromArgb(34, 34, 34);
            Color border = _isDanger ? Color.FromArgb(88, 44, 44) : Color.FromArgb(46, 46, 46);
            Color textCol = _isDanger ? Color.FromArgb(136, 76, 74) : Color.FromArgb(104, 104, 104);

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

    private sealed class DarkCheckBox : Control
    {
        private bool _checked;
        private bool _hovered;

        public event EventHandler? CheckedChanged;

        public DarkCheckBox()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked != value)
                {
                    _checked = value;
                    Invalidate();
                    CheckedChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (AutoSize)
            {
                Size = GetPreferredSize(Size.Empty);
            }

            Invalidate();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (AutoSize)
            {
                Size = GetPreferredSize(Size.Empty);
            }
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            int box = ScalePx(15);
            int gap = ScalePx(7);
            Size textSize = TextRenderer.MeasureText(
                Text,
                Font,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            return new Size(box + gap + textSize.Width + ScalePx(2), Math.Max(box + ScalePx(4), textSize.Height + ScalePx(4)));
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Checked = !Checked;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode is Keys.Space or Keys.Enter)
            {
                e.Handled = true;
                Checked = !Checked;
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovered = false;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var bgBrush = new SolidBrush(BackColor))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }

            int box = ScalePx(15);
            int boxY = (Height - box) / 2;
            var boxRect = new Rectangle(1, boxY, box - 1, box - 1);

            using GraphicsPath path = CreateRoundedBox(boxRect, ScalePx(3));
            if (_checked)
            {
                using var fill = new SolidBrush(AccentBlue);
                g.FillPath(fill, path);

                using var checkPen = new Pen(Color.FromArgb(20, 20, 20), Math.Max(1.6f, DeviceDpi / 64f))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                PointF p1 = new(boxRect.Left + boxRect.Width * 0.24f, boxRect.Top + boxRect.Height * 0.52f);
                PointF p2 = new(boxRect.Left + boxRect.Width * 0.44f, boxRect.Top + boxRect.Height * 0.72f);
                PointF p3 = new(boxRect.Left + boxRect.Width * 0.78f, boxRect.Top + boxRect.Height * 0.30f);
                g.DrawLines(checkPen, [p1, p2, p3]);
            }
            else
            {
                Color fillCol = _hovered ? BgButtonHover : BgSurface;
                Color borderCol = _hovered ? Color.FromArgb(165, 165, 165) : Color.FromArgb(118, 118, 118);
                using var fill = new SolidBrush(fillCol);
                using var border = new Pen(borderCol, 1.1f);
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }

            int textX = box + ScalePx(7);
            var textRect = new Rectangle(textX, 0, Math.Max(10, Width - textX), Height);
            TextRenderer.DrawText(
                g,
                Text,
                Font,
                textRect,
                _hovered ? TextPrimary : ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        private int ScalePx(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

        private static GraphicsPath CreateRoundedBox(Rectangle r, int radius)
        {
            int d = Math.Max(2, radius * 2);
            var path = new GraphicsPath();
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    private sealed class DarkScrollPanel : Panel
    {
        private const int WmNcCalcSize = 0x0083;
        private bool _hidingHScroll;

        public DarkScrollPanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        public void DisableHorizontalScroll()
        {
            HorizontalScroll.Maximum = 0;
            HorizontalScroll.Enabled = false;
            HorizontalScroll.Visible = false;
            if (IsHandleCreated && !_hidingHScroll)
            {
                _hidingHScroll = true;
                try
                {
                    NativeDarkChrome.HideHorizontalScrollBar(Handle);
                }
                finally
                {
                    _hidingHScroll = false;
                }
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeDarkChrome.ApplyDarkExplorerTheme(Handle);
            DisableHorizontalScroll();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmNcCalcSize && IsHandleCreated && !_hidingHScroll)
            {
                _hidingHScroll = true;
                try
                {
                    NativeDarkChrome.HideHorizontalScrollBar(Handle);
                }
                finally
                {
                    _hidingHScroll = false;
                }
            }

            base.WndProc(ref m);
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

    private sealed class SectionDividerControl : Control
    {
        private readonly Font _font;
        private readonly Color _textColor;
        private readonly Color _lineColor;
        private string _title = string.Empty;

        public SectionDividerControl(Font font, Color textColor, Color lineColor, Color backColor)
        {
            _font = font;
            _textColor = textColor;
            _lineColor = lineColor;
            BackColor = backColor;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Title
        {
            get => _title;
            set
            {
                if (!string.Equals(_title, value, StringComparison.Ordinal))
                {
                    _title = value;
                    Invalidate();
                }
            }
        }

        public int PreferredDividerHeight
        {
            get
            {
                int textH = TextRenderer.MeasureText(
                    "Ag",
                    _font,
                    new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Height;
                return textH + (int)Math.Round(10 * (DeviceDpi / 96f));
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (var bgBrush = new SolidBrush(BackColor))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }

            Size textSize = TextRenderer.MeasureText(
                g,
                _title,
                _font,
                new Size(Math.Max(60, Width - 8), Height),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            int padX = (int)Math.Round(2 * (DeviceDpi / 96f));
            var textRect = new Rectangle(padX, 0, textSize.Width + padX, Height);
            TextRenderer.DrawText(
                g,
                _title,
                _font,
                textRect,
                _textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            int lineStart = textRect.Right + (int)Math.Round(8 * (DeviceDpi / 96f));
            int lineY = Height / 2;
            if (lineStart < Width - 2)
            {
                using var pen = new Pen(_lineColor, 1f);
                g.DrawLine(pen, lineStart, lineY, Width - 2, lineY);
            }
        }
    }

    private sealed class ProfileRowControl : Panel
    {
        private const int BaseLeftToggleAreaWidth = 50;
        private const int BaseRightMetricsWidth = 164;
        private const int BaseMiddleRightGap = 12;
        private const int BaseHorizontalPadding = 11;
        private const int BaseVerticalPadding = 6;
        private const int BaseTitleWarningGap = 2;

        private readonly Font _appNameFont;
        private readonly Font _warningFont;
        private readonly Font _badgeFont;
        private readonly Action<string> _onSelect;
        private readonly Action<string, bool> _onToggle;
        private readonly ToggleSwitch _toggle;

        private ProfileStatusDto? _profile;
        private bool _selected;
        private bool _hovered;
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
                Size = new Size(38, 20),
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
            MouseEnter += (_, _) =>
            {
                _hovered = true;
                BackColor = GetCurrentBackColor();
                Invalidate();
            };
            MouseLeave += (_, _) =>
            {
                _hovered = false;
                BackColor = GetCurrentBackColor();
                Invalidate();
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
            int rightMetricsHeight = MeasureSingleLineHeight(_badgeFont) + ScalePx(2) + MeasureSingleLineHeight(_warningFont);

            string warning = GetWarningText();
            Size warningSize = TextRenderer.MeasureText(
                warning,
                _warningFont,
                new Size(middleWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);

            int middleHeight = titleHeight + titleWarningGap + warningSize.Height + ScalePx(1);
            int contentHeight = verticalPadding + Math.Max(middleHeight, rightMetricsHeight) + verticalPadding;
            return Math.Max(ScalePx(48), contentHeight);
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
            _toggle.Size = new Size(ScalePx(38), ScalePx(20));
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

            Color titleColor = _profile.IsInstalled
                ? (_profile.Enabled ? TextPrimary : TextSecondary)
                : TextSecondary;

            var titleRect = new Rectangle(middleX, vPad, middleWidth, titleHeight + ScalePx(1));
            TextRenderer.DrawText(
                g,
                _profile.DisplayName,
                _appNameFont,
                titleRect,
                titleColor,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            int warningY = vPad + titleHeight + titleWarningGap;
            string warningText = GetWarningText();
            var warningRect = new Rectangle(
                middleX,
                warningY,
                middleWidth,
                Math.Max(ScalePx(18), Height - warningY - vPad + ScalePx(2)));
            TextRenderer.DrawText(
                g,
                warningText,
                _warningFont,
                warningRect,
                _profile.IsInstalled ? TextSecondary : TextMuted,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);

            // Right column: vertically balanced state label + RAM saved readout
            string stateText = UiDisplayHelpers.FormatProfileState(_profile);
            Color stateColor = ResolveStateColor(_profile);
            int stateHeight = MeasureSingleLineHeight(_badgeFont) + ScalePx(1);
            int ramHeight = MeasureSingleLineHeight(_warningFont) + ScalePx(1);
            int rightGap = ScalePx(2);
            int rightTop = Math.Max(vPad, (Height - (stateHeight + rightGap + ramHeight)) / 2);

            var stateRect = new Rectangle(rightX, rightTop, rightMetricsWidth, stateHeight);
            TextRenderer.DrawText(
                g,
                stateText,
                _badgeFont,
                stateRect,
                stateColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            string ramText = UiDisplayHelpers.FormatProfileSubtext(_profile);
            bool isSyncDeferred = _profile.IsInstalled &&
                                  _profile.Enabled &&
                                  _profile.State.Equals("SyncDeferred", StringComparison.OrdinalIgnoreCase);
            Color ramColor = _profile.RamSavedBytes > 0 && !isSyncDeferred
                ? AccentGreen
                : (isSyncDeferred ? TextSecondary : TextMuted);

            var ramRect = new Rectangle(rightX, rightTop + stateHeight + rightGap, rightMetricsWidth, ramHeight);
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

            if (_hovered)
            {
                return BgSurfaceHover;
            }

            return _profile is not null && !_profile.IsInstalled ? BgSurfaceMuted : BgSurface;
        }

        private static Color ResolveStateColor(ProfileStatusDto profile)
        {
            if (!profile.Enabled || profile.State.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            {
                return TextMuted;
            }

            if (!profile.IsInstalled)
            {
                return TextSecondary;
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

            if (profile.State.Equals("Awake", StringComparison.OrdinalIgnoreCase) ||
                profile.State.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                return AccentBlue;
            }

            return AccentGreen;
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
            int w = Math.Max(h + 14, Width - 2);
            var trackRect = new Rectangle(1, 1, w, h);

            if (_checked)
            {
                Color trackColor = !_interactive
                    ? Color.FromArgb(62, 74, 82)
                    : (_muted ? Color.FromArgb(46, 98, 124) : AccentBlue);

                using GraphicsPath path = CreateRoundedRect(trackRect, h / 2);
                using var trackBrush = new SolidBrush(trackColor);
                g.FillPath(trackBrush, path);
            }
            else
            {
                Color fillColor = Color.FromArgb(30, 30, 30);
                Color outlineColor = _interactive
                    ? Color.FromArgb(138, 138, 138)
                    : Color.FromArgb(72, 72, 72);

                using GraphicsPath path = CreateRoundedRect(trackRect, h / 2);
                using var fillBrush = new SolidBrush(fillColor);
                using var outlinePen = new Pen(outlineColor, 1.25f);
                g.FillPath(fillBrush, path);
                g.DrawPath(outlinePen, path);
            }

            int knobSize = h - 6;
            int knobX = _checked ? trackRect.Right - knobSize - 3 : trackRect.Left + 3;
            int knobY = trackRect.Top + 3;
            Color knobColor = _checked
                ? (_interactive ? Color.FromArgb(20, 20, 20) : Color.FromArgb(160, 160, 160))
                : (_interactive ? Color.FromArgb(204, 204, 204) : Color.FromArgb(110, 110, 110));

            using var knobBrush = new SolidBrush(knobColor);
            g.FillEllipse(knobBrush, knobX, knobY, knobSize, knobSize);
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
