using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using LanChat.App.Helpers;
using LanChat.App.ViewModels;
using LanChat.App.Views;
using LanChat.Core.Engine;
using LanChat.Core.Util;

namespace LanChat.App;

public partial class App : Application
{
    private ChatNode? _node;
    private MainWindow? _main;
    private MainViewModel? _vm;
    private System.Windows.Forms.NotifyIcon? _tray;
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private bool _trayHintShown;
    private string? _lastNotifiedConv;
    private string _label = "LanChat";

    /// <param name="Cloud">null = default workspace lookup, "" = none, otherwise a workspace file.</param>
    /// <param name="Label">shown in the title bar and tray (several test accounts on one PC).</param>
    /// <param name="Tile">(index, count): place the window as one of several side by side.</param>
    private sealed record Args(string DataDir, int Udp, int Tcp, bool Minimized, List<string> Peers,
        string? Cloud, bool NoInternet, string? Label, (int I, int N)? Tile);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log.Error("Unhandled", ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("Unobserved task", ex.Exception); ex.SetObserved(); };

        var args = ParseArgs(e.Args);
        Directory.CreateDirectory(args.DataDir);

        // One instance per profile folder: a second launch just brings the running window forward.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(args.DataDir.ToLowerInvariant())))[..16];
        _instanceMutex = new Mutex(true, $"LanChat.Instance.{key}", out var first);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $"LanChat.Show.{key}");
        if (!first)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }

        Log.Info($"LanChat starting, data={args.DataDir}");
        // The colour theme is applied before any window opens (setup window included).
        ThemeManager.Apply(UiState.Load(args.DataDir).Theme);

        _node = new ChatNode(new NodeOptions
        {
            DataDir = args.DataDir,
            UdpPort = args.Udp,
            TcpPort = args.Tcp,
            Thumbnailer = Images.Thumbnail,
            Bootstrap = args.Peers.SelectMany(p => ChatNode.ParseManualPeer(p, args.Udp, expandCidr: false)).ToList(),
            CloudConfigFile = args.Cloud,
            DefaultDownloadsDir = Helpers.KnownFolders.LanChatDownloads,
            // Testing aid: behave exactly like a PC whose network has no internet access.
            RtdbFactory = args.NoInternet ? _ => new Core.Cloud.NoInternetRtdb() : null,
        });
        if (args.NoInternet) Log.Info("--no-internet: simulating a PC without internet access");

        if (!ChatNode.HasIdentity(args.DataDir))
        {
            var setup = new SetupWindow(_node);
            if (setup.ShowDialog() != true)
            {
                Shutdown();
                return;
            }
        }
        else
        {
            try { _node.Load(); }
            catch (Exception ex)
            {
                Log.Error("Profile load failed", ex);
                MessageBox.Show("Your LanChat profile could not be opened on this Windows account.\n\n" + ex.Message +
                                $"\n\nData folder: {args.DataDir}", "LanChat", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
                return;
            }
        }

        try { _node.Start(); }
        catch (Exception ex)
        {
            Log.Error("Network start failed", ex);
            MessageBox.Show("LanChat could not start networking: " + ex.Message, "LanChat", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        _vm = new MainViewModel(_node);
        _vm.Notify += OnIncoming;
        if (args.Label is { Length: > 0 } label) _label = "LanChat — " + label;
        _main = new MainWindow(_vm, _label, args.Tile);
        MainWindow = _main;
        CreateTray();
        if (args.Minimized) _main.Hide();
        else _main.Show();

        var signal = _showSignal;
        new Thread(() =>
        {
            while (signal.WaitOne())
                Dispatcher.BeginInvoke(ShowMain);
        }) { IsBackground = true, Name = "show-signal" }.Start();
    }

    private static Args ParseArgs(string[] argv)
    {
        var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanChat");
        string? data = null;
        int udp = Core.Net.Ports.Udp, tcp = Core.Net.Ports.Tcp;
        var minimized = false;
        var peers = new List<string>();
        string? cloud = null, label = null, profile = null;
        var noInternet = false;
        (int, int)? tile = null;
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i].ToLowerInvariant();
            string? Next() => i + 1 < argv.Length ? argv[++i] : null;
            switch (a)
            {
                case "--data": data = Next(); break;
                case "--profile":
                    var name = Next();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        profile = string.Concat(name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
                        data = Path.Combine(baseDir, "profiles", profile);
                    }
                    break;
                case "--cloud":
                    var c = Next();
                    if (c is not null) cloud = c.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : Path.GetFullPath(c);
                    break;
                case "--no-internet": noInternet = true; break;
                case "--label": label = Next(); break;
                case "--tile":
                    var parts = (Next() ?? "").Split('/');
                    if (parts.Length == 2 && int.TryParse(parts[0], out var ti) && int.TryParse(parts[1], out var tn) && tn >= 1 && ti >= 1 && ti <= tn)
                        tile = (ti, tn);
                    break;
                case "--udp": if (int.TryParse(Next(), out var u)) udp = u; break;
                case "--tcp": if (int.TryParse(Next(), out var t)) tcp = t; break;
                case "--minimized": minimized = true; break;
                case "--peer": if (Next() is { } p) peers.Add(p); break;
            }
        }
        return new Args(Path.GetFullPath(data ?? baseDir), udp, tcp, minimized, peers, cloud, noInternet, label ?? profile, tile);
    }

    // ───────────────────────── tray & notifications ─────────────────────────

    private void CreateTray()
    {
        var iconStream = GetResourceStream(new Uri("pack://application:,,,/Assets/lanchat.ico"))?.Stream;
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = iconStream is null ? System.Drawing.SystemIcons.Application : new System.Drawing.Icon(iconStream),
            Text = Trim63(_label),
            Visible = true,
        };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open LanChat", null, (_, _) => ShowMain());
        menu.Items.Add("All users", null, (_, _) => { ShowMain(); if (_vm is not null) _vm.IsUsers = true; });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) ShowMain(); };
        _tray.BalloonTipClicked += (_, _) =>
        {
            ShowMain();
            if (_lastNotifiedConv is { } c) _vm?.OpenConversation(c);
        };
        if (_vm is not null)
            _vm.UnreadChanged += n => { if (_tray is not null) _tray.Text = Trim63(n > 0 ? $"{_label} — {n} unread" : _label); };
    }

    private static string Trim63(string s) => s.Length <= 63 ? s : s[..63]; // NotifyIcon.Text limit

    private void ShowMain() => _main?.BringToFront();

    public void ShowTrayHintOnce()
    {
        if (_trayHintShown || _tray is null) return;
        _trayHintShown = true;
        _tray.ShowBalloonTip(4000, "LanChat is still running",
            "You'll keep receiving messages. Right-click the tray icon and choose Exit to quit.", System.Windows.Forms.ToolTipIcon.Info);
    }

    private void OnIncoming(IncomingNotice n)
    {
        if (_node is null || _main is null) return;
        var conv = _node.GetConversation(n.Conv);
        if (conv?.Muted == true) return;
        var viewing = _main.IsActive && _vm?.Current?.Id == n.Conv;
        if (viewing) return;
        if (_node.Settings.Sounds) Sound.Chime();
        if (_node.Settings.Popups && _tray is not null)
        {
            _lastNotifiedConv = n.Conv;
            var title = n.IsGroup ? $"{n.ConvTitle}" : n.AuthorName;
            var body = n.IsGroup ? $"{n.AuthorName}: {n.Preview}" : n.Preview;
            if (body.Length > 200) body = body[..200] + "…";
            _tray.ShowBalloonTip(5000, title, body, System.Windows.Forms.ToolTipIcon.None);
        }
    }

    // ───────────────────────── shutdown & errors ─────────────────────────

    public void ExitApp()
    {
        if (_main is not null)
        {
            _main.AllowClose = true;
            _main.Close();
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
            _node?.Dispose();
            Log.Info("LanChat stopped");
        }
        catch { /* best effort */ }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("UI exception", e.Exception);
        MessageBox.Show("Something went wrong: " + e.Exception.Message + "\n\nDetails were written to the log.", "LanChat",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
