using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace PadDisplay.Core;

public sealed class CursorPacket
{
    public int X { get; init; }
    public int Y { get; init; }
    public int HotX { get; init; }
    public int HotY { get; init; }
    public bool Visible { get; init; }
    public byte[]? Rgba { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
}

public sealed class CaptureStats
{
    public double CaptureMilliseconds { get; set; }
    public double EncodeMilliseconds { get; set; }
    public double Fps { get; set; }
    public long Dropped { get; set; }
    public int QueueDepth { get; set; }
    public int Bitrate { get; set; }
    public bool Hardware { get; set; }
    public bool GpuInput { get; set; }
    public CodecKind Codec { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? CodecString { get; set; }
}

public sealed class DesktopPump : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;
    private Task? _thread;
    private volatile int _keyframe = 1;
    private long _dropped;

    public event Action<EncodedAccessUnit>? Frame;
    public event Action<CursorPacket>? Cursor;
    public CaptureStats Stats { get; } = new();

    public string? CodecString { get; private set; }
    public byte[]? Description { get; private set; }
    public Exception? Fault { get; private set; }
    public CodecKind Codec { get; private set; }
    public bool Hardware { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public void RequestKeyframe() => _keyframe = 1;

    public void Start(MonitorDesc monitor, CodecKind preferred, bool allowHevc)
    {
        Stop();
        CodecString = null;
        Description = null;
        Fault = null;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        _thread = Task.Factory.StartNew(() => Run(monitor, preferred, allowHevc, token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void Stop()
    {
        _cancel?.Cancel();
        try
        {
            _thread?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // The capture thread exits on the next timeout or cancellation.
        }
        _cancel?.Dispose();
        _cancel = null;
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Run(MonitorDesc monitor, CodecKind preferred, bool allowHevc, CancellationToken token)
    {
        try
        {
            Capture(monitor, preferred, allowHevc, token);
        }
        catch (Exception ex)
        {
            Fault = ex;
        }
    }

    private void Capture(MonitorDesc monitor, CodecKind preferred, bool allowHevc, CancellationToken token)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        if (!TryOpenOutput(factory, monitor, out var adapter, out var output))
        {
            throw new InvalidOperationException($"No DXGI output matches {monitor.DeviceName}.");
        }

        using (adapter)
        using (output)
        {
            var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
            D3D11.D3D11CreateDevice(
                adapter.NativePointer,
                DriverType.Unknown,
                flags,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out var device,
                out FeatureLevel _,
                out var context).CheckError();
            using (device)
            using (context)
            {
            using var output1 = output.QueryInterface<IDXGIOutput1>();
            using var duplication = output1.DuplicateOutput(device);
            var width = monitor.Bounds.Width;
            var height = monitor.Bounds.Height;
            using var encoder = VideoEncoder.Create(device, preferred, width, height, 60, allowHevc);
            using var converter = new Nv12Converter(device, context, width, height);
            lock (_gate)
            {
                Codec = encoder.Codec;
                Hardware = encoder.Hardware;
                Width = width;
                Height = height;
                Stats.Codec = encoder.Codec;
                Stats.Hardware = encoder.Hardware;
                Stats.GpuInput = encoder.GpuInput;
                Stats.Bitrate = encoder.Bitrate;
                Stats.Width = width;
                Stats.Height = height;
            }

            var frames = 0;
            var window = System.Diagnostics.Stopwatch.StartNew();
            var shape = new byte[0];
            while (!token.IsCancellationRequested)
            {
                IDXGIResource? resource = null;
                try
                {
                    var acquired = duplication.AcquireNextFrame(8, out var info, out resource);
                    if (acquired.Failure)
                    {
                        if (acquired.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                        {
                            continue;
                        }

                        acquired.CheckError();
                    }
                    var captureStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    CursorPacket? cursor = null;
                    if (info.PointerShapeBufferSize > 0)
                    {
                        if (shape.Length < info.PointerShapeBufferSize)
                        {
                            shape = new byte[info.PointerShapeBufferSize];
                        }
                        var handle = GCHandle.Alloc(shape, GCHandleType.Pinned);
                        try
                        {
                            duplication.GetFramePointerShape((uint)shape.Length, handle.AddrOfPinnedObject(), out _, out var shapeInfo).CheckError();
                            cursor = BuildCursor(info, shapeInfo, shape, monitor.Bounds);
                        }
                        finally
                        {
                            handle.Free();
                        }
                    }
                    else if (info.LastMouseUpdateTime != 0)
                    {
                        cursor = BuildCursor(info, default, null, monitor.Bounds);
                    }

                    if (cursor != null)
                    {
                        Cursor?.Invoke(cursor);
                    }

                    var changed = info.AccumulatedFrames > 0;
                    if (!changed || resource == null)
                    {
                        duplication.ReleaseFrame();
                        continue;
                    }

                    using var texture = resource.QueryInterface<ID3D11Texture2D>();
                    var force = Interlocked.Exchange(ref _keyframe, 0) == 1;
                    EncodedAccessUnit? unit = null;
                    Exception? gpuError = null;
                    if (encoder.GpuInput && converter.GpuReady)
                    {
                        var nv12 = converter.TryConvert(texture);
                        if (nv12 != null)
                        {
                            try
                            {
                                unit = encoder.EncodeTexture(nv12, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), force);
                            }
                            catch (Exception ex)
                            {
                                gpuError = ex;
                            }
                        }
                    }

                    if (unit == null && (!encoder.GpuInput || gpuError != null || !converter.GpuReady))
                    {
                        var nv12Bytes = converter.ReadNv12(texture);
                        if (nv12Bytes != null)
                        {
                            unit = encoder.EncodeNv12(nv12Bytes, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), force);
                        }
                    }

                    var captureMs = System.Diagnostics.Stopwatch.GetElapsedTime(captureStart).TotalMilliseconds;
                    duplication.ReleaseFrame();
                    resource.Dispose();
                    resource = null;
                    if (unit == null)
                    {
                        Interlocked.Increment(ref _dropped);
                        if (force)
                        {
                            _keyframe = 1;
                        }
                        continue;
                    }

                    if (force && !unit.Keyframe)
                    {
                        _keyframe = 1;
                    }

                    if (unit.Description != null)
                    {
                        CodecString = unit.CodecString;
                        Description = unit.Description;
                    }

                    frames++;
                    if (window.ElapsedMilliseconds >= 1000)
                    {
                        Stats.Fps = frames * 1000.0 / window.ElapsedMilliseconds;
                        frames = 0;
                        window.Restart();
                    }
                    Stats.CaptureMilliseconds = captureMs;
                    Stats.EncodeMilliseconds = unit.EncodeMilliseconds;
                    Stats.Dropped = Interlocked.Read(ref _dropped);
                    Stats.CodecString = CodecString;
                    Frame?.Invoke(unit);
                }
                catch (SharpGenException ex) when (ex.ResultCode.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                {
                    resource?.Dispose();
                }
                catch (SharpGenException)
                {
                    resource?.Dispose();
                    try { duplication.ReleaseFrame(); } catch { /* already released */ }
                }
            }
            }
        }
    }

    private static CursorPacket? BuildCursor(OutduplFrameInfo info, OutduplPointerShapeInfo shapeInfo, byte[]? shape, PixelRect origin)
    {
        byte[]? rgba = null;
        var width = 0;
        var height = 0;
        var hotX = 0;
        var hotY = 0;
        if (shape != null && shapeInfo.Type == 2 && shapeInfo.Width > 0 && shapeInfo.Height > 0)
        {
            width = (int)shapeInfo.Width;
            height = (int)shapeInfo.Height;
            hotX = shapeInfo.HotSpot.X;
            hotY = shapeInfo.HotSpot.Y;
            rgba = new byte[width * height * 4];
            var pitch = (int)shapeInfo.Pitch;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var src = y * pitch + x * 4;
                    if (src + 3 >= shape.Length)
                    {
                        break;
                    }
                    var dst = (y * width + x) * 4;
                    rgba[dst] = shape[src + 2];
                    rgba[dst + 1] = shape[src + 1];
                    rgba[dst + 2] = shape[src];
                    rgba[dst + 3] = shape[src + 3];
                }
            }
        }

        return new CursorPacket
        {
            X = info.PointerPosition.Position.X - origin.Left,
            Y = info.PointerPosition.Position.Y - origin.Top,
            HotX = hotX,
            HotY = hotY,
            Visible = info.PointerPosition.Visible,
            Rgba = rgba,
            Width = width,
            Height = height
        };
    }

    private static bool TryOpenOutput(IDXGIFactory1 factory, MonitorDesc monitor, out IDXGIAdapter1 adapter, out IDXGIOutput output)
    {
        for (uint i = 0; factory.EnumAdapters1(i, out adapter).Success; i++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out output).Success; o++)
            {
                var desc = output.Description;
                if (desc.DesktopCoordinates.Left == monitor.Bounds.Left &&
                    desc.DesktopCoordinates.Top == monitor.Bounds.Top &&
                    desc.DesktopCoordinates.Right == monitor.Bounds.Right &&
                    desc.DesktopCoordinates.Bottom == monitor.Bounds.Bottom)
                {
                    return true;
                }
                output.Dispose();
            }
            adapter.Dispose();
        }

        adapter = null!;
        output = null!;
        return false;
    }
}
