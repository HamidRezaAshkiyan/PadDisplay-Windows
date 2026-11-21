using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace PadDisplay.Core;

public sealed class Nv12Converter : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly int _width;
    private readonly int _height;
    private readonly ID3D11VideoDevice? _video;
    private readonly ID3D11VideoContext? _videoContext;
    private readonly ID3D11VideoProcessorEnumerator? _enumerator;
    private readonly ID3D11VideoProcessor? _processor;
    private readonly ID3D11Texture2D? _nv12;
    private readonly ID3D11VideoProcessorOutputView? _outputView;

    public Nv12Converter(ID3D11Device device, ID3D11DeviceContext context, int width, int height)
    {
        _device = device;
        _context = context;
        _width = width;
        _height = height;
        try
        {
            _video = device.QueryInterface<ID3D11VideoDevice>();
            _videoContext = context.QueryInterface<ID3D11VideoContext>();
            var content = new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputFrameRate = new Rational(60, 1),
                InputWidth = (uint)width,
                InputHeight = (uint)height,
                OutputFrameRate = new Rational(60, 1),
                OutputWidth = (uint)width,
                OutputHeight = (uint)height,
                Usage = VideoUsage.PlaybackNormal
            };
            _video.CreateVideoProcessorEnumerator(ref content, out _enumerator);
            _video.CreateVideoProcessor(_enumerator, 0, out _processor);
            _nv12 = CreateTex(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget
            });
            var outDesc = new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D
            };
            _video.CreateVideoProcessorOutputView(_nv12, _enumerator, outDesc, out _outputView);
        }
        catch
        {
            DisposeGpu();
        }
    }

    public bool GpuReady => _processor != null && _nv12 != null;

    public ID3D11Texture2D? TryConvert(ID3D11Texture2D source)
    {
        if (_video == null || _videoContext == null || _enumerator == null || _processor == null || _nv12 == null || _outputView == null)
        {
            return null;
        }

        var inDesc = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0 }
        };
        _video.CreateVideoProcessorInputView(source, _enumerator, inDesc, out var input);
        using (input)
        {
            var stream = new VideoProcessorStream
            {
                Enable = true,
                OutputIndex = 0,
                InputFrameOrField = 0,
                InputSurface = input
            };
            _videoContext.VideoProcessorBlt(_processor, _outputView, 0, 1, [stream]);
        }

        return _nv12;
    }

    public byte[]? ReadNv12(ID3D11Texture2D source)
    {
        if (GpuReady && _nv12 != null && TryConvert(source) != null)
        {
            return ReadTexture(_nv12, Format.NV12);
        }

        return ReadBgraAndConvert(source);
    }

    private ID3D11Texture2D CreateTex(Texture2DDescription description) => _device.CreateTexture2D(description);

    public void Dispose() => DisposeGpu();

    private byte[]? ReadTexture(ID3D11Texture2D source, Format format)
    {
        var desc = source.Description;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        desc.MiscFlags = ResourceOptionFlags.None;
        using var staging = CreateTex(desc);
        _context.CopyResource(staging, source);
        var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            if (format == Format.NV12)
            {
                var size = _width * _height * 3 / 2;
                var bytes = new byte[size];
                var ySize = _width * _height;
                for (var y = 0; y < _height; y++)
                {
                    Marshal.Copy(mapped.DataPointer + y * (int)mapped.RowPitch, bytes, y * _width, _width);
                }
                var uvHeight = _height / 2;
                var uvSrc = mapped.DataPointer + (int)mapped.RowPitch * _height;
                for (var y = 0; y < uvHeight; y++)
                {
                    Marshal.Copy(uvSrc + y * (int)mapped.RowPitch, bytes, ySize + y * _width, _width);
                }
                return bytes;
            }
        }
        finally
        {
            _context.Unmap(staging, 0);
        }

        return null;
    }

    private byte[]? ReadBgraAndConvert(ID3D11Texture2D source)
    {
        var desc = source.Description;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        desc.MiscFlags = ResourceOptionFlags.None;
        using var staging = CreateTex(desc);
        _context.CopyResource(staging, source);
        var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var nv12 = new byte[_width * _height * 3 / 2];
            BgraToNv12(mapped.DataPointer, (int)mapped.RowPitch, nv12, _width, _height);
            return nv12;
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }

    private static unsafe void BgraToNv12(IntPtr source, int pitch, byte[] nv12, int width, int height)
    {
        var src = (byte*)source;
        fixed (byte* dst = nv12)
        {
            var yPlane = dst;
            var uvPlane = dst + width * height;
            for (var y = 0; y < height; y += 2)
            {
                var row0 = src + y * pitch;
                var row1 = src + Math.Min(y + 1, height - 1) * pitch;
                for (var x = 0; x < width; x += 2)
                {
                    var p00 = row0 + x * 4;
                    var p01 = row0 + Math.Min(x + 1, width - 1) * 4;
                    var p10 = row1 + x * 4;
                    var p11 = row1 + Math.Min(x + 1, width - 1) * 4;
                    yPlane[y * width + x] = Y(p00);
                    yPlane[y * width + x + 1] = Y(p01);
                    yPlane[(y + 1) * width + x] = Y(p10);
                    yPlane[(y + 1) * width + x + 1] = Y(p11);
                    var u = (byte)((U(p00) + U(p01) + U(p10) + U(p11)) / 4);
                    var v = (byte)((V(p00) + V(p01) + V(p10) + V(p11)) / 4);
                    var uv = (y / 2) * width + x;
                    uvPlane[uv] = u;
                    uvPlane[uv + 1] = v;
                }
            }
        }
    }

    private static unsafe byte Y(byte* p) => (byte)Math.Clamp(((66 * p[2] + 129 * p[1] + 25 * p[0] + 128) >> 8) + 16, 0, 255);
    private static unsafe byte U(byte* p) => (byte)Math.Clamp(((-38 * p[2] - 74 * p[1] + 112 * p[0] + 128) >> 8) + 128, 0, 255);
    private static unsafe byte V(byte* p) => (byte)Math.Clamp(((112 * p[2] - 94 * p[1] - 18 * p[0] + 128) >> 8) + 128, 0, 255);

    private void DisposeGpu()
    {
        _outputView?.Dispose();
        _nv12?.Dispose();
        _processor?.Dispose();
        _enumerator?.Dispose();
        _videoContext?.Dispose();
        _video?.Dispose();
    }
}
