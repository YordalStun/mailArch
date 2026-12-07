using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace MailArch.Core.Storage;

/// <summary>Searchable text and list columns pulled out of a parsed message.</summary>
public sealed class MessageFacts
{
    public string Subject { get; init; } = "";
    public string FromName { get; init; } = "";
    public string FromAddress { get; init; } = "";
    public string To { get; init; } = "";
    public string Recipients { get; init; } = "";
    public string? MessageId { get; init; }
    public DateTimeOffset? Date { get; init; }
    public string Body { get; init; } = "";
    public string Snippet { get; init; } = "";
}

public static partial class MessageText
{
    public const int MaxIndexedBody = 64 * 1024;

    public static MessageFacts Extract(MimeMessage? m)
    {
        if (m == null) return new MessageFacts();
        var from = m.From.Mailboxes.FirstOrDefault() ?? m.Sender;
        var body = "";
        try
        {
            body = m.TextBody ?? HtmlToText(m.HtmlBody ?? "");
        }
        catch { /* broken charset or structure: index headers only */ }
        if (body.Length > MaxIndexedBody) body = body[..MaxIndexedBody];

        var recipients = string.Join(", ", m.To.Mailboxes.Concat(m.Cc.Mailboxes).Concat(m.Bcc.Mailboxes).Select(Format));
        return new MessageFacts
        {
            Subject = m.Subject ?? "",
            FromName = from?.Name is { Length: > 0 } n ? n : from?.Address ?? "",
            FromAddress = from?.Address ?? "",
            To = string.Join(", ", m.To.Mailboxes.Select(Format)),
            Recipients = recipients,
            MessageId = m.MessageId,
            Date = m.Date == DateTimeOffset.MinValue ? null : m.Date,
            Body = body,
            Snippet = Snip(body),
        };
    }

    private static string Format(MailboxAddress a) => string.IsNullOrEmpty(a.Name) ? a.Address : $"{a.Name} <{a.Address}>";

    public static string Snip(string text, int max = 200)
    {
        var sb = new StringBuilder(max);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
            if (sb.Length >= max) break;
        }
        return sb.ToString();
    }

    public static string HtmlToText(string html)
    {
        if (html.Length == 0) return "";
        var s = HiddenBlocks().Replace(html, " ");
        s = BlockTags().Replace(s, "\n");
        s = AnyTag().Replace(s, "");
        return WebUtility.HtmlDecode(s);
    }

    [GeneratedRegex(@"<(style|script|head)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HiddenBlocks();

    [GeneratedRegex(@"<(br|/p|/div|/tr|/li|/h[1-6])\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTags();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex AnyTag();
}
