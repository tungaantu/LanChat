using LanChat.Core.Crypto;
using LanChat.Core.Engine;
using LanChat.Core.Model;
using Xunit;

namespace LanChat.Tests;

public class OfficeAndInviteTests
{
    [Fact]
    public void Offices_are_told_apart_by_address()
    {
        Assert.Equal("10.155", Offices.Key("10.155.0.123"));
        Assert.Equal(Offices.Key("10.155.0.123"), Offices.Key("10.155.42.7"));
        Assert.NotEqual(Offices.Key("10.155.0.123"), Offices.Key("10.163.0.5"));
        Assert.Equal("10.155.x.x", Offices.Label("10.155"));
        Assert.Equal("192.168.1", Offices.Key("192.168.1.20"));
        Assert.Equal("192.168.1.x", Offices.Label("192.168.1"));
        Assert.Null(Offices.Key("127.0.0.1"));
        Assert.Null(Offices.Key(null));
        Assert.Equal("10.155.0.123", Offices.Primary(["192.168.56.1", "10.155.0.123"]));
    }

    [Fact]
    public void Employee_id_and_mobile_are_signed()
    {
        var id = Identity.Create();
        var card = ProfileCard.Create(id, "Asha", "Accounts", null, 3, "EMP-1021", "+91 98765 43210", "10.155.0.123");
        Assert.True(card.Verify());
        card.EmpId = "EMP-9999";
        Assert.False(card.Verify());

        var plain = ProfileCard.Create(id, "Asha", "Accounts", null, 4);
        Assert.True(plain.Verify());
        Assert.Null(plain.XSig);

        var view = new PeerView { Name = "Asha", EmpId = "EMP-1021", Mobile = "+91 98765 43210", Ip = "10.155.0.123" };
        Assert.True(view.Matches("emp-1021"));
        Assert.True(view.Matches("9876543210"));
        Assert.True(view.Matches("10.155.0"));
        Assert.False(view.Matches("EMP-2000"));
    }

    [Fact]
    public async Task Colleague_invited_by_employee_id_joins_the_group_when_they_install()
    {
        using var net = new TestNet();
        var a = net.Start("alice");
        var b = net.Start("bob");
        await TestNet.Sees(a, b);

        var grp = await a.CreateGroupAsync("Team", null, null, [b.MyUid], ["emp-77", "EMP-88"]);
        Assert.Equal(2, a.PendingEmployeeIds(grp).Count);

        // Carol installs later and enters her employee ID.
        var c = net.Start("carol", n => n.UpdateProfile("carol", "Analyst", null, false, "EMP-77", "+91 98765 43210"));
        await TestNet.WaitUntil(() => c.GetConversation(grp)?.MemberCount == 3, "carol is added to the group automatically");
        await TestNet.WaitUntil(() => b.GetConversation(grp)?.MemberCount == 3, "bob sees carol join");
        Assert.Equal(["EMP-88"], a.PendingEmployeeIds(grp));
        await TestNet.WaitUntil(() => b.GetPeer(c.MyUid) is { EmpId: "EMP-77", Mobile: "+91 98765 43210" }, "bob sees carol's employee ID and mobile");
        Assert.True(b.GetPeer(c.MyUid)!.Matches("98765 43210"));
    }

    [Fact]
    public async Task Same_employee_id_on_two_pcs_is_flagged_and_an_old_pc_is_marked_replaced()
    {
        using var net = new TestNet();
        var a = net.Start("alice", n => n.UpdateProfile("alice", null, null, false, "100", null));
        var b = net.Start("bob", n => n.UpdateProfile("bob", null, null, false, "9001234", null));
        await TestNet.Sees(a, b);
        Assert.Equal(Environment.MachineName, a.GetPeer(b.MyUid)!.Host);

        // The employee ID can't be changed once set.
        b.UpdateProfile("bob", null, null, false, "555", null);
        Assert.Equal("9001234", b.MyCard.EmpId);

        // Bob's old PC is switched off for good; he sets up LanChat on a new PC with the same ID.
        net.Stop(b);
        await TestNet.WaitUntil(() => a.GetPeer(b.MyUid)?.Reach == PeerReach.Offline, "old PC offline");
        var b2 = net.Start("bob-new-pc", n => n.UpdateProfile("bob", null, null, false, "9001234", null));
        await TestNet.Sees(a, b2);
        await TestNet.WaitUntil(() => a.GetPeers().Single(p => p.Uid == b.MyUid).Replaced, "old PC shown as replaced");
        Assert.Null(a.GetPeers().Single(p => p.Uid == b2.MyUid).DuplicateOf);

        // Someone else registers the same ID while the new PC is in use: both are flagged.
        var x = net.Start("mallory", n => n.UpdateProfile("mallory", null, null, false, "9001234", null));
        await TestNet.Sees(a, x);
        await TestNet.WaitUntil(() => a.GetPeers().Single(p => p.Uid == x.MyUid).DuplicateOf is not null &&
                                      a.GetPeers().Single(p => p.Uid == b2.MyUid).DuplicateOf is not null, "conflict flagged on both");
        await TestNet.WaitUntil(() => { b2.GetPeers(); return b2.MyEmployeeIdConflict() is not null; }, "bob is warned");

        // A group waiting for that ID doesn't pick one of them by itself.
        var grp = await a.CreateGroupAsync("Team", null, null, [], ["9001234"]);
        Assert.Equal(["9001234"], a.PendingEmployeeIds(grp));
    }
}
