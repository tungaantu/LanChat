using System.Security.Cryptography;
using LanChat.Core.Engine;

namespace LanChat.Tests;

public class DeliveryTests
{
    private static MessageView? Find(ChatNode n, string conv, string text) =>
        n.GetMessages(conv).FirstOrDefault(m => m.Text == text);

    [Fact]
    public async Task Direct_message_is_delivered_and_ticks_turn_blue_when_read()
    {
        using var net = new TestNet();
        var a = net.Start("alice");
        var b = net.Start("bob");
        await TestNet.Sees(a, b);

        var conv = a.OpenDirect(b.MyUid);
        var id = await a.SendTextAsync(conv, "hi bob");

        await TestNet.WaitUntil(() => Find(b, conv, "hi bob") is not null, "bob receives");
        await TestNet.WaitUntil(() => a.GetMessages(conv).Single(m => m.Id == id).Status == MsgStatus.Delivered, "double tick");

        b.MarkRead(conv);
        await TestNet.WaitUntil(() => a.GetMessages(conv).Single(m => m.Id == id).Status == MsgStatus.Read, "blue tick");

        // Reply + reaction + edit round-trip
        await b.SendTextAsync(conv, "hello alice", replyTo: id);
        await TestNet.WaitUntil(() => Find(a, conv, "hello alice")?.ReplyText == "hi bob", "reply preview");
        await b.ReactAsync(id, "👍");
        await TestNet.WaitUntil(() => a.GetMessages(conv).Single(m => m.Id == id).Reactions.Any(r => r.Emoji == "👍"), "reaction");
        await a.EditAsync(id, "hi bob (edited)");
        await TestNet.WaitUntil(() => b.GetMessages(conv).Single(m => m.Id == id) is { Edited: true, Text: "hi bob (edited)" }, "edit");
    }

    [Fact]
    public async Task Group_message_reaches_offline_member_via_another_member_after_sender_leaves()
    {
        using var net = new TestNet();
        var a = net.Start("alice");
        var b = net.Start("bob");
        var c = net.Start("carol");
        await TestNet.Sees(a, b);
        await TestNet.Sees(a, c);

        var g = await a.CreateGroupAsync("Team", "desc", null, [b.MyUid, c.MyUid]);
        await TestNet.WaitUntil(() => c.GetConversation(g)?.MemberCount == 3, "carol learns group");

        net.Stop(c); // carol goes offline
        await TestNet.WaitUntil(() => !a.IsOnline(c.MyUid), "carol offline");

        await a.SendTextAsync(g, "meeting at 3");
        await TestNet.WaitUntil(() => Find(b, g, "meeting at 3") is not null, "bob receives");

        net.Stop(a); // sender goes offline before carol returns

        var c2 = net.Start("carol");
        await TestNet.WaitUntil(() => Find(c2, g, "meeting at 3") is not null, "carol gets it from bob", 30000);
        Assert.Equal("alice", Find(c2, g, "meeting at 3")!.AuthorName);
    }

    [Fact]
    public async Task Direct_message_is_stored_and_forwarded_by_a_relay()
    {
        using var net = new TestNet();
        var a = net.Start("alice");
        var b = net.Start("bob");
        var r = net.Start("relay", n => n.UpdateSettings(s => s.RelayMode = true));
        await TestNet.Sees(a, b);
        await TestNet.Sees(a, r);
        await TestNet.Sees(b, r);
        var conv = a.OpenDirect(b.MyUid);

        net.Stop(b);
        await TestNet.WaitUntil(() => !a.IsOnline(b.MyUid), "bob offline");

        await a.SendTextAsync(conv, "are you there?");
        await TestNet.WaitUntil(() => r.RelayUsage().Items > 0, "relay holds the item");
        net.Stop(a);

        var b2 = net.Start("bob");
        await TestNet.WaitUntil(() => Find(b2, conv, "are you there?") is not null, "bob gets it from relay", 30000);
        await TestNet.WaitUntil(() => r.RelayUsage().Items == 0, "relay deletes after delivery");
    }

    [Fact]
    public async Task Delete_for_everyone_purges_content_even_for_members_who_were_offline()
    {
        using var net = new TestNet();
        var a = net.Start("alice");
        var b = net.Start("bob");
        var c = net.Start("carol");
        await TestNet.Sees(a, b);
        await TestNet.Sees(a, c);
        var g = await a.CreateGroupAsync("Team", null, null, [b.MyUid, c.MyUid]);
        await TestNet.WaitUntil(() => c.GetConversation(g)?.MemberCount == 3, "carol learns group");

        net.Stop(c);
        await TestNet.WaitUntil(() => !a.IsOnline(c.MyUid), "carol offline");

        var id = await a.SendTextAsync(g, "oops, secret");
        await TestNet.WaitUntil(() => Find(b, g, "oops, secret") is not null, "bob receives");
        await a.DeleteForEveryoneAsync(id);
        await TestNet.WaitUntil(() => b.GetMessages(g).Single(m => m.Id == id) is { Deleted: true, Text: null }, "bob sees deleted");

        net.Stop(a);
        var c2 = net.Start("carol");
        // Carol has caught up when Alice's 3 events (create, message, delete) are contiguous in her log.
        await TestNet.WaitUntil(() => c2.Db.GetVV(g).GetValueOrDefault(a.MyUid) >= 3, "carol syncs from bob", 30000);
        Assert.DoesNotContain(c2.GetMessages(g), m => m.Text == "oops, secret");
        Assert.Null(c2.Db.GetEvent(id)?.Ev.Body); // only the redacted header ever reached carol
    }

    [Fact]
    public async Task File_is_transferred_encrypted_and_verified()
    {
        using var net = new TestNet();
        var a = net.Start("alice");
        var b = net.Start("bob");
        await TestNet.Sees(a, b);
        var conv = a.OpenDirect(b.MyUid);

        var src = Path.Combine(Path.GetTempPath(), "lanchat-file-" + Guid.NewGuid().ToString("N") + ".bin");
        var data = RandomNumberGenerator.GetBytes(1_500_000); // 6 chunks
        await File.WriteAllBytesAsync(src, data);
        try
        {
            var id = await a.SendFileAsync(conv, src, "the report");
            await TestNet.WaitUntil(() => b.GetMessages(conv).SingleOrDefault(m => m.Id == id)?.File?.Complete == true, "download completes", 30000);
            var path = b.MaterializeFile(id)!;
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
            Assert.Equal("the report", b.GetMessages(conv).Single(m => m.Id == id).Text);
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public async Task Downloaded_files_go_to_the_downloads_folder_once_with_unique_names()
    {
        using var net = new TestNet();
        var a = net.Start("alice");
        var b = net.Start("bob");
        await TestNet.Sees(a, b);
        var conv = a.OpenDirect(b.MyUid);
        var dir = Path.Combine(Path.GetTempPath(), "lanchat-dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var src = Path.Combine(dir, "Budget 2027.xlsx");
            var data = RandomNumberGenerator.GetBytes(300_000);
            await File.WriteAllBytesAsync(src, data);
            var first = await a.SendFileAsync(conv, src);
            var second = await a.SendFileAsync(conv, src); // same name again
            await TestNet.WaitUntil(() => b.GetMessages(conv).Count(m => m.File?.Complete == true) == 2, "both arrive", 30000);

            Assert.Null(b.GetSavedCopy(first));
            var p1 = b.SaveToDownloads(first)!;
            var p2 = b.SaveToDownloads(second)!;
            Assert.Equal(Path.Combine(b.DownloadsDir, "Budget 2027.xlsx"), p1);
            Assert.Equal(Path.Combine(b.DownloadsDir, "Budget 2027 (2).xlsx"), p2);
            Assert.Equal(data, await File.ReadAllBytesAsync(p1));
            Assert.Equal(data, await File.ReadAllBytesAsync(p2));

            // Downloading again returns the same copy, including changes made to it in another app.
            await File.WriteAllTextAsync(p1, "edited in Excel");
            Assert.Equal(p1, b.SaveToDownloads(first));
            Assert.Equal(p1, b.GetSavedCopy(first));
            Assert.Equal("edited in Excel", await File.ReadAllTextAsync(p1));

            // Moved away: the next download makes a fresh copy.
            File.Delete(p2);
            Assert.Null(b.GetSavedCopy(second));
            Assert.Equal(p2, b.SaveToDownloads(second));

            // A chosen folder wins over Downloads\LanChat.
            b.UpdateSettings(s => s.DownloadFolder = dir);
            Assert.Equal(dir, b.DownloadsDir);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task New_member_sees_messages_after_joining_but_not_history()
    {
        using var net = new TestNet();
        var a = net.Start("alice");
        var b = net.Start("bob");
        var c = net.Start("carol");
        await TestNet.Sees(a, b);
        await TestNet.Sees(a, c);

        var g = await a.CreateGroupAsync("Team", null, null, [b.MyUid]);
        await a.SendTextAsync(g, "before carol");
        await TestNet.WaitUntil(() => Find(b, g, "before carol") is not null, "bob receives");

        await a.AddMembersAsync(g, [c.MyUid]);
        await TestNet.WaitUntil(() => c.GetConversation(g)?.MemberCount == 3, "carol joins");
        await b.SendTextAsync(g, "welcome carol");
        await TestNet.WaitUntil(() => Find(c, g, "welcome carol") is not null, "carol receives new message");
        Assert.Null(Find(c, g, "before carol"));

        // Removal: carol can no longer read new messages.
        await a.RemoveMemberAsync(g, c.MyUid);
        await TestNet.WaitUntil(() => c.GetConversation(g)?.Left == true, "carol removed");
        await a.SendTextAsync(g, "after carol");
        await TestNet.WaitUntil(() => Find(b, g, "after carol") is not null, "bob receives");
        await Task.Delay(1500);
        Assert.Null(Find(c, g, "after carol"));
    }
}
