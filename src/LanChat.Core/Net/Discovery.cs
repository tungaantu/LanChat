using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LanChat.Core.Util;

namespace LanChat.Core.Net;

public sealed record LocalAddress(IPAddress Address, IPAddress Mask, IPAddress Broadcast, string InterfaceName);

/// <summary>
/// Presence discovery over UDP. Every cycle we re-enumerate interfaces and send a signed
/// announcement via multicast, subnet-directed broadcast, limited broadcast, and unicast to
/// extra targets (manual peers, PEX-learned peers on other subnets).
/// </summary>
public sealed class Discovery : IDisposable
{
    private readonly int _port;
    private readonly IPAddress _group;
    private readonly bool _useBroadcast;
    private readonly Func<bool, bool, Announcement> _make;
    private readonly Func<IEnumerable<IPEndPoint>> _extraTargets;
    private readonly Dictionary<string, Socket> _senders = [];
    private readonly HashSet<string> _joined = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Socket? _rx;

    public event Action<Announcement, IPEndPoint>? Received;

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    public Discovery(int port, Func<bool, bool, Announcement> make, Func<IEnumerable<IPEndPoint>> extraTargets,
        bool useBroadcast = true, string multicastGroup = Ports.MulticastGroup)
    {
        _port = port;
        _make = make;
        _extraTargets = extraTargets;
        _useBroadcast = useBroadcast;
        _group = IPAddress.Parse(multicastGroup);
    }

    public void Start()
    {
        _rx = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _rx.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _rx.EnableBroadcast = true;
        try
        {
            // SIO_UDP_CONNRESET = false: don't surface ICMP "port unreachable" as receive errors.
            const int SioUdpConnReset = -1744830452;
            _rx.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch { /* not supported: harmless */ }
        _rx.Bind(new IPEndPoint(IPAddress.Any, _port));
        JoinGroups();
        Bg.Run(ReceiveLoop, "discovery receive");
        Bg.Run(SendLoop, "discovery send");
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        Bg.Run(async () =>
        {
            await Task.Delay(1500, _cts.Token);
            JoinGroups();
            AnnounceNow();
        }, "network change");
    }

    public static List<LocalAddress> GetLocalAddresses()
    {
        var list = new List<LocalAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var mask = ua.IPv4Mask ?? IPAddress.Parse("255.255.255.0");
                    if (mask.Equals(IPAddress.Any)) mask = IPAddress.Parse("255.255.255.0");
                    var a = ua.Address.GetAddressBytes();
                    var m = mask.GetAddressBytes();
                    var b = new byte[4];
                    for (var i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
                    list.Add(new LocalAddress(ua.Address, mask, new IPAddress(b), ni.Name));
                }
            }
        }
        catch (Exception ex) { Log.Warn("interface enumeration failed: " + ex.Message); }
        return list;
    }

    public static bool IsOnLocalSubnet(IPAddress ip, IEnumerable<LocalAddress> locals)
    {
        var x = ip.GetAddressBytes();
        if (x.Length != 4) return false;
        foreach (var l in locals)
        {
            var a = l.Address.GetAddressBytes();
            var m = l.Mask.GetAddressBytes();
            var same = true;
            for (var i = 0; i < 4 && same; i++) same = (a[i] & m[i]) == (x[i] & m[i]);
            if (same) return true;
        }
        return false;
    }

    private void JoinGroups()
    {
        if (_rx is null) return;
        foreach (var l in GetLocalAddresses())
        {
            var key = l.Address.ToString();
            lock (_gate)
            {
                if (_joined.Contains(key)) continue;
                try
                {
                    _rx.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(_group, l.Address));
                    _joined.Add(key);
                }
                catch (SocketException ex) { Log.Warn($"multicast join on {key} failed: {ex.SocketErrorCode}"); }
            }
        }
    }

    private async Task ReceiveLoop()
    {
        var buf = new byte[64 * 1024];
        while (!_cts.IsCancellationRequested && _rx is not null)
        {
            SocketReceiveFromResult res;
            try
            {
                res = await _rx.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);
            }
            catch (SocketException) { continue; } // e.g. ICMP port unreachable (WSAECONNRESET)
            var ann = Json.Parse<Announcement>(buf.AsSpan(0, res.ReceivedBytes));
            if (ann is null || ann.V != 1) continue;
            try { Received?.Invoke(ann, (IPEndPoint)res.RemoteEndPoint); }
            catch (Exception ex) { Log.Error("announcement handler", ex); }
        }
    }

    private async Task SendLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            AnnounceNow();
            await Task.Delay(Interval, _cts.Token);
        }
    }

    /// <summary>Broadcast + multicast + unicast extra targets.</summary>
    public void AnnounceNow(bool bye = false)
    {
        byte[] payload;
        try { payload = Json.Bytes(_make(bye, false)); }
        catch (Exception ex) { Log.Error("make announcement", ex); return; }

        if (_useBroadcast)
        {
            var groupEp = new IPEndPoint(_group, _port);
            var limited = new IPEndPoint(IPAddress.Broadcast, _port);
            foreach (var l in GetLocalAddresses())
            {
                var s = SenderFor(l.Address);
                if (s is null) continue;
                TrySend(s, payload, groupEp);
                TrySend(s, payload, new IPEndPoint(l.Broadcast, _port));
                TrySend(s, payload, limited);
            }
        }

        IEnumerable<IPEndPoint> extra;
        try { extra = _extraTargets().ToList(); }
        catch (Exception ex) { Log.Error("extra targets", ex); extra = []; }
        foreach (var ep in extra) SendTo(ep, payload);
    }

    /// <summary>Unicast an announcement (used for replies and PEX introductions).</summary>
    public void SendTo(IPEndPoint ep, bool reply = false)
    {
        try { SendTo(ep, Json.Bytes(_make(false, reply))); }
        catch (Exception ex) { Log.Warn("unicast announce: " + ex.Message); }
    }

    private void SendTo(IPEndPoint ep, byte[] payload)
    {
        if (_rx is null) return;
        TrySend(_rx, payload, ep);
    }

    private Socket? SenderFor(IPAddress local)
    {
        var key = local.ToString();
        lock (_gate)
        {
            if (_senders.TryGetValue(key, out var s)) return s;
            try
            {
                s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                s.Bind(new IPEndPoint(local, 0));
                _senders[key] = s;
                return s;
            }
            catch (SocketException ex)
            {
                Log.Warn($"sender socket on {key}: {ex.SocketErrorCode}");
                return null;
            }
        }
    }

    private void TrySend(Socket s, byte[] payload, IPEndPoint ep)
    {
        try { s.SendTo(payload, ep); }
        catch (SocketException) { /* interface went away, unreachable, etc. */ }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        try { AnnounceNow(bye: true); } catch { /* ignore */ }
        _cts.Cancel();
        lock (_gate)
        {
            foreach (var s in _senders.Values) s.Dispose();
            _senders.Clear();
        }
        _rx?.Dispose();
    }
}
