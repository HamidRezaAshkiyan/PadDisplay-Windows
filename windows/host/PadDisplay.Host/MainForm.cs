using QRCoder;

namespace PadDisplay.Host;

internal sealed class MainForm : Form
{
    private readonly PadDisplay.Core.PadDisplaySession _session;
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(520, 0) };
    private readonly Label _stats = new() { AutoSize = true, MaximumSize = new Size(520, 0) };
    private readonly TextBox _url = new() { ReadOnly = true, Width = 360 };
    private readonly PictureBox _qr = new() { Width = 180, Height = 180, SizeMode = PictureBoxSizeMode.Zoom };
    private readonly ComboBox _mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    private readonly CheckBox _mirror = new() { Text = "Mirror primary (test without the driver)", AutoSize = true };
    private readonly CheckBox _h264 = new() { Text = "Prefer H.264", AutoSize = true };

    public MainForm()
    {
        Text = "PadDisplay";
        Width = 760;
        Height = 520;
        StartPosition = FormStartPosition.CenterScreen;
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _session = new PadDisplay.Core.PadDisplaySession(root);
        _session.Changed += () => BeginInvoke(RefreshView);
        _mode.Items.AddRange(["1920x1080", "2360x1640", "2388x1668", "2732x2048", "2048x1536", "2224x1668"]);
        _mode.SelectedIndex = 0;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
        var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        stack.Controls.Add(new Label { Text = "PadDisplay", Font = new Font(Font.FontFamily, 18, FontStyle.Bold), AutoSize = true });
        stack.Controls.Add(_status);
        stack.Controls.Add(_url);
        var copy = new Button { Text = "Copy URL", AutoSize = true };
        copy.Click += (_, _) => { Clipboard.SetText(_url.Text); };
        var open = new Button { Text = "Open viewer", AutoSize = true };
        open.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_url.Text) { UseShellExecute = true });
        var row = new FlowLayoutPanel { AutoSize = true };
        row.Controls.Add(copy);
        row.Controls.Add(open);
        stack.Controls.Add(row);
        stack.Controls.Add(_mode);
        stack.Controls.Add(_mirror);
        stack.Controls.Add(_h264);
        var start = new Button { Text = "Start extended display", AutoSize = true };
        start.Click += async (_, _) => await StartAsync();
        var stop = new Button { Text = "Stop", AutoSize = true };
        stop.Click += (_, _) => _session.StopStreaming();
        var actions = new FlowLayoutPanel { AutoSize = true };
        actions.Controls.Add(start);
        actions.Controls.Add(stop);
        stack.Controls.Add(actions);
        stack.Controls.Add(_stats);
        layout.Controls.Add(stack, 0, 0);
        layout.Controls.Add(_qr, 1, 0);
        Controls.Add(layout);

        var tray = new NotifyIcon { Text = "PadDisplay", Visible = true, Icon = SystemIcons.Application };
        tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Show", null, (_, _) => Show());
        menu.Items.Add("Exit", null, (_, _) => { tray.Visible = false; Close(); });
        tray.ContextMenuStrip = menu;
        FormClosed += (_, _) => { tray.Visible = false; _session.Dispose(); };

        Shown += (_, _) =>
        {
            _session.StartServer();
            RefreshView();
            var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (_, _) => RefreshStats();
            timer.Start();
        };
    }

    private async Task StartAsync()
    {
        try
        {
            var parts = _mode.SelectedItem?.ToString()?.Split('x') ?? ["1920", "1080"];
            await _session.StartStreamingAsync(new PadDisplay.Core.SessionOptions
            {
                MirrorPrimary = _mirror.Checked,
                AllowHevc = !_h264.Checked,
                PreferredCodec = _h264.Checked ? PadDisplay.Core.CodecKind.Avc : PadDisplay.Core.CodecKind.Hevc,
                Width = int.Parse(parts[0]),
                Height = int.Parse(parts[1])
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "PadDisplay");
        }
    }

    private void RefreshView()
    {
        _status.Text = _session.Status;
        var best = _session.BestEndpoint?.Url ?? $"http://127.0.0.1:{PadDisplay.Core.Protocol.Port}/";
        _url.Text = best;
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(best, QRCodeGenerator.ECCLevel.Q);
        var png = new PngByteQRCode(data);
        using var stream = new MemoryStream(png.GetGraphic(4));
        _qr.Image?.Dispose();
        _qr.Image = Image.FromStream(stream);
    }

    private void RefreshStats()
    {
        var stats = _session.Stats;
        _stats.Text =
            $"{stats.Width}x{stats.Height}  {stats.Codec}  {(stats.Hardware ? "hardware" : "software")}  " +
            $"{(stats.GpuInput ? "gpu" : "cpu")} convert\n" +
            $"{stats.Fps:0} fps  encode {stats.EncodeMilliseconds:0.0} ms  capture {stats.CaptureMilliseconds:0.0} ms  " +
            $"dropped {stats.Dropped}  clients {_session.Clients}\n" +
            (_session.Fault == null ? "" : _session.Fault.Message + "\n") +
            string.Join("\n", _session.Endpoints.Select(e => $"{e.Kind}: {e.Url}"));
    }
}
