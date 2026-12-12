using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using LanChat.App.Helpers;
using LanChat.Core.Engine;
using LanChat.Core.Model;

namespace LanChat.App.ViewModels;

public static class ListSync
{
    /// <summary>Reorders/inserts/removes so <paramref name="target"/> matches <paramref name="items"/> without recreating VMs.</summary>
    public static void Apply<T>(ObservableCollection<T> target, IList<T> items) where T : class
    {
        var keep = new HashSet<T>(items);
        for (var i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i])) target.RemoveAt(i);
        for (var i = 0; i < items.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], items[i])) continue;
            var idx = target.IndexOf(items[i]);
            if (idx >= 0) target.Move(idx, i);
            else target.Insert(i, items[i]);
        }
        while (target.Count > items.Count) target.RemoveAt(target.Count - 1);
    }
}

/// <summary>Draws ✓ / ✓✓ / blue ✓✓ / clock for message status.</summary>
public sealed class TicksView : FrameworkElement
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(nameof(Status), typeof(MsgStatus?), typeof(TicksView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public MsgStatus? Status { get => (MsgStatus?)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }

    private static readonly Typeface Icons = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Brush Gray = Frozen(Color.FromRgb(0x8C, 0x96, 0x9C));
    private static readonly Brush Blue = Frozen(Color.FromRgb(0x53, 0xBD, 0xEB));

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    protected override Size MeasureOverride(Size availableSize) => Status switch
    {
        null => new Size(0, 0),
        MsgStatus.Pending => new Size(13, 12),
        MsgStatus.Cloud => new Size(26, 12),
        _ => new Size(17, 12),
    };

    protected override void OnRender(DrawingContext dc)
    {
        if (Status is not { } s) return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText G(string glyph, Brush b, double size = 11) =>
            new(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Icons, size, b, dpi);
        switch (s)
        {
            case MsgStatus.Pending:
                dc.DrawText(G("", Gray, 10), new Point(1, 1));
                break;
            case MsgStatus.Sent:
                dc.DrawText(G("", Gray), new Point(2, 0));
                break;
            case MsgStatus.Cloud:
                // ✓ + cloud: everyone still waiting can fetch it from the internet sync.
                dc.DrawText(G("", Gray), new Point(2, 0));
                dc.DrawText(G("", Gray, 10), new Point(15, 1));
                break;
            default:
                var b = s == MsgStatus.Read ? Blue : Gray;
                dc.DrawText(G("", b), new Point(0, 0));
                dc.DrawText(G("", b), new Point(5, 0));
                break;
        }
    }
}

public sealed partial class ChatItemVM(string id) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] private bool _isGroup;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _preview = "";
    [ObservableProperty] private string? _prefix;
    [ObservableProperty] private string _time = "";
    [ObservableProperty] private int _unread;
    [ObservableProperty] private ImageSource? _avatar;
    [ObservableProperty] private bool _online;
    [ObservableProperty] private bool _remote;
    [ObservableProperty] private MsgStatus? _status;
    [ObservableProperty] private bool _muted;
    [ObservableProperty] private bool _pinned;
    [ObservableProperty] private bool _left;
    [ObservableProperty] private string? _typing;
    /// <summary>Colour key for initials avatars: the person's uid for direct chats, so a colleague has one colour everywhere.</summary>
    [ObservableProperty] private string _avatarKey = "";
    public ConversationView? View { get; private set; }

    public bool HasUnread => Unread > 0;
    public override string ToString() => Title;
    partial void OnUnreadChanged(int value) => OnPropertyChanged(nameof(HasUnread));

    public void Update(ConversationView v)
    {
        View = v;
        IsGroup = v.Kind == ConvKind.Group;
        AvatarKey = v.PeerUid ?? v.Id;
        Title = v.Title;
        Preview = v.Draft is { Length: > 0 } d ? "Draft: " + d : (v.LastPreview ?? (IsGroup ? "Group created" : "")).ReplaceLineEndings(" ");
        Prefix = v.Draft is { Length: > 0 } ? null : v.LastIsMine ? null : v.LastAuthorName is { } n ? n + ": " : null;
        Status = v.Draft is { Length: > 0 } ? null : v.LastStatus;
        Time = Fmt.ListTime(v.LastTs);
        Unread = v.Unread;
        Avatar = Images.From(v.Avatar, 96);
        Online = v.Kind == ConvKind.Direct && v.Online;
        Remote = v.Kind == ConvKind.Direct && v.PeerReach is PeerReach.Internet or PeerReach.Office;
        Muted = v.Muted;
        Pinned = v.Pinned;
        Left = v.Left;
    }
}

/// <summary>All users tabs: this network, online through the internet, offline / out of reach.</summary>
public enum UserTab { Nearby, Internet, Other }

public sealed partial class UserItemVM(string uid) : ObservableObject
{
    public string Uid { get; } = uid;
    [ObservableProperty] private string? _empId;
    [ObservableProperty] private string? _mobile;
    [ObservableProperty] private string? _ip;
    [ObservableProperty] private string? _office;
    [ObservableProperty] private bool _sameOffice;
    /// <summary>Not in this office: drawn lighter.</summary>
    [ObservableProperty] private bool _faded;
    /// <summary>"Your office · 10.155.x.x" / "Other offices": section header shown above this row.</summary>
    [ObservableProperty] private string? _header;
    [ObservableProperty] private string _officeText = "";
    [ObservableProperty] private string _connection = "";
    [ObservableProperty] private string _lastSeenText = "";
    [ObservableProperty] private string? _host;
    [ObservableProperty] private string? _osUser;
    /// <summary>Warning: another PC still uses this employee ID.</summary>
    [ObservableProperty] private string? _dupText;
    /// <summary>Note: an old PC of someone who has moved to a new one.</summary>
    [ObservableProperty] private string? _replacedText;
    [ObservableProperty] private bool _isDuplicate;
    public UserTab Tab { get; private set; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string? _designation;
    [ObservableProperty] private ImageSource? _avatar;
    [ObservableProperty] private bool _online;
    [ObservableProperty] private bool _remote;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _blocked;
    [ObservableProperty] private bool _isRelay;
    [ObservableProperty] private bool _isChecked;
    public override string ToString() => Name;

    public void Update(PeerView p)
    {
        Name = p.Name;
        Designation = p.Designation;
        Avatar = Images.From(p.Avatar, 96);
        Online = p.Online;
        Remote = !p.Online && p.Reach is PeerReach.Internet or PeerReach.Office;
        Blocked = p.Blocked;
        IsRelay = p.IsRelay;
        EmpId = p.EmpId;
        Mobile = p.Mobile;
        Ip = p.Ip;
        Office = p.Office;
        SameOffice = p.SameOffice;
        Faded = !p.SameOffice || p.Replaced;
        Host = p.Host;
        OsUser = p.OsUser;
        IsDuplicate = p.DuplicateOf is not null;
        DupText = p.DuplicateOf is null ? null
            : $"Employee ID {p.EmpId} is also used by {p.DuplicateOf}. LanChat can't tell which PC is genuine, so confirm with the person before sharing anything private.";
        ReplacedText = p.Replaced
            ? "Old PC: this employee now uses LanChat on a newer PC with the same employee ID. Message the new account instead." : null;
        OfficeText = p.SameOffice ? "Your office" : p.Office ?? "";
        Tab = p.Reach switch { PeerReach.Lan => UserTab.Nearby, PeerReach.Internet or PeerReach.Office => UserTab.Internet, _ => UserTab.Other };
        Connection = p.Reach switch
        {
            PeerReach.Lan => "Online on this network",
            PeerReach.Internet => "Online through the internet",
            PeerReach.Office => "Online through another office's internet gateway",
            _ => "Offline or out of reach",
        };
        if (p.Replaced) Tab = UserTab.Other;
        LastSeenText = p.Reach != PeerReach.Offline ? "Online now" : Fmt.LastSeen(p.LastSeen);
        var state = p.Reach switch
        {
            PeerReach.Lan => "Online" + (string.IsNullOrEmpty(p.Ip) ? "" : " · " + p.Ip),
            PeerReach.Internet => "Online via internet",
            PeerReach.Office => "Online · another office network",
            _ => Fmt.LastSeen(p.LastSeen) + (string.IsNullOrEmpty(p.Ip) ? "" : " · " + p.Ip),
        };
        Status = p.Blocked ? "Blocked"
            : p.Replaced ? "Old PC · replaced by a newer PC"
            : p.DuplicateOf is not null ? "⚠ Same employee ID as " + p.DuplicateOf
            : state + (p.IsGateway ? " · internet gateway" : "") + (p.IsRelay ? " · relay" : "");
    }
}

public sealed partial class MemberVM : ObservableObject
{
    public required string Uid { get; init; }
    public required string Name { get; init; }
    public string? Designation { get; init; }
    public ImageSource? Avatar { get; init; }
    public bool Admin { get; init; }
    public bool Online { get; init; }
    public bool Remote { get; init; }
    public bool IsMe { get; init; }
    public string Display => IsMe ? "You" : Name;
    public override string ToString() => Display;
}

/// <summary>Selectable entry for picker dialogs (people or chats).</summary>
public sealed partial class PickVM : ObservableObject
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Subtitle { get; init; }
    public ImageSource? Avatar { get; init; }
    public bool IsGroup { get; init; }
    public bool Online { get; init; }
    /// <summary>Reachable through the internet sync (blue dot).</summary>
    public bool Remote { get; init; }
    /// <summary>What the avatar's colour comes from: the person's id, so it matches the chat list.</summary>
    public string? AvatarKey { get; init; }
    public string ColorKey => AvatarKey ?? Id;
    /// <summary>Another office (shown lighter than colleagues in this office).</summary>
    public bool Faded { get; init; }
    [ObservableProperty] private bool _isChecked;
    public override string ToString() => Title;
}


/// <summary>A colour-theme card in Settings: a mini preview of the chat in that theme.</summary>
public sealed partial class ThemeCardVM : ObservableObject
{
    public ThemeCardVM(ThemeManager.Theme t)
    {
        Key = t.Key;
        Name = t.Name;
        Brush B(string k) { var b = new SolidColorBrush(t.Get(k)); b.Freeze(); return b; }
        Primary = B("Primary");
        Panel = B("Panel");
        Wallpaper = B("Wallpaper");
        Outgoing = B("Outgoing");
        Incoming = B("Incoming");
        Text = B("Text2");
        Surface = B("Surface");
        if (t.Rail is var (from, to))
        {
            var g = new LinearGradientBrush(ThemeManager.Parse(from), ThemeManager.Parse(to), 90);
            g.Freeze();
            Rail = g;
        }
        else Rail = B("Rail");
    }

    public string Key { get; }
    public string Name { get; }
    public Brush Primary { get; }
    public Brush Panel { get; }
    public Brush Wallpaper { get; }
    public Brush Outgoing { get; }
    public Brush Incoming { get; }
    public Brush Text { get; }
    public Brush Surface { get; }
    public Brush Rail { get; }
    [ObservableProperty] private bool _isSelected;
}
