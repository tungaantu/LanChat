<div align="center">

<img src="docs/assets/banner.svg" alt="LanChat — the serverless, end-to-end encrypted messenger for your office network" width="100%"/>

<br/>

[![Platform](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white)](#-install)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](#-build-from-source)
[![UI](https://img.shields.io/badge/UI-WPF-00A884?style=for-the-badge)](#-features)
[![Encryption](https://img.shields.io/badge/E2E-AES--256--GCM-success?style=for-the-badge&logo=letsencrypt&logoColor=white)](#-security)
[![Tests](https://img.shields.io/badge/tests-62%20passing-brightgreen?style=for-the-badge)](#-build-from-source)
[![Version](https://img.shields.io/badge/version-1.3.0-orange?style=for-the-badge)](#-whats-new-in-130)

**Chat, share files and edit documents with everyone on your Wi-Fi or LAN — no server, no internet, no accounts.**<br/>
When some PCs have internet, an optional sync links separate offices and people working from home.

[Features](#-features) · [How it works](#-how-it-works) · [Documents](#-documents-open-edit-print-send-back) · [Themes](#-themes) · [Install](#-install) · [Internet sync](#-internet-sync-mixed-office-networks) · [Security](#-security) · [FAQ](#-faq) · [Build](#-build-from-source)

</div>

---

## ✨ Features

<table>
<tr>
<td width="50%" valign="top">

### 💬 Messaging like WhatsApp
1:1 chats and groups, replies, reactions, edit, forward, **delete for everyone**, read receipts (✓ ✓✓ blue ✓✓),
typing indicator, drafts, pin, mute, unread filter and search.

</td>
<td width="50%" valign="top">

### 📡 Zero configuration
Colleagues appear automatically within seconds on Wi-Fi or cable — home ranges like `192.168.x.x` and large routed
corporate networks like `10.163.x.x`. Add one IP per subnet and peers share the rest.

</td>
</tr>
<tr>
<td valign="top">

### 📴 Offline delivery
Messages to switched-off colleagues are delivered when they come back — even if *you* are offline by then. Group
members, relay PCs and the optional internet sync all carry encrypted copies.

</td>
<td valign="top">

### 📄 Built-in Office-style editors
Open **Word, Excel, PDF, CSV, text and pictures** inside the app with a ribbon, edit them, **print** with a live
preview, and press **Send back to {sender}**.

</td>
</tr>
<tr>
<td valign="top">

### 📎 Files & images
Drag and drop, paste a screenshot or attach. Transfers are chunked, encrypted and resumable; files spread from any
member who has them. Cards offer **Open | Download**, then **Open in Excel / Word**.

</td>
<td valign="top">

### 🎨 Six themes
Classic Green, Ocean Blue, Royal Purple, Sunset Orange, **Dark** and **Black** — switched live, title bars
included. Custom right-click menus on every screen.

</td>
</tr>
<tr>
<td valign="top">

### 🌐 Internet sync (optional)
Offices on separate networks, PCs without internet and people at home stay connected through your own Firebase
database. Any PC with internet becomes a **gateway** for its LAN. Files go through a free-tier Cloudflare R2 store.

</td>
<td valign="top">

### 🖥️ A real desktop app
Tray icon, notifications with sound, taskbar unread badge, single instance, optional start at sign-in. Fits small
and high-DPI laptops (Ctrl + / Ctrl − / Ctrl 0 zoom). No admin rights at runtime.

</td>
</tr>
</table>

### 🆕 What's new in 1.3.0

- **Offices by IP** — PCs on your network (e.g. `10.155.x.x`) are "Your office": listed first and highlighted; other offices (`10.163.x.x`, …) are listed after them, drawn lighter.
- **Employee ID (required) & mobile** — set once at first start; the employee ID can't be changed later. Search anyone by name, designation, IP, employee ID or mobile.
- **All users, rebuilt** — three tabs (*This network* · *Internet* · *Offline & other networks*) and a full profile panel: photo, designation, employee ID, mobile, IP, office, computer name and Windows user, with Message / Copy details / Block.
- **Invite by employee ID** — create a group with people who haven't installed LanChat yet; they join automatically when they install it and enter that employee ID.
- **One employee ID, several PCs** — an old PC replaced by a new one is marked *Old PC*; two PCs in use with the same ID are both flagged *Duplicate employee ID*, and groups never pick one of them automatically.
- **Full-width pages** — All users, New group and Settings use the whole window.
- **Clean uninstall** — the uninstaller can also delete the account, messages and settings for a fresh start.

### 🆕 What's new in 1.2.0

- **Document viewers & editors** — Word, Excel, CSV, PDF, text and images open in LanChat with Office-style ribbons.
- **Print** — a backstage-style print window with printer, copies, pages, orientation, paper, margins and live preview.
- **Send back / Send to…** — return an edited file to whoever sent it, or send it to any person or group (even people you have no chat with yet).
- **File cards** — Open | Download, then Open in Excel / Word; downloads go to `Downloads\LanChat`.
- **Themes** — six palettes including Dark and AMOLED Black, with matching title bars.
- **Cloudflare R2 file store** — files sent over the internet no longer use the Firebase quota (5 GB cap keeps it free).

---

## 🧭 How it works

```mermaid
flowchart LR
    subgraph Office["🏢 Office LAN 10.163.x — no internet"]
        A["💻 Asha"] <-- "UDP discovery<br/>TCP + AES-GCM" --> B["💻 Ravi"]
        B <--> G["💻 Meena<br/>(also has internet = gateway)"]
    end
    subgraph Cloud["☁️ Optional internet sync"]
        F[("Firebase<br/>Realtime DB<br/>ciphertext only")]
        R[("Cloudflare R2<br/>file store<br/>5 GB cap")]
    end
    subgraph Home["🏠 Home — internet only"]
        H["💻 Dev"]
    end
    G <--> F
    G <--> R
    H <--> F
    H <--> R
```

Every message is a **signed, end-to-end encrypted event** stored in each member's local SQLite database. It reaches
members four ways:

| # | Path | When |
|---|---|---|
| 1 | **Live push** | the recipient is online on the LAN right now |
| 2 | **Group sync** | two members of a chat meet on the network and fill each other's gaps (version vectors) |
| 3 | **Relay mailbox** | nobody else is online: encrypted copies wait on a colleague's PC (or an always-on relay PC) |
| 4 | **Internet sync** | the recipient is on another network or at home: a gateway puts it in the cloud inbox |

**The LAN always comes first.** The cloud only carries what the LAN can't reach, and relays/cloud only ever see
ciphertext. **Delete for everyone** is itself a signed event that travels the same paths and purges the message
everywhere — including on PCs that were offline.

### Ticks

| Tick | Meaning |
|---|---|
| 🕐 | Only on your PC. Nobody else has a copy yet. |
| ✓ | Left your PC: a recipient, a LAN relay or a gateway holds it. |
| ✓☁ | Saved in the internet sync for **everyone** still waiting — it no longer depends on your PC or the LAN. |
| ✓✓ grey | Delivered to every recipient's PC. |
| ✓✓ blue | Read by every recipient (if they have read receipts on). |

**Message info** (right-click a message) shows each person's state and, for those still waiting, where the message is.

The full design — reference projects, protocol, database, crypto and the reasons behind them — is in
[`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md).

---

## 📄 Documents: open, edit, print, send back

Click a file card (or **Open**) to open it inside LanChat. Each kind has a coloured title band and a ribbon like the
Office apps.

| | Kind | Files | What you can do |
|---|---|---|---|
| 🟩 | **Excel** | `.xlsx` `.xlsm` `.xltx` | Formula bar and formulas (recalculated, saved with cached values). Font, fill, borders, alignment, wrap, merge, number formats, decimals. Insert/delete rows and columns, AutoSum, sort, find & replace, sheets. Copy/paste keeps formulas and formats (Ctrl+Shift+V pastes values). Zoom, gridlines, freeze. Column widths and `###` follow Excel's rules. |
| 🟩 | **CSV** | `.csv` `.tsv` | The same grid, values only. Delimiter, quotes, encoding and line endings are kept. |
| 🟦 | **Word** | `.docx` `.docm` `.dotx` | Fonts, colours, highlight, styles (Normal, Title, Heading 1–3), lists, alignment, line spacing. Tables, pictures, links, page breaks, dates. Margins and orientation. Spelling suggestions on right-click. Parts LanChat doesn't edit are written back untouched. |
| 🟥 | **PDF** | `.pdf` | Page thumbnails, go to page, fit width / fit page, zoom, rotate, copy page as picture. |
| 🟪 | **Text / pictures** | `.txt` `.log` `.json` `.md` … / `.png` `.jpg` `.gif` … | Edit text with find; rotate and copy pictures. |

- 🖨️ **Print** (Ctrl+P): printer, copies, page range, orientation, paper, margins, and for Excel fit-to-width and gridlines, with a live preview of every page.
- 💾 **Save** writes `Downloads\LanChat\name (edited).ext`. The original in the chat is never changed.
- ↩️ **Send back to {name}** sends the edited copy to the chat it came from, as a reply to the original. **Send to…** picks any people or groups — including people you have no chat with yet.
- 🪟 **Open in Excel / Word / …** opens the downloaded copy in the Windows app. Save it there and LanChat offers to **send the updated file**.
- Other kinds (`.doc`, `.xls`, `.pptx`, `.zip`, …) open in their Windows app.

---

## 🎨 Themes

Settings › Display › Theme — applied instantly to every open window and remembered per profile.

![Classic Green](https://img.shields.io/badge/Classic%20Green-00A884?style=for-the-badge)
![Ocean Blue](https://img.shields.io/badge/Ocean%20Blue-1294E8?style=for-the-badge)
![Royal Purple](https://img.shields.io/badge/Royal%20Purple-8A5CE6?style=for-the-badge)
![Sunset Orange](https://img.shields.io/badge/Sunset%20Orange-FB8C00?style=for-the-badge)
![Dark](https://img.shields.io/badge/Dark-111B21?style=for-the-badge)
![Black](https://img.shields.io/badge/Black%20(AMOLED)-000000?style=for-the-badge)

---

## 📦 Install

**Download:** grab `LanChat-Setup-<version>.exe` from [Releases](https://github.com/tungaantu/LanChat/releases/latest).
The published installer is **LAN-only** — it contains no internet-sync workspace, so it works PC-to-PC on your
office network out of the box. To add internet sync, set up your own workspace ([below](#set-up-your-own-workspace))
and paste its code in Settings › Internet sync, or build an installer that includes it.

Or build the installer yourself with `./build/release.ps1` (see [Build from source](#-build-from-source)), then run
`dist\LanChat-Setup-<version>.exe` on each PC — or copy the `dist\LanChat` folder anywhere and run `LanChat.exe`.

- Installs **per user** by default, so no admin rights are needed. Choose "Install for all users" to also get a
  **Windows Firewall rule limited to Private/Domain networks**.
- Can optionally start LanChat at sign-in, so messages arrive while you work.
- On first start Windows may ask whether LanChat may communicate on **private networks** — allow it. If your network is
  marked **Public**, set it to Private in Windows Settings › Network, or ask IT to allow the ports below.

### Networking

| Port | Protocol | Purpose |
|---|---|---|
| 45470 | UDP | discovery (multicast `239.255.45.70`, subnet broadcast, unicast to known peers) |
| 45471 | TCP | encrypted messages, sync and file transfer (falls back to 45472…45491 if busy) |

- **Same subnet** (typical Wi-Fi or a single office LAN): colleagues appear automatically within seconds.
- **Several subnets/VLANs** (e.g. `10.163.20.x` and `10.163.21.x`): routers don't forward broadcasts. Open
  **Settings › Network** and add one colleague's IP, a PC name, or a range such as `10.163.21.0/24`. Peers exchange who
  they know, so one entry per subnet is usually enough.
- Wi-Fi with **client isolation** (guest networks) blocks PC-to-PC traffic entirely; no LAN app can work there.

---

## 🌐 Internet sync (mixed office networks)

Typical office: some PCs are only on the `10.163.x.x` LAN (no internet), some only on a `192.168.x.x` network with
internet, some on both, and some people work from home. LanChat links all of them through **your own** Firebase
Realtime Database whenever *any* PC on a network has internet.

- A PC that has internet is an **internet gateway** for everyone it can see on its LAN: it uploads messages for
  recipients the LAN can't reach, pulls cloud inboxes for LAN colleagues without internet, and publishes who is where.
- **Files up to 25 MB** follow the same rule — LAN first, cloud only for recipients the LAN can't reach. **Larger files
  are LAN-to-LAN only.**
- If **nobody** on a network has internet, messages wait (with LAN relays) until somebody does. Nothing is lost.

**Example: a 10-person group.** Asha (office LAN only) posts. Ravi and Meena are on the same LAN and get it instantly.
Meena also has internet, so her PC puts encrypted copies in the cloud for the other 7 and Asha's tick becomes **✓☁**.
Asha and Meena can now both switch off; the others get the message as soon as their PCs are online.

### Set up your own workspace

The repository contains **no workspace** — every organisation creates its own:

```powershell
./cloud/setup-firebase.ps1 -ProjectId <your-firebase-project>   # creates the database, rules and cloud\lanchat.cloud.json
./cloud/setup-files.ps1                                          # optional: Cloudflare R2 file store (needs Node.js + `npx wrangler login`)
./build/release.ps1                                              # bundles cloud\lanchat.cloud.json into the installer
```

- `cloud/lanchat.cloud.json` and `cloud/invite.txt` hold the workspace secret. They are **git-ignored**; blank templates
  (`*.example.json`) show the format. Keep the real files inside your organisation.
- PCs also join when a colleague on the LAN shares the workspace, or when someone pastes the invite code in
  **Settings › Internet sync**. Turn it off per PC with **Sync through the internet when available**.
- **What the cloud stores:** only ciphertext — everything is end-to-end encrypted by LanChat, then encrypted again with
  a key derived from the workspace secret. The database path is derived from the secret too, and the rules forbid
  listing workspaces.
- **A mailbox, not a backup:** items are deleted as soon as they are delivered (at the latest after 30 days, 14 for files).

### File store (Cloudflare R2)

Files sent through the internet sync go to an R2 bucket behind a small Worker (`cloud/files-worker`). The order for a
file is **LAN → file store → Firebase chunks → wait**.

- **It stays free:** the Worker caps storage at **5 GB** (half of R2's free 10 GB) with an atomic D1 ledger, caps daily
  operations, and deletes objects after at most 15 days (an hourly clean-up plus a bucket lifecycle rule).
- **Access:** each request carries a token derived from the workspace secret; the Worker stores only hashes.
- Settings › Internet sync shows whether the store is used and how full it is.

| Firebase free (Spark) plan | Typical use |
|---|---|
| 1 GB stored · 10 GB/month downloads · 100 simultaneous connections | text message ≈ 1.3–2.5 KB per off-LAN recipient · receipts ≈ 1 KB · presence ≈ 0.2 KB per user every 5 min |

---

## 🔒 Security

- **Identity:** ECDSA P-256 signing key and ECDH P-256 key, created on first run and protected with Windows DPAPI. Your
  user ID is derived from your public key, so nobody can impersonate you.
- **Transport:** authenticated ephemeral ECDH handshake, then AES-256-GCM.
- **Messages:** a fresh key per message, wrapped for every recipient (AES-256-GCM). Stored bodies and files are encrypted
  at rest; files chunk by chunk.
- **Safety numbers** in Contact info let two people verify each other in person; LanChat warns if a contact's key changes.
- **No telemetry**, no admin rights at runtime. The only internet traffic is the optional sync to *your* Firebase
  database and file store — ciphertext only.
- Built only on the .NET crypto APIs (CNG) — no third-party native crypto.

### Antivirus & SmartScreen

LanChat is built to look and behave like the honest software it is — nothing is done to *evade* detection:

- plain .NET build: no packer, obfuscator or self-extracting bundle, no code downloaded at runtime
- full version info (developer, product, copyright) and an `asInvoker` manifest (never asks for elevation)
- auto-start only when the user turns it on; the firewall rule only through the installer
- `build/release.ps1` scans every build with Microsoft Defender before you ship

**SmartScreen** ("Windows protected your PC") is about *reputation*, not malware. **Code-sign the release** (Azure
Trusted Signing or an OV/EV certificate: `build/release.ps1 -CertThumbprint <thumbprint>`), or distribute inside the
company (file share by server name, USB, Intune/SCCM/GPO). If an AV product ever flags a build, submit it as a false
positive ([Microsoft](https://www.microsoft.com/wdsi/filesubmission)).

---

## ❓ FAQ

<details>
<summary><b>I use LanChat at home too. Can my office colleagues see me?</b></summary>

Not through the network itself: LAN discovery only finds PCs on the same Wi-Fi/LAN. **But** if your home PC and the
office PCs use the same internet-sync workspace (for example, all installed from the same installer that bundles
`lanchat.cloud.json`), you appear to each other as "Online via internet" whenever both have internet. To keep home
separate, turn off **Settings › Internet sync** at home, or use a different workspace for the office.
</details>

<details>
<summary><b>Not all PCs are on at the same time. How does a new PC find people?</b></summary>

On the LAN, a PC finds everyone running LanChat **right now** within seconds, plus the PCs *they* currently see.
Everyone it has ever seen stays in **All users** ("last seen") and can be messaged while offline — delivery happens when
they come back. Someone you have never been online together with appears after you both are on once. With the
**internet sync**, the workspace directory lists *everyone* who joined it, including PCs that are switched off. Tip:
install with "Start at sign-in" and turn on **Act as a relay** on one always-on PC.
</details>

<details>
<summary><b>Does it need a server or the internet?</b></summary>

No. On the LAN every PC is equal and talks directly to the others. The internet sync is optional and only needed to
reach other networks or people at home.
</details>

<details>
<summary><b>Who can read my messages?</b></summary>

Only the people in the chat. Relay PCs, gateways, Firebase and R2 only ever handle ciphertext they cannot decrypt.
</details>

---

## 🛠️ Build from source

Requirements: Windows 10/11 and the **.NET 10 SDK**. Inno Setup 6 is optional (only for the installer).

```powershell
dotnet build LanChat.sln
dotnet test tests/LanChat.Tests          # crypto, LAN delivery, internet sync, file store, documents, printing
dotnet run --project src/LanChat.App
./build/release.ps1                      # tests → publish → (sign) → Defender scan → installer
./build/release.ps1 -FrameworkDependent  # much smaller build; needs the .NET 10 Desktop Runtime on each PC
```

<details>
<summary><b>Opt-in tests against real services</b></summary>

| Variable | Effect |
|---|---|
| `LANCHAT_LIVE_DB` | Firebase database URL: runs the gateway round trip against it (throwaway workspace, deleted afterwards) |
| `LANCHAT_FILES_URL` | file store Worker URL (`wrangler dev` or deployed): runs the Worker tests |
| `LANCHAT_FILES_WORKSPACE` | a workspace file registered with that Worker; with `LANCHAT_LIVE_DB` the live test sends its file through R2 |
| `LANCHAT_FILES_QUOTA` | the small `QUOTA_BYTES` a local Worker runs with, to test the storage cap |
| `LANCHAT_KEEP_TEST_DATA` | keep the multi-node test folders and print where they are |
</details>

<details>
<summary><b>Several accounts on one PC (testing)</b></summary>

See [`testing/README.md`](testing/README.md): `testing\Test 1 - two accounts on the LAN.cmd` and
`testing\Test 2 - office and home (internet sync).cmd`. Test accounts use their own profiles, ports and a separate test
workspace (`testing/test-workspace.json`, git-ignored — copy the `.example` and fill it in).
</details>

<details>
<summary><b>Command-line options</b></summary>

| Option | Meaning |
|---|---|
| `--profile <name>` | separate profile under `%LOCALAPPDATA%\LanChat\profiles\<name>` |
| `--data <folder>` | use a specific data folder |
| `--udp <port>` / `--tcp <port>` | non-default ports (all PCs must use the same UDP port to discover each other) |
| `--peer <ip[:udpPort]>` | extra peer to contact at start-up |
| `--minimized` | start in the tray |
| `--cloud <file\|none>` | internet-sync workspace file to use (`none` = no internet sync) |
| `--no-internet` | behave like a PC whose network has no internet (for testing the gateway) |
| `--label <text>` / `--tile <i>/<n>` | window title for a test account / place test windows side by side |

Data lives in `%LOCALAPPDATA%\LanChat` (profile keys, `lanchat.db`, encrypted `blobs\`, `logs\`). Uninstalling keeps it.
</details>

### Project layout

```
src/LanChat.Core    engine: crypto, discovery, transport, sync, relay, files, internet sync, file store, SQLite (no UI)
src/LanChat.Docs    document models (Word, Excel, CSV, PDF, text), Excel-style number display, print paginators
src/LanChat.App     WPF app (MVVM): main window, document windows with ribbons, print window, themes, tray
tests/LanChat.Tests xUnit: crypto, multi-node network scenarios over loopback, documents and printing
cloud/              Firebase rules + setup-firebase.ps1, Cloudflare R2 file store (files-worker/ + setup-files.ps1)
installer/          Inno Setup script
build/              release.ps1, make-icon.ps1
testing/            one-click launchers for several test accounts on one PC
docs/               ARCHITECTURE.md (full design)
```

---

## ⚠️ Known limitations

- Emoji are drawn in monochrome (WPF doesn't render colour fonts).
- A chat shows the most recent 400 messages; older ones stay in the database.
- One device per user — moving to a new PC creates a new identity.
- No voice/video calls.
- `.doc`, `.xls`, `.ppt` and `.pptx` open in their Windows app. In Word files, fields, tracked changes and comments are
  shown but not editable. Workbooks with charts, pivot tables or macros are view-only (ClosedXML can't write charts back).

## 🙏 Built with & inspired by

[ClosedXML](https://github.com/ClosedXML/ClosedXML) (MIT) ·
[Open-XML-SDK](https://github.com/dotnet/Open-XML-SDK) ·
[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) ·
[Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) ·
ideas from [QuickLook](https://github.com/QL-Win) (Office/PDF viewers), BeeBEEP, LAN Messenger, LocalSend, Briar and Signal.

---

<div align="center">

### 👨‍💻 Developer

**Antu Tunga** · [github.com/tungaantu](https://github.com/tungaantu)

If LanChat helps your office, please ⭐ the repository and [open an issue](https://github.com/tungaantu/LanChat/issues)
for bugs or ideas.

</div>
