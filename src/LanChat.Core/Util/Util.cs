using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanChat.Core.Util;

public static class Ids
{
    /// <summary>16 random bytes, lowercase hex (32 chars).</summary>
    public static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static bool IsHexId(string? s) =>
        s is { Length: 32 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public static class Json
{
    public static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Opts);
    public static string Str<T>(T value) => JsonSerializer.Serialize(value, Opts);

    public static T? Parse<T>(ReadOnlySpan<byte> utf8)
    {
        try { return JsonSerializer.Deserialize<T>(utf8, Opts); }
        catch (JsonException) { return default; }
    }

    public static T? Parse<T>(string? s)
    {
        if (string.IsNullOrEmpty(s)) return default;
        try { return JsonSerializer.Deserialize<T>(s, Opts); }
        catch (JsonException) { return default; }
    }
}

/// <summary>
/// Hybrid Logical Clock: wall-clock-like milliseconds that never go backwards and
/// always exceed any timestamp we have observed, so replies never sort before originals
/// even when PCs have skewed clocks.
/// </summary>
public sealed class Hlc
{
    private readonly object _gate = new();
    private long _last;

    public long Now()
    {
        lock (_gate)
        {
            _last = Math.Max(Ids.NowMs(), _last + 1);
            return _last;
        }
    }

    public void Observe(long ts)
    {
        // Ignore absurd clocks (more than one day in the future) to avoid poisoning.
        if (ts > Ids.NowMs() + TimeSpan.FromDays(1).TotalMilliseconds) return;
        lock (_gate) if (ts > _last) _last = ts;
    }
}

/// <summary>Length-prefixed canonical byte builder for signatures (no delimiter ambiguity).</summary>
public sealed class SigBuilder
{
    private readonly MemoryStream _ms = new();

    public SigBuilder(string domain) => Add(domain);

    public SigBuilder Add(string? s) => Add(s is null ? [] : Encoding.UTF8.GetBytes(s));

    public SigBuilder Add(long v)
    {
        Span<byte> b = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(b, v);
        _ms.WriteByte(0xFE);
        _ms.Write(b);
        return this;
    }

    public SigBuilder Add(byte[]? data)
    {
        data ??= [];
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        _ms.Write(len);
        _ms.Write(data);
        return this;
    }

    public byte[] Build() => _ms.ToArray();
}

public static class Log
{
    private static readonly object Gate = new();
    private static string? _path;

    public static void Init(string dir)
    {
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "lanchat.log");
        try
        {
            var fi = new FileInfo(_path);
            if (fi.Exists && fi.Length > 5 * 1024 * 1024)
                File.Move(_path, Path.Combine(dir, "lanchat.old.log"), true);
        }
        catch { /* ignore */ }
    }

    public static void Info(string msg) => Write("INF", msg);
    public static void Warn(string msg) => Write("WRN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERR", ex is null ? msg : $"{msg}: {ex}");

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}";
        System.Diagnostics.Debug.WriteLine(line);
        if (_path is null) return;
        lock (Gate)
        {
            try { File.AppendAllText(_path, line + Environment.NewLine); } catch { /* ignore */ }
        }
    }
}

/// <summary>Fire-and-forget helper that logs failures instead of crashing.</summary>
public static class Bg
{
    public static void Run(Func<Task> work, string what)
    {
        _ = Task.Run(async () =>
        {
            try { await work().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { Log.Error(what, ex); }
        });
    }
}
