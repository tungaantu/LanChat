using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LanChat.App.Helpers;

/// <summary>Circular avatar: photo if available, otherwise coloured initials; optional online dot.</summary>
public sealed class AvatarView : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source), typeof(ImageSource), typeof(AvatarView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(AvatarView),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty KeyProperty = DependencyProperty.Register(nameof(Key), typeof(string), typeof(AvatarView),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty OnlineProperty = DependencyProperty.Register(nameof(Online), typeof(bool), typeof(AvatarView),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IsGroupProperty = DependencyProperty.Register(nameof(IsGroup), typeof(bool), typeof(AvatarView),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    /// <summary>Reachable through the internet sync (blue dot) rather than on this LAN (green dot).</summary>
    public static readonly DependencyProperty RemoteProperty = DependencyProperty.Register(nameof(Remote), typeof(bool), typeof(AvatarView),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public ImageSource? Source { get => (ImageSource?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string Key { get => (string)GetValue(KeyProperty); set => SetValue(KeyProperty, value); }
    public bool Online { get => (bool)GetValue(OnlineProperty); set => SetValue(OnlineProperty, value); }
    public bool IsGroup { get => (bool)GetValue(IsGroupProperty); set => SetValue(IsGroupProperty, value); }
    public bool Remote { get => (bool)GetValue(RemoteProperty); set => SetValue(RemoteProperty, value); }

    /// <summary>Ring around the online dot (the theme's surface colour).</summary>
    public static readonly DependencyProperty RingBrushProperty = DependencyProperty.Register(nameof(RingBrush), typeof(Brush), typeof(AvatarView),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush RingBrush { get => (Brush)GetValue(RingBrushProperty); set => SetValue(RingBrushProperty, value); }

    public AvatarView() => SetResourceReference(RingBrushProperty, "B.Surface");

    private static readonly string[] Palette =
        ["#00A884", "#1F7AEC", "#7F66FF", "#E542A3", "#FF8F2C", "#02A698", "#D7263D", "#009DE2", "#6A994E", "#8E5A2B", "#5E6B78", "#C2185B"];

    public static Brush ColorFor(string key)
    {
        var h = 0;
        foreach (var ch in key ?? "") h = unchecked(h * 31 + ch);
        var b = (SolidColorBrush)new BrushConverter().ConvertFrom(Palette[Math.Abs(h % Palette.Length)])!;
        b.Freeze();
        return b;
    }

    public static string InitialsOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var s = parts.Length >= 2 ? $"{char.ToUpper(parts[0][0])}{char.ToUpper(parts[^1][0])}" : char.ToUpper(parts[0][0]).ToString();
        return s;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        var c = new Point(size / 2, size / 2);
        var r = size / 2;
        if (Source is not null)
        {
            var brush = new ImageBrush(Source) { Stretch = Stretch.UniformToFill };
            dc.DrawEllipse(brush, null, c, r, r);
        }
        else
        {
            dc.DrawEllipse(ColorFor(string.IsNullOrEmpty(Key) ? Text : Key), null, c, r, r);
            var label = IsGroup && string.IsNullOrEmpty(Text) ? "" : InitialsOf(Text);
            var family = IsGroup && string.IsNullOrEmpty(Text) ? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") : new FontFamily("Segoe UI");
            var ft = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                size * 0.38, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(c.X - ft.Width / 2, c.Y - ft.Height / 2));
        }
        if (Online || Remote)
        {
            var dr = Math.Max(4, size * 0.13);
            var dc2 = new Point(size - dr - 1, size - dr - 1);
            dc.DrawEllipse(RingBrush, null, dc2, dr + 2, dr + 2);
            dc.DrawEllipse(Online ? OnlineBrush : RemoteBrush, null, dc2, dr, dr);
        }
    }

    private static readonly Brush OnlineBrush = CreateFrozen("#25D366");
    private static readonly Brush RemoteBrush = CreateFrozen("#34B7F1");

    private static Brush CreateFrozen(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFrom(hex)!;
        b.Freeze();
        return b;
    }
}

public static class Images
{
    private static readonly Dictionary<string, ImageSource> Cache = [];

    public static ImageSource? From(byte[]? bytes, int decodeWidth = 0)
    {
        if (bytes is null || bytes.Length == 0) return null;
        var key = Convert.ToHexString(SHA1.HashData(bytes)) + ":" + decodeWidth;
        lock (Cache)
            if (Cache.TryGetValue(key, out var hit)) return hit;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodeWidth > 0) img.DecodePixelWidth = decodeWidth;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            lock (Cache)
            {
                if (Cache.Count > 500) Cache.Clear();
                Cache[key] = img;
            }
            return img;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Center-crops to a square, scales to <paramref name="px"/> and encodes JPEG (kept under ~48 KB).</summary>
    public static byte[] SquareJpeg(string path, int px = 192)
    {
        var src = new BitmapImage();
        src.BeginInit();
        src.CacheOption = BitmapCacheOption.OnLoad;
        src.UriSource = new Uri(path);
        src.EndInit();
        var side = Math.Min(src.PixelWidth, src.PixelHeight);
        var crop = new CroppedBitmap(src, new Int32Rect((src.PixelWidth - side) / 2, (src.PixelHeight - side) / 2, side, side));
        var scaled = new TransformedBitmap(crop, new ScaleTransform((double)px / side, (double)px / side));
        for (var q = 88; ; q -= 12)
        {
            var enc = new JpegBitmapEncoder { QualityLevel = q };
            enc.Frames.Add(BitmapFrame.Create(scaled));
            using var ms = new MemoryStream();
            enc.Save(ms);
            if (ms.Length < 48 * 1024 || q <= 40) return ms.ToArray();
        }
    }

    /// <summary>Thumbnail for image messages (max 320 px wide, JPEG q70).</summary>
    public static (byte[] Jpeg, int W, int H)? Thumbnail(string path)
    {
        try
        {
            var probe = BitmapFrame.Create(new Uri(path), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            int w = probe.PixelWidth, h = probe.PixelHeight;
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.UriSource = new Uri(path);
            if (w > 320) img.DecodePixelWidth = 320;
            img.EndInit();
            var enc = new JpegBitmapEncoder { QualityLevel = 70 };
            enc.Frames.Add(BitmapFrame.Create(img));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return (ms.ToArray(), w, h);
        }
        catch
        {
            return null;
        }
    }
}

public static class Fmt
{
    public static DateTime Local(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;

    public static string Time(long ms) => Local(ms).ToString("t", CultureInfo.CurrentCulture);

    public static string ListTime(long ms)
    {
        if (ms <= 0) return "";
        var d = Local(ms);
        var today = DateTime.Today;
        if (d.Date == today) return d.ToString("t", CultureInfo.CurrentCulture);
        if (d.Date == today.AddDays(-1)) return "Yesterday";
        if (d.Date > today.AddDays(-7)) return d.ToString("dddd", CultureInfo.CurrentCulture);
        return d.ToString("d", CultureInfo.CurrentCulture);
    }

    public static string DayLabel(DateTime d)
    {
        var today = DateTime.Today;
        if (d.Date == today) return "TODAY";
        if (d.Date == today.AddDays(-1)) return "YESTERDAY";
        if (d.Date > today.AddDays(-7)) return d.ToString("dddd", CultureInfo.CurrentCulture).ToUpperInvariant();
        return d.ToString("D", CultureInfo.CurrentCulture);
    }

    public static string LastSeen(long ms)
    {
        if (ms <= 0) return "offline";
        var d = Local(ms);
        if (d.Date == DateTime.Today) return "last seen today at " + d.ToString("t", CultureInfo.CurrentCulture);
        if (d.Date == DateTime.Today.AddDays(-1)) return "last seen yesterday at " + d.ToString("t", CultureInfo.CurrentCulture);
        return "last seen " + d.ToString("d", CultureInfo.CurrentCulture);
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };

    public static void OpenShell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show("Could not open: " + ex.Message, "LanChat"); }
    }
}

/// <summary>TextBlock attached property that renders text with clickable links (http, www, UNC paths).</summary>
public static partial class RichText
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached("Text", typeof(string), typeof(RichText),
        new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject d) => (string?)d.GetValue(TextProperty);
    public static void SetText(DependencyObject d, string? v) => d.SetValue(TextProperty, v);

    /// <summary>Invisible trailing run that reserves room for the time/ticks overlay on the last line (WhatsApp style).</summary>
    public static readonly DependencyProperty SpacerProperty = DependencyProperty.RegisterAttached("Spacer", typeof(string), typeof(RichText),
        new PropertyMetadata(null, OnTextChanged));

    public static string? GetSpacer(DependencyObject d) => (string?)d.GetValue(SpacerProperty);
    public static void SetSpacer(DependencyObject d, string? v) => d.SetValue(SpacerProperty, v);

    [GeneratedRegex(@"(https?://[^\s<>""]+|www\.[^\s<>""]+|\\\\[^\s<>""|?*]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LinkRegex();

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.Inlines.Clear();
        var text = GetText(tb) ?? "";
        var pos = 0;
        foreach (Match m in LinkRegex().Matches(text))
        {
            if (m.Index > pos) tb.Inlines.Add(new Run(text[pos..m.Index]));
            var url = m.Value.TrimEnd('.', ',', ')', ';', ':');
            var link = new Hyperlink(new Run(url));
            link.SetResourceReference(TextElement.ForegroundProperty, "B.Link");
            var target = url.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "http://" + url : url;
            link.Click += (_, _) => Fmt.OpenShell(target);
            link.ToolTip = target;
            tb.Inlines.Add(link);
            pos = m.Index + url.Length;
        }
        if (pos < text.Length) tb.Inlines.Add(new Run(text[pos..]));
        if (GetSpacer(tb) is { Length: > 0 } spacer)
            tb.Inlines.Add(new Run(spacer) { Foreground = Brushes.Transparent, FontSize = 11 });
    }
}

/// <summary>Coalesces bursts of refresh requests into one UI update.</summary>
public sealed class Throttle(TimeSpan delay, Action action)
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = delay };
    private bool _wired;

    public void Request()
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.BeginInvoke(Request);
            return;
        }
        if (!_wired)
        {
            _timer.Tick += (_, _) => { _timer.Stop(); action(); };
            _wired = true;
        }
        if (!_timer.IsEnabled) _timer.Start();
    }
}

public static class Sound
{
    private static byte[]? _wav;

    /// <summary>Soft two-tone chime synthesised at runtime (no audio files shipped).</summary>
    public static void Chime()
    {
        try
        {
            _wav ??= Build();
            using var player = new SoundPlayer(new MemoryStream(_wav));
            player.Play();
        }
        catch { /* no audio device */ }
    }

    private static byte[] Build()
    {
        const int rate = 22050;
        var samples = new List<short>();
        foreach (var (freq, ms) in new[] { (880.0, 90), (1318.5, 160) })
        {
            var n = rate * ms / 1000;
            for (var i = 0; i < n; i++)
            {
                var env = Math.Exp(-4.0 * i / n);
                samples.Add((short)(Math.Sin(2 * Math.PI * freq * i / rate) * env * 9000));
            }
        }
        using var ms2 = new MemoryStream();
        using var w = new BinaryWriter(ms2);
        w.Write("RIFF"u8.ToArray()); w.Write(36 + samples.Count * 2); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2);
        w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(samples.Count * 2);
        foreach (var s in samples) w.Write(s);
        return ms2.ToArray();
    }
}

public sealed class BoolToVis : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value switch { bool x => x, int i => i != 0, string s => !string.IsNullOrEmpty(s), null => false, _ => true };
        return b ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Bubble max width = fraction of the available width: clamp((w - Offset) * Fraction, Min, Max).</summary>
public sealed class FractionConverter : IValueConverter
{
    public double Fraction { get; set; } = 0.65;
    public double Max { get; set; } = 680;
    public double Min { get; set; } = 260;
    public double Offset { get; set; }
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double w && w > 0 ? Math.Min(Max, Math.Max(Min, (w - Offset) * Fraction)) : Max;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Badge colours by file type, shared by the chat file card and the document window.</summary>
public static class FileColors
{
    private static readonly Dictionary<string, Brush> Cache = [];

    public static string Hex(string? fileName) => Path.GetExtension(fileName ?? "").ToLowerInvariant() switch
    {
        ".pdf" => "#E2574C",
        ".doc" or ".docx" or ".docm" or ".dotx" or ".rtf" or ".odt" => "#2B579A",
        ".xls" or ".xlsx" or ".xlsm" or ".xltx" or ".csv" or ".tsv" or ".ods" => "#217346",
        ".ppt" or ".pptx" or ".pptm" or ".odp" => "#D24726",
        ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".cab" => "#E8A317",
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp" or ".ico" or ".jfif" or ".heic" => "#7F66FF",
        ".txt" or ".log" or ".md" or ".json" or ".xml" or ".ini" or ".cfg" or ".yaml" or ".yml" or ".sql" => "#00897B",
        ".mp3" or ".wav" or ".m4a" or ".mp4" or ".mov" or ".avi" or ".mkv" => "#C2185B",
        _ => "#8696A0",
    };

    public static Brush For(string? fileName)
    {
        var hex = Hex(fileName);
        lock (Cache)
        {
            if (Cache.TryGetValue(hex, out var b)) return b;
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return Cache[hex] = brush;
        }
    }
}
