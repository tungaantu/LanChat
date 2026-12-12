using System.Text;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Net;
using LanChat.Core.Storage;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

public sealed partial class ChatNode
{
    public const int MaxTextLength = 65_000;

    public static string DirectConvId(string a, string b) =>
        string.CompareOrdinal(a, b) < 0 ? $"d:{a}:{b}" : $"d:{b}:{a}";

    internal static bool IsDirect(string conv) => conv.StartsWith("d:", StringComparison.Ordinal);

    internal string? OtherOf(string directConv)
    {
        var p = directConv.Split(':');
        return p.Length != 3 ? null : p[1] == MyUid ? p[2] : p[1];
    }

    /// <summary>Current recipients: both parties of a direct chat, or the active group members.</summary>
    internal List<string> RecipientsFor(string conv)
    {
        if (IsDirect(conv))
        {
            var p = conv.Split(':');
            return p.Length == 3 ? [p[1], p[2]] : [];
        }
        return Db.GetMembers(conv).Where(m => m.Active).Select(m => m.Uid).ToList();
    }

    /// <summary>Conversations a peer may sync with us: shared groups (current or past) and our direct chat.</summary>
    internal List<string> SharedConvs(string peer)
    {
        var list = Db.SharedGroupConvs(MyUid, peer);
        list.Add(DirectConvId(MyUid, peer));
        return list;
    }

    /// <summary>Creates, signs, encrypts, stores and pushes a new event authored by this node.</summary>
    private ChatEvent AuthorEvent(string conv, EventKind kind, EventPayload payload, IEnumerable<string>? recipients = null)
    {
        ChatEvent ev;
        lock (Db.Gate)
        {
            var rcpt = (recipients ?? RecipientsFor(conv)).Append(MyUid).Distinct().ToList();
            var keys = new List<(string Uid, byte[] DhPub)>();
            foreach (var r in rcpt)
            {
                var card = r == MyUid ? MyCard : Db.GetCard(r);
                if (card is null) { Log.Warn($"no key for recipient {r[..8]}, skipping"); continue; }
                keys.Add((r, card.DhPub));
            }
            var id = Ids.NewId();
            var body = Envelope.Seal(Me, keys, id, Json.Bytes(payload));
            ev = new ChatEvent
            {
                Id = id, Conv = conv, Author = MyUid, Seq = Db.MaxSeq(conv, MyUid) + 1, Ts = Clock.Now(), Kind = kind,
                Rcpt = keys.Select(k => k.Uid).ToArray(), BodyHash = CryptoUtil.Sha256(body), Body = body,
            };
            ev.Sig = Me.Sign(ev.SigningInput());
            var e = ev;
            Db.InTx(() =>
            {
                Db.InsertEvent(e, EventState.Full);
                Db.RecomputeVV(conv, MyUid);
                Apply(e, payload, local: true);
                Db.AddOutbox(e.Id, e.Rcpt.Where(r => r != MyUid));
            });
        }
        UpdateMyReceipt(conv, markRead: true);
        PushLive(ev);
        if (ev.Rcpt.Any(r => r != MyUid && !IsOnline(r)))
        {
            KickCloud();  // straight to the cloud for recipients this LAN cannot reach
            KickRelay();  // and to a LAN relay/gateway
        }
        ConversationChanged?.Invoke(conv);
        ConversationsChanged?.Invoke();
        return ev;
    }

    /// <summary>Path 1 — eager push to every online recipient.</summary>
    private void PushLive(ChatEvent ev)
    {
        var frame = Json.Bytes(new EventsFrame { Events = [ev], Cards = [MyCard], Live = true });
        foreach (var r in ev.Rcpt.Where(r => r != MyUid && IsOnline(r)))
        {
            Bg.Run(async () =>
            {
                var c = await EnsureConnected(r);
                if (c is null || !c.Send(Ft.Events, frame)) return;
                c.LastUseful = Ids.NowMs();
                if (Db.GetMessage(ev.Id) is { Sent: false })
                {
                    Db.MarkSent(ev.Id);
                    ConversationChanged?.Invoke(ev.Conv);
                }
            }, "push");
        }
    }

    private void EnsureCanPost(string conv)
    {
        if (IsDirect(conv)) return;
        if (!RecipientsFor(conv).Contains(MyUid)) throw new InvalidOperationException("You are no longer a member of this group.");
    }

    // ───────────────────────── public commands ─────────────────────────

    public string OpenDirect(string uid)
    {
        var id = DirectConvId(MyUid, uid);
        Db.EnsureConversation(id, ConvKind.Direct, uid, Ids.NowMs());
        ConversationsChanged?.Invoke();
        return id;
    }

    public Task<string> SendTextAsync(string conv, string text, string? replyTo = null, bool forwarded = false) => Task.Run(() =>
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("empty message");
        if (text.Length > MaxTextLength) text = text[..MaxTextLength];
        EnsureCanPost(conv);
        return AuthorEvent(conv, EventKind.Text, new EventPayload { Text = text, ReplyTo = replyTo, Fwd = forwarded ? true : null }).Id;
    });

    public Task<string> SendFileAsync(string conv, string path, string? caption = null, string? replyTo = null) => Task.Run(() =>
    {
        EnsureCanPost(conv);
        var meta = Blobs.Import(path);
        if (meta.IsImage && Options.Thumbnailer is { } thumb)
        {
            try
            {
                if (thumb(path) is { } t) { meta.Thumb = t.Jpeg; meta.W = t.W; meta.H = t.H; }
            }
            catch (Exception ex) { Log.Warn("thumbnail failed: " + ex.Message); }
        }
        var id = AuthorEvent(conv, EventKind.File, new EventPayload
        {
            File = meta,
            Text = string.IsNullOrWhiteSpace(caption) ? null : caption,
            ReplyTo = replyTo,
        }).Id;
        // The sender already has the file: its card offers "Open in Word/Excel/…" instead of "Download".
        // (Not for temporary files such as a pasted screenshot.)
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) RememberSavedCopy(id, full);
        return id;
    });

    public Task ForwardAsync(string msgId, string toConv) => Task.Run(() =>
    {
        var row = Db.GetMessage(msgId) ?? throw new InvalidOperationException("message not found");
        var p = Decode(row) ?? throw new InvalidOperationException("message unavailable");
        EnsureCanPost(toConv);
        if (row.Kind == EventKind.File)
        {
            // Re-encrypt as a new blob so deleting the original never removes the forwarded copy.
            var path = p.File is null ? null : MaterializeFile(msgId);
            if (path is null) throw new InvalidOperationException("Download the file before forwarding it.");
            var meta = Blobs.Import(path);
            meta.Thumb = p.File!.Thumb;
            meta.W = p.File.W;
            meta.H = p.File.H;
            AuthorEvent(toConv, EventKind.File, new EventPayload { File = meta, Text = p.Text, Fwd = true });
        }
        else if (p.Text is not null)
        {
            AuthorEvent(toConv, EventKind.Text, new EventPayload { Text = p.Text, Fwd = true });
        }
    });

    public bool CanEdit(MsgRow row) =>
        row.Author == MyUid && row.Kind == EventKind.Text && !row.Deleted && WithinWindow(row.Ts);

    public bool CanDeleteForEveryone(MsgRow row) =>
        !row.Deleted && EventKinds.IsContent(row.Kind) &&
        ((row.Author == MyUid && WithinWindow(row.Ts)) || (!IsDirect(row.Conv) && IsGroupAdmin(row.Conv, MyUid)));

    private bool WithinWindow(long ts) =>
        Settings.DeleteWindowHours <= 0 || Ids.NowMs() - ts < Settings.DeleteWindowHours * 3_600_000L;

    public Task EditAsync(string msgId, string newText) => Task.Run(() =>
    {
        var row = Db.GetMessage(msgId) ?? throw new InvalidOperationException("message not found");
        if (!CanEdit(row)) throw new InvalidOperationException("This message can no longer be edited.");
        if (string.IsNullOrWhiteSpace(newText)) throw new ArgumentException("empty message");
        AuthorEvent(row.Conv, EventKind.Edit, new EventPayload { Target = msgId, Text = newText });
    });

    /// <summary>Unsend: a signed Delete event; every node purges the content and redacts the stored event.</summary>
    public Task DeleteForEveryoneAsync(string msgId) => Task.Run(() =>
    {
        var row = Db.GetMessage(msgId) ?? throw new InvalidOperationException("message not found");
        if (!CanDeleteForEveryone(row)) throw new InvalidOperationException("This message can no longer be deleted for everyone.");
        AuthorEvent(row.Conv, EventKind.Delete, new EventPayload { Target = msgId });
    });

    public void DeleteForMe(string msgId)
    {
        var row = Db.GetMessage(msgId);
        if (row is null) return;
        Db.HideMessage(msgId);
        ConversationChanged?.Invoke(row.Conv);
        ConversationsChanged?.Invoke();
    }

    public void ClearChat(string conv)
    {
        Db.HideConversation(conv);
        ConversationChanged?.Invoke(conv);
        ConversationsChanged?.Invoke();
    }

    public Task ReactAsync(string msgId, string emoji) => Task.Run(() =>
    {
        var row = Db.GetMessage(msgId) ?? throw new InvalidOperationException("message not found");
        if (row.Deleted || !EventKinds.IsContent(row.Kind)) return;
        AuthorEvent(row.Conv, EventKind.Reaction, new EventPayload { Target = msgId, Emoji = emoji });
    });

    public void SetMuted(string conv, bool muted) { Db.SetMuted(conv, muted); ConversationsChanged?.Invoke(); }
    public void SetPinned(string conv, bool pinned) { Db.SetPinned(conv, pinned); ConversationsChanged?.Invoke(); }
    public void SaveDraft(string conv, string? draft) => Db.SetDraft(conv, string.IsNullOrEmpty(draft) ? null : draft);

    public void MarkRead(string conv)
    {
        var had = Db.GetConversation(conv)?.Unread > 0;
        Db.ClearUnread(conv);
        UpdateMyReceipt(conv, markRead: true);
        if (had) ConversationsChanged?.Invoke();
    }

    internal EventPayload? Decode(MsgRow row) =>
        row.Body is null ? null : Vault.Unprotect(row.Body) is { } plain ? Json.Parse<EventPayload>(plain) : null;

    internal string? DecodeEditText(byte[]? body) =>
        Vault.Unprotect(body) is { } plain ? Encoding.UTF8.GetString(plain) : null;
}
