using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using PadDisplay.Core;
using Xunit;

namespace PadDisplay.Core.Tests;

public sealed class CoreTests
{
    [Fact]
    public void DisplayPresets_ProduceEvenPixelDimensions()
    {
        foreach (var preset in DisplayPreset.All)
        {
            foreach (var orient in Enum.GetValues<DisplayOrientation>())
            {
                foreach (var hiDpi in new[] { false, true })
                {
                    var (w, h) = preset.PixelSize(orient, hiDpi);
                    Assert.True(w >= 640 && w % 2 == 0, $"{preset.Id} width {w}");
                    Assert.True(h >= 480 && h % 2 == 0, $"{preset.Id} height {h}");
                }
            }
        }
    }

    [Fact]
    public void ClientDisplayMetrics_ResolvesOrientationAndHiDpi()
    {
        var portrait = new ClientDisplayMetrics(834, 1194, 2.0);
        Assert.Equal(DisplayOrientation.Portrait, portrait.Orientation);
        var geo = portrait.ResolvedGeometry(hiDpi: true);
        Assert.Equal(834, geo.LogicalWidth);
        Assert.Equal(1194, geo.LogicalHeight);
        Assert.Equal(1668, geo.PixelWidth);
        Assert.Equal(2388, geo.PixelHeight);
    }

    [Fact]
    public void PerformanceTuning_AdaptsForCongestionAndUsb()
    {
        var normalWifi = PerformanceTuning.Resolve(PerformanceProfile.Auto, isUsb: false, congested: false);
        var congestedWifi = PerformanceTuning.Resolve(PerformanceProfile.Auto, isUsb: false, congested: true);
        var usb = PerformanceTuning.Resolve(PerformanceProfile.Auto, isUsb: true, congested: false);

        Assert.True(congestedWifi.BitrateMultiplier < normalWifi.BitrateMultiplier);
        Assert.True(usb.BitrateMultiplier > normalWifi.BitrateMultiplier);
    }

    [Fact]
    public void PointerMapping_ClampsAndMapsToMonitorBounds()
    {
        var bounds = new PixelRect(1920, 0, 1194, 834);
        var (x0, y0) = PointerInjector.MapNormalizedPoint(-0.5, 0.5, bounds);
        Assert.Equal(1920, x0);
        Assert.Equal(417, y0);

        var (x1, y1) = PointerInjector.MapNormalizedPoint(1.5, 1.0, bounds);
        Assert.Equal(1920 + 1194, x1);
        Assert.Equal(834, y1);
    }

    [Fact]
    public void Frames_RoundTripVideoAndJpeg()
    {
        var videoPayload = Frames.Video(keyframe: true, timestampUnixMs: 123456789L, new byte[] { 0, 0, 0, 1, 0x65 });
        Assert.Equal((byte)MessageType.Video, videoPayload[0]);
        Assert.True(Frames.TryReadVideo(videoPayload.AsSpan(1), out var key, out var ts, out var annex));
        Assert.True(key);
        Assert.Equal(123456789L, ts);
        Assert.Equal(5, annex.Length);

        var jpegPayload = Frames.Jpeg(987654321L, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        Assert.Equal((byte)MessageType.Jpeg, jpegPayload[0]);
        Assert.True(Frames.TryReadJpeg(jpegPayload.AsSpan(1), out var jts, out var jbytes));
        Assert.Equal(987654321L, jts);
        Assert.Equal(4, jbytes.Length);
    }

    [Fact]
    public void CertManager_GeneratesRootCaLeafAndMobileConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "paddisplay-cert-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var mgr = new CertManager(dir);
            using var serverCert = mgr.EnsureServerCertificate(["192.168.1.42"], ["test-pc.local"]);
            Assert.True(serverCert.HasPrivateKey);
            Assert.Contains("PadDisplay", serverCert.Subject);

            var mobileConfig = Encoding.UTF8.GetString(mgr.GetMobileConfigBytes());
            Assert.Contains("com.apple.security.root", mobileConfig);
            Assert.Contains("PadDisplay Local CA", mobileConfig);
            Assert.Contains("<data>", mobileConfig);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ViewerServer_ServesHttpHttpsMobileConfigAndPinAuth()
    {
        var dir = Path.Combine(Path.GetTempPath(), "paddisplay-srv-test-" + Guid.NewGuid().ToString("N"));
        var webDir = Path.Combine(dir, "web");
        var certDir = Path.Combine(dir, "certs");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "index.html"), "<html>PadDisplay</html>");

        var httpPort = 28080 + Random.Shared.Next(0, 1000);
        var httpsPort = httpPort + 1000;
        var certManager = new CertManager(certDir);

        using var server = new ViewerServer(webDir, httpPort, httpsPort, certManager);
        server.UpdateSecurity(requireAuth: true, pinCode: "4242");
        server.Start(["127.0.0.1"], ["localhost"]);

        try
        {
            Assert.True(server.HttpsRunning);

            using var http = new HttpClient();
            var infoJson = await http.GetStringAsync($"http://127.0.0.1:{httpPort}/api/info");
            using var doc = JsonDocument.Parse(infoJson);
            Assert.True(doc.RootElement.GetProperty("httpsAvailable").GetBoolean());
            Assert.Equal(httpsPort, doc.RootElement.GetProperty("httpsPort").GetInt32());

            var profileResp = await http.GetAsync($"http://127.0.0.1:{httpPort}/cert.mobileconfig");
            Assert.True(profileResp.IsSuccessStatusCode);
            Assert.Equal("application/x-apple-aspen-config", profileResp.Content.Headers.ContentType?.MediaType);

            // Verify HTTPS listener serves over TLS
            using var tlsHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            using var https = new HttpClient(tlsHandler);
            var indexHtml = await https.GetStringAsync($"https://127.0.0.1:{httpsPort}/");
            Assert.Contains("PadDisplay", indexHtml);

            // Verify WebSocket PIN authentication
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{httpPort}/ws?mode=jpeg"), CancellationToken.None);

            var buf = new byte[4096];
            var first = await ws.ReceiveAsync(buf, CancellationToken.None);
            var firstMsg = Encoding.UTF8.GetString(buf, 0, first.Count);
            Assert.Contains("authRequired", firstMsg);

            // Wrong PIN
            await ws.SendAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"auth\",\"pin\":\"0000\"}"), WebSocketMessageType.Text, true, CancellationToken.None);
            var second = await ws.ReceiveAsync(buf, CancellationToken.None);
            Assert.Contains("authFailed", Encoding.UTF8.GetString(buf, 0, second.Count));

            // Correct PIN
            await ws.SendAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"auth\",\"pin\":\"4242\"}"), WebSocketMessageType.Text, true, CancellationToken.None);
            var third = await ws.ReceiveAsync(buf, CancellationToken.None);
            Assert.Contains("authOK", Encoding.UTF8.GetString(buf, 0, third.Count));
            Assert.Equal(1, server.ClientSummary.JpegCount);
        }
        finally
        {
            server.Stop();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
