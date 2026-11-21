using System.Buffers.Binary;
using System.Net.WebSockets;

namespace PadDisplay.Core;

public sealed class StreamReport
{
    public int VideoFrames { get; set; }
    public int Keyframes { get; set; }
    public string? Codec { get; set; }
    public double Fps { get; set; }
    public double? RttMs { get; set; }
    public double? EncodeMs { get; set; }
    public double? EstimatedGlassMs { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Hardware { get; set; }
}

public static class StreamClient
{
    public static async Task<StreamReport> MeasureAsync(Uri webSocketUri, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        using var socket = new ClientWebSocket();
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connect.CancelAfter(TimeSpan.FromSeconds(3));
        await socket.ConnectAsync(webSocketUri, connect.Token);
        var hello = JsonMessages.Write(new ClientHello
        {
            ViewportWidth = 1920,
            ViewportHeight = 1080,
            DevicePixelRatio = 1,
            MaxFps = 60,
            Codecs = ["hevc", "avc"],
            Client = "latency-probe"
        });
        await socket.SendAsync(Frames.Control(MessageType.Hello, hello), WebSocketMessageType.Binary, true, cancellationToken);

        var report = new StreamReport();
        var started = DateTime.UtcNow;
        var pingAt = DateTime.UtcNow;
        var pingTicks = DateTime.UtcNow.Ticks;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(duration + TimeSpan.FromSeconds(1));
        try
        {
        await socket.SendAsync(Frames.Ping(pingTicks), WebSocketMessageType.Binary, true, budget.Token);
        var buffer = new byte[1024 * 1024];
        while (DateTime.UtcNow - started < duration && !budget.IsCancellationRequested)
        {
            if (DateTime.UtcNow - pingAt > TimeSpan.FromSeconds(1))
            {
                pingAt = DateTime.UtcNow;
                pingTicks = DateTime.UtcNow.Ticks;
                await socket.SendAsync(Frames.Ping(pingTicks), WebSocketMessageType.Binary, true, budget.Token);
            }

            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, budget.Token);
                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);
            var bytes = message.ToArray();
            if (bytes.Length == 0)
            {
                continue;
            }
            switch ((MessageType)bytes[0])
            {
                case MessageType.Welcome:
                    var welcome = JsonMessages.Read<WelcomeMessage>(bytes.AsSpan(1));
                    report.Codec = welcome.Codec;
                    report.Width = welcome.Width;
                    report.Height = welcome.Height;
                    report.Hardware = welcome.Hardware;
                    break;
                case MessageType.Video:
                    report.VideoFrames++;
                    if (bytes.Length > 1 && (bytes[1] & 1) == 1)
                    {
                        report.Keyframes++;
                    }
                    break;
                case MessageType.Stats:
                    var stats = JsonMessages.Read<StatsMessage>(bytes.AsSpan(1));
                    report.EncodeMs = stats.EncodeMs;
                    report.Codec ??= stats.Codec;
                    if (report.RttMs is { } rtt && report.EncodeMs is { } encode)
                    {
                        report.EstimatedGlassMs = rtt / 2 + encode;
                    }
                    break;
                case MessageType.Pong when bytes.Length >= 9:
                    var echoed = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(1));
                    if (echoed == pingTicks)
                    {
                        report.RttMs = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - echoed).TotalMilliseconds;
                    }
                    break;
            }
        }
        }
        catch (OperationCanceledException)
        {
            // The measurement window ended while a receive was outstanding.
        }

        report.Fps = report.VideoFrames / Math.Max(0.1, duration.TotalSeconds);
        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        catch
        {
            // The host may already have closed the socket.
        }
        return report;
    }
}
