using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace PadDisplay.Core;

public sealed class EncodedAccessUnit
{
    public required CodecKind Codec { get; init; }
    public required bool Keyframe { get; init; }
    public required byte[] AnnexB { get; init; }
    public required long TimestampUnixMs { get; init; }
    public required double EncodeMilliseconds { get; init; }
    public string? CodecString { get; init; }
    public byte[]? Description { get; init; }
}

public sealed class VideoEncoder : IDisposable
{
    private static readonly Guid ForceKey = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid MeanBitrate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid RateControl = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid BFrames = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc7eef1");
    private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    private readonly ID3D11Device _device;
    private readonly IMFTransform _transform;
    private readonly IMFDXGIDeviceManager? _deviceManager;
    private readonly bool _async;
    private readonly bool _gpuInput;
    private readonly int _fps;
    private long _sampleTime;
    private bool _started;
    private string? _codecString;
    private byte[]? _description;
    private bool _outputTypeAccepted;

    private VideoEncoder(
        ID3D11Device device,
        IMFTransform transform,
        IMFDXGIDeviceManager? deviceManager,
        bool asyncMft,
        bool gpuInput,
        CodecKind codec,
        bool hardware,
        int width,
        int height,
        int fps,
        int bitrate)
    {
        _device = device;
        _transform = transform;
        _deviceManager = deviceManager;
        _async = asyncMft;
        _gpuInput = gpuInput;
        Codec = codec;
        Hardware = hardware;
        Width = width;
        Height = height;
        _fps = fps;
        Bitrate = bitrate;
    }

    public CodecKind Codec { get; }
    public bool Hardware { get; }
    public bool GpuInput => _gpuInput;
    public int Width { get; }
    public int Height { get; }
    public int Bitrate { get; }
    public string? CodecString => _codecString;
    public byte[]? Description => _description;

    public static VideoEncoder Create(
        ID3D11Device device,
        CodecKind preferred,
        int width,
        int height,
        int fps,
        bool allowHevc,
        double bitrateMultiplier = 1.0,
        int gopFrames = 60,
        bool avoidHardwareAvc = false)
    {
        MediaFoundationStartup.Ensure();
        var order = new List<CodecKind>();
        if (allowHevc && preferred == CodecKind.Hevc)
        {
            order.Add(CodecKind.Hevc);
        }
        order.Add(CodecKind.Avc);
        if (allowHevc && preferred != CodecKind.Hevc)
        {
            order.Add(CodecKind.Hevc);
        }

        Exception? last = null;
        foreach (var codec in order.Distinct())
        {
            try
            {
                return Open(device, codec, width, height, fps, bitrateMultiplier, gopFrames, avoidHardwareAvc);
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw new InvalidOperationException("No H.265 or H.264 encoder could be opened.", last);
    }

    public EncodedAccessUnit? EncodeNv12(ReadOnlySpan<byte> nv12, long timestampUnixMs, bool forceKeyframe)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var buffer = MediaFactory.MFCreateMemoryBuffer(nv12.Length);
        buffer.Lock(out var ptr, out _, out _);
        try
        {
            Marshal.Copy(nv12.ToArray(), 0, ptr, nv12.Length);
        }
        finally
        {
            buffer.Unlock();
        }
        buffer.CurrentLength = nv12.Length;
        var annex = EncodeBuffer(buffer, forceKeyframe);
        return Finish(annex, timestampUnixMs, started);
    }

    public EncodedAccessUnit? EncodeTexture(ID3D11Texture2D texture, long timestampUnixMs, bool forceKeyframe)
    {
        if (!_gpuInput)
        {
            return null;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        IMFMediaBuffer? buffer = null;
        try
        {
            buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, texture, 0, false);
            var annex = EncodeBuffer(buffer, forceKeyframe);
            return Finish(annex, timestampUnixMs, started);
        }
        finally
        {
            buffer?.Dispose();
        }
    }

    public void Dispose()
    {
        _transform.Dispose();
        _deviceManager?.Dispose();
    }

    private EncodedAccessUnit? Finish(byte[]? annex, long timestampUnixMs, long started)
    {
        if (annex == null || annex.Length == 0)
        {
            return null;
        }

        var normalized = AnnexB.EnsureAnnexB(annex);
        var units = AnnexB.Split(normalized);
        var key = AnnexB.IsKeyframe(units, Codec);
        if (key && _description == null)
        {
            var described = CodecConfig.Describe(Codec, normalized);
            _codecString = described.Codec;
            _description = described.Description;
        }

        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return new EncodedAccessUnit
        {
            Codec = Codec,
            Keyframe = key,
            AnnexB = normalized,
            TimestampUnixMs = timestampUnixMs,
            EncodeMilliseconds = elapsed,
            CodecString = _codecString,
            Description = _description
        };
    }

    private byte[]? EncodeBuffer(IMFMediaBuffer buffer, bool forceKeyframe)
    {
        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        var duration = 10_000_000L / Math.Max(1, _fps);
        sample.SampleTime = _sampleTime;
        sample.SampleDuration = duration;
        _sampleTime += duration;
        if (forceKeyframe)
        {
            sample.Set(ForceKey, 1u);
        }

        if (!_started)
        {
            _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            _started = true;
        }

        if (_async)
        {
            return EncodeAsync(sample);
        }

        _transform.ProcessInput(0, sample, 0);
        return DrainSync();
    }

    private byte[]? EncodeAsync(IMFSample sample)
    {
        using var events = _transform.QueryInterface<IMFMediaEventGenerator>();
        var sent = false;
        byte[]? produced = null;
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        var budget = _description == null ? 500 : 25;
        while (deadline.ElapsedMilliseconds < budget)
        {
            IMFMediaEvent? evt = null;
            try
            {
                evt = events.GetEvent(1);
            }
            catch (SharpGenException ex) when (ex.ResultCode.Code == unchecked((int)0xC00D3E80))
            {
                Thread.Sleep(1);
                continue;
            }
            catch (SharpGenException)
            {
                break;
            }

            using (evt)
            {
                var type = evt!.EventType;
                if (type == MediaEventTypes.TransformNeedInput && !sent)
                {
                    _transform.ProcessInput(0, sample, 0);
                    sent = true;
                    if (produced != null)
                    {
                        return produced;
                    }
                }
                else if (type == MediaEventTypes.TransformHaveOutput)
                {
                    produced = ReadOutput() ?? produced;
                    if (sent && produced != null)
                    {
                        return produced;
                    }
                }
            }
        }

        return produced;
    }

    private byte[]? DrainSync()
    {
        try
        {
            return ReadOutput();
        }
        catch (SharpGenException ex) when (ex.ResultCode.Code == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput.Code)
        {
            return null;
        }
    }

    private byte[]? ReadOutput()
    {
        var info = _transform.GetOutputStreamInfo(0);
        var provides = (info.Flags & (int)OutputStreamInfoFlags.OutputStreamProvidesSamples) != 0;
        IMFSample? owned = null;
        var data = new OutputDataBuffer { StreamID = 0 };
        if (!provides)
        {
            owned = MediaFactory.MFCreateSample();
            var memory = MediaFactory.MFCreateMemoryBuffer((int)Math.Max(info.Size, 256 * 1024));
            owned.AddBuffer(memory);
            memory.Dispose();
            data.Sample = owned;
        }

        try
        {
            var output = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _);
            if (output.Code == unchecked((int)0xC00D6D61))
            {
                AcceptChangedOutputType();
                return ReadOutput();
            }

            if (output.Failure)
            {
                if (output.Code == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput.Code)
                {
                    return null;
                }

                output.CheckError();
            }
            var sample = data.Sample ?? owned;
            if (sample == null)
            {
                return null;
            }
            using var contiguous = sample.ConvertToContiguousBuffer();
            contiguous.Lock(out var ptr, out _, out var current);
            try
            {
                var bytes = new byte[current];
                Marshal.Copy(ptr, bytes, 0, current);
                return bytes;
            }
            finally
            {
                contiguous.Unlock();
            }
        }
        finally
        {
            data.Sample?.Dispose();
            owned?.Dispose();
        }
    }

    private void AcceptChangedOutputType()
    {
        if (_outputTypeAccepted)
        {
            return;
        }

        using var updated = _transform.GetOutputAvailableType(0, 0);
        _transform.SetOutputType(0, updated, 0);
        _outputTypeAccepted = true;
    }

    private static VideoEncoder Open(
        ID3D11Device device,
        CodecKind codec,
        int width,
        int height,
        int fps,
        double bitrateMultiplier,
        int gopFrames,
        bool avoidHardwareAvc)
    {
        var subtype = codec == CodecKind.Hevc ? VideoFormatGuids.Hevc : VideoFormatGuids.H264;
        var bitsPerPixel = codec == CodecKind.Hevc ? 0.07 : 0.11;
        var rawBitrate = width * (long)height * fps * bitsPerPixel * Math.Clamp(bitrateMultiplier, 0.35, 2.5);
        var bitrate = Math.Clamp((int)rawBitrate, 2_000_000, 24_000_000);
        // Intel hardware H.264 MFT can ignore force-key / GOP size on some drivers,
        // so fall back to software H.264 only on Intel adapters while keeping NVENC/AMF hardware H.264.
        var skipHw = codec == CodecKind.Avc && avoidHardwareAvc;
        IMFActivate? activate = skipHw ? null : FindActivate(subtype, hardware: true);
        var hardware = activate != null;
        activate ??= FindActivate(subtype, hardware: false);
        if (activate == null)
        {
            throw new InvalidOperationException($"No {codec} encoder is installed.");
        }

        using (activate)
        {
            var transform = activate.ActivateObject<IMFTransform>();
            try
            {
                var attrs = transform.Attributes;
                var asyncMft = ReadFlag(attrs, TransformAttributeKeys.TransformAsync);
                if (asyncMft)
                {
                    attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
                }
                attrs.Set(LowLatency, 1u);
                TrySet(attrs, BFrames, 0u);
                TrySet(attrs, GopSize, (uint)Math.Clamp(gopFrames, 15, 240));
                TrySet(attrs, MeanBitrate, (uint)bitrate);
                TrySet(attrs, RateControl, 0u);

                IMFDXGIDeviceManager? manager = null;
                var gpu = false;
                try
                {
                    manager = MediaFactory.MFCreateDXGIDeviceManager();
                    manager.ResetDevice(device);
                    transform.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)manager.NativePointer);
                    gpu = TryConfigure(transform, width, height, fps, bitrate, subtype, gpuInput: true);
                }
                catch
                {
                    manager?.Dispose();
                    manager = null;
                    gpu = false;
                }

                if (!gpu)
                {
                    manager?.Dispose();
                    manager = null;
                    if (!TryConfigure(transform, width, height, fps, bitrate, subtype, gpuInput: false))
                    {
                        throw new InvalidOperationException($"Encoder rejected {width}x{height} {codec}.");
                    }
                }

                return new VideoEncoder(device, transform, manager, asyncMft, gpu, codec, hardware, width, height, fps, bitrate);
            }
            catch
            {
                transform.Dispose();
                throw;
            }
        }
    }

    private static bool TryConfigure(IMFTransform transform, int width, int height, int fps, int bitrate, Guid subtype, bool gpuInput)
    {
        using var output = MediaFactory.MFCreateMediaType();
        output.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        output.Set(MediaTypeAttributeKeys.Subtype, subtype);
        output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrate);
        output.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
        output.Set(MediaTypeAttributeKeys.FrameSize, PackSize(width, height));
        output.Set(MediaTypeAttributeKeys.FrameRate, PackSize(fps, 1));
        output.Set(MediaTypeAttributeKeys.PixelAspectRatio, PackSize(1, 1));
        output.Set(LowLatency, 1u);
        try
        {
            transform.SetOutputType(0, output, 0);
        }
        catch
        {
            return false;
        }

        using var input = MediaFactory.MFCreateMediaType();
        input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        input.Set(MediaTypeAttributeKeys.Subtype, gpuInput ? VideoFormatGuids.NV12 : VideoFormatGuids.NV12);
        input.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
        input.Set(MediaTypeAttributeKeys.FrameSize, PackSize(width, height));
        input.Set(MediaTypeAttributeKeys.FrameRate, PackSize(fps, 1));
        input.Set(MediaTypeAttributeKeys.PixelAspectRatio, PackSize(1, 1));
        try
        {
            transform.SetInputType(0, input, 0);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IMFActivate? FindActivate(Guid subtype, bool hardware)
    {
        var flags = hardware ? 0x4u | 0x40u : 0x1u | 0x40u;
        var info = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = subtype };
        MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, flags, null, info, out var pointer, out var count);
        if (pointer == IntPtr.Zero || count == 0)
        {
            return null;
        }

        try
        {
            var first = Marshal.ReadIntPtr(pointer);
            for (var i = 1; i < count; i++)
            {
                var extra = Marshal.ReadIntPtr(pointer, i * IntPtr.Size);
                Marshal.Release(extra);
            }
            return new IMFActivate(first);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    private static bool ReadFlag(IMFAttributes attributes, Guid key)
    {
        try
        {
            return attributes.GetUInt32(key) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TrySet(IMFAttributes attributes, Guid key, uint value)
    {
        try
        {
            attributes.Set(key, value);
        }
        catch
        {
            // Codec-specific knobs are best-effort. Low-latency mode is also set on the media type.
        }
    }

    private static ulong PackSize(int high, int low) => ((ulong)(uint)high << 32) | (uint)low;
}

public static class MediaFoundationStartup
{
    private static int _started;

    public static void Ensure()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            MediaFactory.MFStartup(false).CheckError();
        }
    }
}
