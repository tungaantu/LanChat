# LanChat — Architecture & Implementation Plan

LanChat is a serverless, end-to-end-encrypted messenger for local networks
(Wi-Fi and wired LAN, e.g. `192.168.x.x`, `10.163.x.x`). It combines the
zero-configuration discovery of classic LAN messengers with WhatsApp-style
chats, groups, ticks, unsend/delete-for-everyone and offline delivery.

---

## 1. Reference projects studied

| Project | What we borrowed | What we did differently |
|---|---|---|
| **BeeBEEP** (Qt, GPL-3) | Serverless P2P, "offline-first", optional headless *relay* node that keeps messages moving | Our relay role is a checkbox in the same app; relays only ever see ciphertext |
| **LAN Messenger** (Qt, GPL-3) | UDP broadcast presence, chat + file transfer UX | Signed announcements so nobody can spoof another user |
| **Squiggle** (C#, MIT) | .NET multicast presence, chat history persistence | Event-sourced log + anti-entropy sync instead of "send and hope" |
| **LocalSend** (Flutter, MIT) | Multicast discovery + unicast fallback scan; device fingerprint | We add peer-exchange so discovery crosses routed subnets (10.x campus networks) |
| **Briar / Bramble** | Store-and-forward sync of group logs between whoever happens to meet | Simplified to per-author sequence numbers + version vectors |
| **Signal / WhatsApp** | Double ticks, "This message was deleted", safety numbers, no history for new group members | Per-message multi-recipient key wrapping (simpler and robust for offline relaying) instead of a ratchet |
| **Matrix** | Redaction model: keep the signed header, drop the body | Same: a deleted message keeps seq continuity but the content is purged everywhere |

---

## 2. Technology choices

| Concern | Choice | Why |
|---|---|---|
| Language / runtime | **C# / .NET 10 (LTS)** | Truly native Windows app, Microsoft-signed runtime, very low antivirus false-positive rate compared with packed native binaries |
| UI | **WPF** | Native, mature, fully stylable to look like WhatsApp Web, no browser engine needed |
| Database | **SQLite** (`Microsoft.Data.Sqlite`), WAL mode | Single file per user, crash-safe, zero admin |
| Crypto | **Built-in .NET CNG only**: ECDH P-256, ECDSA P-256, AES-256-GCM, HKDF-SHA256, SHA-256, DPAPI | No third-party native crypto DLLs |
| MVVM | CommunityToolkit.Mvvm | Less boilerplate, source-generated |
| Installer | Inno Setup (script in `installer/`) | Adds Windows Firewall rules, Start-menu shortcut, uninstaller |

---

## 3. High-level architecture

```
┌───────────────────────────── LanChat.App (WPF) ─────────────────────────────┐
│ SetupWindow · MainWindow (nav rail | chat list | conversation | info pane)   │
│ ViewModels (MVVM) · Tray icon · Notifications · Emoji picker                 │
└──────────────────────────────────┬──────────────────────────────────────────┘
                                   │ events / commands
┌──────────────────────────── LanChat.Core (engine) ──────────────────────────┐
│  ChatNode (facade)                                                           │
│  ├─ Identity / KeyStore (DPAPI-protected private keys)                       │
│  ├─ Discovery   (UDP multicast + subnet broadcast + manual peers + PEX)      │
│  ├─ Transport   (TCP, authenticated ECDH handshake, AES-GCM frames)          │
│  ├─ SyncEngine  (event log, version vectors, eager push, anti-entropy)       │
│  ├─ RelayStore  (opaque store-and-forward mailbox for offline peers)         │
│  ├─ BlobStore   (encrypted, chunked, content transfer, resumable)            │
│  └─ Database    (SQLite: peers, conversations, members, events, messages…)   │
└──────────────────────────────────────────────────────────────────────────────┘
```

Next to them, **LanChat.Docs** holds the document models that the built-in viewers edit (Word, Excel, CSV, PDF,
text) and the print paginators. It depends on neither the engine nor the app windows. See §15.

Every PC is equal: there is **no server**. Any PC can additionally tick
*"Act as relay for this network"* (e.g. an always-on office PC) to improve
offline delivery, but nothing depends on it.

---

## 4. Identity & first-run setup

1. First launch shows the **setup screen**: *Name* (required), *Designation*
   (optional), *profile picture* (optional; cropped to 160×160 JPEG).
2. Two key pairs are generated:
   * **Signing key** – ECDSA P-256 (signs announcements, events, receipts).
   * **Agreement key** – ECDH P-256 (key wrapping & session setup).
3. **User ID = first 16 bytes of SHA-256(signing public key)**, hex.
   Because the ID is derived from the key, nobody can claim another user's ID.
4. Private keys are stored in `identity.json`, encrypted with **Windows DPAPI**
   (CurrentUser scope): copying the file to another PC/user makes it useless.
5. A signed **Profile Card** `{uid, name, designation, sigPub, dhPub,
   avatarHash, version, ts}` is what other peers store and pass along.
   Editing the profile bumps `version`; peers re-fetch it automatically.

Data folder: `%LOCALAPPDATA%\LanChat\<profile>\` (`identity.json`,
`lanchat.db`, `blobs\`, `cache\`).

---

## 5. Discovery – "All Users" on Wi-Fi *and* LAN

| Mechanism | Covers |
|---|---|
| UDP **multicast** `239.255.45.70:45470` on every IPv4 interface | Same subnet / same L2 segment (Wi-Fi + Ethernet bridged by the router) |
| UDP **subnet-directed broadcast** (e.g. `192.168.1.255`, `10.163.15.255`) on each interface, plus `255.255.255.255` | Networks where multicast is filtered (common on Wi-Fi APs) |
| **Unicast to last-known IPs** of every known peer | Peers on other subnets once seen once |
| **Manual peers / subnet scan** (Settings → Network, e.g. `10.163.20.15` or `10.163.20.0/24`) | Routed campus/office networks where broadcast does not cross routers |
| **Peer exchange (PEX)** after every TCP handshake | Transitive discovery: one bootstrap address per subnet is enough for the whole network to find each other |

* The announcement (every 5 s, immediately on start / network change, and a
  *goodbye* on exit) contains `uid, name, designation, tcpPort, sigPub,
  dhPub, avatarHash, profileVer, status`, and is **ECDSA-signed**. Receivers
  verify `uid == H(sigPub)` and the signature → spoofing is impossible.
* A peer is *online* if announced within 20 s or holds a live TCP session.
* All interfaces are re-enumerated each cycle, so a laptop moving from Wi-Fi
  to Ethernet (or getting a new DHCP lease) just keeps working.
* **All Users** lists every peer ever seen (online first), with designation,
  last-seen time and IP, searchable; click → opens a direct chat.

---

## 6. Secure transport (TCP 45471)

Handshake (custom, Noise-XX-like, built only on .NET primitives):

```
C → S : Hello_C { uid, sigPub, dhPub, ephPub_C, nonce_C, ts }  + Sig_C(Hello_C)
S → C : Hello_S { uid, sigPub, dhPub, ephPub_S, nonce_S, ts }  + Sig_S(H(Hello_C) ‖ Hello_S)
C → S : Finish  Sig_C(H(Hello_C ‖ Hello_S))
keys  = HKDF-SHA256( ECDH(eph_C, eph_S), salt = nonce_C‖nonce_S, info="LanChat/1 session")
        → k_c2s (32 B), k_s2c (32 B)
```

* Mutual authentication with identity keys, **forward secrecy** with
  ephemeral keys, replay protection with nonces bound into signatures.
* **Trust on first use** + key-change warning; *Safety number* (fingerprint)
  shown in contact info for manual verification.
* Frames: `[len:4][AES-256-GCM(counter nonce) of [type:1][payload]]`,
  max 1 MiB. Ping every 15 s, idle-close after 10 min without shared work.
* At most one session per peer pair (deterministic tie-break by uid).

---

## 7. Data model: everything is a signed event

Each conversation (direct or group) is an **append-only log of events**.

```
Event {
  id        : 16 random bytes (hex)          — globally unique
  conv      : "d:<uidA>:<uidB>" (sorted)  or  "g:<random>"
  author    : uid
  seq       : 1,2,3…  contiguous per (conv, author)
  ts        : Hybrid Logical Clock (ms) — wall-clock-like but causally ordered
  kind      : Text | File | Edit | Delete | Reaction |
              GroupCreate | GroupUpdate | MemberAdd | MemberRemove | MemberLeave | AdminSet
  recipients: [uid…]   (author's view of membership at send time)
  bodyHash  : SHA-256(body)
  sig       : ECDSA over (id|conv|author|seq|ts|kind|recipients|bodyHash)
  body      : encrypted envelope (may be dropped → "redacted stub")
}
```

### 7.1 Encryption of a message (end-to-end, works offline)

```
contentKey  = random 32 B
ciphertext  = AES-GCM(contentKey, json payload)
for each recipient r (including the author):
    pairKey_r  = HKDF(ECDH(author.dh, r.dh), "LanChat/1 wrap")        (cached)
    wrapped_r  = AES-GCM(pairKey_r, nonce = H(eventId‖r)[0..12], contentKey)
body = [recipient-uid, wrapped_r]* ‖ nonce ‖ ciphertext
```

* Any node can *store and forward* an event but only listed recipients can
  read it. Relays, non-members and the network see nothing but ciphertext.
* Signatures make events tamper-proof and unforgeable, even when they arrive
  via a third party.
* Trade-off (documented): stored messages use static-static ECDH (like PGP),
  so they lack per-message forward secrecy; the transport layer adds forward
  secrecy on the wire. A Signal-style ratchet does not survive
  multi-path offline relaying well. *Sender Keys* are the planned
  optimisation for very large groups (> 300 members).

---

## 8. Group message distribution & offline delivery (the core)

Three independent delivery paths; duplicates are harmless because events
are identified by `id` and `(conv, author, seq)` is unique.

### Path 1 — Eager push
When you send, your node immediately pushes the event to every **online**
recipient over TCP (connecting on demand).

### Path 2 — Anti-entropy sync between members (gossip)
Every node keeps a **version vector** per conversation:
`VV[conv][author] = highest contiguous seq I hold`.

Whenever two nodes connect (on discovery, on reconnect, every 60 s while
connected), for every conversation they share they exchange version vectors
and send each other the events the other is missing.

```
A sends in group {A,B,C}.  B online, C offline.
  → A pushes to B.
A shuts down.  C comes online later.
  → C meets B (both members) → VV exchange → B sends A's event to C.  ✓
```

So **every member who has a message is a carrier for it**. As long as any
member who saw the message meets the absent member, it gets delivered —
the sender does not need to be online.

* Out-of-order arrival (seq 7 before 6) is fine: the event is stored and
  shown; VV only counts contiguous seqs, so the gap is re-requested.
* New members receive the group's control history (to rebuild membership),
  but messages from before they joined arrive as **header-only stubs** —
  exactly WhatsApp's "no history for new members" semantics.
* Removed members stop being recipients, so they cannot read anything new.

### Path 3 — Relay mailbox (for 1:1 chats and lonely groups)
If a recipient is offline, the sender also hands the (already encrypted)
event to up to **3 online relays**: peers that tick *Act as relay* (preferred)
or, if allowed, ordinary peers that tick *Help deliver messages for
colleagues*. A relay stores the opaque blob (TTL 30 days, quota 500 MB) and
delivers it when the target appears, then deletes it.

```
A → B (1:1). B offline. A pushes to relay R, then A shuts down.
B comes online → R announces → R delivers → B acks → R deletes.  ✓
```

### Receipts (✓, ✓✓, blue ✓✓)
Each member publishes a signed **receipt state** per conversation:
`{ deliveredVV, readVV, ts }` (last-writer-wins). It travels with eager
push, sync and relays just like events. A message `(author, seq)` is
*delivered to X* when `X.deliveredVV[author] ≥ seq`, *read* when
`X.readVV[author] ≥ seq`.

* 🕐 = only on this PC
* ✓ = left this PC (a recipient, LAN relay or gateway holds it)
* ✓☁ = every recipient still waiting can fetch it from the internet sync (outbox rows marked `cloud`, set
  by our own upload or by a gateway's `CloudAck`)
* ✓✓ grey = delivered to **all** recipients
* ✓✓ blue = read by **all** recipients (if they have read receipts on)
* *Message info* shows per-member state and, for those waiting, where the message is.

### Path 4 — Internet sync (Firebase Realtime Database)
For offices with separate networks (e.g. `10.163.x` without internet and `192.168.x` with it), people at home,
and PCs that are on both. Any PC that can reach the database is a **gateway** (`PeerFlags.Cloud` in its
announcement) for everyone on its LAN. The LAN is always preferred; the cloud only carries what the LAN can't.

Database layout under `/w/{ws}` (`ws` = HKDF(secret)[0..16] hex, so the path is unguessable). All values are
AES-256-GCM sealed with a second key from the same secret, on top of LanChat's end-to-end encryption:

| Node | Content |
|---|---|
| `in/{uid}/{item}` | per-recipient inbox: `{k: e|r, d: sealed EventsFrame/ReceiptsFrame, b: blobs, t, f}`. Item id = H(event, recipient), so every uploader writes the *same* slot (idempotent). Receipts use H(conv, member, ts, recipient) and the uploader deletes the superseded one. |
| `bell/{uid}` | server timestamp touched on every write to an inbox; PCs stream `bell` (SSE) and fetch an inbox only when its bell moves |
| `on/{uid}` | heartbeat of PCs that are connected (`t` = server time); `x` = closed LanChat (goodbye) |
| `lan/{uid}` | "seen on my LAN", written by gateways for LAN-only colleagues; `x` = left that LAN |
| `bell/_dir` | directory bell: rung when a PC joins or leaves, a LAN changes, or a card changes. Everyone refetches the directory (at most every 15 s) |
| `card/{uid}`, `cv/{uid}`, `av/{uid}` | signed profile cards (sealed), card versions, avatars |
| `blob/{id}/m`, `bneed/{id}/{uid}` | files ≤ 25 MB: metadata (including whether the file is in the file store) and who still needs them |
| `blob/{id}/c/k{i}` | fallback only: the already-encrypted chunks, when there is no file store or it is full |
| `cfg/f` | address of the workspace's file store Worker (written by `cloud/setup-files.ps1`) |

Gateway duties (`ChatNode.Cloud.cs`):

1. **Uplink.** It uploads (a) its own outbox entries for recipients that aren't on the LAN, (b) relay items LAN
   colleagues handed to it (those are offered to gateways first; the gateway answers with `CloudAck` so the
   author's tick becomes ✓☁), (c) group events it received for members not on the LAN, after a 20 s grace so the
   author/relay path usually goes first, and (d) receipts. LAN-only PCs hand their receipts to a gateway as relay
   items (`K = "r"`).
2. **Downlink.** It fetches its own inbox and ingests it. For every LAN-only colleague on its LAN, it fetches their
   inbox, stores the items as relay items and delivers them over the LAN (`RelayDeliver`). The `RelayAck` then
   deletes the cloud copy. With several gateways on one LAN, the lowest uid goes first and the others step in after 45 s.
3. **Files.** When a file ≤ 25 MB is complete locally and someone off-LAN needs it, the gateway uploads it: to the
   file store (below) in one request, or, if that refuses, as chunks into Firebase. A PC with internet tries the
   LAN first and then the cloud. A LAN-only PC asks a gateway, which fetches the file from the
   cloud, serves it, and then releases `bneed/{id}/{uid}`. The last release (or 14 days) deletes the file.
4. **Presence and directory.** Heartbeats, LAN presence, and cards. Gateways send a `Directory` frame to LAN-only
   colleagues, so they see (and can message) people on other networks.
5. **Housekeeping.** Every 6 h it prunes inbox items older than 30 days, expired or abandoned files, and presence
   older than 90 days.

The workspace is distributed as `lanchat.cloud.json` next to the exe (from the installer), as an `LCC1.` invite code
pasted in Settings, or automatically from a LAN colleague (`HelloFrame.Cloud`). The URL must be a Firebase host.
`cloud/database.rules.json` denies everything outside `/w/{32-hex}`, so workspaces can't be listed.

**File store (Cloudflare R2).** `cloud/files-worker` is a Worker in front of the R2 bucket `lanchat-files`, with a D1
ledger. PCs read its address from `cfg/f` (checked every 30 min) and talk to it with `WorkerFileStore`
(`Cloud/FileStore.cs`): `PUT/GET (Range)/HEAD/DELETE /v1/{ws}/{blobId}` and `GET /v1/{ws}/usage`, with a bearer
token derived from the workspace secret. The object is the blob file exactly as it sits encrypted in the local blob
store, so the Worker only sees ciphertext. Downloads fetch about 4 MB ranges and verify each chunk.

* **Cost cap:** before every upload the Worker reserves the size in D1 in one statement that fails when the total
  would pass `QUOTA_BYTES` (5 GB, half of R2's free tier). It then answers 507 and the PC uses the Firebase chunks.
  `DAILY_PUTS` / `DAILY_GETS` cap operations per day, and objects are limited to `MAX_OBJECT_BYTES` (30 MB).
* **Expiry:** every object has an expiry (PCs ask for 14 days, at most `MAX_TTL_DAYS` = 15). An hourly cron deletes
  expired objects and frees their space, and the bucket has a 16-day lifecycle rule as a second net. The last
  `bneed` release deletes the object at once.
* **Access:** the Worker secret `WORKSPACES` maps each workspace id to the SHA-256 of its token. Anyone with the
  workspace secret can therefore use the store, within the caps.

### Message ordering
`ts` is a **Hybrid Logical Clock**: `max(now, lastLocal+1, maxSeen+1)`.
It looks like wall-clock time but never shows a reply before its original,
even if PCs' clocks are skewed. Late (offline) messages slide into their
correct place, like WhatsApp.

---

## 9. Unsend / delete for everyone / edit / reactions

| Action | Mechanism |
|---|---|
| **Delete for me** | Local flag only |
| **Delete for everyone (unsend)** | `Delete{target}` event by the author (or a group admin). Every node that applies it wipes the decrypted text, deletes the file blob, and **redacts** the stored target event (drops the body, keeps the signed header so sync continuity and signatures still verify). Offline members get the stub + the delete → they never see the content. Bubble shows *"This message was deleted"*. Default window: 48 h (setting). |
| **Edit** | `Edit{target, newText}` by author → bubble shows *edited* |
| **Reactions** | `Reaction{target, emoji}` (empty emoji removes) |
| **Reply** | Text event with `replyTo` id → quoted bubble |

---

## 10. Groups

* `GroupCreate{name, description, members:[ProfileCard…]}` – creator is admin.
* `MemberAdd`, `MemberRemove`, `MemberLeave`, `AdminSet`, `GroupUpdate`
  are ordinary signed events; **membership is re-derived** by replaying the
  control events sorted by `(ts, author, seq)`, so all nodes converge even
  if admins act concurrently.
* Only admins may add/remove/promote and edit group info. Members can leave.
* Profile cards embedded in membership events mean every member can encrypt
  to every other member even if they have never been online together.

---

## 11. Files & images

1. Sender picks/drops/pastes a file → SHA-256 of plaintext, random
   `fileKey`, file encrypted into **256 KiB AES-GCM chunks** in the local
   blob store (files are encrypted at rest too).
2. The File event carries `{name, size, mime, sha256, blobId, fileKey,
   thumbnail}` inside the E2E envelope.
3. Recipients fetch the blob **from any peer that has it** (author, other
   members, relays) – chunk-by-chunk, **resumable**, verified per chunk (GCM
   tag) and in full (SHA-256).
4. Auto-download ≤ 25 MB (setting); larger files on click. Images show a
   thumbnail immediately (embedded in the event).
5. Every node that downloaded a blob can serve it → big files spread through
   a group like a mini-BitTorrent, even after the sender leaves.
6. Blobs stay inside LanChat's encrypted store. **Download** (or Save) writes a
   plain copy to `Downloads\LanChat` (configurable). The chat card then offers
   "Open in Excel/Word/…" for that copy. A file watcher notices when it is saved
   in another app and offers to send the updated file.
7. Off the LAN, files ≤ 25 MB travel through the internet sync: Cloudflare R2
   first, Firebase chunks as the fallback (§8, Path 4).

---

## 12. Database (SQLite, one file per user)

| Table | Purpose |
|---|---|
| `meta` | settings, HLC, schema version |
| `peers` | every user ever seen: profile card, keys, avatar, last IP/port, last seen, blocked, key-changed flag |
| `conversations` | direct & group chats, title, avatar, unread, muted, pinned, draft, left |
| `members` | `(conv, uid, role, active)` – derived from control events |
| `events` | **the replicated signed log** (source of truth for sync); `UNIQUE(conv, author, seq)` |
| `messages` | materialised, decrypted view for the UI; body encrypted at rest with a DPAPI-protected local key |
| `receipts` | per `(conv, member)` delivered/read version vectors |
| `relay_items` | opaque mailbox items held for other peers (+ `cloud`, `src`, `kind`, `rkey` for the internet sync) |
| `outbox` | (event, recipient) pairs not yet confirmed; `relayed` / `cloud` flags drive the ✓ / ✓☁ ticks |
| `cloud_q`, `cloud_rq`, `cloud_rsent`, `cloud_blobs` | gateway upload queues for group events and receipts, last uploaded receipt ids, uploaded files |
| `blobs` | file blob metadata, download progress |
| `manual_peers` | bootstrap addresses / subnets |

* WAL journaling, a single writer lock, indices on `(conv, ts)`.
* Writes are idempotent (`INSERT OR IGNORE`) → replays/duplicates are safe.
* Schema versioned through `meta.schema` with forward migrations.

---

## 13. Security summary

* E2E encryption for every message and file (only recipients can decrypt).
* Mutually authenticated, forward-secret transport.
* Signed announcements, events and receipts → no spoofing, no tampering.
* Private keys + local message bodies protected by DPAPI.
* No telemetry. On the LAN nothing touches the internet; ports used: UDP 45470, TCP 45471.
  The optional internet sync (Firebase, R2 file store) only ever receives ciphertext.
* Blocking a user drops their sessions and hides their messages.

---

## 14. Windows Defender / SmartScreen (legitimate best practice)

A messenger *must* listen on the network, so we make sure it looks and
behaves like the honest software it is:

1. **No packers, no obfuscation, no runtime code download, no self-modifying
   code**, no hidden processes, no admin rights at runtime (`asInvoker`).
   Published as a plain folder — no single-file bundle that self-extracts
   DLLs into `%TEMP%` at runtime (a common heuristic trigger).
2. Full **version-info resource** (company, product, description, copyright)
   and an application manifest.
3. Auto-start only when the user enables it (visible toggle, HKCU Run key).
4. The installer creates an **explicit Windows Firewall rule** for the app
   (private + domain profiles only) when installed by an administrator, instead
   of the app touching the firewall. Per-user installs get the normal Windows
   "allow access" prompt on first run.
5. Every release is scanned locally with Microsoft Defender
   (`MpCmdRun -Scan`) – see `build/release.ps1`.
6. **SmartScreen** warnings ("Windows protected your PC") are about
   *reputation*, not malware: unsigned downloads always show it. The only
   real fix is **code signing** (Azure Trusted Signing ≈ $10/month, or an
   OV certificate) – `build/release.ps1` signs automatically when a
   certificate is configured. Files that were never downloaded from the
   internet (USB stick, a share opened by server *name*) carry no
   Mark-of-the-Web, so SmartScreen normally doesn't check them; shares opened
   by raw IP (`\\192.168.x.x\…`) may be treated as Internet zone — use the
   server name or add it to the Local intranet zone via Group Policy.
7. If any engine ever flags a build, submit it as a false positive at
   <https://www.microsoft.com/wdsi/filesubmission>.

---

## 15. Documents: viewers, editors, printing (`LanChat.Docs`)

Files open in `DocumentWindow` (split into partial classes per kind: `.Sheet`, `.Word`, `.Pdf`, `.TextImage`,
`.Ribbon`). Each has a coloured title band (Word #2B579A, Excel #217346, PDF #B7472A, text teal, picture purple), an
Office-style ribbon of tabs and labelled groups, its own right-click menus, and Print (Ctrl+P). The window talks to
the chat through `IDocumentHost`, which provides "Send back to {chat}" (a reply to the original) and "Send to…"
(a picker of chats *and* known people without a chat, who get a new direct chat).

| Kind | Model | Notes |
|---|---|---|
| Excel | `SheetDoc` on **ClosedXML** (MIT) | Cells are shown through a per-sheet `DataTable` with a format cache (fills, fonts, borders, alignment) applied by a multi-binding, so empty cells are never created just to read a style. Display follows Excel: column width unit = widest digit of the default font + 5 px; General numbers are rounded to fit the column (≤ 11 characters, scientific notation when shorter); formatted numbers that don't fit show `###`. Copy/paste inside a workbook goes through a scratch workbook (`SheetClip`) and `IXLRange.CopyTo`, which shifts relative references and copies formats. A cut keeps references. Saving evaluates formulas so the file carries cached values. Charts, pivot tables and macros → read-only, because ClosedXML can't write them back. |
| CSV | `SheetDoc` (CSV mode) | Values only; delimiter, quoting, encoding and line endings are detected and kept. |
| Word | `WordDoc` on **Open-XML-SDK** | Converts paragraphs, runs, tables and pictures to a WPF `FlowDocument` and back. Untouched XML (fields, tracked changes, comments, unknown elements) is carried along as preserved runs. Per-paragraph style overrides live in a `ConditionalWeakTable<Paragraph,…>`, because WPF copies `Tag` when a paragraph splits. New pictures become an `ImagePart` + inline `w:drawing`, and page setup goes into the final `sectPr`. Unit tests validate every save with `OpenXmlValidator` (0 errors). |
| PDF | `PdfDoc` on `Windows.Data.Pdf` | Pages render off the UI thread; thumbnails, rotate, fit width/page. |
| Text / image | `TextDoc` / WPF imaging | Encoding and line endings kept. |

Edits are saved as `Downloads\LanChat\name (edited).ext`; the received blob is never modified.

**Printing** (`Views/PrintWindow.cs`, `LanChat.Docs/Print/*`): a backstage-style window (printer, copies, page range,
orientation, paper, margins; Excel: fit to width, gridlines) with a live page preview. Each kind has a
`DocumentPaginator`. Word prints a deep clone of the `FlowDocument` (images cloned by hand, because XamlWriter loses
stream images). Excel uses a custom paginator that draws cells with `DrawingVisual`, splits wide sheets down then
over, and extends the print area for text that overflows into empty columns. PDF pages are rendered at about
200 dpi, text uses a `FlowDocument`, and pictures are fitted to the page. Output goes through
`PrintQueue.CreateXpsDocumentWriter` with a page-range wrapper.

Approach informed by the QuickLook OfficeViewer / PDFViewer plugins (github.com/QL-Win).

## 16. Themes and menus

`Helpers/ThemeManager.cs` holds six palettes: Classic Green, Ocean Blue, Royal Purple, Sunset Orange, Dark (WhatsApp
dark) and Black (AMOLED). `Apply` replaces every `B.*` brush, the rail gradient, the logo and the wallpaper drawing
in the application resources. All XAML refers to them with `DynamicResource`, and code uses `SetResourceReference`,
so open windows recolour at once. Window title bars follow through `DWMWA_USE_IMMERSIVE_DARK_MODE`. The choice is
stored per profile in `ui.json` (`UiState.Theme`) and applied before the first window opens.

The global `ContextMenu` / `MenuItem` styles draw an icon column, shortcut text, check marks and submenu arrows.
Text boxes share a themed Undo / Cut / Copy / Paste / Select all menu, and the chat list, chat background, messages,
members, document grids, sheet tabs, Word text and PDF pages each have their own menu.

---

## 17. Implementation milestones

| # | Milestone | Status |
|---|---|---|
| 1 | Core crypto, identity, envelope, handshake | ✅ |
| 2 | SQLite storage + migrations | ✅ |
| 3 | Discovery (multicast/broadcast/manual/PEX) | ✅ |
| 4 | Transport + connection manager | ✅ |
| 5 | Event log, sync engine, receipts, relay | ✅ |
| 6 | Files: blob store, chunked transfer | ✅ |
| 7 | WPF UI: setup, WhatsApp-Web layout, chats, users, groups, info, settings | ✅ |
| 8 | Tests (crypto, multi-node offline delivery, redaction) | ✅ |
| 9 | Installer, release script, Defender scan | ✅ |
| 10 | Internet sync (Firebase RTDB): gateways, cloud inboxes, presence/directory, ≤ 25 MB files, ✓☁ tick; multi-network tests + live test | ✅ |
| 11 | Display: fit to work area, auto zoom on small/high-DPI screens, Ctrl +/−/0, remembered placement, overlay info drawer | ✅ |
| 12 | Cloudflare R2 file store with a 5 GB cap, Firebase chunk fallback | ✅ |
| 13 | Built-in Word / Excel / CSV / PDF / text / picture viewers and editors with ribbons, print window with preview, Send back / Send to… | ✅ |
| 14 | Chat file cards (Open \| Download → Open in Excel/Word), Downloads folder, edit watch | ✅ |
| 15 | Six themes with live switching, themed title bars, right-click menus everywhere | ✅ |
| 16 | Future: colour emoji (WPF draws emoji monochrome), "load older" beyond the latest 400 messages per chat, voice notes, multi-device, Sender Keys, PowerPoint viewer | ⏳ |
