using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanChat.App.Helpers;
using LanChat.Core.Engine;
using LanChat.Core.Model;
using Microsoft.Win32;

namespace LanChat.App.ViewModels;

public enum SidePanel { Chats, Users, NewGroup, Settings }
public enum ChatFilter { All, Unread, Groups }

public sealed partial class MainViewModel : ObservableObject
{
    public ChatNode Node { get; }
    public SettingsVM Settings { get; }
    public NewGroupVM NewGroup { get; }
    public ObservableCollection<ChatItemVM> Chats { get; } = [];
    public ObservableCollection<UserItemVM> Users { get; } = [];

    private readonly Dictionary<string, ChatItemVM> _chatVms = [];
    private readonly Dictionary<string, UserItemVM> _userVms = [];
    private readonly Throttle _chatsThrottle;
    private readonly Throttle _usersThrottle;
    private readonly Throttle _convThrottle;
    private bool _suppressSelection;

    [ObservableProperty] private SidePanel _panel = SidePanel.Chats;
    [ObservableProperty] private string _chatSearch = "";
    [ObservableProperty] private ChatFilter _filter = ChatFilter.All;
    [ObservableProperty] private string _userSearch = "";
    [ObservableProperty] private bool _onlineOnly;
    [ObservableProperty] private UserTab _usersTab = UserTab.Nearby;
    [ObservableProperty] private int _nearbyCount;
    [ObservableProperty] private int _internetCount;
    [ObservableProperty] private int _otherCount;
    [ObservableProperty] private string _usersHint = "";
    [ObservableProperty] private string _myOfficeText = "";
    [ObservableProperty] private UserItemVM? _selectedUser;
    [ObservableProperty] private ImageSource? _profileAvatar;
    [ObservableProperty] private ChatItemVM? _selectedChat;
    [ObservableProperty] private ConversationVM? _current;
    [ObservableProperty] private bool _infoOpen;
    [ObservableProperty] private string _myName = "";
    [ObservableProperty] private string? _myDesignation;
    [ObservableProperty] private ImageSource? _myAvatar;
    [ObservableProperty] private int _totalUnread;
    [ObservableProperty] private int _onlineCount;
    [ObservableProperty] private int _userCount;
    [ObservableProperty] private string _networkSummary = "";
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private bool _cloudVisible;
    [ObservableProperty] private bool _cloudOnline;
    [ObservableProperty] private string _cloudTip = "";
    [ObservableProperty] private string? _toastText;
    [ObservableProperty] private string? _toastAction;
    [ObservableProperty] private bool _toastVisible;
    private Action? _toastCallback;
    private System.Windows.Threading.DispatcherTimer? _toastTimer;

    /// <summary>Files opened in Word/Excel/… that LanChat watches for "Send updated file".</summary>
    public EditWatch Edits { get; } = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _pendingSaves = new();
    private readonly Dictionary<string, (string Msg, string Path)> _updatedFiles = [];

    /// <summary>Window placement and display preferences (ui.json in the profile folder).</summary>
    public UiState Ui { get; }

    public string MyUid => Node.MyUid;
    public bool WindowActive { get; private set; }
    public event Action<IncomingNotice>? Notify;
    public event Action<int>? UnreadChanged;

    public bool IsChats { get => Panel == SidePanel.Chats; set { if (value) Panel = SidePanel.Chats; } }
    public bool IsUsers { get => Panel == SidePanel.Users; set { if (value) Panel = SidePanel.Users; } }
    public bool IsNewGroup { get => Panel == SidePanel.NewGroup; set { if (value) { NewGroup.Reset(); Panel = SidePanel.NewGroup; } } }
    public bool IsSettings { get => Panel == SidePanel.Settings; set { if (value) { Settings.Reload(); Panel = SidePanel.Settings; } } }

    public bool FilterAll { get => Filter == ChatFilter.All; set { if (value) Filter = ChatFilter.All; } }
    public bool FilterUnread { get => Filter == ChatFilter.Unread; set { if (value) Filter = ChatFilter.Unread; } }
    public bool FilterGroups { get => Filter == ChatFilter.Groups; set { if (value) Filter = ChatFilter.Groups; } }

    partial void OnPanelChanged(SidePanel value)
    {
        OnPropertyChanged(nameof(IsChats));
        OnPropertyChanged(nameof(IsUsers));
        OnPropertyChanged(nameof(IsNewGroup));
        OnPropertyChanged(nameof(IsSettings));
        if (value == SidePanel.Users) RefreshUsers();
    }

    partial void OnFilterChanged(ChatFilter value)
    {
        OnPropertyChanged(nameof(FilterAll));
        OnPropertyChanged(nameof(FilterUnread));
        OnPropertyChanged(nameof(FilterGroups));
        RefreshChats();
    }

    partial void OnChatSearchChanged(string value) => RefreshChats();
    partial void OnUserSearchChanged(string value) => RefreshUsers();
    partial void OnOnlineOnlyChanged(bool value) => RefreshUsers();

    public bool TabNearby { get => UsersTab == UserTab.Nearby; set { if (value) UsersTab = UserTab.Nearby; } }
    public bool TabInternet { get => UsersTab == UserTab.Internet; set { if (value) UsersTab = UserTab.Internet; } }
    public bool TabOther { get => UsersTab == UserTab.Other; set { if (value) UsersTab = UserTab.Other; } }

    partial void OnUsersTabChanged(UserTab value)
    {
        OnPropertyChanged(nameof(TabNearby));
        OnPropertyChanged(nameof(TabInternet));
        OnPropertyChanged(nameof(TabOther));
        RefreshUsers();
    }

    partial void OnSelectedUserChanged(UserItemVM? value) =>
        ProfileAvatar = value is null ? null : Images.From(Node.GetPeer(value.Uid)?.Avatar, 240);

    /// <summary>Accounts made before employee IDs were required: ask for one.</summary>
    public void AskForEmployeeId()
    {
        if (Node.MyCard.EmpId is not null) return;
        IsSettings = true;
        Toast("Please add your employee ID to your profile. It's now required.");
    }

    /// <summary>Opens someone's full profile on the All users page.</summary>
    public void ShowProfile(string uid)
    {
        if (uid == MyUid) { IsSettings = true; return; }
        UserSearch = "";
        Panel = SidePanel.Users;
        if (_userVms.TryGetValue(uid, out var vm))
        {
            UsersTab = vm.Tab;
            SelectedUser = vm;
        }
    }

    [RelayCommand]
    private void MessageSelected()
    {
        if (SelectedUser is { } u) OpenUserChat(u.Uid);
    }

    [RelayCommand]
    private void CopyProfile()
    {
        if (SelectedUser is not { } u) return;
        var lines = new List<string> { u.Name };
        if (!string.IsNullOrEmpty(u.Designation)) lines.Add(u.Designation);
        if (!string.IsNullOrEmpty(u.EmpId)) lines.Add("Employee ID: " + u.EmpId);
        if (!string.IsNullOrEmpty(u.Mobile)) lines.Add("Mobile: " + u.Mobile);
        if (!string.IsNullOrEmpty(u.Ip)) lines.Add("IP: " + u.Ip);
        try { System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, lines)); Toast("Profile copied"); } catch { /* clipboard busy */ }
    }

    [RelayCommand]
    private void ToggleBlockSelected()
    {
        if (SelectedUser is not { } u) return;
        SetBlocked(u, !u.Blocked);
        RefreshUsers();
    }

    public MainViewModel(ChatNode node)
    {
        Node = node;
        Ui = UiState.Load(node.Options.DataDir);
        Zoom = Ui.EffectiveZoom;
        Settings = new SettingsVM(this);
        NewGroup = new NewGroupVM(this);
        _chatsThrottle = new Throttle(TimeSpan.FromMilliseconds(120), RefreshChats);
        _usersThrottle = new Throttle(TimeSpan.FromMilliseconds(400), () => { RefreshUsers(); Current?.Load(); });
        _convThrottle = new Throttle(TimeSpan.FromMilliseconds(60), () => Current?.Load());

        node.PeersChanged += () => { _usersThrottle.Request(); _chatsThrottle.Request(); };
        node.ConversationsChanged += _chatsThrottle.Request;
        node.ConversationChanged += conv => { if (Current?.Id == conv) _convThrottle.Request(); };
        node.ProfileChanged += () => UI(RefreshMe);
        node.Typing += (conv, uid) => UI(() =>
        {
            if (Current?.Id == conv) Current.ShowTyping(uid);
        });
        node.TransferProgress += (blob, have, total) => UI(() =>
        {
            Current?.UpdateProgress(blob, have, total);
            if (have >= total) FinishPendingSave(blob);
        });
        Edits.Changed += OnFileEditedElsewhere;
        node.Incoming += n => UI(() => Notify?.Invoke(n));
        node.CloudChanged += () => UI(RefreshCloud);

        RefreshMe();
        RefreshCloud();
        Settings.Reload();
        RefreshChats();
        RefreshUsers();
    }

    private static void UI(Action a) => Application.Current?.Dispatcher.BeginInvoke(a);

    // ───────────────────────── downloads / edited files / toast ─────────────────────────

    /// <summary>"Downloads\LanChat\x.pdf" instead of the full path.</summary>
    public static string PrettyPath(string path)
    {
        var dl = KnownFolders.Downloads;
        return path.StartsWith(dl, StringComparison.OrdinalIgnoreCase) ? "Downloads" + path[dl.Length..] : path;
    }

    /// <summary>Save this file to the Downloads folder as soon as its download completes.</summary>
    public void SaveWhenDownloaded(string blobId, string msgId)
    {
        _pendingSaves[blobId] = msgId;
        FinishPendingSave(blobId); // already complete
    }

    private void FinishPendingSave(string blobId)
    {
        if (!_pendingSaves.TryGetValue(blobId, out var msgId)) return;
        var path = Node.SaveToDownloads(msgId);
        if (path is null) return; // not complete yet: the final progress event retries
        _pendingSaves.TryRemove(blobId, out _);
        Current?.MarkSaved(msgId);
        Toast($"Saved to {PrettyPath(path)}", "Show in folder", () => Shell.ShowInFolder(path));
    }

    private void OnFileEditedElsewhere(string conv, string msgId, string path)
    {
        _updatedFiles[conv] = (msgId, path);
        if (Current?.Id == conv) Current.ShowUpdatedFile(msgId, path);
        else Toast($"{Path.GetFileName(path)} was changed. Open the chat to send the updated file.", "Open chat", () => OpenConversation(conv));
    }

    public void ClearUpdatedFile(string conv) => _updatedFiles.Remove(conv);

    public void Toast(string text, string? action = null, Action? callback = null)
    {
        ToastText = text;
        ToastAction = action;
        _toastCallback = callback;
        ToastVisible = true;
        _toastTimer?.Stop();
        _toastTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(action is null ? 4 : 7) };
        _toastTimer.Tick += (_, _) => { _toastTimer?.Stop(); ToastVisible = false; };
        _toastTimer.Start();
    }

    [RelayCommand]
    private void RunToastAction()
    {
        ToastVisible = false;
        _toastCallback?.Invoke();
    }

    [RelayCommand]
    private void CloseToast() => ToastVisible = false;

    public void RefreshMe()
    {
        MyName = Node.MyCard.Name;
        MyDesignation = Node.MyCard.Designation;
        MyAvatar = Images.From(Node.MyAvatar, 128);
        var addrs = Node.LocalAddresses().Select(a => a.Address).ToList();
        NetworkSummary = addrs.Count == 0 ? "No network connection" : string.Join(" · ", addrs);
    }

    /// <summary>Zoom of the whole UI: null = automatic (fits small / highly scaled screens).</summary>
    public void SetZoom(double? zoom)
    {
        Ui.Zoom = zoom;
        Ui.Save();
        Zoom = Ui.EffectiveZoom;
        Settings.NotifyZoom();
    }

    public void StepZoom(int direction)
    {
        var steps = Display.ZoomSteps;
        var cur = Zoom;
        var next = direction > 0 ? steps.FirstOrDefault(s => s > cur + 0.001, steps[^1]) : steps.LastOrDefault(s => s < cur - 0.001, steps[0]);
        SetZoom(next);
    }

    public void RefreshCloud()
    {
        var s = Node.GetCloudStatus();
        CloudVisible = s.Configured && s.Enabled;
        CloudOnline = s.Online;
        CloudTip = !s.Online
            ? $"Internet sync: offline — {s.Error ?? "no internet"}. Messages for people outside this LAN wait until this PC or a LAN colleague with internet uploads them."
            : s.Bridging > 0
                ? $"Internet sync: connected ({s.Workspace}). This PC is the internet gateway for {s.Bridging} colleague(s) on your LAN."
                : $"Internet sync: connected ({s.Workspace}).";
        Settings.RefreshCloud(s);
    }

    public void RefreshChats()
    {
        var views = Node.GetConversations();
        var list = new List<ChatItemVM>();
        foreach (var v in views)
        {
            if (!_chatVms.TryGetValue(v.Id, out var vm)) _chatVms[v.Id] = vm = new ChatItemVM(v.Id);
            vm.Update(v);
            if (Filter == ChatFilter.Unread && v.Unread == 0 && v.Id != Current?.Id) continue;
            if (Filter == ChatFilter.Groups && v.Kind != ConvKind.Group) continue;
            if (ChatSearch.Length > 0 && !v.Title.Contains(ChatSearch, StringComparison.CurrentCultureIgnoreCase) &&
                !(v.LastPreview?.Contains(ChatSearch, StringComparison.CurrentCultureIgnoreCase) ?? false)) continue;
            list.Add(vm);
        }
        _suppressSelection = true;
        try
        {
            ListSync.Apply(Chats, list);
            if (Current is not null && _chatVms.TryGetValue(Current.Id, out var sel) && Chats.Contains(sel)) SelectedChat = sel;
        }
        finally { _suppressSelection = false; }
        TotalUnread = views.Where(v => !v.Muted).Sum(v => v.Unread);
        UnreadChanged?.Invoke(TotalUnread);
        if (Current is not null && views.FirstOrDefault(v => v.Id == Current.Id) is { } cv) Current.UpdateHeader(cv);
    }

    /// <summary>
    /// Tabs: this network / internet / offline. Searching looks through everyone (name, designation, IP, employee ID,
    /// mobile). People in this office (same 10.155.x.x network) come first; other offices follow, drawn lighter.
    /// </summary>
    public void RefreshUsers()
    {
        var peers = Node.GetPeers();
        OnlineCount = peers.Count(p => p.Reach != PeerReach.Offline && !p.Blocked);
        if (Panel == SidePanel.Users) Node.RefreshCloudDirectory();
        UserCount = peers.Count;
        var offices = Node.MyOffices().Select(Offices.Label).ToList();
        MyOfficeText = offices.Count == 0 ? "" : "Your office network: " + string.Join(", ", offices);
        var search = UserSearch.Trim();
        var matches = new List<UserItemVM>();
        int nearby = 0, internet = 0, other = 0;
        foreach (var p in peers)
        {
            if (!_userVms.TryGetValue(p.Uid, out var vm)) _userVms[p.Uid] = vm = new UserItemVM(p.Uid);
            vm.Update(p);
            if (!p.Matches(search)) continue;
            switch (vm.Tab)
            {
                case UserTab.Nearby: nearby++; break;
                case UserTab.Internet: internet++; break;
                default: other++; break;
            }
            if (search.Length == 0 && vm.Tab != UsersTab) continue;
            matches.Add(vm);
        }
        (NearbyCount, InternetCount, OtherCount) = (nearby, internet, other);
        var list = matches.OrderByDescending(v => v.SameOffice).ThenBy(v => v.Blocked).ThenBy(v => v.Tab)
            .ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        for (var i = 0; i < list.Count; i++)
            list[i].Header = i > 0 && list[i - 1].SameOffice == list[i].SameOffice ? null
                : list[i].SameOffice ? "Your office · " + list[i].Office : "Other offices and networks";
        ListSync.Apply(Users, list);
        UsersHint = search.Length == 0 ? "" : list.Count == 0 ? "No one matches" : $"{list.Count} found across all tabs";
        if (SelectedUser is { } sel && Node.GetPeer(sel.Uid) is null) SelectedUser = null;
        NewGroup.RefreshCandidates();
    }

    partial void OnSelectedChatChanged(ChatItemVM? value)
    {
        if (_suppressSelection || value is null || value.Id == Current?.Id) return;
        OpenConversation(value.Id);
    }

    public void OpenConversation(string id)
    {
        Current?.SaveDraft();
        InfoOpen = false;
        Current = new ConversationVM(this, id);
        Node.ActiveConversation = WindowActive ? id : null;
        Current.Load();
        if (_updatedFiles.TryGetValue(id, out var upd)) Current.ShowUpdatedFile(upd.Msg, upd.Path);
        if (WindowActive) Node.MarkRead(id);
        RefreshChats();
    }

    public void OpenUserChat(string uid)
    {
        var conv = Node.OpenDirect(uid);
        Panel = SidePanel.Chats;
        ChatSearch = "";
        OpenConversation(conv);
    }

    [RelayCommand]
    private void OpenUser(UserItemVM? u)
    {
        if (u is not null) OpenUserChat(u.Uid);
    }

    [RelayCommand]
    private void ToggleInfo()
    {
        if (Current is null) return;
        InfoOpen = !InfoOpen;
        if (InfoOpen && Current.IsGroup) Current.LoadMembers();
    }

    [RelayCommand]
    private void CloseChat()
    {
        Current?.SaveDraft();
        Current = null;
        SelectedChat = null;
        InfoOpen = false;
        Node.ActiveConversation = null;
    }

    public void SetWindowActive(bool active)
    {
        WindowActive = active;
        Node.ActiveConversation = active ? Current?.Id : null;
        if (active && Current is not null)
        {
            Node.MarkRead(Current.Id);
            _chatsThrottle.Request();
        }
    }

    public void OnRowsUpdated()
    {
        if (WindowActive && Current is not null && Node.GetConversation(Current.Id)?.Unread > 0) Node.MarkRead(Current.Id);
    }

    public void TogglePin(ChatItemVM c) => Node.SetPinned(c.Id, !c.Pinned);
    public void ToggleMute(ChatItemVM c) => Node.SetMuted(c.Id, !c.Muted);
    public void MarkChatRead(ChatItemVM c) => Node.MarkRead(c.Id);
    public void SetBlocked(UserItemVM u, bool b) => Node.SetBlocked(u.Uid, b);
}

public sealed partial class SettingsVM(MainViewModel main) : ObservableObject
{
    private ChatNode Node => main.Node;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public ObservableCollection<string> ManualPeers { get; } = [];
    public ObservableCollection<string> Addresses { get; } = [];

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _designation = "";
    [ObservableProperty] private string _empId = "";
    [ObservableProperty] private string _mobile = "";
    [ObservableProperty] private string _officeText = "";
    /// <summary>The employee ID is set and can no longer be changed.</summary>
    [ObservableProperty] private bool _empIdLocked;
    [ObservableProperty] private string? _empConflict;
    [ObservableProperty] private ImageSource? _avatar;
    [ObservableProperty] private bool _profileDirty;
    [ObservableProperty] private string _newPeer = "";
    [ObservableProperty] private string _relayUsage = "";
    private byte[]? _avatarBytes;
    private bool _avatarChanged;

    partial void OnNameChanged(string value) => ProfileDirty = true;
    partial void OnDesignationChanged(string value) => ProfileDirty = true;
    partial void OnEmpIdChanged(string value) => ProfileDirty = true;
    partial void OnMobileChanged(string value) => ProfileDirty = true;

    public void Reload()
    {
        Name = Node.MyCard.Name;
        Designation = Node.MyCard.Designation ?? "";
        EmpId = Node.MyCard.EmpId ?? "";
        EmpIdLocked = Node.MyCard.EmpId is not null;
        EmpConflict = Node.MyEmployeeIdConflict() is { } dup
            ? $"⚠ Your employee ID is also used by {dup}. If that isn't you, tell your IT team. The ID can't be changed in LanChat." : null;
        Mobile = Node.MyCard.Mobile ?? "";
        var offices = Node.MyOffices().Select(Offices.Label).ToList();
        OfficeText = offices.Count == 0 ? "Not on an office network" : string.Join(", ", offices) +
            " — colleagues on this network are shown first, other offices lighter";
        _avatarBytes = Node.MyAvatar;
        _avatarChanged = false;
        Avatar = Images.From(_avatarBytes, 160);
        ProfileDirty = false;
        ManualPeers.Clear();
        foreach (var p in Node.Settings.ManualPeers) ManualPeers.Add(p);
        Addresses.Clear();
        foreach (var (addr, nic) in Node.LocalAddresses()) Addresses.Add($"{addr}   ({nic})");
        RefreshThemes();
        var (items, bytes) = Node.RelayUsage();
        RelayUsage = $"Holding {items} message(s) for offline colleagues ({Fmt.Size(bytes)}).";
        foreach (var p in new[] { nameof(ReadReceipts), nameof(RelayMode), nameof(HelpDeliver), nameof(Sounds), nameof(Popups),
                     nameof(CloseToTray), nameof(StartWithWindows), nameof(AutoDownloadMB), nameof(DownloadFolder), nameof(DownloadsDir), nameof(CustomDownloadFolder), nameof(DeleteWindowHours) })
            OnPropertyChanged(p);
    }

    public string Ports => $"TCP {Node.TcpPort} (messages, files) · UDP {Node.Options.UdpPort} (discovery)";
    public string DataFolder => Node.Options.DataDir;
    public string MyId => Node.MyUid;
    public string Version => "LanChat " + (typeof(SettingsVM).Assembly.GetName().Version?.ToString(3) ?? "1.0.0");

    private void Set(Action<Settings> change, string prop)
    {
        Node.UpdateSettings(change);
        OnPropertyChanged(prop);
    }

    public bool ReadReceipts { get => Node.Settings.ReadReceipts; set => Set(s => s.ReadReceipts = value, nameof(ReadReceipts)); }
    public bool RelayMode { get => Node.Settings.RelayMode; set => Set(s => s.RelayMode = value, nameof(RelayMode)); }
    public bool HelpDeliver { get => Node.Settings.HelpDeliver; set => Set(s => s.HelpDeliver = value, nameof(HelpDeliver)); }
    public bool Sounds { get => Node.Settings.Sounds; set => Set(s => s.Sounds = value, nameof(Sounds)); }
    public bool Popups { get => Node.Settings.Popups; set => Set(s => s.Popups = value, nameof(Popups)); }
    public bool CloseToTray { get => Node.Settings.CloseToTray; set => Set(s => s.CloseToTray = value, nameof(CloseToTray)); }
    public string? DownloadFolder
    {
        get => Node.Settings.DownloadFolder;
        set
        {
            Set(s => s.DownloadFolder = value, nameof(DownloadFolder));
            OnPropertyChanged(nameof(DownloadsDir));
            OnPropertyChanged(nameof(CustomDownloadFolder));
        }
    }

    /// <summary>Where downloaded and saved files go (Downloads\LanChat unless changed).</summary>
    public string DownloadsDir => Node.DownloadsDir;
    public bool CustomDownloadFolder => !string.IsNullOrEmpty(Node.Settings.DownloadFolder);

    public int AutoDownloadMB
    {
        get => Node.Settings.AutoDownloadMB;
        set => Set(s => s.AutoDownloadMB = Math.Clamp(value, 0, 2048), nameof(AutoDownloadMB));
    }

    public int DeleteWindowHours
    {
        get => Node.Settings.DeleteWindowHours;
        set => Set(s => s.DeleteWindowHours = Math.Max(0, value), nameof(DeleteWindowHours));
    }

    /// <summary>Opt-in auto start: a visible, per-user Run entry (no services, no hidden persistence).</summary>
    public bool StartWithWindows
    {
        get => Node.Settings.StartWithWindows;
        set
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                if (value) key?.SetValue("LanChat", $"\"{Environment.ProcessPath}\" --minimized");
                else key?.DeleteValue("LanChat", false);
                Set(s => s.StartWithWindows = value, nameof(StartWithWindows));
            }
            catch (Exception ex) { MessageBox.Show("Could not change startup setting: " + ex.Message, "LanChat"); }
        }
    }

    // ── display ──

    public static string[] ZoomChoices { get; } =
        ["Automatic (fit this screen)", .. Display.ZoomSteps.Select(z => $"{z * 100:0}%")];

    public int ZoomIndex
    {
        get => main.Ui.Zoom is { } z ? Array.FindIndex(Display.ZoomSteps, s => Math.Abs(s - z) < 0.001) + 1 : 0;
        set
        {
            if (value <= 0) main.SetZoom(null);
            else if (value <= Display.ZoomSteps.Length) main.SetZoom(Display.ZoomSteps[value - 1]);
        }
    }

    public string ZoomHint => $"Currently {main.Zoom * 100:0}% · Ctrl + / Ctrl − to change, Ctrl 0 for automatic";

    /// <summary>Swatch cards for Settings → Display → Theme.</summary>
    public IReadOnlyList<ThemeCardVM> Themes { get; } = ThemeManager.All.Select(t => new ThemeCardVM(t)).ToList();

    public void RefreshThemes()
    {
        foreach (var t in Themes) t.IsSelected = t.Key == ThemeManager.Current.Key;
    }

    [RelayCommand]
    private void ChooseTheme(string? key)
    {
        ThemeManager.Apply(key);
        main.Ui.Theme = ThemeManager.Current.Key;
        main.Ui.Save();
        RefreshThemes();
    }

    public void NotifyZoom()
    {
        OnPropertyChanged(nameof(ZoomIndex));
        OnPropertyChanged(nameof(ZoomHint));
    }

    // ── internet sync ──

    [ObservableProperty] private string _cloudHeadline = "";
    [ObservableProperty] private string _cloudDetail = "";
    [ObservableProperty] private bool _cloudOnline;
    [ObservableProperty] private bool _cloudConfigured;
    [ObservableProperty] private string _cloudWorkspace = "";
    [ObservableProperty] private string _cloudFiles = "";
    [ObservableProperty] private string _cloudInviteInput = "";
    private string? _invite;

    public bool CloudEnabled
    {
        get => Node.Settings.CloudEnabled;
        set { Node.SetCloudEnabled(value); OnPropertyChanged(); main.RefreshCloud(); }
    }

    public bool CloudShareOnLan { get => Node.Settings.CloudShareOnLan; set => Set(s => s.CloudShareOnLan = value, nameof(CloudShareOnLan)); }

    public void RefreshCloud(CloudStatusView s)
    {
        _invite = s.Invite;
        CloudConfigured = s.Configured;
        CloudOnline = s.Online;
        CloudWorkspace = s.Configured ? $"Workspace “{s.Workspace}” · {s.Host}" + (s.FromFile ? " (installed with the app)" : "") : "";
        CloudFiles = !s.Configured ? "" : s.FileStore
            ? $"Files go through Cloudflare R2 file storage · {Fmt.Size(s.FileStoreUsed)} of {Fmt.Size(s.FileStoreQuota)} used. Each file is removed once everyone has it."
            : "Small files go through the sync database (no file storage set up for this workspace).";
        if (!s.Configured)
        {
            CloudHeadline = "Not set up";
            CloudDetail = "Paste the workspace code from your administrator to sync with colleagues who are on other networks or at home.";
        }
        else if (!s.Enabled)
        {
            CloudHeadline = "Turned off";
            CloudDetail = "LanChat works on the local network only.";
        }
        else if (s.Online)
        {
            CloudHeadline = "Connected";
            CloudDetail = (s.Bridging > 0
                    ? $"This PC is the internet gateway for {s.Bridging} colleague(s) on your LAN who have no internet. "
                    : "") +
                (s.Pending > 0 ? $"{s.Pending} item(s) waiting to be synced." : "Everything is synced.");
        }
        else
        {
            CloudHeadline = "No internet — LAN only";
            CloudDetail = (s.Error is { } e ? e + ". " : "") +
                "Messages still reach everyone on this LAN. For people elsewhere they wait until this PC — or any LAN colleague with internet — can upload them.";
        }
        OnPropertyChanged(nameof(CloudEnabled));
    }

    [RelayCommand]
    private void CopyInvite()
    {
        if (_invite is null) return;
        try { Clipboard.SetText(_invite); MessageBox.Show("Workspace code copied. Share it only with colleagues — it grants access to the workspace.", "LanChat"); }
        catch (Exception ex) { MessageBox.Show("Could not copy: " + ex.Message, "LanChat"); }
    }

    [RelayCommand]
    private void JoinWorkspace()
    {
        if (string.IsNullOrWhiteSpace(CloudInviteInput)) return;
        if (Node.SetCloudInvite(CloudInviteInput) is { } err) { MessageBox.Show(err, "LanChat"); return; }
        CloudInviteInput = "";
        main.RefreshCloud();
    }

    [RelayCommand]
    private void ResetWorkspace()
    {
        Node.SetCloudInvite(null);
        main.RefreshCloud();
    }

    [RelayCommand]
    private void ChangePhoto()
    {
        var dlg = new OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.gif" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            _avatarBytes = Images.SquareJpeg(dlg.FileName);
            _avatarChanged = true;
            Avatar = Images.From(_avatarBytes, 160);
            ProfileDirty = true;
        }
        catch (Exception ex) { MessageBox.Show("Could not load image: " + ex.Message, "LanChat"); }
    }

    [RelayCommand]
    private void RemovePhoto()
    {
        _avatarBytes = null;
        _avatarChanged = true;
        Avatar = null;
        ProfileDirty = true;
    }

    public static bool IsValidEmpId(string s) => EmpIds.Pattern().IsMatch(s);

    [RelayCommand]
    private void SaveProfile()
    {
        if (string.IsNullOrWhiteSpace(Name)) { MessageBox.Show("Name can't be empty.", "LanChat"); return; }
        if (!EmpIdLocked)
        {
            var emp = EmpId.Trim();
            if (emp.Length == 0) { MessageBox.Show("Employee ID is required.", "LanChat"); return; }
            if (!IsValidEmpId(emp)) { MessageBox.Show("Use letters, digits and - _ / . only (up to 32) for the employee ID.", "LanChat"); return; }
            if (MessageBox.Show($"Save employee ID \"{emp}\"?\n\nIt can't be changed later.", "Employee ID", MessageBoxButton.OKCancel,
                    MessageBoxImage.Question) != MessageBoxResult.OK) return;
        }
        if (Mobile.Trim().Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(Mobile.Trim(), @"^\+?[0-9][0-9 ()\-]{5,22}$"))
        { MessageBox.Show("Enter the mobile number with digits only (a leading + and spaces are fine).", "LanChat"); return; }
        Node.UpdateProfile(Name.Trim(), Designation, _avatarBytes, _avatarChanged, EmpId, Mobile);
        _avatarChanged = false;
        EmpId = Node.MyCard.EmpId ?? "";
        EmpIdLocked = Node.MyCard.EmpId is not null;
        ProfileDirty = false;
        main.RefreshMe();
    }

    [RelayCommand]
    private void AddPeer()
    {
        var entry = NewPeer.Trim();
        if (entry.Length == 0) return;
        if (!ChatNode.ParseManualPeer(entry, Node.Options.UdpPort).Any() && !entry.Contains('/'))
        {
            MessageBox.Show("Enter an IP address (10.163.20.15), IP:port, a subnet (10.163.20.0/24) or a computer name.", "LanChat");
            return;
        }
        if (entry.Contains('/') && int.TryParse(entry[(entry.IndexOf('/') + 1)..], out var bits) && bits < 20)
        {
            MessageBox.Show("Subnets larger than /20 (4094 addresses) are not scanned. Add a smaller range or individual addresses.", "LanChat");
            return;
        }
        if (!Node.Settings.ManualPeers.Contains(entry))
        {
            Node.UpdateSettings(s => s.ManualPeers.Add(entry));
            ManualPeers.Add(entry);
        }
        NewPeer = "";
        Node.AnnounceNow();
    }

    [RelayCommand]
    private void RemovePeer(string? entry)
    {
        if (entry is null) return;
        Node.UpdateSettings(s => s.ManualPeers.Remove(entry));
        ManualPeers.Remove(entry);
    }

    [RelayCommand]
    private void ChooseDownloadFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Folder for downloaded files" };
        try { Directory.CreateDirectory(DownloadsDir); dlg.InitialDirectory = DownloadsDir; } catch { /* any folder */ }
        if (dlg.ShowDialog() == true) DownloadFolder = dlg.FolderName;
    }

    [RelayCommand]
    private void OpenDownloadFolder() => Shell.OpenFolder(DownloadsDir);

    [RelayCommand]
    private void ResetDownloadFolder() => DownloadFolder = null;

    [RelayCommand]
    private void OpenDataFolder() => Process.Start("explorer.exe", $"\"{DataFolder}\"");

    [RelayCommand]
    private void OpenLogs() => Process.Start("explorer.exe", $"\"{Path.Combine(DataFolder, "logs")}\"");

    [RelayCommand]
    private void Back() => main.Panel = SidePanel.Chats;
}

public static partial class EmpIds
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/\-]{0,31}$")]
    public static partial System.Text.RegularExpressions.Regex Pattern();
}

public sealed partial class NewGroupVM(MainViewModel main) : ObservableObject
{
    public ObservableCollection<PickVM> Candidates { get; } = [];
    private readonly Dictionary<string, PickVM> _all = [];

    [ObservableProperty] private int _step = 1;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private ImageSource? _avatar;
    [ObservableProperty] private string _selectedText = "";
    [ObservableProperty] private int _selectedCount;
    /// <summary>Employee IDs of people not on LanChat yet (comma or line separated).</summary>
    [ObservableProperty] private string _employeeIds = "";
    private byte[]? _avatarBytes;

    partial void OnEmployeeIdsChanged(string value) => UpdateSelected();

    public List<string> PendingIds => EmployeeIds
        .Split([',', ';', '\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(s => s.Length <= 32).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    partial void OnStepChanged(int value) { OnPropertyChanged(nameof(IsStep1)); OnPropertyChanged(nameof(IsStep2)); }
    partial void OnSearchChanged(string value) => RefreshCandidates();

    public void Reset()
    {
        Step = 1;
        Search = "";
        Name = "";
        Description = "";
        Avatar = null;
        _avatarBytes = null;
        EmployeeIds = "";
        foreach (var p in _all.Values) p.IsChecked = false;
        RefreshCandidates();
    }

    public void RefreshCandidates()
    {
        var peers = main.Node.GetPeers().Where(p => !p.Blocked)
            .OrderByDescending(p => p.SameOffice).ThenBy(p => p.Reach == PeerReach.Offline).ToList();
        var list = new List<PickVM>();
        foreach (var p in peers)
        {
            if (!_all.TryGetValue(p.Uid, out var vm))
            {
                vm = new PickVM
                {
                    Id = p.Uid, Title = p.Name, Avatar = Images.From(p.Avatar, 96), Online = p.Online,
                    Subtitle = string.Join(" · ", new[] { p.Designation, p.EmpId is null ? null : "ID " + p.EmpId,
                        p.SameOffice ? null : p.Office }.Where(s => !string.IsNullOrEmpty(s))),
                    Remote = !p.Online && p.Reach is PeerReach.Internet or PeerReach.Office, Faded = !p.SameOffice,
                };
                vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PickVM.IsChecked)) UpdateSelected(); };
                _all[p.Uid] = vm;
            }
            if (p.Matches(Search)) list.Add(vm);
        }
        ListSync.Apply(Candidates, list);
    }

    private void UpdateSelected()
    {
        var sel = _all.Values.Where(v => v.IsChecked).ToList();
        var pending = PendingIds;
        SelectedCount = sel.Count + pending.Count;
        SelectedText = SelectedCount == 0 ? "Select people, or add employee IDs of colleagues who haven't installed LanChat yet"
            : string.Join(", ", sel.Select(s => s.Title).Concat(pending.Select(p => "ID " + p)));
    }

    [RelayCommand]
    private void Next()
    {
        if (SelectedCount == 0) { MessageBox.Show("Select at least one person or add an employee ID.", "New group"); return; }
        Step = 2;
    }

    [RelayCommand]
    private void Back()
    {
        if (Step == 2) Step = 1;
        else main.Panel = SidePanel.Chats;
    }

    [RelayCommand]
    private void PickIcon()
    {
        var dlg = new OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.gif" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            _avatarBytes = Images.SquareJpeg(dlg.FileName, 160);
            Avatar = Images.From(_avatarBytes, 160);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }

    [RelayCommand]
    private async Task Create()
    {
        if (string.IsNullOrWhiteSpace(Name)) { MessageBox.Show("Enter a group name.", "New group"); return; }
        try
        {
            var ids = _all.Values.Where(v => v.IsChecked).Select(v => v.Id).ToList();
            var pending = PendingIds;
            var conv = await main.Node.CreateGroupAsync(Name.Trim(), string.IsNullOrWhiteSpace(Description) ? null : Description.Trim(),
                _avatarBytes, ids, pending);
            main.Panel = SidePanel.Chats;
            main.OpenConversation(conv);
            var waiting = main.Node.PendingEmployeeIds(conv).Count;
            if (waiting > 0) main.Toast($"{waiting} employee ID(s) will join automatically when they install LanChat");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LanChat"); }
    }
}
