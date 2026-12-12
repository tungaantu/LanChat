using System.Text;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Net;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

/// <summary>
/// Path 3 — store-and-forward mailbox. Undelivered events for offline recipients are handed (still
/// end-to-end encrypted and signed) to up to two online relays, which deliver them when the recipient
/// shows up and then delete them. Relays can never read the content.
/// </summary>
public sealed partial class ChatNode
{
    private const long MaxRelayFileBytes = 100L * 1024 * 1024;
    private static readonly long RelayTtlMs = (long)TimeSpan.FromDays(30).TotalMilliseconds;

    private readonly SemaphoreSlim _relayGate = new(1, 1);
    /// <summary>"event|target" handed to an internet gateway (re-tried after 10 min without a cloud confirmation).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _gwHanded = new();

    /// <summary>Runs a relay pass soon (e.g. right after sending to someone who is offline).</summary>
    private void KickRelay() => Bg.Run(async () =>
    {
        await Task.Delay(1500);
        await RelayTick();
    }, "relay kick");

    private async Task RelayTick()
    {
        if (!await _relayGate.WaitAsync(0)) return;
        try { await RelayTickCore(); }
        finally { _relayGate.Release(); }
    }

    private async Task RelayTickCore()
    {
        var now = Ids.NowMs();

        foreach (var (k, t) in _gwHanded)
            if (now - t > 10 * 60_000) _gwHanded.TryRemove(k, out _);
        var online = OnlinePeers().Where(u => !Db.IsBlocked(u)).ToList();
        var gatewayHere = !CloudOnline && online.Any(u => (FlagsOf(u) & (int)PeerFlags.Cloud) != 0);

        // 0) Without internet: hand my receipts for members outside this LAN to a gateway.
        if (gatewayHere && CloudConfigured) await FlushReceiptsViaGateway(online);

        // 1) Hand undelivered events for offline targets to relays. Items already parked with a LAN helper
        //    are also given to an internet gateway when one appears, so they reach the cloud.
        var pending = Db.GetOutbox().Where(o => !IsOnline(o.Target) && !Db.IsBlocked(o.Target) &&
            (!o.Relayed || gatewayHere && !o.Cloud && !_gwHanded.ContainsKey(o.EventId + "|" + o.Target))).ToList();
        if (pending.Count > 0)
        {
            // Internet gateways first: they put the items into the cloud, so the recipients get them
            // wherever they are, without waiting for this PC or the relay to be on the same LAN.
            var relays = online.Where(u => (FlagsOf(u) & (int)PeerFlags.Cloud) != 0)
                .Concat(online.Where(u => (FlagsOf(u) & (int)PeerFlags.Relay) != 0)).Distinct().ToList();
            if (relays.Count < 2)
                relays.AddRange(online.Where(u => (FlagsOf(u) & (int)PeerFlags.HelpDeliver) != 0 && !relays.Contains(u)));

            foreach (var group in pending.GroupBy(o => o.Target))
            {
                var onlyGateways = group.All(o => o.Relayed);
                var candidates = relays.Where(r => r != group.Key && (!onlyGateways || (FlagsOf(r) & (int)PeerFlags.Cloud) != 0))
                    .Take(2).ToList();
                if (candidates.Count == 0) continue;

                var items = new List<(RelayItem Item, string? Blob)>();
                foreach (var o in group)
                {
                    if (Db.GetEvent(o.EventId) is not { State: EventState.Full } x || x.Ev.Body is null)
                    {
                        Db.MarkRelayed(o.EventId, o.Target);
                        continue;
                    }
                    string? blob = null;
                    if (x.Ev.Kind == EventKind.File && Db.GetMessage(x.Ev.Id) is { BlobId: { } b } &&
                        Db.GetBlob(b) is { Complete: true } br && br.Size <= MaxRelayFileBytes)
                        blob = b;
                    items.Add((new RelayItem
                    {
                        Id = ItemId(o.EventId, o.Target),
                        Target = o.Target,
                        Data = Json.Bytes(new EventsFrame { Events = [x.Ev], Cards = [MyCard] }),
                    }, blob));
                }
                if (items.Count == 0) continue;

                var ok = false;
                foreach (var r in candidates)
                {
                    var c = await EnsureConnected(r);
                    if (c is null) continue;
                    var isRelayNode = (FlagsOf(r) & (int)PeerFlags.Relay) != 0;
                    var isGateway = (FlagsOf(r) & (int)PeerFlags.Cloud) != 0;
                    var frame = new RelayFrame
                    {
                        Items = items.Select(i => new RelayItem
                        {
                            Id = i.Item.Id, Target = i.Item.Target, Data = i.Item.Data,
                            Blobs = i.Blob is not null && (isRelayNode || isGateway && Db.GetBlob(i.Blob)?.Size <= CloudFileLimit)
                                ? [i.Blob] : null,
                        }).ToList(),
                    };
                    if (!c.Send(Ft.RelayStore, frame)) continue;
                    ok = true;
                    c.LastUseful = now;
                    if (isGateway)
                        foreach (var o in group) _gwHanded[o.EventId + "|" + o.Target] = now;
                }
                if (!ok) continue;
                var convs = new HashSet<string>();
                foreach (var o in group)
                {
                    Db.MarkRelayed(o.EventId, o.Target);
                    if (Db.GetMessage(o.EventId) is { Sent: false } m) { Db.MarkSent(o.EventId); convs.Add(m.Conv); }
                }
                foreach (var cv in convs) ConversationChanged?.Invoke(cv);
                Log.Info($"handed {items.Count} item(s) for {group.Key[..8]} to {candidates.Count} relay(s)");
            }
        }

        // 2) Deliver mailbox items we hold for peers that are online now.
        foreach (var target in Db.RelayTargets())
            if (IsOnline(target)) await DeliverRelayItems(target);

        // 3) Expire old mailbox items (and opaque blobs nobody references any more).
        foreach (var b in Db.ExpireRelayItems(now))
            if (!Db.RelayReferencesBlob(b) && Db.GetBlob(b) is { Opaque: true })
            {
                Blobs.Delete(b);
                Db.DeleteBlob(b);
            }
    }

    private async Task FlushReceiptsViaGateway(List<string> online)
    {
        var rows = Db.GetReceiptQueue(300);
        if (rows.Count == 0) return;
        var items = new List<RelayItem>();
        foreach (var rq in rows)
        {
            if (IsOnline(rq.Target) || Db.GetReceipt(rq.Conv, rq.Member) is not { } s)
            {
                Db.DeleteReceiptQueue(rq.Conv, rq.Member, rq.Target);
                continue;
            }
            items.Add(new RelayItem { Id = ReceiptItemId(s, rq.Target), Target = rq.Target, Data = Json.Bytes(new ReceiptsFrame { States = [s] }), K = "r" });
        }
        if (items.Count == 0) return;
        foreach (var gw in online.Where(u => (FlagsOf(u) & (int)PeerFlags.Cloud) != 0).OrderBy(u => u, StringComparer.Ordinal))
        {
            var c = await EnsureConnected(gw);
            if (c is null || !c.Send(Ft.RelayStore, new RelayFrame { Items = items })) continue;
            foreach (var rq in rows) Db.DeleteReceiptQueue(rq.Conv, rq.Member, rq.Target);
            Log.Info($"handed {items.Count} receipt(s) to internet gateway {gw[..8]}");
            return;
        }
    }

    private async Task DeliverRelayItems(string target)
    {
        var items = Db.GetRelayItems(target);
        if (items.Count == 0) return;
        var c = await EnsureConnected(target);
        if (c is null) return;
        var batch = new List<RelayItem>();
        long size = 0;
        foreach (var it in items)
        {
            batch.Add(new RelayItem { Id = it.Id, Target = it.Target, Data = it.Data, K = it.Kind });
            size += it.Data.Length;
            if (size > 2 * 1024 * 1024)
            {
                c.Send(Ft.RelayDeliver, new RelayFrame { Items = [.. batch] });
                batch.Clear();
                size = 0;
            }
        }
        if (batch.Count > 0) c.Send(Ft.RelayDeliver, new RelayFrame { Items = batch });
        c.LastUseful = Ids.NowMs();
    }

    private void HandleRelayStore(PeerConnection conn, RelayFrame? f)
    {
        if (f is null) return;
        var deliverNow = new HashSet<string>();
        var quota = (Settings.RelayMode ? Settings.RelayQuotaMB : 50) * 1024L * 1024L;
        var used = Db.RelayBytes();
        foreach (var it in f.Items)
        {
            if (it.Target == MyUid)
            {
                if (it.K == "r") HandleReceipts(Json.Parse<ReceiptsFrame>(it.Data));
                else HandleEvents(null, Json.Parse<EventsFrame>(it.Data));
                continue;
            }
            if (!(Settings.RelayMode || Settings.HelpDeliver || CloudOnline)) continue;
            if (!Ids.IsHexId(it.Id) || !Ids.IsHexId(it.Target) || it.Data.Length > 1024 * 1024) continue;
            if (used + it.Data.Length > quota) { Log.Warn("relay quota reached"); break; }
            var blobs = Settings.RelayMode || CloudOnline ? it.Blobs?.Where(Ids.IsHexId).ToArray() : null;
            var kind = it.K == "r" ? "r" : null;
            var replaced = new List<string>();
            if (!Db.AddRelayItem(new RelayItem { Id = it.Id, Target = it.Target, Data = it.Data, Blobs = blobs, K = kind },
                    Ids.NowMs() + RelayTtlMs, src: conn.Uid, rkey: kind is null ? null : RKeyOf(it.Data), replaced: replaced))
                continue;
            foreach (var old in replaced) _cloudDeletes.Enqueue($"in/{it.Target}/{old}");
            used += it.Data.Length;
            foreach (var b in blobs ?? [])
            {
                if (Db.GetBlob(b) is { Complete: true }) continue;
                Db.UpsertBlob(b, 0, 0, complete: false, opaque: true, msgId: null, wanted: true);
                StartDownload(b, conn.Uid);
            }
            if (IsOnline(it.Target)) deliverNow.Add(it.Target);
        }
        foreach (var t in deliverNow) Bg.Run(() => DeliverRelayItems(t), "relay deliver");
        if (CloudOnline) KickCloud();
    }

    private void HandleRelayDeliver(PeerConnection conn, RelayFrame? f)
    {
        if (f is null) return;
        var acks = new List<string>();
        foreach (var it in f.Items.Where(i => i.Target == MyUid))
        {
            if (it.K == "r") HandleReceipts(Json.Parse<ReceiptsFrame>(it.Data), fromCloud: true);
            else if (Json.Parse<EventsFrame>(it.Data) is { } ef)
            {
                ef.Live = false;
                ef.Done = false;
                HandleEvents(null, ef);
            }
            acks.Add(it.Id);
        }
        if (acks.Count > 0) conn.Send(Ft.RelayAck, new RelayAckFrame { Ids = acks });
    }

    private void HandleRelayAck(PeerConnection conn, RelayAckFrame? f)
    {
        if (f is null) return;
        var rows = Db.GetRelayItemsByIds(conn.Uid, f.Ids);
        Db.DeleteRelayItems(conn.Uid, f.Ids);
        // Delivered over the LAN: the copy in their internet-sync inbox is no longer needed. (Files are
        // released separately, once the colleague has actually pulled the whole file from us.)
        foreach (var r in rows.Where(r => r.Cloud))
            _cloudDeletes.Enqueue($"in/{conn.Uid}/{r.Id}");
        if (rows.Any(r => r.Cloud)) KickCloud();
    }

    /// <summary>Opaque (relayed/bridged) blobs no mailbox item references any more, kept a week for late downloads.</summary>
    private void PruneOpaqueBlobs()
    {
        foreach (var b in Db.GetStaleOpaqueBlobs(Ids.NowMs() - (long)TimeSpan.FromDays(7).TotalMilliseconds))
        {
            if (Db.RelayReferencesBlob(b)) continue;
            Blobs.Delete(b);
            Db.DeleteBlob(b);
        }
    }

    public (int Items, long Bytes) RelayUsage() => (Db.RelayTargets().Sum(t => Db.GetRelayItems(t).Count), Db.RelayBytes());
}
