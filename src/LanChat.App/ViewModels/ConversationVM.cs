using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanChat.App.Helpers;
using LanChat.Core.Engine;
using LanChat.Core.Model;
using LanChat.Docs;
using Microsoft.Win32;

namespace LanChat.App.ViewModels;

public abstract class RowVM : ObservableObject
{
    public abstract string Key { get; }
}

public sealed class DateRowVM(DateTime day) : RowVM
{
    public override string Key { get; } = "date:" + day.ToString("yyyyMMdd");
    public string Label { get; } = Fmt.DayLabel(day);
}

public sealed partial class SystemRowVM(string id) : RowVM
{
    public override string Key { get; } = id;
    [ObservableProperty] private string _text = "";
}

public sealed partial class MessageVM(string id) : RowVM
{
    private static readonly string[] NameColors =
        ["#E542A3", "#1F7AEC", "#FF8F2C", "#02A698", "#7F66FF", "#D7263D", "#009DE2", "#6A994E", "#C2185B", "#8E5A2B"];

    public override string Key { get; } = id;
    public string Id => Key;

    [ObservableProperty] private bool _isMine;
    [ObservableProperty] private string _authorUid = "";
    [ObservableProperty] private string _authorName = "";
    [ObservableProperty] private Brush _authorBrush = Brushes.Black;
    [ObservableProperty] private bool _showSender;
    [ObservableProperty] private bool _firstInRun;
    [ObservableProperty] private string? _text;
    [ObservableProperty] private bool _hasText;
    [ObservableProperty] private string _time = "";
    [ObservableProperty] private string _meta = "";
    [ObservableProperty] private string _spacer = "";
    [ObservableProperty] private MsgStatus? _status;
    [ObservableProperty] private bool _edited;
    [ObservableProperty] private bool _deleted;
    [ObservableProperty] private bool _forwarded;
    [ObservableProperty] private CornerRadius _corner = new(8);
    [ObservableProperty] private Thickness _rowMargin = new(0, 1, 0, 1);

    [ObservableProperty] private bool _hasFile;
    [ObservableProperty] private bool _isImage;
    [ObservableProperty] private bool _isDoc;
    [ObservableProperty] private string? _fileName;
    [ObservableProperty] private string? _fileInfo;
    [ObservableProperty] private string? _fileExt;
    [ObservableProperty] private ImageSource? _image;
    [ObservableProperty] private double _imageWidth;
    [ObservableProperty] private double _imageHeight;
    [ObservableProperty] private bool _complete;
    [ObservableProperty] private bool _downloading;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string? _blobId;
    /// <summary>A copy is in the Downloads folder (or wherever the user saved it).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionLabel), nameof(ActionGlyph), nameof(ActionTip))]
    private bool _saved;
    /// <summary>The built-in viewer can show it (PDF, Word, Excel, CSV, text, image).</summary>
    public bool CanPreview => FileName is { } n && DocTypes.Detect(n) != DocKind.None;

    /// <summary>Colour of the file-type badge (PDF red, Word blue, Excel green, …).</summary>
    public Brush FileBrush => FileColors.For(FileName);
    public string OpenTip => CanPreview ? "Open in LanChat's built-in viewer" : "Open with the default app";
    private string AppName => DocTypes.AppName(FileName ?? "");

    /// <summary>Second button on the file card: Download, then "Open in Excel/Word/…" (or Show in folder).</summary>
    public string ActionLabel => !Saved ? "Download" : AppName != "default app" ? "Open in " + AppName : CanPreview ? "Open in app" : "Show in folder";
    public string ActionGlyph => !Saved ? "" : AppName != "default app" || CanPreview ? "" : "";
    public string ActionTip => !Saved
        ? "Save a copy in the Downloads folder"
        : AppName != "default app" ? $"Open the downloaded copy in {AppName}. Save it there and LanChat offers to send the update."
        : CanPreview ? "Open the downloaded copy with its default Windows app" : "Show the downloaded file in its folder";
    /// <summary>A partly received file shows its progress.</summary>
    public bool ShowProgress => !Complete && (Downloading || Progress > 0);
    partial void OnCompleteChanged(bool value) => OnPropertyChanged(nameof(ShowProgress));
    partial void OnDownloadingChanged(bool value) => OnPropertyChanged(nameof(ShowProgress));
    partial void OnProgressChanged(double value) => OnPropertyChanged(nameof(ShowProgress));
    partial void OnFileNameChanged(string? value)
    {
        foreach (var p in new[] { nameof(FileBrush), nameof(OpenTip), nameof(ActionLabel), nameof(ActionGlyph), nameof(ActionTip), nameof(CanPreview) })
            OnPropertyChanged(p);
    }

    [ObservableProperty] private bool _hasReply;
    [ObservableProperty] private string? _replyAuthor;
    [ObservableProperty] private string? _replyText;
    [ObservableProperty] private string? _replyTo;
    [ObservableProperty] private Brush _replyBrush = Brushes.Teal;

    [ObservableProperty] private string? _reactionsText;
    [ObservableProperty] private bool _hasReactions;
    [ObservableProperty] private string? _reactionsTooltip;
    public string? MyReaction { get; private set; }
    public bool CanEdit { get; private set; }
    public bool CanDeleteForEveryone { get; private set; }
    public long Ts { get; private set; }
    private bool _fullImageRequested;

    public override string ToString() => (IsMine ? "You" : AuthorName) + ": " + (HasText ? Text : FileName) + ", " + Time;

    public static Brush NameBrush(string uid)
    {
        var h = 0;
        foreach (var ch in uid) h = unchecked(h * 31 + ch);
        var b = (SolidColorBrush)new BrushConverter().ConvertFrom(NameColors[Math.Abs(h % NameColors.Length)])!;
        b.Freeze();
        return b;
    }

    public void Update(MessageView m, bool isGroup, bool firstInRun, ChatNode node)
    {
        Ts = m.Ts;
        IsMine = m.IsMine;
        AuthorUid = m.Author;
        AuthorName = m.AuthorName;
        AuthorBrush = NameBrush(m.Author);
        FirstInRun = firstInRun;
        ShowSender = isGroup && !m.IsMine && firstInRun && !m.Deleted;
        Corner = firstInRun ? (m.IsMine ? new CornerRadius(8, 0, 8, 8) : new CornerRadius(0, 8, 8, 8)) : new CornerRadius(8);
        RowMargin = new Thickness(0, firstInRun ? 10 : 1, 0, 1);
        Deleted = m.Deleted;
        Forwarded = m.Forwarded && !m.Deleted;
        Edited = m.Edited;
        Text = m.Deleted ? (m.IsMine ? "You deleted this message" : "This message was deleted") : m.Text;
        HasText = !string.IsNullOrEmpty(Text);
        Time = Fmt.Time(m.Ts);
        Meta = (m.Edited ? "Edited  " : "") + Time;
        // Reserve room for the time/ticks overlay. Leading normal space = allowed break point; the rest is
        // non-breaking (NBSP / FIGURE SPACE) so WPF can't drop it as trailing whitespace on a wrapped line.
        Spacer = "  " + Meta.Replace(' ', ' ') + (m.IsMine ? (m.Status == MsgStatus.Cloud ? "      " : "    ") : " ");
        Status = m.IsMine && !m.Deleted ? m.Status : null;
        CanEdit = m.CanEdit;
        CanDeleteForEveryone = m.CanDeleteForEveryone;

        HasReply = m.ReplyTo is not null && !m.Deleted;
        ReplyTo = m.ReplyTo;
        ReplyAuthor = m.ReplyAuthorName;
        ReplyText = m.ReplyText;

        if (m.File is { } f)
        {
            HasFile = true;
            IsImage = f.IsImage && f.Thumb is not null;
            IsDoc = !IsImage;
            FileName = f.Name;
            var ext = Path.GetExtension(f.Name).TrimStart('.').ToUpperInvariant();
            FileExt = ext.Length is > 0 and <= 4 ? ext : "FILE";
            FileInfo = (ext.Length > 0 ? ext + " · " : "") + Fmt.Size(f.Size);
            Complete = f.Complete;
            BlobId = f.BlobId;
            Downloading = !f.Complete && node.IsDownloading(f.BlobId);
            Progress = f.Total > 0 ? 100.0 * f.Have / f.Total : 0;
            Saved = f.Complete && node.GetSavedCopy(m.Id) is not null;
            if (IsImage)
            {
                var w = f.W > 0 ? f.W : 320;
                var h = f.H > 0 ? f.H : 240;
                var scale = Math.Min(1.0, Math.Min(330.0 / w, 330.0 / h));
                ImageWidth = Math.Max(120, w * scale);
                ImageHeight = Math.Max(80, h * scale);
                if (Image is null) Image = Images.From(f.Thumb);
                if (f.Complete && !_fullImageRequested) LoadFullImage(node);
            }
        }
        else
        {
            HasFile = IsImage = IsDoc = false;
        }

        HasReactions = m.Reactions.Count > 0;
        ReactionsText = string.Join("  ", m.Reactions.Select(r => r.Count > 1 ? $"{r.Emoji} {r.Count}" : r.Emoji));
        ReactionsTooltip = string.Join("\n", m.Reactions.Select(r => $"{r.Emoji}  {r.Names}"));
        MyReaction = m.Reactions.FirstOrDefault(r => r.Mine)?.Emoji;
    }

    private void LoadFullImage(ChatNode node)
    {
        _fullImageRequested = true;
        var id = Id;
        _ = Task.Run(() =>
        {
            var bytes = node.GetImageBytes(id, 25L * 1024 * 1024);
            var img = Images.From(bytes, 660);
            if (img is not null) Application.Current?.Dispatcher.BeginInvoke(() => Image = img);
        });
    }
}

public sealed partial class ConversationVM : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly Dictionary<string, RowVM> _rows = [];
    private readonly DispatcherTimer _typingTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private ChatNode Node => _main.Node;

    public string Id { get; }
    public bool IsGroup { get; }
    public string? PeerUid { get; private set; }
    public ObservableCollection<RowVM> Rows { get; } = [];
    public ObservableCollection<MemberVM> Members { get; } = [];

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string? _peerEmpId;
    [ObservableProperty] private string? _peerMobile;
    [ObservableProperty] private string? _peerOffice;
    /// <summary>Employee IDs invited to this group who haven't joined LanChat yet.</summary>
    [ObservableProperty] private string? _pendingText;
    [ObservableProperty] private ImageSource? _avatar;
    [ObservableProperty] private bool _online;
    [ObservableProperty] private string _draft = "";
    [ObservableProperty] private MessageVM? _replyingTo;
    [ObservableProperty] private MessageVM? _editing;
    [ObservableProperty] private bool _canPost = true;
    [ObservableProperty] private bool _isAdmin;
    [ObservableProperty] private string? _description;
    [ObservableProperty] private string? _designation;
    [ObservableProperty] private string? _typingText;
    [ObservableProperty] private bool _muted;
    [ObservableProperty] private bool _blocked;
    [ObservableProperty] private string? _peerIp;
    [ObservableProperty] private string? _safetyNumber;
    [ObservableProperty] private bool _keyChanged;
    [ObservableProperty] private int _memberCount;
    [ObservableProperty] private bool _editingInfo;
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editDescription = "";

    public string AvatarKey => PeerUid ?? Id;
    public string InfoTitle => IsGroup ? "Group info" : "Contact info";
    public string MuteText => Muted ? "Unmute notifications" : "Mute notifications";
    public string BlockText => Blocked ? $"Unblock {Title}" : $"Block {Title}";
    public bool CanLeave => IsGroup && CanPost;
    partial void OnMutedChanged(bool value) => OnPropertyChanged(nameof(MuteText));
    partial void OnBlockedChanged(bool value) => OnPropertyChanged(nameof(BlockText));
    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(BlockText));
    partial void OnCanPostChanged(bool value) => OnPropertyChanged(nameof(CanLeave));

    public bool HasReplyOrEdit => ReplyingTo is not null || Editing is not null;
    public string ReplyBarTitle => Editing is not null ? "Edit message" : ReplyingTo?.IsMine == true ? "You" : ReplyingTo?.AuthorName ?? "";
    public string? ReplyBarText => Editing?.Text ?? (ReplyingTo is { } r ? r.HasText ? r.Text : r.FileName : null);
    partial void OnReplyingToChanged(MessageVM? value) => NotifyBar();
    partial void OnEditingChanged(MessageVM? value) => NotifyBar();
    private void NotifyBar()
    {
        OnPropertyChanged(nameof(HasReplyOrEdit));
        OnPropertyChanged(nameof(ReplyBarTitle));
        OnPropertyChanged(nameof(ReplyBarText));
    }

    /// <summary>Raised after rows changed; bool = a message I just sent (always scroll).</summary>
    public event Action<bool>? RowsUpdated;
    public event Action? FocusComposer;

    public ConversationVM(MainViewModel main, string id)
    {
        _main = main;
        Id = id;
        IsGroup = id.StartsWith("g:", StringComparison.Ordinal);
        _typingTimer.Tick += (_, _) => { _typingTimer.Stop(); TypingText = null; UpdateSubtitle(); };
        Draft = Node.GetConversation(id)?.Draft ?? "";
    }

    private ConversationView? _view;

    public void Load(bool mine = false)
    {
        _view = Node.GetConversation(Id);
        if (_view is not null) UpdateHeader(_view);

        var msgs = Node.GetMessages(Id);
        var list = new List<RowVM>(msgs.Count + 8);
        DateTime? lastDay = null;
        MessageView? prev = null;
        foreach (var m in msgs)
        {
            var day = Fmt.Local(m.Ts).Date;
            if (lastDay != day)
            {
                var key = "date:" + day.ToString("yyyyMMdd");
                if (!_rows.TryGetValue(key, out var dr)) _rows[key] = dr = new DateRowVM(day);
                list.Add(dr);
                lastDay = day;
                prev = null;
            }
            if (m.IsSystem)
            {
                if (!_rows.TryGetValue(m.Id, out var sr)) _rows[m.Id] = sr = new SystemRowVM(m.Id);
                ((SystemRowVM)sr).Text = m.Text ?? "";
                list.Add(sr);
                prev = null;
                continue;
            }
            if (!_rows.TryGetValue(m.Id, out var row)) _rows[m.Id] = row = new MessageVM(m.Id);
            var first = prev is null || prev.Author != m.Author || m.Ts - prev.Ts > 10 * 60_000;
            ((MessageVM)row).Update(m, IsGroup, first, Node);
            list.Add(row);
            prev = m;
        }
        ListSync.Apply(Rows, list);
        RowsUpdated?.Invoke(mine);
    }

    public void UpdateHeader(ConversationView v)
    {
        Title = v.Title;
        Avatar = Images.From(v.Avatar, 200);
        Online = v.Online;
        CanPost = !v.Left;
        IsAdmin = v.IsAdmin;
        Description = v.Description;
        Muted = v.Muted;
        MemberCount = v.MemberCount;
        PeerUid = v.PeerUid;
        OnPropertyChanged(nameof(AvatarKey));
        Designation = v.PeerDesignation;
        if (!IsGroup && v.PeerUid is { } p && Node.GetPeer(p) is { } peer)
        {
            Blocked = peer.Blocked;
            PeerIp = peer.Ip;
            PeerEmpId = peer.EmpId is null ? null : "Employee ID: " + peer.EmpId;
            PeerMobile = peer.Mobile is null ? null : "Mobile: " + peer.Mobile;
            PeerOffice = peer.SameOffice ? "Your office" : peer.Office is null ? null : "Office network " + peer.Office;
            KeyChanged = peer.KeyChanged;
            SafetyNumber ??= Node.SafetyNumberWith(p);
        }
        UpdateSubtitle();
    }

    private void UpdateSubtitle()
    {
        if (TypingText is not null) { Subtitle = TypingText; return; }
        if (_view is null) return;
        if (IsGroup)
        {
            var names = Node.GetMembers(Id).Select(m => m.IsMe ? "You" : m.Name).ToList();
            Subtitle = _view.Left ? "You're no longer a member" : string.Join(", ", names.Take(12)) + (names.Count > 12 ? "…" : "");
        }
        else
        {
            Subtitle = Blocked ? "blocked" : _view.PeerReach switch
            {
                PeerReach.Lan => "online",
                PeerReach.Internet => "online · via internet",
                PeerReach.Office => "online · on another office network",
                _ => Fmt.LastSeen(_view.PeerLastSeen),
            };
        }
    }

    public void LoadMembers()
    {
        var list = Node.GetMembers(Id).Select(m => new MemberVM
        {
            Uid = m.Uid, Name = m.Name, Designation = m.Designation, Avatar = Images.From(m.Avatar, 96),
            Admin = m.Admin, Online = m.Online, Remote = !m.IsMe && m.Reach is PeerReach.Internet or PeerReach.Office, IsMe = m.IsMe,
        }).ToList();
        Members.Clear();
        foreach (var m in list) Members.Add(m);
        var pending = Node.PendingEmployeeIds(Id);
        PendingText = pending.Count == 0 ? null : "Waiting to join (employee ID): " + string.Join(", ", pending) +
            ". They are added automatically when they install LanChat and enter this ID in Settings.";
    }

    public void ShowTyping(string uid)
    {
        var name = Node.GetPeer(uid)?.Name ?? "Someone";
        TypingText = IsGroup ? $"{name} is typing…" : "typing…";
        Subtitle = TypingText;
        _typingTimer.Stop();
        _typingTimer.Start();
    }

    public void UpdateProgress(string blobId, int have, int total)
    {
        foreach (var r in Rows)
            if (r is MessageVM m && m.BlobId == blobId)
            {
                m.Progress = total > 0 ? 100.0 * have / total : 0;
                m.Downloading = have < total;
            }
    }

    partial void OnDraftChanged(string value)
    {
        if (!string.IsNullOrEmpty(value) && Editing is null) Node.SendTyping(Id);
    }

    public void SaveDraft() => Node.SaveDraft(Id, Editing is null ? Draft : null);

    // ───────────────────────── composer ─────────────────────────

    [RelayCommand]
    private async Task Send()
    {
        var text = Draft.Trim();
        if (text.Length == 0) return;
        try
        {
            if (Editing is { } e)
            {
                Draft = "";
                Editing = null;
                await Node.EditAsync(e.Id, text);
            }
            else
            {
                var reply = ReplyingTo?.Id;
                Draft = "";
                ReplyingTo = null;
                await Node.SendTextAsync(Id, text, reply);
            }
            Node.SaveDraft(Id, null);
            Load(mine: true);
        }
        catch (Exception ex)
        {
            Draft = text;
            MessageBox.Show(ex.Message, "LanChat", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void Attach()
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Send files" };
        if (dlg.ShowDialog() == true) _ = SendFiles(dlg.FileNames);
    }

    public async Task SendFiles(IEnumerable<string> paths)
    {
        var reply = ReplyingTo?.Id;
        ReplyingTo = null;
        foreach (var p in paths)
        {
            try
            {
                if (Directory.Exists(p)) { MessageBox.Show("Folders can't be sent. Zip the folder first.", "LanChat"); continue; }
                await Node.SendFileAsync(Id, p, null, reply);
                reply = null;
                Load(mine: true);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not send {Path.GetFileName(p)}: {ex.Message}", "LanChat", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    [RelayCommand]
    private void CancelReplyEdit()
    {
        if (Editing is not null) Draft = "";
        Editing = null;
        ReplyingTo = null;
    }

    // ───────────────────────── message actions ─────────────────────────

    public void Reply(MessageVM m)
    {
        Editing = null;
        ReplyingTo = m;
        FocusComposer?.Invoke();
    }

    public void Edit(MessageVM m)
    {
        ReplyingTo = null;
        Editing = m;
        Draft = m.Text ?? "";
        FocusComposer?.Invoke();
    }

    public async void React(MessageVM m, string emoji)
    {
        try { await Node.ReactAsync(m.Id, m.MyReaction == emoji ? "" : emoji); Load(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    public void Copy(MessageVM m)
    {
        if (m.Text is { } t) Clipboard.SetText(t);
    }

    public void DeleteForMe(MessageVM m)
    {
        if (MessageBox.Show("Delete this message for you?", "Delete message", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        Node.DeleteForMe(m.Id);
        Load();
    }

    public async void DeleteForEveryone(MessageVM m)
    {
        if (MessageBox.Show("Delete this message for everyone? It will be removed from all members' devices, including those currently offline when they reconnect.",
                "Delete for everyone", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        try { await Node.DeleteForEveryoneAsync(m.Id); Load(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    /// <summary>Click on a file: show it in the built-in viewer (or the default app for other kinds).</summary>
    public void OpenFile(MessageVM m)
    {
        if (!m.Complete)
        {
            if (m.IsImage) Download(m);
            else DownloadToFolder(m);
            return;
        }
        var path = Node.MaterializeFile(m.Id);
        if (path is null) { MessageBox.Show("The file could not be decrypted or is incomplete.", "LanChat"); return; }
        if (DocTypes.Detect(path) != DocKind.None) Views.DocumentWindow.Show(Application.Current.MainWindow, new DocHost(this, m), path);
        else OpenExternal(m, null, false);
    }

    /// <summary>
    /// Opens the file in another app (Word, Excel, …) from the Downloads folder, so it stays there for later,
    /// and offers "Send updated file" when it is saved in that app.
    /// </summary>
    public void OpenExternal(MessageVM m, string? path, bool chooseApp)
    {
        if (!m.Complete) { DownloadToFolder(m); return; }
        path ??= Node.SaveToDownloads(m.Id);
        if (path is null) { MessageBox.Show("The file could not be saved to the Downloads folder.", "LanChat"); return; }
        m.Saved = true;
        if (chooseApp) Shell.OpenWith(path); else Shell.Open(path);
        _main.Edits.Watch(path, Id, m.Id);
    }

    /// <summary>Saves the file to Downloads\LanChat without opening it (fetching it first if needed).</summary>
    public void DownloadToFolder(MessageVM m)
    {
        if (!m.Complete)
        {
            if (m.BlobId is { } blob) _main.SaveWhenDownloaded(blob, m.Id);
            Download(m);
            _main.Toast($"Downloading {m.FileName}… it will be saved to {MainViewModel.PrettyPath(Node.DownloadsDir)}");
            return;
        }
        var path = Node.SaveToDownloads(m.Id);
        if (path is null) { MessageBox.Show("Saving failed (file incomplete or corrupt).", "LanChat"); return; }
        m.Saved = true;
        _main.Toast($"Saved to {MainViewModel.PrettyPath(path)}", "Show in folder", () => Shell.ShowInFolder(path));
    }

    public void MarkSaved(string msgId)
    {
        foreach (var r in Rows)
            if (r is MessageVM m && m.Id == msgId) m.Saved = true;
    }

    public void ShowInFolder(MessageVM m)
    {
        var path = Node.GetSavedCopy(m.Id) ?? (m.Complete ? Node.SaveToDownloads(m.Id) : null);
        if (path is null) return;
        m.Saved = true;
        Shell.ShowInFolder(path);
    }

    public void SaveFile(MessageVM m)
    {
        if (!m.Complete) { Download(m); return; }
        var dlg = new SaveFileDialog { FileName = m.FileName ?? "file", Title = "Save file" };
        try { Directory.CreateDirectory(Node.DownloadsDir); dlg.InitialDirectory = Node.DownloadsDir; } catch { /* dialog picks a folder */ }
        if (dlg.ShowDialog() != true) return;
        if (!Node.SaveFileAs(m.Id, dlg.FileName)) { MessageBox.Show("Saving failed (file incomplete or corrupt).", "LanChat"); return; }
        Node.RememberSavedCopy(m.Id, dlg.FileName);
        m.Saved = true;
    }

    public void Download(MessageVM m)
    {
        Node.RequestDownload(m.Id);
        m.Downloading = true;
    }

    /// <summary>
    /// Lets the user pick chats: existing chats and groups first, then everyone else on the network (a chat with
    /// them is created when picked). Returns conversation ids.
    /// </summary>
    private List<string> PickChats(Window owner, string title)
    {
        var blocked = _main.Node.GetPeers().Where(p => p.Blocked).Select(p => p.Uid).ToHashSet();
        var convs = _main.Node.GetConversations().Where(c => !c.Left && (c.PeerUid is null || !blocked.Contains(c.PeerUid))).ToList();
        var picks = convs.Select(c => new PickVM
        {
            Id = c.Id, Title = c.Title, Subtitle = c.Kind == ConvKind.Group ? $"Group · {c.MemberCount} members" : c.PeerDesignation,
            Avatar = Images.From(c.Avatar, 96), IsGroup = c.Kind == ConvKind.Group, Online = c.Online,
            AvatarKey = c.PeerUid ?? c.Id, Remote = c.Kind == ConvKind.Direct && c.PeerReach is PeerReach.Internet or PeerReach.Office,
        }).ToList();
        var withChat = convs.Where(c => c.PeerUid is not null).Select(c => c.PeerUid!).ToHashSet();
        foreach (var p in _main.Node.GetPeers().OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (p.Blocked || p.Uid == _main.Node.MyUid || withChat.Contains(p.Uid)) continue;
            picks.Add(new PickVM
            {
                Id = PeerPrefix + p.Uid, Title = p.Name, Subtitle = p.Designation is { Length: > 0 } d ? d + " · new chat" : "New chat",
                Avatar = Images.From(p.Avatar, 96), Online = p.Online, AvatarKey = p.Uid,
                Remote = !p.Online && p.Reach is PeerReach.Internet or PeerReach.Office,
            });
        }
        return Views.PickerWindow.Pick(owner, title, picks, multi: true)
            .Select(id => id.StartsWith(PeerPrefix, StringComparison.Ordinal) ? _main.Node.OpenDirect(id[PeerPrefix.Length..]) : id)
            .ToList();
    }

    private const string PeerPrefix = "u:";

    public async void Forward(MessageVM m, Window owner)
    {
        foreach (var target in PickChats(owner, "Forward message to"))
        {
            try { await Node.ForwardAsync(m.Id, target); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
        }
    }

    /// <summary>"Send to…" from the document window: the edited copy as a new file, or the original forwarded.</summary>
    public async Task SendToChats(Window owner, MessageVM m, string? editedPath)
    {
        var chosen = PickChats(owner, editedPath is null ? "Send this file to" : "Send the edited copy to");
        foreach (var target in chosen)
        {
            if (editedPath is null) await Node.ForwardAsync(m.Id, target);
            else await Node.SendFileAsync(target, editedPath);
        }
        if (chosen.Count > 0) _main.Toast(chosen.Count == 1 ? "Sent" : $"Sent to {chosen.Count} chats");
        if (chosen.Contains(Id)) Load();
    }

    // ── a file opened in another app was saved there ──

    [ObservableProperty] private string? _updatedFileName;
    [ObservableProperty] private bool _hasUpdatedFile;
    private string? _updatedFilePath, _updatedFileMsg;

    public void ShowUpdatedFile(string msgId, string path)
    {
        _updatedFileMsg = msgId;
        _updatedFilePath = path;
        UpdatedFileName = Path.GetFileName(path);
        HasUpdatedFile = CanPost;
    }

    [RelayCommand]
    private async Task SendUpdatedFile()
    {
        if (_updatedFilePath is not { } path) return;
        HasUpdatedFile = false;
        _main.ClearUpdatedFile(Id);
        try
        {
            await Node.SendFileAsync(Id, path, null, _updatedFileMsg is { } r && Node.GetFileMeta(r) is not null ? r : null);
            Load();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    [RelayCommand]
    private void DismissUpdatedFile()
    {
        HasUpdatedFile = false;
        _main.ClearUpdatedFile(Id);
    }

    private sealed class DocHost(ConversationVM c, MessageVM m) : Views.IDocumentHost
    {
        public string FileName => m.FileName ?? "file";
        public string Subtitle => $"{From} · {m.FileInfo} · {Fmt.Time(m.Ts)}";
        private string From => (m.IsMine, c.IsGroup) switch
        {
            (true, true) => $"You in {c.Title}",
            (true, false) => $"You to {c.Title}",
            (false, true) => $"{m.AuthorName} in {c.Title}",
            _ => m.AuthorName is { Length: > 0 } a ? a : c.Title,
        };
        public string ChatTitle => c.Title;
        public bool CanSendHere => c.CanPost;
        public bool IsMine => m.IsMine;
        public bool IsGroup => c.IsGroup;
        public string DownloadsDir => c.Node.DownloadsDir;

        public string? SaveOriginal()
        {
            var p = c.Node.SaveToDownloads(m.Id);
            if (p is not null) m.Saved = true;
            return p;
        }

        public async Task SendHereAsync(string path)
        {
            await c.Node.SendFileAsync(c.Id, path, null, m.Id);
            if (c._main.Current == c) c.Load();
        }

        public Task SendToAsync(Window owner, string? editedPath) => c.SendToChats(owner, m, editedPath);

        public void OpenExternally(string path, bool chooseApp)
        {
            if (chooseApp) Shell.OpenWith(path); else Shell.Open(path);
            c._main.Edits.Watch(path, c.Id, m.Id);
        }
    }

    public void Info(MessageVM m, Window owner) => Views.MessageInfoWindow.Show(owner, Node, m);

    public void ScrollToMessage(string id) => ScrollRequested?.Invoke(id);
    public event Action<string>? ScrollRequested;

    // ───────────────────────── chat / group management ─────────────────────────

    [RelayCommand]
    private void ToggleMute() { Node.SetMuted(Id, !Muted); Muted = !Muted; }

    [RelayCommand]
    private void ClearChat()
    {
        if (MessageBox.Show("Clear all messages in this chat on this computer?", "Clear chat", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        Node.ClearChat(Id);
        Load();
    }

    [RelayCommand]
    private void ToggleBlock()
    {
        if (PeerUid is null) return;
        var block = !Blocked;
        if (block && MessageBox.Show($"Block {Title}? Blocked contacts can't send you messages.", "Block", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        Node.SetBlocked(PeerUid, block);
        Blocked = block;
        UpdateSubtitle();
    }

    [RelayCommand]
    private async Task AddMembers()
    {
        var existing = Node.GetMembers(Id).Select(m => m.Uid).ToHashSet();
        var picks = Node.GetPeers().Where(p => !existing.Contains(p.Uid) && !p.Blocked).Select(p => new PickVM
        {
            Id = p.Uid, Title = p.Name, Subtitle = p.Designation, Avatar = Images.From(p.Avatar, 96), Online = p.Online,
            Remote = !p.Online && p.Reach is PeerReach.Internet or PeerReach.Office,
        }).ToList();
        var chosen = Views.PickerWindow.Pick(Application.Current.MainWindow, "Add members", picks, multi: true);
        if (chosen.Count == 0) return;
        try { await Node.AddMembersAsync(Id, chosen); LoadMembers(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    public async void RemoveMember(MemberVM m)
    {
        if (MessageBox.Show($"Remove {m.Name} from \"{Title}\"?", "Remove member", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        try { await Node.RemoveMemberAsync(Id, m.Uid); LoadMembers(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    public async void SetAdmin(MemberVM m, bool admin)
    {
        try { await Node.SetAdminAsync(Id, m.Uid, admin); LoadMembers(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    public void MessageMember(MemberVM m) => _main.OpenUserChat(m.Uid);

    [RelayCommand]
    private async Task Leave()
    {
        if (MessageBox.Show($"Exit \"{Title}\"? You'll stop receiving messages from this group.", "Exit group", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        try { await Node.LeaveGroupAsync(Id); Load(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    [RelayCommand]
    private void BeginEditInfo()
    {
        EditName = Title;
        EditDescription = Description ?? "";
        EditingInfo = true;
    }

    [RelayCommand]
    private async Task SaveInfo()
    {
        try
        {
            await Node.UpdateGroupAsync(Id, EditName, EditDescription, null, false);
            EditingInfo = false;
            Load();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    [RelayCommand]
    private async Task ChangeGroupIcon()
    {
        if (!IsAdmin) return;
        var dlg = new OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.gif" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var bytes = Images.SquareJpeg(dlg.FileName, 160);
            await Node.UpdateGroupAsync(Id, Title, Description, bytes, true);
            Load();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }
}
