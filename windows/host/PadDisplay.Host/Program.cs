using System.Runtime.InteropServices;

namespace PadDisplay.Host;

internal static class Program
{
    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        if (args.Contains("--selftest"))
        {
            return await SelfTestAsync(args);
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    private static async Task<int> SelfTestAsync(string[] args)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        using var session = new PadDisplay.Core.PadDisplaySession(root);
        session.RequireAuth = false;
        Console.WriteLine("server");
        session.StartServer();
        Console.WriteLine(session.Status);
        await ProbePages(session);
        Console.WriteLine("stream");
        var avc = args.Contains("--avc");
        await session.StartStreamingAsync(new PadDisplay.Core.SessionOptions
        {
            MirrorPrimary = true,
            AllowHevc = !avc,
            PreferredCodec = avc ? PadDisplay.Core.CodecKind.Avc : PadDisplay.Core.CodecKind.Hevc
        });
        Console.WriteLine(session.Status);
        await Task.Delay(800);
        var report = await PadDisplay.Core.StreamClient.MeasureAsync(
            new Uri($"ws://127.0.0.1:{PadDisplay.Core.Protocol.Port}/ws"),
            TimeSpan.FromSeconds(4));
        Console.WriteLine(
            $"frames={report.VideoFrames} keys={report.Keyframes} fps={report.Fps:0.0} codec={report.Codec} " +
            $"encodeMs={report.EncodeMs:0.0} rttMs={report.RttMs:0.0} glassMs={report.EstimatedGlassMs:0.0} hardware={report.Hardware} {report.Width}x{report.Height}");
        var ok = report.Keyframes > 0 && report.VideoFrames >= 5 && PointerLanded();
        if (!ok)
        {
            Console.Error.WriteLine(session.Status);
            if (session.Fault != null)
            {
                Console.Error.WriteLine(session.Fault);
            }
        }
        return ok ? 0 : 2;
    }

    private static async Task ProbePages(PadDisplay.Core.PadDisplaySession session)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        foreach (var endpoint in session.Endpoints)
        {
            try
            {
                var body = await http.GetStringAsync(endpoint.Url);
                var page = body.Contains("PadDisplay", StringComparison.Ordinal);
                Console.WriteLine($"page {endpoint.Kind} {endpoint.Url} ok={page} bytes={body.Length}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"page {endpoint.Kind} {endpoint.Url} fail={ex.GetType().Name}");
            }
        }
    }

    private static bool PointerLanded()
    {
        var monitor = PadDisplay.Core.MonitorLocator.Primary();
        if (!PadDisplay.Core.PointerInjector.TryReadCursor(out var originX, out var originY))
        {
            Console.Error.WriteLine("cursor read failed before move");
            return false;
        }

        var expectedX = monitor.Bounds.Left + (int)(0.25 * monitor.Bounds.Width);
        var expectedY = monitor.Bounds.Top + (int)(0.25 * monitor.Bounds.Height);
        var moved = false;
        var landed = false;
        var x = 0;
        var y = 0;
        for (var attempt = 0; attempt < 5 && !landed; attempt++)
        {
            moved = PadDisplay.Core.PointerInjector.Apply(new PadDisplay.Core.InputMessage { Phase = "move", X = 0.25, Y = 0.25 }, monitor.Bounds);
            Thread.Sleep(30);
            landed = PadDisplay.Core.PointerInjector.TryReadCursor(out x, out y)
                && Math.Abs(x - expectedX) <= 32
                && Math.Abs(y - expectedY) <= 32;
        }

        PadDisplay.Core.PointerInjector.Apply(new PadDisplay.Core.InputMessage
        {
            Phase = "move",
            X = monitor.Bounds.Width <= 1 ? 0 : (originX - monitor.Bounds.Left) / (double)monitor.Bounds.Width,
            Y = monitor.Bounds.Height <= 1 ? 0 : (originY - monitor.Bounds.Top) / (double)monitor.Bounds.Height
        }, monitor.Bounds);
        Console.WriteLine($"pointer moved={moved} at={x},{y} expected={expectedX},{expectedY} near={landed}");
        return moved && landed;
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
}
