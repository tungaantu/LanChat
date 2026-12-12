using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Util;

namespace LanChat.Core.Net;

public sealed class HandshakeException(string message) : Exception(message);

/// <summary>
/// Mutually authenticated, forward-secret channel over TCP (Noise-XX-like, built on .NET CNG):
///   C→S Hello_C{card, eph, nonce, ts, sig}
///   S→C Hello_S{card, eph, nonce, ts, sig over H(Hello_C)…}
///   C→S Finish{sig over H(Hello_C‖Hello_S)}
/// Session keys = HKDF(ECDH(ephC, ephS), nonceC‖nonceS). Frames are AES-256-GCM with counter nonces.
/// </summary>
public sealed class SecureChannel : IDisposable
{
    public const int MaxFrame = 8 * 1024 * 1024;
    private const int MaxHandshakeFrame = 64 * 1024;

    private readonly NetworkStream _stream;
    private readonly AesGcm _send;
    private readonly AesGcm _recv;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private ulong _sendCounter;
    private ulong _recvCounter;

    public ProfileCard Remote { get; }
    public bool Initiator { get; }

    private SecureChannel(NetworkStream stream, byte[] sendKey, byte[] recvKey, ProfileCard remote, bool initiator)
    {
        _stream = stream;
        _send = new AesGcm(sendKey, CryptoUtil.TagSize);
        _recv = new AesGcm(recvKey, CryptoUtil.TagSize);
        Remote = remote;
        Initiator = initiator;
    }

    private sealed class HelloMsg
    {
        public int V { get; set; } = 1;
        public ProfileCard Card { get; set; } = new();
        public byte[] Eph { get; set; } = [];
        public byte[] Nonce { get; set; } = [];
        public long Ts { get; set; }
        public byte[] Sig { get; set; } = [];
    }

    private sealed class FinishMsg { public byte[] Sig { get; set; } = []; }

    private static byte[] HelloInput(string domain, HelloMsg h, byte[]? peerHelloHash) =>
        new SigBuilder(domain).Add(peerHelloHash).Add(CryptoUtil.Sha256(h.Card.SigningInput()))
            .Add(h.Eph).Add(h.Nonce).Add(h.Ts).Build();

    public static async Task<SecureChannel> ConnectAsync(NetworkStream s, Identity me, ProfileCard myCard, CancellationToken ct)
    {
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var hc = new HelloMsg { Card = myCard, Eph = eph.ExportSubjectPublicKeyInfo(), Nonce = RandomNumberGenerator.GetBytes(32), Ts = Ids.NowMs() };
        hc.Sig = me.Sign(HelloInput("LCH1-C", hc, null));
        var hcBytes = Json.Bytes(hc);
        await WritePlain(s, hcBytes, ct);

        var hsBytes = await ReadPlain(s, ct);
        var hs = Json.Parse<HelloMsg>(hsBytes) ?? throw new HandshakeException("bad server hello");
        if (!hs.Card.Verify()) throw new HandshakeException("server card invalid");
        if (!Verifier.Verify(hs.Card.SigPub, HelloInput("LCH1-S", hs, CryptoUtil.Sha256(hcBytes)), hs.Sig))
            throw new HandshakeException("server signature invalid");

        var transcript = CryptoUtil.Sha256([.. hcBytes, .. hsBytes]);
        var fin = new FinishMsg { Sig = me.Sign(new SigBuilder("LCH1-F").Add(transcript).Build()) };
        await WritePlain(s, Json.Bytes(fin), ct);

        var (c2s, s2c) = DeriveKeys(eph, hs.Eph, hc.Nonce, hs.Nonce, transcript);
        return new SecureChannel(s, c2s, s2c, hs.Card, initiator: true);
    }

    public static async Task<SecureChannel> AcceptAsync(NetworkStream s, Identity me, ProfileCard myCard, CancellationToken ct)
    {
        var hcBytes = await ReadPlain(s, ct);
        var hc = Json.Parse<HelloMsg>(hcBytes) ?? throw new HandshakeException("bad client hello");
        if (!hc.Card.Verify()) throw new HandshakeException("client card invalid");
        if (!Verifier.Verify(hc.Card.SigPub, HelloInput("LCH1-C", hc, null), hc.Sig))
            throw new HandshakeException("client signature invalid");
        if (hc.Card.Uid == me.Uid) throw new HandshakeException("connected to self");

        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var hs = new HelloMsg { Card = myCard, Eph = eph.ExportSubjectPublicKeyInfo(), Nonce = RandomNumberGenerator.GetBytes(32), Ts = Ids.NowMs() };
        hs.Sig = me.Sign(HelloInput("LCH1-S", hs, CryptoUtil.Sha256(hcBytes)));
        var hsBytes = Json.Bytes(hs);
        await WritePlain(s, hsBytes, ct);

        var transcript = CryptoUtil.Sha256([.. hcBytes, .. hsBytes]);
        var fin = Json.Parse<FinishMsg>(await ReadPlain(s, ct)) ?? throw new HandshakeException("bad finish");
        if (!Verifier.Verify(hc.Card.SigPub, new SigBuilder("LCH1-F").Add(transcript).Build(), fin.Sig))
            throw new HandshakeException("finish signature invalid");

        var (c2s, s2c) = DeriveKeys(eph, hc.Eph, hc.Nonce, hs.Nonce, transcript);
        return new SecureChannel(s, s2c, c2s, hc.Card, initiator: false);
    }

    private static (byte[] C2S, byte[] S2C) DeriveKeys(ECDiffieHellman myEph, byte[] peerEph, byte[] nonceC, byte[] nonceS, byte[] transcript)
    {
        if (nonceC.Length != 32 || nonceS.Length != 32) throw new HandshakeException("bad nonce");
        using var peer = ECDiffieHellman.Create();
        try { peer.ImportSubjectPublicKeyInfo(peerEph, out _); }
        catch (CryptographicException) { throw new HandshakeException("bad ephemeral key"); }
        var shared = myEph.DeriveRawSecretAgreement(peer.PublicKey);
        var okm = CryptoUtil.Hkdf(shared, 64, [.. nonceC, .. nonceS], "LanChat/1 session " + Convert.ToHexString(transcript));
        CryptographicOperations.ZeroMemory(shared);
        return (okm[..32], okm[32..]);
    }

    private static async Task WritePlain(NetworkStream s, byte[] data, CancellationToken ct)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        await s.WriteAsync(len, ct);
        await s.WriteAsync(data, ct);
    }

    private static async Task<byte[]> ReadPlain(NetworkStream s, CancellationToken ct)
    {
        var len = new byte[4];
        await s.ReadExactlyAsync(len, ct);
        var n = BinaryPrimitives.ReadInt32BigEndian(len);
        if (n is <= 0 or > MaxHandshakeFrame) throw new HandshakeException("bad handshake frame");
        var buf = new byte[n];
        await s.ReadExactlyAsync(buf, ct);
        return buf;
    }

    private static void Nonce(Span<byte> nonce, ulong counter)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
    }

    public async Task SendAsync(byte type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var plainLen = payload.Length + 1;
        if (plainLen > MaxFrame) throw new InvalidOperationException("frame too large");
        var frame = new byte[4 + plainLen + CryptoUtil.TagSize];
        var plain = new byte[plainLen];
        plain[0] = type;
        payload.Span.CopyTo(plain.AsSpan(1));
        await _writeLock.WaitAsync(ct);
        try
        {
            var nonce = new byte[12];
            Nonce(nonce, _sendCounter++);
            BinaryPrimitives.WriteInt32BigEndian(frame, plainLen + CryptoUtil.TagSize);
            _send.Encrypt(nonce, plain, frame.AsSpan(4, plainLen), frame.AsSpan(4 + plainLen), default);
            await _stream.WriteAsync(frame, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Single reader only.</summary>
    public async Task<(byte Type, byte[] Payload)> ReceiveAsync(CancellationToken ct)
    {
        var len = new byte[4];
        await _stream.ReadExactlyAsync(len, ct);
        var n = BinaryPrimitives.ReadInt32BigEndian(len);
        if (n < 1 + CryptoUtil.TagSize || n > MaxFrame + CryptoUtil.TagSize) throw new IOException("bad frame length");
        var buf = new byte[n];
        await _stream.ReadExactlyAsync(buf, ct);
        var plain = new byte[n - CryptoUtil.TagSize];
        var nonce = new byte[12];
        Nonce(nonce, _recvCounter++);
        try
        {
            _recv.Decrypt(nonce, buf.AsSpan(0, plain.Length), buf.AsSpan(plain.Length), plain, default);
        }
        catch (CryptographicException)
        {
            throw new IOException("frame authentication failed");
        }
        return (plain[0], plain[1..]);
    }

    public void Dispose()
    {
        _send.Dispose();
        _recv.Dispose();
        _writeLock.Dispose();
    }
}
