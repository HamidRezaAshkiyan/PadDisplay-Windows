using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace PadDisplay.Core;

public sealed class ViewerServer : IDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly string _root;
    private readonly CertManager _certManager;
    private readonly int _httpPort;
    private readonly int _httpsPort;
    private readonly List<ViewerClient> _clients = [];
    private readonly Dictionary<Guid, PendingClientRequest> _pendingApprovals = [];
    private readonly object _gate = new();

    private TcpListener? _httpListener;
    private TcpListener? _httpsListener;
    private X509Certificate2? _serverCert;
    private CancellationTokenSource? _cancel;

    private bool _requireAuth = true;
    private string _pinCode = GeneratePin();
    private int _displayWidth = 1194;
    private int _displayHeight = 834;
    private CodecKind _preferredCodec = CodecKind.Hevc;

    private long _bytesSentInWindow;
    private long _lastTelemetryTick = Environment.TickCount64;
    private double _latestBitrateMbps;
    private double _latestLatencyMs;
    private double _latestEncodeMs;
    private long _droppedFramesTotal;

    public ViewerServer(
        string webRoot,
        int? httpPort = null,
        int? httpsPort = null,
        CertManager? certManager = null)
    {
        _root = webRoot;
        _httpPort = httpPort ?? Protocol.HttpPort;
        _httpsPort = httpsPort ?? Protocol.HttpsPort;
        _certManager = certManager ?? new CertManager();
    }

    public event Action<ViewerClient, ClientHello>? Hello;
    public event Action<ViewerClient>? ClientAuthorized;
    public event Action<ServerClientSummary>? ClientsChanged;
    public event Action<IReadOnlyList<PendingClientRequest>>? PendingApprovalsChanged;
    public event Action<InputMessage>? Input;
    public event Action<ClientDisplayMetrics>? DisplayMetricsReceived;
    public event Action? KeyframeRequested;
    public event Action<StreamTelemetry>? TelemetryUpdated;
    public event Action<string>? Log;

    public int HttpPort => _httpPort;
    public int HttpsPort => _httpsPort;
    public bool LanEnabled { get; private set; }
    public bool HttpsRunning { get; private set; }
    public int ClientCount { get { lock (_gate) return _clients.Count(c => c.IsAuthorized); } }
    public long DroppedFrames { get { lock (_gate) return _droppedFramesTotal + _clients.Sum(c => c.Dropped); } }
    public bool RequireAuth { get { lock (_gate) return _requireAuth; } }
    public string PinCode { get { lock (_gate) return _pinCode; } }

    public ServerClientSummary ClientSummary
    {
        get
        {
            lock (_gate)
            {
                var hevc = 0;
                var avc = 0;
                var jpeg = 0;
                foreach (var c in _clients)
                {
                    if (!c.IsAuthorized) continue;
                    switch (c.Mode)
                    {
                        case ClientStreamMode.Hevc: hevc++; break;
                        case ClientStreamMode.Avc: avc++; break;
                        case ClientStreamMode.Jpeg: jpeg++; break;
                    }
                }
                return new ServerClientSummary(hevc, avc, jpeg);
            }
        }
    }

    public IReadOnlyList<PendingClientRequest> PendingApprovals
    {
        get { lock (_gate) return _pendingApprovals.Values.ToArray(); }
    }

    public static string GeneratePin() =>
        RandomNumberGenerator.GetInt32(0, 10000).ToString("D4", CultureInfo.InvariantCulture);

    public static bool VerifyPin(string? candidate, string expected) =>
        !string.IsNullOrEmpty(expected) &&
        string.Equals(candidate?.Trim(), expected, StringComparison.Ordinal);

    public void UpdateSecurity(bool requireAuth, string pinCode)
    {
        lock (_gate)
        {
            _requireAuth = requireAuth;
            _pinCode = pinCode;
        }
    }

    public void UpdateDisplaySize(int width, int height)
    {
        lock (_gate)
        {
            _displayWidth = width;
            _displayHeight = height;
        }
    }

    public void UpdatePreferredCodec(CodecKind codec)
    {
        lock (_gate)
        {
            _preferredCodec = codec;
        }
    }

    public void UpdateEncodeLatency(double encodeMs)
    {
        lock (_gate)
        {
            _latestEncodeMs = encodeMs;
        }
    }

    public void ApproveClient(Guid id)
    {
        ViewerClient? target = null;
        var changed = false;
        lock (_gate)
        {
            changed = _pendingApprovals.Remove(id);
            target = _clients.FirstOrDefault(c => c.Id == id);
        }
        if (changed)
        {
            PendingApprovalsChanged?.Invoke(PendingApprovals);
        }
        if (target != null)
        {
            AuthorizeClient(target);
        }
    }

    public void DenyClient(Guid id)
    {
        ViewerClient? target = null;
        var changed = false;
        lock (_gate)
        {
            changed = _pendingApprovals.Remove(id);
            target = _clients.FirstOrDefault(c => c.Id == id);
        }
        if (changed)
        {
            PendingApprovalsChanged?.Invoke(PendingApprovals);
        }
        if (target != null)
        {
            target.EnqueueText("{\"cmd\":\"authDenied\"}");
            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                target.Dispose();
            });
        }
    }

    public void Start(IEnumerable<string>? ips = null, IEnumerable<string>? hostnames = null)
    {
        Stop();

        var http = new TcpListener(IPAddress.Any, _httpPort);
        try
        {
            http.Start();
        }
        catch (SocketException)
        {
            throw new InvalidOperationException($"HTTP port {_httpPort} is already in use.");
        }

        _httpListener = http;
        LanEnabled = true;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        _ = Task.Run(() => AcceptLoop(http, isTls: false, token), token);

        if (_httpsPort > 0)
        {
            try
            {
                var snap = EndpointCatalog.CurrentSnapshot();
                var certIps = ips ?? snap.AllIps;
                var certHosts = hostnames ?? [snap.LocalHostname, "paddisplay.local"];
                _serverCert = _certManager.EnsureServerCertificate(certIps, certHosts);

                var https = new TcpListener(IPAddress.Any, _httpsPort);
                https.Start();
                _httpsListener = https;
                HttpsRunning = true;
                _ = Task.Run(() => AcceptLoop(https, isTls: true, token), token);
            }
            catch (Exception ex)
            {
                HttpsRunning = false;
                Log?.Invoke($"HTTPS disabled (HTTP still active): {ex.Message}");
            }
        }
    }

    public void Stop()
    {
        _cancel?.Cancel();
        try { _httpListener?.Stop(); } catch { /* stopped */ }
        try { _httpsListener?.Stop(); } catch { /* stopped */ }
        _httpListener = null;
        _httpsListener = null;
        HttpsRunning = false;

        List<ViewerClient> existing;
        lock (_gate)
        {
            existing = _clients.ToList();
            _clients.Clear();
            _pendingApprovals.Clear();
            _bytesSentInWindow = 0;
            _latestBitrateMbps = 0;
            _latestLatencyMs = 0;
            _latestEncodeMs = 0;
            _droppedFramesTotal = 0;
        }
        foreach (var c in existing)
        {
            c.Dispose();
        }
        _serverCert?.Dispose();
        _serverCert = null;

        PendingApprovalsChanged?.Invoke([]);
        ClientsChanged?.Invoke(default);
    }

    public void Send(ViewerClient client, byte[] payload) => client.Enqueue(payload);

    public void BroadcastVideo(byte[] payload)
    {
        List<ViewerClient> targets;
        lock (_gate)
        {
            targets = _clients.Where(c => c.IsAuthorized && c.Mode is ClientStreamMode.Hevc or ClientStreamMode.Avc).ToList();
        }
        foreach (var client in targets)
        {
            client.Enqueue(payload);
        }
    }

    public void BroadcastJpeg(byte[] payload)
    {
        List<ViewerClient> targets;
        lock (_gate)
        {
            targets = _clients.Where(c => c.IsAuthorized && c.Mode == ClientStreamMode.Jpeg).ToList();
        }
        foreach (var client in targets)
        {
            client.Enqueue(payload);
        }
    }

    public void Broadcast(byte[] payload)
    {
        List<ViewerClient> targets;
        lock (_gate)
        {
            targets = _clients.Where(c => c.IsAuthorized).ToList();
        }
        foreach (var client in targets)
        {
            client.Enqueue(payload);
        }
    }

    public void Dispose()
    {
        Stop();
        _cancel?.Dispose();
    }

    private async Task AcceptLoop(TcpListener listener, bool isTls, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(token);
                tcp.NoDelay = true;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                try { await Task.Delay(150, token); } catch (OperationCanceledException) { return; }
                continue;
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => HandleConnection(tcp, isTls, token), token);
        }
    }

    private async Task HandleConnection(TcpClient tcp, bool isTls, CancellationToken token)
    {
        using (tcp)
        {
            Stream stream = tcp.GetStream();
            SslStream? ssl = null;
            try
            {
                if (isTls)
                {
                    var cert = _serverCert;
                    if (cert == null) return;
                    ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = cert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, token);
                    stream = ssl;
                }

                var headerBytes = await ReadHeaders(stream, token);
                if (headerBytes == null) return;

                var text = Encoding.ASCII.GetString(headerBytes);
                var lines = text.Split("\r\n");
                var request = lines[0].Split(' ');
                if (request.Length < 2) return;

                var rawPath = request[1];
                var queryIdx = rawPath.IndexOf('?');
                var path = queryIdx >= 0 ? rawPath[..queryIdx] : rawPath;
                var query = queryIdx >= 0 ? rawPath[(queryIdx + 1)..] : "";

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 1; i < lines.Length; i++)
                {
                    var colon = lines[i].IndexOf(':');
                    if (colon > 0)
                    {
                        headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }
                }

                var isWsUpgrade = headers.TryGetValue("Upgrade", out var upgradeVal) &&
                    upgradeVal.Contains("websocket", StringComparison.OrdinalIgnoreCase);

                if (path.Equals("/ws", StringComparison.OrdinalIgnoreCase) && isWsUpgrade &&
                    headers.TryGetValue("Sec-WebSocket-Key", out var wsKey))
                {
                    var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + WebSocketGuid)));
                    var response =
                        "HTTP/1.1 101 Switching Protocols\r\n" +
                        "Upgrade: websocket\r\n" +
                        "Connection: Upgrade\r\n" +
                        $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
                    await stream.FlushAsync(token);

                    var mode = ParseStreamMode(query, isTls);
                    var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "iPad";
                    using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, TimeSpan.FromSeconds(20));
                    await RunSocket(socket, mode, remoteIp, token);
                    return;
                }

                await ServeHttp(stream, path, token);
            }
            catch
            {
                // TLS handshake abort or abrupt client disconnect.
            }
            finally
            {
                if (ssl != null)
                {
                    await ssl.DisposeAsync();
                }
            }
        }
    }

    private ClientStreamMode ParseStreamMode(string query, bool isTls)
    {
        if (query.Contains("mode=jpeg", StringComparison.OrdinalIgnoreCase)) return ClientStreamMode.Jpeg;
        if (query.Contains("mode=hevc", StringComparison.OrdinalIgnoreCase)) return ClientStreamMode.Hevc;
        if (query.Contains("mode=h264", StringComparison.OrdinalIgnoreCase) ||
            query.Contains("mode=avc", StringComparison.OrdinalIgnoreCase)) return ClientStreamMode.Avc;
        if (isTls)
        {
            lock (_gate) return _preferredCodec == CodecKind.Hevc ? ClientStreamMode.Hevc : ClientStreamMode.Avc;
        }
        // Plain HTTP defaults to Avc for LatencyProbe/localhost compatibility;
        // Safari PWA explicitly passes ?mode=jpeg on plain HTTP when WebCodecs is unavailable.
        return ClientStreamMode.Avc;
    }

    private async Task RunSocket(WebSocket socket, ClientStreamMode mode, string remoteIp, CancellationToken token)
    {
        var client = new ViewerClient(socket, mode, remoteIp, OnBytesSent);
        var needsAuth = false;
        lock (_gate)
        {
            _clients.Add(client);
            needsAuth = _requireAuth;
        }

        try
        {
            _ = client.PumpAsync();

            if (!needsAuth)
            {
                AuthorizeClient(client);
            }
            else
            {
                client.EnqueueText("{\"cmd\":\"authRequired\"}");
            }

            var buffer = new byte[64 * 1024];
            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var bytes = message.ToArray();
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    HandleTextMessage(client, Encoding.UTF8.GetString(bytes));
                }
                else
                {
                    HandleBinaryMessage(client, bytes);
                }
            }
        }
        catch
        {
            // Client disconnected.
        }
        finally
        {
            var removedPending = false;
            lock (_gate)
            {
                _clients.Remove(client);
                removedPending = _pendingApprovals.Remove(client.Id);
            }
            if (removedPending)
            {
                PendingApprovalsChanged?.Invoke(PendingApprovals);
            }
            ClientsChanged?.Invoke(ClientSummary);
            client.Dispose();
        }
    }

    private void AuthorizeClient(ViewerClient client)
    {
        if (client.IsAuthorized) return;
        client.IsAuthorized = true;
        client.EnqueueText("{\"cmd\":\"authOK\"}");
        ClientsChanged?.Invoke(ClientSummary);
        ClientAuthorized?.Invoke(client);
    }

    private void HandleTextMessage(ViewerClient client, string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("cmd", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
            {
                var cmd = cmdProp.GetString();
                if (cmd == "auth")
                {
                    var candidate = root.TryGetProperty("pin", out var p) ? p.GetString() : "";
                    string expected;
                    lock (_gate) expected = _pinCode;
                    if (VerifyPin(candidate, expected))
                    {
                        AuthorizeClient(client);
                    }
                    else
                    {
                        client.EnqueueText("{\"cmd\":\"authFailed\",\"reason\":\"Incorrect PIN\"}");
                    }
                    return;
                }

                if (cmd == "requestApproval")
                {
                    var req = new PendingClientRequest(client.Id, client.RemoteAddress, client.Mode);
                    lock (_gate) _pendingApprovals[client.Id] = req;
                    PendingApprovalsChanged?.Invoke(PendingApprovals);
                    return;
                }

                if (!client.IsAuthorized) return;

                if (cmd == "keyframe")
                {
                    KeyframeRequested?.Invoke();
                }
                else if (cmd == "displayMetrics")
                {
                    var w = root.TryGetProperty("width", out var wp) ? wp.GetInt32() : 0;
                    var h = root.TryGetProperty("height", out var hp) ? hp.GetInt32() : 0;
                    var dpr = root.TryGetProperty("dpr", out var dp) ? dp.GetDouble() : 2.0;
                    if (w > 0 && h > 0)
                    {
                        DisplayMetricsReceived?.Invoke(new ClientDisplayMetrics(w, h, dpr));
                    }
                }
                else if (cmd == "ping" && root.TryGetProperty("t", out var tp))
                {
                    var t = tp.GetDouble();
                    var reportedRtt = root.TryGetProperty("rttMs", out var rp) ? rp.GetDouble() : 0;
                    StreamTelemetry snap;
                    lock (_gate)
                    {
                        if (reportedRtt > 0) _latestLatencyMs = reportedRtt / 2.0;
                        snap = new StreamTelemetry(_latestBitrateMbps, _latestLatencyMs, _latestEncodeMs, DroppedFrames);
                    }
                    var pong = string.Format(
                        CultureInfo.InvariantCulture,
                        "{{\"cmd\":\"pong\",\"t\":{0:F3},\"bitrateMbps\":{1:F2},\"encodeMs\":{2:F1},\"dropped\":{3}}}",
                        t, snap.BitrateMbps, snap.EncodeLatencyMs, snap.DroppedFrames);
                    client.EnqueueText(pong);
                    TelemetryUpdated?.Invoke(snap);
                }
                return;
            }

            if (!client.IsAuthorized) return;

            var input = JsonSerializer.Deserialize<InputMessage>(text, JsonMessages.Options);
            if (input != null)
            {
                Input?.Invoke(input);
            }
        }
        catch
        {
            // Malformed JSON ignored safely.
        }
    }

    private void HandleBinaryMessage(ViewerClient client, byte[] message)
    {
        if (message.Length == 0) return;
        var type = (MessageType)message[0];
        var payload = message.AsSpan(1);
        switch (type)
        {
            case MessageType.Hello:
                var hello = JsonMessages.Read<ClientHello>(payload);
                if (hello.Codecs.Any(c => c.Equals("jpeg", StringComparison.OrdinalIgnoreCase)) &&
                    !hello.Codecs.Any(c => Protocol.ParseCodec(c) != null))
                {
                    client.Mode = ClientStreamMode.Jpeg;
                }
                else if (hello.Codecs.Any(c => Protocol.ParseCodec(c) == CodecKind.Hevc))
                {
                    client.Mode = ClientStreamMode.Hevc;
                }
                else if (hello.Codecs.Any(c => Protocol.ParseCodec(c) == CodecKind.Avc))
                {
                    client.Mode = ClientStreamMode.Avc;
                }
                if (!client.IsAuthorized) return;
                ClientsChanged?.Invoke(ClientSummary);
                Hello?.Invoke(client, hello);
                break;

            case MessageType.Input:
                if (!client.IsAuthorized) return;
                Input?.Invoke(JsonMessages.Read<InputMessage>(payload));
                break;

            case MessageType.KeyframeRequest:
                if (!client.IsAuthorized) return;
                KeyframeRequested?.Invoke();
                break;

            case MessageType.Ping when payload.Length >= 8:
                var ticks = BinaryPrimitives.ReadInt64LittleEndian(payload);
                client.Enqueue(Frames.Pong(ticks, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                break;
        }
    }

    private void OnBytesSent(int count)
    {
        StreamTelemetry? snapshot = null;
        var now = Environment.TickCount64;
        lock (_gate)
        {
            _bytesSentInWindow += count;
            var elapsedMs = now - _lastTelemetryTick;
            if (elapsedMs >= 1000)
            {
                _latestBitrateMbps = StreamTelemetry.ComputeBitrateMbps(_bytesSentInWindow, elapsedMs / 1000.0);
                _bytesSentInWindow = 0;
                _lastTelemetryTick = now;
                snapshot = new StreamTelemetry(_latestBitrateMbps, _latestLatencyMs, _latestEncodeMs, DroppedFrames);
            }
        }
        if (snapshot.HasValue)
        {
            TelemetryUpdated?.Invoke(snapshot.Value);
        }
    }

    private async Task ServeHttp(Stream stream, string path, CancellationToken token)
    {
        if (path == "/cert.mobileconfig")
        {
            try
            {
                var profile = _certManager.GetMobileConfigBytes();
                await WriteHttpResponse(
                    stream,
                    "200 OK",
                    "application/x-apple-aspen-config",
                    profile,
                    ["Content-Disposition: attachment; filename=\"PadDisplayLocalCA.mobileconfig\""],
                    token);
            }
            catch
            {
                await WriteHttpResponse(stream, "500 Internal Server Error", "text/plain", Encoding.UTF8.GetBytes("Failed to generate profile"), [], token);
            }
            return;
        }

        if (path == "/api/info")
        {
            int w, h;
            CodecKind codec;
            lock (_gate)
            {
                w = _displayWidth;
                h = _displayHeight;
                codec = _preferredCodec;
            }
            var codecName = codec == CodecKind.Hevc ? "hevc" : "avc";
            var json = $"{{\"httpPort\":{_httpPort},\"httpsPort\":{_httpsPort},\"httpsAvailable\":{(HttpsRunning ? "true" : "false")},\"width\":{w},\"height\":{h},\"preferredCodec\":\"{codecName}\"}}";
            await WriteHttpResponse(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes(json), [], token);
            return;
        }

        if (path == "/")
        {
            path = "/index.html";
        }
        var relative = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(_root);
        var file = Path.GetFullPath(Path.Combine(root, relative));
        if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
        {
            await WriteHttpResponse(stream, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("Not Found"), [], token);
            return;
        }

        var body = await File.ReadAllBytesAsync(file, token);
        var contentType = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".webmanifest" or ".json" => "application/manifest+json; charset=utf-8",
            ".png" => "image/png",
            ".ico" => "image/x-icon",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream"
        };
        await WriteHttpResponse(stream, "200 OK", contentType, body, ["Cache-Control: no-cache"], token);
    }

    private static async Task WriteHttpResponse(
        Stream stream,
        string status,
        string contentType,
        byte[] body,
        IEnumerable<string> extraHeaders,
        CancellationToken token)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        foreach (var h in extraHeaders)
        {
            sb.Append(h).Append("\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), token);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, token);
        }
        await stream.FlushAsync(token);
    }

    private static async Task<byte[]?> ReadHeaders(Stream stream, CancellationToken token)
    {
        var data = new MemoryStream();
        var one = new byte[1];
        var window = new byte[4];
        while (data.Length < 16 * 1024)
        {
            var read = await stream.ReadAsync(one, token);
            if (read == 0) return null;
            data.WriteByte(one[0]);
            window[0] = window[1];
            window[1] = window[2];
            window[2] = window[3];
            window[3] = one[0];
            if (data.Length >= 4 && window[0] == (byte)'\r' && window[1] == (byte)'\n' && window[2] == (byte)'\r' && window[3] == (byte)'\n')
            {
                return data.ToArray();
            }
        }
        return null;
    }
}

public sealed class ViewerClient : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<(byte[] Bytes, WebSocketMessageType Kind)> _control = new();
    private byte[]? _video;
    private byte[]? _jpeg;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Action<int>? _onBytesSent;
    private int _queueDepth;
    private bool _disposed;

    public ViewerClient(WebSocket socket, ClientStreamMode mode, string remoteAddress, Action<int>? onBytesSent = null)
    {
        Socket = socket;
        Mode = mode;
        RemoteAddress = remoteAddress;
        _onBytesSent = onBytesSent;
    }

    public Guid Id { get; } = Guid.NewGuid();
    public WebSocket Socket { get; }
    public ClientStreamMode Mode { get; set; }
    public string RemoteAddress { get; }
    public bool IsAuthorized { get; set; }
    public bool Welcomed { get; set; }
    public bool AwaitingKeyframe { get; set; } = true;
    public int QueueDepth => _queueDepth;
    public long Dropped { get; private set; }

    public void EnqueueText(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        lock (_gate)
        {
            if (_disposed) return;
            _control.Enqueue((bytes, WebSocketMessageType.Text));
        }
        try { _signal.Release(); } catch (ObjectDisposedException) { }
    }

    public void Enqueue(byte[] payload)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (payload.Length > 0 && payload[0] == (byte)MessageType.Video)
            {
                var incomingKey = payload.Length > 1 && (payload[1] & 1) == 1;
                if (AwaitingKeyframe && !incomingKey)
                {
                    return;
                }

                var holdingKey = _video is { Length: > 1 } && (_video[1] & 1) == 1;
                if (_video != null)
                {
                    Dropped++;
                    if (holdingKey && !incomingKey)
                    {
                        return;
                    }
                }
                if (incomingKey)
                {
                    AwaitingKeyframe = false;
                }
                _video = payload;
                _queueDepth = 1;
            }
            else if (payload.Length > 0 && payload[0] == (byte)MessageType.Jpeg)
            {
                if (_jpeg != null)
                {
                    Dropped++;
                }
                _jpeg = payload;
                _queueDepth = 1;
            }
            else
            {
                _control.Enqueue((payload, WebSocketMessageType.Binary));
            }
        }
        try { _signal.Release(); } catch (ObjectDisposedException) { }
    }

    public async Task PumpAsync()
    {
        try
        {
            while (Socket.State == WebSocketState.Open && !_disposed)
            {
                await _signal.WaitAsync();
                (byte[] Bytes, WebSocketMessageType Kind)? next = null;
                lock (_gate)
                {
                    if (_control.Count > 0)
                    {
                        next = _control.Dequeue();
                    }
                    else if (_video != null)
                    {
                        next = (_video, WebSocketMessageType.Binary);
                        _video = null;
                        _queueDepth = _jpeg != null ? 1 : 0;
                    }
                    else if (_jpeg != null)
                    {
                        next = (_jpeg, WebSocketMessageType.Binary);
                        _jpeg = null;
                        _queueDepth = 0;
                    }
                }
                if (next == null) continue;
                await Socket.SendAsync(next.Value.Bytes, next.Value.Kind, endOfMessage: true, CancellationToken.None);
                _onBytesSent?.Invoke(next.Value.Bytes.Length);
            }
        }
        catch
        {
            // Socket closed.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _signal.Dispose();
        try { Socket.Abort(); } catch { /* closed */ }
    }
}
