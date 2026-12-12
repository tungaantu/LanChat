using System.Buffers.Binary;
using System.Security.Cryptography;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

/// <summary>
/// Files are stored encrypted at rest as a sequence of AES-GCM chunks:
/// chunk i = AES-GCM(fileKey, nonce = 0000‖i, aad = blobId‖i) of 256 KiB plaintext.
/// Any peer can serve the encrypted chunks; only recipients (who hold fileKey) can read or verify them.
/// </summary>
public sealed class BlobStore
{
    public const int ChunkSize = 256 * 1024;
    public const int EncChunkSize = ChunkSize + CryptoUtil.TagSize;

    private readonly string _dir;

    public BlobStore(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    public string PathOf(string blobId)
    {
        if (!Ids.IsHexId(blobId)) throw new ArgumentException("invalid blob id");
        return Path.Combine(_dir, blobId + ".blob");
    }

    public static int ChunkCount(long size) => size == 0 ? 1 : (int)((size + ChunkSize - 1) / ChunkSize);

    private static byte[] Nonce(int index)
    {
        var n = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(n.AsSpan(4), index);
        return n;
    }

    private static byte[] Aad(string blobId, int index)
    {
        var a = new byte[20];
        Convert.FromHexString(blobId).CopyTo(a, 0);
        BinaryPrimitives.WriteInt32BigEndian(a.AsSpan(16), index);
        return a;
    }

    /// <summary>Encrypts a local file into the blob store and returns its metadata.</summary>
    public FileMeta Import(string path)
    {
        var fi = new FileInfo(path);
        var meta = new FileMeta
        {
            Name = fi.Name,
            Size = fi.Length,
            Mime = MimeOf(fi.Extension),
            BlobId = Ids.NewId(),
            Key = RandomNumberGenerator.GetBytes(32),
            ChunkSize = ChunkSize,
            Chunks = ChunkCount(fi.Length),
        };
        var dest = PathOf(meta.BlobId);
        var tmp = dest + ".tmp";
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
        using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var gcm = new AesGcm(meta.Key, CryptoUtil.TagSize))
        {
            var plain = new byte[ChunkSize];
            var enc = new byte[EncChunkSize];
            for (var i = 0; i < meta.Chunks; i++)
            {
                var n = 0;
                while (n < ChunkSize)
                {
                    var r = input.Read(plain, n, ChunkSize - n);
                    if (r == 0) break;
                    n += r;
                }
                sha.AppendData(plain, 0, n);
                gcm.Encrypt(Nonce(i), plain.AsSpan(0, n), enc.AsSpan(0, n), enc.AsSpan(n, CryptoUtil.TagSize), Aad(meta.BlobId, i));
                output.Write(enc, 0, n + CryptoUtil.TagSize);
            }
            meta.Sha256 = Convert.ToHexStringLower(sha.GetHashAndReset());
        }
        File.Move(tmp, dest, true);
        return meta;
    }

    public byte[]? ReadChunk(string blobId, int index)
    {
        var path = PathOf(blobId);
        if (!File.Exists(path)) return null;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var offset = (long)index * EncChunkSize;
        if (offset >= fs.Length) return null;
        var len = (int)Math.Min(EncChunkSize, fs.Length - offset);
        var buf = new byte[len];
        fs.Position = offset;
        fs.ReadExactly(buf);
        return buf;
    }

    public void WriteChunk(string blobId, int index, byte[] data)
    {
        if (data.Length is < CryptoUtil.TagSize or > EncChunkSize) throw new InvalidDataException("bad chunk size");
        using var fs = new FileStream(PathOf(blobId), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Position = (long)index * EncChunkSize;
        fs.Write(data);
        fs.SetLength(fs.Position);
    }

    public static byte[]? DecryptChunk(FileMeta meta, int index, byte[] enc)
    {
        if (enc.Length < CryptoUtil.TagSize) return null;
        return CryptoUtil.Open(meta.Key, Nonce(index), enc, Aad(meta.BlobId, index));
    }

    /// <summary>Decrypts the whole blob into <paramref name="output"/>, verifying every chunk and the SHA-256.</summary>
    public bool DecryptTo(FileMeta meta, Stream output)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < meta.Chunks; i++)
        {
            var enc = ReadChunk(meta.BlobId, i);
            if (enc is null) return false;
            var plain = DecryptChunk(meta, i, enc);
            if (plain is null) return false;
            sha.AppendData(plain);
            output.Write(plain);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset()) == meta.Sha256;
    }

    public bool Verify(FileMeta meta) => DecryptTo(meta, Stream.Null);

    public void Delete(string blobId)
    {
        try { File.Delete(PathOf(blobId)); } catch { /* ignore */ }
    }

    public static string MimeOf(string ext) => ext.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".pdf" => "application/pdf",
        ".txt" or ".log" or ".csv" => "text/plain",
        ".doc" or ".docx" => "application/msword",
        ".xls" or ".xlsx" => "application/vnd.ms-excel",
        ".ppt" or ".pptx" => "application/vnd.ms-powerpoint",
        ".zip" or ".7z" or ".rar" => "application/zip",
        ".mp3" or ".wav" or ".m4a" or ".ogg" => "audio/" + ext.TrimStart('.').ToLowerInvariant(),
        ".mp4" or ".avi" or ".mkv" or ".mov" => "video/" + ext.TrimStart('.').ToLowerInvariant(),
        _ => "application/octet-stream",
    };
}
