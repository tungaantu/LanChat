using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace LanChat.App.Helpers;

public static class KnownFolders
{
    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>The user's Downloads folder (wherever they moved it), as Explorer shows it.</summary>
    public static string Downloads
    {
        get
        {
            try
            {
                if (SHGetKnownFolderPath(DownloadsId, 0, IntPtr.Zero, out var p) == 0)
                    try { return Marshal.PtrToStringUni(p)!; }
                    finally { Marshal.FreeCoTaskMem(p); }
            }
            catch { /* fall back below */ }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    /// <summary>Downloads\LanChat: where every file the user downloads or saves from the app goes by default.</summary>
    public static string LanChatDownloads => Path.Combine(Downloads, "LanChat");
}

public static class Shell
{
    public static void Open(string path) => Fmt.OpenShell(path);

    /// <summary>Windows' "Open with" dialog for the file.</summary>
    public static void OpenWith(string path)
    {
        try { Process.Start(new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {path}") { UseShellExecute = false }); }
        catch (Exception ex) { MessageBox.Show("Could not open: " + ex.Message, "LanChat"); }
    }

    public static void ShowInFolder(string path)
    {
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    public static void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }
}

/// <summary>
/// Watches files the user opened in another app (Word, Excel…) and reports when they are saved there, so the
/// chat can offer "Send updated file". Office saves through a temporary file and a rename, so creates and
/// renames count as changes too; reports are debounced and only fire when the write time really moved.
/// </summary>
public sealed class EditWatch : IDisposable
{
    private sealed class Item
    {
        public required FileSystemWatcher Watcher;
        public required string Conv;
        public required string MsgId;
        public DateTime Stamp;
        public DispatcherTimer? Timer;
    }

    private readonly Dictionary<string, Item> _items = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>(conversation, message, path) of a file that was changed outside the app. Raised on the UI thread.</summary>
    public event Action<string, string, string>? Changed;

    public void Watch(string path, string conv, string msgId)
    {
        path = Path.GetFullPath(path);
        if (_items.TryGetValue(path, out var known))
        {
            known.Conv = conv;
            known.MsgId = msgId;
            return;
        }
        var dir = Path.GetDirectoryName(path);
        if (dir is null || !Directory.Exists(dir)) return;
        var w = new FileSystemWatcher(dir, Path.GetFileName(path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
        };
        var item = new Item { Watcher = w, Conv = conv, MsgId = msgId, Stamp = Stamp(path) };
        void Poke() => Application.Current?.Dispatcher.BeginInvoke(() => Debounce(path, item));
        w.Changed += (_, _) => Poke();
        w.Created += (_, _) => Poke();
        w.Renamed += (_, e) => { if (string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase)) Poke(); };
        w.EnableRaisingEvents = true;
        _items[path] = item;
    }

    private void Debounce(string path, Item item)
    {
        if (item.Timer is null)
        {
            item.Timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1.5) };
            item.Timer.Tick += (_, _) => { item.Timer.Stop(); Check(path, item); };
        }
        item.Timer.Stop();
        item.Timer.Start();
    }

    private void Check(string path, Item item)
    {
        var s = Stamp(path);
        if (s == default || s == item.Stamp) return;
        if (!Readable(path)) { item.Timer!.Start(); return; } // still being written
        item.Stamp = s;
        Changed?.Invoke(item.Conv, item.MsgId, path);
    }

    private static DateTime Stamp(string p)
    {
        try { return File.Exists(p) ? File.GetLastWriteTimeUtc(p) : default; }
        catch { return default; }
    }

    private static bool Readable(string p)
    {
        try
        {
            using var _ = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        foreach (var i in _items.Values)
        {
            i.Timer?.Stop();
            i.Watcher.Dispose();
        }
        _items.Clear();
    }
}
