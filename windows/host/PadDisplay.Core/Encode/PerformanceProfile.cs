namespace PadDisplay.Core;

public enum PerformanceProfile
{
    Auto,
    LowLatency,
    Quality
}

public readonly record struct PerformanceTuning(
    double BitrateMultiplier,
    int TargetFps,
    long JpegQuality,
    int JpegMaxWidth,
    int GopFrames)
{
    public static PerformanceTuning Resolve(PerformanceProfile profile, bool isUsb, bool congested) =>
        profile switch
        {
            PerformanceProfile.LowLatency => new PerformanceTuning(
                BitrateMultiplier: isUsb ? 0.90 : 0.65,
                TargetFps: 60,
                JpegQuality: 58,
                JpegMaxWidth: 1280,
                GopFrames: 45),
            PerformanceProfile.Quality => new PerformanceTuning(
                BitrateMultiplier: isUsb ? 1.55 : 1.25,
                TargetFps: 60,
                JpegQuality: 84,
                JpegMaxWidth: 1920,
                GopFrames: 90),
            _ => congested
                ? new PerformanceTuning(
                    BitrateMultiplier: isUsb ? 0.85 : 0.55,
                    TargetFps: 45,
                    JpegQuality: 55,
                    JpegMaxWidth: 1280,
                    GopFrames: 45)
                : new PerformanceTuning(
                    BitrateMultiplier: isUsb ? 1.35 : 1.0,
                    TargetFps: 60,
                    JpegQuality: isUsb ? 78 : 70,
                    JpegMaxWidth: isUsb ? 1600 : 1440,
                    GopFrames: 60)
        };
}
