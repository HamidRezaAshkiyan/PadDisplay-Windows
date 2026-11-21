using PadDisplay.Core;

if (args.Length == 0)
{
    Console.WriteLine($"Usage: LatencyProbe ws://host:{Protocol.Port}/ws [seconds]");
    return 1;
}

var seconds = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 5;
var report = await StreamClient.MeasureAsync(new Uri(args[0]), TimeSpan.FromSeconds(seconds));
Console.WriteLine(
    $"frames={report.VideoFrames} keys={report.Keyframes} fps={report.Fps:0.0} codec={report.Codec} " +
    $"encodeMs={report.EncodeMs:0.0} rttMs={report.RttMs:0.0} glassMs={report.EstimatedGlassMs:0.0} " +
    $"hardware={report.Hardware} {report.Width}x{report.Height}");
Console.WriteLine("Estimated glass-to-glass is RTT/2 + encode time. Add decode time on the iPad overlay.");
return report.Keyframes > 0 ? 0 : 2;
