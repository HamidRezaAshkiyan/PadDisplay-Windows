using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace PadDisplay.Core;

public sealed class ViewerServer : IDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private TcpListener? _listener;
    private readonly string _root;
    private readonly List<ViewerClient> _clients = [];
    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;

    public ViewerServer(string webRoot)
    {
        _root = webRoot;
    }

    public event Action<ViewerClient, ClientHello>? Hello;
    public event Action<InputMessage>? Input;
    public event Action? KeyframeRequested;
    public bool LanEnabled { get; private set; }
    public int ClientCount { get { lock (_gate) return _clients.Count; } }
    public long DroppedFrames { get { lock (_gate) return _clients.Sum(c => c.Dropped); } }

    public void Start()
    {
        var listener = new TcpListener(IPAddress.Any, Protocol.Port);
        try
        {
            listener.Start();
        }
        catch (SocketException)
        {
            throw new InvalidOperationException($"Port {Protocol.Port} is already in use.");
        }

        _listener = listener;
        LanEnabled = true;
        _cancel = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoop(_cancel.Token));
    }

    public void Send(ViewerClient client, byte[] payload) => client.Enqueue(payload);

    public void Broadcast(byte[] payload)
    {
        List<ViewerClient> clients;
        lock (_gate)
        {
            clients = _clients.ToList();
        }
        foreach (var client in clients)
        {
            client.Enqueue(payload);
        }
    }

    public void Dispose()
    {
        _cancel?.Cancel();
        try { _listener?.Stop(); } catch { /* already stopped */ }
        lock (_gate)
        {
            foreach (var client in _clients)
            {
                client.Dispose();
            }
            _clients.Clear();
        }
    }

    private async Task AcceptLoop(CancellationToken token)
    {
        var listener = _listener;
        if (listener == null)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(token);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(200, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => HandleConnection(tcp), token);
        }
    }

    private async Task HandleConnection(TcpClient tcp)
    {
        using (tcp)
        {
            var stream = tcp.GetStream();
            var headerBytes = await ReadHeaders(stream);
            if (headerBytes == null)
            {
                return;
            }

            var text = Encoding.ASCII.GetString(headerBytes);
            var lines = text.Split("\r\n");
            var request = lines[0].Split(' ');
            if (request.Length < 2)
            {
                return;
            }

            var path = request[1];
            var query = path.IndexOf('?');
            if (query >= 0)
            {
                path = path[..query];
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                }
            }

            var upgrade = headers.TryGetValue("Upgrade", out var upgradeValue) &&
                upgradeValue.Contains("websocket", StringComparison.OrdinalIgnoreCase);
            if (path.Equals("/ws", StringComparison.OrdinalIgnoreCase) && upgrade &&
                headers.TryGetValue("Sec-WebSocket-Key", out var key))
            {
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WebSocketGuid)));
                var response = "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                using var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(20));
                await RunSocket(socket);
                return;
            }

            await ServeFile(stream, path);
        }
    }

    private async Task RunSocket(WebSocket socket)
    {
        var client = new ViewerClient(socket);
        lock (_gate)
        {
            _clients.Add(client);
        }
        try
        {
            _ = client.PumpAsync();
            var buffer = new byte[64 * 1024];
            while (socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                Handle(client, message.ToArray());
            }
        }
        catch
        {
            // The client went away. The session keeps serving everyone else.
        }
        finally
        {
            lock (_gate)
            {
                _clients.RemoveAll(c => c.Socket == socket);
            }
            try { socket.Abort(); } catch { /* closed */ }
        }
    }

    private static async Task<byte[]?> ReadHeaders(NetworkStream stream)
    {
        var data = new MemoryStream();
        var one = new byte[1];
        var window = new byte[4];
        while (data.Length < 16 * 1024)
        {
            var read = await stream.ReadAsync(one);
            if (read == 0)
            {
                return null;
            }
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

    private void Handle(ViewerClient client, byte[] message)
    {
        if (message.Length == 0)
        {
            return;
        }
        var type = (MessageType)message[0];
        var payload = message.AsSpan(1);
        switch (type)
        {
            case MessageType.Hello:
                Hello?.Invoke(client, JsonMessages.Read<ClientHello>(payload));
                break;
            case MessageType.Input:
                Input?.Invoke(JsonMessages.Read<InputMessage>(payload));
                break;
            case MessageType.KeyframeRequest:
                KeyframeRequested?.Invoke();
                break;
            case MessageType.Ping when payload.Length >= 8:
                var ticks = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(payload);
                client.Enqueue(Frames.Pong(ticks, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                break;
        }
    }

    private async Task ServeFile(NetworkStream stream, string path)
    {
        if (path == "/")
        {
            path = "/index.html";
        }
        var relative = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(_root);
        var file = Path.GetFullPath(Path.Combine(root, relative));
        if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
        {
            var missing = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(missing);
            return;
        }

        var body = await File.ReadAllBytesAsync(file);
        var type = Path.GetExtension(file) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".webmanifest" => "application/manifest+json",
            _ => "application/octet-stream"
        };
        var head = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: {type}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
    }
}

public sealed class ViewerClient : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<byte[]> _control = new();
    private byte[]? _video;
    private readonly SemaphoreSlim _signal = new(0);
    private int _queueDepth;

    public ViewerClient(WebSocket socket) => Socket = socket;

    public WebSocket Socket { get; }
    public bool Welcomed { get; set; }
    public bool AwaitingKeyframe { get; set; } = true;
    public int QueueDepth => _queueDepth;
    public long Dropped { get; private set; }

    public void Enqueue(byte[] payload)
    {
        lock (_gate)
        {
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
            else
            {
                _control.Enqueue(payload);
            }
        }
        try { _signal.Release(); } catch (ObjectDisposedException) { /* shutting down */ }
    }

    public async Task PumpAsync()
    {
        try
        {
            while (Socket.State == WebSocketState.Open)
            {
                await _signal.WaitAsync();
                byte[]? next;
                lock (_gate)
                {
                    if (_control.Count > 0)
                    {
                        next = _control.Dequeue();
                    }
                    else
                    {
                        next = _video;
                        _video = null;
                        _queueDepth = 0;
                    }
                }
                if (next == null)
                {
                    continue;
                }
                await Socket.SendAsync(next, WebSocketMessageType.Binary, true, CancellationToken.None);
            }
        }
        catch
        {
            // Socket closed.
        }
    }

    public void Dispose()
    {
        _signal.Dispose();
        try { Socket.Abort(); } catch { /* closed */ }
    }
}
