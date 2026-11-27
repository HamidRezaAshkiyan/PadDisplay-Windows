namespace PadDisplay.Core;

public sealed class SessionOptions
{
    public bool MirrorPrimary { get; init; }
    public bool AllowHevc { get; init; } = true;
    public CodecKind PreferredCodec { get; init; } = CodecKind.Hevc;
    public int Width { get; init; } = 1194;
    public int Height { get; init; } = 834;
    public int RefreshHz { get; init; } = 60;
    public bool HiDpi { get; init; }
    public PerformanceProfile PerformanceProfile { get; init; } = PerformanceProfile.Auto;
}

public sealed class PadDisplaySession : IDisposable
{
    private readonly ViewerServer _server;
    private readonly DesktopPump _pump = new();
    private readonly DriverControl _driver = new();
    private readonly NetworkMonitor _networkMonitor;
    private MdnsAnnouncer? _mdns;
    private PixelRect _bounds;
    private MonitorDesc _monitor;
    private readonly List<ViewerClient> _pendingWelcome = [];
    private long _lastStats;
    private byte[]? _lastKey;
    private bool _streaming;
    private bool _mirrorMode;
    private bool _hiDpi;
    private bool _touchInputEnabled = true;
    private bool _autoMatchIPad = true;
    private PerformanceProfile _performanceProfile = PerformanceProfile.Auto;
    private CodecKind _preferredCodec = CodecKind.Hevc;
    private bool _autoCongested;
    private long _lastObservedDrops;
    private int _cleanTelemetryTicks;
    private ClientDisplayMetrics? _lastAppliedMetrics;
    private string? _status;
    private int _resizing;

    public PadDisplaySession(string webRoot, CertManager? certManager = null)
    {
        _server = new ViewerServer(webRoot, certManager: certManager);
        _server.Hello += OnHello;
        _server.ClientAuthorized += OnClientAuthorized;
        _server.ClientsChanged += OnClientsChanged;
        _server.PendingApprovalsChanged += list => PendingApprovalsChanged?.Invoke(list);
        _server.Input += message =>
        {
            if (_touchInputEnabled)
            {
                PointerInjector.Apply(message, _bounds);
            }
        };
        _server.DisplayMetricsReceived += OnClientDisplayMetrics;
        _server.KeyframeRequested += () => _pump.RequestKeyframe();
        _server.TelemetryUpdated += OnTelemetryUpdated;
        _server.Log += msg => Log?.Invoke(msg);

        _pump.Frame += OnFrame;
        _pump.JpegFrame += OnJpegFrame;
        _pump.Cursor += OnCursor;

        Network = EndpointCatalog.CurrentSnapshot();
        _networkMonitor = new NetworkMonitor(OnNetworkChanged);
    }

    public event Action? Changed;
    public event Action<NetworkSnapshot>? NetworkChanged;
    public event Action<IReadOnlyList<PendingClientRequest>>? PendingApprovalsChanged;
    public event Action<StreamTelemetry>? TelemetryUpdated;
    public event Action<string>? Log;

    public string Status => _status ?? "Stopped";
    public bool LanEnabled => _server.LanEnabled;
    public bool HttpsRunning => _server.HttpsRunning;
    public int HttpPort => _server.HttpPort;
    public int HttpsPort => _server.HttpsPort;
    public bool Streaming => _streaming;
    public bool MirrorMode => _mirrorMode;
    public bool DriverInstalled => _driver.TryOpen(out _);
    public NetworkSnapshot Network { get; private set; }
    public IReadOnlyList<HostEndpoint> Endpoints => Network.AllEndpoints;
    public HostEndpoint? BestEndpoint => EndpointCatalog.Best(Network.AllEndpoints);
    public CaptureStats Stats => _pump.Stats;
    public StreamTelemetry Telemetry { get; private set; }
    public ServerClientSummary ClientSummary => _server.ClientSummary;
    public int Clients => _server.ClientCount;
    public string? CodecString => _pump.CodecString;
    public string? MatchedResolutionLabel { get; private set; }
    public Exception? Fault => _pump.Fault;
    public IReadOnlyList<PendingClientRequest> PendingApprovals => _server.PendingApprovals;

    public bool RequireAuth
    {
        get => _server.RequireAuth;
        set
        {
            _server.UpdateSecurity(value, _server.PinCode);
            Changed?.Invoke();
        }
    }

    public string PinCode => _server.PinCode;

    public bool TouchInputEnabled
    {
        get => _touchInputEnabled;
        set
        {
            _touchInputEnabled = value;
            Changed?.Invoke();
        }
    }

    public bool AutoMatchIPad
    {
        get => _autoMatchIPad;
        set
        {
            _autoMatchIPad = value;
            Changed?.Invoke();
        }
    }

    public PerformanceProfile PerformanceProfile
    {
        get => _performanceProfile;
        set
        {
            _performanceProfile = value;
            _autoCongested = false;
            _cleanTelemetryTicks = 0;
            ApplyPerformanceProfile();
            Changed?.Invoke();
        }
    }

    public CodecKind PreferredCodec
    {
        get => _preferredCodec;
        set
        {
            _preferredCodec = value;
            _server.UpdatePreferredCodec(value);
            Changed?.Invoke();
        }
    }

    public string RegeneratePin()
    {
        var pin = ViewerServer.GeneratePin();
        _server.UpdateSecurity(_server.RequireAuth, pin);
        Changed?.Invoke();
        return pin;
    }

    public void ApproveClient(Guid id) => _server.ApproveClient(id);
    public void DenyClient(Guid id) => _server.DenyClient(id);

    public void StartServer()
    {
        Network = EndpointCatalog.CurrentSnapshot();
        _server.Start(Network.AllIps, [Network.LocalHostname, "paddisplay.local"]);
        StartMdns(Network);
        SetStatus(_server.HttpsRunning
            ? $"Ready — HTTP :{HttpPort} & HTTPS :{HttpsPort}"
            : $"Ready — HTTP :{HttpPort}");
    }

    public async Task StartStreamingAsync(SessionOptions options, CancellationToken cancellationToken = default)
    {
        _mirrorMode = options.MirrorPrimary;
        _hiDpi = options.HiDpi;
        _preferredCodec = options.PreferredCodec;
        _performanceProfile = options.PerformanceProfile;
        _server.UpdatePreferredCodec(options.PreferredCodec);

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
        _server.UpdateDisplaySize(monitor.Bounds.Width, monitor.Bounds.Height);
        var tuning = ResolveTuning();
        _pump.UpdateDemand(ComputeDemand());
        _pump.Start(monitor, options.PreferredCodec, options.AllowHevc, tuning);
        _streaming = true;
        SetStatus(options.MirrorPrimary
            ? $"Mirroring {monitor.Bounds.Width}×{monitor.Bounds.Height}"
            : $"Extended display {monitor.Bounds.Width}×{monitor.Bounds.Height}");
    }

    public void StopStreaming()
    {
        _pump.Stop();
        _streaming = false;
        _lastKey = null;
        _lastAppliedMetrics = null;
        MatchedResolutionLabel = null;
        _autoCongested = false;
        _lastObservedDrops = 0;
        _cleanTelemetryTicks = 0;
        try { _driver.DepartMonitor(); } catch { /* driver may be absent in mirror mode */ }
        SetStatus("Stopped");
    }

    public void Dispose()
    {
        StopStreaming();
        _networkMonitor.Dispose();
        _mdns?.Dispose();
        _server.Dispose();
        _pump.Dispose();
    }

    private void OnNetworkChanged(NetworkSnapshot snapshot)
    {
        Network = snapshot;
        StartMdns(snapshot);
        ApplyPerformanceProfile();
        NetworkChanged?.Invoke(snapshot);
        Changed?.Invoke();
    }

    private void StartMdns(NetworkSnapshot snapshot)
    {
        try
        {
            _mdns?.Dispose();
            _mdns = new MdnsAnnouncer(snapshot.AllIps);
        }
        catch
        {
            _mdns = null;
        }
    }

    private void OnClientsChanged(ServerClientSummary summary)
    {
        _pump.UpdateDemand(ComputeDemand());
        Changed?.Invoke();
    }

    private CaptureDemand ComputeDemand()
    {
        var summary = _server.ClientSummary;
        return new CaptureDemand(
            NeedsVideo: summary.VideoCount > 0,
            NeedsJpeg: summary.JpegCount > 0);
    }

    private void OnClientAuthorized(ViewerClient client)
    {
        if (!_streaming) return;
        _pump.RequestKeyframe();
        if (client.Mode == ClientStreamMode.Jpeg)
        {
            return;
        }
        if (_pump.Description == null || _pump.CodecString == null)
        {
            lock (_pendingWelcome)
            {
                if (!_pendingWelcome.Contains(client))
                {
                    _pendingWelcome.Add(client);
                }
            }
            return;
        }
        SendWelcome(client);
    }

    private void OnHello(ViewerClient client, ClientHello hello)
    {
        if (hello.ViewportWidth > 0 && hello.ViewportHeight > 0)
        {
            OnClientDisplayMetrics(new ClientDisplayMetrics(hello.ViewportWidth, hello.ViewportHeight, hello.DevicePixelRatio));
        }

        if (client.Mode == ClientStreamMode.Jpeg)
        {
            _pump.UpdateDemand(ComputeDemand());
            _pump.RequestKeyframe();
            return;
        }

        if (_streaming && _pump.Width > 0 && _pump.Codec == CodecKind.Hevc && !Wants(hello, CodecKind.Hevc) && Wants(hello, CodecKind.Avc))
        {
            lock (_pendingWelcome)
            {
                _pendingWelcome.Clear();
            }
            _pump.Start(_monitor, CodecKind.Avc, allowHevc: false, ResolveTuning());
        }

        _pump.UpdateDemand(ComputeDemand());
        _pump.RequestKeyframe();
        if (_pump.Description == null || _pump.CodecString == null)
        {
            lock (_pendingWelcome)
            {
                if (!_pendingWelcome.Contains(client))
                {
                    _pendingWelcome.Add(client);
                }
            }
            return;
        }
        SendWelcome(client);
    }

    private void OnClientDisplayMetrics(ClientDisplayMetrics metrics)
    {
        if (!_autoMatchIPad || !_streaming || _mirrorMode) return;
        if (_lastAppliedMetrics.HasValue && _lastAppliedMetrics.Value == metrics) return;

        var geo = metrics.ResolvedGeometry(_hiDpi);
        if (geo.PixelWidth == _bounds.Width && geo.PixelHeight == _bounds.Height)
        {
            _lastAppliedMetrics = metrics;
            MatchedResolutionLabel = $"{geo.LogicalWidth}×{geo.LogicalHeight}";
            Changed?.Invoke();
            return;
        }

        if (Interlocked.Exchange(ref _resizing, 1) == 1) return;
        _lastAppliedMetrics = metrics;
        MatchedResolutionLabel = $"{geo.LogicalWidth}×{geo.LogicalHeight}";
        Changed?.Invoke();

        _ = Task.Run(async () =>
        {
            try
            {
                _pump.Stop();
                _driver.DepartMonitor();
                await Task.Delay(150);
                var presentBefore = MonitorLocator.Enumerate().Select(m => m.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _driver.SetModeAndArrive(geo.PixelWidth, geo.PixelHeight, 60);
                var monitor = await WaitForMonitor(presentBefore, CancellationToken.None);
                _bounds = monitor.Bounds;
                _monitor = monitor;
                _server.UpdateDisplaySize(monitor.Bounds.Width, monitor.Bounds.Height);
                _pump.UpdateDemand(ComputeDemand());
                _pump.Start(monitor, _preferredCodec, _preferredCodec == CodecKind.Hevc, ResolveTuning());
                SetStatus($"Extended display {monitor.Bounds.Width}×{monitor.Bounds.Height}");
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Auto-match resize failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _resizing, 0);
            }
        });
    }

    private void OnFrame(EncodedAccessUnit unit)
    {
        _server.UpdateEncodeLatency(unit.EncodeMilliseconds);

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
        _server.BroadcastVideo(payload);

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

    private void OnJpegFrame(byte[] jpegBytes)
    {
        _server.UpdateEncodeLatency(_pump.Stats.EncodeMilliseconds);
        var payload = Frames.Jpeg(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), jpegBytes);
        _server.BroadcastJpeg(payload);
    }

    private void OnCursor(CursorPacket cursor)
    {
        _server.Broadcast(Frames.Cursor(cursor.X, cursor.Y, cursor.HotX, cursor.HotY, cursor.Visible, cursor.Rgba, cursor.Width, cursor.Height));
    }

    private void OnTelemetryUpdated(StreamTelemetry telemetry)
    {
        Telemetry = telemetry;
        EvaluateAutoPerformance(telemetry);
        TelemetryUpdated?.Invoke(telemetry);
    }

    private void EvaluateAutoPerformance(StreamTelemetry stats)
    {
        if (_performanceProfile != PerformanceProfile.Auto || !_streaming || Clients == 0)
        {
            _lastObservedDrops = stats.DroppedFrames;
            return;
        }

        var deltaDrops = Math.Max(0, stats.DroppedFrames - _lastObservedDrops);
        _lastObservedDrops = stats.DroppedFrames;

        var congestedNow = deltaDrops >= 3 || stats.LatencyMs > 35.0;
        if (congestedNow)
        {
            _cleanTelemetryTicks = 0;
            if (!_autoCongested)
            {
                _autoCongested = true;
                ApplyPerformanceProfile();
            }
        }
        else if (_autoCongested)
        {
            _cleanTelemetryTicks++;
            if (_cleanTelemetryTicks >= 8)
            {
                _autoCongested = false;
                _cleanTelemetryTicks = 0;
                ApplyPerformanceProfile();
            }
        }
    }

    private PerformanceTuning ResolveTuning() =>
        PerformanceTuning.Resolve(_performanceProfile, Network.UsbEndpoint != null, _autoCongested);

    private void ApplyPerformanceProfile() => _pump.ApplyTuning(ResolveTuning());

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

    private static bool Wants(ClientHello hello, CodecKind codec) =>
        hello.Codecs.Any(name => Protocol.ParseCodec(name) == codec);

    private void SetStatus(string status)
    {
        _status = status;
        Changed?.Invoke();
    }
}
