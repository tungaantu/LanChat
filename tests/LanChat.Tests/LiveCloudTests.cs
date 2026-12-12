using System.Security.Cryptography;
using LanChat.Core.Cloud;
using LanChat.Core.Engine;

namespace LanChat.Tests;

/// <summary>
/// Same gateway scenario against a real Firebase Realtime Database. Opt-in:
/// set LANCHAT_LIVE_DB to the database URL. Uses a throwaway workspace and deletes it afterwards.
/// With LANCHAT_FILES_WORKSPACE (a workspace registered with the file store, e.g. testing\test-workspace.json)
/// it uses that workspace instead, and the file must travel through the real Cloudflare R2 file store.
/// </summary>
public class LiveCloudTests
{
    [Fact]
    public async Task Live_gateway_round_trip_through_firebase()
    {
        var url = Environment.GetEnvironmentVariable("LANCHAT_LIVE_DB");
        if (string.IsNullOrEmpty(url)) return;
        var registered = Environment.GetEnvironmentVariable("LANCHAT_FILES_WORKSPACE");
        var cfg = string.IsNullOrEmpty(registered) ? CloudConfig.Create(url, "live-test") : CloudConfig.FromFile(registered)!;
        var viaR2 = !string.IsNullOrEmpty(registered);
        using var db = new RtdbClient(cfg.DbUrl);
        if (viaR2) Assert.NotNull(await db.GetAsync($"w/{cfg.Ws}/cfg/f")); // set up by cloud\setup-files.ps1

        // The rules must refuse anything outside a workspace.
        var denied = await Assert.ThrowsAsync<RtdbException>(() => db.GetAsync("w", "shallow=true"));
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, denied.Status);

        try
        {
            using var net = new TestNet();
            var a = net.Start("alice", network: "office1", live: cfg);
            var c = net.Start("carol", network: "office1", internet: true, joinCloud: true, live: cfg);
            var d = net.Start("dave", network: "home", internet: true, joinCloud: true, live: cfg);
            await TestNet.Sees(a, c);
            await TestNet.WaitUntil(() => c.CloudOnline && d.CloudOnline, "gateways online", 30000);
            await TestNet.WaitUntil(() => a.GetPeer(d.MyUid)?.Reach == PeerReach.Internet, "directory through carol", 40000);

            var conv = a.OpenDirect(d.MyUid);
            var id = await a.SendTextAsync(conv, "hello through firebase");
            await TestNet.WaitUntil(() => d.GetMessages(conv).Any(m => m.Text == "hello through firebase"), "dave receives", 40000);
            await TestNet.WaitUntil(() => a.GetMessages(conv).Single(m => m.Id == id).Status == MsgStatus.Delivered, "receipt back", 40000);

            var src = Path.Combine(Path.GetTempPath(), "lanchat-live-" + Guid.NewGuid().ToString("N") + ".bin");
            var data = RandomNumberGenerator.GetBytes(600_000);
            await File.WriteAllBytesAsync(src, data);
            try
            {
                var f = await d.SendFileAsync(conv, src, "from home");
                var blob = d.GetFileMeta(f)!.BlobId;
                if (viaR2)
                {
                    Assert.True(d.GetCloudStatus().FileStore, "dave uses the file store");
                    await TestNet.WaitUntil(() => db.GetAsync($"w/{cfg.Ws}/blob/{blob}/m/r2").Result is not null, "file uploaded to R2", 60000);
                    Assert.Null(await db.GetAsync($"w/{cfg.Ws}/blob/{blob}/c", "shallow=true")); // no chunks in Firebase
                }
                await TestNet.WaitUntil(() => a.GetMessages(conv).SingleOrDefault(m => m.Id == f)?.File?.Complete == true, "file reaches alice via carol", 60000);
                Assert.Equal(data, await File.ReadAllBytesAsync(a.MaterializeFile(f)!));
                if (viaR2)
                {
                    // Alice (the only recipient) has it: the gateway removes it from R2 and Firebase.
                    await TestNet.WaitUntil(() => db.GetAsync($"w/{cfg.Ws}/blob/{blob}").Result is null, "cloud copy removed", 60000);
                    using var files = new WorkerFileStore(db.GetAsync($"w/{cfg.Ws}/cfg/f").Result!.GetValue<string>(), cfg.Ws, cfg.FilesToken);
                    Assert.Null(await files.GetRangeAsync(blob, 0, 16, CancellationToken.None));
                }
            }
            finally { File.Delete(src); }
        }
        finally
        {
            if (!viaR2) await db.DeleteAsync($"w/{cfg.Ws}");
            else // keep the registered workspace's settings, drop the test data
                foreach (var node in new[] { "in", "on", "lan", "bell", "card", "cv", "av", "blob", "bneed" })
                    await db.DeleteAsync($"w/{cfg.Ws}/{node}");
        }
    }
}
