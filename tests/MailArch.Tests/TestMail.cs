using System.Text;
using MimeKit;

namespace MailArch.Tests;

internal static class TestMail
{
    public static byte[] Bytes(MimeMessage m)
    {
        using var ms = new MemoryStream();
        m.WriteTo(FormatOptions.Default.Clone(), ms);
        return ms.ToArray();
    }

    public static MimeMessage Simple(string from, string subject, string text, DateTimeOffset? date = null, string? msgId = null)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress(from.Split('@')[0], from));
        m.To.Add(new MailboxAddress("Me", "me@example.com"));
        m.Subject = subject;
        m.Date = date ?? new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        m.MessageId = msgId ?? MimeKit.Utils.MimeUtils.GenerateMessageId("example.com");
        m.Body = new TextPart("plain") { Text = text };
        return m;
    }

    public static MimeMessage WithAttachment(string subject, byte[] file, string fileName, string? html = null)
    {
        var m = Simple("travel@nordwind.example", subject, "See attached.");
        var b = new BodyBuilder { TextBody = "See attached.", HtmlBody = html };
        b.Attachments.Add(fileName, file);
        m.Body = b.ToMessageBody();
        return m;
    }

    /// <summary>Pseudo-random bytes that compress poorly, like a JPEG.</summary>
    public static byte[] Noise(int length, int seed)
    {
        var r = new Random(seed);
        var b = new byte[length];
        r.NextBytes(b);
        return b;
    }

    /// <summary>A hand written message with LF line endings and 64 character base64 lines.</summary>
    public static byte[] HandWrittenLf(byte[] payload)
    {
        var b64 = Convert.ToBase64String(payload);
        var lines = Enumerable.Range(0, (b64.Length + 63) / 64).Select(i => b64.Substring(i * 64, Math.Min(64, b64.Length - i * 64)));
        var sb = new StringBuilder();
        sb.Append("From: Old Client <old@example.com>\nTo: me@example.com\nSubject: Unix style\nDate: Mon, 2 Mar 2009 10:00:00 +0000\n");
        sb.Append("Message-ID: <lf-1@example.com>\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"XYZ\"\n\n");
        sb.Append("--XYZ\nContent-Type: text/plain\n\nHello from 2009.\n\n");
        sb.Append("--XYZ\nContent-Type: application/octet-stream; name=\"data.bin\"\nContent-Disposition: attachment; filename=\"data.bin\"\nContent-Transfer-Encoding: base64\n\n");
        sb.Append(string.Join("\n", lines)).Append("\n\n--XYZ--\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
