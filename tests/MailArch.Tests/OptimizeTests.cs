using System.Security.Cryptography;
using MailArch.Core;
using MailArch.Core.Storage;
using Xunit;

namespace MailArch.Tests;

/// <summary>Recompressing an archive that already exists: batching, relearned dictionaries, freeing space.</summary>
public sealed class OptimizeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailarch-opt-" + Guid.NewGuid().ToString("N"));
    private MailArchive _archive;
    private readonly long _account;
    private readonly Folder _inbox;

    public OptimizeTests()
    {
        _archive = MailArchive.Open(_dir);
        _account = _archive.SaveAccount(new Account { Name = "Test", Email = "me@example.com", Provider = ProviderKind.Imap });
        _inbox = _archive.UpsertFolder(_account, "INBOX", "Inbox", FolderRole.Inbox);
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>Newsletter-like mail: lots in common between messages, a little different in each.</summary>
    private static byte[] Newsletter(int i)
    {
        var rnd = new Random(i);
        var items = string.Join("\n", Enumerable.Range(0, 12).Select(k =>
            $"<tr><td class=\"item\" style=\"padding:12px;font-family:Segoe UI,Arial\"><a href=\"https://shop.example/p/{rnd.Next(100000)}\">Deal {rnd.Next(1000)}: " +
            $"{(char)('A' + rnd.Next(26))}{rnd.Next(100000)} now {rnd.Next(5, 95)}% off</a></td></tr>"));
        var html = $"<html><body><table width=\"600\" style=\"margin:0 auto\">{items}</table><p>Issue {i}. Unsubscribe: https://shop.example/u/{rnd.Next()}</p></body></html>";
        var m = TestMail.Simple($"news{i % 7}@shop.example", $"This week's deals #{i}", "Deals inside.", DateTimeOffset.UnixEpoch.AddDays(i), $"n{i}@shop.example");
        m.Body = new MimeKit.BodyBuilder { HtmlBody = html, TextBody = "Deals inside, issue " + i }.ToMessageBody();
        return TestMail.Bytes(m);
    }

    private List<(long id, byte[] raw)> Fill(int count, int start = 0)
    {
        var list = new List<(long, byte[])>();
        for (var i = start; i < start + count; i++)
        {
            var raw = i % 50 == 0
                ? TestMail.Bytes(TestMail.WithAttachment($"Invoice {i}", TestMail.Noise(20_000, i), $"inv{i}.pdf"))
                : Newsletter(i);
            list.Add((_archive.StoreMessage(_account, _inbox.Id, 1, i + 1, null, raw, MailFlags.Seen, null).MessageId, raw));
        }
        _archive.Checkpoint();
        return list;
    }

    private long PackBytes() => Directory.GetFiles(Path.Combine(_dir, "packs")).Sum(f => new FileInfo(f).Length);

    private void AssertAllExact(IEnumerable<(long id, byte[] raw)> mail)
    {
        foreach (var (id, raw) in mail) Assert.Equal(raw, _archive.GetRawMessage(id));
        Assert.Empty(_archive.Verify());
    }

    [Fact]
    public void Optimizing_makes_the_archive_smaller_and_every_message_comes_back_exactly()
    {
        var mail = Fill(1500);
        var before = PackBytes();
        var progress = new List<OptimizeProgress>();
        var r = _archive.Optimize(new Collect(progress))!;

        Assert.True(r.Blocks > 0);
        Assert.True(r.PacksRewritten > 0);
        Assert.Equal(0, r.Dictionaries); // its dictionary, learned at 1000 messages, is relearned once the account doubles
        Assert.True(PackBytes() < before * 0.8, $"{before} -> {PackBytes()}");
        Assert.Equal(PackBytes(), r.After);
        Assert.Contains(progress, p => p.Step == OptimizeStep.Batching && p.Done > 0 && p.Done < p.Total);
        Assert.Equal(OptimizeStep.Done, progress[^1].Step);
        AssertAllExact(mail);

        // Nothing left to do the second time.
        var again = _archive.Optimize()!;
        Assert.Equal(0, again.Blocks);
        Assert.Equal(0, again.PacksRewritten);

        // And it all survives closing and reopening.
        _archive.Dispose();
        _archive = MailArchive.Open(_dir);
        AssertAllExact(mail);
    }

    [Fact]
    public void Stopping_part_way_loses_nothing_and_the_next_run_finishes_the_job()
    {
        var mail = Fill(1200);
        var before = PackBytes();
        using var cts = new CancellationTokenSource();
        var p = new Collect([], x => { if (x.Step == OptimizeStep.Batching && x.Done > 300) cts.Cancel(); });
        Assert.Throws<OperationCanceledException>(() => _archive.Optimize(p, cts.Token));
        AssertAllExact(mail);

        _archive.Dispose();
        _archive = MailArchive.Open(_dir);
        AssertAllExact(mail);
        _archive.Optimize();
        AssertAllExact(mail);
        Assert.True(PackBytes() < before * 0.8, $"{before} -> {PackBytes()}");
        Assert.Equal(0, _archive.Optimize()!.Blocks); // all done
    }

    [Fact]
    public void An_account_gets_a_dictionary_learned_from_its_mail_so_far()
    {
        var mail = Fill(300); // a dictionary is otherwise only learned at 1000 messages
        Assert.Equal(1, _archive.Optimize()!.Dictionaries);
        var next = Fill(5, start: 9000); // new mail is compressed with it
        AssertAllExact(mail.Concat(next));
        Assert.Equal(0, _archive.Optimize()!.Dictionaries); // not again until the account doubles
    }

    [Fact]
    public async Task Backups_can_keep_storing_mail_while_it_runs()
    {
        var mail = Fill(1200);
        var adding = Task.Run(() => Fill(400, start: 5000));
        var optimizing = Task.Run(() => _archive.Optimize());
        var added = await adding;
        Assert.NotNull(await optimizing);
        _archive.Checkpoint();
        AssertAllExact(mail.Concat(added));

        // Mail added meanwhile is batched next time, and its new dictionary is in use.
        _archive.Optimize();
        AssertAllExact(mail.Concat(added));
        _archive.Dispose();
        _archive = MailArchive.Open(_dir);
        AssertAllExact(mail.Concat(added));
    }

    [Fact]
    public void A_small_account_is_left_as_it_is()
    {
        var mail = Fill(20);
        var r = _archive.Optimize()!;
        Assert.Equal(0, r.Blocks);
        Assert.Equal(0, r.Dictionaries);
        AssertAllExact(mail);
    }

    [Fact]
    public void Only_one_optimize_runs_at_a_time()
    {
        Fill(300);
        using var gate = new ManualResetEventSlim();
        using var inside = new ManualResetEventSlim();
        var first = Task.Run(() => _archive.Optimize(new Collect([], _ => { inside.Set(); gate.Wait(); })));
        inside.Wait();
        Assert.True(_archive.IsOptimizing);
        Assert.Null(_archive.Optimize());
        gate.Set();
        Assert.NotNull(first.Result);
    }

    private static byte[] Photo(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", name));

    [Fact]
    public void Jpeg_xl_rebuilds_photos_byte_for_byte()
    {
        Assert.True(JpegXl.IsAvailable, "libjxl did not load");
        foreach (var name in new[] { "photo-large.jpg", "photo-progressive.jpg" })
        {
            var jpeg = Photo(name);
            var jxl = JpegXl.Encode(jpeg)!;
            Assert.True(jxl.Length < jpeg.Length * 0.9, $"{name}: {jpeg.Length} -> {jxl.Length}");
            Assert.Equal(jpeg, JpegXl.Decode(jxl, jpeg.Length));
        }
        Assert.Null(JpegXl.Encode(TestMail.Noise(5000, 1))); // not a JPEG
    }

    [Fact]
    public void Photos_are_stored_smaller_and_given_back_exactly()
    {
        var large = Photo("photo-large.jpg");
        var progressive = Photo("photo-progressive.jpg");
        var fake = new byte[] { 0xFF, 0xD8, 0xFF }.Concat(TestMail.Noise(30_000, 7)).ToArray(); // starts like a JPEG, is not one
        var mail = new List<(long id, byte[] raw)>();
        var n = 0;
        foreach (var (file, name) in new[] { (large, "IMG_0001.jpg"), (progressive, "beach.jpg"), (large, "same photo again.jpg"), (fake, "broken.jpg") })
        {
            var raw = TestMail.Bytes(TestMail.WithAttachment("Photos " + n, file, name));
            mail.Add((_archive.StoreMessage(_account, _inbox.Id, 1, ++n, null, raw, MailFlags.Seen, null).MessageId, raw));
        }
        _archive.Checkpoint();
        var before = PackBytes();

        var r = _archive.Optimize()!;
        Assert.Equal(2, r.Photos); // the repeated photo is stored once; the broken one is left alone
        Assert.True(PackBytes() < before - (large.Length + progressive.Length) / 10, $"{before} -> {PackBytes()}");
        AssertAllExact(mail);
        var parsed = MimeKit.MimeMessage.Load(new MemoryStream(_archive.GetRawMessage(mail[0].id)));
        using (var ms = new MemoryStream())
        {
            parsed.Attachments.OfType<MimeKit.MimePart>().Single().Content.DecodeTo(ms);
            Assert.Equal(large, ms.ToArray()); // the photo itself, unchanged
        }

        Assert.Equal(0, _archive.Optimize()!.Photos); // each photo is looked at once
        _archive.Dispose();
        _archive = MailArchive.Open(_dir);
        AssertAllExact(mail);
    }

    [Fact]
    public void Saved_web_pictures_and_screenshots_are_packed_too()
    {
        var photo = Photo("photo-large.jpg");
        var shot = Photo("photo-progressive.jpg");
        var raw = TestMail.Bytes(TestMail.WithAttachment("Web", TestMail.Noise(100, 3), "x.bin",
            "<p><img src=\"https://pics.example/a.jpg\" width=\"300\" height=\"200\"></p>"));
        _archive.StoreMessage(_account, _inbox.Id, 1, 1, null, raw, MailFlags.Seen, null);
        _archive.Checkpoint();
        var now = DateTimeOffset.UtcNow.AddYears(1);
        _archive.ScanForWeb(10, new WebRules(), now);
        var entry = _archive.NextWebBatch(10, new WebRules(), now).Single();
        _archive.SaveWeb(entry.Id, photo, "image/jpeg", null, shot, now, null);
        _archive.Checkpoint();
        var before = PackBytes();

        Assert.Equal(2, _archive.Optimize()!.Photos);
        Assert.True(PackBytes() < before - (photo.Length + shot.Length) / 10, $"{before} -> {PackBytes()}");
        var saved = _archive.GetWebByUrl("https://pics.example/a.jpg")!;
        Assert.Equal(photo, _archive.ReadWebContent(saved.BlobHash!));
        Assert.Equal(shot, _archive.ReadWebContent(saved.ShotHash!));
    }

    private sealed class Collect(List<OptimizeProgress> list, Action<OptimizeProgress>? also = null) : IProgress<OptimizeProgress>
    {
        public void Report(OptimizeProgress p)
        {
            lock (list) list.Add(p);
            also?.Invoke(p);
        }
    }
}
