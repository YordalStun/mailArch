using System.IO.Compression;
using MailArch.Core;
using MailArch.Core.Export;
using MailArch.Core.Storage;
using MimeKit;
using Xunit;

namespace MailArch.Tests;

public sealed class ExportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailarch-export-" + Guid.NewGuid().ToString("N"));
    private readonly MailArchive _archive;
    private readonly Exporter _export;
    private readonly List<MessageSummary> _all;
    private readonly byte[] _pdf = TestMail.Noise(40_000, 21);

    public ExportTests()
    {
        _archive = MailArchive.Open(Path.Combine(_dir, "archive"));
        var acc = _archive.SaveAccount(new Account { Name = "Personal: Gmail", Email = "me@example.com" });
        var inbox = _archive.UpsertFolder(acc, "INBOX", "Inbox", FolderRole.Inbox);
        var body = "First line\nFrom the start of a line\n>From already quoted\nLast";
        _archive.StoreMessage(acc, inbox.Id, 1, 1, null, TestMail.Bytes(TestMail.Simple("a@example.com", "Same subject", body)), MailFlags.None, null);
        _archive.StoreMessage(acc, inbox.Id, 1, 2, null, TestMail.Bytes(TestMail.Simple("b@example.com", "Same subject", "other")), MailFlags.None, null);
        _archive.StoreMessage(acc, inbox.Id, 1, 3, null, TestMail.Bytes(TestMail.WithAttachment("Ticket: K7Q2LM?", _pdf, "E-ticket.pdf")), MailFlags.None, null);
        _archive.Checkpoint();
        _export = new Exporter(_archive);
        _all = _archive.Query(new MessageQuery());
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Eml_files_are_exact_and_names_are_safe_and_unique()
    {
        var outDir = Path.Combine(_dir, "eml");
        _export.ExportEml(_all, outDir, null, default);
        var files = Directory.GetFiles(outDir).Select(Path.GetFileName).ToList();
        Assert.Equal(3, files.Count);
        Assert.Contains(files, f => f!.EndsWith("Same subject (2).eml"));
        Assert.Contains(files, f => f!.Contains("Ticket_ K7Q2LM_"));
        foreach (var m in _all)
            Assert.Contains(Directory.GetFiles(outDir), f => File.ReadAllBytes(f).AsSpan().SequenceEqual(_archive.GetRawMessage(m.Id)));
    }

    [Fact]
    public void Mbox_quotes_from_lines_and_opens_as_three_messages()
    {
        var path = Path.Combine(_dir, "all.mbox");
        _export.ExportMbox(_all, path, null, default);
        var text = File.ReadAllText(path);
        Assert.Contains("\n>From the start of a line", text);
        Assert.Contains("\n>>From already quoted", text);

        using var fs = File.OpenRead(path);
        var parser = new MimeParser(fs, MimeFormat.Mbox, MimeContentStorage.Memory);
        var count = 0;
        while (!parser.IsEndOfStream) { parser.ParseMessage(); count++; }
        Assert.Equal(3, count);
    }

    [Fact]
    public void Zip_holds_one_eml_per_message_under_the_account_folder()
    {
        var path = Path.Combine(_dir, "mail.zip");
        _export.ExportZip(_all, path, null, default);
        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(3, zip.Entries.Count);
        Assert.All(zip.Entries, e => Assert.StartsWith("Personal_ Gmail/", e.FullName));
    }

    [Fact]
    public void Attachments_are_saved_decoded()
    {
        var outDir = Path.Combine(_dir, "att");
        Assert.Equal(1, _export.ExportAttachments(_all, outDir, null, default));
        Assert.Equal(_pdf, File.ReadAllBytes(Path.Combine(outDir, "E-ticket.pdf")));

        var withAtt = _all.Single(m => m.AttachmentCount > 0);
        var one = Path.Combine(_dir, "one.pdf");
        _export.SaveAttachment(withAtt.Id, 0, one);
        Assert.Equal(_pdf, File.ReadAllBytes(one));
    }
}
