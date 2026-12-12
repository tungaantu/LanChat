using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Storage;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

/// <summary>Read-side projections for the UI.</summary>
public sealed partial class ChatNode
{
    private PeerView ToView(PeerRow p)
    {
        var ip = _rt.TryGetValue(p.Uid, out var rt2) && rt2.Ip.Length > 0 ? rt2.Ip : p.Card.Ip ?? p.Ip;
        var office = Offices.Key(ip);
        var dup = EmpStatus(p.Uid, p.Card.EmpId);
        return ToView(p, ip, office, office is not null && MyOffices().Contains(office), dup.Replaced, dup.Others);
    }

    private PeerView ToView(PeerRow p, string? ip, string? office, bool sameOffice, bool replaced, string? dupOf) => new()
    {
        Uid = p.Uid, Name = p.Card.Name, Designation = p.Card.Designation, Avatar = p.Avatar,
        EmpId = p.Card.EmpId, Mobile = p.Card.Mobile, Office = office is null ? null : Offices.Label(office), SameOffice = sameOffice,
        Host = p.Card.Host, OsUser = p.Card.OsUser, Replaced = replaced, DuplicateOf = dupOf,
        Online = IsOnline(p.Uid), Reach = ReachOf(p.Uid), IsGateway = IsOnline(p.Uid) && (FlagsOf(p.Uid) & (int)PeerFlags.Cloud) != 0,
        LastSeen = LastSeenOf(p),
        Ip = ip,
        IsRelay = (FlagsOf(p.Uid) & (int)PeerFlags.Relay) != 0, Blocked = p.Blocked, KeyChanged = p.KeyChanged,
    };

    /// <summary>LAN first; otherwise what the internet sync knows about the person.</summary>
    public PeerReach ReachOf(string uid) =>
        IsOnline(uid) ? PeerReach.Lan
        : IsCloudOnline(uid) ? PeerReach.Internet
        : IsOfficeOnline(uid) ? PeerReach.Office
        : PeerReach.Offline;

    private long LastSeenOf(PeerRow p)
    {
        var t = _rt.TryGetValue(p.Uid, out var rt) && rt.LastSeen > p.LastSeen ? rt.LastSeen : p.LastSeen;
        if (_presence.TryGetValue(p.Uid, out var pr)) t = Math.Max(t, Math.Max(pr.Direct, pr.Lan));
        return Math.Min(t, Ids.NowMs());
    }

    public IReadOnlyList<PeerView> GetPeers()
    {
        var rows = Db.GetPeers();
        BuildEmpIndex(rows);
        return rows.Where(p => p.Uid != MyUid).Select(ToView)
            .OrderByDescending(p => p.Online).ThenByDescending(p => p.Reach != PeerReach.Offline)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // ───────────── one employee ID, several PCs ─────────────

    private sealed record EmpEntry(string Uid, string Name, string? Host, string? Ip, long Since, long LastSeen, bool Active);

    private volatile Dictionary<string, List<EmpEntry>> _empIndex = [];
    private long _empIndexAt;

    /// <summary>Accounts by employee ID (me included). Rebuilt with every full peer list, at most every 30 s otherwise.</summary>
    private void BuildEmpIndex(IReadOnlyList<PeerRow>? rows = null)
    {
        rows ??= Db.GetPeers();
        var idx = new Dictionary<string, List<EmpEntry>>();
        foreach (var p in rows)
        {
            var card = p.Uid == MyUid ? MyCard : p.Card;
            if (card.EmpId is not { } e || p.Blocked && p.Uid != MyUid) continue;
            var me = p.Uid == MyUid;
            var entry = new EmpEntry(p.Uid, card.Name, card.Host, card.Ip, card.Since,
                me ? Ids.NowMs() : LastSeenOf(p), me || ReachOf(p.Uid) != PeerReach.Offline);
            var key = GroupState.NormEmp(e);
            if (!idx.TryGetValue(key, out var list)) idx[key] = list = [];
            list.Add(entry);
        }
        _empIndex = idx;
        _empIndexAt = Ids.NowMs();
    }

    /// <summary>
    /// An account is <b>replaced</b> when it is offline and hasn't been seen since a newer account with the same
    /// employee ID was created (the person moved to a new PC). Two or more accounts that aren't replaced are a
    /// <b>conflict</b>: LanChat can't tell which is genuine, so both are flagged.
    /// </summary>
    private (bool Replaced, string? Others) EmpStatus(string uid, string? empId)
    {
        if (empId is null) return (false, null);
        if (Ids.NowMs() - _empIndexAt > 30_000) BuildEmpIndex();
        if (!_empIndex.TryGetValue(GroupState.NormEmp(empId), out var list) || list.Count < 2) return (false, null);
        static bool IsReplaced(EmpEntry x, List<EmpEntry> all) =>
            !x.Active && all.Any(y => y.Uid != x.Uid && y.Since > x.Since && x.LastSeen < y.Since);
        if (list.FirstOrDefault(x => x.Uid == uid) is not { } self) return (false, null);
        if (IsReplaced(self, list)) return (true, null);
        var others = list.Where(x => x.Uid != uid && !IsReplaced(x, list)).ToList();
        return (false, others.Count == 0 ? null : string.Join(", ", others.Select(o =>
            (o.Uid == MyUid ? "you" : o.Name) + " (" + string.Join(", ", new[] { o.Host, o.Ip }.Where(s => !string.IsNullOrEmpty(s))) + ")")));
    }

    /// <summary>Other accounts still using my employee ID ("Name (PC, IP)"), or null.</summary>
    public string? MyEmployeeIdConflict() => EmpStatus(MyUid, MyCard.EmpId).Others;

    public PeerView? GetPeer(string uid) => Db.GetPeer(uid) is { } p ? ToView(p) : null;

    public string SafetyNumberWith(string uid) =>
        Db.GetCard(uid) is { } c ? Identity.SafetyNumber(Me.SigPub, c.SigPub) : "";

    private string NameOf(string uid, Dictionary<string, string>? cache = null)
    {
        if (uid == MyUid) return "You";
        if (cache is not null && cache.TryGetValue(uid, out var n)) return n;
        n = Db.GetCard(uid)?.Name ?? uid[..8];
        cache?.TryAdd(uid, n);
        return n;
    }

    public IReadOnlyList<ConversationView> GetConversations()
    {
        var names = new Dictionary<string, string>();
        var list = new List<ConversationView>();
        foreach (var c in Db.GetConversations())
        {
            var view = BuildConversationView(c, names);
            if (view.HasMessages || view.Kind == ConvKind.Group || c.Id == ActiveConversation) list.Add(view);
        }
        return list.OrderByDescending(v => v.Pinned).ThenByDescending(v => v.LastTs).ToList();
    }

    public ConversationView? GetConversation(string id) =>
        Db.GetConversation(id) is { } c ? BuildConversationView(c, []) : null;

    private ConversationView BuildConversationView(ConvRow c, Dictionary<string, string> names)
    {
        var last = Db.LastMessage(c.Id);
        string? preview = null;
        MsgStatus? lastStatus = null;
        if (last is not null)
        {
            if (last.Deleted) preview = last.Author == MyUid ? "You deleted this message" : "This message was deleted";
            else if (EventKinds.IsControl(last.Kind)) preview = DescribeControl(last, Decode(last), names);
            else
            {
                var p = Decode(last);
                preview = p?.File is { } f ? (f.IsImage ? "📷 " : "📎 ") + (p.Text ?? f.Name) : p?.Text;
                if (Db.GetEdits(c.Id).TryGetValue(last.Id, out var e) && e.Author == last.Author)
                    preview = DecodeEditText(e.Body) ?? preview;
            }
            if (last.Author == MyUid && EventKinds.IsContent(last.Kind) && !last.Deleted)
                lastStatus = StatusOf(last, Db.GetReceipts(c.Id).ToDictionary(r => r.Member),
                    Db.GetCloudStored(c.Id).GetValueOrDefault(last.Id));
        }

        if (c.Kind == ConvKind.Direct)
        {
            var peerUid = c.Peer ?? OtherOf(c.Id) ?? "";
            var peer = Db.GetPeer(peerUid);
            return new ConversationView
            {
                Id = c.Id, Kind = c.Kind, Title = peer?.Card.Name ?? peerUid[..Math.Min(8, peerUid.Length)],
                Avatar = peer?.Avatar, PeerUid = peerUid, PeerDesignation = peer?.Card.Designation,
                LastTs = last?.Ts ?? c.LastTs, Unread = c.Unread, Muted = c.Muted, Pinned = c.Pinned,
                Online = IsOnline(peerUid), PeerReach = ReachOf(peerUid), PeerLastSeen = peer is null ? 0 : LastSeenOf(peer),
                LastPreview = preview, LastIsMine = last?.Author == MyUid, LastStatus = lastStatus,
                HasMessages = last is not null, Draft = c.Draft, MemberCount = 2,
            };
        }

        var members = Db.GetMembers(c.Id);
        return new ConversationView
        {
            Id = c.Id, Kind = c.Kind, Title = c.Title ?? "Group", Description = c.Description, Avatar = c.Avatar,
            LastTs = last?.Ts ?? c.LastTs, Unread = c.Unread, Muted = c.Muted, Pinned = c.Pinned, Left = c.Left,
            IsAdmin = members.Any(m => m.Uid == MyUid && m.Admin && m.Active),
            MemberCount = members.Count(m => m.Active),
            LastPreview = preview, LastIsMine = last?.Author == MyUid, LastStatus = lastStatus,
            LastAuthorName = last is null || last.Author == MyUid || EventKinds.IsControl(last.Kind) ? null : NameOf(last.Author, names),
            HasMessages = last is not null, Draft = c.Draft,
        };
    }

    /// <param name="inCloud">Recipients for which this message is waiting in their internet-sync inbox.</param>
    private MsgStatus StatusOf(MsgRow m, Dictionary<string, ReceiptState> receipts, HashSet<string>? inCloud)
    {
        var others = m.Rcpt.Where(r => r != MyUid).ToList();
        if (others.Count == 0) return m.Sent ? MsgStatus.Sent : MsgStatus.Pending;
        bool Delivered(string o) => receipts.TryGetValue(o, out var r) && r.Delivered.GetValueOrDefault(MyUid) >= m.Seq;
        var waiting = others.Where(o => !Delivered(o)).ToList();
        if (waiting.Count == 0)
            return others.All(o => receipts.TryGetValue(o, out var r) && r.Read.GetValueOrDefault(MyUid) >= m.Seq)
                ? MsgStatus.Read : MsgStatus.Delivered;
        // Everyone still waiting can fetch it from the cloud: it no longer depends on this PC.
        if (inCloud is not null && waiting.All(inCloud.Contains)) return MsgStatus.Cloud;
        return m.Sent || waiting.Count < others.Count ? MsgStatus.Sent : MsgStatus.Pending;
    }

    public IReadOnlyList<MessageView> GetMessages(string conv, int limit = 400)
    {
        var rows = Db.GetMessages(conv, limit);
        var byId = rows.ToDictionary(r => r.Id);
        var edits = Db.GetEdits(conv);
        var reactions = Db.GetReactions(conv).GroupBy(r => r.Target).ToDictionary(g => g.Key, g => g.ToList());
        var receipts = Db.GetReceipts(conv).ToDictionary(r => r.Member);
        var inCloud = Db.GetCloudStored(conv);
        var names = new Dictionary<string, string>();
        var isAdmin = !IsDirect(conv) && IsGroupAdmin(conv, MyUid);
        var list = new List<MessageView>(rows.Count);

        foreach (var row in rows)
        {
            var p = Decode(row);
            if (EventKinds.IsControl(row.Kind))
            {
                list.Add(new MessageView
                {
                    Id = row.Id, Conv = conv, Author = row.Author, AuthorName = NameOf(row.Author, names), Ts = row.Ts,
                    Kind = row.Kind, IsSystem = true, Text = DescribeControl(row, p, names),
                });
                continue;
            }

            var text = p?.Text;
            var edited = false;
            if (!row.Deleted && edits.TryGetValue(row.Id, out var e) && e.Author == row.Author && DecodeEditText(e.Body) is { } et)
            {
                text = et;
                edited = true;
            }

            FileView? file = null;
            if (!row.Deleted && p?.File is { } f)
            {
                var blob = Db.GetBlob(f.BlobId);
                file = new FileView
                {
                    Name = f.Name, Size = f.Size, Mime = f.Mime, Thumb = f.Thumb, BlobId = f.BlobId, IsImage = f.IsImage,
                    Complete = blob?.Complete == true, Have = blob?.Have ?? 0, Total = blob?.Total ?? f.Chunks, W = f.W, H = f.H,
                };
            }

            string? replyAuthor = null, replyText = null;
            if (!row.Deleted && row.ReplyTo is { } rt)
            {
                var target = byId.GetValueOrDefault(rt) ?? Db.GetMessage(rt);
                if (target is not null)
                {
                    replyAuthor = NameOf(target.Author, names);
                    var tp = Decode(target);
                    replyText = target.Deleted ? "This message was deleted"
                        : tp?.File is { } tf ? (tf.IsImage ? "📷 " : "📎 ") + (tp.Text ?? tf.Name)
                        : edits.TryGetValue(rt, out var te) && DecodeEditText(te.Body) is { } tet ? tet : tp?.Text;
                }
                else replyText = "Original message not available";
            }

            var rv = reactions.TryGetValue(row.Id, out var rs)
                ? rs.GroupBy(x => x.Emoji).Select(g => new ReactionView(g.Key, g.Count(), g.Any(x => x.Author == MyUid),
                    string.Join(", ", g.Select(x => NameOf(x.Author, names))))).ToList()
                : [];

            list.Add(new MessageView
            {
                Id = row.Id, Conv = conv, Author = row.Author, AuthorName = NameOf(row.Author, names), Seq = row.Seq,
                Ts = row.Ts, Kind = row.Kind, Text = row.Deleted ? null : text, IsMine = row.Author == MyUid,
                Status = row.Author == MyUid ? StatusOf(row, receipts, inCloud.GetValueOrDefault(row.Id)) : MsgStatus.Read, Edited = edited,
                Deleted = row.Deleted, File = file, ReplyTo = row.ReplyTo, ReplyAuthorName = replyAuthor, ReplyText = replyText,
                Reactions = rv, CanEdit = CanEdit(row), CanDeleteForEveryone = CanDeleteForEveryone(row) && (row.Author == MyUid || isAdmin),
                Forwarded = p?.Fwd == true,
            });
        }
        return list;
    }

    private string DescribeControl(MsgRow row, EventPayload? p, Dictionary<string, string> names)
    {
        var who = NameOf(row.Author, names);
        string Names(IEnumerable<string>? uids) =>
            string.Join(", ", (uids ?? []).Select(u => u == MyUid ? "you" : p?.Cards?.FirstOrDefault(c => c.Uid == u)?.Name ?? NameOf(u, names)));
        return row.Kind switch
        {
            EventKind.GroupCreate => $"{who} created group \"{p?.Name}\"",
            EventKind.GroupUpdate when p?.AvatarSet == true && p.Name is null => $"{who} changed the group icon",
            EventKind.GroupUpdate => $"{who} updated the group info",
            EventKind.MemberAdd => $"{who} added {Names(p?.Uids)}",
            EventKind.MemberRemove => $"{who} removed {Names(p?.Uids)}",
            EventKind.MemberLeave => $"{who} left",
            EventKind.AdminSet when p?.Admin == true => $"{who} made {Names(p.Uids)} an admin",
            EventKind.AdminSet => $"{who} dismissed {Names(p?.Uids)} as admin",
            _ => "",
        };
    }

    public IReadOnlyList<MemberView> GetMembers(string conv)
    {
        if (IsDirect(conv))
            return RecipientsFor(conv).Select(u => MemberFor(u, false)).ToList();
        return Db.GetMembers(conv).Where(m => m.Active).Select(m => MemberFor(m.Uid, m.Admin))
            .OrderByDescending(m => m.IsMe).ThenByDescending(m => m.Admin).ThenBy(m => m.Name).ToList();
    }

    private MemberView MemberFor(string uid, bool admin)
    {
        var p = Db.GetPeer(uid);
        return new MemberView
        {
            Uid = uid, Name = uid == MyUid ? MyCard.Name : p?.Card.Name ?? uid[..8], Designation = p?.Card.Designation,
            Avatar = p?.Avatar, Admin = admin, Online = IsOnline(uid), Reach = uid == MyUid ? PeerReach.Lan : ReachOf(uid), IsMe = uid == MyUid,
        };
    }

    /// <summary>Per-recipient delivery/read state for one of my messages ("Message info").</summary>
    public IReadOnlyList<ReceiptView> GetMessageInfo(string msgId)
    {
        var row = Db.GetMessage(msgId);
        if (row is null) return [];
        var receipts = Db.GetReceipts(row.Conv).ToDictionary(r => r.Member);
        var outbox = row.Author == MyUid ? Db.GetOutboxFor(row.Id).ToDictionary(o => o.Target) : [];
        return row.Rcpt.Where(r => r != MyUid).Select(uid =>
        {
            var r = receipts.GetValueOrDefault(uid);
            var delivered = r is not null && r.Delivered.GetValueOrDefault(row.Author) >= row.Seq;
            string? note = null;
            if (!delivered && row.Author == MyUid)
            {
                var o = outbox.GetValueOrDefault(uid);
                var reach = ReachOf(uid);
                note = o switch
                {
                    { Cloud: true } => "Saved in the internet sync – they get it as soon as their PC is online, wherever they are",
                    { Relayed: true } => "Handed to a colleague's PC on the LAN – delivered when they meet" +
                                         (CloudConfigured ? " or it reaches the internet" : ""),
                    _ when reach == PeerReach.Lan => "On your LAN now – delivering…",
                    _ when CloudConfigured && reach is PeerReach.Internet or PeerReach.Office =>
                        "Waiting on this PC – goes to the internet sync as soon as this PC or a LAN colleague has internet",
                    _ => "Waiting on this PC – sent when they, a relay or an internet gateway is reachable",
                };
            }
            return new ReceiptView(uid, NameOf(uid), delivered, r is not null && r.Read.GetValueOrDefault(row.Author) >= row.Seq, note);
        }).ToList();
    }

    public int UnreadTotal() => Db.GetConversations().Sum(c => c.Muted ? 0 : c.Unread);
}
