using System.Collections.Concurrent;
using System.Net;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Net;
using LanChat.Core.Storage;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

public sealed class NodeOptions
{
    public required string DataDir { get; init; }
    /// <summary>Default folder for downloaded files (the app passes Downloads\LanChat from the Windows known folder).</summary>
    public string? DefaultDownloadsDir { get; init; }
    public int UdpPort { get; init; } = Ports.Udp;
    public int TcpPort { get; init; } = Ports.Tcp;
    public bool UseBroadcast { get; init; } = true;
    public List<IPEndPoint> Bootstrap { get; init; } = [];
    public TimeSpan AnnounceInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan OnlineTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(15);

    // ── internet sync ──
    /// <summary>Workspace file; null = DataDir\lanchat.cloud.json, then the one next to the exe; "" = none.</summary>
    public string? CloudConfigFile { get; init; }
    /// <summary>Test hook: replaces the file store client (args: workspace, address from cfg/f).</summary>
    public Func<Cloud.CloudConfig, string, Cloud.IFileStore>? FileStoreFactory { get; init; }
    /// <summary>Test hook: replaces the Firebase REST client.</summary>
    public Func<Cloud.CloudConfig, Cloud.IRtdb>? RtdbFactory { get; init; }
    public TimeSpan CloudTick { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan CloudHeartbeat { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan CloudRetry { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan CloudDirectoryInterval { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Minimum gap between bell-triggered directory fetches (and between our own rings).</summary>
    public TimeSpan CloudDirectoryGap { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>How long a member-gateway waits before copying someone else's group message to the cloud.</summary>
    public TimeSpan CloudMemberDelay { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Test hook simulating separate networks: may we talk to this endpoint at all?</summary>
    public Func<IPEndPoint, bool>? Reachable { get; init; }

    /// <summary>Optional image thumbnailer supplied by the UI layer: path → (jpeg, width, height).</summary>
    public Func<string, (byte[] Jpeg, int W, int H)?>? Thumbnailer { get; init; }
}

internal sealed class PeerRuntime
{
    public string Ip = "";
    public int Port;
    public int Udp;
    public int Flags;
    public long LastSeen;
    public bool Bye;
    public long LastPersist;
    public long LastReply;
    public long LastProfileFetch;
    public bool WasOnline;
}

/// <summary>
/// The messaging engine facade used by the UI. Serverless: discovery, sessions, the replicated
/// event log, receipts, relaying and file transfer all live here.
/// </summary>
public sealed partial class ChatNode : IDisposable
{
    public NodeOptions Options { get; }
    internal Store Db { get; }
    internal LocalVault Vault { get; }
    internal BlobStore Blobs { get; }
    internal Hlc Clock { get; } = new();

    public Identity Me { get; private set; } = null!;
    public ProfileCard MyCard { get; private set; } = null!;
    public Settings Settings { get; private set; } = new();
    public string MyUid => Me.Uid;
    public int TcpPort => _cm?.Port ?? 0;
    public bool IsStarted { get; private set; }

    /// <summary>The conversation currently open in the UI (incoming messages there are not counted unread).</summary>
    public string? ActiveConversation { get; set; }

    public event Action? PeersChanged;
    public event Action<string>? ConversationChanged;
    public event Action? ConversationsChanged;
    public event Action<IncomingNotice>? Incoming;
    public event Action<string, string>? Typing;
    public event Action<string, int, int>? TransferProgress;
    public event Action? ProfileChanged;

    private readonly ConcurrentDictionary<string, PeerRuntime> _rt = new();
    private readonly ConcurrentDictionary<string, long> _pexTargets = new();
    private readonly CancellationTokenSource _cts = new();
    private Discovery? _disc;
    private ConnectionManager? _cm;
    private long _tick;

    public ChatNode(NodeOptions options)
    {
        Options = options;
        Directory.CreateDirectory(options.DataDir);
        Log.Init(Path.Combine(options.DataDir, "logs"));
        Db = new Store(Path.Combine(options.DataDir, "lanchat.db"));
        Vault = new LocalVault(Path.Combine(options.DataDir, "vault.key"));
        Blobs = new BlobStore(Path.Combine(options.DataDir, "blobs"));
    }

    private static string IdentityPath(string dataDir) => Path.Combine(dataDir, "identity.json");

    public static bool HasIdentity(string dataDir) => File.Exists(IdentityPath(dataDir));

    /// <summary>First-run setup. Identity file is written last, so its existence means setup completed.</summary>
    public void CreateProfile(string name, string? designation, byte[]? avatarJpeg) => CreateProfile(name, designation, avatarJpeg, null, null);

    public void CreateProfile(string name, string? designation, byte[]? avatarJpeg, string? empId, string? mobile)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name is required");
        Me = Identity.Create();
        var hash = avatarJpeg is null ? null : Convert.ToHexStringLower(CryptoUtil.Sha256(avatarJpeg));
        MyCard = SignCard(name, designation, hash, 1, empId, mobile);
        Db.UpsertCard(MyCard);
        Db.SetAvatar(Me.Uid, avatarJpeg, hash);
        SaveSettings();
        Me.Save(IdentityPath(Options.DataDir));
        Log.Info($"created identity {Me.Uid}");
    }

    public void Load()
    {
        Me = Identity.Load(IdentityPath(Options.DataDir));
        MyCard = Db.GetCard(Me.Uid) ?? throw new InvalidDataException("profile missing from database");
        Settings = Json.Parse<Settings>(Db.GetMeta("settings")) ?? new Settings();
        Clock.Observe(Db.MaxEventTs());
    }

    public void Start()
    {
        if (IsStarted) return;
        if ((Identity?)Me is null) Load();
        var me = Me!;
        _cm = new ConnectionManager(me, () => MyCard, HandleFrame, uid => !Db.IsBlocked(uid)) { PingInterval = Options.PingInterval };
        _cm.Connected += OnConnected;
        _cm.Disconnected += _ => PeersChanged?.Invoke();
        _cm.Start(Options.TcpPort);
        _disc = new Discovery(Options.UdpPort, MakeAnnouncement, ExtraTargets, Options.UseBroadcast)
        {
            Interval = Options.AnnounceInterval,
        };
        _disc.Received += OnAnnouncement;
        _disc.Start();
        IsStarted = true;
        RefreshCardIp();
        StartCloud();
        Bg.Run(MaintenanceLoop, "maintenance");
        Log.Info($"node {me.Uid[..8]} started (tcp {_cm.Port}, udp {Options.UdpPort})");
    }

    public void SaveSettings() => Db.SetMeta("settings", Json.Str(Settings));

    // ───────────────────────── offices ─────────────────────────

    private HashSet<string> _myOffices = [];
    private long _myOfficesAt;

    private string? MyPrimaryIp()
    {
        try { return Offices.Primary(Discovery.GetLocalAddresses().Select(a => a.Address.ToString())); }
        catch { return null; }
    }

    /// <summary>The offices this PC is in (one per network it is on), refreshed every 30 s.</summary>
    public IReadOnlySet<string> MyOffices()
    {
        var now = Ids.NowMs();
        if (now - _myOfficesAt > 30_000)
        {
            try { _myOffices = Discovery.GetLocalAddresses().Select(a => Offices.Key(a.Address.ToString())).OfType<string>().ToHashSet(); }
            catch { /* keep the last known */ }
            _myOfficesAt = now;
        }
        return _myOffices;
    }

    public void UpdateSettings(Action<Settings> change)
    {
        change(Settings);
        SaveSettings();
        _disc?.AnnounceNow();
    }

    // ───────────────────────── profile ─────────────────────────

    public byte[]? MyAvatar => Db.GetPeer(MyUid)?.Avatar;

    public void UpdateProfile(string name, string? designation, byte[]? avatarJpeg, bool avatarChanged) =>
        UpdateProfile(name, designation, avatarJpeg, avatarChanged, MyCard.EmpId, MyCard.Mobile);

    public void UpdateProfile(string name, string? designation, byte[]? avatarJpeg, bool avatarChanged, string? empId, string? mobile)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name is required");
        var hash = avatarChanged
            ? avatarJpeg is null ? null : Convert.ToHexStringLower(CryptoUtil.Sha256(avatarJpeg))
            : MyCard.AvatarHash;
        if (MyCard.EmpId is { } locked) empId = locked; // the employee ID can't be changed once set
        MyCard = SignCard(name, designation, hash, MyCard.Ver + 1, empId, mobile);
        Db.UpsertCard(MyCard);
        if (avatarChanged) Db.SetAvatar(MyUid, avatarJpeg, hash);
        PublishCard();
    }

    /// <summary>Re-signs the card when this PC's office address changed (new network, DHCP).</summary>
    private void RefreshCardIp()
    {
        var ip = MyPrimaryIp();
        if ((ip is null || ip == MyCard.Ip) && MyCard.Host == Environment.MachineName && MyCard.OsUser == Environment.UserName && MyCard.Since > 0) return;
        MyCard = SignCard(MyCard.Name, MyCard.Designation, MyCard.AvatarHash, MyCard.Ver + 1, MyCard.EmpId, MyCard.Mobile);
        Db.UpsertCard(MyCard);
        PublishCard();
    }

    private ProfileCard SignCard(string name, string? designation, string? avatarHash, long ver, string? empId, string? mobile) =>
        ProfileCard.Create(Me, name, designation, avatarHash, ver, empId, mobile, MyPrimaryIp() ?? MyCard?.Ip,
            Environment.MachineName, Environment.UserName, MyCard?.Since is > 0 ? MyCard.Since : Ids.NowMs());

    private void PublishCard()
    {
        var resp = new ProfileRespFrame { Card = MyCard, Avatar = MyAvatar };
        foreach (var c in _cm?.All ?? []) c.Send(Ft.ProfileResp, resp);
        _disc?.AnnounceNow();
        ProfileChanged?.Invoke();
    }

    // ───────────────────────── presence / discovery ─────────────────────────

    private int MyFlags => (Settings.RelayMode ? (int)PeerFlags.Relay : 0) | (Settings.HelpDeliver ? (int)PeerFlags.HelpDeliver : 0) |
                           (CloudOnline ? (int)PeerFlags.Cloud : 0);

    /// <summary>Simulated network separation (tests); always true in the app.</summary>
    private bool Reach(IPEndPoint ep) => Options.Reachable?.Invoke(ep) ?? true;

    private Announcement MakeAnnouncement(bool bye, bool reply)
    {
        var a = new Announcement
        {
            Card = MyCard, Port = _cm?.Port ?? Options.TcpPort, Udp = Options.UdpPort, Flags = MyFlags,
            Bye = bye, Reply = reply, Ts = Ids.NowMs(),
        };
        a.Sig = Me.Sign(a.SigningInput());
        return a;
    }

    public bool IsOnline(string uid)
    {
        if (uid == MyUid) return true;
        if (_cm?.Get(uid) is not null) return true;
        return _rt.TryGetValue(uid, out var rt) && !rt.Bye &&
               Ids.NowMs() - rt.LastSeen < Options.OnlineTimeout.TotalMilliseconds;
    }

    private IEnumerable<string> OnlinePeers() => _rt.Keys.Concat(_cm?.All.Select(c => c.Uid) ?? []).Distinct().Where(IsOnline);

    private int FlagsOf(string uid) => _rt.TryGetValue(uid, out var rt) ? rt.Flags : 0;

    private void OnAnnouncement(Announcement ann, IPEndPoint from)
    {
        var card = ann.Card;
        if (card.Uid == MyUid || string.IsNullOrEmpty(card.Uid) || !Reach(from)) return;
        var stored = Db.GetCard(card.Uid);
        var cardOk = stored is not null && stored.Sig.AsSpan().SequenceEqual(card.Sig) || card.Verify();
        if (!cardOk || !Verifier.Verify(card.SigPub, ann.SigningInput(), ann.Sig)) return;
        if (Db.IsBlocked(card.Uid)) return;

        var changed = stored is null || card.Ver > stored.Ver;
        if (changed) Db.UpsertCard(card);

        var now = Ids.NowMs();
        var rt = _rt.GetOrAdd(card.Uid, _ => new PeerRuntime());
        var wasOnline = IsOnline(card.Uid);
        if (ann.Bye)
        {
            rt.Bye = true;
            rt.LastSeen = now;
            Db.SetLastSeen(card.Uid, now);
            PeersChanged?.Invoke();
            return;
        }

        var ip = from.Address.ToString();
        var endpointChanged = rt.Ip != ip || rt.Port != ann.Port || rt.Udp != ann.Udp || rt.Flags != ann.Flags;
        var becameGateway = (ann.Flags & (int)PeerFlags.Cloud) != 0 && (rt.Flags & (int)PeerFlags.Cloud) == 0;
        var lostGateway = (ann.Flags & (int)PeerFlags.Cloud) == 0 && (rt.Flags & (int)PeerFlags.Cloud) != 0;
        rt.Ip = ip;
        rt.Port = ann.Port;
        rt.Udp = ann.Udp;
        rt.Flags = ann.Flags;
        rt.LastSeen = now;
        rt.Bye = false;
        if (endpointChanged || now - rt.LastPersist > 60_000)
        {
            rt.LastPersist = now;
            Db.SetPeerEndpoint(card.Uid, ip, ann.Port, ann.Udp, ann.Flags, now);
        }

        // Reply directly so peers on other subnets (reached by unicast/PEX) learn about us quickly.
        if (!ann.Reply && (!wasOnline || now - rt.LastReply > 30_000) && now - rt.LastReply > 2_000)
        {
            rt.LastReply = now;
            _disc?.SendTo(new IPEndPoint(from.Address, ann.Udp), reply: true);
        }

        var peer = Db.GetPeer(card.Uid);
        if (card.AvatarHash is not null && peer?.AvatarHash != card.AvatarHash) RequestProfile(card.Uid, card.Uid);

        if (!wasOnline || changed || becameGateway || lostGateway)
        {
            PeersChanged?.Invoke();
            if (changed) ConversationsChanged?.Invoke();
        }
        if (!wasOnline || becameGateway) Bg.Run(() => OnPeerOnline(card.Uid), "peer online");
        // A colleague lost the internet: we may have to serve as their gateway now.
        if (lostGateway && CloudOnline) { _bellDone.TryRemove(card.Uid, out _); KickCloud(); }
    }

    private async Task OnPeerOnline(string uid)
    {
        if (CloudOnline && (FlagsOf(uid) & (int)PeerFlags.Cloud) == 0)
        {
            // Check the internet-sync inbox of a colleague who just appeared on our LAN.
            _bellDone.TryRemove(uid, out _);
            KickCloud();
        }
        if (NeedsSession(uid)) await EnsureConnected(uid);
    }

    private bool NeedsSession(string uid) =>
        Db.SharedGroupConvs(MyUid, uid).Count > 0 ||
        Db.GetConversation(DirectConvId(MyUid, uid)) is not null ||
        Db.GetOutbox().Any(o => o.Target == uid) ||
        Db.RelayTargets().Contains(uid) ||
        NeedsGateway(uid);

    /// <summary>Without internet we keep a session to up to two LAN gateways (they bridge the cloud for us).</summary>
    private bool NeedsGateway(string uid)
    {
        if (CloudOnline || (FlagsOf(uid) & (int)PeerFlags.Cloud) == 0) return false;
        if (_cm?.Get(uid) is not null) return true;
        return (_cm?.All.Count(c => (FlagsOf(c.Uid) & (int)PeerFlags.Cloud) != 0) ?? 0) < 2;
    }

    internal async Task<PeerConnection?> EnsureConnected(string uid)
    {
        if (_cm is null || uid == MyUid || Db.IsBlocked(uid)) return null;
        if (_cm.Get(uid) is { } c) return c;
        IPEndPoint? ep = null;
        if (_rt.TryGetValue(uid, out var rt) && rt.Port > 0 && !rt.Bye && IPAddress.TryParse(rt.Ip, out var ip))
            ep = new IPEndPoint(ip, rt.Port);
        else if (Db.GetPeer(uid) is { Ip: not null, Port: > 0 } p && IPAddress.TryParse(p.Ip, out var ip2))
            ep = new IPEndPoint(ip2, p.Port);
        if (ep is null || !Reach(ep)) return null;
        return await _cm.ConnectAsync(uid, ep);
    }

    private IEnumerable<IPEndPoint> ExtraTargets()
    {
        var list = new List<IPEndPoint>(Options.Bootstrap);
        var scanCidr = _tick % 6 == 0;
        foreach (var entry in Settings.ManualPeers)
            list.AddRange(ParseManualPeer(entry, Options.UdpPort, scanCidr));

        var now = Ids.NowMs();
        foreach (var (key, until) in _pexTargets)
        {
            if (until < now) { _pexTargets.TryRemove(key, out _); continue; }
            if (IPEndPoint.TryParse(key, out var ep)) list.Add(ep);
        }

        // Known peers that live on other subnets never hear our broadcasts: unicast them.
        var locals = Discovery.GetLocalAddresses();
        var weekAgo = now - TimeSpan.FromDays(7).TotalMilliseconds;
        foreach (var p in Db.GetPeers())
        {
            if (p.Uid == MyUid || p.Blocked || p.LastSeen < weekAgo || p.Ip is null || p.Udp <= 0) continue;
            if (!IPAddress.TryParse(p.Ip, out var ip) || IPAddress.IsLoopback(ip)) continue;
            if (Discovery.IsOnLocalSubnet(ip, locals)) continue;
            list.Add(new IPEndPoint(ip, p.Udp));
        }
        return list.Distinct().Where(Reach);
    }

    /// <summary>"10.1.2.3", "10.1.2.3:45470", "10.1.2.0/24" (scanned), or a host name.</summary>
    public static IEnumerable<IPEndPoint> ParseManualPeer(string entry, int defaultUdp, bool expandCidr = true)
    {
        entry = entry.Trim();
        if (entry.Length == 0) yield break;
        var slash = entry.IndexOf('/');
        if (slash > 0)
        {
            if (!expandCidr) yield break;
            if (!IPAddress.TryParse(entry[..slash], out var baseIp) || !int.TryParse(entry[(slash + 1)..], out var bits)) yield break;
            if (bits is < 20 or > 32) yield break; // cap scans at /20 (4094 hosts)
            var b = baseIp.GetAddressBytes();
            var start = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
            var mask = bits == 32 ? 0xFFFFFFFFu : ~(0xFFFFFFFFu >> bits);
            var net = start & mask;
            var count = bits == 32 ? 1u : (~mask) + 1;
            for (uint i = 0; i < count; i++)
            {
                var a = net + i;
                if (bits < 31 && (i == 0 || i == count - 1)) continue;
                yield return new IPEndPoint(new IPAddress([(byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a]), defaultUdp);
            }
            yield break;
        }
        if (IPEndPoint.TryParse(entry, out var ep))
        {
            if (ep.Port == 0) ep.Port = defaultUdp;
            yield return ep;
            yield break;
        }
        IPAddress[] addrs;
        try { addrs = Dns.GetHostAddresses(entry); }
        catch { yield break; }
        foreach (var a in addrs.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            yield return new IPEndPoint(a, defaultUdp);
    }

    // ───────────────────────── sessions ─────────────────────────

    private void OnConnected(PeerConnection conn)
    {
        if (Db.UpsertCard(conn.Card)) ConversationsChanged?.Invoke();
        var rt = _rt.GetOrAdd(conn.Uid, _ => new PeerRuntime());
        if (conn.RemoteEndPoint is { } ep) rt.Ip = ep.Address.ToString();
        rt.LastSeen = Ids.NowMs();
        rt.Bye = false;

        conn.Send(Ft.Hello, MakeHello(conn.Uid));
        SendOffer(conn, null);
        Bg.Run(() => DeliverRelayItems(conn.Uid), "relay deliver on connect");
        PeersChanged?.Invoke();
    }

    private HelloFrame MakeHello(string toUid) => new()
    {
        Flags = MyFlags,
        Udp = Options.UdpPort,
        Peers = OnlinePeers().Where(u => u != toUid && _rt.ContainsKey(u)).Take(200)
            .Select(u => new PexEntry { Uid = u, Ip = _rt[u].Ip, Port = _rt[u].Port, Udp = _rt[u].Udp }).ToList(),
        Cloud = Settings.CloudShareOnLan && Settings.CloudEnabled ? _cloud?.ToInvite() : null,
    };

    private Task HandleFrame(PeerConnection conn, byte type, byte[] payload)
    {
        switch (type)
        {
            case Ft.Hello: HandleHello(conn, Json.Parse<HelloFrame>(payload)); break;
            case Ft.ProfileReq: HandleProfileReq(conn, Json.Parse<ProfileReqFrame>(payload)); break;
            case Ft.ProfileResp: HandleProfileResp(Json.Parse<ProfileRespFrame>(payload)); break;
            case Ft.Directory: HandleDirectory(Json.Parse<DirectoryFrame>(payload)); break;
            case Ft.CloudAck: HandleCloudAck(Json.Parse<CloudAckFrame>(payload)); break;
            case Ft.SyncOffer: HandleOffer(conn, Json.Parse<SyncOfferFrame>(payload)); break;
            case Ft.SyncReq: HandleSyncReq(conn, Json.Parse<SyncReqFrame>(payload)); break;
            case Ft.Events: HandleEvents(conn, Json.Parse<EventsFrame>(payload)); break;
            case Ft.Receipts: HandleReceipts(Json.Parse<ReceiptsFrame>(payload)); break;
            case Ft.RelayStore: HandleRelayStore(conn, Json.Parse<RelayFrame>(payload)); break;
            case Ft.RelayDeliver: HandleRelayDeliver(conn, Json.Parse<RelayFrame>(payload)); break;
            case Ft.RelayAck: HandleRelayAck(conn, Json.Parse<RelayAckFrame>(payload)); break;
            case Ft.BlobReq: HandleBlobReq(conn, Json.Parse<BlobReqFrame>(payload)); break;
            case Ft.BlobChunk: HandleBlobChunk(conn, payload); break;
            case Ft.BlobMissing: HandleBlobMissing(conn, Json.Parse<BlobMissingFrame>(payload)); break;
            case Ft.Typing: HandleTyping(conn, Json.Parse<TypingFrame>(payload)); break;
        }
        return Task.CompletedTask;
    }

    private void HandleHello(PeerConnection conn, HelloFrame? f)
    {
        if (f is null) return;
        var rt = _rt.GetOrAdd(conn.Uid, _ => new PeerRuntime());
        var wasGateway = (rt.Flags & (int)PeerFlags.Cloud) != 0;
        rt.Flags = f.Flags;
        rt.Udp = f.Udp;
        if (!wasGateway && (f.Flags & (int)PeerFlags.Cloud) != 0) PeersChanged?.Invoke();

        // Join the office's internet-sync workspace if a colleague has one and we have none.
        if (f.Cloud is { } invite && _cloud is null && Settings.CloudEnabled && Settings.CloudInvite is null &&
            Cloud.CloudConfig.FromInvite(invite) is { } cfg)
        {
            Log.Info($"internet sync: joining workspace '{cfg.Name}' shared by {conn.Card.Name}");
            UpdateSettings(s => s.CloudInvite = invite);
            StartCloud();
        }
        // We are this colleague's gateway: tell them who is out there and check their cloud inbox.
        if (CloudOnline && (f.Flags & (int)PeerFlags.Cloud) == 0)
        {
            SendDirectory(conn);
            _bellDone.TryRemove(conn.Uid, out _);
            KickCloud();
        }
        if (rt.Port == 0 && conn.Initiator && conn.RemoteEndPoint is { } ep) rt.Port = ep.Port;
        // Peer exchange: introduce ourselves to peers we cannot see yet (other subnets).
        foreach (var p in f.Peers)
        {
            if (p.Uid == MyUid || IsOnline(p.Uid) || Db.IsBlocked(p.Uid)) continue;
            if (!IPAddress.TryParse(p.Ip, out var ip) || p.Udp <= 0) continue;
            var target = new IPEndPoint(ip, p.Udp);
            if (!Reach(target)) continue;
            _pexTargets[target.ToString()] = Ids.NowMs() + 10 * 60_000;
            _disc?.SendTo(target);
        }
    }

    private void HandleProfileReq(PeerConnection conn, ProfileReqFrame? f)
    {
        if (f is null) return;
        var peer = Db.GetPeer(f.Uid);
        if (peer is null) return;
        conn.Send(Ft.ProfileResp, new ProfileRespFrame { Card = peer.Card, Avatar = peer.Avatar });
    }

    private void HandleProfileResp(ProfileRespFrame? f)
    {
        if (f is null || f.Card.Uid == MyUid || !f.Card.Verify()) return;
        var changed = Db.UpsertCard(f.Card);
        var card = Db.GetCard(f.Card.Uid)!;
        if (f.Avatar is not null && card.AvatarHash is not null &&
            Convert.ToHexStringLower(CryptoUtil.Sha256(f.Avatar)) == card.AvatarHash &&
            Db.GetPeer(card.Uid)?.AvatarHash != card.AvatarHash)
        {
            Db.SetAvatar(card.Uid, f.Avatar, card.AvatarHash);
            changed = true;
        }
        else if (card.AvatarHash is null && Db.GetPeer(card.Uid)?.AvatarHash is not null)
        {
            Db.SetAvatar(card.Uid, null, null);
            changed = true;
        }
        if (changed)
        {
            PeersChanged?.Invoke();
            ConversationsChanged?.Invoke();
        }
    }

    /// <summary>Asks <paramref name="via"/> (or any connected peer) for <paramref name="uid"/>'s card + avatar.</summary>
    private void RequestProfile(string uid, string? via)
    {
        var rt = _rt.GetOrAdd(uid, _ => new PeerRuntime());
        var now = Ids.NowMs();
        if (now - rt.LastProfileFetch < 60_000) return;
        rt.LastProfileFetch = now;
        Bg.Run(async () =>
        {
            var conn = via is not null && IsOnline(via) ? await EnsureConnected(via) : null;
            conn ??= _cm?.All.FirstOrDefault(c => (FlagsOf(c.Uid) & (int)PeerFlags.Cloud) != 0) ?? _cm?.All.FirstOrDefault();
            conn?.Send(Ft.ProfileReq, new ProfileReqFrame { Uid = uid });
        }, "profile request");
    }

    private void HandleTyping(PeerConnection conn, TypingFrame? f)
    {
        if (f is null || !SharedConvs(conn.Uid).Contains(f.Conv)) return;
        Typing?.Invoke(f.Conv, conn.Uid);
    }

    private readonly ConcurrentDictionary<string, long> _typingSent = new();

    public void SendTyping(string conv)
    {
        var now = Ids.NowMs();
        if (_typingSent.TryGetValue(conv, out var last) && now - last < 3000) return;
        _typingSent[conv] = now;
        foreach (var uid in RecipientsFor(conv).Where(u => u != MyUid))
            _cm?.Get(uid)?.Send(Ft.Typing, new TypingFrame { Conv = conv });
    }

    // ───────────────────────── blocking ─────────────────────────

    public void SetBlocked(string uid, bool blocked)
    {
        Db.SetBlocked(uid, blocked);
        if (blocked) _cm?.Get(uid)?.Close();
        PeersChanged?.Invoke();
        ConversationsChanged?.Invoke();
    }

    // ───────────────────────── maintenance ─────────────────────────

    private async Task MaintenanceLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            await Task.Delay(Options.TickInterval, _cts.Token);
            _tick++;
            try
            {
                // Presence transitions (peers that silently went away).
                var changed = false;
                foreach (var (uid, rt) in _rt)
                {
                    var online = IsOnline(uid);
                    if (online != rt.WasOnline)
                    {
                        rt.WasOnline = online;
                        changed = true;
                        if (!online) Db.SetLastSeen(uid, rt.LastSeen);
                    }
                }
                if (changed) PeersChanged?.Invoke();
                UpdateCloudState();

                if (_tick % 3 == 0) await RelayTick();
                if (_tick % 5 == 0 && _hasEmpInvites) ResolveEmployeeInvites();
                if (_tick % 60 == 30) { RefreshCardIp(); _hasEmpInvites = true; }
                if (_tick % 6 == 0) RetryDownloads();
                if (_tick % 12 == 0)
                {
                    foreach (var c in _cm?.All ?? []) SendOffer(c, null);
                    PruneIdleConnections();
                    FetchMissingAvatars();
                }
                if (_tick % 720 == 0)
                {
                    Db.ExpireOutbox(Ids.NowMs() - (long)TimeSpan.FromDays(30).TotalMilliseconds);
                    Db.ExpireCloudQueues(Ids.NowMs() - (long)TimeSpan.FromDays(14).TotalMilliseconds);
                    PruneOpaqueBlobs();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("maintenance", ex);
            }
        }
    }

    private void PruneIdleConnections()
    {
        var now = Ids.NowMs();
        foreach (var c in _cm?.All ?? [])
            if (now - c.LastUseful > TimeSpan.FromMinutes(10).TotalMilliseconds && !NeedsSession(c.Uid))
                c.Close();
    }

    private void FetchMissingAvatars()
    {
        foreach (var p in Db.GetPeers())
            if (p.Uid != MyUid && p.Card.AvatarHash is not null && p.AvatarHash != p.Card.AvatarHash)
                RequestProfile(p.Uid, IsOnline(p.Uid) ? p.Uid : null);
    }

    public IReadOnlyList<(string Address, string Interface)> LocalAddresses() =>
        Discovery.GetLocalAddresses().Select(a => (a.Address.ToString(), a.InterfaceName)).ToList();

    public void AnnounceNow() => _disc?.AnnounceNow();

    public void Dispose()
    {
        StopCloud(goodbye: true, wait: true);
        _cts.Cancel();
        _disc?.Dispose();
        _cm?.Dispose();
        Db.Dispose();
        Me?.Dispose();
    }
}
