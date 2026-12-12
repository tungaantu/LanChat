using System.Net;
using System.Security.Cryptography;
using LanChat.Core.Cloud;

namespace LanChat.Tests;

/// <summary>
/// Opt-in tests against the real Worker code (cloud/files-worker), either under <c>wrangler dev</c> or deployed:
///   LANCHAT_FILES_URL        e.g. http://127.0.0.1:8787 or https://lanchat-files.&lt;account&gt;.workers.dev
///   LANCHAT_FILES_WORKSPACE  workspace json registered with that Worker (e.g. testing\test-workspace.json)
///   LANCHAT_FILES_QUOTA      set when the Worker runs with a small QUOTA_BYTES (wrangler dev --var), to test the cap
/// </summary>
public class FileStoreWorkerTests
{
    private static (WorkerFileStore Store, CloudConfig Cfg)? Connect(string? token = null)
    {
        var url = Environment.GetEnvironmentVariable("LANCHAT_FILES_URL");
        var ws = Environment.GetEnvironmentVariable("LANCHAT_FILES_WORKSPACE");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(ws)) return null;
        var cfg = CloudConfig.FromFile(ws) ?? throw new InvalidOperationException("bad workspace file " + ws);
        return (new WorkerFileStore(url, cfg.Ws, token ?? cfg.FilesToken), cfg);
    }

    [Fact]
    public async Task Worker_stores_serves_ranges_and_deletes()
    {
        if (Connect() is not var (store, _)) return;
        using var _ = store;
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var data = RandomNumberGenerator.GetBytes(1_100_000);
        await store.PutAsync(id, () => new MemoryStream(data), data.Length, 1, CancellationToken.None);
        try
        {
            var mid = await store.GetRangeAsync(id, 270_000, 300_000, CancellationToken.None);
            Assert.Equal(data.AsSpan(270_000, 300_000).ToArray(), mid);
            var tail = await store.GetRangeAsync(id, data.Length - 1000, 5000, CancellationToken.None); // past the end: clipped
            Assert.Equal(data.AsSpan(data.Length - 1000).ToArray(), tail);
            var usage = await store.UsageAsync(CancellationToken.None);
            Assert.True(usage.Used >= data.Length && usage.Quota > 0 && usage.Count >= 1);
        }
        finally
        {
            await store.DeleteAsync(id, CancellationToken.None);
        }
        Assert.Null(await store.GetRangeAsync(id, 0, 10, CancellationToken.None));
        await store.DeleteAsync(id, CancellationToken.None); // deleting twice is fine
    }

    [Fact]
    public async Task Worker_rejects_wrong_token()
    {
        if (Connect("00" + new string('1', 62)) is not var (store, _)) return;
        using var _ = store;
        var ex = await Assert.ThrowsAsync<FileStoreException>(() => store.UsageAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, ex.Status);
    }

    [Fact]
    public async Task Worker_enforces_the_storage_cap()
    {
        if (!long.TryParse(Environment.GetEnvironmentVariable("LANCHAT_FILES_QUOTA"), out var quota)) return;
        if (Connect() is not var (store, _)) return;
        using var _ = store;
        var a = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var b = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var first = new byte[quota * 2 / 3];
        await store.PutAsync(a, () => new MemoryStream(first), first.Length, 1, CancellationToken.None);
        try
        {
            // Together they would pass the cap: refused, nothing stored.
            await Assert.ThrowsAsync<FileStoreFullException>(() =>
                store.PutAsync(b, () => new MemoryStream(first), first.Length, 1, CancellationToken.None));
            Assert.Null(await store.GetRangeAsync(b, 0, 10, CancellationToken.None));
            // Re-uploading the same object does not count twice.
            await store.PutAsync(a, () => new MemoryStream(first), first.Length, 1, CancellationToken.None);
        }
        finally
        {
            await store.DeleteAsync(a, CancellationToken.None);
        }
        // Space is free again after the delete.
        await store.PutAsync(b, () => new MemoryStream(first), first.Length, 1, CancellationToken.None);
        await store.DeleteAsync(b, CancellationToken.None);
    }
}
