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
    Bye = 10
}

public enum CodecKind
{
    Hevc,
    Avc
}

public static class Protocol
{
    public static int Port { get; } = int.TryParse(Environment.GetEnvironmentVariable("PADDISPLAY_PORT"), out var port) ? port : 24752;
    public const string ServiceType = "_paddisplay._tcp";
    public const int MaxQueuedVideoFrames = 1;

    public static CodecKind? ParseCodec(string? value) => value?.ToLowerInvariant() switch
    {
        "hevc" or "h265" or "h.265" => CodecKind.Hevc,
        "avc" or "h264" or "h.264" => CodecKind.Avc,
        _ => null
    };
}
