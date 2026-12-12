using System.IO;
using System.Text.Json;
using System.Windows;

namespace LanChat.App.Helpers;

/// <summary>Window placement and display preferences, kept per profile in ui.json.</summary>
public sealed class UiState
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public bool Maximized { get; set; }
    /// <summary>null = automatic (fit the screen).</summary>
    public double? Zoom { get; set; }
    public double? ListWidth { get; set; }
    /// <summary>Colour theme key (see <see cref="ThemeManager"/>); null = Classic Green.</summary>
    public string? Theme { get; set; }

    private string _path = "";

    public static UiState Load(string dataDir)
    {
        var path = Path.Combine(dataDir, "ui.json");
        UiState? s = null;
        try { if (File.Exists(path)) s = JsonSerializer.Deserialize<UiState>(File.ReadAllText(path)); }
        catch { /* corrupt → defaults */ }
        s ??= new UiState();
        s._path = path;
        return s;
    }

    public void Save()
    {
        try { File.WriteAllText(_path, JsonSerializer.Serialize(this)); }
        catch { /* best effort */ }
    }

    public double EffectiveZoom => Zoom is { } z ? Math.Clamp(z, 0.7, 1.5) : Display.AutoZoom();
}

public static class Display
{
    /// <summary>
    /// The layout was designed for a ~1280×800 (DIP) desktop. Small or highly scaled laptop screens
    /// (e.g. 1920×1080 at 150% = 1280×672 usable) get a slightly smaller UI so everything fits.
    /// </summary>
    public static double AutoZoom()
    {
        var wa = SystemParameters.WorkArea;
        var byHeight = wa.Height switch { < 600 => 0.8, < 660 => 0.85, < 740 => 0.9, < 800 => 0.95, _ => 1.0 };
        var byWidth = wa.Width switch { < 1100 => 0.85, < 1250 => 0.9, _ => 1.0 };
        return Math.Min(byHeight, byWidth);
    }

    public static readonly double[] ZoomSteps = [0.75, 0.8, 0.85, 0.9, 0.95, 1.0, 1.1, 1.25, 1.4];
}
