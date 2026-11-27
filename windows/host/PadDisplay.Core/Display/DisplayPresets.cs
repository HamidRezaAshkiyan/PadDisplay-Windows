namespace PadDisplay.Core;

public enum DisplayOrientation
{
    Landscape,
    Portrait
}

public sealed record DisplayPreset(string Id, string Name, int LandscapeWidth, int LandscapeHeight, int Ppi)
{
    public (int Width, int Height) LogicalSize(DisplayOrientation orientation) =>
        orientation == DisplayOrientation.Landscape
            ? (LandscapeWidth, LandscapeHeight)
            : (LandscapeHeight, LandscapeWidth);

    /// <summary>
    /// Returns even pixel dimensions suitable for H.264/HEVC 4:2:0 encoding.
    /// </summary>
    public (int Width, int Height) PixelSize(DisplayOrientation orientation, bool hiDpi)
    {
        var (lw, lh) = LogicalSize(orientation);
        var scale = hiDpi ? 2 : 1;
        var w = Math.Min(lw * scale, 3840) & ~1;
        var h = Math.Min(lh * scale, 2560) & ~1;
        return (Math.Max(w, 640), Math.Max(h, 480));
    }

    public override string ToString() => Name;

    public static IReadOnlyList<DisplayPreset> All { get; } =
    [
        new("ipad-pro-13", "iPad Pro 13\" / 12.9\"", 1366, 1024, 264),
        new("ipad-pro-11", "iPad Pro / Air 11\"", 1194, 834, 264),
        new("ipad-10-9", "iPad 10.9\" / Air", 1180, 820, 264),
        new("ipad-mini", "iPad mini 8.3\"", 1133, 744, 326),
        new("fhd-1080p", "Standard 1080p (16:9)", 1920, 1080, 160),
    ];

    public static DisplayPreset Default => All[1]; // iPad Pro / Air 11"
}

/// <summary>
/// Viewport/screen metrics reported by iPad Safari for automatic resolution & rotation matching.
/// </summary>
public readonly record struct ClientDisplayMetrics(int Width, int Height, double Dpr = 2.0)
{
    public DisplayOrientation Orientation => Width >= Height ? DisplayOrientation.Landscape : DisplayOrientation.Portrait;

    /// <summary>
    /// Computes clamped logical dimensions and H.264/HEVC-aligned even pixel dimensions.
    /// </summary>
    public (int LogicalWidth, int LogicalHeight, int PixelWidth, int PixelHeight) ResolvedGeometry(bool hiDpi)
    {
        var clampedW = Math.Clamp(Width, 640, 2560);
        var clampedH = Math.Clamp(Height, 480, 2560);
        var logicalW = clampedW & ~1;
        var logicalH = clampedH & ~1;
        var scale = hiDpi && Dpr >= 1.5 ? 2 : 1;
        var pixelW = Math.Min(logicalW * scale, 3840) & ~1;
        var pixelH = Math.Min(logicalH * scale, 2560) & ~1;
        return (logicalW, logicalH, Math.Max(pixelW, 640), Math.Max(pixelH, 480));
    }
}
