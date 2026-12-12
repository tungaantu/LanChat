using System.Security.Cryptography;
using LanChat.Core.Cloud;
using LanChat.Core.Engine;

namespace LanChat.Tests;

/// <summary>
/// Mixed office networks: "office1" (10.163.x, no internet) with one PC that also has internet,
/// a colleague at home with internet only, and "office2" (no internet) with its own gateway PC.
/// </summary>
public class CloudTests
{
    private static MessageView? Find(ChatNode n, string conv, string text) =>
        n.GetMessages(conv).FirstOrDefault(m => m.Text == text);

    private static MsgStatus StatusOf(ChatNode n, string conv, string id) => n.GetMessages(conv).Single(m => m.Id == id).Status;

    [Fact]
    public void Invite_code_round_trips_and_rejects_foreign_hosts()
    {
        var cfg = CloudConfig.Create("https://lanchat-office-default-rtdb.asia-southeast1.firebasedatabase.app/", "Head office");
        var back = CloudConfig.FromInvite(cfg.ToInvite())!;
        Assert.Equal(cfg.Ws, back.Ws);
        Assert.Equal(cfg.DbUrl, back.DbUrl);
        Assert.Equal("Head office", back.Name);
        Assert.Matches("^[0-9a-f]{32}$", cfg.Ws);
        Assert.Throws<ArgumentException>(() => CloudConfig.Create("https://evil.example.com/", "x"));
        Assert.Null(CloudConfig.FromInvite("LCC1.garbage"));
        // Values are encrypted with a key derived from the secret, not just hidden by the path.
        var sealedValue = cfg.Seal("hello"u8);
        Assert.DoesNotContain("hello", sealedValue);
        Assert.Equal("hello"u8.ToArray(), back.Open(sealedValue));
        Assert.Null(CloudConfig.Create(cfg.DbUrl, "other").Open(sealedValue));
    }

    /// <param name="r2">files go to the file store (Cloudflare R2) instead of into Firebase.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gateway_puts_group_message_and_file_in_the_cloud_for_members_elsewhere(bool r2)
    {
        var cloud = new FakeCloud();
        var store = r2 ? new FakeFileStore() : null;
        if (r2) cloud.Set($"w/{cloud.Ws}/cfg/f", System.Text.Json.Nodes.JsonValue.Create("fake://files"));
        using var net = new TestNet(store);
        // office1: Alice (author) and Bob have LAN only; Carol has LAN + internet.
        var a = net.Start("alice", network: "office1", cloud: cloud);
        var b = net.Start("bob", network: "office1", cloud: cloud);
        var c = net.Start("carol", network: "office1", cloud: cloud, internet: true, joinCloud: true);
        // Dave works from home (internet only); Erin is in office2 (LAN only) where Gwen has internet.
        var d = net.Start("dave", network: "home", cloud: cloud, internet: true, joinCloud: true);
        var e = net.Start("erin", network: "office2", cloud: cloud);
        var g = net.Start("gwen", network: "office2", cloud: cloud, internet: true, joinCloud: true);
        await TestNet.Sees(a, b);
        await TestNet.Sees(a, c);
        await TestNet.Sees(e, g);
        Assert.False(a.IsOnline(d.MyUid));

        // LAN-only PCs join the workspace from a colleague and learn who is out there through the gateway.
        await TestNet.WaitUntil(() => a.GetCloudStatus().Configured && e.GetCloudStatus().Configured, "workspace shared on the LAN");
        await TestNet.WaitUntil(() => a.GetPeer(d.MyUid)?.Reach == PeerReach.Internet, "alice sees dave online via internet");
        await TestNet.WaitUntil(() => a.GetPeer(e.MyUid)?.Reach == PeerReach.Office, "alice sees erin in another office");
        Assert.True(a.GetPeer(c.MyUid)!.IsGateway);

        var grp = await a.CreateGroupAsync("Team", null, null, [b.MyUid, c.MyUid, d.MyUid, e.MyUid]);
        await TestNet.WaitUntil(() => d.GetConversation(grp)?.MemberCount == 5, "dave gets the group via the cloud");
        await TestNet.WaitUntil(() => e.GetConversation(grp)?.MemberCount == 5, "erin gets the group via gwen");

        // Dave and Erin go offline. Alice sends a message and a small file.
        net.Stop(d);
        net.Stop(e);
        var msg = await a.SendTextAsync(grp, "budget meeting at 3");
        var src = Path.Combine(Path.GetTempPath(), "lanchat-cloud-" + Guid.NewGuid().ToString("N") + ".bin");
        var data = RandomNumberGenerator.GetBytes(700_000);
        await File.WriteAllBytesAsync(src, data);
        string file;
        try { file = await a.SendFileAsync(grp, src, "figures"); }
        finally { File.Delete(src); }

        await TestNet.WaitUntil(() => Find(b, grp, "budget meeting at 3") is not null && Find(c, grp, "budget meeting at 3") is not null, "LAN members get it");
        // ✓☁ : everyone still waiting (Dave, Erin) can fetch it from the cloud.
        await TestNet.WaitUntil(() => StatusOf(a, grp, msg) == MsgStatus.Cloud, "cloud tick for the text", 30000);
        await TestNet.WaitUntil(() => StatusOf(a, grp, file) == MsgStatus.Cloud, "cloud tick for the file", 30000);
        var blob = a.GetFileMeta(file)!.BlobId;
        await TestNet.WaitUntil(() => cloud.W($"blob/{blob}/m/done") is not null, "file uploaded by carol", 30000);
        if (store is not null)
        {
            Assert.True(store.Objects.ContainsKey(blob), "file is in R2");
            Assert.Null(cloud.W($"blob/{blob}/c")); // no file chunks in Firebase
            Assert.NotNull(cloud.W($"blob/{blob}/m/r2"));
        }
        else Assert.NotNull(cloud.W($"blob/{blob}/c"));
        Assert.Contains(a.GetMessageInfo(msg), r => r.Uid == d.MyUid && r.Note!.Contains("internet sync"));

        // The author and the gateway leave. The others must not depend on them.
        net.Stop(a);
        net.Stop(c);

        var d2 = net.Start("dave", network: "home", cloud: cloud, internet: true);
        var e2 = net.Start("erin", network: "office2", cloud: cloud);
        await TestNet.WaitUntil(() => Find(d2, grp, "budget meeting at 3") is not null, "dave gets it from the cloud", 30000);
        await TestNet.WaitUntil(() => Find(e2, grp, "budget meeting at 3") is not null, "erin gets it through gwen", 30000);
        await TestNet.WaitUntil(() => d2.GetMessages(grp).Single(m => m.Id == file).File?.Complete == true, "dave downloads the file from the cloud", 30000);
        await TestNet.WaitUntil(() => e2.GetMessages(grp).Single(m => m.Id == file).File?.Complete == true, "erin downloads the file via gwen", 30000);
        Assert.Equal(data, await File.ReadAllBytesAsync(e2.MaterializeFile(file)!));
        Assert.Equal(data, await File.ReadAllBytesAsync(d2.MaterializeFile(file)!));
        // Everyone who needed the cloud copy has it: it is deleted (from R2 too).
        await TestNet.WaitUntil(() => cloud.W($"blob/{blob}") is null, "cloud copy removed after delivery", 30000);
        if (store is not null) await TestNet.WaitUntil(() => store.Objects.IsEmpty, "R2 object deleted", 30000);

        // Alice comes back (still LAN only): receipts from Dave (cloud) and Erin (via Gwen → cloud → Carol) turn the ticks grey ✓✓.
        var c2 = net.Start("carol", network: "office1", cloud: cloud, internet: true);
        var a2 = net.Start("alice", network: "office1", cloud: cloud);
        await TestNet.WaitUntil(() => StatusOf(a2, grp, msg) == MsgStatus.Delivered, "delivered to all", 40000);

        // Read receipts travel the same way.
        b.MarkRead(grp);
        c2.MarkRead(grp);
        d2.MarkRead(grp);
        e2.MarkRead(grp);
        await TestNet.WaitUntil(() => StatusOf(a2, grp, msg) == MsgStatus.Read, "read by all (blue ticks)", 40000);
    }

    [Fact]
    public async Task Messages_wait_without_internet_and_move_to_the_cloud_when_a_gateway_appears()
    {
        var cloud = new FakeCloud();
        using var net = new TestNet();
        var a = net.Start("alice", network: "office1", cloud: cloud);
        var b = net.Start("bob", network: "office1", cloud: cloud);
        var c = net.Start("carol", network: "office1", cloud: cloud, internet: true, joinCloud: true);
        var d = net.Start("dave", network: "home", cloud: cloud, internet: true, joinCloud: true);
        await TestNet.Sees(a, b);
        await TestNet.WaitUntil(() => a.GetPeer(d.MyUid)?.Reach == PeerReach.Internet, "alice learns about dave");

        // Carol's internet goes down: nobody in office1 can reach the cloud.
        net.SetInternet("carol", false);
        await TestNet.WaitUntil(() => !c.CloudOnline && a.GetPeer(c.MyUid)?.IsGateway == false, "carol is no longer a gateway", 30000);

        var conv = a.OpenDirect(d.MyUid);
        var id = await a.SendTextAsync(conv, "are you joining?");
        await TestNet.WaitUntil(() => StatusOf(a, conv, id) == MsgStatus.Sent, "a LAN colleague holds it (single tick)");
        await Task.Delay(2500);
        Assert.Null(Find(d, conv, "are you joining?"));
        Assert.NotEqual(MsgStatus.Cloud, StatusOf(a, conv, id));

        // Internet is back on Carol's PC: the message goes to the cloud and on to Dave.
        net.SetInternet("carol", true);
        await TestNet.WaitUntil(() => Find(d, conv, "are you joining?") is not null, "dave receives it", 40000);
        await TestNet.WaitUntil(() => StatusOf(a, conv, id) == MsgStatus.Delivered, "double tick via cloud receipts", 40000);

        // Reply from home to the LAN-only colleague, through Carol.
        await d.SendTextAsync(conv, "yes, in 5");
        await TestNet.WaitUntil(() => Find(a, conv, "yes, in 5") is not null, "reply reaches alice through carol", 30000);
        Assert.Equal(PeerReach.Lan, a.ReachOf(c.MyUid));
    }

    [Fact]
    public async Task Colleagues_appear_and_leave_promptly_through_the_directory_bell()
    {
        // A 10-minute periodic refresh: only the directory bell and the goodbye markers can explain quick updates.
        var slow = TimeSpan.FromMinutes(10);
        var cloud = new FakeCloud();
        using var net = new TestNet();
        var a = net.Start("alice", network: "office1", cloud: cloud, directoryInterval: slow);
        var c = net.Start("carol", network: "office1", cloud: cloud, internet: true, joinCloud: true, directoryInterval: slow);
        await TestNet.Sees(a, c);
        await Task.Delay(1500); // everyone has done the start-up fetch

        var d = net.Start("dave", network: "home", cloud: cloud, internet: true, joinCloud: true, directoryInterval: slow);
        await TestNet.WaitUntil(() => c.GetPeer(d.MyUid)?.Reach == PeerReach.Internet, "carol sees dave arrive");
        await TestNet.WaitUntil(() => a.GetPeer(d.MyUid)?.Reach == PeerReach.Internet, "alice (no internet) sees dave via carol");
        await TestNet.WaitUntil(() => d.GetPeer(a.MyUid)?.Reach == PeerReach.Office, "dave sees alice in the office");

        net.Stop(a); // alice shuts down: carol reports she left the office LAN
        await TestNet.WaitUntil(() => d.GetPeer(a.MyUid)?.Reach == PeerReach.Offline, "dave sees alice leave");

        net.Stop(d); // dave closes LanChat at home: goodbye marker
        await TestNet.WaitUntil(() => c.GetPeer(d.MyUid)?.Reach == PeerReach.Offline, "carol sees dave leave");
    }

    [Fact]
    public async Task Settings_are_told_when_the_file_store_is_found()
    {
        // The status went out when the node came online, before it had read cfg/f, and never again, so Settings
        // kept saying "no file storage set up" although files went through R2.
        var cloud = new FakeCloud();
        cloud.Set($"w/{cloud.Ws}/cfg/f", System.Text.Json.Nodes.JsonValue.Create("fake://files"));
        using var net = new TestNet(new FakeFileStore());
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        net.Start("carol", n => n.CloudChanged += () =>
        {
            if (n.GetCloudStatus() is { FileStore: true, FileStoreQuota: > 0 }) reported.TrySetResult();
        }, network: "office1", cloud: cloud, internet: true, joinCloud: true);
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Full_file_store_falls_back_to_firebase()
    {
        var cloud = new FakeCloud();
        var store = new FakeFileStore(quota: 100_000); // smaller than the file: the Worker would answer 507
        cloud.Set($"w/{cloud.Ws}/cfg/f", System.Text.Json.Nodes.JsonValue.Create("fake://files"));
        using var net = new TestNet(store);
        var c = net.Start("carol", network: "office1", cloud: cloud, internet: true, joinCloud: true);
        var d = net.Start("dave", network: "home", cloud: cloud, internet: true, joinCloud: true);
        await TestNet.WaitUntil(() => c.GetPeer(d.MyUid)?.Reach == PeerReach.Internet, "carol sees dave");
        await TestNet.WaitUntil(() => c.GetCloudStatus().FileStore, "file store configured");
        net.Stop(d);

        var conv = c.OpenDirect(d.MyUid);
        var src = Path.Combine(Path.GetTempPath(), "lanchat-full-" + Guid.NewGuid().ToString("N") + ".bin");
        var data = RandomNumberGenerator.GetBytes(400_000);
        await File.WriteAllBytesAsync(src, data);
        string file;
        try { file = await c.SendFileAsync(conv, src); }
        finally { File.Delete(src); }
        var blob = c.GetFileMeta(file)!.BlobId;
        await TestNet.WaitUntil(() => cloud.W($"blob/{blob}/m/done") is not null, "file uploaded", 30000);
        Assert.True(store.Refused > 0);
        Assert.Empty(store.Objects);
        Assert.NotNull(cloud.W($"blob/{blob}/c")); // chunks went into Firebase instead

        var d2 = net.Start("dave", network: "home", cloud: cloud, internet: true);
        await TestNet.WaitUntil(() => d2.GetMessages(conv).Single(m => m.Id == file).File?.Complete == true, "dave downloads it from Firebase", 30000);
        Assert.Equal(data, await File.ReadAllBytesAsync(d2.MaterializeFile(file)!));
    }
}
