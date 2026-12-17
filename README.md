# MailArch

A Windows app that backs up every mail account you have to your own disk, on a schedule,
and lets you read, search and export it later.

- **Every provider**: Gmail, Outlook.com and Microsoft 365, Yahoo, iCloud, Proton (through
  Proton Mail Bridge), AOL, Zoho, Fastmail, GMX, Yandex, Mail.com, and any IMAP or POP3 server.
- **Everything is kept**: every folder, including Spam, Trash, Drafts, Sent, Archive and Gmail
  labels, with attachments and flags. Each message is stored byte for byte, exactly as the
  server sent it, and checked against its hash when read.
- **Nothing is ever deleted**: mail deleted on the server stays in the archive and is marked
  *deleted on server*.
- **Small on disk**: messages are compressed with zstd, and after each backup similar mail is
  packed together into blocks, which stores it about 40% smaller again. Attachments are stored
  once however many messages carry them, and a message found in several folders is downloaded
  and stored once.
- **Viewer**: folder tree, full-text search (`from:`, `to:`, `subject:`, `filename:`,
  `has:attachment`, `is:deleted`, `before:`, `after:`), a safe preview (no scripts, remote images
  blocked until you allow them), headers and source, print or save as PDF.
- **Web capture** (optional add-on): the pictures emails show and the pages they link to are
  saved with the mail, so it still looks right years later. Fetched inside Windows Sandbox,
  through Tor by default. Clicking a link offers the saved copy or the live page.
- **Export**: one message or thousands at once, as `.eml` files, an MBOX file, a ZIP, or just
  the attachments.
- **Backups page**: live progress per account, pause, resume, cancel; history of every run with
  its log.
- **Tray app**: runs quietly in the notification area and starts with Windows if you want.
- **Safe secrets**: passwords and sign-in tokens are encrypted with your Windows login (DPAPI).

## Install

Download `MailArch-x.y.z-setup.exe` from the build artifacts and run it. It installs for your
user only, with no admin prompt. There is also a portable `MailArch.exe` in a zip: it needs
nothing installed. Windows 10 (1809) or later, 64-bit. The preview uses the WebView2 runtime,
which Windows 10 and 11 already have.

Your archive lives in `%LOCALAPPDATA%\MailArch\Archive` unless you choose another folder in
Settings. Uninstalling never removes it.

## Adding accounts

Click **Add account** and type your address: MailArch fills in the server settings.

| Provider | How to sign in |
| --- | --- |
| Gmail | *Sign in with Google* (see below) or an [app password](https://myaccount.google.com/apppasswords) |
| Outlook.com, Hotmail, Microsoft 365 | *Sign in with Microsoft* (see below), or *Thunderbird on this PC*. Microsoft no longer accepts passwords for IMAP. |
| Yahoo, AOL | An app password from your account's security page |
| iCloud | An [app-specific password](https://account.apple.com) |
| Proton | Proton Mail Bridge (see below) |
| Zoho, Fastmail, GMX, Yandex, Mail.com | An app password, or your password if the provider allows IMAP with it |
| Anything else | *Other (IMAP)* or *Other (POP3)* with the server details |
| Any account Thunderbird can open | *Thunderbird on this PC* (see below). The easy way for Outlook.com. |
| MBOX files, Maildir, .eml files | *MBOX file or mail folder* |
| Anything that can forward mail | *Forwarded to my domain (Cloudflare)* (see below) |

IMAP is preferred: it sees every folder. POP3 only sees the inbox.

### Sign in with Google

Google requires each app that reads Gmail to have its own OAuth client. You create one once:

1. Open the [Google Cloud console](https://console.cloud.google.com/), create a project.
2. **APIs & Services → Library**: enable the **Gmail API**.
3. **OAuth consent screen**: choose *External*, fill in the app name and your address, and add
   yourself under *Test users*.
4. **Credentials → Create credentials → OAuth client ID**, application type **Desktop app**.
5. Copy the client ID and client secret into the *Your OAuth client ID* section of the account dialog.
   MailArch remembers them for your next Google account.

While the app is in *Testing*, Google asks you to sign in again every 7 days. Publishing the
consent screen (no review is needed for personal use with your own accounts) removes that limit.
If you would rather avoid this, use an app password instead.

### Sign in with Microsoft

Outlook.com and Hotmail no longer accept passwords or app passwords from mail apps, so
Microsoft sign-in is the only way in, and Microsoft needs every app to have a client ID.

**Builds from this repository's workflow** can have one built in, so users just click *Sign in
with Microsoft* and see no client ID box. Set it up once:

1. Go to [portal.azure.com](https://portal.azure.com/) → **Microsoft Entra ID → App
   registrations → New registration**. A personal Microsoft account may first be asked to create
   a free Azure account.
2. Name: `MailArch`. Supported account types: *Accounts in any organizational directory and
   personal Microsoft accounts*.
3. Redirect URI: platform **Public client/native (mobile & desktop)**, URI `http://localhost`.
4. **Authentication**: set *Allow public client flows* to **Yes**.
5. **API permissions → Add a permission → APIs my organization uses → Office 365 Exchange
   Online → Delegated**: `IMAP.AccessAsUser.All` and `POP.AccessAsUser.All`. Personal accounts
   work without this step; work and school accounts need it.
6. Copy the *Application (client) ID*. On GitHub, open the repository's **Settings → Secrets and
   variables → Actions → Variables** and add `MAILARCH_MS_CLIENT_ID` with that value. The next
   build has it built in.

The ID is not a secret (desktop apps cannot keep one), which is why it is a variable and not a
secret. To build it in locally, add `-p:MailArchMicrosoftClientId=<id>` to `dotnet publish`.

Without a built-in ID, or to use your own app registration, follow the same steps and paste
the ID under *Advanced: use your own client ID* in the account dialog.

Work and school accounts: your administrator may have to allow IMAP for your mailbox, and may
have to approve the app.

### Proton Mail

Proton mail is end-to-end encrypted, so it is read through
[Proton Mail Bridge](https://proton.me/mail/bridge), which runs on your PC:

1. Install Bridge, sign in, and keep it running.
2. In Bridge, open your account and copy the IMAP username and the Bridge password (not your
   Proton password).
3. In MailArch choose *Proton Mail (Bridge)*. The server is `127.0.0.1`, port `1143`, STARTTLS.

Bridge must be running when a backup runs; if it is not, the backup says so and tries again
next time.

### Thunderbird on this PC

For accounts MailArch cannot sign in to itself (Outlook.com without a Microsoft app
registration, or anything else Thunderbird can open), MailArch backs up the copy of the mail
that [Thunderbird](https://www.thunderbird.net/) keeps on your PC. Thunderbird is free and
does its own sign-in, which Microsoft approves.

1. Install Thunderbird and add your account. For Outlook.com it opens Microsoft's sign-in page.
2. In Thunderbird: **Account Settings → (your account) → Synchronization & Storage → Advanced**,
   and tick every folder, including Junk, Drafts and Deleted. Thunderbird only saves ticked folders.
3. In MailArch: **Add account → Thunderbird on this PC**, pick the account, **Save**.

On each backup MailArch can:

- **Start Thunderbird** if it is closed, minimized, and wait for it to finish downloading
  (up to the time you choose) before reading its files.
- **Keep Thunderbird's settings right**: it adds a few lines to the profile's `user.js` so
  Thunderbird keeps every message of any age on this PC, checks every folder for new mail, and
  checks every 10 minutes. Thunderbird applies `user.js` each time it starts. Turning this off,
  or switching accounts, removes MailArch's lines again.
- **Close and reopen Thunderbird first**, so it checks every folder right away. Thunderbird is
  asked to close the normal way and is never forced: if it is asking about an unsaved message, it
  stays open and its current copy is used.

Messages are read exactly as Thunderbird saved them, minus Thunderbird's own bookkeeping
headers; read, flagged and replied marks come across. Mail deleted in Thunderbird stays in the
archive, marked deleted. Messages Thunderbird has only partly downloaded are skipped until it
has all of them.

### Forwarded to my domain (Cloudflare)

For any provider MailArch cannot connect to, or as a second copy: forward its mail to an address
at your own domain. Cloudflare receives it (free) and keeps it until MailArch collects it, so your
PC does not have to be on and no ports have to be opened at home. The receiver is a small
Cloudflare Email Worker in `receiver/cloudflare/`; it works with any domain.

**Setup** (once). You need a domain whose DNS is on Cloudflare (buy one there, or move one there for free).

1. In MailArch: **Add account → Forwarded to my domain (Cloudflare) → Set up on Cloudflare**. A
   window opens and does the work with Cloudflare's own tool, wrangler: it installs Node.js if
   needed (asks first), signs you in to Cloudflare in your browser, creates the storage (a
   Workers KV namespace, `mailarch-inbox`), uploads the receiver, and creates a random access token. The receiver's address and token
   then fill in by themselves.
2. In the Cloudflare page it opens: **Email → Email Routing**, turn it on for your domain (let it
   add the DNS records), then **Routing rules → Catch-all address → Send to a Worker →
   mailarch-receiver**.
3. Back in MailArch, enter an address at your domain for this account, for example
   `archive@yourdomain.com`. One address can take all your mailboxes (see below); use one
   address per mailbox only if you want them as separate accounts. More addresses later need
   no setup: the receiver is reused.
4. Set up forwarding in the provider (the dialog has the steps). Gmail first sends a
   confirmation code to the new address: **Show the latest message** displays it.

Without the app: `cd receiver/cloudflare` and run `powershell -File setup.ps1`, or
`npx wrangler deploy` and `npx wrangler secret put API_TOKEN` yourself. The receiver also
has a web page (its `https://…workers.dev` address) listing what has arrived, using the same token.

**Free limits.** Mail waits in Workers KV, which is free without a card: about 1,000 new
messages a day across all addresses, messages up to 25 MB, and 1 GB waiting at a time (MailArch
removes mail once it is archived, so it rarely holds much). Past the daily limit new mail
cannot be stored until midnight UTC, so it may be delayed or bounced. (R2, Cloudflare's
other storage, is not used, as it asks for a payment card.)

**Several mailboxes, one address.** Each receiver account keeps a list of the mailboxes that
forward to it, and recognises which one each message came through from the headers the
providers add: Outlook's inbox-rule stamp, Gmail's `X-Forwarded-For` and `Delivered-To`,
`Resent-From` from redirects, and Gmail's `+caf_` sender address. A mailbox is added to the
list by itself the first time its mail arrives (or click **Find them for me**), and each one
gets its own folder. For each mailbox you choose how it forwards:

| Setting | Use it when | What happens |
|---|---|---|
| Work it out per email (default) | Almost always | Rules below, message by message |
| As attachment: unwrap | The mailbox forwards everything as attachment | Every wrapper the mailbox made is unwrapped, even with other files on it (the wrapper is then kept too) |
| Normally: keep as it arrives | The mailbox auto-forwards or redirects | Nothing is unwrapped |

So Outlook can forward as attachment and Gmail forward normally into the same address, each
handled its own way. Mail that came through none of the listed mailboxes goes to Inbox.

**Plain forward or forwarded attachment?** Each message is checked when it is collected:

- A normal auto-forward or redirect delivers the **original message** with a few delivery
  headers added on top. It is archived as it arrived.
- A **forward as attachment** arrives as a wrapper from you with the original attached. If the
  wrapper was sent from one of this account's mailboxes (or carries Outlook's inbox-rule
  stamp), and it has no attachments other than emails, MailArch archives the attached
  email(s), cut out byte for byte, instead of the wrapper.
- An email **someone else** sent you with an email attached (a colleague's "forward as
  attachment" that your auto-forward passed on) is not from you, so it is kept whole.
- An inline **"FW:"** from you only contains a quoted copy; it is kept, and the backup log
  suggests switching the rule to *Redirect* or *Forward as attachment*.

Someone else's email that has an email attached is never unwrapped, whatever the setting.

**What forwarding cannot give you**: mail from before forwarding was turned on, sent mail,
drafts, folders and labels, read/flag state, and usually spam (providers do not forward it).
Collected mail is deleted from Cloudflare once it is archived (optionally kept), and only after
the archive has saved it, so an interrupted backup never loses a message.

### MBOX file or mail folder

Imports an MBOX file, a Maildir, a folder of `.eml` files, or a folder holding any of these
(subfolders become folders), and keeps importing what is added on later backups. Exports from
Gmail Takeout, Apple Mail and most other mail programs are MBOX files.

## Web capture

Mail from years ago often shows broken pictures: the images were never in the email, only
links to them, and the sites are gone. With web capture switched on (it is by default, once
set up), MailArch saves the pictures each email shows, and the pages it links to (one level:
not the links on those pages). Clicking a link in an email then asks whether to open the
**saved copy** (as it was then) or the **live page**.

What is saved:

- **Pictures** in every email (except Spam/Junk), old mail included. Tracking pixels (1×1
  images and known open-trackers) are skipped.
- **Linked pages**, once an email is 2 days old (when one-time links have usually expired), for
  mail from the last 12 months. Links that may *do* something when opened are never followed:
  unsubscribe (including the sender's List-Unsubscribe address), confirm, verify, sign in,
  reset password, accept or decline, pay, delete and the like, and downloads.
- Each address is saved once however many emails use it. Pages stop at about 10 MB, and new
  pages stop being saved when saved web content reaches 20 GB (adjustable; pictures carry on).
  Failures are retried after a day, then a week, then given up.

**How it stays safe.** Opening a link tells the sender your email address is read and lets a
web page run code, so no page is ever opened on your PC itself:

1. Everything is fetched inside **Windows Sandbox**, a throwaway copy of Windows that is wiped
   when it closes (Windows 10/11 Pro, Enterprise or Education; **Settings → Web capture → Set up**
   switches it on). It has no clipboard, printer, microphone, camera or graphics card access.
   The only connection with the PC is three folders: the capture tool and the list of addresses
   (read only), and an empty results folder.
2. Inside, before anything is fetched, the capture tool locks the network down with Windows
   Firewall: all outgoing traffic is blocked; with **Tor** (the default) only the Tor program may
   go out, and only to public internet addresses. Pages are opened in Edge set to send
   everything, name lookups included, through Tor, so websites see a Tor address, not yours.
3. Then it **proves** the lock-down: Tor must be fully connected and confirmed by
   check.torproject.org; your router, your PC and other home network addresses must be
   unreachable; and the internet must be unreachable except through Tor. If any check fails,
   nothing is fetched and nothing from that run is kept. **History** shows the last result, for
   example *Tor connected, home network blocked, no way out except Tor ✓*, and
   **Check connection** in Settings runs it on demand.
4. MailArch reads the results folder only after the sandbox has shut down, and treats it as
   hostile: only expected plain files for addresses it asked for (no folders, links or extras),
   size-checked before reading; small strictly-shaped status files; pictures kept only if their
   bytes prove they are PNG, JPEG, GIF or WebP of a sane size (never SVG); and pages rebuilt into
   one self-contained file with no scripts, frames, forms or anything that can load from the
   internet, pictures and fonts embedded only after their bytes are checked, then cleaned again
   with an allow-list sanitizer (HtmlSanitizer) and checked a third time. The tests include
   about 90 known attack pages, random fuzzing, and opening every cleaned page in a real browser
   with scripts on to check that nothing loads or runs.
5. Saved pages are shown in a window with scripts off, a strict content policy, every request
   answered by MailArch (anything not part of the page is refused) and no navigation, downloads
   or pop-ups.

Tor is the official Tor Expert Bundle, downloaded from the Tor Project at setup and checked
against its published SHA-256. **Normal connection** is an option (faster, and some sites block
Tor), as is trying a normal connection for a page that failed twice through Tor. A VPN running on
the PC also covers the sandbox. Without Windows Sandbox (Windows Home), web capture is simply off;
nothing else depends on it. A Windows Sandbox window may appear while it runs and closes by itself.

Each sandbox run takes up to 1,200 pictures and 300 pages (12 pictures and 4 pages at a time) and
stops starting new ones after 2½ hours; runs repeat until nothing is left or you press Stop.
Results are checked and saved one at a time, so a large run never has to fit in memory.

**Show pages while they are saved** (on by default, in Settings) opens each page in a browser
window inside the Windows Sandbox window, next to a window following the capture log, so you can
watch what it is doing. Turn it off to save in the background with no windows.

In the mail list, each email says **Fully archived** once the email and every picture and linked
page it uses are saved, or **Just mail** while only the email itself is.

Nothing is kept twice. Tracking tags (`utm_…`, `fbclid`, `mc_eid` and similar) are removed from
links, so the same page linked from many newsletters is one address. Each address is fetched once.
Links that end up at the same page (click-tracking redirects) share one saved copy. Pictures and
fonts inside saved pages are stored separately by content, so a logo used by a thousand pages, or a
picture that is also an attachment, is kept once. Pages are put back together exactly when opened.
JPEGs among them are packed with JPEG XL like attachments. Optimize also packs saved pages
together site by site, in 4 MB blocks like mail, so what a site's pages share is stored about once.
It does all of this to pages saved before these features existed too.

## Third-party code

MailKit/MimeKit (MIT), ZstdSharp (MIT), Microsoft.Data.Sqlite (MIT), HtmlSanitizer and
AngleSharp (MIT), Tor (BSD-3-Clause, downloaded from the Tor Project when web capture is set
up), and libjxl, the JPEG XL
reference library (BSD-3-Clause, Copyright the JPEG XL Project Authors), with brotli (MIT),
whose native binaries come from the JxlNet package.

## Building

Needs the .NET 10 SDK.

```bash
dotnet build MailArch.sln
```

```bash
dotnet test tests/MailArch.Tests
```

The sync tests run against a real Dovecot server and are skipped when Dovecot is not
installed. On Linux, install `dovecot-imapd` and `dovecot-pop3d` and run the tests as root
(Dovecot drops to its own user).

To make the single-file exe, first build the web capture tool, which the app carries inside it:

```bash
dotnet publish src/MailArch.Capture -c Release -r win-x64 -o artifacts/capture
```

```bash
dotnet publish src/MailArch.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

The GitHub workflow in `.github/workflows/build.yml` runs the tests and builds the installer
(Inno Setup, `installer/MailArch.iss`) and the portable zip.

## How the archive is stored

`archive.db` (SQLite) holds accounts, folders, message metadata, the search index and backup
history. Message content lives in append-only pack files (`packs/pack-000001.mapk`, up to
512 MB each). A message is split into its attachments (decoded and stored once, by SHA-256)
and the rest, which is compressed with the account's dictionary; the split is only kept when
putting it back together gives the original bytes exactly. Packs are flushed before the
database commits, so a crash or power cut loses at most the message being written.

**Optimizing.** New mail is stored message by message, so a backup is never held up, but then
each email is compressed on its own and nothing it shares with similar mail (newsletter
templates, signatures, headers) is used. Optimizing, which runs at low priority after each
backup or from **History → Optimize now**, does three things:

1. **Relearns each account's dictionary** from a spread of all its mail (on the first run, then
   each time the account doubles), for mail not yet batched.
2. **Packs messages together**: the text of about 1 MB of consecutive messages is compressed as
   one zstd block. On a test set of 4,147 real emails the stored mail went from 6.7 MB to
   4.0 MB. Before the old copies are let go, every message in the block is checked against its
   SHA-256. Opening a message decompresses its block (about 6 ms; recent blocks are cached).
3. **Shrinks photos without changing them**: JPEG attachments are recompressed with JPEG XL's
   lossless JPEG mode (libjxl), about 15–25% smaller. This is not a re-encode: the original
   file is rebuilt byte for byte when you open or export it, and each photo is rebuilt and
   compared before the smaller copy is kept. Anything that does not come back exactly stays as is.
4. **Frees space**: packs that are at least a tenth unused are rewritten, and the old file is
   deleted only once the move is committed.

It can be stopped at any time (or the PC switched off) without losing anything; the next run
carries on. Anything less than a block's worth stays single until more mail arrives.

Settings → **Verify archive** reads every message back and checks it against its hash.
