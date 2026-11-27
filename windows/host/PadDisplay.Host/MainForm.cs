using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using PadDisplay.Core;
using QRCoder;

namespace PadDisplay.Host;

internal sealed class MainForm : Form
{
    // Dark palette inspired by macOS MenuBarView / Windows 11 Mica Dark
    private static readonly Color BgWindow = Color.FromArgb(24, 24, 28);
    private static readonly Color BgCard = Color.FromArgb(34, 34, 40);
    private static readonly Color BgControl = Color.FromArgb(46, 46, 54);
    private static readonly Color BgAccent = Color.FromArgb(10, 132, 255);
    private static readonly Color BgDanger = Color.FromArgb(220, 53, 69);
    private static readonly Color BgWarning = Color.FromArgb(56, 42, 24);
    private static readonly Color TextPrimary = Color.FromArgb(245, 245, 247);
    private static readonly Color TextSecondary = Color.FromArgb(164, 164, 174);
    private static readonly Color AccentGreen = Color.FromArgb(48, 209, 88);
    private static readonly Color AccentOrange = Color.FromArgb(255, 159, 10);

    private readonly PadDisplaySession _session;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _refreshTimer;

    private bool _exiting;
    private bool _connectionUsb;
    private bool _protocolHttps;
    private bool _preferLocalHostname = true;
    private bool _hadUsb;
    private DisplayOrientation _orientation = DisplayOrientation.Landscape;
    private CodecKind _codec = CodecKind.Hevc;
    private PerformanceProfile _profile = PerformanceProfile.Auto;
    private string _lastQrUrl = "";

    // Header
    private readonly Panel _statusDot = new() { Size = new Size(10, 10) };
    private readonly Label _statusLabel = new() { AutoSize = true, ForeColor = TextSecondary };
    private readonly Label _telemetryLabel = new() { AutoSize = true, ForeColor = TextSecondary, Visible = false };
    private readonly Button _startStopBtn = new() { Width = 84, Height = 32, FlatStyle = FlatStyle.Flat };

    // Pending approvals
    private readonly FlowLayoutPanel _approvalsPanel = new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        Visible = false,
        Margin = new Padding(0, 0, 0, 8)
    };

    // Connection & QR
    private readonly Button _tabWifi = new();
    private readonly Button _tabUsb = new();
    private readonly Button _tabHttp = new();
    private readonly Button _tabHttps = new();
    private readonly Panel _qrRow = new();
    private readonly Panel _usbHelpBox = new();
    private readonly PictureBox _qrBox = new() { Size = new Size(116, 116), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.White, Padding = new Padding(6) };
    private readonly Label _linkTitle = new() { AutoSize = true, ForeColor = TextPrimary };
    private readonly TextBox _urlBox = new() { ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = BgCard, ForeColor = TextPrimary, Width = 205 };
    private readonly Label _ipHintLabel = new() { AutoSize = true, ForeColor = TextSecondary };
    private readonly Label _httpsHintLabel = new() { AutoSize = true, ForeColor = TextSecondary, Text = "Requires 1-time CA trust from HTTP mode." };
    private readonly Button _copyBtn = new();
    private readonly Button _openBtn = new();
    private readonly CheckBox _localHostCheck = new() { Text = "Use stable .local URL (for Home Screen)", Checked = true, AutoSize = true, ForeColor = TextSecondary };
    private readonly Label _errorLabel = new() { AutoSize = true, ForeColor = Color.FromArgb(255, 105, 97), MaximumSize = new Size(344, 0), Visible = false };

    // Security
    private readonly CheckBox _requirePinCheck = new() { Text = "Require PIN", Checked = true, AutoSize = true, ForeColor = TextPrimary };
    private readonly Label _pinBadge = new() { AutoSize = true, BackColor = Color.FromArgb(28, 56, 88), ForeColor = TextPrimary, Padding = new Padding(8, 3, 8, 3) };
    private readonly Button _regenPinBtn = new();

    // Display settings
    private readonly CheckBox _autoMatchCheck = new() { Text = "Auto-match iPad resolution & rotation", Checked = true, AutoSize = true, ForeColor = TextPrimary };
    private readonly Label _matchedLabel = new() { AutoSize = true, ForeColor = AccentGreen, Visible = false };
    private readonly ComboBox _presetCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340, FlatStyle = FlatStyle.Flat, BackColor = BgControl, ForeColor = TextPrimary };
    private readonly Button _orientLandscape = new();
    private readonly Button _orientPortrait = new();
    private readonly Button _codecHevc = new();
    private readonly Button _codecH264 = new();
    private readonly Button _profAuto = new();
    private readonly Button _profLowLat = new();
    private readonly Button _profQuality = new();
    private readonly CheckBox _hiDpiCheck = new() { Text = "HiDPI (Retina 2×)", AutoSize = true, ForeColor = TextPrimary };
    private readonly CheckBox _touchCheck = new() { Text = "Touch / Pencil", Checked = true, AutoSize = true, ForeColor = TextPrimary };
    private readonly CheckBox _mirrorCheck = new() { Text = "Mirror primary (no driver)", AutoSize = true, ForeColor = TextSecondary };

    // Footer
    private readonly Label _driverBadge = new() { AutoSize = true };

    public MainForm()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
        Text = "PadDisplay";
        ClientSize = new Size(396, 720);
        MinimumSize = new Size(396, 560);
        MaximumSize = new Size(440, 960);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = BgWindow;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9F, FontStyle.Regular);

        var icon = LoadAppIcon();
        Icon = icon;

        var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _session = new PadDisplaySession(webRoot);
        _session.Changed += () => SafeInvoke(RefreshUi);
        _session.NetworkChanged += snap => SafeInvoke(() => OnNetworkChanged(snap));
        _session.PendingApprovalsChanged += list => SafeInvoke(() => RebuildApprovals(list));
        _session.TelemetryUpdated += _ => SafeInvoke(RefreshHeaderAndStats);
        _session.Log += msg => SafeInvoke(() => ShowError(msg));

        var scrollHost = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(12),
            BackColor = BgWindow
        };

        var rootStack = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Width = 368,
            BackColor = BgWindow
        };

        rootStack.Controls.Add(BuildHeaderCard(version));
        rootStack.Controls.Add(_approvalsPanel);
        rootStack.Controls.Add(BuildConnectionCard());
        rootStack.Controls.Add(BuildSecurityCard());
        rootStack.Controls.Add(BuildDisplayCard());
        rootStack.Controls.Add(BuildFooterBar());

        scrollHost.Controls.Add(rootStack);
        Controls.Add(scrollHost);

        _tray = new NotifyIcon { Text = "PadDisplay", Visible = true, Icon = icon };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Show PadDisplay", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Start / Stop", null, async (_, _) => await ToggleRunningAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit PadDisplay", null, (_, _) => QuitApp());
        _tray.ContextMenuStrip = menu;

        FormClosing += (_, e) =>
        {
            if (!_exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            _tray.Visible = false;
            _session.Dispose();
        };

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => RefreshHeaderAndStats();

        Shown += (_, _) =>
        {
            EnableDarkTitleBar(Handle);
            _session.StartServer();
            _hadUsb = _session.Network.UsbEndpoint != null;
            if (_hadUsb) _connectionUsb = true;
            RefreshUi();
            _refreshTimer.Start();
        };
    }

    private Panel BuildHeaderCard(string version)
    {
        var card = MakeCard();
        var row = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Width = 344, BackColor = BgCard };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));

        var left = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = BgCard };
        var titleRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = BgCard, Margin = new Padding(0) };

        _statusDot.Margin = new Padding(0, 7, 6, 0);
        _statusDot.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(_session.Streaming ? AccentGreen : Color.FromArgb(110, 110, 120));
            e.Graphics.FillEllipse(brush, 0, 0, 9, 9);
        };

        var title = new Label { Text = "PadDisplay", Font = new Font("Segoe UI Semibold", 12F, FontStyle.Bold), AutoSize = true, ForeColor = TextPrimary };
        var verBadge = new Label
        {
            Text = $"v{version}",
            Font = new Font("Consolas", 8F, FontStyle.Bold),
            ForeColor = TextSecondary,
            BackColor = BgControl,
            AutoSize = true,
            Padding = new Padding(5, 2, 5, 2),
            Margin = new Padding(6, 4, 0, 0)
        };
        titleRow.Controls.AddRange([_statusDot, title, verBadge]);

        _statusLabel.Font = new Font("Segoe UI", 8.5F);
        _statusLabel.Margin = new Padding(0, 2, 0, 0);
        _telemetryLabel.Font = new Font("Consolas", 8F);
        _telemetryLabel.Margin = new Padding(0, 2, 0, 0);

        left.Controls.AddRange([titleRow, _statusLabel, _telemetryLabel]);

        StylePrimaryButton(_startStopBtn, "Start", BgAccent);
        _startStopBtn.Anchor = AnchorStyles.Right;
        _startStopBtn.Click += async (_, _) => await ToggleRunningAsync();

        row.Controls.Add(left, 0, 0);
        row.Controls.Add(_startStopBtn, 1, 0);
        card.Controls.Add(row);
        return card;
    }

    private Panel BuildConnectionCard()
    {
        var card = MakeCard();
        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Width = 344, BackColor = BgCard };

        // Wi-Fi | USB Cable tabs
        var connTabs = MakeSegmentedRow(
            (_tabWifi, "Wi-Fi", () => { _connectionUsb = false; RefreshConnectionSection(); }),
            (_tabUsb, "USB Cable", () => { _connectionUsb = true; RefreshConnectionSection(); }));
        stack.Controls.Add(connTabs);

        // Instant HTTP | 60fps HTTPS tabs
        var protoTabs = MakeSegmentedRow(
            (_tabHttp, "Instant HTTP", () => { _protocolHttps = false; RefreshConnectionSection(); }),
            (_tabHttps, "60fps HTTPS", () => { _protocolHttps = true; RefreshConnectionSection(); }));
        protoTabs.Margin = new Padding(0, 6, 0, 8);
        stack.Controls.Add(protoTabs);

        // QR + Link info row
        _qrRow.Width = 344;
        _qrRow.AutoSize = true;
        _qrRow.BackColor = BgCard;

        var qrTable = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Width = 344, BackColor = BgCard };
        qrTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 126));
        qrTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var infoStack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = BgCard, Margin = new Padding(4, 0, 0, 0) };
        _linkTitle.Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold);
        _urlBox.Font = new Font("Consolas", 8.5F);
        _urlBox.Margin = new Padding(0, 4, 0, 2);
        _ipHintLabel.Font = new Font("Segoe UI", 8F);
        _httpsHintLabel.Font = new Font("Segoe UI", 7.8F);
        _httpsHintLabel.MaximumSize = new Size(210, 0);

        var btnRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = BgCard, Margin = new Padding(0, 6, 0, 4) };
        StyleSecondaryButton(_copyBtn, "Copy URL", 80);
        _copyBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrEmpty(_urlBox.Text)) return;
            Clipboard.SetText(_urlBox.Text);
            _copyBtn.Text = "Copied!";
            await Task.Delay(1400);
            if (!IsDisposed) _copyBtn.Text = "Copy URL";
        };
        StyleSecondaryButton(_openBtn, "Open", 58);
        _openBtn.Margin = new Padding(6, 0, 0, 0);
        _openBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(_urlBox.Text))
            {
                Process.Start(new ProcessStartInfo(_urlBox.Text) { UseShellExecute = true });
            }
        };
        btnRow.Controls.AddRange([_copyBtn, _openBtn]);

        infoStack.Controls.AddRange([_linkTitle, _urlBox, _ipHintLabel, btnRow, _httpsHintLabel]);
        qrTable.Controls.Add(_qrBox, 0, 0);
        qrTable.Controls.Add(infoStack, 1, 0);
        _qrRow.Controls.Add(qrTable);
        stack.Controls.Add(_qrRow);

        // USB help box
        _usbHelpBox.Width = 344;
        _usbHelpBox.AutoSize = true;
        _usbHelpBox.BackColor = BgControl;
        _usbHelpBox.Padding = new Padding(10);
        _usbHelpBox.Visible = false;
        var usbText = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(320, 0),
            ForeColor = TextSecondary,
            Text = "No USB network interface detected.\n\nPlug in your iPad via USB and enable:\nSettings → Personal Hotspot → Allow USB."
        };
        _usbHelpBox.Controls.Add(usbText);
        stack.Controls.Add(_usbHelpBox);

        _localHostCheck.Margin = new Padding(0, 8, 0, 0);
        _localHostCheck.CheckedChanged += (_, _) =>
        {
            _preferLocalHostname = _localHostCheck.Checked;
            RefreshConnectionSection();
        };
        stack.Controls.Add(_localHostCheck);

        _errorLabel.Margin = new Padding(0, 6, 0, 0);
        stack.Controls.Add(_errorLabel);

        card.Controls.Add(stack);
        return card;
    }

    private Panel BuildSecurityCard()
    {
        var card = MakeCard();
        var row = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Width = 344, BackColor = BgCard };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34));

        _requirePinCheck.Margin = new Padding(0, 4, 0, 0);
        _requirePinCheck.CheckedChanged += (_, _) =>
        {
            _session.RequireAuth = _requirePinCheck.Checked;
            RefreshSecuritySection();
        };

        _pinBadge.Font = new Font("Consolas", 10F, FontStyle.Bold);
        _pinBadge.Margin = new Padding(0, 1, 6, 0);

        StyleSecondaryButton(_regenPinBtn, "↻", 28);
        _regenPinBtn.Height = 26;
        _regenPinBtn.Click += (_, _) =>
        {
            _session.RegeneratePin();
            RefreshSecuritySection();
        };

        row.Controls.Add(_requirePinCheck, 0, 0);
        row.Controls.Add(_pinBadge, 1, 0);
        row.Controls.Add(_regenPinBtn, 2, 0);
        card.Controls.Add(row);
        return card;
    }

    private Panel BuildDisplayCard()
    {
        var card = MakeCard();
        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Width = 344, BackColor = BgCard };

        var headerRow = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Width = 344, BackColor = BgCard };
        headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var sectionTitle = new Label { Text = "VIRTUAL DISPLAY", Font = new Font("Segoe UI Semibold", 8F, FontStyle.Bold), ForeColor = TextSecondary, AutoSize = true };
        _matchedLabel.Font = new Font("Consolas", 8F);
        headerRow.Controls.Add(sectionTitle, 0, 0);
        headerRow.Controls.Add(_matchedLabel, 1, 0);
        stack.Controls.Add(headerRow);

        _autoMatchCheck.Margin = new Padding(0, 6, 0, 6);
        _autoMatchCheck.CheckedChanged += (_, _) => _session.AutoMatchIPad = _autoMatchCheck.Checked;
        stack.Controls.Add(_autoMatchCheck);

        foreach (var preset in DisplayPreset.All)
        {
            _presetCombo.Items.Add(preset);
        }
        _presetCombo.SelectedIndex = 1; // iPad Pro / Air 11"
        _presetCombo.Margin = new Padding(0, 2, 0, 8);
        stack.Controls.Add(_presetCombo);

        var orientRow = MakeSegmentedRow(
            (_orientLandscape, "Landscape", () => { _orientation = DisplayOrientation.Landscape; UpdateSegmentedStyles(); }),
            (_orientPortrait, "Portrait", () => { _orientation = DisplayOrientation.Portrait; UpdateSegmentedStyles(); }));
        orientRow.Margin = new Padding(0, 0, 0, 6);
        stack.Controls.Add(orientRow);

        var codecRow = MakeSegmentedRow(
            (_codecHevc, "HEVC (H.265)", () => { _codec = CodecKind.Hevc; _session.PreferredCodec = _codec; UpdateSegmentedStyles(); }),
            (_codecH264, "H.264", () => { _codec = CodecKind.Avc; _session.PreferredCodec = _codec; UpdateSegmentedStyles(); }));
        codecRow.Margin = new Padding(0, 0, 0, 6);
        stack.Controls.Add(codecRow);

        var profileRow = MakeSegmentedRow(
            (_profAuto, "Auto", () => { _profile = PerformanceProfile.Auto; _session.PerformanceProfile = _profile; UpdateSegmentedStyles(); }),
            (_profLowLat, "Low Latency", () => { _profile = PerformanceProfile.LowLatency; _session.PerformanceProfile = _profile; UpdateSegmentedStyles(); }),
            (_profQuality, "Quality", () => { _profile = PerformanceProfile.Quality; _session.PerformanceProfile = _profile; UpdateSegmentedStyles(); }));
        profileRow.Margin = new Padding(0, 0, 0, 8);
        stack.Controls.Add(profileRow);

        var toggleRow = new FlowLayoutPanel { AutoSize = true, Width = 344, BackColor = BgCard, Margin = new Padding(0) };
        _hiDpiCheck.Margin = new Padding(0, 0, 16, 4);
        _touchCheck.CheckedChanged += (_, _) => _session.TouchInputEnabled = _touchCheck.Checked;
        toggleRow.Controls.AddRange([_hiDpiCheck, _touchCheck]);
        stack.Controls.Add(toggleRow);

        _mirrorCheck.Margin = new Padding(0, 4, 0, 0);
        stack.Controls.Add(_mirrorCheck);

        card.Controls.Add(stack);
        return card;
    }

    private Panel BuildFooterBar()
    {
        var panel = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Width = 368, BackColor = BgWindow, Margin = new Padding(0, 2, 0, 4) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _driverBadge.Font = new Font("Segoe UI", 8F);
        _driverBadge.Margin = new Padding(2, 6, 0, 0);

        var fwBtn = new Button();
        StyleSecondaryButton(fwBtn, "Allow Firewall", 96);
        fwBtn.Margin = new Padding(0, 0, 6, 0);
        fwBtn.Click += (_, _) => AllowFirewallPorts();

        var quitBtn = new Button();
        StyleSecondaryButton(quitBtn, "Quit", 58);
        quitBtn.Click += (_, _) => QuitApp();

        panel.Controls.Add(_driverBadge, 0, 0);
        panel.Controls.Add(fwBtn, 1, 0);
        panel.Controls.Add(quitBtn, 2, 0);
        return panel;
    }

    private void RebuildApprovals(IReadOnlyList<PendingClientRequest> pending)
    {
        _approvalsPanel.Controls.Clear();
        _approvalsPanel.Visible = pending.Count > 0;
        foreach (var req in pending)
        {
            var card = new Panel { Width = 368, AutoSize = true, BackColor = BgWarning, Padding = new Padding(10), Margin = new Padding(0, 0, 0, 6) };
            var row = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Width = 348, BackColor = BgWarning };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));

            var text = new Label
            {
                AutoSize = true,
                ForeColor = TextPrimary,
                Text = $"Allow iPad to connect?\n{req.RemoteAddress} ({req.Mode})"
            };
            var deny = new Button();
            StyleSecondaryButton(deny, "Deny", 52);
            deny.Click += (_, _) => _session.DenyClient(req.Id);

            var allow = new Button();
            StylePrimaryButton(allow, "Allow", BgAccent);
            allow.Width = 56;
            allow.Height = 26;
            allow.Click += (_, _) => _session.ApproveClient(req.Id);

            row.Controls.Add(text, 0, 0);
            row.Controls.Add(deny, 1, 0);
            row.Controls.Add(allow, 2, 0);
            card.Controls.Add(row);
            _approvalsPanel.Controls.Add(card);
        }
    }

    private async Task ToggleRunningAsync()
    {
        if (_session.Streaming)
        {
            _session.StopStreaming();
            RefreshUi();
            return;
        }

        _startStopBtn.Enabled = false;
        _startStopBtn.Text = "Starting…";
        HideError();
        try
        {
            var preset = _presetCombo.SelectedItem as DisplayPreset ?? DisplayPreset.Default;
            var (w, h) = preset.PixelSize(_orientation, _hiDpiCheck.Checked);
            await _session.StartStreamingAsync(new SessionOptions
            {
                MirrorPrimary = _mirrorCheck.Checked,
                AllowHevc = _codec == CodecKind.Hevc,
                PreferredCodec = _codec,
                Width = w,
                Height = h,
                HiDpi = _hiDpiCheck.Checked,
                PerformanceProfile = _profile
            });
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _startStopBtn.Enabled = true;
            RefreshUi();
        }
    }

    private void OnNetworkChanged(NetworkSnapshot snap)
    {
        var hasUsbNow = snap.UsbEndpoint != null;
        if (!_hadUsb && hasUsbNow)
        {
            _connectionUsb = true;
        }
        _hadUsb = hasUsbNow;
        RefreshConnectionSection();
    }

    private void RefreshUi()
    {
        RefreshHeaderAndStats();
        RefreshConnectionSection();
        RefreshSecuritySection();
        UpdateSegmentedStyles();

        var driverOk = _session.DriverInstalled;
        _driverBadge.Text = driverOk ? "● Driver: Ready" : "● Driver: Not Installed";
        _driverBadge.ForeColor = driverOk ? AccentGreen : AccentOrange;
        if (!driverOk && !_session.Streaming)
        {
            _mirrorCheck.Checked = true;
        }

        if (_session.AutoMatchIPad && !string.IsNullOrEmpty(_session.MatchedResolutionLabel))
        {
            _matchedLabel.Text = $"Matched: {_session.MatchedResolutionLabel}";
            _matchedLabel.Visible = true;
        }
        else
        {
            _matchedLabel.Visible = false;
        }
    }

    private void RefreshHeaderAndStats()
    {
        _statusDot.Invalidate();
        StylePrimaryButton(_startStopBtn, _session.Streaming ? "Stop" : "Start", _session.Streaming ? BgDanger : BgAccent);

        var summary = _session.ClientSummary;
        if (_session.Streaming && summary.TotalCount > 0)
        {
            var mode = summary.HevcCount > 0 ? "HEVC" : (summary.AvcCount > 0 ? "H.264" : "HTTP");
            _statusLabel.Text = $"{summary.TotalCount} iPad connected ({mode} • {_session.Stats.Fps:0} FPS)";
            _telemetryLabel.Text = _session.Telemetry.FormattedSummary;
            _telemetryLabel.Visible = true;
        }
        else
        {
            _statusLabel.Text = _session.Status;
            _telemetryLabel.Visible = false;
        }

        if (_session.Fault != null)
        {
            ShowError(_session.Fault.Message);
        }
    }

    private void RefreshConnectionSection()
    {
        UpdateSegmentedStyles();
        var snap = _session.Network;
        var activeUrl = GetActiveUrl(snap);

        _localHostCheck.Visible = !_connectionUsb;
        _httpsHintLabel.Visible = _protocolHttps;

        if (activeUrl == null && _connectionUsb)
        {
            _qrRow.Visible = false;
            _usbHelpBox.Visible = true;
            return;
        }

        _usbHelpBox.Visible = false;
        _qrRow.Visible = true;
        var url = activeUrl ?? $"http://127.0.0.1:{_session.HttpPort}/";
        _linkTitle.Text = _connectionUsb ? "USB Wired Link" : "Wi-Fi Link";
        _urlBox.Text = url;

        if (!_connectionUsb && _preferLocalHostname && snap.WifiEndpoint != null)
        {
            _ipHintLabel.Text = $"IP: {snap.WifiEndpoint.Address}";
            _ipHintLabel.Visible = true;
        }
        else
        {
            _ipHintLabel.Visible = false;
        }

        if (_lastQrUrl != url)
        {
            _lastQrUrl = url;
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data);
            using var stream = new MemoryStream(png.GetGraphic(5));
            _qrBox.Image?.Dispose();
            _qrBox.Image = Image.FromStream(stream);
        }
    }

    private string? GetActiveUrl(NetworkSnapshot snap)
    {
        if (_connectionUsb)
        {
            if (snap.UsbEndpoint == null) return null;
            return _protocolHttps
                ? snap.UsbEndpoint.HttpsUrl(_session.HttpsPort)
                : snap.UsbEndpoint.HttpUrl(_session.HttpPort);
        }

        if (snap.WifiEndpoint == null) return null;
        if (_preferLocalHostname)
        {
            return _protocolHttps
                ? snap.LocalHttpsUrl(_session.HttpsPort)
                : snap.LocalHttpUrl(_session.HttpPort);
        }

        return _protocolHttps
            ? snap.WifiEndpoint.HttpsUrl(_session.HttpsPort)
            : snap.WifiEndpoint.HttpUrl(_session.HttpPort);
    }

    private void RefreshSecuritySection()
    {
        _pinBadge.Text = $"PIN: {_session.PinCode}";
        _pinBadge.Visible = _session.RequireAuth;
        _regenPinBtn.Visible = _session.RequireAuth;
    }

    private void UpdateSegmentedStyles()
    {
        SetSegmentActive(_tabWifi, !_connectionUsb);
        SetSegmentActive(_tabUsb, _connectionUsb);
        SetSegmentActive(_tabHttp, !_protocolHttps);
        SetSegmentActive(_tabHttps, _protocolHttps);
        SetSegmentActive(_orientLandscape, _orientation == DisplayOrientation.Landscape);
        SetSegmentActive(_orientPortrait, _orientation == DisplayOrientation.Portrait);
        SetSegmentActive(_codecHevc, _codec == CodecKind.Hevc);
        SetSegmentActive(_codecH264, _codec == CodecKind.Avc);
        SetSegmentActive(_profAuto, _profile == PerformanceProfile.Auto);
        SetSegmentActive(_profLowLat, _profile == PerformanceProfile.LowLatency);
        SetSegmentActive(_profQuality, _profile == PerformanceProfile.Quality);
    }

    private void AllowFirewallPorts()
    {
        try
        {
            var args = $"-NoProfile -Command \"New-NetFirewallRule -DisplayName 'PadDisplay HTTP' -Direction Inbound -Protocol TCP -LocalPort {_session.HttpPort} -Action Allow -ErrorAction SilentlyContinue; New-NetFirewallRule -DisplayName 'PadDisplay HTTPS' -Direction Inbound -Protocol TCP -LocalPort {_session.HttpsPort} -Action Allow -ErrorAction SilentlyContinue\"";
            Process.Start(new ProcessStartInfo("powershell.exe", args)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex)
        {
            ShowError($"Firewall rule skipped: {ex.Message}");
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void QuitApp()
    {
        _exiting = true;
        _refreshTimer.Stop();
        _tray.Visible = false;
        Close();
    }

    private void ShowError(string msg)
    {
        _errorLabel.Text = msg;
        _errorLabel.Visible = !string.IsNullOrWhiteSpace(msg);
    }

    private void HideError() => _errorLabel.Visible = false;

    private void SafeInvoke(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch { /* closing */ }
    }

    private static Panel MakeCard() => new()
    {
        Width = 368,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        BackColor = BgCard,
        Padding = new Padding(12),
        Margin = new Padding(0, 0, 0, 8)
    };

    private static TableLayoutPanel MakeSegmentedRow(params (Button Btn, string Text, Action OnClick)[] items)
    {
        var row = new TableLayoutPanel
        {
            ColumnCount = items.Length,
            RowCount = 1,
            Width = 344,
            Height = 28,
            BackColor = BgControl,
            Margin = new Padding(0)
        };
        for (var i = 0; i < items.Length; i++)
        {
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / items.Length));
            var (btn, text, onClick) = items[i];
            btn.Text = text;
            btn.Dock = DockStyle.Fill;
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 0;
            btn.Font = new Font("Segoe UI Semibold", 8.5F);
            btn.Margin = new Padding(2);
            btn.Click += (_, _) => onClick();
            row.Controls.Add(btn, i, 0);
        }
        return row;
    }

    private static void SetSegmentActive(Button btn, bool active)
    {
        btn.BackColor = active ? BgAccent : BgControl;
        btn.ForeColor = active ? Color.White : TextSecondary;
    }

    private static void StylePrimaryButton(Button btn, string text, Color bg)
    {
        btn.Text = text;
        btn.BackColor = bg;
        btn.ForeColor = Color.White;
        btn.FlatStyle = FlatStyle.Flat;
        btn.FlatAppearance.BorderSize = 0;
        btn.Font = new Font("Segoe UI Semibold", 9F);
    }

    private static void StyleSecondaryButton(Button btn, string text, int width)
    {
        btn.Text = text;
        btn.Width = width;
        btn.Height = 26;
        btn.BackColor = BgControl;
        btn.ForeColor = TextPrimary;
        btn.FlatStyle = FlatStyle.Flat;
        btn.FlatAppearance.BorderColor = Color.FromArgb(68, 68, 78);
        btn.FlatAppearance.BorderSize = 1;
        btn.Font = new Font("Segoe UI", 8.5F);
    }

    private static Icon LoadAppIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(path))
        {
            try { return new Icon(path); } catch { /* fallback */ }
        }
        return SystemIcons.Application;
    }

    private static void EnableDarkTitleBar(IntPtr hwnd)
    {
        try
        {
            var value = 1;
            DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int));
        }
        catch { /* older Windows */ }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
