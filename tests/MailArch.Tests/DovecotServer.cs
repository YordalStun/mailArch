using System.Diagnostics;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using Xunit;

namespace MailArch.Tests;

/// <summary>
/// Starts a throwaway Dovecot IMAP/POP3 server on 127.0.0.1 for integration tests.
/// Tests using it are skipped when Dovecot is not installed (for example on a Windows dev box).
/// </summary>
public sealed class DovecotServer : IDisposable
{
    public const string Password = "secret";
    private int _nextUser;

    /// <summary>Each test gets its own mailbox so tests cannot see each other's mail.</summary>
    public string NewUser() => "user" + Interlocked.Increment(ref _nextUser);
    public int ImapPort { get; }
    public int Pop3Port { get; }
    public bool Available { get; }
    /// <summary>Why the server is not available, for the skip message.</summary>
    public string Reason { get; } = "Dovecot is not installed";
    public string Dir { get; }

    public DovecotServer()
    {
        Dir = Path.Combine(Path.GetTempPath(), "mailarch-dovecot-" + Guid.NewGuid().ToString("N")[..8]);
        var exe = new[] { "/usr/sbin/dovecot", "/usr/local/sbin/dovecot" }.FirstOrDefault(File.Exists);
        if (exe == null) return;

        ImapPort = FreePort();
        Pop3Port = FreePort();
        Directory.CreateDirectory(Path.Combine(Dir, "mail"));
        Directory.CreateDirectory(Path.Combine(Dir, "home"));
        File.WriteAllLines(Path.Combine(Dir, "users"), Enumerable.Range(1, 100).Select(i => $"user{i}:{{PLAIN}}{Password}::::::"));
        File.WriteAllText(Path.Combine(Dir, "dovecot.conf"), $$"""
            base_dir = {{Dir}}/run
            state_dir = {{Dir}}/state
            log_path = {{Dir}}/dovecot.log
            protocols = imap pop3
            listen = 127.0.0.1
            ssl = no
            disable_plaintext_auth = no
            auth_mechanisms = plain login
            auth_failure_delay = 0
            mail_location = maildir:{{Dir}}/mail/%u
            first_valid_uid = 1
            pop3_uidl_format = %08Xu%08Xv
            passdb {
              driver = passwd-file
              args = {{Dir}}/users
            }
            userdb {
              driver = static
              args = uid=dovecot gid=dovecot home={{Dir}}/home/%u
            }
            service imap-login {
              inet_listener imap {
                port = {{ImapPort}}
              }
              inet_listener imaps {
                port = 0
              }
            }
            service pop3-login {
              inet_listener pop3 {
                port = {{Pop3Port}}
              }
              inet_listener pop3s {
                port = 0
              }
            }
            namespace inbox {
              inbox = yes
              separator = /
              mailbox Sent {
                special_use = \Sent
                auto = create
              }
              mailbox Junk {
                special_use = \Junk
                auto = create
              }
              mailbox Trash {
                special_use = \Trash
                auto = create
              }
              mailbox Drafts {
                special_use = \Drafts
                auto = create
              }
            }
            """);
        // Dovecot's auth process runs as the dovecot user and must be able to read the users file.
        // Mail is written by the dovecot user, so the mail folders are open to it.
        File.SetUnixFileMode(Dir, (UnixFileMode)Convert.ToInt32("755", 8));
        File.SetUnixFileMode(Path.Combine(Dir, "users"), (UnixFileMode)Convert.ToInt32("644", 8));
        foreach (var d in new[] { "mail", "home" })
            File.SetUnixFileMode(Path.Combine(Dir, d), (UnixFileMode)Convert.ToInt32("777", 8));

        using var proc = Process.Start(new ProcessStartInfo(exe, $"-c {Dir}/dovecot.conf") { RedirectStandardError = true })!;
        var stderr = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(10_000);
        for (var i = 0; i < 50 && !Available; i++)
        {
            try
            {
                using var c = new TcpClient("127.0.0.1", ImapPort);
                Available = true;
            }
            catch (SocketException) { Thread.Sleep(100); }
        }
        if (!Available)
        {
            var log = File.Exists(Path.Combine(Dir, "dovecot.log")) ? File.ReadAllText(Path.Combine(Dir, "dovecot.log")) : "";
            Reason = $"Dovecot did not start (exit {(proc.HasExited ? proc.ExitCode : -1)}): " +
                     (stderr.IsCompleted ? stderr.Result : "") + log;
        }
    }

    /// <summary>Skips the test when Dovecot cannot run, or fails it when MAILARCH_REQUIRE_DOVECOT is set (CI).</summary>
    public void Require()
    {
        if (Available) return;
        if (Environment.GetEnvironmentVariable("MAILARCH_REQUIRE_DOVECOT") == "1")
            throw new InvalidOperationException(Reason);
        Skip.If(true, Reason);
    }

    public async Task<ImapClient> ConnectAsync(string user)
    {
        var c = new ImapClient();
        await c.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.None);
        await c.AuthenticateAsync(user, Password);
        return c;
    }

    /// <summary>Adds messages to a folder on the server and returns their UIDs.</summary>
    public async Task<List<UniqueId>> AppendAsync(string user, string folder, params (MimeMessage msg, MessageFlags flags)[] messages)
    {
        using var c = await ConnectAsync(user);
        var f = folder == "INBOX" ? c.Inbox : await GetOrCreateAsync(c, folder);
        var uids = new List<UniqueId>();
        foreach (var (msg, flags) in messages)
            uids.Add((await f.AppendAsync(new AppendRequest(msg, flags)))!.Value);
        await c.DisconnectAsync(true);
        return uids;
    }

    public static async Task<IMailFolder> GetOrCreateAsync(ImapClient c, string path)
    {
        try { return await c.GetFolderAsync(path); }
        catch (FolderNotFoundException)
        {
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            IMailFolder f = root;
            foreach (var part in path.Split('/'))
            {
                var child = (await f.GetSubfoldersAsync()).FirstOrDefault(x => x.Name == part);
                f = child ?? await f.CreateAsync(part, true);
            }
            return f;
        }
    }

    public void Dispose()
    {
        if (!Available) return;
        try
        {
            using var p = Process.Start("doveadm", $"-c {Dir}/dovecot.conf stop");
            p?.WaitForExit(5000);
        }
        catch { }
        try { Directory.Delete(Dir, true); } catch { }
    }

    private static int FreePort()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

[CollectionDefinition("dovecot")]
public sealed class DovecotCollection : ICollectionFixture<DovecotServer>;
