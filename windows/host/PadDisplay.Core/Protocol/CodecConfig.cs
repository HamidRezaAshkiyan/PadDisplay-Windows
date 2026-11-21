namespace PadDisplay.Core;

public static class CodecConfig
{
    public static string AvcCodecString(ReadOnlySpan<byte> spsNal)
    {
        var rbsp = Rbsp(spsNal, headerBytes: 1);
        if (rbsp.Length < 3)
        {
            return "avc1.640028";
        }

        return $"avc1.{rbsp[0]:X2}{rbsp[1]:X2}{rbsp[2]:X2}";
    }

    public static string HevcCodecString(ReadOnlySpan<byte> spsNal)
    {
        try
        {
            var rbsp = Rbsp(spsNal, headerBytes: 2);
            var reader = new BitReader(rbsp);
            _ = reader.ReadBits(4);
            var maxSubLayersMinus1 = reader.ReadBits(3);
            _ = reader.ReadBit();
            var space = reader.ReadBits(2);
            var tier = reader.ReadBit() != 0;
            var profile = reader.ReadBits(5);
            var compat = reader.ReadBits(32);
            Span<byte> constraints = stackalloc byte[6];
            for (var i = 0; i < 6; i++)
            {
                constraints[i] = (byte)reader.ReadBits(8);
            }
            var level = reader.ReadBits(8);
            _ = maxSubLayersMinus1;

            var spacePrefix = space switch { 1 => "A", 2 => "B", 3 => "C", _ => "" };
            var compatHex = compat.ToString("X").TrimEnd('0');
            if (compatHex.Length == 0)
            {
                compatHex = "0";
            }
            var constraintHex = Convert.ToHexString(constraints).TrimEnd('0');
            if (constraintHex.Length == 0)
            {
                constraintHex = "0";
            }
            return $"hev1.{spacePrefix}{profile}.{compatHex}.{(tier ? "H" : "L")}{level}.{constraintHex}";
        }
        catch
        {
            return "hev1.1.6.L120.B0";
        }
    }

    public static byte[] BuildAvcC(byte[] sps, byte[] pps)
    {
        var rbsp = Rbsp(sps, 1);
        var profile = rbsp.Length > 0 ? rbsp[0] : (byte)0x64;
        var compat = rbsp.Length > 1 ? rbsp[1] : (byte)0;
        var level = rbsp.Length > 2 ? rbsp[2] : (byte)0x28;
        var buffer = new byte[11 + sps.Length + pps.Length];
        var o = 0;
        buffer[o++] = 1;
        buffer[o++] = profile;
        buffer[o++] = compat;
        buffer[o++] = level;
        buffer[o++] = 0xFF;
        buffer[o++] = 0xE1;
        buffer[o++] = (byte)(sps.Length >> 8);
        buffer[o++] = (byte)sps.Length;
        sps.CopyTo(buffer.AsSpan(o));
        o += sps.Length;
        buffer[o++] = 1;
        buffer[o++] = (byte)(pps.Length >> 8);
        buffer[o++] = (byte)pps.Length;
        pps.CopyTo(buffer.AsSpan(o));
        return buffer;
    }

    public static byte[] BuildHvcC(byte[] vps, byte[] sps, byte[] pps)
    {
        var profileSpace = 0;
        var tier = 0;
        var profile = 1;
        uint compat = 0x60000000;
        Span<byte> constraints = stackalloc byte[6];
        constraints.Clear();
        var level = 120;
        try
        {
            var rbsp = Rbsp(sps, 2);
            var reader = new BitReader(rbsp);
            _ = reader.ReadBits(4);
            _ = reader.ReadBits(3);
            _ = reader.ReadBit();
            profileSpace = reader.ReadBits(2);
            tier = reader.ReadBit();
            profile = reader.ReadBits(5);
            compat = (uint)reader.ReadBits(32);
            for (var i = 0; i < 6; i++)
            {
                constraints[i] = (byte)reader.ReadBits(8);
            }
            level = reader.ReadBits(8);
        }
        catch
        {
            // Keep Main profile defaults when the SPS is unexpected.
        }

        var arrays = new (byte type, byte[] nal)[] { (32, vps), (33, sps), (34, pps) };
        var size = 23;
        foreach (var array in arrays)
        {
            size += 3 + 2 + array.nal.Length;
        }

        var buffer = new byte[size];
        var o = 0;
        buffer[o++] = 1;
        buffer[o++] = (byte)((profileSpace << 6) | (tier << 5) | (profile & 0x1F));
        buffer[o++] = (byte)(compat >> 24);
        buffer[o++] = (byte)(compat >> 16);
        buffer[o++] = (byte)(compat >> 8);
        buffer[o++] = (byte)compat;
        constraints.CopyTo(buffer.AsSpan(o));
        o += 6;
        buffer[o++] = (byte)level;
        buffer[o++] = 0xF0;
        buffer[o++] = 0x00;
        buffer[o++] = 0xFC;
        buffer[o++] = 0xFD;
        buffer[o++] = 0xF8;
        buffer[o++] = 0xF8;
        buffer[o++] = 0x00;
        buffer[o++] = 0x00;
        buffer[o++] = 0x0F;
        buffer[o++] = 0x03;
        foreach (var array in arrays)
        {
            buffer[o++] = (byte)(0x80 | array.type);
            buffer[o++] = 0;
            buffer[o++] = 1;
            buffer[o++] = (byte)(array.nal.Length >> 8);
            buffer[o++] = (byte)array.nal.Length;
            array.nal.CopyTo(buffer.AsSpan(o));
            o += array.nal.Length;
        }

        return buffer;
    }

    public static (string Codec, byte[]? Description) Describe(CodecKind codec, ReadOnlySpan<byte> annexB)
    {
        var units = AnnexB.Split(annexB);
        if (codec == CodecKind.Hevc)
        {
            var vps = units.FirstOrDefault(u => u.HevcType == 32).Data;
            var sps = units.FirstOrDefault(u => u.HevcType == 33).Data;
            var pps = units.FirstOrDefault(u => u.HevcType == 34).Data;
            if (sps == null || pps == null || vps == null)
            {
                return ("hev1.1.6.L120.B0", null);
            }
            return (HevcCodecString(sps), BuildHvcC(vps, sps, pps));
        }

        var avcSps = units.FirstOrDefault(u => u.AvcType == 7).Data;
        var avcPps = units.FirstOrDefault(u => u.AvcType == 8).Data;
        if (avcSps == null || avcPps == null)
        {
            return ("avc1.640028", null);
        }
        return (AvcCodecString(avcSps), BuildAvcC(avcSps, avcPps));
    }

    private static byte[] Rbsp(ReadOnlySpan<byte> nal, int headerBytes)
    {
        if (nal.Length <= headerBytes)
        {
            return [];
        }
        var payload = nal[headerBytes..];
        var output = new List<byte>(payload.Length);
        var zeros = 0;
        foreach (var b in payload)
        {
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            output.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return output.ToArray();
    }

    private sealed class BitReader
    {
        private readonly byte[] _data;
        private int _bit;

        public BitReader(byte[] data) => _data = data;

        public int ReadBit() => ReadBits(1);

        public int ReadBits(int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++)
            {
                var byteIndex = _bit / 8;
                if (byteIndex >= _data.Length)
                {
                    throw new EndOfStreamException();
                }
                var shift = 7 - (_bit % 8);
                value = (value << 1) | ((_data[byteIndex] >> shift) & 1);
                _bit++;
            }
            return value;
        }
    }
}
