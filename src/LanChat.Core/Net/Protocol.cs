using LanChat.Core.Model;
using LanChat.Core.Util;

namespace LanChat.Core.Net;

/// <summary>Frame types on an authenticated session.</summary>
public static class Ft
{
    public const byte Ping = 0x01;
    public const byte Pong = 0x02;
    public const byte Hello = 0x10;
    public const byte ProfileReq = 0x11;
    public const byte ProfileResp = 0x12;
    public const byte Directory = 0x13;
    public const byte SyncOffer = 0x20;
    public const byte Events = 0x21;
    public const byte Receipts = 0x22;
    public const byte SyncReq = 0x23;
    public const byte RelayStore = 0x30;
    public const byte RelayDeliver = 0x31;
    public const byte RelayAck = 0x32;
    public const byte CloudAck = 0x33;
    public const byte BlobReq = 0x40;
    public const byte BlobChunk = 0x41;
    public const byte BlobMissing = 0x42;
    public const byte Typing = 0x60;
}

public static class Ports
{
    public const int Udp = 45470;
    public const int Tcp = 45471;
    public const string MulticastGroup = "239.255.45.70";
}

/// <summary>UDP presence beacon. Signed so nobody can impersonate another user.</summary>
public sealed class Announcement
{
    public int V { get; set; } = 1;
    public ProfileCard Card { get; set; } = new();
    public int Port { get; set; }
    public int Udp { get; set; }
    public int Flags { get; set; }
    public bool Bye { get; set; }
    public bool Reply { get; set; }
    public long Ts { get; set; }
    public byte[] Sig { get; set; } = [];

    public byte[] SigningInput() => new SigBuilder("LCA1").Add(Card.Uid).Add(Port).Add(Udp).Add(Flags)
        .Add(Bye ? 1 : 0).Add(Reply ? 1 : 0).Add(Ts).Add(Card.Sig).Build();
}

public sealed class PexEntry
{
    public string Uid { get; set; } = "";
    public string Ip { get; set; } = "";
    public int Port { get; set; }
    public int Udp { get; set; }
}

public sealed class HelloFrame
{
    public int Flags { get; set; }
    public int Udp { get; set; }
    public List<PexEntry> Peers { get; set; } = [];
    /// <summary>Internet-sync workspace invite (only sent when sharing is enabled).</summary>
    public string? Cloud { get; set; }
}

public sealed class ProfileReqFrame { public string Uid { get; set; } = ""; }

public sealed class ProfileRespFrame
{
    public ProfileCard Card { get; set; } = new();
    public byte[]? Avatar { get; set; }
}

public sealed class ConvOffer
{
    public string Conv { get; set; } = "";
    public Dictionary<string, long> Vv { get; set; } = [];
    public Dictionary<string, long> Rts { get; set; } = [];
}

public sealed class SyncOfferFrame
{
    public List<ConvOffer> Convs { get; set; } = [];
}

/// <summary>"I have this much of conv; send me what I lack." Pull-based so a returning peer is not flooded with duplicates.</summary>
public sealed class SyncReqFrame
{
    public string Conv { get; set; } = "";
    public Dictionary<string, long> Have { get; set; } = [];
}

public sealed class EventsFrame
{
    public List<ChatEvent> Events { get; set; } = [];
    public List<ProfileCard>? Cards { get; set; }
    public bool Live { get; set; }
    public string? Conv { get; set; }
    public bool Done { get; set; }
}

public sealed class ReceiptsFrame
{
    public List<ReceiptState> States { get; set; } = [];
}

public sealed class RelayItem
{
    public string Id { get; set; } = "";
    public string Target { get; set; } = "";
    public byte[] Data { get; set; } = [];
    public string[]? Blobs { get; set; }
    /// <summary>Payload kind: null = <see cref="EventsFrame"/>, "r" = <see cref="ReceiptsFrame"/>.</summary>
    public string? K { get; set; }
}

public sealed class RelayFrame { public List<RelayItem> Items { get; set; } = []; }

public sealed class RelayAckFrame { public List<string> Ids { get; set; } = []; }

/// <summary>Gateway → author: these (event, recipient) pairs are now stored in the internet sync.</summary>
public sealed class CloudAckFrame { public List<string> Items { get; set; } = []; }

public sealed class PresenceEntry
{
    public string U { get; set; } = "";
    /// <summary>Last time the user was connected to the internet sync (sender's local clock, ms).</summary>
    public long C { get; set; }
    /// <summary>Last time a gateway saw the user on its office LAN (sender's local clock, ms).</summary>
    public long L { get; set; }
}

/// <summary>Gateway → LAN-only peers: people known through the internet sync and their presence.</summary>
public sealed class DirectoryFrame
{
    public List<ProfileCard> Cards { get; set; } = [];
    public List<PresenceEntry> Pres { get; set; } = [];
    public long Now { get; set; }
}

public sealed class BlobReqFrame
{
    public string BlobId { get; set; } = "";
    public int From { get; set; }
    public int Count { get; set; }
}

public sealed class BlobMissingFrame { public string BlobId { get; set; } = ""; }

public sealed class TypingFrame { public string Conv { get; set; } = ""; }
