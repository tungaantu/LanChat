using LanChat.Core.Model;

namespace LanChat.Core.Engine;

/// <summary>
/// Tick logic for my messages:
/// Pending  🕐  still only on this PC — nobody else has a copy yet.
/// Sent     ✓   left this PC: at least one other PC (a recipient, a LAN relay/gateway) holds it.
/// Cloud    ✓☁  every recipient that does not have it yet can fetch it from the internet sync,
///              so it no longer depends on this PC (or the LAN) staying on.
/// Delivered ✓✓ every recipient's PC has it.   Read (blue ✓✓) every recipient has opened it.
/// </summary>
public enum MsgStatus { Pending, Sent, Cloud, Delivered, Read }

/// <summary>How a person can be reached right now.</summary>
public enum PeerReach
{
    Offline,
    /// <summary>On this LAN: direct, instant delivery.</summary>
    Lan,
    /// <summary>Their PC is connected to the internet sync (delivered within seconds through the cloud).</summary>
    Internet,
    /// <summary>On another office LAN that has an internet gateway (delivered through the cloud and that gateway).</summary>
    Office,
}

public sealed class CloudStatusView
{
    public bool Configured { get; init; }
    public bool Enabled { get; init; }
    public bool Online { get; init; }
    public string? Workspace { get; init; }
    public string? Host { get; init; }
    public string? Error { get; init; }
    public long LastOk { get; init; }
    /// <summary>LAN colleagues without internet that this PC currently serves as gateway.</summary>
    public int Bridging { get; init; }
    /// <summary>Items waiting to be copied to the internet sync.</summary>
    public int Pending { get; init; }
    public bool FromFile { get; init; }
    public string? Invite { get; init; }
    /// <summary>Files go to Cloudflare R2 (through the LanChat Worker) rather than into Firebase.</summary>
    public bool FileStore { get; init; }
    /// <summary>Bytes used / allowed in the file store, when known.</summary>
    public long FileStoreUsed { get; init; }
    public long FileStoreQuota { get; init; }
}

public sealed class PeerView
{
    public string Uid { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Designation { get; init; }
    public byte[]? Avatar { get; init; }
    /// <summary>On this LAN right now.</summary>
    public bool Online { get; init; }
    public PeerReach Reach { get; init; }
    public bool IsGateway { get; init; }
    public long LastSeen { get; init; }
    public string? Ip { get; init; }
    public bool IsRelay { get; init; }
    public bool Blocked { get; init; }
    public bool KeyChanged { get; init; }
}

public sealed class ConversationView
{
    public string Id { get; init; } = "";
    public ConvKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string? Description { get; init; }
    public byte[]? Avatar { get; init; }
    public string? PeerUid { get; init; }
    public string? PeerDesignation { get; init; }
    public long LastTs { get; init; }
    public int Unread { get; init; }
    public bool Muted { get; init; }
    public bool Pinned { get; init; }
    public bool Left { get; init; }
    public bool IsAdmin { get; init; }
    public int MemberCount { get; init; }
    public bool Online { get; init; }
    public PeerReach PeerReach { get; init; }
    public long PeerLastSeen { get; init; }
    public string? LastPreview { get; init; }
    public string? LastAuthorName { get; init; }
    public bool LastIsMine { get; init; }
    public MsgStatus? LastStatus { get; init; }
    public bool HasMessages { get; init; }
    public string? Draft { get; init; }
}

public sealed class FileView
{
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public string Mime { get; init; } = "";
    public byte[]? Thumb { get; init; }
    public string BlobId { get; init; } = "";
    public bool Complete { get; init; }
    public int Have { get; init; }
    public int Total { get; init; }
    public bool IsImage { get; init; }
    public int W { get; init; }
    public int H { get; init; }
}

public sealed record ReactionView(string Emoji, int Count, bool Mine, string Names);

public sealed class MessageView
{
    public string Id { get; init; } = "";
    public string Conv { get; init; } = "";
    public string Author { get; init; } = "";
    public string AuthorName { get; init; } = "";
    public long Seq { get; init; }
    public long Ts { get; init; }
    public EventKind Kind { get; init; }
    public string? Text { get; init; }
    public bool IsMine { get; init; }
    public bool IsSystem { get; init; }
    public MsgStatus Status { get; init; }
    public bool Edited { get; init; }
    public bool Deleted { get; init; }
    public FileView? File { get; init; }
    public string? ReplyTo { get; init; }
    public string? ReplyAuthorName { get; init; }
    public string? ReplyText { get; init; }
    public IReadOnlyList<ReactionView> Reactions { get; init; } = [];
    public bool CanEdit { get; init; }
    public bool CanDeleteForEveryone { get; init; }
    public bool Forwarded { get; init; }
}

public sealed class MemberView
{
    public string Uid { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Designation { get; init; }
    public byte[]? Avatar { get; init; }
    public bool Admin { get; init; }
    public bool Online { get; init; }
    public PeerReach Reach { get; init; }
    public bool IsMe { get; init; }
}

/// <param name="Note">For recipients still waiting: where the message is (cloud, LAN relay, only this PC).</param>
public sealed record ReceiptView(string Uid, string Name, bool Delivered, bool Read, string? Note = null);

public sealed record IncomingNotice(string Conv, string ConvTitle, string AuthorName, string Preview, bool IsGroup);
