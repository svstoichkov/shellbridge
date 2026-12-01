using System.IO.Compression;

namespace Shellbridge;

/// <summary>Minimal PNG encoder: 8-bit RGB, per-row Sub/Up filter, zlib from the BCL.</summary>
static class Png
{
    static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] EncodeBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var stride = width * 3;
        var filtered = new byte[(stride + 1) * height];
        var prev = new byte[stride];
        var cur = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var src = bgra.Slice(y * width * 4, width * 4);
            for (int i = 0, o = 0; i < src.Length; i += 4, o += 3)
            {
                cur[o] = src[i + 2];
                cur[o + 1] = src[i + 1];
                cur[o + 2] = src[i];
            }
            // Pick Sub or Up, whichever leaves smaller values (the usual heuristic).
            long sumSub = 0, sumUp = 0;
            for (var i = 0; i < stride; i++)
            {
                int sub = (sbyte)(cur[i] - (i >= 3 ? cur[i - 3] : 0));
                int up = (sbyte)(cur[i] - prev[i]);
                sumSub += sub < 0 ? -sub : sub;
                sumUp += up < 0 ? -up : up;
            }
            var row = y * (stride + 1);
            var useUp = y > 0 && sumUp < sumSub;
            filtered[row] = (byte)(useUp ? 2 : 1);
            for (var i = 0; i < stride; i++)
                filtered[row + 1 + i] = (byte)(cur[i] - (useUp ? prev[i] : (i >= 3 ? cur[i - 3] : 0)));
            (prev, cur) = (cur, prev);
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, (uint)width);
        WriteBE(ihdr, 4, (uint)height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // truecolor RGB
        Chunk(ms, "IHDR", ihdr);
        using (var idat = new MemoryStream())
        {
            using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true)) z.Write(filtered);
            Chunk(ms, "IDAT", idat.ToArray());
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    static void Chunk(Stream s, string type, byte[] data)
    {
        var header = new byte[8];
        WriteBE(header, 0, (uint)data.Length);
        for (var i = 0; i < 4; i++) header[4 + i] = (byte)type[i];
        s.Write(header);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, header.AsSpan(4, 4)), data) ^ 0xFFFFFFFF;
        var tail = new byte[4];
        WriteBE(tail, 0, crc);
        s.Write(tail);
    }

    static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    static void WriteBE(byte[] b, int offset, uint v)
    {
        b[offset] = (byte)(v >> 24);
        b[offset + 1] = (byte)(v >> 16);
        b[offset + 2] = (byte)(v >> 8);
        b[offset + 3] = (byte)v;
    }
}
