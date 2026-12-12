namespace LanChat.Docs;

public enum HAlign { General, Left, Center, Right }
public enum VAlign { Bottom, Center, Top }

/// <summary>Which edges of a cell have a border line.</summary>
[Flags]
public enum Edges { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8, All = 15 }

/// <summary>Border buttons: all cell edges, the outline of the selection, or one side of it.</summary>
public enum BorderPreset { None, All, Outside, Thick, Top, Bottom, Left, Right }

public enum NumberKind { General, Number, Currency, Percent, Date, Text }

public enum ClearKind { Contents, Formats, All }

/// <summary>How one cell looks (what the grid and the print-out draw). Colours are "RRGGBB"; null = automatic / none.</summary>
public sealed record CellFormat(
    bool Bold = false, bool Italic = false, bool Underline = false, bool Strike = false,
    string? Font = null, double Size = 0, string? Color = null, string? Fill = null,
    HAlign HAlign = HAlign.General, VAlign VAlign = VAlign.Bottom, bool Wrap = false,
    Edges Borders = Edges.None, bool ThickBorders = false, bool IsNumber = false)
{
    public static readonly CellFormat Default = new();

    /// <summary>Text alignment the grid uses (General = numbers right, text left, as in Excel).</summary>
    public HAlign EffectiveAlign => HAlign != HAlign.General ? HAlign : IsNumber ? HAlign.Right : HAlign.Left;
}

/// <summary>A formatting change; null properties are left as they are. Colour "" = automatic / no fill.</summary>
public sealed record FormatChange
{
    public bool? Bold { get; init; }
    public bool? Italic { get; init; }
    public bool? Underline { get; init; }
    public bool? Strike { get; init; }
    public string? Font { get; init; }
    public double? Size { get; init; }
    public string? Color { get; init; }
    public string? Fill { get; init; }
    public HAlign? HAlign { get; init; }
    public VAlign? VAlign { get; init; }
    public bool? Wrap { get; init; }
    public BorderPreset? Border { get; init; }
    public NumberKind? Number { get; init; }
    /// <summary>+1 / -1: one decimal place more or less.</summary>
    public int? Decimals { get; init; }
}

/// <summary>A rectangle of cells, 0-based and inclusive.</summary>
public readonly record struct CellRange(int Row1, int Col1, int Row2, int Col2)
{
    public static CellRange Cell(int row, int col) => new(row, col, row, col);

    public CellRange Normalized => new(Math.Min(Row1, Row2), Math.Min(Col1, Col2), Math.Max(Row1, Row2), Math.Max(Col1, Col2));
    public int Rows => Row2 - Row1 + 1;
    public int Cols => Col2 - Col1 + 1;
    public bool IsSingle => Row1 == Row2 && Col1 == Col2;
    public bool Contains(int r, int c) => r >= Row1 && r <= Row2 && c >= Col1 && c <= Col2;
    public bool Intersects(CellRange o) => o.Row1 <= Row2 && o.Row2 >= Row1 && o.Col1 <= Col2 && o.Col2 >= Col1;

    /// <summary>"B2" or "B2:D9".</summary>
    public string Address => IsSingle
        ? SheetDoc.ColumnName(Col1) + (Row1 + 1)
        : $"{SheetDoc.ColumnName(Col1)}{Row1 + 1}:{SheetDoc.ColumnName(Col2)}{Row2 + 1}";

    public override string ToString() => Address;
}
