using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using LanChat.Core.Cloud;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Net;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

internal sealed class CloudPresence
{
    public long Direct; // last heartbeat of the user's own PC in the internet sync (local clock)
    public long Lan;    // last time a gateway reported the user on its office LAN (local clock)
    public string? Via; // that gateway
}

/// <summary>
/// Path 4 — internet sync through a Firebase Realtime Database ("the cloud").
///
/// The LAN always comes first. A PC that can reach the internet becomes a <b>gateway</b> for everyone
/// it can see on its LAN and:
///  • copies events and receipts for recipients that are NOT reachable on the LAN into their cloud
///    inboxes (its own messages, mailbox items colleagues handed it, and group messages it received);
///  • pulls the cloud inboxes of LAN-only colleagues and hands the items to them over the LAN;
///  • publishes signed profile cards and "who is where" presence.
/// Files up to 25 MB follow the same rules (LAN first, cloud only for recipients the LAN cannot reach);
/// bigger files are LAN-only. Everything stored is end-to-end encrypted by the event envelope and then
/// again with the workspace key, under a path derived from the workspace secret.
/// </summary>
public sealed partial class ChatNode
{
    public const long CloudFileLimit = 25L * 1024 * 1024;
    private const int CloudFlushBytes = 3 * 1024 * 1024;
    private static readonly long CloudBlobTtlMs = (long)TimeSpan.FromDays(14).TotalMilliseconds;
    private static readonly long CloudItemTtlMs = (long)TimeSpan.FromDays(30).TotalMilliseconds;
    // Heartbeats every minute and a directory refresh at least every 5 minutes: 7 minutes never flickers.
    private static readonly long PresenceFreshMs = (long)TimeSpan.FromMinutes(7).TotalMilliseconds;
    private const string DirBell = "_dir"; // bell/_dir: "the directory changed" (someone came, left or updated a card)

    private CloudConfig? _cloud;
    private bool _cloudFromFile;
    private IRtdb? _rtdb;
    private CancellationTokenSource? _cloudCts;
    private long _cloudOkAt;
    private string? _cloudError;
    private long _serverOffset; // server clock − local clock (ms)
    private TaskCompletionSource _cloudKick = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _wasCloudOnline;
    private long _lastDirectory;
    private volatile bool _dirDue;        // directory bell rang (or the user opened the people list)
    private long _dirBell;                // last directory bell seen
    private long _lastRing;               // last time we rang the directory bell
    private volatile bool _ringPending;
    private volatile HashSet<string> _lanReported = []; // LAN colleagues we last reported in lan/{uid}
    private int _bridgingCount;

    // File store (Cloudflare R2 behind the LanChat Worker). Its address is published in the workspace at cfg/f.
    private IFileStore? _files;
    private string? _filesUrl;
    private long _filesCheckedAt;
    private long _filesRefusedUntil;      // store said "full" / "limit": use Firebase until then
    private FileStoreUsage? _filesUsage;
    private const int FileStoreTtlDays = 14;
    private const int RangeChunks = 16;    // chunks per download request (~4 MB)

    private readonly ConcurrentDictionary<string, long> _bells = new();
    private readonly ConcurrentDictionary<string, long> _bellDone = new();
    private readonly ConcurrentDictionary<string, CloudPresence> _presence = new();
    private readonly ConcurrentDictionary<string, long> _bridged = new();       // "target|item" → time handed over
    private readonly ConcurrentDictionary<string, long> _stuck = new();         // own inbox items to retry later
    private readonly ConcurrentDictionary<string, long> _cardsUp = new();       // uid (or "av:"+uid) → version published
    private readonly ConcurrentDictionary<string, long> _cloudCardVer = new();  // uid → card version in the cloud
    private readonly ConcurrentDictionary<string, byte> _blobUploads = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, long>> _dirSent = new();
    private readonly ConcurrentQueue<string> _cloudDeletes = new();

    /// <summary>Internet-sync state changed (configured, online/offline, error).</summary>
    public event Action? CloudChanged;

    public bool CloudConfigured => _cloud is not null && Settings.CloudEnabled;

    /// <summary>True while this PC can talk to the internet sync (it then acts as a gateway for its LAN).</summary>
    public bool CloudOnline => CloudConfigured && _rtdb is not null && _cloudOkAt > 0 &&
                               Ids.NowMs() - _cloudOkAt < Math.Max(90_000, 3 * (long)Options.CloudHeartbeat.TotalMilliseconds);

    private string P(string rel) => rel.Length == 0 ? $"w/{_cloud!.Ws}" : $"w/{_cloud!.Ws}/{rel}";

    internal static string ItemId(string key, string target) =>
        Convert.ToHexStringLower(CryptoUtil.Sha256(Encoding.UTF8.GetBytes(key + "|" + target)))[..32];

    /// <summary>Receipt items get a new id per version, so the receiver deleting an old one can never remove a newer one.</summary>
    internal static string ReceiptItemId(ReceiptState s, string target) => ItemId($"r:{s.Conv}:{s.Member}@{s.Ts}", target);

    internal static string ReceiptRKey(ReceiptState s) => s.Conv + ":" + s.Member;

    /// <summary>For a receipts item: its "conv:member" replacement key (null when malformed).</summary>
    private static string? RKeyOf(byte[] data) =>
        Json.Parse<ReceiptsFrame>(data) is { States: [var s] } ? ReceiptRKey(s) : null;

    // ───────────────────────── public API ─────────────────────────

    public CloudStatusView GetCloudStatus() => new()
    {
        Configured = _cloud is not null,
        Enabled = Settings.CloudEnabled,
        Online = CloudOnline,
        Workspace = _cloud?.Name,
        Host = _cloud is null ? null : new Uri(_cloud.DbUrl).Host,
        Error = CloudOnline ? null : _cloudError,
        LastOk = _cloudOkAt,
        Bridging = CloudOnline ? _bridgingCount : 0,
        Pending = CloudConfigured ? Db.CloudQueueCount() : 0,
        FromFile = _cloudFromFile,
        Invite = _cloud?.ToInvite(),
        FileStore = _files is not null,
        FileStoreUsed = _filesUsage?.Used ?? 0,
        FileStoreQuota = _filesUsage?.Quota ?? 0,
    };

    /// <summary>Joins the workspace in <paramref name="invite"/> (null = back to the one shipped with the app).
    /// Returns an error message, or null on success.</summary>
    public string? SetCloudInvite(string? invite)
    {
        invite = string.IsNullOrWhiteSpace(invite) ? null : invite.Trim();
        if (invite is not null && CloudConfig.FromInvite(invite) is null)
            return "That is not a valid LanChat workspace code (it starts with " + CloudConfig.InvitePrefix + ").";
        UpdateSettings(s => s.CloudInvite = invite);
        if (IsStarted) StartCloud();
        return null;
    }

    public void SetCloudEnabled(bool enabled)
    {
        UpdateSettings(s => s.CloudEnabled = enabled);
        if (IsStarted) StartCloud();
    }

    /// <summary>Asks for fresh presence/directory data (e.g. when the user opens the people list).</summary>
    public void RefreshCloudDirectory()
    {
        _dirDue = true;
        KickCloud();
    }

    /// <summary>Minimum gap between directory fetches/rings, so a burst of changes costs one download.</summary>
    private long DirGapMs => (long)Math.Min(Options.CloudDirectoryGap.TotalMilliseconds, Options.CloudDirectoryInterval.TotalMilliseconds);

    private HashSet<string> LanPeersNow() => OnlinePeers().Where(u => u != MyUid).Take(500).ToHashSet();

    // ───────────────────────── lifecycle ─────────────────────────

    private IEnumerable<string> CloudConfigFiles()
    {
        if (Options.CloudConfigFile is { } f)
        {
            if (f.Length > 0) yield return f;
            yield break;
        }
        yield return Path.Combine(Options.DataDir, "lanchat.cloud.json");
        yield return Path.Combine(AppContext.BaseDirectory, "lanchat.cloud.json");
    }

    private void StartCloud()
    {
        StopCloud(goodbye: true);
        _ringPending = true; // tell everyone we (and our LAN) appeared
        var cfg = CloudConfig.FromInvite(Settings.CloudInvite);
        _cloudFromFile = false;
        if (cfg is null)
            foreach (var f in CloudConfigFiles())
                if (CloudConfig.FromFile(f) is { } c) { cfg = c; _cloudFromFile = true; break; }
        _cloud = cfg;
        if (cfg is not null && Settings.CloudEnabled)
        {
            var db = Options.RtdbFactory?.Invoke(cfg) ?? new RtdbClient(cfg.DbUrl);
            _rtdb = db;
            _cloudCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var ct = _cloudCts.Token;
            Bg.Run(() => CloudLoop(db, ct), "cloud loop");
            Bg.Run(() => BellLoop(db, ct), "cloud stream");
            Log.Info($"internet sync: workspace '{cfg.Name}' on {new Uri(cfg.DbUrl).Host}");
        }
        UpdateCloudState(force: true);
    }

    /// <param name="goodbye">mark this PC (and the LAN colleagues it reported) offline right away instead of
    /// letting the presence go stale; <paramref name="wait"/> blocks up to 1.5 s for it (app exit).</param>
    private void StopCloud(bool goodbye = false, bool wait = false)
    {
        if (goodbye && _rtdb is { } gdb && _cloud is not null && CloudOnline)
        {
            try
            {
                var patch = new JsonObject
                {
                    [$"on/{MyUid}"] = new JsonObject { ["t"] = RtdbClient.Now, ["x"] = 1 },
                    [$"bell/{DirBell}"] = RtdbClient.Now,
                };
                foreach (var uid in _lanReported)
                    patch[$"lan/{uid}"] = new JsonObject { ["t"] = RtdbClient.Now, ["by"] = MyUid, ["x"] = 1 };
                var t = gdb.PatchAsync(P(""), patch, CancellationToken.None);
                if (wait) t.Wait(1500);
            }
            catch (Exception ex) { Log.Warn($"internet sync: goodbye not sent ({ex.Message})"); }
        }
        _lanReported = [];
        var files = _files;
        _files = null;
        _filesUrl = null;
        _filesCheckedAt = 0;
        if (files is not null) Bg.Run(async () => { await Task.Delay(2000); files.Dispose(); }, "file store dispose");
        _cloudCts?.Cancel();
        _cloudCts = null;
        var db = _rtdb;
        _rtdb = null;
        _cloudOkAt = 0;
        _bellDone.Clear();
        if (db is not null) Bg.Run(async () => { await Task.Delay(2000); db.Dispose(); }, "cloud dispose");
    }

    private void CloudOk()
    {
        _cloudOkAt = Ids.NowMs();
        _cloudError = null;
        UpdateCloudState();
    }

    private void CloudFailed(Exception ex)
    {
        var msg = ex switch
        {
            RtdbException { Status: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } =>
                "The workspace refused access (database rules not deployed?)",
            RtdbException r => r.Message,
            HttpRequestException or TaskCanceledException or TimeoutException or IOException => "No internet connection",
            _ => ex.Message,
        };
        if (msg != _cloudError) Log.Warn($"internet sync: {msg} ({ex.GetType().Name}: {ex.Message})");
        _cloudError = msg;
        _cloudOkAt = 0;
        UpdateCloudState();
    }

    /// <summary>Raises events and re-announces our flags when we gain or lose the internet.</summary>
    private void UpdateCloudState(bool force = false)
    {
        var on = CloudOnline;
        if (on == _wasCloudOnline && !force) return;
        var changed = on != _wasCloudOnline;
        _wasCloudOnline = on;
        if (changed)
        {
            Log.Info(on ? "internet sync: online — acting as gateway for this LAN" : "internet sync: offline");
            _disc?.AnnounceNow();
            foreach (var c in _cm?.All ?? [])
                c.Send(Ft.Hello, MakeHello(c.Uid));
            PeersChanged?.Invoke();
        }
        CloudChanged?.Invoke();
    }

    private void KickCloud() => Volatile.Read(ref _cloudKick).TrySetResult();

    private async Task WaitKick(TimeSpan max, CancellationToken ct)
    {
        var tcs = Volatile.Read(ref _cloudKick);
        await Task.WhenAny(tcs.Task, Task.Delay(max, ct));
        ct.ThrowIfCancellationRequested();
        if (tcs.Task.IsCompleted)
            Interlocked.CompareExchange(ref _cloudKick, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), tcs);
    }

    private TimeSpan CloudBackoff(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(60_000, Options.CloudRetry.TotalMilliseconds * Math.Pow(2, Math.Clamp(failures - 1, 0, 3))));

    private async Task CloudLoop(IRtdb db, CancellationToken ct)
    {
        long lastBeat = 0, lastSelf = 0, lastBridgeAll = 0, lastDirSend = 0;
        var lastPrune = Ids.NowMs() - (long)TimeSpan.FromHours(6).TotalMilliseconds + 10 * 60_000;
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var now = Ids.NowMs();
            try
            {
                var lanChanged = CloudOnline && !_lanReported.SetEquals(LanPeersNow());
                if (!CloudOnline || now - lastBeat >= Options.CloudHeartbeat.TotalMilliseconds || lanChanged ||
                    _ringPending && now - _lastRing >= DirGapMs)
                {
                    await Heartbeat(db, ct);
                    lastBeat = now;
                }
                if (CloudOnline)
                {
                    if (now - _filesCheckedAt >= 30 * 60_000) await RefreshFileStore(db, ct);
                    await Uplink(db, ct);
                    if (_bells.GetValueOrDefault(MyUid) > _bellDone.GetValueOrDefault(MyUid, -1) || now - lastSelf > 120_000)
                    {
                        await DownlinkSelf(db, ct);
                        lastSelf = now;
                    }
                    var all = now - lastBridgeAll > 60_000;
                    await Bridge(db, all, ct);
                    if (all) lastBridgeAll = now;
                    var dirNow = _dirDue && now - _lastDirectory >= DirGapMs;
                    if (dirNow || now - _lastDirectory >= Options.CloudDirectoryInterval.TotalMilliseconds)
                    {
                        _dirDue = false;
                        await RefreshDirectory(db, ct);
                        _lastDirectory = now;
                    }
                    if (dirNow || now - lastDirSend >= Math.Min(60_000, Options.CloudDirectoryInterval.TotalMilliseconds))
                    {
                        foreach (var c in _cm?.All ?? [])
                            if ((FlagsOf(c.Uid) & (int)PeerFlags.Cloud) == 0) SendDirectory(c);
                        lastDirSend = now;
                    }
                    if (now - lastPrune > TimeSpan.FromHours(6).TotalMilliseconds)
                    {
                        lastPrune = now;
                        await Prune(db, ct);
                    }
                    await FlushCloudDeletes(db, ct);
                }
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                CloudFailed(ex);
            }
            try { await WaitKick(CloudOnline ? Options.CloudTick : CloudBackoff(failures), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    // ───────────────────────── heartbeat, presence, cards ─────────────────────────

    private async Task Heartbeat(IRtdb db, CancellationToken ct)
    {
        var sent = Ids.NowMs();
        var res = await db.PutAsync(P($"on/{MyUid}"), new JsonObject { ["t"] = RtdbClient.Now, ["g"] = _bridgingCount }, ct);
        var back = Ids.NowMs();
        if (res?["t"] is JsonValue v && v.TryGetValue<long>(out var server))
            _serverOffset = server - (sent + back) / 2;
        CloudOk();

        var cfg = _cloud!;
        var patch = new JsonObject();
        var after = new List<Action>();
        var lanNow = LanPeersNow();
        var ring = _ringPending || !lanNow.SetEquals(_lanReported);
        foreach (var uid in lanNow.Where(u => !Db.IsBlocked(u)))
            patch[$"lan/{uid}"] = new JsonObject { ["t"] = RtdbClient.Now, ["by"] = MyUid };
        foreach (var uid in _lanReported.Where(u => !lanNow.Contains(u)))
            patch[$"lan/{uid}"] = new JsonObject { ["t"] = RtdbClient.Now, ["by"] = MyUid, ["x"] = 1 }; // left our LAN

        // Publish signed cards (ours and those of colleagues on our LAN) the cloud does not have yet.
        var cards = new List<ProfileCard> { MyCard };
        cards.AddRange(OnlinePeers().Where(u => u != MyUid).Select(u => Db.GetCard(u)).OfType<ProfileCard>());
        foreach (var card in cards)
        {
            if (_cardsUp.GetValueOrDefault(card.Uid) >= card.Ver || _cloudCardVer.GetValueOrDefault(card.Uid) >= card.Ver &&
                card.Uid != MyUid) continue;
            patch[$"card/{card.Uid}"] = cfg.Seal(Json.Bytes(card));
            patch[$"cv/{card.Uid}"] = card.Ver;
            ring = true;
            var c = card;
            after.Add(() => { _cardsUp[c.Uid] = c.Ver; _cloudCardVer[c.Uid] = c.Ver; });

            if (Db.GetPeer(card.Uid) is { Avatar: { Length: > 0 and <= 200_000 } av, AvatarHash: { } h } &&
                h == card.AvatarHash && _cardsUp.GetValueOrDefault("av:" + card.Uid) < card.Ver)
            {
                patch[$"av/{card.Uid}"] = new JsonObject { ["h"] = h, ["d"] = cfg.Seal(av) };
                after.Add(() => _cardsUp["av:" + c.Uid] = c.Ver);
            }
        }
        var nowMs = Ids.NowMs();
        var ringNow = ring && nowMs - _lastRing >= DirGapMs;
        if (ringNow) patch[$"bell/{DirBell}"] = RtdbClient.Now;
        if (patch.Count > 0) await db.PatchAsync(P(""), patch, ct);
        foreach (var a in after) a();
        _lanReported = lanNow;
        if (ringNow) { _lastRing = nowMs; _ringPending = false; }
        else if (ring) _ringPending = true;
    }

    private CloudPresence PresenceOf(string uid) => _presence.GetOrAdd(uid, _ => new CloudPresence());

    /// <summary>The user's own PC is connected to the internet sync right now.</summary>
    internal bool IsCloudOnline(string uid) =>
        uid == MyUid ? CloudOnline : _presence.TryGetValue(uid, out var p) && Ids.NowMs() - p.Direct < PresenceFreshMs;

    /// <summary>A gateway somewhere reports the user on its office LAN right now.</summary>
    internal bool IsOfficeOnline(string uid) =>
        _presence.TryGetValue(uid, out var p) && Ids.NowMs() - p.Lan < PresenceFreshMs;

    private static long TsOf(JsonNode? n) =>
        n switch
        {
            JsonValue v when v.TryGetValue<long>(out var l) => l,
            JsonObject o when o["t"] is JsonValue tv && tv.TryGetValue<long>(out var t) => t,
            _ => 0,
        };

    private async Task RefreshDirectory(IRtdb db, CancellationToken ct)
    {
        var cfg = _cloud!;
        var on = await db.GetAsync(P("on"), null, ct) as JsonObject;
        var lan = await db.GetAsync(P("lan"), null, ct) as JsonObject;
        CloudOk();
        // An entry with "x" says the PC left (closed LanChat / left that LAN) at time t.
        foreach (var (uid, v) in on ?? [])
        {
            var ts = TsOf(v);
            if (ts <= 0 || uid == MyUid) continue;
            var t = ts - _serverOffset;
            var p = PresenceOf(uid);
            if (v?["x"] is not null) { if (t >= p.Direct) p.Direct = 0; }
            else p.Direct = Math.Max(p.Direct, t);
        }
        foreach (var (uid, v) in lan ?? [])
        {
            var ts = TsOf(v);
            if (ts <= 0 || uid == MyUid) continue;
            var t = ts - _serverOffset;
            var p = PresenceOf(uid);
            if (v?["x"] is not null)
            {
                if (t >= p.Lan) { p.Lan = 0; p.Via = null; }
            }
            else if (t > p.Lan)
            {
                p.Lan = t;
                p.Via = v?["by"]?.GetValue<string>();
            }
        }

        var changed = false;
        var cv = await db.GetAsync(P("cv"), null, ct) as JsonObject;
        foreach (var (uid, v) in cv ?? [])
        {
            if (uid == MyUid || !Ids.IsHexId(uid) || v is not JsonValue jv || !jv.TryGetValue<long>(out var ver)) continue;
            _cloudCardVer[uid] = ver;
            if (Db.IsBlocked(uid) || Db.GetCard(uid) is { } known && known.Ver >= ver) continue;
            var node = await db.GetAsync(P($"card/{uid}"), null, ct);
            var plain = cfg.Open(node is JsonValue s && s.TryGetValue<string>(out var str) ? str : null);
            if (plain is null || Json.Parse<ProfileCard>(plain) is not { } card || card.Uid != uid || !card.Verify()) continue;
            if (Db.UpsertCard(card)) changed = true;
        }

        // Avatars of people we cannot ask over the LAN.
        foreach (var p in Db.GetPeers())
        {
            if (p.Uid == MyUid || p.Blocked || p.Card.AvatarHash is null || p.AvatarHash == p.Card.AvatarHash || IsOnline(p.Uid)) continue;
            var node = await db.GetAsync(P($"av/{p.Uid}"), null, ct);
            if (node?["h"]?.GetValue<string>() != p.Card.AvatarHash) continue;
            var img = cfg.Open(node?["d"]?.GetValue<string>());
            if (img is null || Convert.ToHexStringLower(CryptoUtil.Sha256(img)) != p.Card.AvatarHash) continue;
            Db.SetAvatar(p.Uid, img, p.Card.AvatarHash);
            changed = true;
        }

        PeersChanged?.Invoke();
        if (changed) ConversationsChanged?.Invoke();
    }

    /// <summary>Gateway → LAN-only colleague: people known through the internet sync, and where they are.</summary>
    private void SendDirectory(Net.PeerConnection c)
    {
        var sent = _dirSent.GetOrAdd(c.Uid, _ => new ConcurrentDictionary<string, long>());
        var frame = new DirectoryFrame { Now = Ids.NowMs() };
        foreach (var p in Db.GetPeers())
        {
            if (p.Uid == c.Uid || p.Uid == MyUid || p.Blocked) continue;
            if (!_presence.TryGetValue(p.Uid, out var pr)) continue;
            if (pr.Direct == 0 && pr.Lan == 0)
            {
                frame.Pres.Add(new PresenceEntry { U = p.Uid }); // C = L = 0: left the internet sync
                continue;
            }
            if (sent.GetValueOrDefault(p.Uid) < p.Card.Ver)
            {
                frame.Cards.Add(p.Card);
                sent[p.Uid] = p.Card.Ver;
            }
            frame.Pres.Add(new PresenceEntry { U = p.Uid, C = pr.Direct, L = pr.Lan });
        }
        if (frame.Cards.Count > 0 || frame.Pres.Count > 0) c.Send(Ft.Directory, frame);
    }

    private void HandleDirectory(DirectoryFrame? f)
    {
        if (f is null) return;
        var skew = Ids.NowMs() - f.Now;
        var changed = false;
        foreach (var card in f.Cards.Take(2000))
        {
            if (card.Uid == MyUid || Db.IsBlocked(card.Uid)) continue;
            if (Db.GetCard(card.Uid) is { } known && known.Ver >= card.Ver) continue;
            if (card.Verify() && Db.UpsertCard(card)) changed = true;
        }
        foreach (var e in f.Pres.Take(5000))
        {
            if (e.U == MyUid || !Ids.IsHexId(e.U)) continue;
            var p = PresenceOf(e.U);
            if (e.C == 0 && e.L == 0) { p.Direct = 0; p.Lan = 0; continue; } // the gateway saw them leave
            if (e.C > 0) p.Direct = Math.Max(p.Direct, Math.Min(Ids.NowMs(), e.C + skew));
            if (e.L > 0) p.Lan = Math.Max(p.Lan, Math.Min(Ids.NowMs(), e.L + skew));
        }
        PeersChanged?.Invoke();
        if (changed) ConversationsChanged?.Invoke();
    }

    /// <summary>A gateway put some of my messages into the internet sync on my behalf.</summary>
    private void HandleCloudAck(CloudAckFrame? f)
    {
        if (f is null) return;
        var convs = new HashSet<string>();
        foreach (var item in f.Items.Take(5000))
        {
            var p = item.Split('|');
            if (p.Length != 2 || Db.GetEvent(p[0]) is not { } x || x.Ev.Author != MyUid) continue;
            if (Db.MarkOutboxCloud(p[0], p[1])) convs.Add(x.Ev.Conv);
        }
        foreach (var c in convs) ConversationChanged?.Invoke(c);
        if (convs.Count > 0) ConversationsChanged?.Invoke();
    }

    // ───────────────────────── uplink: LAN → cloud ─────────────────────────

    private bool HasDelivered(string conv, string member, string author, long seq) =>
        Db.GetReceipt(conv, member) is { } r && r.Delivered.GetValueOrDefault(author) >= seq;

    private static long BlobBytes(Storage.BlobRow b) => b.Size > 0 ? b.Size : (long)b.Total * BlobStore.ChunkSize;

    /// <summary>The file (≤ 25 MB, complete here) of a file event, registered for upload.</summary>
    private string[]? CloudBlobOf(ChatEvent ev)
    {
        if (ev.Kind != EventKind.File || Db.GetMessage(ev.Id) is not { BlobId: { } b }) return null;
        if (Db.GetBlob(b) is not { Complete: true } br || BlobBytes(br) > CloudFileLimit) return null;
        _blobUploads.TryAdd(b, 0);
        return [b];
    }

    private async Task Uplink(IRtdb db, CancellationToken ct)
    {
        var cfg = _cloud!;
        var now = Ids.NowMs();
        var patch = new JsonObject();
        var bells = new HashSet<string>();
        var done = new List<Action>();
        var changedConvs = new HashSet<string>();
        var acks = new Dictionary<string, List<string>>();
        long size = 0;

        async Task Flush()
        {
            if (patch.Count == 0) return;
            foreach (var b in bells) patch[$"bell/{b}"] = RtdbClient.Now;
            await db.PatchAsync(P(""), patch, ct);
            CloudOk();
            foreach (var a in done) a();
            Log.Info($"internet sync: uploaded {done.Count} item(s) for {bells.Count} recipient(s)");
            patch = new JsonObject();
            bells.Clear();
            done.Clear();
            size = 0;
        }

        async Task Add(string target, string id, string? kind, byte[] data, string[]? blobs, Action after)
        {
            var item = new JsonObject { ["k"] = kind ?? "e", ["d"] = cfg.Seal(data), ["t"] = RtdbClient.Now, ["f"] = MyUid };
            if (blobs is { Length: > 0 }) item["b"] = string.Join(",", blobs);
            patch[$"in/{target}/{id}"] = item;
            bells.Add(target);
            done.Add(after);
            size += data.Length * 4L / 3 + 256;
            if (size > CloudFlushBytes) await Flush();
        }

        // 1) My own messages, for recipients this LAN cannot reach right now.
        foreach (var o in Db.GetOutboxForCloud(1000))
        {
            if (Db.IsBlocked(o.Target)) continue;
            if (Db.GetEvent(o.EventId) is not { State: EventState.Full } x || x.Ev.Body is null)
            {
                Db.MarkOutboxCloud(o.EventId, o.Target);
                continue;
            }
            var ev = x.Ev;
            if (IsOnline(o.Target) && (_cm?.Get(o.Target) is not null || now - ev.Ts < 60_000)) continue; // LAN delivers it
            var target = o.Target;
            await Add(target, ItemId(ev.Id, target), null, Json.Bytes(new EventsFrame { Events = [ev], Cards = [MyCard] }),
                CloudBlobOf(ev), () =>
                {
                    Db.MarkOutboxCloud(ev.Id, target);
                    if (Db.GetMessage(ev.Id) is { Sent: false }) Db.MarkSent(ev.Id);
                    changedConvs.Add(ev.Conv);
                });
        }

        // 2) Mailbox items LAN colleagues handed us for people who are not on this LAN.
        foreach (var r in Db.GetRelayItemsForCloud(500))
        {
            if (IsOnline(r.Target) || Db.IsBlocked(r.Target)) continue;
            var blobs = r.Blobs.Where(b => Db.GetBlob(b) is { Complete: true } br && BlobBytes(br) <= CloudFileLimit).ToArray();
            foreach (var b in blobs) _blobUploads.TryAdd(b, 0);
            var row = r;
            await Add(r.Target, r.Id, r.Kind, r.Data, blobs, () =>
            {
                Db.MarkRelayCloud(row.Id, row.Target);
                if (row.Kind is not null || Json.Parse<EventsFrame>(row.Data) is not { } ef) return;
                foreach (var e in ef.Events)
                {
                    Db.DeleteCloudQueue(e.Id, row.Target); // same item, no second upload as a member
                    if (row.Src is not { Length: 32 } src || e.Author != src) continue;
                    if (!acks.TryGetValue(src, out var l)) acks[src] = l = [];
                    l.Add(e.Id + "|" + row.Target);
                }
            });
        }

        // 3) Group messages I received over the LAN, for members that are not here (after a grace
        //    period so the author or a relay usually does it first; same item id, so no duplicates).
        var delay = (long)Options.CloudMemberDelay.TotalMilliseconds;
        foreach (var q in Db.GetCloudQueue(1000))
        {
            if (Db.GetEvent(q.EventId) is not { State: EventState.Full } x || x.Ev.Body is null || Db.IsBlocked(q.Target) ||
                HasDelivered(x.Ev.Conv, q.Target, x.Ev.Author, x.Ev.Seq) || IsOnline(q.Target))
            {
                Db.DeleteCloudQueue(q.EventId, q.Target);
                continue;
            }
            if (now - q.Created < delay) continue;
            var ev = x.Ev;
            var itemId = ItemId(ev.Id, q.Target);
            if (Db.GetCard(ev.Author) is not { } authorCard || Db.HasRelayItem(itemId, q.Target))
            {
                Db.DeleteCloudQueue(q.EventId, q.Target); // the author's relay hand-over covers it
                continue;
            }
            var target = q.Target;
            await Add(target, itemId, null, Json.Bytes(new EventsFrame { Events = [ev], Cards = [authorCard] }),
                CloudBlobOf(ev), () =>
                {
                    Db.DeleteCloudQueue(ev.Id, target);
                    if (!acks.TryGetValue(ev.Author, out var l)) acks[ev.Author] = l = [];
                    l.Add(ev.Id + "|" + target); // tell the author (if on our LAN) it is safe in the cloud
                });
        }

        // 4) Receipts (mine, and LAN-only colleagues') for people who are not here. One slot per
        //    (conversation, member, recipient): a newer receipt simply replaces the older one.
        foreach (var rq in Db.GetReceiptQueue(1000))
        {
            if (IsOnline(rq.Target) || Db.IsBlocked(rq.Target) || Db.GetReceipt(rq.Conv, rq.Member) is not { } s)
            {
                Db.DeleteReceiptQueue(rq.Conv, rq.Member, rq.Target);
                continue;
            }
            var row = rq;
            var id = ReceiptItemId(s, rq.Target);
            if (Db.GetReceiptSent(rq.Conv, rq.Member, rq.Target) is { } prev && prev != id)
                patch[$"in/{rq.Target}/{prev}"] = null; // superseded
            await Add(rq.Target, id, "r", Json.Bytes(new ReceiptsFrame { States = [s] }), null, () =>
            {
                Db.DeleteReceiptQueue(row.Conv, row.Member, row.Target);
                Db.SetReceiptSent(row.Conv, row.Member, row.Target, id);
            });
        }
        await Flush();

        // 5) Files (≤ 25 MB) referenced by what we uploaded or that finished downloading here.
        foreach (var blob in _blobUploads.Keys.ToList())
        {
            if (await UploadBlob(db, blob, ct)) _blobUploads.TryRemove(blob, out _);
        }

        foreach (var c in changedConvs) ConversationChanged?.Invoke(c);
        if (changedConvs.Count > 0) ConversationsChanged?.Invoke();
        foreach (var (src, items) in acks) _cm?.Get(src)?.Send(Ft.CloudAck, new CloudAckFrame { Items = items });
    }

    /// <summary>Recipients of a blob that the LAN cannot reach and that have not confirmed the message.</summary>
    private List<string> CloudBlobTargets(string blobId)
    {
        var targets = new HashSet<string>();
        var row = Db.GetBlob(blobId);
        if (row?.MsgId is { } msgId && Db.GetMessage(msgId) is { } m)
            foreach (var r in m.Rcpt)
                if (r != MyUid && !IsOnline(r) && !HasDelivered(m.Conv, r, m.Author, m.Seq)) targets.Add(r);
        foreach (var t in Db.RelayTargets())
            if (!IsOnline(t) && Db.GetRelayItems(t).Any(i => i.Blobs.Contains(blobId))) targets.Add(t);
        return [.. targets];
    }

    /// <summary>Uploads a complete local blob (already encrypted with its file key). Resumable. True when done or not needed.</summary>
    private async Task<bool> UploadBlob(IRtdb db, string blobId, CancellationToken ct)
    {
        if (Db.CloudBlobState(blobId) == 1) return true;
        var row = Db.GetBlob(blobId);
        if (row is not { Complete: true } || BlobBytes(row) > CloudFileLimit) return true;
        var targets = CloudBlobTargets(blobId);
        if (targets.Count == 0) return true;

        var m = await db.GetAsync(P($"blob/{blobId}/m"), null, ct);
        if (m?["done"]?.GetValue<bool>() == true)
        {
            Db.SetCloudBlobState(blobId, 1);
            return true;
        }
        if (await UploadToFileStore(db, row, targets, ct)) return true;

        // Firebase fallback (no file store, or it is full): the chunks themselves go into the database.
        var have = await db.GetAsync(P($"blob/{blobId}/c"), "shallow=true", ct) as JsonObject;
        if (have is null) await db.PatchAsync(P($"blob/{blobId}"), new JsonObject { ["s"] = RtdbClient.Now }, ct);
        for (var i = 0; i < row.Total; i++)
        {
            // "k0", "k1"… — numeric keys would make the database return an array.
            if (have?.ContainsKey("k" + i) == true) continue;
            var data = Blobs.ReadChunk(blobId, i);
            if (data is null) return true; // local copy damaged; nothing we can do
            await db.PatchAsync(P($"blob/{blobId}/c"), new JsonObject { ["k" + i] = Convert.ToBase64String(data) }, ct);
            CloudOk();
        }
        var need = new JsonObject();
        foreach (var t in targets) need[t] = true;
        await db.PatchAsync(P(""), new JsonObject
        {
            [$"blob/{blobId}/m"] = new JsonObject
            {
                ["n"] = row.Total, ["z"] = BlobBytes(row), ["done"] = true, ["t"] = RtdbClient.Now,
                ["x"] = Ids.NowMs() + _serverOffset + CloudBlobTtlMs,
            },
            [$"bneed/{blobId}"] = need,
        }, ct);
        Db.SetCloudBlobState(blobId, 1);
        Log.Info($"internet sync: uploaded file {blobId[..8]} ({row.Total} chunk(s)) for {targets.Count} recipient(s)");
        return true;
    }

    /// <summary>A blob finished downloading over the LAN: a gateway forwards it if someone off-LAN needs it.</summary>
    private void OnBlobComplete(string blobId)
    {
        if (!CloudConfigured || Db.GetBlob(blobId) is not { } b || BlobBytes(b) > CloudFileLimit) return;
        if (Db.CloudBlobState(blobId) == 1) return;
        _blobUploads.TryAdd(blobId, 0);
        KickCloud();
    }

    /// <summary>LAN sources failed: fetch a (≤ 25 MB) blob from the internet sync. Verifies every chunk when we can decrypt it.</summary>
    private async Task<bool> PullFromCloud(string blobId, FileMeta? meta, string? conv)
    {
        var db = _rtdb;
        if (db is null || !CloudOnline || meta is not null && meta.Size > CloudFileLimit) return false;
        var ct = _cloudCts?.Token ?? CancellationToken.None;
        try
        {
            var m = await db.GetAsync(P($"blob/{blobId}/m"), null, ct);
            if (m?["done"]?.GetValue<bool>() != true)
            {
                Log.Info($"internet sync: file {blobId[..8]} is not in the cloud (yet)");
                return false;
            }
            var total = m["n"]?.GetValue<int>() ?? 0;
            if (total is <= 0 or > 120 || meta is not null && total != meta.Chunks)
            {
                Log.Warn($"internet sync: file {blobId[..8]} has an unexpected size ({total} chunks)");
                return false;
            }
            var have = Db.GetBlob(blobId)?.Have ?? 0;
            var inStore = m["r2"] is not null;
            if (inStore && !await PullFromFileStore(blobId, meta, m["b"]?.GetValue<long>() ?? 0, total, have, ct)) return false;
            for (var i = inStore ? total : have; i < total; i++)
            {
                var node = await db.GetAsync(P($"blob/{blobId}/c/k{i}"), null, ct);
                if (node is not JsonValue v || !v.TryGetValue<string>(out var b64))
                {
                    Log.Warn($"internet sync: chunk {i} of file {blobId[..8]} is missing");
                    return false;
                }
                var data = Convert.FromBase64String(b64);
                if (meta is not null && BlobStore.DecryptChunk(meta, i, data) is null)
                {
                    Log.Warn($"internet sync: bad chunk {i} of {blobId[..8]}");
                    return false;
                }
                Blobs.WriteChunk(blobId, i, data);
                Db.SetBlobProgress(blobId, total, i + 1, false);
                TransferProgress?.Invoke(blobId, i + 1, total);
            }
            CloudOk();
            if (meta is not null && !Blobs.Verify(meta))
            {
                Blobs.Delete(blobId);
                Db.SetBlobProgress(blobId, total, 0, false);
                return false;
            }
            Db.SetBlobProgress(blobId, total, total, true);
            Db.SetCloudBlobState(blobId, 1);
            TransferProgress?.Invoke(blobId, total, total);
            if (conv is not null) ConversationChanged?.Invoke(conv);
            Log.Info($"internet sync: downloaded file {blobId[..8]}");
            if (meta is not null) await ReleaseCloudBlob(db, blobId, MyUid, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CloudFailed(ex);
            return false;
        }
    }

    /// <summary><paramref name="uid"/> no longer needs the cloud copy; the last one out deletes it.</summary>
    private async Task ReleaseCloudBlob(IRtdb db, string blobId, string uid, CancellationToken ct)
    {
        await db.DeleteAsync(P($"bneed/{blobId}/{uid}"), ct);
        var rest = await db.GetAsync(P($"bneed/{blobId}"), "shallow=true", ct);
        if (rest is not null) return;
        await DeleteFromFileStore(db, blobId, ct);
        await db.PatchAsync(P(""), new JsonObject { [$"blob/{blobId}"] = null, [$"bneed/{blobId}"] = null }, ct);
    }

    // ───────────────────────── file store (Cloudflare R2) ─────────────────────────

    /// <summary>Reads the file store address from the workspace (cfg/f) and its usage.</summary>
    private async Task RefreshFileStore(IRtdb db, CancellationToken ct)
    {
        _filesCheckedAt = Ids.NowMs();
        var (oldUrl, oldUsage) = (_filesUrl, _filesUsage);
        var node = await db.GetAsync(P("cfg/f"), null, ct);
        var url = node is JsonValue v && v.TryGetValue<string>(out var s) && CloudConfig.IsAllowedFilesUrl(s) ? s.TrimEnd('/') : null;
        if (url != _filesUrl)
        {
            var old = _files;
            _files = url is null ? null
                : Options.FileStoreFactory?.Invoke(_cloud!, url) ?? new WorkerFileStore(url, _cloud!.Ws, _cloud.FilesToken);
            _filesUrl = url;
            old?.Dispose();
            _filesUsage = null;
            Log.Info(url is null ? "internet sync: files go into Firebase (no file store configured)" : $"internet sync: files go to the file store at {new Uri(url).Host}");
        }
        if (_files is { } fs)
        {
            try { _filesUsage = await fs.UsageAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn($"internet sync: file store usage unavailable ({ex.Message})"); }
        }
        // Settings shows whether files go through the store and how full it is.
        if (_filesUrl != oldUrl || _filesUsage != oldUsage) CloudChanged?.Invoke();
    }

    /// <summary>Uploads the encrypted blob file to R2 in one request. False: not done, use Firebase instead.</summary>
    private async Task<bool> UploadToFileStore(IRtdb db, Storage.BlobRow row, List<string> targets, CancellationToken ct)
    {
        if (_files is not { } fs || Ids.NowMs() < _filesRefusedUntil) return false;
        var path = Blobs.PathOf(row.Id);
        if (!File.Exists(path)) return false;
        var encLen = new FileInfo(path).Length;
        try
        {
            await fs.PutAsync(row.Id, () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16),
                encLen, FileStoreTtlDays, ct);
        }
        catch (FileStoreFullException ex)
        {
            _filesRefusedUntil = Ids.NowMs() + 15 * 60_000;
            Log.Warn($"internet sync: file store refused {row.Id[..8]} ({ex.Message}); using Firebase");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"internet sync: file store upload of {row.Id[..8]} failed ({ex.Message}); using Firebase");
            return false;
        }
        var need = new JsonObject();
        foreach (var t in targets) need[t] = true;
        await db.PatchAsync(P(""), new JsonObject
        {
            [$"blob/{row.Id}/m"] = new JsonObject
            {
                ["n"] = row.Total, ["z"] = BlobBytes(row), ["b"] = encLen, ["r2"] = 1, ["done"] = true, ["t"] = RtdbClient.Now,
                ["x"] = Ids.NowMs() + _serverOffset + CloudBlobTtlMs,
            },
            [$"bneed/{row.Id}"] = need,
        }, ct);
        Db.SetCloudBlobState(row.Id, 1);
        if (_filesUsage is { } u) _filesUsage = u with { Used = u.Used + encLen, Count = u.Count + 1 };
        Log.Info($"internet sync: uploaded file {row.Id[..8]} ({encLen / 1024} KB) to the file store for {targets.Count} recipient(s)");
        return true;
    }

    /// <summary>Downloads chunks [from, total) of an R2-stored blob, ~4 MB per request, verifying each chunk when we can.</summary>
    private async Task<bool> PullFromFileStore(string blobId, FileMeta? meta, long encLen, int total, int from, CancellationToken ct)
    {
        if (_files is not { } fs)
        {
            Log.Warn($"internet sync: file {blobId[..8]} is in the file store, but this PC has no file store address yet");
            return false;
        }
        var maxLen = (long)total * BlobStore.EncChunkSize;
        if (encLen <= 0 || encLen > maxLen || encLen <= maxLen - BlobStore.EncChunkSize)
        {
            Log.Warn($"internet sync: file {blobId[..8]} has an unexpected stored size ({encLen})");
            return false;
        }
        for (var i = from; i < total; i += RangeChunks)
        {
            var count = Math.Min(RangeChunks, total - i);
            var offset = (long)i * BlobStore.EncChunkSize;
            var len = (int)Math.Min((long)count * BlobStore.EncChunkSize, encLen - offset);
            var data = await fs.GetRangeAsync(blobId, offset, len, ct);
            if (data is null || data.Length != len)
            {
                Log.Warn($"internet sync: file {blobId[..8]} is {(data is null ? "no longer in the file store" : "incomplete in the file store")}");
                return false;
            }
            for (var j = 0; j < count; j++)
            {
                var start = j * BlobStore.EncChunkSize;
                var chunk = data.AsSpan(start, Math.Min(BlobStore.EncChunkSize, len - start)).ToArray();
                if (meta is not null && BlobStore.DecryptChunk(meta, i + j, chunk) is null)
                {
                    Log.Warn($"internet sync: bad chunk {i + j} of {blobId[..8]} in the file store");
                    return false;
                }
                Blobs.WriteChunk(blobId, i + j, chunk);
                Db.SetBlobProgress(blobId, total, i + j + 1, false);
                TransferProgress?.Invoke(blobId, i + j + 1, total);
            }
        }
        return true;
    }

    private async Task DeleteFromFileStore(IRtdb db, string blobId, CancellationToken ct)
    {
        if (_files is not { } fs) return; // the Worker's expiry removes it anyway
        var inStore = await db.GetAsync(P($"blob/{blobId}/m/r2"), null, ct);
        if (inStore is null) return;
        try
        {
            await fs.DeleteAsync(blobId, ct);
            Log.Info($"internet sync: removed file {blobId[..8]} from the file store (everyone has it)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn($"internet sync: file store delete failed ({ex.Message})"); }
    }

    private async Task FlushCloudDeletes(IRtdb db, CancellationToken ct)
    {
        if (_cloudDeletes.IsEmpty) return;
        var patch = new JsonObject();
        var releases = new List<(string Blob, string Uid)>();
        while (patch.Count < 500 && _cloudDeletes.TryDequeue(out var path))
        {
            if (path.StartsWith("release:", StringComparison.Ordinal))
            {
                var p = path.Split(':');
                releases.Add((p[1], p[2]));
            }
            else patch[path] = null;
        }
        if (patch.Count > 0) await db.PatchAsync(P(""), patch, ct);
        foreach (var (blob, uid) in releases) await ReleaseCloudBlob(db, blob, uid, ct);
    }

    // ───────────────────────── downlink: cloud → me ─────────────────────────

    private async Task BellLoop(IRtdb db, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await db.StreamAsync(P("bell"), (ev, path, data) =>
                {
                    failures = 0;
                    CloudOk();
                    if (ev is "put" or "patch") OnBell(path, data);
                }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                if (ex is not (IOException or TimeoutException)) CloudFailed(ex);
            }
            try { await Task.Delay(CloudBackoff(failures), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void OnBell(string path, JsonNode? data)
    {
        var key = path.Trim('/');
        var kick = false;
        if (key.Length == 0)
        {
            if (data is JsonObject o)
                foreach (var (uid, v) in o) kick |= SetBell(uid, v);
        }
        else if (!key.Contains('/')) kick |= SetBell(key, data);
        if (kick) KickCloud();
    }

    private bool SetBell(string uid, JsonNode? v)
    {
        var ts = TsOf(v);
        if (ts <= 0) return false;
        if (uid == DirBell)
        {
            if (ts <= _dirBell) return false;
            _dirBell = ts;
            _dirDue = true;
            return true;
        }
        _bells[uid] = ts;
        return uid == MyUid || IsOnline(uid);
    }

    private async Task DownlinkSelf(IRtdb db, CancellationToken ct)
    {
        var bell = _bells.GetValueOrDefault(MyUid);
        var inbox = await db.GetAsync(P($"in/{MyUid}"), null, ct) as JsonObject;
        CloudOk();
        _bellDone[MyUid] = bell;
        if (inbox is null || inbox.Count == 0) return;

        var now = Ids.NowMs();
        var serverNow = now + _serverOffset;
        var events = new List<ChatEvent>();
        var cards = new List<ProfileCard>();
        var receipts = new List<ReceiptState>();
        var eventItems = new List<(string Id, List<string> EventIds, long T)>();
        var del = new JsonObject();
        foreach (var (id, node) in inbox)
        {
            if (_stuck.TryGetValue(id, out var until) && until > now) continue;
            var data = node is JsonObject item ? _cloud!.Open(item["d"]?.GetValue<string>()) : null;
            if (data is null) { del[id] = null; continue; }
            if (node!["k"]?.GetValue<string>() == "r")
            {
                if (Json.Parse<ReceiptsFrame>(data) is { } rf) receipts.AddRange(rf.States);
                del[id] = null;
            }
            else if (Json.Parse<EventsFrame>(data) is { } ef)
            {
                events.AddRange(ef.Events);
                cards.AddRange(ef.Cards ?? []);
                eventItems.Add((id, ef.Events.Select(e => e.Id).ToList(), TsOf(node)));
            }
            else del[id] = null;
        }

        if (events.Count > 0)
            HandleEvents(null, new EventsFrame { Events = events, Cards = cards.DistinctBy(c => (c.Uid, c.Ver)).ToList() }, fromCloud: true);
        var progress = eventItems.Any(i => i.EventIds.All(e => Db.GetEvent(e) is not null));
        if (receipts.Count > 0) HandleReceipts(new ReceiptsFrame { States = receipts }, fromCloud: true);

        foreach (var (id, evIds, t) in eventItems)
        {
            if (evIds.All(e => Db.GetEvent(e) is not null) || serverNow - t > TimeSpan.FromDays(3).TotalMilliseconds)
            {
                del[id] = null;
                _stuck.TryRemove(id, out _);
            }
            else _stuck[id] = now + 60_000; // needs context we lack (e.g. an older group event); retried in a minute
        }
        if (progress && !_stuck.IsEmpty)
        {
            _stuck.Clear(); // what was missing may have just arrived
            _bellDone.TryRemove(MyUid, out _);
        }
        if (del.Count > 0) await db.PatchAsync(P($"in/{MyUid}"), del, ct);
        Log.Info($"internet sync: received {eventItems.Count} message item(s) and {receipts.Count} receipt(s)");
    }

    // ───────────────────────── bridge: cloud → LAN-only colleagues ─────────────────────────

    private async Task Bridge(IRtdb db, bool all, CancellationToken ct)
    {
        var online = OnlinePeers().Where(u => u != MyUid && !Db.IsBlocked(u)).ToList();
        var targets = online.Where(u => (FlagsOf(u) & (int)PeerFlags.Cloud) == 0).ToList();
        _bridgingCount = targets.Count;
        // When several gateways share a LAN, the one with the lowest id goes first; the others step in after 45 s.
        var deferToPeer = online.Any(u => (FlagsOf(u) & (int)PeerFlags.Cloud) != 0 && string.CompareOrdinal(u, MyUid) < 0);
        var cfg = _cloud!;
        foreach (var t in targets)
        {
            var bell = _bells.GetValueOrDefault(t);
            if (!all && bell <= _bellDone.GetValueOrDefault(t, -1)) continue;
            var inbox = await db.GetAsync(P($"in/{t}"), null, ct) as JsonObject;
            CloudOk();
            _bellDone[t] = bell;
            if (inbox is null || inbox.Count == 0) continue;

            var serverNow = Ids.NowMs() + _serverOffset;
            var added = 0;
            foreach (var (id, node) in inbox)
            {
                if (!Ids.IsHexId(id) || node is not JsonObject item || _bridged.ContainsKey(t + "|" + id)) continue;
                if (deferToPeer && serverNow - TsOf(item) < 45_000) { _bellDone[t] = 0; continue; }
                var data = cfg.Open(item["d"]?.GetValue<string>());
                if (data is null) continue;
                var blobs = (item["b"]?.GetValue<string>() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Where(Ids.IsHexId).ToArray();
                foreach (var b in blobs) await EnsureBlobFromCloud(b);
                var isReceipt = item["k"]?.GetValue<string>() == "r";
                var relayItem = new RelayItem { Id = id, Target = t, Data = data, Blobs = blobs, K = isReceipt ? "r" : null };
                var replaced = new List<string>();
                if (Db.AddRelayItem(relayItem, Ids.NowMs() + RelayTtlMs, src: "cloud", cloud: true,
                        rkey: isReceipt ? RKeyOf(data) : null, replaced: replaced)) added++;
                foreach (var prev in replaced) _cloudDeletes.Enqueue($"in/{t}/{prev}");
                _bridged[t + "|" + id] = Ids.NowMs();
            }
            if (added > 0)
            {
                Log.Info($"internet sync: bridging {added} item(s) to LAN-only {t[..8]}");
                await DeliverRelayItems(t);
            }
        }
        var old = Ids.NowMs() - 3_600_000;
        foreach (var (k, v) in _bridged)
            if (v < old) _bridged.TryRemove(k, out _);
    }

    /// <summary>Gateway: makes a file a LAN-only colleague will ask for available locally.</summary>
    private async Task EnsureBlobFromCloud(string blobId)
    {
        var row = Db.GetBlob(blobId);
        if (row is { Complete: true } || _downloading.ContainsKey(blobId)) return;
        if (row is { Opaque: false })
        {
            StartDownload(blobId, null); // a file of ours: LAN first, then the cloud, verified against its hash
            return;
        }
        if (row is null) Db.UpsertBlob(blobId, 0, 0, complete: false, opaque: true, msgId: null, wanted: false);
        if (!_downloading.TryAdd(blobId, 0)) return;
        try { await PullFromCloud(blobId, null, null); }
        finally { _downloading.TryRemove(blobId, out _); }
    }

    // ───────────────────────── housekeeping ─────────────────────────

    private async Task Prune(IRtdb db, CancellationToken ct)
    {
        var serverNow = Ids.NowMs() + _serverOffset;
        var patch = new JsonObject();

        // Files: expired, fully collected, or abandoned half-way.
        var blobs = await db.GetAsync(P("blob"), "shallow=true", ct) as JsonObject;
        foreach (var (id, _) in blobs ?? [])
        {
            var m = await db.GetAsync(P($"blob/{id}/m"), null, ct);
            var started = TsOf((await db.GetAsync(P($"blob/{id}/s"), null, ct)) ?? JsonValue.Create(0L));
            var expired = m is null
                ? serverNow - started > TimeSpan.FromDays(1).TotalMilliseconds
                : (m["x"]?.GetValue<long>() ?? 0) < serverNow ||
                  serverNow - TsOf(m) > 3_600_000 && await db.GetAsync(P($"bneed/{id}"), "shallow=true", ct) is null;
            if (!expired) continue;
            if (m?["r2"] is not null) await DeleteFromFileStore(db, id, ct);
            patch[$"blob/{id}"] = null;
            patch[$"bneed/{id}"] = null;
        }

        // Inbox items nobody collected within 30 days.
        var inboxes = await db.GetAsync(P("in"), "shallow=true", ct) as JsonObject;
        foreach (var (uid, _) in inboxes ?? [])
        {
            var old = await db.GetAsync(P($"in/{uid}"), $"orderBy=%22t%22&endAt={serverNow - CloudItemTtlMs}", ct) as JsonObject;
            foreach (var (id, _) in old ?? []) patch[$"in/{uid}/{id}"] = null;
        }

        // Presence of PCs not seen for 90 days.
        foreach (var node in new[] { "on", "lan" })
        {
            var map = await db.GetAsync(P(node), null, ct) as JsonObject;
            foreach (var (uid, v) in map ?? [])
                if (serverNow - TsOf(v) > TimeSpan.FromDays(90).TotalMilliseconds) patch[$"{node}/{uid}"] = null;
        }

        if (patch.Count > 0)
        {
            await db.PatchAsync(P(""), patch, ct);
            Log.Info($"internet sync: pruned {patch.Count} stale node(s)");
        }
    }
}
