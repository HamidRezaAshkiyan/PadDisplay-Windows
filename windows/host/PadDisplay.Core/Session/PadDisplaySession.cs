namespace PadDisplay.Core;

public sealed class SessionOptions
{
    public bool MirrorPrimary { get; init; }
    public bool AllowHevc { get; init; } = true;
    public CodecKind PreferredCodec { get; init; } = CodecKind.Hevc;
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public int RefreshHz { get; init; } = 60;
}

public sealed class PadDisplaySession : IDisposable
{
    private readonly ViewerServer _server;
    private readonly DesktopPump _pump = new();
    private readonly DriverControl _driver = new();
    private MdnsAnnouncer? _mdns;
    private PixelRect _bounds;
    private MonitorDesc _monitor;
    private readonly List<ViewerClient> _pendingWelcome = [];
    private long _lastStats;
    private byte[]? _lastKey;
    private bool _streaming;
    private string? _status;

    public PadDisplaySession(string webRoot)
    {
        _server = new ViewerServer(webRoot);
        _server.Hello += OnHello;
        _server.Input += message => PointerInjector.Apply(message, _bounds);
        _server.KeyframeRequested += () => _pump.RequestKeyframe();
        _pump.Frame += OnFrame;
        _pump.Cursor += OnCursor;
    }

    public event Action? Changed;

    public string Status => _status ?? "Idle";
    public bool LanEnabled => _server.LanEnabled;
    public bool Streaming => _streaming;
    public IReadOnlyList<HostEndpoint> Endpoints { get; private set; } = [];
    public HostEndpoint? BestEndpoint { get; private set; }
    public CaptureStats Stats => _pump.Stats;
    public int Clients => _server.ClientCount;
    public string? CodecString => _pump.CodecString;
    public Exception? Fault => _pump.Fault;

    public void StartServer()
    {
        Endpoints = EndpointCatalog.List();
        BestEndpoint = EndpointCatalog.Best(Endpoints);
        _server.Start();
        try
        {
            _mdns = new MdnsAnnouncer(Endpoints.Select(e => e.Address));
        }
        catch
        {
            _mdns = null;
        }
        SetStatus(_server.LanEnabled
            ? $"Listening on port {Protocol.Port}"
            : $"Listening on localhost only. Run scripts\\register-urlacl.ps1 as administrator for Wi-Fi and USB.");
    }

    public async Task StartStreamingAsync(SessionOptions options, CancellationToken cancellationToken = default)
    {
        MonitorDesc monitor;
        if (options.MirrorPrimary)
        {
            monitor = MonitorLocator.Primary();
        }
        else
        {
            if (!_driver.TryOpen(out var error))
            {
                throw new InvalidOperationException(error);
            }
            await WaitForAdapter(cancellationToken);
            var presentBefore = MonitorLocator.Enumerate().Select(item => item.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _driver.SetModeAndArrive(options.Width, options.Height, options.RefreshHz);
            monitor = await WaitForMonitor(presentBefore, cancellationToken);
        }

        _bounds = monitor.Bounds;
        _monitor = monitor;
        _pump.Start(monitor, options.PreferredCodec, options.AllowHevc);
        _streaming = true;
        SetStatus(options.MirrorPrimary
            ? $"Mirroring {monitor.DeviceName} {monitor.Bounds.Width}x{monitor.Bounds.Height}"
            : $"Extended display {monitor.Bounds.Width}x{monitor.Bounds.Height}");
    }

    public void StopStreaming()
    {
        _pump.Stop();
        _streaming = false;
        try { _driver.DepartMonitor(); } catch { /* driver may be absent in mirror mode */ }
        SetStatus("Stream stopped");
    }

    public void Dispose()
    {
        StopStreaming();
        _mdns?.Dispose();
        _server.Dispose();
        _pump.Dispose();
    }

    private async Task WaitForAdapter(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 30; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_driver.TryStatus(out _, out var ready, out _, out _) && ready)
            {
                return;
            }
            await Task.Delay(100, cancellationToken);
        }
        throw new TimeoutException("The PadDisplay display adapter is not ready. Reinstall the driver and confirm test signing is on.");
    }

    private async Task<MonitorDesc> WaitForMonitor(IReadOnlySet<string> presentBefore, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 40; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MonitorLocator.TryFindArrived(presentBefore, out var monitor))
            {
                return monitor;
            }
            await Task.Delay(250, cancellationToken);
        }
        throw new TimeoutException("The PadDisplay monitor did not appear. Confirm the driver is installed and test signing is on.");
    }

    private void OnHello(ViewerClient client, ClientHello hello)
    {
        if (_streaming && _pump.Width > 0 && _pump.Codec == CodecKind.Hevc && !Wants(hello, CodecKind.Hevc) && Wants(hello, CodecKind.Avc))
        {
            lock (_pendingWelcome)
            {
                _pendingWelcome.Clear();
            }
            _pump.Start(_monitor, CodecKind.Avc, allowHevc: false);
        }

        _pump.RequestKeyframe();
        if (_pump.Description == null || _pump.CodecString == null)
        {
            lock (_pendingWelcome)
            {
                _pendingWelcome.Add(client);
            }
            return;
        }
        SendWelcome(client);
    }

    private void OnFrame(EncodedAccessUnit unit)
    {
        if (unit.Description != null)
        {
            List<ViewerClient> pending;
            lock (_pendingWelcome)
            {
                pending = _pendingWelcome.ToList();
                _pendingWelcome.Clear();
            }
            foreach (var client in pending)
            {
                SendWelcome(client);
            }
        }

        var payload = Frames.Video(unit.Keyframe, unit.TimestampUnixMs, unit.AnnexB);
        if (unit.Keyframe)
        {
            _lastKey = payload;
        }
        _server.Broadcast(payload);
        var now = Environment.TickCount64;
        if (now - _lastStats > 500)
        {
            _lastStats = now;
            var stats = _pump.Stats;
            var message = new StatsMessage
            {
                EncodeMs = stats.EncodeMilliseconds,
                CaptureMs = stats.CaptureMilliseconds,
                QueueDepth = stats.QueueDepth,
                Fps = stats.Fps,
                Codec = _pump.CodecString ?? stats.Codec.ToString().ToLowerInvariant(),
                BitrateKbps = stats.Bitrate / 1000,
                Dropped = stats.Dropped + _server.DroppedFrames,
                Hardware = stats.Hardware,
                Width = stats.Width,
                Height = stats.Height
            };
            _server.Broadcast(Frames.Control(MessageType.Stats, JsonMessages.Write(message)));
        }
    }

    private void OnCursor(CursorPacket cursor)
    {
        _server.Broadcast(Frames.Cursor(cursor.X, cursor.Y, cursor.HotX, cursor.HotY, cursor.Visible, cursor.Rgba, cursor.Width, cursor.Height));
    }

    private void SendWelcome(ViewerClient client)
    {
        var welcome = new WelcomeMessage
        {
            Codec = _pump.CodecString ?? "avc1.640028",
            CodecFamily = _pump.Codec == CodecKind.Hevc ? "hevc" : "avc",
            Width = _pump.Width,
            Height = _pump.Height,
            Description = _pump.Description == null ? null : Convert.ToBase64String(_pump.Description),
            Hardware = _pump.Hardware
        };
        client.Welcomed = true;
        client.Enqueue(Frames.Control(MessageType.Welcome, JsonMessages.Write(welcome)));
        var key = _lastKey;
        if (key != null)
        {
            client.Enqueue(key);
        }
    }

    private static bool Wants(ClientHello hello, CodecKind codec) =>
        hello.Codecs.Any(name => Protocol.ParseCodec(name) == codec);

    private void SetStatus(string status)
    {
        _status = status;
        Changed?.Invoke();
    }
}
