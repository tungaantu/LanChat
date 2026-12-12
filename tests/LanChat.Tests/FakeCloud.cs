using System.Net;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using LanChat.Core.Cloud;
using LanChat.Core.Util;

namespace LanChat.Tests;

/// <summary>
/// In-memory stand-in for a Firebase Realtime Database with the REST semantics LanChat relies on:
/// nulls delete, empty objects vanish, server timestamps, multi-path PATCH, shallow reads,
/// orderBy/endAt on "t", and "put" stream events.
/// </summary>
public sealed class FakeCloud
{
    private readonly JsonObject _root = new();
    private readonly object _gate = new();
    private readonly List<(string Path, Channel<int> Ch)> _subs = [];

    public CloudConfig Config { get; } = CloudConfig.Create("http://127.0.0.1:9/", "Test office");
    public string Invite => Config.ToInvite();
    public string Ws => Config.Ws;
    public int Requests;

    private static string[] Split(string path) => path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    public JsonNode? Get(string path)
    {
        lock (_gate)
        {
            JsonNode? cur = _root;
            foreach (var p in Split(path))
            {
                if (cur is not JsonObject o || !o.TryGetPropertyValue(p, out cur)) return null;
            }
            return cur?.DeepClone();
        }
    }

    /// <summary>Workspace-relative read for assertions.</summary>
    public JsonNode? W(string rel) => Get($"w/{Ws}/{rel}");

    private static JsonNode? Resolve(JsonNode? v)
    {
        if (v is JsonObject o)
        {
            if (o.Count == 1 && o[".sv"]?.GetValue<string>() == "timestamp") return JsonValue.Create(Ids.NowMs());
            var copy = new JsonObject();
            foreach (var (k, child) in o)
                if (Resolve(child) is { } r) copy[k] = r;
            return copy.Count == 0 ? null : copy;
        }
        return v?.DeepClone();
    }

    private void SetLocked(string path, JsonNode? value)
    {
        var parts = Split(path);
        value = Resolve(value);
        if (parts.Length == 0) throw new InvalidOperationException("root write");
        var cur = _root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (cur[parts[i]] is not JsonObject next)
            {
                if (value is null) return;
                next = new JsonObject();
                cur[parts[i]] = next;
            }
            cur = next;
        }
        if (value is null) cur.Remove(parts[^1]);
        else cur[parts[^1]] = value;
        Prune(_root, parts, 0);
    }

    private static void Prune(JsonObject o, string[] parts, int idx)
    {
        if (idx >= parts.Length || o[parts[idx]] is not JsonObject child) return;
        Prune(child, parts, idx + 1);
        if (child.Count == 0) o.Remove(parts[idx]);
    }

    private void Notify(IEnumerable<string> paths)
    {
        var list = paths.Select(p => "/" + p.Trim('/')).ToList();
        lock (_subs)
            foreach (var (sp, ch) in _subs)
            {
                var s = "/" + sp.Trim('/');
                if (list.Any(p => p.StartsWith(s, StringComparison.Ordinal) || s.StartsWith(p, StringComparison.Ordinal)))
                    ch.Writer.TryWrite(1);
            }
    }

    public void Set(string path, JsonNode? value)
    {
        lock (_gate) SetLocked(path, value);
        Notify([path]);
    }

    public void Patch(string path, JsonObject value)
    {
        var paths = new List<string>();
        lock (_gate)
            foreach (var (k, v) in value)
            {
                var full = path.TrimEnd('/') + "/" + k;
                SetLocked(full, v);
                paths.Add(full);
            }
        Notify(paths);
    }

    public JsonNode? Query(string path, string? query)
    {
        var node = Get(path);
        if (string.IsNullOrEmpty(query) || node is not JsonObject o) return node;
        var q = query.Split('&').Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => x.Length > 1 ? Uri.UnescapeDataString(x[1]) : "");
        if (q.ContainsKey("shallow"))
        {
            var r = new JsonObject();
            foreach (var (k, _) in o) r[k] = true;
            return r;
        }
        if (q.TryGetValue("orderBy", out var by) && by == "\"t\"" && q.TryGetValue("endAt", out var end) && long.TryParse(end, out var max))
        {
            var r = new JsonObject();
            foreach (var (k, v) in o)
                if (v?["t"] is JsonValue tv && tv.GetValue<long>() <= max) r[k] = v.DeepClone();
            return r;
        }
        return node;
    }

    internal Channel<int> Subscribe(string path)
    {
        var ch = Channel.CreateUnbounded<int>();
        lock (_subs) _subs.Add((path, ch));
        return ch;
    }

    internal void Unsubscribe(Channel<int> ch)
    {
        lock (_subs) _subs.RemoveAll(s => s.Ch == ch);
    }
}

/// <summary>One PC's connection to the fake cloud; <paramref name="internet"/> switches its internet on and off.</summary>
public sealed class FakeRtdb(FakeCloud cloud, Func<bool> internet) : IRtdb
{
    private async Task Check(CancellationToken ct)
    {
        await Task.Delay(5, ct);
        Interlocked.Increment(ref cloud.Requests);
        if (!internet()) throw new HttpRequestException("No such host is known.", null, HttpStatusCode.ServiceUnavailable);
    }

    public async Task<JsonNode?> GetAsync(string path, string? query = null, CancellationToken ct = default)
    {
        await Check(ct);
        return cloud.Query(path, query);
    }

    public async Task<JsonNode?> PutAsync(string path, JsonNode? value, CancellationToken ct = default)
    {
        await Check(ct);
        cloud.Set(path, value);
        return cloud.Get(path);
    }

    public async Task PatchAsync(string path, JsonObject value, CancellationToken ct = default)
    {
        await Check(ct);
        cloud.Patch(path, value);
    }

    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        await Check(ct);
        cloud.Set(path, null);
    }

    public async Task StreamAsync(string path, Action<string, string, JsonNode?> onEvent, CancellationToken ct)
    {
        await Check(ct);
        var ch = cloud.Subscribe(path);
        try
        {
            onEvent("put", "/", cloud.Get(path));
            while (true)
            {
                if (!internet()) throw new IOException("connection reset");
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tick.CancelAfter(200);
                try { await ch.Reader.WaitToReadAsync(tick.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
                var any = false;
                while (ch.Reader.TryRead(out _)) any = true;
                if (any) onEvent("put", "/", cloud.Get(path));
            }
        }
        finally
        {
            cloud.Unsubscribe(ch);
        }
    }

    public void Dispose() { }
}

/// <summary>Real database client behind a simulated internet switch.</summary>
public sealed class GatedRtdb(IRtdb inner, Func<bool> internet) : IRtdb
{
    private void Check()
    {
        if (!internet()) throw new HttpRequestException("No such host is known.");
    }

    public Task<System.Text.Json.Nodes.JsonNode?> GetAsync(string path, string? query = null, CancellationToken ct = default) { Check(); return inner.GetAsync(path, query, ct); }
    public Task<System.Text.Json.Nodes.JsonNode?> PutAsync(string path, System.Text.Json.Nodes.JsonNode? value, CancellationToken ct = default) { Check(); return inner.PutAsync(path, value, ct); }
    public Task PatchAsync(string path, System.Text.Json.Nodes.JsonObject value, CancellationToken ct = default) { Check(); return inner.PatchAsync(path, value, ct); }
    public Task DeleteAsync(string path, CancellationToken ct = default) { Check(); return inner.DeleteAsync(path, ct); }
    public Task StreamAsync(string path, Action<string, string, System.Text.Json.Nodes.JsonNode?> onEvent, CancellationToken ct) { Check(); return inner.StreamAsync(path, onEvent, ct); }
    public void Dispose() => inner.Dispose();
}

/// <summary>In-memory stand-in for the LanChat Worker + R2 (quota, ranged reads, deletes).</summary>
public sealed class FakeFileStore(long quota = 5_000_000_000)
{
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Objects = new();
    public long Quota { get; set; } = quota;
    public int Puts, Gets, Deletes, Refused;
    public long Used => Objects.Values.Sum(v => (long)v.Length);

    public IFileStore Client(Func<bool> internet) => new Conn(this, internet);

    private sealed class Conn(FakeFileStore s, Func<bool> internet) : IFileStore
    {
        private async Task Check(CancellationToken ct)
        {
            await Task.Delay(5, ct);
            if (!internet()) throw new HttpRequestException("No such host is known.");
        }

        public async Task PutAsync(string id, Func<Stream> open, long length, int ttlDays, CancellationToken ct)
        {
            await Check(ct);
            lock (s)
            {
                var others = s.Objects.Where(kv => kv.Key != id).Sum(kv => (long)kv.Value.Length);
                if (others + length > s.Quota) { s.Refused++; throw new FileStoreFullException("storage full"); }
            }
            using var src = open();
            using var ms = new MemoryStream();
            await src.CopyToAsync(ms, ct);
            if (ms.Length != length) throw new IOException("length mismatch");
            s.Objects[id] = ms.ToArray();
            Interlocked.Increment(ref s.Puts);
        }

        public async Task<byte[]?> GetRangeAsync(string id, long offset, int length, CancellationToken ct)
        {
            await Check(ct);
            Interlocked.Increment(ref s.Gets);
            if (!s.Objects.TryGetValue(id, out var d)) return null;
            if (offset >= d.Length) return [];
            return d.AsSpan((int)offset, (int)Math.Min(length, d.Length - offset)).ToArray();
        }

        public async Task DeleteAsync(string id, CancellationToken ct)
        {
            await Check(ct);
            if (s.Objects.TryRemove(id, out _)) Interlocked.Increment(ref s.Deletes);
        }

        public async Task<FileStoreUsage> UsageAsync(CancellationToken ct)
        {
            await Check(ct);
            return new FileStoreUsage(s.Used, s.Quota, s.Objects.Count);
        }

        public void Dispose() { }
    }
}
