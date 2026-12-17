using System.Buffers.Binary;

namespace MailArch.Core.Web;

/// <summary>
/// Identifies images and fonts by their bytes (never by name or claimed type) and reads image
/// sizes from the header only. Nothing here decodes a picture: saved images are only ever drawn
/// by the viewer's sandboxed browser engine. Huge dimensions ("image bombs") are refused here.
/// </summary>
public static class Sniff
{
    public const int MaxSide = 20_000;
    public const long MaxPixels = 100_000_000;

    /// <summary>The image type and size, or null if this is not an image we accept.</summary>
    public static (string mime, int width, int height)? Image(ReadOnlySpan<byte> b)
    {
        (string, int, int)? r = null;
        try
        {
            if (b.Length > 24 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) && b.Slice(12, 4).SequenceEqual("IHDR"u8))
                r = ("image/png", (int)BinaryPrimitives.ReadUInt32BigEndian(b[16..]), (int)BinaryPrimitives.ReadUInt32BigEndian(b[20..]));
            else if (b.Length > 10 && (b[..6].SequenceEqual("GIF87a"u8) || b[..6].SequenceEqual("GIF89a"u8)))
                r = ("image/gif", BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), BinaryPrimitives.ReadUInt16LittleEndian(b[8..]));
            else if (b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
                r = Jpeg(b);
            else if (b.Length > 30 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8))
                r = WebP(b);
        }
        catch (ArgumentOutOfRangeException) { return null; } // truncated header
        if (r is not { } v) return null;
        if (v.Item2 <= 0 || v.Item3 <= 0 || v.Item2 > MaxSide || v.Item3 > MaxSide || (long)v.Item2 * v.Item3 > MaxPixels) return null;
        return v;
    }

    /// <summary>A web font type, or null.</summary>
    public static string? Font(ReadOnlySpan<byte> b)
    {
        if (b.Length < 12) return null;
        if (b[..4].SequenceEqual("wOFF"u8)) return "font/woff";
        if (b[..4].SequenceEqual("wOF2"u8)) return "font/woff2";
        if (b[..4].SequenceEqual("OTTO"u8)) return "font/otf";
        if (b[..4].SequenceEqual(new byte[] { 0, 1, 0, 0 })) return "font/ttf";
        return null;
    }

    private static (string, int, int)? Jpeg(ReadOnlySpan<byte> b)
    {
        var i = 2;
        while (i + 9 < b.Length)
        {
            if (b[i] != 0xFF) { i++; continue; }
            var marker = b[i + 1];
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7) or 0xFF) { i += marker == 0xFF ? 1 : 2; continue; }
            var len = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]);
            if (len < 2) return null;
            // Start-of-frame markers (not DHT C4, JPG C8, DAC CC) carry the size.
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                return ("image/jpeg", BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..]));
            if (marker == 0xDA) return null; // image data before any size: not a usable JPEG
            i += 2 + len;
        }
        return null;
    }

    private static (string, int, int)? WebP(ReadOnlySpan<byte> b)
    {
        var chunk = b.Slice(12, 4);
        if (chunk.SequenceEqual("VP8 "u8) && b[23] == 0x9D && b[24] == 0x01 && b[25] == 0x2A)
            return ("image/webp", BinaryPrimitives.ReadUInt16LittleEndian(b[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(b[28..]) & 0x3FFF);
        if (chunk.SequenceEqual("VP8L"u8) && b[20] == 0x2F)
        {
            var v = BinaryPrimitives.ReadUInt32LittleEndian(b[21..]);
            return ("image/webp", (int)(v & 0x3FFF) + 1, (int)((v >> 14) & 0x3FFF) + 1);
        }
        if (chunk.SequenceEqual("VP8X"u8))
            return ("image/webp", (b[24] | b[25] << 8 | b[26] << 16) + 1, (b[27] | b[28] << 8 | b[29] << 16) + 1);
        return null;
    }
}
