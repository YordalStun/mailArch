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

/// <param name="Source">The listed mailbox it came through, if any.</param>
/// <param name="Mailbox">The mailbox it came through as the headers tell it, listed or not.</param>
public sealed record ClassifiedMail(ForwardKind Kind, IReadOnlyList<byte[]> Messages, string? ForwardedBy, string Reason,
    ForwardSource? Source = null, string? Mailbox = null);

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

    /// <param name="envelopeFrom">The SMTP sender Cloudflare saw (the receiver's "from"); it often names the forwarding mailbox.</param>
    /// <param name="receivingAddress">This receiver address, never taken for a forwarding mailbox.</param>
    public static ClassifiedMail Classify(byte[] raw, ReceiverOptions options, string? envelopeFrom = null, string? receivingAddress = null)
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

        var sources = options.AllSources();
        var from = Norm(message.From.Mailboxes.FirstOrDefault()?.Address);
        var ruleOwner = Norm(message.Headers[ExchangeRuleHeader]);
        var candidates = Candidates(message, envelopeFrom, receivingAddress);
        var source = candidates.Select(c => sources.FirstOrDefault(x => Norm(x.Address) == c)).FirstOrDefault(x => x != null)
                     // A wrapper you sent by hand from a listed address carries no forwarding headers.
                     ?? sources.FirstOrDefault(x => Norm(x.Address) == from);
        var mailbox = source != null ? Norm(source.Address) : candidates.FirstOrDefault();

        // Made by the mailbox itself (a wrapper, not someone else's email passing through it).
        var madeByMailbox = from != null && ((ruleOwner != null && ruleOwner == from) || sources.Any(x => Norm(x.Address) == from));
        var by = source?.DisplayName ?? from;

        ClassifiedMail Keep(string reason, ForwardKind kind = ForwardKind.Original) => new(kind, [raw], kind == ForwardKind.Original ? null : from, reason, source, mailbox);
        ClassifiedMail Unwrap(string reason, bool keepWrapper = false) =>
            new(ForwardKind.Unwrapped, keepWrapper ? [raw, .. attached] : attached, from, reason, source, mailbox);

        var style = source?.Style ?? options.Unwrap switch
        {
            UnwrapMode.Never => ForwardStyle.AsIs,
            UnwrapMode.Always => ForwardStyle.AsAttachment,
            _ => ForwardStyle.Auto,
        };

        if (style == ForwardStyle.AsIs)
            return Keep(source != null ? $"{by} is set to keep mail exactly as it arrives." : "Unwrapping is off for unlisted senders.");

        // "Always unwrap" for unlisted senders keeps its old meaning: any attached email.
        if (source == null && options.Unwrap == UnwrapMode.Always && attached.Count > 0)
            return Unwrap($"{attached.Count} attached email(s) unwrapped (always unwrap).", otherAttachments);

        if (attached.Count > 0 && madeByMailbox)
        {
            if (!otherAttachments)
                return Unwrap($"Forwarded as attachment by {by}; {attached.Count} attached email(s) archived.");
            if (style == ForwardStyle.AsAttachment)
                return Unwrap($"Forwarded as attachment by {by} with other files; the wrapper and {attached.Count} attached email(s) archived.", keepWrapper: true);
            return Keep("From you with attached emails and other files: kept whole, since it looks like a message you wrote.");
        }

        if (madeByMailbox && attached.Count == 0 && IsForwardSubject(message.Subject))
            return Keep($"Inline forward (FW:) from {by}: the original is only quoted inside it. Set the rule to Redirect or Forward as attachment to get originals.",
                ForwardKind.InlineForward);

        return Keep(attached.Count > 0 ? "Not sent by you, so its attached emails are part of the message." : "Original message.");
    }

    /// <summary>
    /// Addresses the message says it was forwarded through, most telling first: Outlook's inbox-rule
    /// stamp, Gmail's X-Forwarded-For, Resent-From (redirects), Delivered-To / X-Original-To (where it
    /// was delivered before being passed on), then the SMTP sender with Gmail's "+caf_" tag removed.
    /// </summary>
    public static List<string> Candidates(MimeMessage message, string? envelopeFrom, string? receivingAddress)
    {
        var list = new List<string>();
        var me = Norm(receivingAddress);
        var myDomain = me?[(me.IndexOf('@') + 1)..];
        void Add(string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return;
            foreach (var part in v.Split([' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                var a = Norm(part.Trim('<', '>', '"'));
                if (a == null || !a.Contains('@') || a == me) continue;
                if (myDomain != null && a.EndsWith("@" + myDomain, StringComparison.Ordinal)) continue;
                if (!list.Contains(a)) list.Add(a);
            }
        }
        foreach (var h in message.Headers)
            if (h.Field.Equals(ExchangeRuleHeader, StringComparison.OrdinalIgnoreCase)) Add(h.Value);
        var xff = message.Headers["X-Forwarded-For"];
        if (xff != null) Add(xff.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault());
        foreach (var m in message.ResentFrom.Mailboxes.Concat(message.ResentSender != null ? [message.ResentSender] : []))
            Add(m.Address);
        foreach (var h in message.Headers)
            if (h.Field.Equals("Delivered-To", StringComparison.OrdinalIgnoreCase) || h.Field.Equals("X-Original-To", StringComparison.OrdinalIgnoreCase))
                Add(h.Value);
        Add(UntagEnvelope(envelopeFrom));
        return list;
    }

    /// <summary>me+caf_=dest=x.com@gmail.com → me@gmail.com. SRS addresses (SRS0=…) name the original sender, not the mailbox.</summary>
    private static string? UntagEnvelope(string? s)
    {
        var a = Norm(s);
        if (a == null || a.StartsWith("srs0=", StringComparison.Ordinal) || a.StartsWith("srs1=", StringComparison.Ordinal)) return null;
        var at = a.LastIndexOf('@');
        if (at <= 0) return null;
        var local = a[..at];
        var plus = local.IndexOf("+caf_", StringComparison.Ordinal);
        return plus > 0 ? local[..plus] + a[at..] : null; // only Gmail's tag says "forwarded by this mailbox"
    }

    private static string? Norm(string? a)
    {
        var s = a?.Trim().Trim('<', '>').ToLowerInvariant();
        return string.IsNullOrEmpty(s) ? null : s;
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
