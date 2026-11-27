using System.Text.Json;
using System.Text.Json.Serialization;

namespace PadDisplay.Core;

public sealed class ClientHello
{
    [JsonPropertyName("viewportWidth")]
    public int ViewportWidth { get; set; }

    [JsonPropertyName("viewportHeight")]
    public int ViewportHeight { get; set; }

    [JsonPropertyName("devicePixelRatio")]
    public double DevicePixelRatio { get; set; } = 1;

    [JsonPropertyName("maxFps")]
    public int MaxFps { get; set; } = 60;

    [JsonPropertyName("codecs")]
    public string[] Codecs { get; set; } = [];

    [JsonPropertyName("client")]
    public string Client { get; set; } = "unknown";
}

public sealed class WelcomeMessage
{
    [JsonPropertyName("codec")]
    public string Codec { get; set; } = "avc";

    [JsonPropertyName("codecFamily")]
    public string CodecFamily { get; set; } = "avc";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("hardware")]
    public bool Hardware { get; set; }
}

public sealed class InputMessage
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "pointer";

    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "move";

    [JsonPropertyName("pointerType")]
    public string PointerType { get; set; } = "touch";

    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    [JsonPropertyName("dx")]
    public double? Dx { get; set; }

    [JsonPropertyName("dy")]
    public double? Dy { get; set; }

    [JsonPropertyName("pressure")]
    public double Pressure { get; set; }

    [JsonPropertyName("buttons")]
    public int Buttons { get; set; }

    [JsonPropertyName("tiltX")]
    public int TiltX { get; set; }

    [JsonPropertyName("tiltY")]
    public int TiltY { get; set; }

    [JsonPropertyName("wheel")]
    public int Wheel { get; set; }
}

public sealed class StatsMessage
{
    [JsonPropertyName("rttMs")]
    public double? RttMs { get; set; }

    [JsonPropertyName("encodeMs")]
    public double EncodeMs { get; set; }

    [JsonPropertyName("captureMs")]
    public double CaptureMs { get; set; }

    [JsonPropertyName("queueDepth")]
    public int QueueDepth { get; set; }

    [JsonPropertyName("fps")]
    public double Fps { get; set; }

    [JsonPropertyName("codec")]
    public string Codec { get; set; } = "";

    [JsonPropertyName("bitrateKbps")]
    public int BitrateKbps { get; set; }

    [JsonPropertyName("dropped")]
    public long Dropped { get; set; }

    [JsonPropertyName("hardware")]
    public bool Hardware { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

public static class JsonMessages
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static byte[] Write<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Read<T>(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize<T>(utf8, Options) ?? throw new InvalidDataException("Empty JSON message.");
}
