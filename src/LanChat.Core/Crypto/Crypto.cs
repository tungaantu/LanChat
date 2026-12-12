using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LanChat.Core.Util;

namespace LanChat.Core.Crypto;

public static class CryptoUtil
{
    public const int TagSize = 16;

    public static byte[] Sha256(ReadOnlySpan<byte> data) => SHA256.HashData(data);

    public static byte[] Hkdf(byte[] ikm, int length, byte[]? salt, string info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, length, salt, Encoding.UTF8.GetBytes(info));

    /// <summary>AES-256-GCM; returns ciphertext||tag.</summary>
    public static byte[] Seal(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad)
    {
        var output = new byte[plain.Length + TagSize];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plain, output.AsSpan(0, plain.Length), output.AsSpan(plain.Length), aad);
        return output;
    }

    /// <summary>Opens ciphertext||tag; returns null when authentication fails.</summary>
    public static byte[]? Open(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> aad)
    {
        if (sealedData.Length < TagSize) return null;
        var plain = new byte[sealedData.Length - TagSize];
        using var gcm = new AesGcm(key, TagSize);
        try
        {
            gcm.Decrypt(nonce, sealedData[..^TagSize], sealedData[^TagSize..], plain, aad);
            return plain;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static bool FixedEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        CryptographicOperations.FixedTimeEquals(a, b);
}

/// <summary>Verifies ECDSA P-256 signatures, caching imported public keys.</summary>
public static class Verifier
{
    private static readonly ConcurrentDictionary<string, ECDsa?> Cache = new();

    public static bool Verify(byte[] sigPub, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64 || sigPub.Length is 0 or > 200) return false;
        var ec = Cache.GetOrAdd(Convert.ToBase64String(sigPub), keyB64 =>
        {
            try
            {
                var e = ECDsa.Create();
                e.ImportSubjectPublicKeyInfo(sigPub, out _);
                if (e.KeySize != 256) { e.Dispose(); return null; }
                return e;
            }
            catch { return null; }
        });
        if (ec is null) return false;
        lock (ec)
        {
            try { return ec.VerifyData(data, signature, HashAlgorithmName.SHA256); }
            catch (CryptographicException) { return false; }
        }
    }
}

/// <summary>
/// The user's long-term identity: an ECDSA P-256 signing key and an ECDH P-256 agreement key.
/// User ID = first 16 bytes of SHA-256(signing public key), so IDs cannot be spoofed.
/// Private keys are persisted with Windows DPAPI (CurrentUser scope).
/// </summary>
public sealed class Identity : IDisposable
{
    private static readonly byte[] DpapiEntropy = "LanChat/identity/v1"u8.ToArray();

    private readonly ECDsa _sig;
    private readonly ECDiffieHellman _dh;
    private readonly ConcurrentDictionary<string, byte[]> _pairKeys = new();

    public string Uid { get; }
    public byte[] SigPub { get; }
    public byte[] DhPub { get; }

    private Identity(ECDsa sig, ECDiffieHellman dh)
    {
        _sig = sig;
        _dh = dh;
        SigPub = sig.ExportSubjectPublicKeyInfo();
        DhPub = dh.ExportSubjectPublicKeyInfo();
        Uid = UidFrom(SigPub);
    }

    public static Identity Create() =>
        new(ECDsa.Create(ECCurve.NamedCurves.nistP256), ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));

    public static string UidFrom(byte[] sigPub) => Convert.ToHexStringLower(SHA256.HashData(sigPub).AsSpan(0, 16));

    public byte[] Sign(ReadOnlySpan<byte> data) => _sig.SignData(data, HashAlgorithmName.SHA256);

    public byte[] Agree(byte[] peerDhPub)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerDhPub, out _);
        return _dh.DeriveRawSecretAgreement(peer.PublicKey);
    }

    /// <summary>Static-static pairwise wrapping key (symmetric: K(a,B) == K(b,A)). Cached.</summary>
    public byte[] PairKey(byte[] peerDhPub) =>
        _pairKeys.GetOrAdd(Convert.ToBase64String(peerDhPub),
            _ => CryptoUtil.Hkdf(Agree(peerDhPub), 32, null, "LanChat/1 wrap"));

    private sealed class IdentityFile
    {
        public int V { get; set; } = 1;
        public byte[] Sig { get; set; } = [];
        public byte[] Dh { get; set; } = [];
    }

    public void Save(string path)
    {
        var file = new IdentityFile
        {
            Sig = ProtectedData.Protect(_sig.ExportPkcs8PrivateKey(), DpapiEntropy, DataProtectionScope.CurrentUser),
            Dh = ProtectedData.Protect(_dh.ExportPkcs8PrivateKey(), DpapiEntropy, DataProtectionScope.CurrentUser),
        };
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Json.Str(file));
        File.Move(tmp, path, true);
    }

    public static Identity Load(string path)
    {
        var file = Json.Parse<IdentityFile>(File.ReadAllText(path)) ?? throw new InvalidDataException("identity file is corrupt");
        var sig = ECDsa.Create();
        sig.ImportPkcs8PrivateKey(ProtectedData.Unprotect(file.Sig, DpapiEntropy, DataProtectionScope.CurrentUser), out _);
        var dh = ECDiffieHellman.Create();
        dh.ImportPkcs8PrivateKey(ProtectedData.Unprotect(file.Dh, DpapiEntropy, DataProtectionScope.CurrentUser), out _);
        return new Identity(sig, dh);
    }

    /// <summary>Human-comparable safety number for two users (same on both sides).</summary>
    public static string SafetyNumber(byte[] sigPubA, byte[] sigPubB)
    {
        var (first, second) = Convert.ToBase64String(sigPubA).CompareTo(Convert.ToBase64String(sigPubB)) < 0
            ? (sigPubA, sigPubB) : (sigPubB, sigPubA);
        var h = SHA256.HashData([.. first, .. second]);
        var sb = new StringBuilder();
        for (var i = 0; i < 12; i++)
        {
            var n = ((h[i * 2] << 8) | h[i * 2 + 1]) % 100000;
            sb.Append(n.ToString("D5"));
            sb.Append(i % 4 == 3 ? '\n' : ' ');
        }
        return sb.ToString().Trim();
    }

    public void Dispose()
    {
        _sig.Dispose();
        _dh.Dispose();
    }
}

/// <summary>
/// Multi-recipient end-to-end envelope:
/// [ver:1][count:2]{[uid:16][wrappedKey:48]}*[nonce:12][ciphertext||tag]
/// A random content key encrypts the payload; it is wrapped for every recipient with the
/// pairwise ECDH key. Any node can store/forward the envelope; only recipients can open it.
/// </summary>
public static class Envelope
{
    private const int WrapLen = 32 + CryptoUtil.TagSize;

    public static byte[] Seal(Identity author, IReadOnlyCollection<(string Uid, byte[] DhPub)> recipients, string eventId, byte[] plain)
    {
        var contentKey = RandomNumberGenerator.GetBytes(32);
        var idBytes = Convert.FromHexString(eventId);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)1);
        w.Write((ushort)recipients.Count);
        foreach (var (uid, dhPub) in recipients)
        {
            var uidBytes = Convert.FromHexString(uid);
            w.Write(uidBytes);
            w.Write(CryptoUtil.Seal(author.PairKey(dhPub), WrapNonce(idBytes, uidBytes), contentKey, idBytes));
        }
        var nonce = RandomNumberGenerator.GetBytes(12);
        w.Write(nonce);
        w.Write(CryptoUtil.Seal(contentKey, nonce, plain, idBytes));
        w.Flush();
        CryptographicOperations.ZeroMemory(contentKey);
        return ms.ToArray();
    }

    public static byte[]? Open(Identity me, byte[] authorDhPub, string eventId, byte[] body)
    {
        try
        {
            var idBytes = Convert.FromHexString(eventId);
            var myUid = Convert.FromHexString(me.Uid);
            if (body.Length < 3 || body[0] != 1) return null;
            int count = BitConverter.ToUInt16(body, 1);
            var pos = 3;
            byte[]? contentKey = null;
            for (var i = 0; i < count; i++)
            {
                if (pos + 16 + WrapLen > body.Length) return null;
                var uid = body.AsSpan(pos, 16);
                if (contentKey is null && uid.SequenceEqual(myUid))
                    contentKey = CryptoUtil.Open(me.PairKey(authorDhPub), WrapNonce(idBytes, myUid),
                        body.AsSpan(pos + 16, WrapLen), idBytes);
                pos += 16 + WrapLen;
            }
            if (contentKey is null || pos + 12 > body.Length) return null;
            var nonce = body.AsSpan(pos, 12);
            return CryptoUtil.Open(contentKey, nonce, body.AsSpan(pos + 12), idBytes);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
        {
            return null;
        }
    }

    private static byte[] WrapNonce(byte[] eventId, byte[] uid) =>
        SHA256.HashData([.. eventId, .. uid]).AsSpan(0, 12).ToArray();
}

/// <summary>Local at-rest encryption key (DPAPI-protected) for decrypted message bodies in the DB.</summary>
public sealed class LocalVault
{
    private static readonly byte[] Entropy = "LanChat/vault/v1"u8.ToArray();
    private readonly byte[] _key;

    public LocalVault(string path)
    {
        if (File.Exists(path))
        {
            _key = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
        }
        else
        {
            _key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(path, ProtectedData.Protect(_key, Entropy, DataProtectionScope.CurrentUser));
        }
    }

    public byte[] Protect(byte[] plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        return [.. nonce, .. CryptoUtil.Seal(_key, nonce, plain, [])];
    }

    public byte[]? Unprotect(byte[]? data)
    {
        if (data is null || data.Length < 12 + CryptoUtil.TagSize) return null;
        return CryptoUtil.Open(_key, data.AsSpan(0, 12), data.AsSpan(12), []);
    }
}
