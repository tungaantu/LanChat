using System.Text;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Util;

namespace LanChat.Tests;

public class CryptoTests
{
    [Fact]
    public void Envelope_recipients_can_open_and_others_cannot()
    {
        using var a = Identity.Create();
        using var b = Identity.Create();
        using var eve = Identity.Create();
        var id = Ids.NewId();
        var body = Envelope.Seal(a, [(a.Uid, a.DhPub), (b.Uid, b.DhPub)], id, "hello"u8.ToArray());

        Assert.Equal("hello", Encoding.UTF8.GetString(Envelope.Open(b, a.DhPub, id, body)!));
        Assert.Equal("hello", Encoding.UTF8.GetString(Envelope.Open(a, a.DhPub, id, body)!));
        Assert.Null(Envelope.Open(eve, a.DhPub, id, body));
        // Bound to the event id: replaying the body under another id fails.
        Assert.Null(Envelope.Open(b, a.DhPub, Ids.NewId(), body));
    }

    [Fact]
    public void Profile_card_signature_detects_tampering()
    {
        using var a = Identity.Create();
        var card = ProfileCard.Create(a, "Alice", "Engineer", null, 1);
        Assert.True(card.Verify());
        card.Name = "Mallory";
        Assert.False(card.Verify());
    }

    [Fact]
    public void Uid_is_bound_to_signing_key()
    {
        using var a = Identity.Create();
        using var b = Identity.Create();
        var card = ProfileCard.Create(a, "Alice", null, null, 1);
        card.Uid = b.Uid; // try to claim someone else's id
        Assert.False(card.Verify());
    }

    [Fact]
    public void Event_signature_covers_header_and_body()
    {
        using var a = Identity.Create();
        var id = Ids.NewId();
        var body = Envelope.Seal(a, [(a.Uid, a.DhPub)], id, "x"u8.ToArray());
        var ev = new ChatEvent
        {
            Id = id, Conv = "g:" + Ids.NewId(), Author = a.Uid, Seq = 1, Ts = 1, Kind = EventKind.Text,
            Rcpt = [a.Uid], BodyHash = CryptoUtil.Sha256(body), Body = body,
        };
        ev.Sig = a.Sign(ev.SigningInput());
        Assert.True(ev.Verify(a.SigPub));
        Assert.True(ev.AsStub().Verify(a.SigPub)); // redacted stub still verifies

        ev.Seq = 2;
        Assert.False(ev.Verify(a.SigPub));
        ev.Seq = 1;
        ev.Body![^1] ^= 1;
        Assert.False(ev.Verify(a.SigPub));
    }

    [Fact]
    public void Safety_number_is_symmetric()
    {
        using var a = Identity.Create();
        using var b = Identity.Create();
        Assert.Equal(Identity.SafetyNumber(a.SigPub, b.SigPub), Identity.SafetyNumber(b.SigPub, a.SigPub));
    }

    [Fact]
    public void Manual_peer_parsing_handles_ip_port_and_cidr()
    {
        Assert.Single(LanChat.Core.Engine.ChatNode.ParseManualPeer("10.163.20.15", 45470));
        Assert.Equal(9999, LanChat.Core.Engine.ChatNode.ParseManualPeer("10.163.20.15:9999", 45470).Single().Port);
        Assert.Equal(254, LanChat.Core.Engine.ChatNode.ParseManualPeer("10.163.20.0/24", 45470).Count());
        Assert.Empty(LanChat.Core.Engine.ChatNode.ParseManualPeer("10.0.0.0/8", 45470)); // too big to scan
    }
}
