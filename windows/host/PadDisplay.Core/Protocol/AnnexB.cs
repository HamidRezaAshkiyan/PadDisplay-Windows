namespace PadDisplay.Core;

public readonly record struct NalUnit(int HevcType, int AvcType, byte[] Data);

public static class AnnexB
{
    public static List<NalUnit> Split(ReadOnlySpan<byte> data)
    {
        var units = new List<NalUnit>();
        var start = FindStart(data, 0, out var startLen);
        if (start < 0)
        {
            if (data.Length > 0)
            {
                units.Add(Describe(data.ToArray()));
            }
            return units;
        }

        var nalStart = start + startLen;
        while (nalStart < data.Length)
        {
            var next = FindStart(data, nalStart, out var nextLen);
            var nalEnd = next < 0 ? data.Length : next;
            if (nalEnd > nalStart)
            {
                units.Add(Describe(data.Slice(nalStart, nalEnd - nalStart).ToArray()));
            }
            if (next < 0)
            {
                break;
            }
            nalStart = next + nextLen;
        }

        return units;
    }

    public static byte[] EnsureAnnexB(ReadOnlySpan<byte> sample)
    {
        if (HasStartCode(sample))
        {
            return sample.ToArray();
        }

        if (TryLengthPrefixed(sample, 4, out var annex))
        {
            return annex;
        }

        return sample.ToArray();
    }

    public static bool HasStartCode(ReadOnlySpan<byte> data)
    {
        return FindStart(data, 0, out _) >= 0;
    }

    public static bool IsKeyframe(IEnumerable<NalUnit> units, CodecKind codec)
    {
        foreach (var unit in units)
        {
            if (codec == CodecKind.Hevc)
            {
                if (unit.HevcType is 16 or 17 or 18 or 19 or 20 or 21)
                {
                    return true;
                }
            }
            else if (unit.AvcType == 5)
            {
                return true;
            }
        }

        return false;
    }

    private static NalUnit Describe(byte[] nal)
    {
        var avc = nal.Length > 0 ? nal[0] & 0x1F : 0;
        var hevc = nal.Length > 0 ? (nal[0] >> 1) & 0x3F : 0;
        return new NalUnit(hevc, avc, nal);
    }

    private static int FindStart(ReadOnlySpan<byte> data, int from, out int length)
    {
        for (var i = from; i + 3 < data.Length; i++)
        {
            if (i + 3 < data.Length && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1)
            {
                length = 4;
                return i;
            }
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                length = 3;
                return i;
            }
        }

        length = 0;
        return -1;
    }

    private static bool TryLengthPrefixed(ReadOnlySpan<byte> data, int sizeLen, out byte[] annex)
    {
        annex = [];
        if (data.Length < sizeLen + 1)
        {
            return false;
        }

        var parts = new List<byte>();
        var offset = 0;
        var count = 0;
        while (offset + sizeLen <= data.Length)
        {
            var len = 0;
            for (var i = 0; i < sizeLen; i++)
            {
                len = (len << 8) | data[offset + i];
            }
            offset += sizeLen;
            if (len <= 0 || offset + len > data.Length)
            {
                return false;
            }
            parts.Add(0);
            parts.Add(0);
            parts.Add(0);
            parts.Add(1);
            parts.AddRange(data.Slice(offset, len).ToArray());
            offset += len;
            count++;
        }

        if (count == 0 || offset != data.Length)
        {
            return false;
        }

        annex = parts.ToArray();
        return true;
    }
}
