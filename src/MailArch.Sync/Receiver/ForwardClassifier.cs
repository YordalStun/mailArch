using MailArch.Core;
using MimeKit;

namespace MailArch.Sync.Receiver;

public enum ForwardKind
{
    /// <summary>The original message itself, as the forwarding service delivered it (auto-forward or redirect).</summary>
    Original,
    /// <summary>A wrapper made by your forwarding rule; the emails attached to it were archived instead.</summary>
    Unwrapped,
    /// <summary>A "FW:" message from you with the original quoted inside; it cannot be recovered, so it is kept as is.</summary>
    InlineForward,
}

public sealed record ClassifiedMail(ForwardKind Kind, IReadOnlyList<byte[]> Messages, string? ForwardedBy, string Reason);

/// <summary>
/// Decides whether a message that reached the forward receiver is the original email (a normal
/// forward or redirect, which keeps the original as it is) or a wrapper whose attachments are the
/// originals (forward as attachment). Attached emails are cut out of the received bytes exactly,
/// never re-encoded, so they are byte-for-byte what the forwarding service attached.
/// </summary>
public static class ForwardClassifier
{
    /// <summary>Exchange / Outlook.com put this on messages made by an inbox rule; its value is the mailbox owner.</summary>
    public const string ExchangeRuleHeader = "X-MS-Exchange-Inbox-Rules-Loop";

    public static ClassifiedMail Classify(byte[] raw, ReceiverOptions options)
    {
        MimeMessage message;
        List<byte[]> attached;
        bool otherAttachments;
        try
        {
            (message, attached, otherAttachments) = Parse(raw);
        }
        catch (FormatException)
        {
            return new ClassifiedMail(ForwardKind.Original, [raw], null, "Not a well-formed email; kept exactly as received.");
        }

        var from = message.From.Mailboxes.FirstOrDefault()?.Address?.Trim().ToLowerInvariant();
        var owners = new HashSet<string>(options.ForwardedFrom.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0));
        var ruleOwner = message.Headers[ExchangeRuleHeader]?.Trim().ToLowerInvariant();
        // Made by you: sent from one of your own addresses, or stamped by an Outlook inbox rule as yours.
        var byOwner = from != null && (owners.Contains(from) || (ruleOwner != null && ruleOwner == from));

        switch (options.Unwrap)
        {
            case UnwrapMode.Never:
                return new ClassifiedMail(ForwardKind.Original, [raw], null, "Unwrapping is off for this address.");
            case UnwrapMode.Always when attached.Count > 0:
                return new ClassifiedMail(ForwardKind.Unwrapped, attached, from, $"{attached.Count} attached email(s) unwrapped (always unwrap).");
        }

        if (attached.Count > 0 && byOwner && !otherAttachments)
            return new ClassifiedMail(ForwardKind.Unwrapped, attached, from,
                $"Forwarded as attachment by {from}; {attached.Count} attached email(s) archived.");

        if (attached.Count > 0 && byOwner)
            return new ClassifiedMail(ForwardKind.Original, [raw], null,
                "From you with attached emails and other files: kept whole, since it looks like a message you wrote.");

        if (byOwner && attached.Count == 0 && IsForwardSubject(message.Subject))
            return new ClassifiedMail(ForwardKind.InlineForward, [raw], from,
                "Inline forward (FW:) from you: the original is only quoted inside it. Set the rule to Redirect or Forward as attachment to get originals.");

        return new ClassifiedMail(ForwardKind.Original, [raw], null,
            attached.Count > 0 ? "Not sent by you, so its attached emails are part of the message." : "Original message.");
    }

    private static bool IsForwardSubject(string? subject)
    {
        var s = (subject ?? "").TrimStart();
        return s.StartsWith("FW:", StringComparison.OrdinalIgnoreCase) || s.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("WG:", StringComparison.OrdinalIgnoreCase) || s.StartsWith("TR:", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("RV:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses the message and returns the emails attached directly to it (not ones nested inside
    /// those), each as its exact bytes, and whether it also has other attachments.
    /// </summary>
    internal static (MimeMessage message, List<byte[]> attached, bool otherAttachments) Parse(byte[] raw)
    {
        using var stream = new MemoryStream(raw, writable: false);
        var parser = new RangeParser(stream);
        var message = parser.ParseMessage();

        var attached = new List<byte[]>();
        var other = false;
        var rangeIndex = 0;
        foreach (var part in Walk(message.Body))
        {
            switch (part)
            {
                case MessagePart:
                    // message/rfc822 in plain text: its bytes are in the received message as they are.
                    if (rangeIndex < parser.Attached.Count)
                    {
                        var (begin, end) = parser.Attached[rangeIndex++];
                        attached.Add(Trim(raw.AsSpan((int)begin, (int)(end - begin))));
                    }
                    break;
                case MimePart mp when IsEmailFile(mp):
                    // An email sent as an encoded file (base64 .eml): decoding gives its exact bytes.
                    using (var ms = new MemoryStream())
                    {
                        mp.Content?.DecodeTo(ms);
                        if (ms.Length > 0) attached.Add(ms.ToArray());
                    }
                    break;
                case MimePart mp when mp.IsAttachment:
                    // Inline pictures (a signature logo) do not count; real file attachments do.
                    other = true;
                    break;
            }
        }
        return (message, attached, other);
    }

    /// <summary>Parts of the message itself, not descending into attached emails.</summary>
    private static IEnumerable<MimeEntity> Walk(MimeEntity? entity)
    {
        if (entity == null) yield break;
        if (entity is Multipart mp)
        {
            foreach (var child in mp)
                foreach (var e in Walk(child))
                    yield return e;
        }
        else yield return entity;
    }

    private static bool IsEmailFile(MimePart p) =>
        p.ContentType.IsMimeType("message", "rfc822")
        || (p.FileName ?? p.ContentType.Name ?? "").EndsWith(".eml", StringComparison.OrdinalIgnoreCase);

    /// <summary>The part ends before the line break that precedes the next boundary; drop a stray leading break.</summary>
    private static byte[] Trim(ReadOnlySpan<byte> s)
    {
        while (s.Length > 0 && (s[0] == '\r' || s[0] == '\n')) s = s[1..];
        return s.ToArray();
    }

    /// <summary>Records where each email attached directly to the outer message starts and ends.</summary>
    private sealed class RangeParser(Stream stream) : MimeParser(stream, MimeFormat.Default, MimeContentStorage.Memory)
    {
        private int _depth;
        public List<(long begin, long end)> Attached { get; } = new();

        protected override void OnMimeMessageBegin(long beginOffset, int beginLineNumber, CancellationToken cancellationToken)
        {
            _depth++;
            base.OnMimeMessageBegin(beginOffset, beginLineNumber, cancellationToken);
        }

        protected override void OnMimeMessageEnd(long beginOffset, int beginLineNumber, long headersEndOffset, long endOffset, int lines, CancellationToken cancellationToken)
        {
            if (_depth == 2) Attached.Add((beginOffset, endOffset));
            _depth--;
            base.OnMimeMessageEnd(beginOffset, beginLineNumber, headersEndOffset, endOffset, lines, cancellationToken);
        }
    }
}
