using System.Buffers.Binary;
using System.IO.Compression;

namespace Heron.AI.ComputerUse;

/// <summary>Zero-dependency managed PNG encoder for 32-bit BGRA buffers (RGB24 output).</summary>
public static class PngEncoder
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] EncodeBgra32(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        if (bgra.Length < width * height * 4)
            throw new ArgumentException("BGRA buffer is smaller than width * height * 4.", nameof(bgra));

        var rawStride = 1 + width * 3;
        var raw = new byte[rawStride * height];
        for (var y = 0; y < height; y++)
        {
            var dstRow = y * rawStride;
            raw[dstRow] = 0; // Filter type 0 (None)
            var srcRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var s = srcRow + x * 4;
                var d = dstRow + 1 + x * 3;
                raw[d] = bgra[s + 2];     // R
                raw[d + 1] = bgra[s + 1]; // G
                raw[d + 2] = bgra[s];     // B
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(raw, 0, raw.Length);
            compressed = ms.ToArray();
        }

        using var output = new MemoryStream(compressed.Length + 128);
        // PNG signature
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        // IHDR
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // color type: Truecolor (RGB)
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WriteChunk(output, "IHDR"u8, ihdr);

        // IDAT
        WriteChunk(output, "IDAT"u8, compressed);

        // IEND
        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    public static (byte[] Buffer, int Width, int Height, double Scale) DownscaleBgra32(
        ReadOnlySpan<byte> src, int srcW, int srcH, double? requestedScale, int? maxEdge)
    {
        var scale = requestedScale is > 0 and < 1.0 ? requestedScale.Value : 1.0;
        if (maxEdge is > 0)
        {
            var longest = Math.Max(srcW, srcH);
            if (longest * scale > maxEdge.Value)
                scale = (double)maxEdge.Value / longest;
        }

        var dstW = Math.Max(1, (int)Math.Round(srcW * scale));
        var dstH = Math.Max(1, (int)Math.Round(srcH * scale));
        if (dstW >= srcW && dstH >= srcH)
            return (src[..(srcW * srcH * 4)].ToArray(), srcW, srcH, 1.0);

        var dst = new byte[dstW * dstH * 4];
        var xRatio = (double)srcW / dstW;
        var yRatio = (double)srcH / dstH;
        for (var y = 0; y < dstH; y++)
        {
            var sy = Math.Min(srcH - 1, (int)(y * yRatio));
            var srcRow = sy * srcW * 4;
            var dstRow = y * dstW * 4;
            for (var x = 0; x < dstW; x++)
            {
                var sx = Math.Min(srcW - 1, (int)(x * xRatio));
                var s = srcRow + sx * 4;
                var d = dstRow + x * 4;
                dst[d] = src[s];
                dst[d + 1] = src[s + 1];
                dst[d + 2] = src[s + 2];
                dst[d + 3] = 255;
            }
        }
        return (dst, dstW, dstH, (double)dstW / srcW);
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        output.Write(lenBytes);
        output.Write(type);
        if (!data.IsEmpty) output.Write(data);

        var crc = 0xFFFFFFFFu;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
