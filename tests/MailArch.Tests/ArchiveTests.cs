using MailArch.Core;
using MailArch.Core.Storage;
using MimeKit;
using Xunit;
using Xunit.Abstractions;

namespace MailArch.Tests;

public sealed class ArchiveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailarch-test-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private MailArchive _archive;
    private readonly long _account;
    private readonly Folder _inbox, _sent;

    public ArchiveTests(ITestOutputHelper output)
    {
        _out = output;
        _archive = MailArchive.Open(_dir);
        _account = _archive.SaveAccount(new Account { Name = "Test", Email = "me@example.com", Provider = ProviderKind.Imap });
        _inbox = _archive.UpsertFolder(_account, "INBOX", "Inbox", FolderRole.Inbox);
        _sent = _archive.UpsertFolder(_account, "Sent", "Sent", FolderRole.Sent);
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private StoreResult Store(byte[] raw, Folder f, long uid, MailFlags flags = MailFlags.Seen) =>
        _archive.StoreMessage(_account, f.Id, 1, uid, null, raw, flags, null);

    [Fact]
    public void Plain_message_round_trips_exactly()
    {
        var raw = TestMail.Bytes(TestMail.Simple("marta@example.com", "Photos from the weekend", "Here are the ones from the lake."));
        var r = Store(raw, _inbox, 1);
        _archive.Checkpoint();
        Assert.True(r.NewMessage);
        Assert.Equal(raw, _archive.GetRawMessage(r.MessageId));
    }

    [Fact]
    public void Attachment_is_stored_as_binary_and_rebuilt_exactly()
    {
        var pdf = TestMail.Noise(150_000, 1);
        var raw = TestMail.Bytes(TestMail.WithAttachment("Your booking", pdf, "E-ticket.pdf", "<p>Hello <b>there</b></p>"));
        var r = Store(raw, _inbox, 1);
        _archive.Checkpoint();

        Assert.Equal(raw, _archive.GetRawMessage(r.MessageId));
        var att = Assert.Single(_archive.GetAttachments(r.MessageId));
        Assert.Equal("E-ticket.pdf", att.FileName);
        Assert.Equal(pdf.Length, att.Size);
        // Base64 would be 4/3 the size; binary storage must beat that.
        Assert.True(r.BytesWritten < raw.Length * 0.8, $"wrote {r.BytesWritten} for {raw.Length}");
    }

    [Fact]
    public void Lf_line_endings_and_64_char_lines_round_trip()
    {
        var raw = TestMail.HandWrittenLf(TestMail.Noise(10_000, 2));
        var split = MimeSplitter.Split(raw);
        Assert.Single(split.Extracted);
        var r = Store(raw, _inbox, 1);
        _archive.Checkpoint();
        Assert.Equal(raw, _archive.GetRawMessage(r.MessageId));
    }

    [Fact]
    public void Forwarded_message_with_nested_attachment_round_trips()
    {
        var inner = TestMail.WithAttachment("Inner", TestMail.Noise(20_000, 3), "inner.bin");
        var outer = TestMail.Simple("jonas@example.com", "Fwd: Inner", "Forwarding this.");
        var b = new BodyBuilder { TextBody = "Forwarding this." };
        b.Attachments.Add(new MessagePart { Message = inner });
        b.Attachments.Add("outer.bin", TestMail.Noise(8_000, 4));
        outer.Body = b.ToMessageBody();
        var raw = TestMail.Bytes(outer);

        var r = Store(raw, _inbox, 1);
        _archive.Checkpoint();
        Assert.Equal(raw, _archive.GetRawMessage(r.MessageId));
    }

    [Fact]
    public void Same_attachment_in_two_messages_is_stored_once()
    {
        var file = TestMail.Noise(200_000, 5);
        var a = Store(TestMail.Bytes(TestMail.WithAttachment("First", file, "report.pdf")), _inbox, 1);
        var b = Store(TestMail.Bytes(TestMail.WithAttachment("Second, forwarded", file, "report.pdf")), _inbox, 2);
        _archive.Checkpoint();

        Assert.True(a.BytesWritten > 150_000);
        Assert.True(b.BytesWritten < 5_000, $"second copy wrote {b.BytesWritten} bytes");
        var stats = _archive.GetStats();
        Assert.Equal(2, stats.Attachments);
        Assert.Equal(1, stats.UniqueAttachments);
    }

    [Fact]
    public void Same_message_in_two_folders_is_one_message_with_two_locations()
    {
        var raw = TestMail.Bytes(TestMail.Simple("me@example.com", "Re: Garage key", "Friday works."));
        var a = Store(raw, _inbox, 10);
        var b = Store(raw, _sent, 99);
        _archive.Checkpoint();

        Assert.Equal(a.MessageId, b.MessageId);
        Assert.False(b.NewMessage);
        Assert.True(b.NewLocation);
        Assert.Equal(2, _archive.GetLocations(a.MessageId).Count);
        Assert.Equal(1, _archive.GetStats().Messages);
        Assert.Equal(1, _archive.GetStats().Duplicates);
    }

    [Fact]
    public void Deleted_on_server_is_kept_and_marked()
    {
        var r = Store(TestMail.Bytes(TestMail.Simple("deals@example.com", "70% off", "Buy now")), _inbox, 5);
        Assert.Equal(1, _archive.MarkDeletedOnServer(_inbox.Id, 1, [5]));
        _archive.Checkpoint();

        var m = Assert.Single(_archive.Query(new MessageQuery { FolderId = _inbox.Id }));
        Assert.True(m.DeletedOnServer);
        Assert.Single(_archive.Query(new MessageQuery { Search = "is:deleted" }));
        Assert.NotNull(_archive.GetRawMessage(r.MessageId));
        Assert.Empty(_archive.GetKnownUids(_inbox.Id, 1));
    }

    [Fact]
    public void Search_by_words_sender_subject_attachment_and_date()
    {
        Store(TestMail.Bytes(TestMail.Simple("marta@example.com", "Photos from the weekend", "The lake was beautiful.", new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero))), _inbox, 1);
        Store(TestMail.Bytes(TestMail.Simple("bills@power.example", "November statement", "Amount due 84.20", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))), _inbox, 2);
        Store(TestMail.Bytes(TestMail.WithAttachment("Booking confirmed", TestMail.Noise(5000, 6), "ticket.pdf")), _inbox, 3);
        _archive.Checkpoint();

        Assert.Equal("Photos from the weekend", Assert.Single(_archive.Query(new MessageQuery { Search = "lake" })).Subject);
        Assert.Equal("Photos from the weekend", Assert.Single(_archive.Query(new MessageQuery { Search = "from:marta" })).Subject);
        Assert.Single(_archive.Query(new MessageQuery { Search = "subject:statem" }));
        Assert.Single(_archive.Query(new MessageQuery { Search = "has:attachment" }));
        Assert.Single(_archive.Query(new MessageQuery { Search = "filename:ticket" }));
        Assert.Single(_archive.Query(new MessageQuery { Search = "before:2026-11-15" }));
        Assert.Empty(_archive.Query(new MessageQuery { Search = "\"unbalanced OR (" }));
        Assert.Equal(3, _archive.Query(new MessageQuery()).Count);
    }

    [Fact]
    public void Crash_after_pack_write_but_before_commit_leaves_a_clean_archive()
    {
        var keep = Store(TestMail.Bytes(TestMail.Simple("a@example.com", "Committed", "kept")), _inbox, 1);
        _archive.Checkpoint();
        Store(TestMail.Bytes(TestMail.WithAttachment("Never committed", TestMail.Noise(50_000, 7), "x.bin")), _inbox, 2);

        var packFile = Directory.GetFiles(Path.Combine(_dir, "packs")).Single();
        _archive.SimulateCrash(); // pack bytes reached the disk, the index transaction did not
        var sizeBefore = new FileInfo(packFile).Length;

        _archive = MailArchive.Open(_dir);
        Assert.True(new FileInfo(packFile).Length < sizeBefore);
        Assert.Single(_archive.Query(new MessageQuery()));
        Assert.Equal("Committed", MimeMessage.Load(new MemoryStream(_archive.GetRawMessage(keep.MessageId))).Subject);
    }

    [Fact]
    public void Dictionary_is_trained_and_shrinks_small_messages()
    {
        var names = new[] { "Anna", "Jonas", "Marta", "Erik", "Lena", "Olof" };
        long withoutDict = 0, withDict = 0;
        for (var i = 0; i < MailArchive.DictionarySampleCount + 300; i++)
        {
            var who = names[i % names.Length];
            var m = TestMail.Simple($"{who.ToLowerInvariant()}@example.com", $"Weekly update {i}",
                $"Hi team,\n\nThis is {who} with the update for week {i % 52}. We shipped {i % 7} fixes and closed {i % 11} tickets.\n" +
                "Let me know if you have questions.\n\nThanks,\n" + who + "\n\n-- \nSent from the office\n");
            var r = Store(TestMail.Bytes(m), _inbox, i + 1);
            if (i < 200) withoutDict += r.BytesWritten;
            else if (i >= MailArchive.DictionarySampleCount + 100) withDict += r.BytesWritten;
        }
        _archive.Checkpoint();

        _out.WriteLine($"200 messages before dictionary: {withoutDict} bytes, 200 after: {withDict} bytes");
        Assert.True(withDict < withoutDict * 0.6, $"dictionary did not help enough: {withoutDict} -> {withDict}");
        var any = _archive.Query(new MessageQuery { Limit = 1 })[0];
        Assert.NotEmpty(_archive.GetRawMessage(any.Id));
        Assert.Empty(_archive.Verify());
    }
}

