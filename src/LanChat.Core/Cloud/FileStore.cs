using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace LanChat.Core.Cloud;

/// <summary>
/// Object storage for files sent through the internet sync (Cloudflare R2 behind the LanChat Worker,
/// see cloud/files-worker). Objects are the already-encrypted blob files, so the store only sees ciphertext.
/// </summary>
public interface IFileStore : IDisposable
{
    /// <summary>Stores <paramref name="length"/> bytes from <paramref name="open"/>.
    /// Throws <see cref="FileStoreFullException"/> when the store will not take it (quota, size or daily limit).</summary>
    Task PutAsync(string id, Func<Stream> open, long length, int ttlDays, CancellationToken ct);

    /// <summary>Reads <paramref name="length"/> bytes at <paramref name="offset"/>; null when the object is gone.</summary>
    Task<byte[]?> GetRangeAsync(string id, long offset, int length, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    Task<FileStoreUsage> UsageAsync(CancellationToken ct);
}

public sealed record FileStoreUsage(long Used, long Quota, int Count);

/// <summary>The store refused to take a file (storage cap, file size or daily limit); use another path.</summary>
public sealed class FileStoreFullException(string message) : Exception(message);

public sealed class FileStoreException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>Client of the LanChat Worker: <c>{base}/v1/{ws}/{id}</c> with a bearer token derived from the workspace secret.</summary>
public sealed class WorkerFileStore : IFileStore
{
    private readonly string _base;
    private readonly string _token;
    private readonly HttpClient _http;

    public WorkerFileStore(string baseUrl, string ws, string token, HttpMessageHandler? handler = null)
    {
        _base = $"{baseUrl.TrimEnd('/')}/v1/{ws}/";
        _token = token;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromMinutes(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LanChat/1.2");
    }

    private HttpRequestMessage Req(HttpMethod method, string rel)
    {
        var r = new HttpRequestMessage(method, _base + rel);
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return r;
    }

    private static async Task<Exception> Fail(HttpResponseMessage res, string what, CancellationToken ct)
    {
        var body = "";
        try { body = await res.Content.ReadAsStringAsync(ct); } catch { /* ignore */ }
        var msg = $"file store {what}: HTTP {(int)res.StatusCode} {body}".Trim();
        return res.StatusCode is HttpStatusCode.InsufficientStorage or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.TooManyRequests
            ? new FileStoreFullException(msg)
            : new FileStoreException(res.StatusCode, msg);
    }

    public async Task PutAsync(string id, Func<Stream> open, long length, int ttlDays, CancellationToken ct)
    {
        await using var s = open();
        using var req = Req(HttpMethod.Put, id);
        req.Content = new StreamContent(s, 1 << 16);
        req.Content.Headers.ContentLength = length;
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        req.Headers.Add("X-Ttl-Days", ttlDays.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw await Fail(res, "upload", ct);
    }

    public async Task<byte[]?> GetRangeAsync(string id, long offset, int length, CancellationToken ct)
    {
        using var req = Req(HttpMethod.Get, id);
        req.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode) throw await Fail(res, "download", ct);
        var data = await res.Content.ReadAsByteArrayAsync(ct);
        if (res.StatusCode == HttpStatusCode.OK && offset > 0) // server ignored the range
            data = data.Length > offset ? data.AsSpan((int)offset, (int)Math.Min(length, data.Length - offset)).ToArray() : [];
        return data;
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        using var req = Req(HttpMethod.Delete, id);
        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode && res.StatusCode != HttpStatusCode.NotFound) throw await Fail(res, "delete", ct);
    }

    public async Task<FileStoreUsage> UsageAsync(CancellationToken ct)
    {
        using var req = Req(HttpMethod.Get, "usage");
        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw await Fail(res, "usage", ct);
        var j = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        return new FileStoreUsage(j?["used"]?.GetValue<long>() ?? 0, j?["quota"]?.GetValue<long>() ?? 0, j?["count"]?.GetValue<int>() ?? 0);
    }

    public void Dispose() => _http.Dispose();
}
