using System.Net;
using LanChat.Core.Engine;

namespace LanChat.Tests;

/// <summary>
/// Real ChatNodes on loopback with fast timers. Each TestNet reserves a block of ports; discovery
/// uses unicast bootstrap to every slot in the block (no broadcast), exercising the same code paths
/// as manual peers / cross-subnet discovery.
/// </summary>
public sealed class TestNet : IDisposable
{
    private const int Slots = 12;
    private static int _next = 41000 + Random.Shared.Next(0, 500) * 2 * Slots;

    private readonly int _base = Interlocked.Add(ref _next, 2 * Slots) - 2 * Slots;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lanchat-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeFileStore? _files;

    /// <param name="files">file store (fake R2) used by every PC with internet.</param>
    public TestNet(FakeFileStore? files = null) => _files = files;
    private readonly List<string> _names = [];
    private readonly List<ChatNode> _live = [];
    private readonly Dictionary<string, string> _network = [];
    private readonly Dictionary<string, bool> _internet = [];

    /// <summary>Simulated separate networks: nodes only see nodes on the same named network.</summary>
    private bool SameNetwork(string me, IPEndPoint ep)
    {
        var slot = (ep.Port - _base) / 2;
        if (ep.Port < _base || slot >= _names.Count) return false;
        lock (_network) return _network.GetValueOrDefault(_names[slot]) == _network.GetValueOrDefault(me);
    }

    public void SetInternet(string name, bool on)
    {
        lock (_internet) _internet[name] = on;
    }

    private bool HasInternet(string name)
    {
        lock (_internet) return _internet.GetValueOrDefault(name);
    }

    /// <param name="live">Use the real Firebase database of this workspace instead of <paramref name="cloud"/>.</param>
    public ChatNode Start(string name, Action<ChatNode>? configure = null, string network = "lan", FakeCloud? cloud = null,
        bool internet = false, bool joinCloud = false, LanChat.Core.Cloud.CloudConfig? live = null, TimeSpan? directoryInterval = null,
        FakeFileStore? files = null)
    {
        var slot = _names.IndexOf(name);
        if (slot < 0) { _names.Add(name); slot = _names.Count - 1; }
        lock (_network) _network[name] = network;
        SetInternet(name, internet);
        var dir = Path.Combine(_root, name);
        var node = new ChatNode(new NodeOptions
        {
            DataDir = dir,
            DefaultDownloadsDir = Path.Combine(dir, "Downloads", "LanChat"),
            UdpPort = _base + slot * 2,
            TcpPort = _base + slot * 2 + 1,
            UseBroadcast = false,
            Bootstrap = Enumerable.Range(0, Slots).Select(i => new IPEndPoint(IPAddress.Loopback, _base + i * 2)).ToList(),
            AnnounceInterval = TimeSpan.FromMilliseconds(300),
            OnlineTimeout = TimeSpan.FromSeconds(2),
            TickInterval = TimeSpan.FromMilliseconds(200),
            PingInterval = TimeSpan.FromSeconds(2),
            Reachable = ep => SameNetwork(name, ep),
            CloudConfigFile = "",
            RtdbFactory = live is not null ? cfg => new GatedRtdb(new LanChat.Core.Cloud.RtdbClient(cfg.DbUrl), () => HasInternet(name))
                : cloud is null ? null : _ => new FakeRtdb(cloud, () => HasInternet(name)),
            CloudTick = TimeSpan.FromMilliseconds(200),
            CloudHeartbeat = TimeSpan.FromSeconds(1),
            CloudRetry = TimeSpan.FromMilliseconds(300),
            CloudDirectoryInterval = directoryInterval ?? TimeSpan.FromSeconds(1),
            CloudDirectoryGap = TimeSpan.FromMilliseconds(300),
            FileStoreFactory = (files ?? _files) is not { } fs ? null : (_, _) => fs.Client(() => HasInternet(name)),
            CloudMemberDelay = TimeSpan.FromSeconds(1),
        });
        if (ChatNode.HasIdentity(dir)) node.Load();
        else node.CreateProfile(name, name + " designation", null);
        if (joinCloud && (live?.ToInvite() ?? cloud?.Invite) is { } invite) node.UpdateSettings(s => s.CloudInvite = invite);
        configure?.Invoke(node);
        node.Start();
        _live.Add(node);
        return node;
    }

    public void Stop(ChatNode node)
    {
        _live.Remove(node);
        node.Dispose();
    }

    public static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 20000)
    {
        var start = Environment.TickCount64;
        while (Environment.TickCount64 - start < timeoutMs)
        {
            try { if (condition()) return; } catch { /* retry */ }
            await Task.Delay(100);
        }
        throw new TimeoutException("Timed out waiting for: " + what);
    }

    public static Task Sees(ChatNode a, ChatNode b) =>
        WaitUntil(() => a.GetPeer(b.MyUid) is { Online: true } && b.GetPeer(a.MyUid) is { Online: true },
            $"{a.MyCard.Name} <-> {b.MyCard.Name} discovery");

    public void Dispose()
    {
        foreach (var n in _live.ToList()) n.Dispose();
        if (Environment.GetEnvironmentVariable("LANCHAT_KEEP_TEST_DATA") is { Length: > 0 }) Console.WriteLine("test data: " + _root);
        else try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }
}
