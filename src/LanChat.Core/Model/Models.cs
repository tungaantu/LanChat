using LanChat.Core.Crypto;
using LanChat.Core.Util;

namespace LanChat.Core.Model;

public enum EventKind
{
    Text = 1,
    File = 2,
    Edit = 3,
    Delete = 4,
    Reaction = 5,
    GroupCreate = 10,
    GroupUpdate = 11,
    MemberAdd = 12,
    MemberRemove = 13,
    MemberLeave = 14,
    AdminSet = 15,
}

public static class EventKinds
{
    public static bool IsControl(EventKind k) => (int)k >= 10;
    public static bool IsContent(EventKind k) => k is EventKind.Text or EventKind.File;
}

public enum ConvKind { Direct = 0, Group = 1 }

/// <summary>Stored state of an event row.</summary>
public enum EventState
{
    Full = 0,        // body present (and decrypted if we are a recipient)
    NotForMe = 1,    // header-only stub, we are not a recipient
    Incomplete = 2,  // stub but we ARE a recipient → body still needed
    Redacted = 3,    // deleted for everyone, body purged
}

[Flags]
public enum PeerFlags
{
    None = 0,
    Relay = 1,        // always-on relay node
    HelpDeliver = 2,  // holds small encrypted mailboxes for colleagues
    Away = 4,
    Cloud = 8,        // has internet sync right now: an internet gateway for its LAN
}

/// <summary>A user's signed public profile. Travels in announcements, handshakes and group events.</summary>
public sealed class ProfileCard
{
    public string Uid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Designation { get; set; }
    public byte[] SigPub { get; set; } = [];
    public byte[] DhPub { get; set; } = [];
    public string? AvatarHash { get; set; }
    public long Ver { get; set; }
    public long Ts { get; set; }
    public byte[] Sig { get; set; } = [];

    // Extras (1.3): signed separately with XSig, so versions that don't know them still accept the card.
    /// <summary>Employee ID (optional).</summary>
    public string? EmpId { get; set; }
    /// <summary>Mobile number (optional).</summary>
    public string? Mobile { get; set; }
    /// <summary>The PC's main LAN address when the card was signed (to tell offices apart).</summary>
    public string? Ip { get; set; }
    public byte[]? XSig { get; set; }

    // Extras 2: computer name, Windows user and when the account was made (signed with X2Sig for the same reason).
    public string? Host { get; set; }
    public string? OsUser { get; set; }
    /// <summary>When this account was created (ms); tells an old PC from its replacement.</summary>
    public long Since { get; set; }
    public byte[]? X2Sig { get; set; }

    public bool HasExtras => EmpId is not null || Mobile is not null || Ip is not null;
    public bool HasExtras2 => Host is not null || OsUser is not null || Since != 0;

    public byte[] Extras2Input() => new SigBuilder("LCPX2").Add(Uid).Add(Ver).Add(Ts).Add(Host).Add(OsUser).Add(Since).Build();

    public byte[] ExtrasInput() => new SigBuilder("LCPX").Add(Uid).Add(Ver).Add(Ts).Add(EmpId).Add(Mobile).Add(Ip).Build();

    public byte[] SigningInput() => new SigBuilder("LCP1").Add(Uid).Add(Name).Add(Designation).Add(AvatarHash)
        .Add(Ver).Add(Ts).Add(SigPub).Add(DhPub).Build();

    public bool Verify() =>
        Name.Length is > 0 and <= 64 &&
        (Designation?.Length ?? 0) <= 80 &&
        DhPub.Length is > 0 and <= 200 &&
        (EmpId?.Length ?? 0) <= 32 && (Mobile?.Length ?? 0) <= 24 && (Ip?.Length ?? 0) <= 45 &&
        (Host?.Length ?? 0) <= 64 && (OsUser?.Length ?? 0) <= 64 &&
        Uid == Identity.UidFrom(SigPub) &&
        Verifier.Verify(SigPub, SigningInput(), Sig) &&
        (!HasExtras || XSig is { Length: > 0 } && Verifier.Verify(SigPub, ExtrasInput(), XSig)) &&
        (!HasExtras2 || X2Sig is { Length: > 0 } && Verifier.Verify(SigPub, Extras2Input(), X2Sig));

    public static ProfileCard Create(Identity id, string name, string? designation, string? avatarHash, long ver) =>
        Create(id, name, designation, avatarHash, ver, null, null, null);

    public static ProfileCard Create(Identity id, string name, string? designation, string? avatarHash, long ver,
        string? empId, string? mobile, string? ip, string? host = null, string? osUser = null, long since = 0)
    {
        var card = new ProfileCard
        {
            Uid = id.Uid,
            Name = name.Trim(),
            Designation = string.IsNullOrWhiteSpace(designation) ? null : designation.Trim(),
            SigPub = id.SigPub,
            DhPub = id.DhPub,
            AvatarHash = avatarHash,
            Ver = ver,
            Ts = Ids.NowMs(),
            EmpId = string.IsNullOrWhiteSpace(empId) ? null : empId.Trim(),
            Mobile = string.IsNullOrWhiteSpace(mobile) ? null : mobile.Trim(),
            Ip = string.IsNullOrWhiteSpace(ip) ? null : ip,
            Host = string.IsNullOrWhiteSpace(host) ? null : host.Trim()[..Math.Min(64, host.Trim().Length)],
            OsUser = string.IsNullOrWhiteSpace(osUser) ? null : osUser.Trim()[..Math.Min(64, osUser.Trim().Length)],
            Since = since,
        };
        card.Sig = id.Sign(card.SigningInput());
        if (card.HasExtras) card.XSig = id.Sign(card.ExtrasInput());
        if (card.HasExtras2) card.X2Sig = id.Sign(card.Extras2Input());
        return card;
    }
}

/// <summary>An immutable, signed entry in a conversation log. Unit of replication.</summary>
public sealed class ChatEvent
{
    public string Id { get; set; } = "";
    public string Conv { get; set; } = "";
    public string Author { get; set; } = "";
    public long Seq { get; set; }
    public long Ts { get; set; }
    public EventKind Kind { get; set; }
    public string[] Rcpt { get; set; } = [];
    public byte[] BodyHash { get; set; } = [];
    public byte[]? Body { get; set; }
    public byte[] Sig { get; set; } = [];

    public byte[] SigningInput() => new SigBuilder("LCE1").Add(Id).Add(Conv).Add(Author).Add(Seq).Add(Ts)
        .Add((long)Kind).Add(string.Join(",", Rcpt)).Add(BodyHash).Build();

    public bool Verify(byte[] authorSigPub)
    {
        if (!Ids.IsHexId(Id) || Seq < 1 || BodyHash.Length != 32) return false;
        if (Body is not null && !CryptoUtil.FixedEquals(CryptoUtil.Sha256(Body), BodyHash)) return false;
        return Verifier.Verify(authorSigPub, SigningInput(), Sig);
    }

    public ChatEvent AsStub() => new()
    {
        Id = Id, Conv = Conv, Author = Author, Seq = Seq, Ts = Ts, Kind = Kind,
        Rcpt = Rcpt, BodyHash = BodyHash, Body = null, Sig = Sig,
    };
}

public sealed class FileMeta
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Mime { get; set; } = "application/octet-stream";
    public string Sha256 { get; set; } = "";
    public string BlobId { get; set; } = "";
    public byte[] Key { get; set; } = [];
    public int Chunks { get; set; }
    public int ChunkSize { get; set; }
    public byte[]? Thumb { get; set; }
    public int W { get; set; }
    public int H { get; set; }

    public bool IsImage => Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
}

public sealed class GroupMemberEntry
{
    public ProfileCard Card { get; set; } = new();
    public bool Admin { get; set; }
    public bool Active { get; set; } = true;
    public long RemovedTs { get; set; }
}

public sealed class GroupState
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public byte[]? Avatar { get; set; }
    public List<GroupMemberEntry> Members { get; set; } = [];
    /// <summary>Employee IDs invited before they installed LanChat; added automatically when they join.</summary>
    public List<string>? Pending { get; set; }

    public static string NormEmp(string id) => id.Trim().ToUpperInvariant();

    public void Resolve(string? empId)
    {
        if (empId is null || Pending is null) return;
        Pending.RemoveAll(p => NormEmp(p) == NormEmp(empId));
        if (Pending.Count == 0) Pending = null;
    }

    public GroupMemberEntry? Find(string uid) => Members.FirstOrDefault(m => m.Card.Uid == uid);
    public bool IsActive(string uid) => Find(uid)?.Active == true;
    public bool IsAdmin(string uid) => Find(uid) is { Active: true, Admin: true };

    public GroupState Clone() => Json.Parse<GroupState>(Json.Str(this))!;
}

/// <summary>Decrypted content of an event (only fields relevant to its kind are set).</summary>
public sealed class EventPayload
{
    public string? Text { get; set; }
    public string? ReplyTo { get; set; }
    public bool? Fwd { get; set; }
    public FileMeta? File { get; set; }
    public string? Target { get; set; }
    public string? Emoji { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public byte[]? Avatar { get; set; }
    public bool? AvatarSet { get; set; }
    public string[]? Uids { get; set; }
    public bool? Admin { get; set; }
    public List<ProfileCard>? Cards { get; set; }
    public GroupState? Snapshot { get; set; }
}

/// <summary>A member's signed delivery/read progress for one conversation (last-writer-wins).</summary>
public sealed class ReceiptState
{
    public string Conv { get; set; } = "";
    public string Member { get; set; } = "";
    public Dictionary<string, long> Delivered { get; set; } = [];
    public Dictionary<string, long> Read { get; set; } = [];
    public long Ts { get; set; }
    public byte[] Sig { get; set; } = [];

    private static string Canon(Dictionary<string, long> d) =>
        string.Join(",", d.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key}={k.Value}"));

    public byte[] SigningInput() => new SigBuilder("LCR1").Add(Conv).Add(Member).Add(Ts)
        .Add(Canon(Delivered)).Add(Canon(Read)).Build();
}

public sealed class Settings
{
    public int AutoDownloadMB { get; set; } = 25;
    public string? DownloadFolder { get; set; }
    public bool ReadReceipts { get; set; } = true;
    public bool RelayMode { get; set; }
    public bool HelpDeliver { get; set; } = true;
    public int DeleteWindowHours { get; set; } = 48;
    public List<string> ManualPeers { get; set; } = [];
    public bool StartWithWindows { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool Sounds { get; set; } = true;
    public bool Popups { get; set; } = true;
    public int RelayQuotaMB { get; set; } = 500;

    /// <summary>Use the Firebase internet sync when a workspace is configured and the internet is reachable.</summary>
    public bool CloudEnabled { get; set; } = true;
    /// <summary>Workspace invite code chosen in Settings; overrides the lanchat.cloud.json shipped with the app.</summary>
    public string? CloudInvite { get; set; }
    /// <summary>Hand the workspace to LanChat PCs on the LAN that have none configured.</summary>
    public bool CloudShareOnLan { get; set; } = true;
}
