using ClosedXML.Excel;

namespace LanChat.Docs;

/// <summary>
/// A block copied from a workbook with its values, formulas and formats (see <see cref="SheetDoc.CopyClip"/>).
/// Dispose it when a newer copy replaces it.
/// </summary>
public sealed class SheetClip : IDisposable
{
    internal SheetClip(XLWorkbook workbook, CellRange range, string text, bool cut)
    {
        Workbook = workbook;
        Range = range;
        Text = text;
        Cut = cut;
    }

    internal XLWorkbook Workbook { get; }

    /// <summary>Where the block was copied from (its size is what a paste fills).</summary>
    public CellRange Range { get; }

    /// <summary>The text put on the system clipboard: a paste uses the block only while the clipboard still holds it.</summary>
    public string Text { get; }

    /// <summary>Cut, not copied: pasting moves the block once, and its formulas keep pointing where they did.</summary>
    public bool Cut { get; }

    public void Dispose() => Workbook.Dispose();
}
