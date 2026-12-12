using System.Collections.Concurrent;
using System.Text;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Net;
using LanChat.Core.Storage;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

public sealed partial class ChatNode
{
    private enum Ingest { Ignored, Accepted, Retry }

    private readonly List<IncomingNotice> _notices = [];

    // conv → (peer → version vector last advertised)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Dictionary<string, long>>> _offers = new();
    // conv → in-flight pull request
    private readonly ConcurrentDictionary<string, (string Peer, long Until, long Before)> _inflight = new();
    // (conv|peer) → until: peers whose offers looked better but could not fill our gaps
    private readonly ConcurrentDictionary<string, long> _unhelpful = new();

    private bool ValidConvId(string conv)
    {
        if (IsDirect(conv))
        {
            var p = conv.Split(':');
            return p.Length == 3 && Ids.IsHexId(p[1]) && Ids.IsHexId(p[2]) && string.CompareOrdinal(p[1], p[2]) < 0 &&
                   (p[1] == MyUid || p[2] == MyUid);
        }
        return conv.StartsWith("g:", StringComparison.Ordinal) && Ids.IsHexId(conv[2..]);
    }

    // ───────────────────────── receiving events ─────────────────────────

    /// <summary>Set while ingesting a batch that came from the internet sync (no need to copy it back up).</summary>
    private bool _ingestFromCloud;

    internal void HandleEvents(PeerConnection? conn, EventsFrame? f, bool fromCloud = false)
    {
        if (f is null) return;
        if (conn is not null) conn.LastUseful = Ids.NowMs();

        foreach (var c in f.Cards ?? [])
        {
            if (c.Uid == MyUid) continue;
            var known = Db.GetCard(c.Uid);
            if ((known is null || c.Ver > known.Ver) && c.Verify()) Db.UpsertCard(c);
        }

        var touched = new HashSet<string>();
        List<IncomingNotice> notices;
        lock (Db.Gate)
        {
            _ingestFromCloud = fromCloud;
            var pending = f.Events
                .Where(e => e is not null && ValidConvId(e.Conv))
                .OrderBy(e => EventKinds.IsControl(e.Kind) ? 0 : 1).ThenBy(e => e.Ts).ThenBy(e => e.Seq)
                .ToList();
            // Multiple passes: a MemberAdd later in the batch can authorise earlier events.
            for (var pass = 0; pass < 4 && pending.Count > 0; pass++)
            {
                var retry = new List<ChatEvent>();
                var progress = false;
                Db.InTx(() =>
                {
                    foreach (var ev in pending)
                    {
                        switch (IngestEvent(ev))
                        {
                            case Ingest.Accepted: touched.Add(ev.Conv); progress = true; break;
                            case Ingest.Retry: retry.Add(ev); break;
                        }
                    }
                });
                if (!progress) break;
                pending = retry;
            }
            notices = [.. _notices];
            _notices.Clear();
            _ingestFromCloud = false;
        }

        foreach (var conv in touched)
        {
            UpdateMyReceipt(conv, markRead: false);
            ConversationChanged?.Invoke(conv);
            if (!f.Live) Gossip(conv, conn?.Uid);
        }
        if (touched.Count > 0) ConversationsChanged?.Invoke();

        if (f.Done && f.Conv is not null && conn is not null)
        {
            if (_inflight.TryRemove(f.Conv, out var inf) && inf.Peer == conn.Uid &&
                Db.GetVV(f.Conv).Values.Sum() <= inf.Before)
                _unhelpful[f.Conv + "|" + conn.Uid] = Ids.NowMs() + 5 * 60_000;
            MaybeRequest(f.Conv);
        }

        foreach (var n in notices) Incoming?.Invoke(n);
    }

    private Ingest IngestEvent(ChatEvent ev)
    {
        if (Db.IsBlocked(ev.Author)) return Ingest.Ignored;

        var slot = Db.GetEventSlot(ev.Conv, ev.Author, ev.Seq);
        if (slot is { } s)
        {
            if (s.Id != ev.Id) { Log.Warn($"conflicting event for {ev.Conv}/{ev.Author[..8]}/{ev.Seq}"); return Ingest.Ignored; }
            if (s.State != EventState.Incomplete || ev.Body is null) return Ingest.Ignored;
            // We had a stub; now the body arrived.
            var authorCard = ev.Author == MyUid ? MyCard : Db.GetCard(ev.Author);
            if (authorCard is null || !ev.Verify(authorCard.SigPub)) return Ingest.Ignored;
            Db.FillEventBody(ev.Id, ev.Body);
            Db.RecomputeVV(ev.Conv, ev.Author);
            if (Decrypt(ev, authorCard) is { } payload) Apply(ev, payload, local: false);
            QueueMemberUpload(ev);
            return Ingest.Accepted;
        }

        var card = ev.Author == MyUid ? MyCard : Db.GetCard(ev.Author);
        if (card is null) return Ingest.Retry;
        if (!ev.Verify(card.SigPub)) { Log.Warn($"bad signature on event {ev.Id}"); return Ingest.Ignored; }

        var auth = Authorize(ev);
        if (auth != Ingest.Accepted) return auth;

        var forMe = ev.Rcpt.Contains(MyUid);
        var state = ev.Body is null
            ? forMe ? (Db.GetDeletionBy(ev.Id) is not null ? EventState.Redacted : EventState.Incomplete) : EventState.NotForMe
            : forMe ? EventState.Full : EventState.NotForMe;

        EventPayload? p = null;
        if (state == EventState.Full)
        {
            p = Decrypt(ev, card);
            if (p is null) state = EventState.NotForMe;
        }
        if (!Db.InsertEvent(ev, state)) return Ingest.Ignored;
        Db.RecomputeVV(ev.Conv, ev.Author);
        Clock.Observe(ev.Ts);
        if (p is not null) Apply(ev, p, local: false);
        if (state == EventState.Full) QueueMemberUpload(ev);
        return Ingest.Accepted;
    }

    /// <summary>
    /// Gateway duty: a group message that reached us over the LAN is queued for the members the LAN
    /// cannot reach, so they get it from the cloud even if the author never goes online again.
    /// </summary>
    private void QueueMemberUpload(ChatEvent ev)
    {
        if (_ingestFromCloud || !CloudOnline || ev.Author == MyUid || IsDirect(ev.Conv) || ev.Body is null) return;
        var targets = ev.Rcpt.Where(r => r != MyUid && r != ev.Author).ToList();
        if (targets.Count > 0) Db.EnqueueCloud(ev.Id, targets);
    }

    private EventPayload? Decrypt(ChatEvent ev, ProfileCard authorCard)
    {
        if (ev.Body is null) return null;
        var plain = Envelope.Open(Me, authorCard.DhPub, ev.Id, ev.Body);
        return plain is null ? null : Json.Parse<EventPayload>(plain);
    }

    private Ingest Authorize(ChatEvent ev)
    {
        if (IsDirect(ev.Conv))
        {
            var p = ev.Conv.Split(':');
            var pair = new[] { p[1], p[2] };
            return pair.Contains(ev.Author) && ev.Rcpt.All(pair.Contains) && !EventKinds.IsControl(ev.Kind)
                ? Ingest.Accepted : Ingest.Ignored;
        }

        var members = Db.GetMembers(ev.Conv);
        if (members.Count == 0)
            return EventKinds.IsControl(ev.Kind) && ev.Body is not null && ev.Rcpt.Contains(MyUid) ? Ingest.Accepted : Ingest.Retry;
        var m = members.FirstOrDefault(x => x.Uid == ev.Author);
        if (m is null) return Ingest.Retry;
        return m.Active || ev.Ts <= m.RemovedTs ? Ingest.Accepted : Ingest.Ignored;
    }

    private bool CanDeleteBy(string by, string conv, string author) =>
        by == author || (!IsDirect(conv) && IsGroupAdmin(conv, by));

    /// <summary>Applies a decrypted event to the materialised view (messages, edits, reactions, groups).</summary>
    private void Apply(ChatEvent ev, EventPayload p, bool local)
    {
        switch (ev.Kind)
        {
            case EventKind.Text or EventKind.File:
            {
                var direct = IsDirect(ev.Conv);
                Db.EnsureConversation(ev.Conv, direct ? ConvKind.Direct : ConvKind.Group, direct ? OtherOf(ev.Conv) : null, ev.Ts);
                var delBy = Db.GetDeletionBy(ev.Id);
                var deleted = delBy is not null && CanDeleteBy(delBy, ev.Conv, ev.Author);
                var row = new MsgRow(ev.Id, ev.Conv, ev.Author, ev.Seq, ev.Ts, ev.Kind,
                    deleted ? null : Vault.Protect(Json.Bytes(p)), p.ReplyTo, deleted ? null : p.File?.BlobId,
                    false, deleted, false, ev.Rcpt);
                if (!Db.InsertMessage(row)) return;
                var incoming = !local && ev.Author != MyUid;
                Db.BumpConv(ev.Conv, ev.Ts, incoming && !deleted && ActiveConversation != ev.Conv ? 1 : 0);
                if (deleted)
                {
                    Db.SetEventState(ev.Id, EventState.Redacted);
                    return;
                }
                if (p.File is { } f && Ids.IsHexId(f.BlobId))
                {
                    var wanted = local || f.Size <= Settings.AutoDownloadMB * 1024L * 1024L;
                    Db.UpsertBlob(f.BlobId, f.Chunks, f.Size, complete: local, opaque: false, msgId: ev.Id, wanted: wanted);
                    if (!local && wanted) StartDownload(f.BlobId, ev.Author);
                }
                if (incoming && Db.GetConversation(ev.Conv) is { Muted: false } conv)
                {
                    var author = Db.GetCard(ev.Author)?.Name ?? "Someone";
                    var preview = p.File is not null ? "📎 " + (p.Text ?? p.File.Name) : p.Text ?? "";
                    _notices.Add(new IncomingNotice(ev.Conv, direct ? author : conv.Title ?? "Group", author, preview, !direct));
                }
                break;
            }
            case EventKind.Edit:
            {
                if (p.Target is null || p.Text is null) return;
                var target = Db.GetMessage(p.Target);
                if (target is not null && (target.Author != ev.Author || target.Kind != EventKind.Text)) return;
                Db.UpsertEdit(p.Target, ev.Author, Vault.Protect(Encoding.UTF8.GetBytes(p.Text)), ev.Ts);
                break;
            }
            case EventKind.Delete:
            {
                if (p.Target is null) return;
                Db.AddDeletion(p.Target, ev.Author, ev.Ts);
                var msg = Db.GetMessage(p.Target);
                if (msg is not null)
                {
                    if (CanDeleteBy(ev.Author, msg.Conv, msg.Author)) PurgeMessage(msg);
                }
                else if (Db.GetEvent(p.Target) is { State: EventState.Incomplete } te && CanDeleteBy(ev.Author, te.Ev.Conv, te.Ev.Author))
                {
                    Db.SetEventState(p.Target, EventState.Redacted);
                    Db.RecomputeVV(te.Ev.Conv, te.Ev.Author);
                }
                break;
            }
            case EventKind.Reaction:
            {
                if (p.Target is null) return;
                var emoji = p.Emoji ?? "";
                if (emoji.Length > 16) return;
                Db.UpsertReaction(p.Target, ev.Author, emoji, ev.Ts);
                break;
            }
            default:
            {
                if (!EventKinds.IsControl(ev.Kind)) return;
                Db.EnsureConversation(ev.Conv, ConvKind.Group, null, ev.Ts);
                Db.InsertMessage(new MsgRow(ev.Id, ev.Conv, ev.Author, ev.Seq, ev.Ts, ev.Kind, Vault.Protect(Json.Bytes(p)),
                    null, null, false, false, true, ev.Rcpt));
                RecomputeGroup(ev.Conv);
                Db.BumpConv(ev.Conv, ev.Ts, 0);
                break;
            }
        }
    }

    /// <summary>Delete-for-everyone: wipe text, drop the file, and redact the stored signed event.</summary>
    private void PurgeMessage(MsgRow row)
    {
        Db.MarkMessageDeleted(row.Id);
        Db.SetEventState(row.Id, EventState.Redacted);
        if (row.BlobId is { } blob)
        {
            Blobs.Delete(blob);
            Db.DeleteBlob(blob);
            try
            {
                var cache = Path.Combine(Options.DataDir, "cache", blob);
                if (Directory.Exists(cache)) Directory.Delete(cache, true);
            }
            catch { /* file may be open */ }
        }
    }

    // ───────────────────────── anti-entropy (Path 2) ─────────────────────────

    /// <summary>Advertise our version vectors (and receipt freshness) for shared conversations.</summary>
    internal void SendOffer(PeerConnection conn, IEnumerable<string>? convs)
    {
        var list = (convs ?? SharedConvs(conn.Uid)).Distinct().ToList();
        var frame = new SyncOfferFrame
        {
            Convs = list.Select(c => new ConvOffer { Conv = c, Vv = Db.GetVV(c), Rts = Db.GetReceiptTimes(c) }).ToList(),
        };
        conn.Send(Ft.SyncOffer, frame);
    }

    private void HandleOffer(PeerConnection conn, SyncOfferFrame? f)
    {
        if (f is null) return;
        var shared = SharedConvs(conn.Uid).ToHashSet();
        foreach (var co in f.Convs)
        {
            if (!ValidConvId(co.Conv)) continue;
            _offers.GetOrAdd(co.Conv, _ => new())[conn.Uid] = co.Vv;
            MaybeRequest(co.Conv);
            if (!shared.Contains(co.Conv)) continue;
            var newer = Db.GetReceipts(co.Conv).Where(s => s.Ts > co.Rts.GetValueOrDefault(s.Member)).ToList();
            if (newer.Count > 0) conn.Send(Ft.Receipts, new ReceiptsFrame { States = newer });
        }
    }

    /// <summary>Pull missing events for <paramref name="conv"/> from one peer at a time (no duplicate floods).</summary>
    private void MaybeRequest(string conv)
    {
        var now = Ids.NowMs();
        if (_inflight.TryGetValue(conv, out var inf) && inf.Until > now && _cm?.Get(inf.Peer) is not null) return;
        if (!_offers.TryGetValue(conv, out var byPeer)) return;
        var mine = Db.GetVV(conv);
        foreach (var (peer, vv) in byPeer)
        {
            if (!vv.Any(kv => kv.Value > mine.GetValueOrDefault(kv.Key))) continue;
            if (_unhelpful.TryGetValue(conv + "|" + peer, out var until) && until > now) continue;
            var c = _cm?.Get(peer);
            if (c is null) { byPeer.TryRemove(peer, out _); continue; }
            _inflight[conv] = (peer, now + 15_000, mine.Values.Sum());
            c.Send(Ft.SyncReq, new SyncReqFrame { Conv = conv, Have = mine });
            return;
        }
    }

    private void HandleSyncReq(PeerConnection conn, SyncReqFrame? req)
    {
        if (req is null) return;
        conn.LastUseful = Ids.NowMs();
        if (!SharedConvs(conn.Uid).Contains(req.Conv))
        {
            conn.Send(Ft.Events, new EventsFrame { Conv = req.Conv, Done = true });
            return;
        }
        SendMissing(conn, req.Conv, req.Have);
    }

    /// <summary>Sends every event the peer lacks. Non-recipients get header-only stubs.</summary>
    private void SendMissing(PeerConnection conn, string conv, Dictionary<string, long> have)
    {
        var peer = conn.Uid;
        var batch = new List<ChatEvent>();
        var authors = new HashSet<string>();
        var sentMine = new List<string>();
        long size = 0;

        void Flush(bool done)
        {
            var cards = authors.Select(a => a == MyUid ? MyCard : Db.GetCard(a)).OfType<ProfileCard>().ToList();
            conn.Send(Ft.Events, new EventsFrame { Events = [.. batch], Cards = cards, Conv = conv, Done = done });
            batch.Clear();
            authors.Clear();
            size = 0;
        }

        foreach (var author in Db.AuthorsIn(conv))
        {
            foreach (var (ev, st) in Db.GetEventsAfter(conv, author, have.GetValueOrDefault(author)))
            {
                if (st == EventState.Incomplete) continue;
                var full = st == EventState.Full && ev.Body is not null && ev.Rcpt.Contains(peer);
                var x = full ? ev : ev.AsStub();
                batch.Add(x);
                authors.Add(author);
                size += (x.Body?.Length ?? 0) + 400 + 40L * x.Rcpt.Length;
                if (author == MyUid && full) sentMine.Add(ev.Id);
                if (size > 512 * 1024) Flush(false);
            }
        }
        Flush(true);

        if (sentMine.Count > 0)
        {
            foreach (var id in sentMine) Db.MarkSent(id);
            ConversationChanged?.Invoke(conv);
        }
    }

    /// <summary>After learning new events from sync/relay, nudge other connected members to pull them from us.</summary>
    private void Gossip(string conv, string? exceptUid)
    {
        var recipients = RecipientsFor(conv);
        foreach (var c in _cm?.All ?? [])
            if (c.Uid != exceptUid && recipients.Contains(c.Uid))
                SendOffer(c, [conv]);
    }

    // ───────────────────────── receipts ─────────────────────────

    private void HandleReceipts(ReceiptsFrame? f, bool fromCloud = false)
    {
        if (f is null) return;
        var changed = new HashSet<string>();
        foreach (var s in f.States)
        {
            if (s.Member == MyUid || !ValidConvId(s.Conv)) continue;
            var isMember = IsDirect(s.Conv) ? RecipientsFor(s.Conv).Contains(s.Member) : Db.GetMembers(s.Conv).Any(m => m.Uid == s.Member);
            if (!isMember) continue;
            var card = Db.GetCard(s.Member);
            if (card is null || !Verifier.Verify(card.SigPub, s.SigningInput(), s.Sig)) continue;
            if (!Db.SaveReceipt(s)) continue;
            changed.Add(s.Conv);
            // Confirmed: copies of my messages still waiting in their cloud inbox are not needed any more.
            foreach (var id in Db.ClearDelivered(s.Conv, s.Member, MyUid, s.Delivered.GetValueOrDefault(MyUid)))
                _cloudDeletes.Enqueue($"in/{s.Member}/{ItemId(id, s.Member)}");
        }
        foreach (var c in changed) ConversationChanged?.Invoke(c);
        if (changed.Count > 0) ConversationsChanged?.Invoke();
    }

    private static bool SameVv(Dictionary<string, long> a, Dictionary<string, long> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>Publishes our signed delivered/read progress for a conversation.</summary>
    internal void UpdateMyReceipt(string conv, bool markRead)
    {
        ReceiptState s;
        lock (Db.Gate)
        {
            var vv = Db.GetVV(conv);
            var cur = Db.GetReceipt(conv, MyUid);
            var read = markRead && Settings.ReadReceipts ? new Dictionary<string, long>(vv) : cur?.Read ?? [];
            if (cur is not null && SameVv(cur.Delivered, vv) && SameVv(cur.Read, read)) return;
            s = new ReceiptState { Conv = conv, Member = MyUid, Delivered = vv, Read = read, Ts = Clock.Now() };
            s.Sig = Me.Sign(s.SigningInput());
            Db.SaveReceipt(s);
        }
        var frame = new ReceiptsFrame { States = [s] };
        var offLan = new List<string>();
        foreach (var uid in RecipientsFor(conv).Where(u => u != MyUid))
        {
            if (_cm?.Get(uid) is { } c) c.Send(Ft.Receipts, frame);
            else if (!IsOnline(uid)) offLan.Add(uid);
        }
        if (CloudConfigured && offLan.Count > 0)
        {
            // Members not on this LAN: uploaded by us when we have internet, otherwise handed to a LAN gateway.
            Db.EnqueueReceiptUpload(conv, MyUid, offLan);
            if (CloudOnline) KickCloud();
            else KickRelay();
        }
    }
}
