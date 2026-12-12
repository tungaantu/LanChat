using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using LanChat.Core.Model;
using LanChat.Core.Net;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

/// <summary>
/// Content transfer: encrypted chunks are pulled from any peer that holds the complete blob
/// (author, other members, relays), sequentially with a sliding window, resumable, verified per chunk.
/// </summary>
public sealed partial class ChatNode
{
    private sealed record ChunkMsg(string From, int Index, int Total, byte[]? Data, bool Missing);

    private const int ChunkWindow = 16;
    private readonly ConcurrentDictionary<string, Channel<ChunkMsg>> _sinks = new();
    private readonly ConcurrentDictionary<string, byte> _downloading = new();

    public FileMeta? GetFileMeta(string msgId) =>
        Db.GetMessage(msgId) is { } row ? Decode(row)?.File : null;

    public bool IsDownloading(string blobId) => _downloading.ContainsKey(blobId);

    /// <summary>User clicked "download" on a file larger than the auto-download limit.</summary>
    public void RequestDownload(string msgId)
    {
        var row = Db.GetMessage(msgId);
        if (row?.BlobId is not { } blob) return;
        Db.SetBlobWanted(blob);
        StartDownload(blob, row.Author);
    }

    private void StartDownload(string blobId, string? preferred)
    {
        if (!_downloading.TryAdd(blobId, 0)) return;
        Bg.Run(async () =>
        {
            try { await DownloadBlob(blobId, preferred); }
            finally { _downloading.TryRemove(blobId, out _); }
        }, "download " + blobId[..8]);
    }

    private void RetryDownloads()
    {
        foreach (var b in Db.GetWantedIncomplete()) StartDownload(b.Id, null);
    }

    private async Task DownloadBlob(string blobId, string? preferred)
    {
        var row = Db.GetBlob(blobId);
        if (row is null || row.Complete) return;

        FileMeta? meta = null;
        string? conv = null, author = null;
        if (!row.Opaque)
        {
            if (row.MsgId is null || Db.GetMessage(row.MsgId) is not { } msg) return;
            meta = Decode(msg)?.File;
            if (meta is null) return;
            conv = msg.Conv;
            author = msg.Author;
        }

        var sources = new List<string>();
        if (preferred is not null) sources.Add(preferred);
        if (author is not null) sources.Add(author);
        if (conv is not null) sources.AddRange(RecipientsFor(conv));
        sources.AddRange(OnlinePeers().Where(u => (FlagsOf(u) & (int)(PeerFlags.Relay | PeerFlags.Cloud)) != 0));
        sources = sources.Distinct().Where(u => u != MyUid && IsOnline(u) && !Db.IsBlocked(u)).ToList();

        // 1) The LAN always comes first.
        if (sources.Count > 0)
        {
            var sink = Channel.CreateUnbounded<ChunkMsg>();
            _sinks[blobId] = sink;
            try
            {
                foreach (var src in sources)
                {
                    var c = await EnsureConnected(src);
                    if (c is null) continue;
                    if (await PullFrom(c, blobId, meta, sink, conv))
                    {
                        OnBlobComplete(blobId);
                        return;
                    }
                }
            }
            finally
            {
                _sinks.TryRemove(blobId, out _);
            }
        }

        // 2) Nobody on the LAN has it: small files can come from the internet sync.
        if (meta is not null && CloudOnline) await PullFromCloud(blobId, meta, conv);
        // 3) A LAN gateway is fetching it from the internet sync for us: ask again shortly.
        else if (!CloudOnline && sources.Any(u => (FlagsOf(u) & (int)PeerFlags.Cloud) != 0) &&
                 _gatewayRetries.AddOrUpdate(blobId, 1, (_, n) => n + 1) <= 6)
            Bg.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4));
                if (Db.GetBlob(blobId) is { Complete: false, Wanted: true } or { Complete: false, Opaque: true }) StartDownload(blobId, null);
            }, "gateway retry " + blobId[..8]);
    }

    private readonly ConcurrentDictionary<string, int> _gatewayRetries = new();

    private async Task<bool> PullFrom(PeerConnection c, string blobId, FileMeta? meta, Channel<ChunkMsg> sink, string? conv)
    {
        var row = Db.GetBlob(blobId);
        if (row is null) return false;
        var have = row.Have;
        var total = meta?.Chunks ?? row.Total;
        while (sink.Reader.TryRead(out _)) { }

        while (total == 0 || have < total)
        {
            c.Send(Ft.BlobReq, new BlobReqFrame { BlobId = blobId, From = have, Count = ChunkWindow });
            var end = total == 0 ? have + 1 : Math.Min(have + ChunkWindow, total);
            while (have < end)
            {
                ChunkMsg msg;
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    try { msg = await sink.Reader.ReadAsync(timeout.Token); }
                    catch (OperationCanceledException) { return false; }
                }
                if (msg.From != c.Uid) continue;
                if (msg.Missing) return false;
                if (msg.Index != have || msg.Data is null) continue;
                if (total == 0)
                {
                    if (msg.Total is <= 0 or > 1_000_000) return false;
                    total = msg.Total;
                    end = Math.Min(have + ChunkWindow, total);
                }
                if (meta is not null && BlobStore.DecryptChunk(meta, msg.Index, msg.Data) is null)
                {
                    Log.Warn($"bad chunk {msg.Index} of {blobId[..8]} from {c.Uid[..8]}");
                    return false;
                }
                Blobs.WriteChunk(blobId, msg.Index, msg.Data);
                have++;
                Db.SetBlobProgress(blobId, total, have, false);
                TransferProgress?.Invoke(blobId, have, total);
            }
            c.LastUseful = Ids.NowMs();
        }

        if (meta is not null && !Blobs.Verify(meta))
        {
            Log.Warn($"blob {blobId[..8]} failed SHA-256 verification; restarting");
            Blobs.Delete(blobId);
            Db.SetBlobProgress(blobId, total, 0, false);
            return false;
        }
        Db.SetBlobProgress(blobId, total, have, true);
        TransferProgress?.Invoke(blobId, have, total);
        if (conv is not null) ConversationChanged?.Invoke(conv);
        return true;
    }

    private void HandleBlobReq(PeerConnection conn, BlobReqFrame? req)
    {
        if (req is null || !Ids.IsHexId(req.BlobId)) return;
        var row = Db.GetBlob(req.BlobId);
        if (row is not { Complete: true })
        {
            conn.Send(Ft.BlobMissing, new BlobMissingFrame { BlobId = req.BlobId });
            // Gateway: fetch it from the internet sync for a LAN-only colleague; their next retry gets it from us.
            if (CloudOnline && (FlagsOf(conn.Uid) & (int)PeerFlags.Cloud) == 0 && !_downloading.ContainsKey(req.BlobId))
            {
                var id = req.BlobId;
                Log.Info($"gateway: {conn.Uid[..8]} asked for file {id[..8]}; fetching it from the internet sync");
                Bg.Run(() => EnsureBlobFromCloud(id), "gateway fetch " + id[..8]);
            }
            return;
        }
        conn.LastUseful = Ids.NowMs();
        var idBytes = Convert.FromHexString(req.BlobId);
        var end = Math.Min(req.From + Math.Clamp(req.Count, 1, 32), row.Total);
        // Gateway: a LAN-only colleague now has the whole file; its cloud copy is no longer needed for them.
        if (end == row.Total && CloudConfigured && Db.CloudBlobState(req.BlobId) == 1 && (FlagsOf(conn.Uid) & (int)PeerFlags.Cloud) == 0)
        {
            _cloudDeletes.Enqueue($"release:{req.BlobId}:{conn.Uid}");
            KickCloud();
        }
        for (var i = Math.Max(0, req.From); i < end; i++)
        {
            var data = Blobs.ReadChunk(req.BlobId, i);
            if (data is null)
            {
                conn.Send(Ft.BlobMissing, new BlobMissingFrame { BlobId = req.BlobId });
                return;
            }
            var frame = new byte[24 + data.Length];
            idBytes.CopyTo(frame, 0);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(16), i);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(20), row.Total);
            data.CopyTo(frame, 24);
            conn.Send(Ft.BlobChunk, frame);
        }
    }

    private void HandleBlobChunk(PeerConnection conn, byte[] payload)
    {
        if (payload.Length < 24) return;
        var id = Convert.ToHexStringLower(payload.AsSpan(0, 16));
        if (!_sinks.TryGetValue(id, out var sink)) return;
        var idx = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(16));
        var total = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(20));
        sink.Writer.TryWrite(new ChunkMsg(conn.Uid, idx, total, payload[24..], false));
    }

    private void HandleBlobMissing(PeerConnection conn, BlobMissingFrame? f)
    {
        if (f is not null && _sinks.TryGetValue(f.BlobId, out var sink))
            sink.Writer.TryWrite(new ChunkMsg(conn.Uid, -1, 0, null, true));
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimStart('.');
        if (clean.Length == 0) clean = "file";
        return clean.Length > 120 ? clean[..120] : clean;
    }

    /// <summary>Decrypts a completed file into the cache folder and returns its path (for opening).</summary>
    public string? MaterializeFile(string msgId)
    {
        var meta = GetFileMeta(msgId);
        if (meta is null || Db.GetBlob(meta.BlobId) is not { Complete: true }) return null;
        var dir = Path.Combine(Options.DataDir, "cache", meta.BlobId);
        var path = Path.Combine(dir, SafeFileName(meta.Name));
        if (File.Exists(path)) return path;
        Directory.CreateDirectory(dir);
        var tmp = path + ".part";
        using (var fs = File.Create(tmp))
        {
            if (!Blobs.DecryptTo(meta, fs)) { fs.Close(); File.Delete(tmp); return null; }
        }
        File.Move(tmp, path, true);
        return path;
    }

    public bool SaveFileAs(string msgId, string destination)
    {
        var meta = GetFileMeta(msgId);
        if (meta is null || Db.GetBlob(meta.BlobId) is not { Complete: true }) return false;
        var tmp = destination + ".part";
        bool ok;
        using (var fs = File.Create(tmp)) ok = Blobs.DecryptTo(meta, fs);
        if (!ok) { File.Delete(tmp); return false; }
        File.Move(tmp, destination, true);
        return true;
    }

    /// <summary>Where "Download" puts files: the folder chosen in Settings, else Downloads\LanChat.</summary>
    public string DownloadsDir => Settings.DownloadFolder is { Length: > 0 } d ? d
        : Options.DefaultDownloadsDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LanChat");

    /// <summary>The copy of this file the user saved or downloaded (null if none, or it was moved or deleted).</summary>
    public string? GetSavedCopy(string msgId) =>
        Db.GetMeta("saved:" + msgId) is { Length: > 0 } p && File.Exists(p) ? p : null;

    public void RememberSavedCopy(string msgId, string path) => Db.SetMeta("saved:" + msgId, Path.GetFullPath(path));

    /// <summary>"name.ext", or "name (2).ext" … if that is taken.</summary>
    public static string UniquePath(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2; File.Exists(path) || File.Exists(path + ".part"); i++) path = Path.Combine(dir, $"{stem} ({i}){ext}");
        return path;
    }

    /// <summary>
    /// Saves a completed file into <see cref="DownloadsDir"/> without opening it. Done once per message: later
    /// calls return the same copy (including changes the user made to it in another app).
    /// </summary>
    public string? SaveToDownloads(string msgId)
    {
        if (GetSavedCopy(msgId) is { } existing) return existing;
        var meta = GetFileMeta(msgId);
        if (meta is null || Db.GetBlob(meta.BlobId) is not { Complete: true }) return null;
        Directory.CreateDirectory(DownloadsDir);
        var path = UniquePath(DownloadsDir, SafeFileName(meta.Name));
        if (!SaveFileAs(msgId, path)) return null;
        RememberSavedCopy(msgId, path);
        return path;
    }

    /// <summary>Full-resolution image bytes for inline display (null if not downloaded or too big).</summary>
    public byte[]? GetImageBytes(string msgId, long maxBytes = 40L * 1024 * 1024)
    {
        var meta = GetFileMeta(msgId);
        if (meta is null || meta.Size > maxBytes || Db.GetBlob(meta.BlobId) is not { Complete: true }) return null;
        using var ms = new MemoryStream((int)meta.Size);
        return Blobs.DecryptTo(meta, ms) ? ms.ToArray() : null;
    }
}
