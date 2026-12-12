using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LanChat.Core.Crypto;

namespace LanChat.Core.Cloud;

/// <summary>
/// An internet-sync workspace: a Firebase Realtime Database URL plus a random secret.
/// The secret never appears in the database; it derives (a) the unguessable path the
/// workspace lives under and (b) the AES key that every stored value is encrypted with.
/// Invite code format: <c>LCC1.</c> + base64url(JSON {u, s, n}).
/// </summary>
public sealed class CloudConfig
{
    public const string InvitePrefix = "LCC1.";

    public string DbUrl { get; }
    public string Secret { get; }
    public string Name { get; }

    /// <summary>Path segment of the workspace: 32 hex chars derived from the secret.</summary>
    public string Ws { get; }

    /// <summary>AES-256-GCM key for values stored in the workspace.</summary>
    internal byte[] Key { get; }

    /// <summary>Bearer token for the workspace's file store (the Worker keeps only its SHA-256).</summary>
    public string FilesToken { get; }

    private CloudConfig(string dbUrl, string secret, string name)
    {
        DbUrl = dbUrl.TrimEnd('/');
        Secret = secret;
        Name = string.IsNullOrWhiteSpace(name) ? "Office" : name.Trim();
        var raw = Encoding.UTF8.GetBytes(secret);
        Ws = Convert.ToHexStringLower(CryptoUtil.Hkdf(raw, 16, null, "lanchat-cloud-path"));
        Key = CryptoUtil.Hkdf(raw, 32, null, "lanchat-cloud-data");
        FilesToken = Convert.ToHexStringLower(CryptoUtil.Hkdf(raw, 32, null, "lanchat-files-auth"));
    }

    /// <summary>File store address published in the workspace (cfg/f): HTTPS, or loopback HTTP for tests.</summary>
    public static bool IsAllowedFilesUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Query.Length == 0 &&
        (u.Scheme == "https" || u.Scheme == "http" && u.IsLoopback || u.Scheme == "fake");

    public static string NewSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static CloudConfig Create(string dbUrl, string name, string? secret = null)
    {
        if (!IsAllowedUrl(dbUrl)) throw new ArgumentException("Not a Firebase Realtime Database URL: " + dbUrl);
        return new CloudConfig(dbUrl, secret ?? NewSecret(), name);
    }

    /// <summary>Only Firebase-hosted databases (or a local emulator) are accepted, so an invite
    /// passed around the LAN cannot point the app at an arbitrary server.</summary>
    public static bool IsAllowedUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme == "http" && u.IsLoopback) return true;
        return u.Scheme == "https" &&
               (u.Host.EndsWith(".firebaseio.com", StringComparison.OrdinalIgnoreCase) ||
                u.Host.EndsWith(".firebasedatabase.app", StringComparison.OrdinalIgnoreCase));
    }

    public string ToInvite()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["u"] = DbUrl, ["s"] = Secret, ["n"] = Name });
        return InvitePrefix + Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static CloudConfig? FromInvite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        code = new string(code.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (!code.StartsWith(InvitePrefix, StringComparison.Ordinal)) return null;
        try
        {
            var b64 = code[InvitePrefix.Length..].Replace('-', '+').Replace('_', '/');
            b64 += new string('=', (4 - b64.Length % 4) % 4);
            var d = JsonSerializer.Deserialize<Dictionary<string, string>>(Convert.FromBase64String(b64));
            if (d is null || !d.TryGetValue("u", out var u) || !d.TryGetValue("s", out var s)) return null;
            if (!IsAllowedUrl(u) || s.Length < 16) return null;
            return new CloudConfig(u, s, d.GetValueOrDefault("n") ?? "Office");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Reads <c>{"invite": "LCC1..."}</c> or <c>{"url": ..., "secret": ..., "name": ...}</c>.</summary>
    public static CloudConfig? FromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.TryGetProperty("invite", out var inv)) return FromInvite(inv.GetString());
            if (root.TryGetProperty("url", out var url) && root.TryGetProperty("secret", out var sec) &&
                IsAllowedUrl(url.GetString()) && sec.GetString() is { Length: >= 16 } s)
                return new CloudConfig(url.GetString()!, s, root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");
        }
        catch
        {
            // ignore malformed file
        }
        return null;
    }

    // ───────────── value encryption ─────────────

    private static readonly byte[] Aad = "lanchat-cloud-v1"u8.ToArray();

    internal string Seal(ReadOnlySpan<byte> plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ct = CryptoUtil.Seal(Key, nonce, plain, Aad);
        var all = new byte[12 + ct.Length];
        nonce.CopyTo(all, 0);
        ct.CopyTo(all, 12);
        return Convert.ToBase64String(all);
    }

    internal byte[]? Open(string? sealedB64)
    {
        if (string.IsNullOrEmpty(sealedB64)) return null;
        try
        {
            var all = Convert.FromBase64String(sealedB64);
            if (all.Length < 12 + CryptoUtil.TagSize) return null;
            return CryptoUtil.Open(Key, all.AsSpan(0, 12), all.AsSpan(12), Aad);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
