using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using LanChat.Core.Crypto;
using LanChat.Core.Model;
using LanChat.Core.Util;

namespace LanChat.Core.Net;

/// <summary>An authenticated session with one peer: ordered writer queue + single reader loop + keepalive.</summary>
public sealed class PeerConnection
{
    private readonly TcpClient _tcp;
    private readonly SecureChannel _ch;
    private readonly Func<PeerConnection, byte, byte[], Task> _handler;
    private readonly Channel<(byte Type, byte[] Payload)> _out = Channel.CreateUnbounded<(byte, byte[])>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private int _closed;

    public string Uid => _ch.Remote.Uid;
    public ProfileCard Card => _ch.Remote;
    public bool Initiator => _ch.Initiator;
    public IPEndPoint? RemoteEndPoint { get; }
    public long LastActivity { get; private set; } = Ids.NowMs();
    public long LastUseful { get; set; } = Ids.NowMs();
    public bool IsClosed => _closed != 0;
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(15);

    public event Action<PeerConnection>? Closed;

    public PeerConnection(TcpClient tcp, SecureChannel ch, Func<PeerConnection, byte, byte[], Task> handler)
    {
        _tcp = tcp;
        _ch = ch;
        _handler = handler;
        RemoteEndPoint = tcp.Client.RemoteEndPoint as IPEndPoint;
    }

    public void Start()
    {
        Bg.Run(ReadLoop, $"read {Uid[..8]}");
        Bg.Run(WriteLoop, $"write {Uid[..8]}");
        Bg.Run(PingLoop, $"ping {Uid[..8]}");
    }

    public bool Send(byte type, byte[] payload) => !IsClosed && _out.Writer.TryWrite((type, payload));

    public bool Send<T>(byte type, T obj) => Send(type, Json.Bytes(obj));

    private async Task ReadLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var (type, payload) = await _ch.ReceiveAsync(_cts.Token);
                LastActivity = Ids.NowMs();
                if (type == Ft.Ping) { Send(Ft.Pong, []); continue; }
                if (type == Ft.Pong) continue;
                try { await _handler(this, type, payload); }
                catch (Exception ex) { Log.Error($"frame 0x{type:x2} from {Uid[..8]}", ex); }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or EndOfStreamException)
        {
        }
        finally
        {
            Close();
        }
    }

    private async Task WriteLoop()
    {
        try
        {
            await foreach (var (type, payload) in _out.Reader.ReadAllAsync(_cts.Token))
                await _ch.SendAsync(type, payload, _cts.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            Close();
        }
    }

    private async Task PingLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            await Task.Delay(PingInterval, _cts.Token);
            if (Ids.NowMs() - LastActivity > PingInterval.TotalMilliseconds * 3) { Close(); return; }
            Send(Ft.Ping, []);
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _out.Writer.TryComplete();
        _cts.Cancel();
        try { _tcp.Dispose(); } catch { /* ignore */ }
        try { Closed?.Invoke(this); } catch (Exception ex) { Log.Error("closed handler", ex); }
    }
}

/// <summary>TCP listener + outbound connector; keeps at most one live session per peer.</summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly Identity _me;
    private readonly Func<ProfileCard> _myCard;
    private readonly Func<PeerConnection, byte, byte[], Task> _handler;
    private readonly Func<string, bool> _accept;
    private readonly ConcurrentDictionary<string, PeerConnection> _conns = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<PeerConnection?>>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private TcpListener? _listener;

    public int Port { get; private set; }
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(15);

    public event Action<PeerConnection>? Connected;
    public event Action<PeerConnection>? Disconnected;

    public ConnectionManager(Identity me, Func<ProfileCard> myCard, Func<PeerConnection, byte, byte[], Task> handler, Func<string, bool> accept)
    {
        _me = me;
        _myCard = myCard;
        _handler = handler;
        _accept = accept;
    }

    public void Start(int preferredPort)
    {
        for (var p = preferredPort; p < preferredPort + 20; p++)
        {
            try
            {
                var l = new TcpListener(IPAddress.Any, p);
                l.Server.ExclusiveAddressUse = true;
                l.Start(128);
                _listener = l;
                Port = p;
                break;
            }
            catch (SocketException) { }
        }
        if (_listener is null) throw new InvalidOperationException($"No free TCP port near {preferredPort}");
        Log.Info($"listening on TCP {Port}");
        Bg.Run(AcceptLoop, "accept loop");
    }

    public PeerConnection? Get(string uid) => _conns.TryGetValue(uid, out var c) && !c.IsClosed ? c : null;

    public IReadOnlyCollection<PeerConnection> All => _conns.Values.Where(c => !c.IsClosed).ToList();

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested && _listener is not null)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (SocketException) { continue; }
            Bg.Run(() => HandleIncoming(tcp), "incoming handshake");
        }
    }

    private async Task HandleIncoming(TcpClient tcp)
    {
        tcp.NoDelay = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var ch = await SecureChannel.AcceptAsync(tcp.GetStream(), _me, _myCard(), timeout.Token);
            if (!_accept(ch.Remote.Uid)) { tcp.Dispose(); return; }
            Register(new PeerConnection(tcp, ch, _handler));
        }
        catch (Exception ex)
        {
            Log.Warn($"incoming handshake from {tcp.Client.RemoteEndPoint} failed: {ex.Message}");
            tcp.Dispose();
        }
    }

    /// <summary>Returns the live session to <paramref name="uid"/>, connecting if needed (deduplicated).</summary>
    public Task<PeerConnection?> ConnectAsync(string uid, IPEndPoint ep)
    {
        if (Get(uid) is { } existing) return Task.FromResult<PeerConnection?>(existing);
        var lazy = _pending.GetOrAdd(uid, key => new Lazy<Task<PeerConnection?>>(async () =>
        {
            try { return await DoConnect(uid, ep); }
            finally { _pending.TryRemove(uid, out _); }
        }));
        return lazy.Value;
    }

    private async Task<PeerConnection?> DoConnect(string uid, IPEndPoint ep)
    {
        if (Get(uid) is { } existing) return existing;
        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            await tcp.ConnectAsync(ep, timeout.Token);
            var ch = await SecureChannel.ConnectAsync(tcp.GetStream(), _me, _myCard(), timeout.Token);
            if (ch.Remote.Uid != uid)
            {
                Log.Warn($"{ep} is now {ch.Remote.Uid[..8]}, expected {uid[..8]}");
                tcp.Dispose();
                return null;
            }
            return Register(new PeerConnection(tcp, ch, _handler));
        }
        catch (Exception ex)
        {
            Log.Info($"connect {uid[..8]} @ {ep} failed: {ex.Message}");
            tcp.Dispose();
            return null;
        }
    }

    private PeerConnection Register(PeerConnection conn)
    {
        conn.PingInterval = PingInterval;
        var uid = conn.Uid;
        PeerConnection? toClose = null;
        lock (_gate)
        {
            if (_conns.TryGetValue(uid, out var existing) && !existing.IsClosed)
            {
                // Deterministic tie-break: keep the session initiated by the smaller uid.
                var preferred = string.CompareOrdinal(_me.Uid, uid) < 0 ? _me.Uid : uid;
                var newPreferred = (conn.Initiator ? _me.Uid : uid) == preferred;
                var oldPreferred = (existing.Initiator ? _me.Uid : uid) == preferred;
                if (oldPreferred && !newPreferred)
                {
                    conn.Close();
                    return existing;
                }
                toClose = existing;
            }
            _conns[uid] = conn;
        }
        conn.Closed += c =>
        {
            _conns.TryRemove(new KeyValuePair<string, PeerConnection>(c.Uid, c));
            Disconnected?.Invoke(c);
        };
        conn.Start();
        toClose?.Close();
        Connected?.Invoke(conn);
        return conn;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { /* ignore */ }
        foreach (var c in _conns.Values) c.Close();
    }
}
