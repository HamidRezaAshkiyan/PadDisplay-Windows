using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PadDisplay.Core;

/// <summary>
/// Fast GDI+ JPEG frame encoder for zero-setup Instant HTTP mode (when WebCodecs is unavailable over plain HTTP).
/// </summary>
public sealed class JpegEncoder : IDisposable
{
    private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo
        .GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private Bitmap? _sourceBitmap;
    private Bitmap? _scaledBitmap;
    private int _srcW;
    private int _srcH;
    private int _dstW;
    private int _dstH;

    public byte[]? EncodeBgra(IntPtr bgraPointer, int rowPitch, int width, int height, long quality = 72, int maxWidth = 1440)
    {
        if (JpegCodec == null || bgraPointer == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return null;
        }

        EnsureBitmaps(width, height, maxWidth);
        if (_sourceBitmap == null)
        {
            return null;
        }

        var rect = new Rectangle(0, 0, width, height);
        var locked = _sourceBitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var copyBytes = Math.Min(Math.Abs(locked.Stride), rowPitch);
            for (var y = 0; y < height; y++)
            {
                var srcRow = bgraPointer + y * rowPitch;
                var dstRow = locked.Scan0 + y * locked.Stride;
                unsafe
                {
                    Buffer.MemoryCopy((void*)srcRow, (void*)dstRow, locked.Stride, copyBytes);
                }
            }
        }
        finally
        {
            _sourceBitmap.UnlockBits(locked);
        }

        Bitmap target;
        if (_scaledBitmap != null && (_dstW != _srcW || _dstH != _srcH))
        {
            using var g = Graphics.FromImage(_scaledBitmap);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.SmoothingMode = SmoothingMode.None;
            g.DrawImage(_sourceBitmap, 0, 0, _dstW, _dstH);
            target = _scaledBitmap;
        }
        else
        {
            target = _sourceBitmap;
        }

        using var encParams = new EncoderParameters(1);
        encParams.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 20L, 95L));
        using var ms = new MemoryStream(64 * 1024);
        target.Save(ms, JpegCodec, encParams);
        return ms.ToArray();
    }

    private void EnsureBitmaps(int width, int height, int maxWidth)
    {
        var dstW = width;
        var dstH = height;
        if (maxWidth > 0 && width > maxWidth)
        {
            dstW = maxWidth & ~1;
            dstH = Math.Max(2, (int)Math.Round(height * (dstW / (double)width)) & ~1);
        }

        if (_sourceBitmap == null || _srcW != width || _srcH != height)
        {
            _sourceBitmap?.Dispose();
            _sourceBitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            _srcW = width;
            _srcH = height;
        }

        if (dstW != width || dstH != height)
        {
            if (_scaledBitmap == null || _dstW != dstW || _dstH != dstH)
            {
                _scaledBitmap?.Dispose();
                _scaledBitmap = new Bitmap(dstW, dstH, PixelFormat.Format32bppRgb);
                _dstW = dstW;
                _dstH = dstH;
            }
        }
        else if (_scaledBitmap != null)
        {
            _scaledBitmap.Dispose();
            _scaledBitmap = null;
            _dstW = width;
            _dstH = height;
        }
    }

    public void Dispose()
    {
        _scaledBitmap?.Dispose();
        _sourceBitmap?.Dispose();
        _scaledBitmap = null;
        _sourceBitmap = null;
    }
}
