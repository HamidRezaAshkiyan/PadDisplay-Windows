namespace PadDisplay.Core;

public enum MessageType : byte
{
    Hello = 1,
    Welcome = 2,
    Video = 3,
    Cursor = 4,
    Input = 5,
    KeyframeRequest = 6,
    Stats = 7,
    Ping = 8,
    Pong = 9,
    Bye = 10,
    Jpeg = 11
}

public enum CodecKind
{
    Hevc,
    Avc
}

public enum ClientStreamMode
{
    Hevc,
    Avc,
    Jpeg
}

public readonly record struct ServerClientSummary(int HevcCount, int AvcCount, int JpegCount)
{
    public int TotalCount => HevcCount + AvcCount + JpegCount;
    public int VideoCount => HevcCount + AvcCount;
}

public readonly record struct StreamTelemetry(
    double BitrateMbps,
    double LatencyMs,
    double EncodeLatencyMs,
    long DroppedFrames)
{
    public static double ComputeBitrateMbps(long bytes, double elapsedSeconds) =>
        elapsedSeconds > 0 && bytes > 0 ? (bytes * 8.0) / (elapsedSeconds * 1_000_000.0) : 0;

    public string FormattedSummary
    {
        get
        {
            var netPart = LatencyMs > 0 ? $"{Math.Round(LatencyMs):0}ms net" : "--ms net";
            var lat = EncodeLatencyMs > 0 ? $"{Math.Round(EncodeLatencyMs):0}ms enc + {netPart}" : netPart;
            return $"{lat} • {BitrateMbps:0.0} Mbps • {DroppedFrames} drop";
        }
    }
}

public sealed record PendingClientRequest(Guid Id, string RemoteAddress, ClientStreamMode Mode);

public static class Protocol
{
    public static int HttpPort { get; } = ReadPort("PADDISPLAY_HTTP_PORT") ?? ReadPort("PADDISPLAY_PORT") ?? 8080;
    public static int HttpsPort { get; } = ReadPort("PADDISPLAY_HTTPS_PORT") ?? 8443;
    public static int Port => HttpPort;
    public const string ServiceType = "_paddisplay._tcp";
    public const int MaxQueuedVideoFrames = 1;

    public static CodecKind? ParseCodec(string? value) => value?.ToLowerInvariant() switch
    {
        "hevc" or "h265" or "h.265" => CodecKind.Hevc,
        "avc" or "h264" or "h.264" => CodecKind.Avc,
        _ => null
    };

    private static int? ReadPort(string envName)
    {
        var raw = Environment.GetEnvironmentVariable(envName);
        return int.TryParse(raw, out var parsed) && parsed is > 0 and <= 65535 ? parsed : null;
    }
}
