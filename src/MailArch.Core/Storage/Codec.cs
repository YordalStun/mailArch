using ZstdSharp;

namespace MailArch.Core.Storage;

/// <summary>How a blob is encoded inside a pack file.</summary>
public enum BlobCodec : byte
{
    Stored = 0,     // incompressible (jpg, zip, ...), kept as is
    Zstd = 1,
    ZstdDict = 2,   // zstd with a trained per-account dictionary
    Block = 3,      // inside a block of many messages compressed together (blocks table)
    JpegXl = 4,     // a JPEG losslessly recompressed with JPEG XL; rebuilds the exact file
}

/// <summary>
/// zstd compression with optional trained dictionaries. Compressor/decompressor
/// instances are not thread safe, so each call rents its own.
/// </summary>
public static class Codec
{
    /// <summary>Below this ratio (compressed / raw) the blob is stored uncompressed.</summary>
    public const double StoreThreshold = 0.97;

    public static (BlobCodec codec, byte[] data) Compress(ReadOnlySpan<byte> raw, int level, byte[]? dictionary)
    {
        if (raw.Length < 64)
            return (BlobCodec.Stored, raw.ToArray());

        using var c = new Compressor(level);
        if (dictionary != null)
            c.LoadDictionary(dictionary);
        var packed = c.Wrap(raw).ToArray();
        if (packed.Length >= raw.Length * StoreThreshold)
            return (BlobCodec.Stored, raw.ToArray());
        return (dictionary != null ? BlobCodec.ZstdDict : BlobCodec.Zstd, packed);
    }

    public static byte[] Decompress(BlobCodec codec, ReadOnlySpan<byte> data, int rawLength, byte[]? dictionary)
    {
        switch (codec)
        {
            case BlobCodec.Stored:
                return data.ToArray();
            case BlobCodec.Zstd:
            case BlobCodec.ZstdDict:
                using (var d = new Decompressor())
                {
                    if (codec == BlobCodec.ZstdDict)
                    {
                        if (dictionary == null) throw new InvalidDataException("Blob needs a dictionary that is missing.");
                        d.LoadDictionary(dictionary);
                    }
                    var output = new byte[rawLength];
                    var written = d.Unwrap(data, output.AsSpan());
                    if (written != rawLength) throw new InvalidDataException("Blob decompressed to an unexpected size.");
                    return output;
                }
            case BlobCodec.JpegXl:
                var jpeg = JpegXl.Decode(data.ToArray(), rawLength);
                if (jpeg.Length != rawLength) throw new InvalidDataException("A stored photo rebuilt to an unexpected size.");
                return jpeg;
            default:
                throw new InvalidDataException($"Unknown codec {codec}.");
        }
    }

    /// <summary>Trains a zstd dictionary from sample messages. Returns null if training fails.</summary>
    public static byte[]? TrainDictionary(IReadOnlyList<byte[]> samples, int capacity = 112 * 1024)
    {
        if (samples.Count < 32) return null;
        try
        {
            var dict = DictBuilder.TrainFromBuffer(samples, capacity);
            return dict.Length > 0 ? dict.ToArray() : null;
        }
        catch (ZstdException)
        {
            return null;
        }
    }
}
