using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace LanChat.App.Helpers;

/// <summary>
/// Colour themes, switched live: every <c>B.*</c> brush (and the logo / wallpaper drawings) is replaced in the
/// application resources, and the UI refers to them with DynamicResource, so open windows recolour at once.
/// </summary>
public static class ThemeManager
{
    public sealed record Theme(string Key, string Name, bool IsDark, IReadOnlyDictionary<string, string> Colors, (string From, string To)? Rail)
    {
        public Color Get(string key) => Parse(Colors[key]);
    }

    public const string DefaultKey = "green";

    /// <summary>Keys every palette defines (without the "B." prefix).</summary>
    private static readonly Dictionary<string, string> Green = new()
    {
        ["Primary"] = "#00A884", ["PrimaryDark"] = "#008069", ["Badge"] = "#25D366", ["OnPrimary"] = "#FFFFFF",
        ["Window"] = "#DADBD3", ["Surface"] = "#FFFFFF", ["Panel"] = "#F0F2F5", ["Wallpaper"] = "#EFEAE2", ["Welcome"] = "#F0F2F5",
        ["Outgoing"] = "#D9FDD3", ["Incoming"] = "#FFFFFF", ["OutgoingInner"] = "#D1F4CC", ["IncomingInner"] = "#F5F6F6",
        ["Text"] = "#111B21", ["Text2"] = "#667781", ["Icon"] = "#54656F", ["Muted"] = "#8696A0", ["Title"] = "#41525D",
        ["Divider"] = "#E9EDEF", ["Border"] = "#D1D7DB", ["Hover"] = "#F5F6F6", ["Selected"] = "#F0F2F5",
        ["Blue"] = "#53BDEB", ["Danger"] = "#EA0038", ["ChipOn"] = "#E7FCE3", ["ChipHover"] = "#E9EDEF", ["White"] = "#FFFFFF",
        ["Rail"] = "#F0F2F5", ["RailIcon"] = "#54656F", ["RailSelected"] = "#D9DBDF", ["RailHover"] = "#1A54656F",
        ["Input"] = "#FFFFFF", ["Menu"] = "#FFFFFF", ["MenuText"] = "#3B4A54", ["MenuHover"] = "#F0F2F5",
        ["Tooltip"] = "#3B4A54", ["TooltipText"] = "#FFFFFF", ["Toast"] = "#E6111B21", ["ToastText"] = "#FFFFFF",
        ["Pattern"] = "#0F111B21", ["DocCard"] = "#0D0B141A", ["Banner"] = "#E7FCE3", ["BannerBorder"] = "#C9EFC2",
        ["Quote"] = "#0D0B141A", ["QuoteBar"] = "#06CF9C", ["QuoteAuthor"] = "#06A77D",
        ["Track"] = "#C4C9CC", ["IconHover"] = "#1A54656F", ["IconPressed"] = "#3354656F", ["Scroll"] = "#33111B21",
        ["Link"] = "#027EB5", ["Pill"] = "#FFFFFF", ["PillText"] = "#54656F", ["Notice"] = "#F7FFFFFF",
        ["AvatarBg"] = "#DFE5E7", ["Warn"] = "#FFF6D6", ["WarnBorder"] = "#F2D98A", ["Canvas"] = "#E4E7EA", ["EmptyIcon"] = "#C4C9CC",
    };

    private static Dictionary<string, string> Light(params (string Key, string Value)[] changes)
    {
        var d = new Dictionary<string, string>(Green);
        foreach (var (k, v) in changes) d[k] = v;
        return d;
    }

    private static readonly Dictionary<string, string> Ocean = Light(
        ("Primary", "#0A84D6"), ("PrimaryDark", "#0868AE"), ("Badge", "#1E88E5"),
        ("Window", "#D3DDE6"), ("Panel", "#EEF3F8"), ("Wallpaper", "#E4EEF7"), ("Welcome", "#EEF3F8"),
        ("Outgoing", "#D6ECFF"), ("OutgoingInner", "#C6E2FA"), ("IncomingInner", "#F2F6FA"),
        ("Text", "#0F1A24"), ("Text2", "#5E7083"), ("Icon", "#4D6276"), ("Muted", "#8394A5"), ("Title", "#34506B"),
        ("Divider", "#E4EBF2"), ("Border", "#CAD6E1"), ("Hover", "#F2F6FA"), ("Selected", "#E6F0FA"),
        ("ChipOn", "#DCEDFF"), ("ChipHover", "#E2EAF2"), ("RailIcon", "#FFFFFF"), ("RailSelected", "#38FFFFFF"), ("RailHover", "#1FFFFFFF"),
        ("MenuHover", "#EDF3F9"), ("Tooltip", "#264257"), ("Toast", "#E60D2236"),
        ("Pattern", "#100A3B66"), ("DocCard", "#0F0A3B66"), ("Banner", "#DCEDFF"), ("BannerBorder", "#B5D6F4"),
        ("Quote", "#0F0A3B66"), ("QuoteBar", "#1E9BF0"), ("QuoteAuthor", "#0A74C2"), ("Link", "#0A6FC2"),
        ("AvatarBg", "#DCE5EE"), ("Canvas", "#E1E8EF"));

    private static readonly Dictionary<string, string> Purple = Light(
        ("Primary", "#7B4FD6"), ("PrimaryDark", "#6034BF"), ("Badge", "#8E5CF0"),
        ("Window", "#DDD8E8"), ("Panel", "#F3F0FA"), ("Wallpaper", "#ECE6F7"), ("Welcome", "#F3F0FA"),
        ("Outgoing", "#EADFFF"), ("OutgoingInner", "#DED0FA"), ("IncomingInner", "#F5F3FA"),
        ("Text", "#1A1427"), ("Text2", "#6C6380"), ("Icon", "#5D5373"), ("Muted", "#9086A3"), ("Title", "#4A3D66"),
        ("Divider", "#ECE8F3"), ("Border", "#D6CFE3"), ("Hover", "#F6F3FB"), ("Selected", "#EEE8F9"),
        ("ChipOn", "#EEE5FF"), ("ChipHover", "#E9E4F2"), ("RailIcon", "#FFFFFF"), ("RailSelected", "#38FFFFFF"), ("RailHover", "#1FFFFFFF"),
        ("MenuHover", "#F2EEFA"), ("Tooltip", "#3D2F5C"), ("Toast", "#E6221838"),
        ("Pattern", "#103A1F70"), ("DocCard", "#0F3A1F70"), ("Banner", "#EEE5FF"), ("BannerBorder", "#D5C4F7"),
        ("Quote", "#0F3A1F70"), ("QuoteBar", "#9B6BFF"), ("QuoteAuthor", "#7044D0"), ("Link", "#6A3FD0"),
        ("AvatarBg", "#E5DFF0"), ("Canvas", "#E8E4F0"));

    private static readonly Dictionary<string, string> Sunset = Light(
        ("Primary", "#EF6C00"), ("PrimaryDark", "#C85A00"), ("Badge", "#F4511E"),
        ("Window", "#E8DCD3"), ("Panel", "#FBF2EC"), ("Wallpaper", "#F7EBE1"), ("Welcome", "#FBF2EC"),
        ("Outgoing", "#FFE4CF"), ("OutgoingInner", "#FCD7BA"), ("IncomingInner", "#FAF5F1"),
        ("Text", "#24170F"), ("Text2", "#7D6A5E"), ("Icon", "#6E5A4D"), ("Muted", "#A08F84"), ("Title", "#5E4434"),
        ("Divider", "#F2E8E1"), ("Border", "#E3D3C8"), ("Hover", "#FCF6F2"), ("Selected", "#F8EDE5"),
        ("ChipOn", "#FFEBDC"), ("ChipHover", "#F2E7DF"), ("RailIcon", "#FFFFFF"), ("RailSelected", "#38FFFFFF"), ("RailHover", "#1FFFFFFF"),
        ("MenuHover", "#FBF1EA"), ("Tooltip", "#5A3A26"), ("Toast", "#E6331F12"),
        ("Pattern", "#10703410"), ("DocCard", "#0F703410"), ("Banner", "#FFEBDC"), ("BannerBorder", "#F7CFAF"),
        ("Quote", "#0F703410"), ("QuoteBar", "#FF8A3D"), ("QuoteAuthor", "#D45F00"), ("Link", "#C2410C"),
        ("AvatarBg", "#EFE3DA"), ("Canvas", "#EFE7E1"));

    private static readonly Dictionary<string, string> Dark = new(Green)
    {
        ["Primary"] = "#00A884", ["PrimaryDark"] = "#00A884", ["Badge"] = "#00A884", ["OnPrimary"] = "#111B21",
        ["Window"] = "#111B21", ["Surface"] = "#111B21", ["Panel"] = "#202C33", ["Wallpaper"] = "#0B141A", ["Welcome"] = "#222E35",
        ["Outgoing"] = "#005C4B", ["Incoming"] = "#202C33", ["OutgoingInner"] = "#025144", ["IncomingInner"] = "#1D282F",
        ["Text"] = "#E9EDEF", ["Text2"] = "#8696A0", ["Icon"] = "#AEBAC1", ["Muted"] = "#8696A0", ["Title"] = "#E9EDEF",
        ["Divider"] = "#222D34", ["Border"] = "#2F3B43", ["Hover"] = "#202C33", ["Selected"] = "#2A3942",
        ["Blue"] = "#53BDEB", ["Danger"] = "#F15C6D", ["ChipOn"] = "#0A332C", ["ChipHover"] = "#2A3942", ["White"] = "#111B21",
        ["Rail"] = "#202C33", ["RailIcon"] = "#AEBAC1", ["RailSelected"] = "#374248", ["RailHover"] = "#1AFFFFFF",
        ["Input"] = "#2A3942", ["Menu"] = "#233138", ["MenuText"] = "#D1D7DB", ["MenuHover"] = "#182229",
        ["Tooltip"] = "#3B4A54", ["TooltipText"] = "#FFFFFF", ["Toast"] = "#F2384A55", ["ToastText"] = "#FFFFFF",
        ["Pattern"] = "#0CFFFFFF", ["DocCard"] = "#26000000", ["Banner"] = "#0A332C", ["BannerBorder"] = "#134D41",
        ["Quote"] = "#26000000", ["QuoteBar"] = "#06CF9C", ["QuoteAuthor"] = "#06CF9C",
        ["Track"] = "#3B4A54", ["IconHover"] = "#1AFFFFFF", ["IconPressed"] = "#33FFFFFF", ["Scroll"] = "#40FFFFFF",
        ["Link"] = "#53BDEB", ["Pill"] = "#182229", ["PillText"] = "#8696A0", ["Notice"] = "#182229",
        ["AvatarBg"] = "#2A3942", ["Warn"] = "#3A321C", ["WarnBorder"] = "#5C4E25", ["Canvas"] = "#0B141A", ["EmptyIcon"] = "#3B4A54",
    };

    private static readonly Dictionary<string, string> Black = new(Dark)
    {
        ["Primary"] = "#00BFA5", ["PrimaryDark"] = "#1DE9B6", ["Badge"] = "#00BFA5", ["OnPrimary"] = "#00201B",
        ["Window"] = "#000000", ["Surface"] = "#000000", ["Panel"] = "#0F0F0F", ["Wallpaper"] = "#000000", ["Welcome"] = "#000000",
        ["Outgoing"] = "#003D36", ["Incoming"] = "#161616", ["OutgoingInner"] = "#00322C", ["IncomingInner"] = "#101010",
        ["Text"] = "#F2F2F2", ["Text2"] = "#9AA0A6", ["Icon"] = "#C2C7CC", ["Muted"] = "#80868B", ["Title"] = "#F2F2F2",
        ["Divider"] = "#1A1A1A", ["Border"] = "#262626", ["Hover"] = "#121212", ["Selected"] = "#1C1C1C",
        ["Blue"] = "#4FC3F7", ["Danger"] = "#FF5370", ["ChipOn"] = "#002B26", ["ChipHover"] = "#1C1C1C", ["White"] = "#000000",
        ["Rail"] = "#000000", ["RailIcon"] = "#C2C7CC", ["RailSelected"] = "#1F1F1F", ["RailHover"] = "#14FFFFFF",
        ["Input"] = "#141414", ["Menu"] = "#121212", ["MenuText"] = "#E0E0E0", ["MenuHover"] = "#1F1F1F",
        ["Tooltip"] = "#262626", ["Toast"] = "#F2202020",
        ["Pattern"] = "#09FFFFFF", ["DocCard"] = "#1AFFFFFF", ["Banner"] = "#002B26", ["BannerBorder"] = "#00463E",
        ["Quote"] = "#14FFFFFF", ["QuoteBar"] = "#00BFA5", ["QuoteAuthor"] = "#1DE9B6",
        ["Track"] = "#333333", ["Link"] = "#4FC3F7", ["Pill"] = "#141414", ["PillText"] = "#9AA0A6", ["Notice"] = "#141414",
        ["AvatarBg"] = "#1F1F1F", ["Warn"] = "#2B2513", ["WarnBorder"] = "#4A3F1C", ["Canvas"] = "#050505", ["EmptyIcon"] = "#333333",
    };

    public static IReadOnlyList<Theme> All { get; } =
    [
        new("green", "Classic Green", false, Green, null),
        new("ocean", "Ocean Blue", false, Ocean, ("#1294E8", "#0A5DA3")),
        new("purple", "Royal Purple", false, Purple, ("#8A5CE6", "#4E2A9E")),
        new("sunset", "Sunset Orange", false, Sunset, ("#FB8C00", "#D84315")),
        new("dark", "Dark", true, Dark, null),
        new("black", "Black", true, Black, null),
    ];

    public static Theme Current { get; private set; } = All[0];

    /// <summary>Raised after a theme was applied (for code that draws with theme colours).</summary>
    public static event Action? Changed;

    public static Theme Get(string? key) => All.FirstOrDefault(t => t.Key == key) ?? All[0];

    public static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static SolidColorBrush Solid(string hex)
    {
        var b = new SolidColorBrush(Parse(hex));
        b.Freeze();
        return b;
    }

    /// <summary>Applies a theme to the running application (unknown keys fall back to Classic Green).</summary>
    public static void Apply(string? key)
    {
        var app = Application.Current;
        if (app is null) return;
        var t = Get(key);
        var res = app.Resources;
        foreach (var (name, hex) in t.Colors) res["B." + name] = Solid(hex);
        if (t.Rail is var (from, to))
        {
            var rail = new LinearGradientBrush(Parse(from), Parse(to), new Point(0, 0), new Point(0.35, 1));
            rail.Freeze();
            res["B.Rail"] = rail;
        }
        res["C.Primary"] = t.Get("Primary");
        res["Logo"] = Logo(t.Get("Primary"), Colors.White);
        res["LogoWhite"] = Logo(Colors.White, t.Get("Primary"));
        res["Wallpaper"] = Wallpaper(t.Get("Pattern"));
        Current = t;
        if (!_hooked)
        {
            // Every window (main, viewers, dialogs) gets a title bar that matches the theme when it opens.
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => TitleBar((Window)s)));
            _hooked = true;
        }
        foreach (Window w in app.Windows) TitleBar(w);
        Changed?.Invoke();
    }

    private static bool _hooked;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Dark or light window title bar (Windows 10 1809+), following the theme.</summary>
    public static void TitleBar(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dark = Current.IsDark ? 1 : 0;
        // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE; Windows 10 before 20H1 used 19.
        if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
    }

    private static readonly Geometry Bubble = Geometry.Parse(
        "M50,24 C33,24 21,34.5 21,48 C21,55 24.5,61.3 30,65.6 L27,77 L40.5,70.3 C43.5,71.2 46.7,71.7 50,71.7 C67,71.7 79,61.2 79,48 C79,34.5 67,24 50,24 Z");
    private static readonly Geometry Dots = Geometry.Parse(
        "M34,48 a4,4 0 1,0 8,0 a4,4 0 1,0 -8,0 M46,48 a4,4 0 1,0 8,0 a4,4 0 1,0 -8,0 M58,48 a4,4 0 1,0 8,0 a4,4 0 1,0 -8,0");

    /// <summary>The app logo: a disc, a speech bubble and three dots.</summary>
    public static DrawingImage Logo(Color disc, Color bubble)
    {
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(disc), null, new EllipseGeometry(new Point(50, 50), 50, 50)));
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(bubble), null, Bubble));
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(disc), null, Dots));
        var img = new DrawingImage(g);
        img.Freeze();
        return img;
    }

    /// <summary>The faint doodle pattern tiled behind the messages.</summary>
    private static DrawingBrush Wallpaper(Color stroke)
    {
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 140, 140))));
        g.Children.Add(new GeometryDrawing(null, new Pen(new SolidColorBrush(stroke), 2), Geometry.Parse(
            "M18,20 a8,8 0 1,0 16,0 a8,8 0 1,0 -16,0 M90,30 h20 v14 h-20 Z M40,90 l10,-16 l10,16 Z M100,100 a6,6 0 1,0 12,0 a6,6 0 1,0 -12,0 " +
            "M60,48 h14 M67,41 v14 M118,70 l8,8 M126,70 l-8,8 M14,120 q10,-12 20,0")));
        var b = new DrawingBrush(g) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 140, 140), ViewportUnits = BrushMappingMode.Absolute };
        b.Freeze();
        return b;
    }

    /// <summary>The current brush for a theme key ("B.Text", …), for code that draws by hand.</summary>
    public static Brush Brush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Magenta;
}
