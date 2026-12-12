using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace LanChat.Core.Cloud;

/// <summary>Minimal Firebase Realtime Database surface used by the internet sync.</summary>
public interface IRtdb : IDisposable
{
    /// <summary>Reads a node; <paramref name="query"/> is a raw REST query string such as <c>shallow=true</c>.</summary>
    Task<JsonNode?> GetAsync(string path, string? query = null, CancellationToken ct = default);

    /// <summary>Replaces a node and returns what the server stored (server values resolved).</summary>
    Task<JsonNode?> PutAsync(string path, JsonNode? value, CancellationToken ct = default);

    /// <summary>Multi-path update: keys may contain '/'; a null value deletes.</summary>
    Task PatchAsync(string path, JsonObject value, CancellationToken ct = default);

    Task DeleteAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Streams changes below <paramref name="path"/> until cancelled or the connection drops (then it throws).
    /// Callback: (event, relative path, data); event is "put", "patch" or "keep-alive".
    /// </summary>
    Task StreamAsync(string path, Action<string, string, JsonNode?> onEvent, CancellationToken ct);
}

public sealed class RtdbException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>REST + Server-Sent Events client (https://firebase.google.com/docs/reference/rest/database).</summary>
public sealed class RtdbClient : IRtdb
{
    private static readonly JsonObject ServerTimestamp = new() { [".sv"] = "timestamp" };
    public static JsonNode Now => ServerTimestamp.DeepClone();

    private readonly string _base;
    private readonly string _ns;
    private readonly HttpClient _http;
    private readonly HttpClient _stream;

    public RtdbClient(string dbUrl)
    {
        var u = new Uri(dbUrl);
        _base = u.GetLeftPart(UriPartial.Path).TrimEnd('/');
        _ns = u.Query.TrimStart('?'); // emulator: ?ns=project
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(45) };
        _stream = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) }, true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        foreach (var c in new[] { _http, _stream })
            c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LanChat", "1.1"));
    }

    private string Url(string path, string? query)
    {
        var q = string.Join("&", new[] { _ns, query }.Where(s => !string.IsNullOrEmpty(s)));
        return $"{_base}/{path.Trim('/')}.json" + (q.Length > 0 ? "?" + q : "");
    }

    private static async Task<string> Read(HttpResponseMessage resp, CancellationToken ct)
    {
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var msg = body.Length > 300 ? body[..300] : body;
            throw new RtdbException(resp.StatusCode, $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {msg}");
        }
        return body;
    }

    private static StringContent Body(JsonNode? v) =>
        new(v?.ToJsonString() ?? "null", Encoding.UTF8, "application/json");

    public async Task<JsonNode?> GetAsync(string path, string? query = null, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(Url(path, query), ct);
        return JsonNode.Parse(await Read(resp, ct));
    }

    public async Task<JsonNode?> PutAsync(string path, JsonNode? value, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsync(Url(path, null), Body(value), ct);
        return JsonNode.Parse(await Read(resp, ct));
    }

    public async Task PatchAsync(string path, JsonObject value, CancellationToken ct = default)
    {
        using var resp = await _http.PatchAsync(Url(path, "print=silent"), Body(value), ct);
        await Read(resp, ct);
    }

    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(Url(path, "print=silent"), ct);
        await Read(resp, ct);
    }

    public async Task StreamAsync(string path, Action<string, string, JsonNode?> onEvent, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Url(path, null));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var resp = await _stream.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) await Read(resp, ct);
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(s, Encoding.UTF8);

        string? ev = null;
        var data = new StringBuilder();
        while (true)
        {
            string? line;
            // The server sends a keep-alive every ~30 s; silence for longer means a dead connection.
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(TimeSpan.FromSeconds(80));
                try { line = await reader.ReadLineAsync(idle.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("internet sync stream went silent");
                }
            }
            if (line is null) throw new IOException("internet sync stream closed");

            if (line.Length == 0)
            {
                if (ev is not null)
                {
                    switch (ev)
                    {
                        case "put" or "patch":
                            var node = JsonNode.Parse(data.ToString());
                            onEvent(ev, node?["path"]?.GetValue<string>() ?? "/", node?["data"]);
                            break;
                        case "keep-alive":
                            onEvent(ev, "/", null);
                            break;
                        case "cancel":
                            throw new RtdbException(HttpStatusCode.Forbidden, "stream cancelled: permission denied");
                        case "auth_revoked":
                            throw new RtdbException(HttpStatusCode.Unauthorized, "stream auth revoked");
                    }
                }
                ev = null;
                data.Clear();
                continue;
            }
            if (line.StartsWith("event:", StringComparison.Ordinal)) ev = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal)) data.Append(line[5..].TrimStart());
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _stream.Dispose();
    }
}

/// <summary>
/// Testing aid (<c>LanChat.exe --no-internet</c>): behaves like a PC whose network has no internet access,
/// so several accounts on one PC can play "office PC without internet" next to a gateway.
/// </summary>
public sealed class NoInternetRtdb : IRtdb
{
    private static Exception Fail() => new HttpRequestException("No internet (simulated by --no-internet)");

    public Task<JsonNode?> GetAsync(string path, string? query = null, CancellationToken ct = default) => Task.FromException<JsonNode?>(Fail());
    public Task<JsonNode?> PutAsync(string path, JsonNode? value, CancellationToken ct = default) => Task.FromException<JsonNode?>(Fail());
    public Task PatchAsync(string path, JsonObject value, CancellationToken ct = default) => Task.FromException(Fail());
    public Task DeleteAsync(string path, CancellationToken ct = default) => Task.FromException(Fail());
    public Task StreamAsync(string path, Action<string, string, JsonNode?> onEvent, CancellationToken ct) => Task.FromException(Fail());
    public void Dispose() { }
}
