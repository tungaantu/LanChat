using LanChat.Core.Model;
using LanChat.Core.Net;
using LanChat.Core.Util;
using Microsoft.Data.Sqlite;

namespace LanChat.Core.Storage;

public sealed record PeerRow(string Uid, ProfileCard Card, byte[]? Avatar, string? AvatarHash, string? Ip, int Port,
    int Udp, int Flags, long LastSeen, bool Blocked, bool KeyChanged);

public sealed record ConvRow(string Id, ConvKind Kind, string? Title, string? Description, byte[]? Avatar, string? Peer,
    long CreatedAt, long LastTs, int Unread, bool Muted, bool Pinned, bool Left, string? Draft);

public sealed record MemberRow(string Conv, string Uid, bool Admin, bool Active, long RemovedTs);

public sealed record MsgRow(string Id, string Conv, string Author, long Seq, long Ts, EventKind Kind, byte[]? Body,
    string? ReplyTo, string? BlobId, bool Hidden, bool Deleted, bool Sent, string[] Rcpt);

public sealed record BlobRow(string Id, int Total, int Have, long Size, bool Complete, bool Opaque, string? MsgId, bool Wanted);

public sealed record RelayRow(string Id, string Target, byte[] Data, string[] Blobs, long Expires, long Size,
    string? Kind = null, string? Src = null, bool Cloud = false);

public sealed record OutboxRow(string EventId, string Target, bool Relayed, bool Cloud = false);

/// <summary>An event this node should copy into a recipient's internet-sync inbox.</summary>
public sealed record CloudQueueRow(string EventId, string Target, long Created);

/// <summary>A receipt (conv, member) to copy into <paramref name="Target"/>'s internet-sync inbox.</summary>
public sealed record ReceiptQueueRow(string Conv, string Member, string Target);

/// <summary>
/// SQLite persistence. One connection guarded by <see cref="Gate"/> (re-entrant monitor),
/// WAL journaling, idempotent writes.
/// </summary>
public sealed class Store : IDisposable
{
    public readonly object Gate = new();
    private readonly SqliteConnection _c;
    private SqliteTransaction? _tx;
    private const int SchemaVersion = 1;

    public Store(string path)
    {
        _c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString());
        _c.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA synchronous=NORMAL;");
        Exec("PRAGMA busy_timeout=5000;");
        Migrate();
    }

    private void Migrate()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v TEXT);
            CREATE TABLE IF NOT EXISTS peers(uid TEXT PRIMARY KEY, card TEXT NOT NULL, name TEXT, ver INTEGER,
                avatar BLOB, avatar_hash TEXT, ip TEXT, port INTEGER DEFAULT 0, udp INTEGER DEFAULT 0, flags INTEGER DEFAULT 0,
                last_seen INTEGER DEFAULT 0, blocked INTEGER DEFAULT 0, key_changed INTEGER DEFAULT 0, first_seen INTEGER);
            CREATE TABLE IF NOT EXISTS conversations(id TEXT PRIMARY KEY, kind INTEGER, title TEXT, description TEXT,
                avatar BLOB, peer TEXT, created_at INTEGER, last_ts INTEGER DEFAULT 0, unread INTEGER DEFAULT 0,
                muted INTEGER DEFAULT 0, pinned INTEGER DEFAULT 0, left_group INTEGER DEFAULT 0, draft TEXT);
            CREATE TABLE IF NOT EXISTS members(conv TEXT, uid TEXT, admin INTEGER DEFAULT 0, active INTEGER DEFAULT 1,
                removed_ts INTEGER DEFAULT 0, PRIMARY KEY(conv, uid));
            CREATE INDEX IF NOT EXISTS ix_members_uid ON members(uid);
            CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY, conv TEXT NOT NULL, author TEXT NOT NULL,
                seq INTEGER NOT NULL, ts INTEGER, kind INTEGER, rcpt TEXT, body_hash BLOB, body BLOB, sig BLOB,
                state INTEGER DEFAULT 0, received INTEGER, UNIQUE(conv, author, seq));
            CREATE TABLE IF NOT EXISTS vv(conv TEXT, author TEXT, seq INTEGER, PRIMARY KEY(conv, author));
            CREATE TABLE IF NOT EXISTS messages(id TEXT PRIMARY KEY, conv TEXT, author TEXT, seq INTEGER, ts INTEGER,
                kind INTEGER, body BLOB, reply_to TEXT, blob_id TEXT, hidden INTEGER DEFAULT 0, deleted INTEGER DEFAULT 0,
                sent INTEGER DEFAULT 0, rcpt TEXT);
            CREATE INDEX IF NOT EXISTS ix_messages_conv ON messages(conv, ts);
            CREATE TABLE IF NOT EXISTS edits(target TEXT PRIMARY KEY, author TEXT, body BLOB, ts INTEGER);
            CREATE TABLE IF NOT EXISTS reactions(target TEXT, author TEXT, emoji TEXT, ts INTEGER, PRIMARY KEY(target, author));
            CREATE TABLE IF NOT EXISTS deletions(target TEXT PRIMARY KEY, by TEXT, ts INTEGER);
            CREATE TABLE IF NOT EXISTS receipts(conv TEXT, member TEXT, data TEXT, ts INTEGER, PRIMARY KEY(conv, member));
            CREATE TABLE IF NOT EXISTS outbox(event_id TEXT, target TEXT, relayed INTEGER DEFAULT 0, created INTEGER,
                PRIMARY KEY(event_id, target));
            CREATE TABLE IF NOT EXISTS relay_items(id TEXT PRIMARY KEY, target TEXT, data BLOB, blobs TEXT, size INTEGER,
                expires INTEGER, created INTEGER);
            CREATE INDEX IF NOT EXISTS ix_relay_target ON relay_items(target);
            CREATE TABLE IF NOT EXISTS blobs(id TEXT PRIMARY KEY, total INTEGER DEFAULT 0, have INTEGER DEFAULT 0,
                size INTEGER DEFAULT 0, complete INTEGER DEFAULT 0, opaque INTEGER DEFAULT 0, msg_id TEXT,
                wanted INTEGER DEFAULT 0, created INTEGER);
            CREATE TABLE IF NOT EXISTS cloud_q(event_id TEXT, target TEXT, created INTEGER, PRIMARY KEY(event_id, target));
            CREATE TABLE IF NOT EXISTS cloud_rq(conv TEXT, member TEXT, target TEXT, created INTEGER,
                PRIMARY KEY(conv, member, target));
            CREATE TABLE IF NOT EXISTS cloud_blobs(id TEXT PRIMARY KEY, state INTEGER DEFAULT 0, ts INTEGER);
            CREATE TABLE IF NOT EXISTS cloud_rsent(conv TEXT, member TEXT, target TEXT, id TEXT, PRIMARY KEY(conv, member, target));
            """);
        AddColumn("outbox", "cloud", "INTEGER DEFAULT 0");
        AddColumn("relay_items", "cloud", "INTEGER DEFAULT 0");
        AddColumn("relay_items", "src", "TEXT");
        AddColumn("relay_items", "kind", "TEXT");
        AddColumn("relay_items", "rkey", "TEXT");
        if (GetMeta("schema") is null) SetMeta("schema", SchemaVersion.ToString());
    }

    private void AddColumn(string table, string column, string def)
    {
        var cols = Query($"PRAGMA table_info({table})", r => r.GetString(1));
        if (!cols.Contains(column)) Exec($"ALTER TABLE {table} ADD COLUMN {column} {def}");
    }

    // ───────────────────────── low level ─────────────────────────

    private SqliteCommand Cmd(string sql, object?[] args)
    {
        var cmd = _c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _tx;
        for (var i = 0; i < args.Length; i++)
        {
            var v = args[i] switch
            {
                null => DBNull.Value,
                bool b => b ? 1 : 0,
                Enum e => Convert.ToInt32(e),
                var o => o,
            };
            cmd.Parameters.AddWithValue("@p" + i, v);
        }
        return cmd;
    }

    public int Exec(string sql, params object?[] args)
    {
        lock (Gate)
        {
            using var cmd = Cmd(sql, args);
            return cmd.ExecuteNonQuery();
        }
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        lock (Gate)
        {
            using var cmd = Cmd(sql, args);
            using var r = cmd.ExecuteReader();
            var list = new List<T>();
            while (r.Read()) list.Add(map(r));
            return list;
        }
    }

    public T? Scalar<T>(string sql, params object?[] args)
    {
        lock (Gate)
        {
            using var cmd = Cmd(sql, args);
            var v = cmd.ExecuteScalar();
            if (v is null or DBNull) return default;
            return (T)Convert.ChangeType(v, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
        }
    }

    public void InTx(Action work)
    {
        lock (Gate)
        {
            if (_tx is not null) { work(); return; }
            _tx = _c.BeginTransaction();
            try
            {
                work();
                _tx.Commit();
            }
            catch
            {
                _tx.Rollback();
                throw;
            }
            finally
            {
                _tx.Dispose();
                _tx = null;
            }
        }
    }

    private static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static long L(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
    private static byte[]? B(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : (byte[])r.GetValue(i);
    private static string[] Split(string? s) => string.IsNullOrEmpty(s) ? [] : s.Split(',');

    // ───────────────────────── meta ─────────────────────────

    public string? GetMeta(string key) => Scalar<string>("SELECT v FROM meta WHERE k=@p0", key);

    public void SetMeta(string key, string? value) =>
        Exec("INSERT INTO meta(k,v) VALUES(@p0,@p1) ON CONFLICT(k) DO UPDATE SET v=excluded.v", key, value);

    // ───────────────────────── peers ─────────────────────────

    private const string PeerCols = "uid,card,avatar,avatar_hash,ip,port,udp,flags,last_seen,blocked,key_changed";

    private static PeerRow MapPeer(SqliteDataReader r) => new(
        r.GetString(0), Json.Parse<ProfileCard>(r.GetString(1)) ?? new ProfileCard(), B(r, 2), S(r, 3), S(r, 4),
        (int)L(r, 5), (int)L(r, 6), (int)L(r, 7), L(r, 8), L(r, 9) != 0, L(r, 10) != 0);

    public PeerRow? GetPeer(string uid) =>
        Query($"SELECT {PeerCols} FROM peers WHERE uid=@p0", MapPeer, uid).FirstOrDefault();

    public List<PeerRow> GetPeers() => Query($"SELECT {PeerCols} FROM peers", MapPeer);

    public ProfileCard? GetCard(string uid) =>
        Json.Parse<ProfileCard>(Scalar<string>("SELECT card FROM peers WHERE uid=@p0", uid));

    /// <summary>Stores a verified card if new or newer. Returns true when something changed.</summary>
    public bool UpsertCard(ProfileCard card)
    {
        lock (Gate)
        {
            var existing = GetCard(card.Uid);
            if (existing is not null && (existing.Ver > card.Ver || (existing.Ver == card.Ver && existing.Ts >= card.Ts)))
                return false;
            var keyChanged = existing is not null && !existing.DhPub.AsSpan().SequenceEqual(card.DhPub);
            Exec("""
                INSERT INTO peers(uid,card,name,ver,first_seen) VALUES(@p0,@p1,@p2,@p3,@p4)
                ON CONFLICT(uid) DO UPDATE SET card=excluded.card, name=excluded.name, ver=excluded.ver,
                    key_changed=CASE WHEN @p5 THEN 1 ELSE key_changed END
                """, card.Uid, Json.Str(card), card.Name, card.Ver, Ids.NowMs(), keyChanged);
            return true;
        }
    }

    public void SetPeerEndpoint(string uid, string ip, int port, int udp, int flags, long lastSeen) =>
        Exec("UPDATE peers SET ip=@p1, port=@p2, udp=@p3, flags=@p4, last_seen=@p5 WHERE uid=@p0",
            uid, ip, port, udp, flags, lastSeen);

    public void SetLastSeen(string uid, long ts) => Exec("UPDATE peers SET last_seen=@p1 WHERE uid=@p0", uid, ts);

    public void SetAvatar(string uid, byte[]? avatar, string? hash) =>
        Exec("UPDATE peers SET avatar=@p1, avatar_hash=@p2 WHERE uid=@p0", uid, avatar, hash);

    public void SetBlocked(string uid, bool blocked) => Exec("UPDATE peers SET blocked=@p1 WHERE uid=@p0", uid, blocked);

    public bool IsBlocked(string uid) => Scalar<long>("SELECT blocked FROM peers WHERE uid=@p0", uid) != 0;

    // ───────────────────────── conversations ─────────────────────────

    private const string ConvCols = "id,kind,title,description,avatar,peer,created_at,last_ts,unread,muted,pinned,left_group,draft";

    private static ConvRow MapConv(SqliteDataReader r) => new(
        r.GetString(0), (ConvKind)L(r, 1), S(r, 2), S(r, 3), B(r, 4), S(r, 5), L(r, 6), L(r, 7), (int)L(r, 8),
        L(r, 9) != 0, L(r, 10) != 0, L(r, 11) != 0, S(r, 12));

    public ConvRow? GetConversation(string id) =>
        Query($"SELECT {ConvCols} FROM conversations WHERE id=@p0", MapConv, id).FirstOrDefault();

    public List<ConvRow> GetConversations() =>
        Query($"SELECT {ConvCols} FROM conversations ORDER BY pinned DESC, last_ts DESC", MapConv);

    public void EnsureConversation(string id, ConvKind kind, string? peer, long createdAt) =>
        Exec("INSERT OR IGNORE INTO conversations(id,kind,peer,created_at,last_ts) VALUES(@p0,@p1,@p2,@p3,@p3)",
            id, kind, peer, createdAt);

    public void UpdateConvMeta(string id, string? title, string? description, byte[]? avatar) =>
        Exec("UPDATE conversations SET title=@p1, description=@p2, avatar=@p3 WHERE id=@p0", id, title, description, avatar);

    public void BumpConv(string id, long ts, int unreadDelta) =>
        Exec("UPDATE conversations SET last_ts=MAX(last_ts,@p1), unread=unread+@p2 WHERE id=@p0", id, ts, unreadDelta);

    public void ClearUnread(string id) => Exec("UPDATE conversations SET unread=0 WHERE id=@p0", id);
    public void SetLeft(string id, bool left) => Exec("UPDATE conversations SET left_group=@p1 WHERE id=@p0", id, left);
    public void SetMuted(string id, bool v) => Exec("UPDATE conversations SET muted=@p1 WHERE id=@p0", id, v);
    public void SetPinned(string id, bool v) => Exec("UPDATE conversations SET pinned=@p1 WHERE id=@p0", id, v);
    public void SetDraft(string id, string? v) => Exec("UPDATE conversations SET draft=@p1 WHERE id=@p0", id, v);

    // ───────────────────────── members ─────────────────────────

    private static MemberRow MapMember(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), L(r, 2) != 0, L(r, 3) != 0, L(r, 4));

    public List<MemberRow> GetMembers(string conv) =>
        Query("SELECT conv,uid,admin,active,removed_ts FROM members WHERE conv=@p0", MapMember, conv);

    public void ReplaceMembers(string conv, IEnumerable<MemberRow> rows)
    {
        InTx(() =>
        {
            Exec("DELETE FROM members WHERE conv=@p0", conv);
            foreach (var m in rows)
                Exec("INSERT INTO members(conv,uid,admin,active,removed_ts) VALUES(@p0,@p1,@p2,@p3,@p4)",
                    conv, m.Uid, m.Admin, m.Active, m.RemovedTs);
        });
    }

    /// <summary>Group conversations where both users are (or were) members.</summary>
    public List<string> SharedGroupConvs(string me, string peer) =>
        Query("SELECT a.conv FROM members a JOIN members b ON a.conv=b.conv WHERE a.uid=@p0 AND b.uid=@p1",
            r => r.GetString(0), me, peer);

    // ───────────────────────── events (replicated log) ─────────────────────────

    private const string EvCols = "id,conv,author,seq,ts,kind,rcpt,body_hash,body,sig,state";

    private static (ChatEvent Ev, EventState State) MapEvent(SqliteDataReader r) => (new ChatEvent
    {
        Id = r.GetString(0), Conv = r.GetString(1), Author = r.GetString(2), Seq = r.GetInt64(3), Ts = L(r, 4),
        Kind = (EventKind)L(r, 5), Rcpt = Split(S(r, 6)), BodyHash = B(r, 7) ?? [], Body = B(r, 8), Sig = B(r, 9) ?? [],
    }, (EventState)L(r, 10));

    public (string Id, EventState State)? GetEventSlot(string conv, string author, long seq) =>
        Query("SELECT id,state FROM events WHERE conv=@p0 AND author=@p1 AND seq=@p2",
            r => (r.GetString(0), (EventState)r.GetInt64(1)), conv, author, seq) is [var x, ..] ? x : null;

    public (ChatEvent Ev, EventState State)? GetEvent(string id) =>
        Query($"SELECT {EvCols} FROM events WHERE id=@p0", MapEvent, id) is [var x, ..] ? x : null;

    public bool InsertEvent(ChatEvent ev, EventState state) =>
        Exec($"""
            INSERT OR IGNORE INTO events({EvCols},received) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11)
            """, ev.Id, ev.Conv, ev.Author, ev.Seq, ev.Ts, ev.Kind, string.Join(",", ev.Rcpt), ev.BodyHash,
            state is EventState.Full ? ev.Body : null, ev.Sig, state, Ids.NowMs()) > 0;

    public void FillEventBody(string id, byte[] body) =>
        Exec("UPDATE events SET body=@p1, state=0 WHERE id=@p0 AND state=2", id, body);

    public void SetEventState(string id, EventState state) =>
        Exec("UPDATE events SET state=@p1, body=CASE WHEN @p1=0 THEN body ELSE NULL END WHERE id=@p0", id, state);

    public long MaxSeq(string conv, string author) =>
        Scalar<long>("SELECT IFNULL(MAX(seq),0) FROM events WHERE conv=@p0 AND author=@p1", conv, author);

    public long MaxEventTs() => Scalar<long>("SELECT IFNULL(MAX(ts),0) FROM events");

    public Dictionary<string, long> GetVV(string conv) =>
        Query("SELECT author,seq FROM vv WHERE conv=@p0", r => (r.GetString(0), r.GetInt64(1)), conv)
            .ToDictionary(x => x.Item1, x => x.Item2);

    /// <summary>Advances the contiguous version-vector entry for (conv, author).</summary>
    public void RecomputeVV(string conv, string author)
    {
        lock (Gate)
        {
            var cur = Scalar<long>("SELECT IFNULL(seq,0) FROM vv WHERE conv=@p0 AND author=@p1", conv, author);
            var seqs = Query("SELECT seq FROM events WHERE conv=@p0 AND author=@p1 AND seq>@p2 AND state<>2 ORDER BY seq",
                r => r.GetInt64(0), conv, author, cur);
            var next = cur;
            foreach (var s in seqs)
            {
                if (s == next + 1) next = s;
                else if (s > next + 1) break;
            }
            if (next != cur || cur == 0)
                Exec("INSERT INTO vv(conv,author,seq) VALUES(@p0,@p1,@p2) ON CONFLICT(conv,author) DO UPDATE SET seq=excluded.seq",
                    conv, author, next);
        }
    }

    public List<(ChatEvent Ev, EventState State)> GetEventsAfter(string conv, string author, long afterSeq, int limit = 5000) =>
        Query($"SELECT {EvCols} FROM events WHERE conv=@p0 AND author=@p1 AND seq>@p2 ORDER BY seq LIMIT @p3",
            MapEvent, conv, author, afterSeq, limit);

    public List<string> AuthorsIn(string conv) =>
        Query("SELECT DISTINCT author FROM events WHERE conv=@p0", r => r.GetString(0), conv);

    // ───────────────────────── messages (materialised view) ─────────────────────────

    private const string MsgCols = "id,conv,author,seq,ts,kind,body,reply_to,blob_id,hidden,deleted,sent,rcpt";

    private static MsgRow MapMsg(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), L(r, 3), L(r, 4), (EventKind)L(r, 5), B(r, 6), S(r, 7), S(r, 8),
        L(r, 9) != 0, L(r, 10) != 0, L(r, 11) != 0, Split(S(r, 12)));

    public bool InsertMessage(MsgRow m) => Exec($"""
        INSERT OR IGNORE INTO messages({MsgCols}) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,@p12)
        """, m.Id, m.Conv, m.Author, m.Seq, m.Ts, m.Kind, m.Body, m.ReplyTo, m.BlobId, m.Hidden, m.Deleted, m.Sent,
        string.Join(",", m.Rcpt)) > 0;

    public MsgRow? GetMessage(string id) =>
        Query($"SELECT {MsgCols} FROM messages WHERE id=@p0", MapMsg, id).FirstOrDefault();

    public List<MsgRow> GetMessages(string conv, int limit) =>
        Query($"""
            SELECT * FROM (SELECT {MsgCols} FROM messages WHERE conv=@p0 AND hidden=0 ORDER BY ts DESC, author, seq LIMIT @p1)
            ORDER BY ts, author, seq
            """, MapMsg, conv, limit);

    public List<MsgRow> GetControlMessages(string conv) =>
        Query($"SELECT {MsgCols} FROM messages WHERE conv=@p0 AND kind>=10 ORDER BY ts, author, seq", MapMsg, conv);

    public MsgRow? LastMessage(string conv) =>
        Query($"SELECT {MsgCols} FROM messages WHERE conv=@p0 AND hidden=0 ORDER BY ts DESC LIMIT 1", MapMsg, conv)
            .FirstOrDefault();

    public void MarkMessageDeleted(string id) =>
        Exec("UPDATE messages SET deleted=1, body=NULL WHERE id=@p0", id);

    public void HideMessage(string id) => Exec("UPDATE messages SET hidden=1 WHERE id=@p0", id);
    public void HideConversation(string conv) => Exec("UPDATE messages SET hidden=1 WHERE conv=@p0", conv);
    public void MarkSent(string id) => Exec("UPDATE messages SET sent=1 WHERE id=@p0 AND sent=0", id);

    // ───────────────────────── edits / reactions / deletions ─────────────────────────

    public void UpsertEdit(string target, string author, byte[] body, long ts) => Exec("""
        INSERT INTO edits(target,author,body,ts) VALUES(@p0,@p1,@p2,@p3)
        ON CONFLICT(target) DO UPDATE SET author=excluded.author, body=excluded.body, ts=excluded.ts WHERE excluded.ts>edits.ts
        """, target, author, body, ts);

    public Dictionary<string, (string Author, byte[]? Body)> GetEdits(string conv) =>
        Query("SELECT e.target,e.author,e.body FROM edits e JOIN messages m ON m.id=e.target WHERE m.conv=@p0",
            r => (r.GetString(0), r.GetString(1), B(r, 2)), conv).ToDictionary(x => x.Item1, x => (x.Item2, x.Item3));

    public void UpsertReaction(string target, string author, string emoji, long ts) => Exec("""
        INSERT INTO reactions(target,author,emoji,ts) VALUES(@p0,@p1,@p2,@p3)
        ON CONFLICT(target,author) DO UPDATE SET emoji=excluded.emoji, ts=excluded.ts WHERE excluded.ts>reactions.ts
        """, target, author, emoji, ts);

    public List<(string Target, string Author, string Emoji)> GetReactions(string conv) =>
        Query("SELECT r.target,r.author,r.emoji FROM reactions r JOIN messages m ON m.id=r.target WHERE m.conv=@p0 AND r.emoji<>''",
            r => (r.GetString(0), r.GetString(1), r.GetString(2)), conv);

    public void AddDeletion(string target, string by, long ts) =>
        Exec("INSERT OR IGNORE INTO deletions(target,by,ts) VALUES(@p0,@p1,@p2)", target, by, ts);

    public string? GetDeletionBy(string target) => Scalar<string>("SELECT by FROM deletions WHERE target=@p0", target);

    // ───────────────────────── receipts ─────────────────────────

    public ReceiptState? GetReceipt(string conv, string member) =>
        Json.Parse<ReceiptState>(Scalar<string>("SELECT data FROM receipts WHERE conv=@p0 AND member=@p1", conv, member));

    public List<ReceiptState> GetReceipts(string conv) =>
        Query("SELECT data FROM receipts WHERE conv=@p0", r => Json.Parse<ReceiptState>(r.GetString(0))!, conv)
            .Where(x => x is not null).ToList();

    public Dictionary<string, long> GetReceiptTimes(string conv) =>
        Query("SELECT member,ts FROM receipts WHERE conv=@p0", r => (r.GetString(0), r.GetInt64(1)), conv)
            .ToDictionary(x => x.Item1, x => x.Item2);

    public bool SaveReceipt(ReceiptState s) => Exec("""
        INSERT INTO receipts(conv,member,data,ts) VALUES(@p0,@p1,@p2,@p3)
        ON CONFLICT(conv,member) DO UPDATE SET data=excluded.data, ts=excluded.ts WHERE excluded.ts>receipts.ts
        """, s.Conv, s.Member, Json.Str(s), s.Ts) > 0;

    // ───────────────────────── outbox ─────────────────────────

    public void AddOutbox(string eventId, IEnumerable<string> targets)
    {
        InTx(() =>
        {
            foreach (var t in targets)
                Exec("INSERT OR IGNORE INTO outbox(event_id,target,created) VALUES(@p0,@p1,@p2)", eventId, t, Ids.NowMs());
        });
    }

    public List<OutboxRow> GetOutbox(int limit = 500) =>
        Query("SELECT event_id,target,relayed,cloud FROM outbox ORDER BY created LIMIT @p0",
            r => new OutboxRow(r.GetString(0), r.GetString(1), L(r, 2) != 0, L(r, 3) != 0), limit);

    public List<OutboxRow> GetOutboxFor(string eventId) =>
        Query("SELECT event_id,target,relayed,cloud FROM outbox WHERE event_id=@p0",
            r => new OutboxRow(r.GetString(0), r.GetString(1), L(r, 2) != 0, L(r, 3) != 0), eventId);

    /// <summary>Own outbox entries not yet copied to the internet sync.</summary>
    public List<OutboxRow> GetOutboxForCloud(int limit = 200) =>
        Query("SELECT event_id,target,relayed,cloud FROM outbox WHERE cloud=0 ORDER BY created LIMIT @p0",
            r => new OutboxRow(r.GetString(0), r.GetString(1), L(r, 2) != 0, false), limit);

    public bool MarkOutboxCloud(string eventId, string target) =>
        Exec("UPDATE outbox SET cloud=1 WHERE event_id=@p0 AND target=@p1 AND cloud=0", eventId, target) > 0;

    /// <summary>event id → recipients for which the event is waiting in the internet sync.</summary>
    public Dictionary<string, HashSet<string>> GetCloudStored(string conv) =>
        Query("""
            SELECT o.event_id, o.target FROM outbox o JOIN events e ON e.id=o.event_id
            WHERE e.conv=@p0 AND o.cloud=1
            """, r => (r.GetString(0), r.GetString(1)), conv)
            .GroupBy(x => x.Item1).ToDictionary(g => g.Key, g => g.Select(x => x.Item2).ToHashSet());

    public void MarkRelayed(string eventId, string target) =>
        Exec("UPDATE outbox SET relayed=1 WHERE event_id=@p0 AND target=@p1", eventId, target);

    /// <summary>Drops outbox entries the member has confirmed; returns the ids of those that had been copied to the cloud.</summary>
    public List<string> ClearDelivered(string conv, string member, string author, long seq)
    {
        lock (Gate)
        {
            var cloud = Query("""
                SELECT event_id FROM outbox WHERE target=@p1 AND cloud=1 AND event_id IN
                    (SELECT id FROM events WHERE conv=@p0 AND author=@p2 AND seq<=@p3)
                """, r => r.GetString(0), conv, member, author, seq);
            Exec("""
                DELETE FROM outbox WHERE target=@p1 AND event_id IN
                    (SELECT id FROM events WHERE conv=@p0 AND author=@p2 AND seq<=@p3)
                """, conv, member, author, seq);
            return cloud;
        }
    }

    public void ExpireOutbox(long olderThan) => Exec("DELETE FROM outbox WHERE created<@p0", olderThan);

    // ───────────────────────── relay mailbox ─────────────────────────

    /// <param name="rkey">Receipts only ("conv:member"): a newer receipt replaces the older ones for the same target;
    /// returns through <paramref name="replaced"/> the ids of replaced items that had been copied to the cloud.</param>
    public bool AddRelayItem(RelayItem item, long expires, string? src = null, bool cloud = false, string? rkey = null,
        List<string>? replaced = null)
    {
        lock (Gate)
        {
            if (rkey is not null)
            {
                replaced?.AddRange(Query("SELECT id FROM relay_items WHERE target=@p0 AND rkey=@p1 AND cloud=1 AND id<>@p2",
                    r => r.GetString(0), item.Target, rkey, item.Id));
                Exec("DELETE FROM relay_items WHERE target=@p0 AND rkey=@p1 AND id<>@p2", item.Target, rkey, item.Id);
            }
            return Exec("""
                INSERT OR IGNORE INTO relay_items(id,target,data,blobs,size,expires,created,kind,src,cloud,rkey)
                VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10)
                """, item.Id, item.Target, item.Data, string.Join(",", item.Blobs ?? []), item.Data.Length, expires, Ids.NowMs(),
                item.K, src, cloud, rkey) > 0;
        }
    }

    public bool HasRelayItem(string id, string target) =>
        Scalar<long>("SELECT COUNT(*) FROM relay_items WHERE id=@p0 AND target=@p1", id, target) > 0;

    private const string RelayCols = "id,target,data,blobs,expires,size,kind,src,cloud";

    private static RelayRow MapRelay(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), B(r, 2) ?? [],
        Split(S(r, 3)), L(r, 4), L(r, 5), S(r, 6), S(r, 7), L(r, 8) != 0);

    public List<RelayRow> GetRelayItems(string target) =>
        Query($"SELECT {RelayCols} FROM relay_items WHERE target=@p0 ORDER BY created", MapRelay, target);

    public List<RelayRow> GetRelayItemsByIds(string target, IEnumerable<string> ids)
    {
        var list = new List<RelayRow>();
        foreach (var id in ids)
            list.AddRange(Query($"SELECT {RelayCols} FROM relay_items WHERE id=@p0 AND target=@p1", MapRelay, id, target));
        return list;
    }

    /// <summary>Mailbox items held for others that have not been copied to the internet sync yet.</summary>
    public List<RelayRow> GetRelayItemsForCloud(int limit = 200) =>
        Query($"SELECT {RelayCols} FROM relay_items WHERE cloud=0 ORDER BY created LIMIT @p0", MapRelay, limit);

    public void MarkRelayCloud(string id, string target) =>
        Exec("UPDATE relay_items SET cloud=1 WHERE id=@p0 AND target=@p1", id, target);

    public List<string> RelayTargets() => Query("SELECT DISTINCT target FROM relay_items", r => r.GetString(0));

    public long RelayBytes() => Scalar<long>("SELECT IFNULL(SUM(size),0) FROM relay_items");

    public void DeleteRelayItems(string target, IEnumerable<string> ids)
    {
        InTx(() =>
        {
            foreach (var id in ids) Exec("DELETE FROM relay_items WHERE id=@p0 AND target=@p1", id, target);
        });
    }

    public List<string> ExpireRelayItems(long now)
    {
        lock (Gate)
        {
            var blobs = Query("SELECT blobs FROM relay_items WHERE expires<@p0", r => S(r, 0), now)
                .SelectMany(Split).ToList();
            Exec("DELETE FROM relay_items WHERE expires<@p0", now);
            return blobs;
        }
    }

    public bool RelayReferencesBlob(string blobId) =>
        Scalar<long>("SELECT COUNT(*) FROM relay_items WHERE ','||blobs||',' LIKE @p0", "%," + blobId + ",%") > 0;

    // ───────────────────────── blobs ─────────────────────────

    private static BlobRow MapBlob(SqliteDataReader r) => new(r.GetString(0), (int)L(r, 1), (int)L(r, 2), L(r, 3),
        L(r, 4) != 0, L(r, 5) != 0, S(r, 6), L(r, 7) != 0);

    public BlobRow? GetBlob(string id) =>
        Query("SELECT id,total,have,size,complete,opaque,msg_id,wanted FROM blobs WHERE id=@p0", MapBlob, id).FirstOrDefault();

    public void UpsertBlob(string id, int total, long size, bool complete, bool opaque, string? msgId, bool wanted) => Exec("""
        INSERT INTO blobs(id,total,size,complete,have,opaque,msg_id,wanted,created) VALUES(@p0,@p1,@p2,@p3,CASE WHEN @p3 THEN @p1 ELSE 0 END,@p4,@p5,@p6,@p7)
        ON CONFLICT(id) DO UPDATE SET wanted=MAX(wanted,excluded.wanted), msg_id=IFNULL(blobs.msg_id,excluded.msg_id)
        """, id, total, size, complete, opaque, msgId, wanted, Ids.NowMs());

    public void SetBlobProgress(string id, int total, int have, bool complete) =>
        Exec("UPDATE blobs SET total=@p1, have=@p2, complete=@p3 WHERE id=@p0", id, total, have, complete);

    public void SetBlobWanted(string id) => Exec("UPDATE blobs SET wanted=1 WHERE id=@p0", id);

    public List<BlobRow> GetWantedIncomplete() =>
        Query("SELECT id,total,have,size,complete,opaque,msg_id,wanted FROM blobs WHERE wanted=1 AND complete=0", MapBlob);

    public void DeleteBlob(string id) => Exec("DELETE FROM blobs WHERE id=@p0", id);

    public List<string> GetStaleOpaqueBlobs(long olderThan) =>
        Query("SELECT id FROM blobs WHERE opaque=1 AND created<@p0", r => r.GetString(0), olderThan);

    // ───────────────────────── internet sync queues ─────────────────────────

    public void EnqueueCloud(string eventId, IEnumerable<string> targets)
    {
        InTx(() =>
        {
            foreach (var t in targets)
                Exec("INSERT OR IGNORE INTO cloud_q(event_id,target,created) VALUES(@p0,@p1,@p2)", eventId, t, Ids.NowMs());
        });
    }

    public List<CloudQueueRow> GetCloudQueue(int limit = 300) =>
        Query("SELECT event_id,target,created FROM cloud_q ORDER BY created LIMIT @p0",
            r => new CloudQueueRow(r.GetString(0), r.GetString(1), L(r, 2)), limit);

    public void DeleteCloudQueue(string eventId, string target) =>
        Exec("DELETE FROM cloud_q WHERE event_id=@p0 AND target=@p1", eventId, target);

    public int CloudQueueCount() =>
        (int)Scalar<long>("SELECT (SELECT COUNT(*) FROM cloud_q) + (SELECT COUNT(*) FROM cloud_rq) + (SELECT COUNT(*) FROM outbox WHERE cloud=0)");

    public void EnqueueReceiptUpload(string conv, string member, IEnumerable<string> targets)
    {
        InTx(() =>
        {
            foreach (var t in targets)
                Exec("INSERT OR REPLACE INTO cloud_rq(conv,member,target,created) VALUES(@p0,@p1,@p2,@p3)", conv, member, t, Ids.NowMs());
        });
    }

    public List<ReceiptQueueRow> GetReceiptQueue(int limit = 300) =>
        Query("SELECT conv,member,target FROM cloud_rq ORDER BY created LIMIT @p0",
            r => new ReceiptQueueRow(r.GetString(0), r.GetString(1), r.GetString(2)), limit);

    public void DeleteReceiptQueue(string conv, string member, string target) =>
        Exec("DELETE FROM cloud_rq WHERE conv=@p0 AND member=@p1 AND target=@p2", conv, member, target);

    public void ExpireCloudQueues(long olderThan)
    {
        Exec("DELETE FROM cloud_q WHERE created<@p0", olderThan);
        Exec("DELETE FROM cloud_rq WHERE created<@p0", olderThan);
    }

    /// <summary>Id of the receipt item last uploaded for (conv, member) to <paramref name="target"/>'s inbox.</summary>
    public string? GetReceiptSent(string conv, string member, string target) =>
        Scalar<string>("SELECT id FROM cloud_rsent WHERE conv=@p0 AND member=@p1 AND target=@p2", conv, member, target);

    public void SetReceiptSent(string conv, string member, string target, string id) =>
        Exec("INSERT OR REPLACE INTO cloud_rsent(conv,member,target,id) VALUES(@p0,@p1,@p2,@p3)", conv, member, target, id);

    /// <summary>0 = unknown, 1 = uploaded (complete in the cloud).</summary>
    public int CloudBlobState(string id) => (int)Scalar<long>("SELECT state FROM cloud_blobs WHERE id=@p0", id);

    public void SetCloudBlobState(string id, int state) =>
        Exec("INSERT INTO cloud_blobs(id,state,ts) VALUES(@p0,@p1,@p2) ON CONFLICT(id) DO UPDATE SET state=excluded.state, ts=excluded.ts",
            id, state, Ids.NowMs());

    public void Dispose()
    {
        lock (Gate)
        {
            _tx?.Dispose();
            _c.Dispose();
        }
    }
}
