using System.Text;
using MimeKit;

namespace MailArch.Core.Storage;

/// <summary>A base64 attachment cut out of the raw message and stored as decoded binary.</summary>
public sealed class ExtractedPart
{
    public int Index { get; init; }
    /// <summary>Offset of the base64 text in the original message.</summary>
    public long Offset { get; init; }
    /// <summary>Length of the base64 text in the original message.</summary>
    public int EncodedLength { get; init; }
    public int LineLength { get; init; }
    public bool Crlf { get; init; }
    public byte[] Decoded { get; init; } = Array.Empty<byte>();
}

public sealed class PartListing
{
    public int Index { get; init; }
    public string FileName { get; init; } = "";
    public string ContentType { get; init; } = "";
    public long Size { get; init; }
    public bool Inline { get; init; }
    public string? ContentId { get; init; }
    public ExtractedPart? Extracted { get; set; }
}

public sealed class SplitResult
{
    /// <summary>The message with extracted attachment text removed.</summary>
    public byte[] Skeleton { get; init; } = Array.Empty<byte>();
    public List<PartListing> Parts { get; init; } = new();
    public MimeMessage? Message { get; init; }
    public IEnumerable<ExtractedPart> Extracted => Parts.Where(p => p.Extracted != null).Select(p => p.Extracted!);
}

/// <summary>
/// Splits a raw RFC 822 message into a text "skeleton" plus decoded attachments, so that
/// (1) attachments are stored as binary, about 25% smaller than base64,
/// (2) the same attachment in many emails is stored once, and
/// (3) the skeleton is small, text-like and compresses very well with a dictionary.
/// The split is only kept when rebuilding gives back the exact original bytes.
/// </summary>
public static class MimeSplitter
{
    public const int MinExtractBytes = 2048;

    public static SplitResult Split(byte[] raw)
    {
        MimeMessage message;
        List<(long begin, long end)> ranges;
        try
        {
            using var ms = new MemoryStream(raw, writable: false);
            var parser = new OffsetParser(ms);
            message = parser.ParseMessage();
            ranges = parser.ContentRanges;
        }
        catch (FormatException)
        {
            return new SplitResult { Skeleton = raw };
        }

        // The parser reports leaf content in document order; walk the tree in the same order to pair them up.
        var leaves = Leaves(message.Body).ToList();
        var bounds = new Dictionary<MimeEntity, (long headersEnd, long end)>(ReferenceEqualityComparer.Instance);
        if (leaves.Count == ranges.Count)
            for (var i = 0; i < leaves.Count; i++)
                bounds[leaves[i]] = ranges[i];

        var parts = new List<PartListing>();
        var index = 0;
        foreach (var part in AttachmentParts(message))
        {

            var listing = new PartListing
            {
                Index = index++,
                FileName = part.FileName ?? DefaultName(part),
                ContentType = part.ContentType.MimeType,
                Inline = !part.IsAttachment,
                ContentId = part.ContentId,
            };

            if (part.ContentTransferEncoding == ContentEncoding.Base64 && bounds.TryGetValue(part, out var b))
                listing.Extracted = TryExtract(raw, b.headersEnd, b.end, listing.Index);

            parts.Add(new PartListing
            {
                Index = listing.Index,
                FileName = listing.FileName,
                ContentType = listing.ContentType,
                Inline = listing.Inline,
                ContentId = listing.ContentId,
                Extracted = listing.Extracted,
                Size = listing.Extracted?.Decoded.LongLength ?? EstimateSize(part),
            });
        }

        var extracted = parts.Where(p => p.Extracted != null).Select(p => p.Extracted!).OrderBy(p => p.Offset).ToList();
        // Overlapping ranges would mean the offsets are not what we think; keep the raw message.
        for (var i = 1; i < extracted.Count; i++)
            if (extracted[i].Offset < extracted[i - 1].Offset + extracted[i - 1].EncodedLength)
                return Unsplit(raw, parts, message);

        var skeleton = BuildSkeleton(raw, extracted);
        var result = new SplitResult { Skeleton = skeleton, Parts = parts, Message = message };

        // Never trust the split blindly: it must rebuild to the exact original bytes.
        if (extracted.Count > 0 && !Rebuild(skeleton, extracted.Select(e => (e, e.Decoded))).AsSpan().SequenceEqual(raw))
            return Unsplit(raw, parts, message);
        return result;
    }

    /// <summary>
    /// Attachments and inline images in a stable order. The archive's attachment index refers to this order,
    /// so the viewer and the exporter must use this method too.
    /// </summary>
    public static IEnumerable<MimePart> AttachmentParts(MimeMessage message) =>
        message.BodyParts.OfType<MimePart>().Where(p => !(p is TextPart && !p.IsAttachment));

    private static IEnumerable<MimePart> Leaves(MimeEntity? entity)
    {
        switch (entity)
        {
            case Multipart mp:
                foreach (var child in mp)
                    foreach (var leaf in Leaves(child)) yield return leaf;
                break;
            case MessagePart msgPart:
                foreach (var leaf in Leaves(msgPart.Message?.Body)) yield return leaf;
                break;
            case MimePart part:
                yield return part;
                break;
        }
    }

    /// <summary>Records where each leaf part's content starts and ends in the raw bytes.</summary>
    private sealed class OffsetParser(Stream stream) : MimeParser(stream, MimeFormat.Entity, MimeContentStorage.Memory)
    {
        public List<(long begin, long end)> ContentRanges { get; } = new();
        protected override void OnMimePartContentEnd(long beginOffset, int beginLineNumber, long endOffset, int lines, NewLineFormat? newLineFormat, CancellationToken cancellationToken)
        {
            ContentRanges.Add((beginOffset, endOffset));
            base.OnMimePartContentEnd(beginOffset, beginLineNumber, endOffset, lines, newLineFormat, cancellationToken);
        }
    }

    private static SplitResult Unsplit(byte[] raw, List<PartListing> parts, MimeMessage message)
    {
        foreach (var p in parts) p.Extracted = null;
        return new SplitResult { Skeleton = raw, Parts = parts, Message = message };
    }

    private static string DefaultName(MimePart part)
    {
        var ext = MimeTypes.TryGetExtension(part.ContentType.MimeType, out var e) ? e : ".bin";
        return (part.ContentType.MediaType == "image" ? "image" : "attachment") + ext;
    }

    private static long EstimateSize(MimePart part)
    {
        try
        {
            using var counter = new MemoryStream();
            part.Content?.DecodeTo(counter);
            return counter.Length;
        }
        catch { return 0; }
    }

    private static bool IsB64(byte c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '/' || c == '=';

    private static ExtractedPart? TryExtract(byte[] raw, long headersEnd, long end, int index)
    {
        if (headersEnd < 0 || end > raw.Length || end <= headersEnd) return null;
        var start = (int)headersEnd;
        var stop = (int)end;
        while (start < stop && !IsB64(raw[start])) start++;
        while (stop > start && !IsB64(raw[stop - 1])) stop--;
        if (stop - start < MinExtractBytes) return null;

        var span = raw.AsSpan(start, stop - start);
        var firstNl = span.IndexOf((byte)'\n');
        bool crlf;
        int lineLen;
        if (firstNl < 0)
        {
            crlf = true;
            lineLen = span.Length;
        }
        else
        {
            crlf = firstNl > 0 && span[firstNl - 1] == '\r';
            lineLen = crlf ? firstNl - 1 : firstNl;
        }
        if (lineLen <= 0 || lineLen % 4 != 0 && firstNl >= 0) return null;

        // Validate the layout: full lines of lineLen, one shorter last line, only base64 characters.
        var text = new StringBuilder(span.Length);
        var pos = 0;
        while (pos < span.Length)
        {
            var rest = span[pos..];
            var nl = rest.IndexOf((byte)'\n');
            var line = nl < 0 ? rest : rest[..(crlf ? nl - 1 : nl)];
            if (nl >= 0 && crlf && (nl == 0 || rest[nl - 1] != '\r')) return null;
            if (line.Length > lineLen || (nl >= 0 && line.Length != lineLen)) return null;
            foreach (var c in line)
                if (!IsB64(c)) return null;
            text.Append(Encoding.ASCII.GetString(line));
            if (nl < 0) break;
            pos += nl + 1;
        }

        byte[] decoded;
        try { decoded = Convert.FromBase64String(text.ToString()); }
        catch (FormatException) { return null; }

        var part = new ExtractedPart { Index = index, Offset = start, EncodedLength = stop - start, LineLength = lineLen, Crlf = crlf, Decoded = decoded };
        if (!Encode(decoded, lineLen, crlf).AsSpan().SequenceEqual(span)) return null;
        return part;
    }

    /// <summary>Re-creates the base64 text exactly as it appeared in the message.</summary>
    public static byte[] Encode(byte[] decoded, int lineLen, bool crlf)
    {
        var b64 = Convert.ToBase64String(decoded);
        if (lineLen >= b64.Length) return Encoding.ASCII.GetBytes(b64);
        var nl = crlf ? "\r\n" : "\n";
        var sb = new StringBuilder(b64.Length + b64.Length / lineLen * nl.Length);
        for (var i = 0; i < b64.Length; i += lineLen)
        {
            if (i > 0) sb.Append(nl);
            sb.Append(b64, i, Math.Min(lineLen, b64.Length - i));
        }
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static byte[] BuildSkeleton(byte[] raw, List<ExtractedPart> extracted)
    {
        if (extracted.Count == 0) return raw;
        using var ms = new MemoryStream(raw.Length / 4);
        long pos = 0;
        foreach (var e in extracted)
        {
            ms.Write(raw, (int)pos, (int)(e.Offset - pos));
            pos = e.Offset + e.EncodedLength;
        }
        ms.Write(raw, (int)pos, raw.Length - (int)pos);
        return ms.ToArray();
    }

    /// <summary>Puts the attachments back into the skeleton. Offsets are positions in the original message.</summary>
    public static byte[] Rebuild(byte[] skeleton, IEnumerable<(ExtractedPart layout, byte[] decoded)> parts)
    {
        var ordered = parts.OrderBy(p => p.layout.Offset).ToList();
        if (ordered.Count == 0) return skeleton;
        using var ms = new MemoryStream(skeleton.Length + ordered.Sum(p => p.layout.EncodedLength));
        long skelPos = 0, origPos = 0;
        foreach (var (layout, decoded) in ordered)
        {
            var copy = layout.Offset - origPos;
            ms.Write(skeleton, (int)skelPos, (int)copy);
            skelPos += copy;
            var encoded = Encode(decoded, layout.LineLength, layout.Crlf);
            if (encoded.Length != layout.EncodedLength) throw new InvalidDataException("Attachment does not match its recorded layout.");
            ms.Write(encoded);
            origPos = layout.Offset + layout.EncodedLength;
        }
        ms.Write(skeleton, (int)skelPos, skeleton.Length - (int)skelPos);
        return ms.ToArray();
    }
}
