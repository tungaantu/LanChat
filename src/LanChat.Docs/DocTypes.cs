namespace LanChat.Docs;

public enum DocKind { None, Pdf, Word, Sheet, Csv, Text, Image }

/// <summary>Which built-in viewer/editor handles a file (by extension; contents are validated when loading).</summary>
public static class DocTypes
{
    private static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".md", ".json", ".xml", ".ini", ".cfg", ".conf", ".config", ".yaml", ".yml", ".csv_", ".sql",
        ".cs", ".js", ".ts", ".py", ".java", ".c", ".cpp", ".h", ".hpp", ".ps1", ".psm1", ".bat", ".cmd", ".sh",
        ".html", ".htm", ".css", ".reg", ".srt", ".vb", ".php", ".rb", ".go", ".rs", ".kt", ".toml", ".env_",
    };

    public static DocKind Detect(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => DocKind.Pdf,
        ".docx" or ".docm" or ".dotx" => DocKind.Word,
        ".xlsx" or ".xlsm" or ".xltx" => DocKind.Sheet,
        ".csv" or ".tsv" => DocKind.Csv,
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico" or ".webp" or ".jfif" => DocKind.Image,
        var e when TextExt.Contains(e) => DocKind.Text,
        _ => DocKind.None,
    };

    /// <summary>Kinds the user can change and save from inside the app.</summary>
    public static bool Editable(DocKind k) => k is DocKind.Word or DocKind.Sheet or DocKind.Csv or DocKind.Text;

    /// <summary>Friendly name of the Windows app normally used for this kind ("Word", "Excel", …).</summary>
    public static string AppName(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".docx" or ".docm" or ".dotx" or ".doc" or ".rtf" => "Word",
        ".xlsx" or ".xlsm" or ".xltx" or ".xls" or ".csv" or ".tsv" => "Excel",
        ".pptx" or ".ppt" => "PowerPoint",
        _ => "default app",
    };
}
