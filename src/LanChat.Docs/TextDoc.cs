using System.Text;

namespace LanChat.Docs;

/// <summary>A plain-text file, saved back with its original encoding (BOM or not) and line endings.</summary>
public sealed class TextDoc
{
    public const long MaxBytes = 20L * 1024 * 1024;

    public string Text { get; set; } = "";
    public Encoding Encoding { get; private init; } = new UTF8Encoding(false);
    public string NewLine { get; private init; } = Environment.NewLine;

    public static TextDoc Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.LongLength > MaxBytes) throw new DocException("This file is too large to edit here.");
        Encoding enc;
        int skip = 0;
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) { enc = new UTF8Encoding(true); skip = 3; }
        else if (bytes is [0xFF, 0xFE, ..]) { enc = new UnicodeEncoding(false, true); skip = 2; }
        else if (bytes is [0xFE, 0xFF, ..]) { enc = new UnicodeEncoding(true, true); skip = 2; }
        else
        {
            try { new UTF8Encoding(false, true).GetString(bytes); enc = new UTF8Encoding(false); }
            catch (DecoderFallbackException) { enc = Encoding.Latin1; }
        }
        var text = enc.GetString(bytes, skip, bytes.Length - skip);
        var crlf = text.Contains("\r\n");
        var lf = !crlf && text.Contains('\n');
        return new TextDoc
        {
            Encoding = enc,
            NewLine = crlf ? "\r\n" : lf ? "\n" : Environment.NewLine,
            Text = text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine),
        };
    }

    public void Save(string path)
    {
        var body = Text.Replace("\r\n", "\n").Replace("\n", NewLine);
        using var fs = File.Create(path);
        var pre = Encoding.GetPreamble();
        fs.Write(pre);
        fs.Write(Encoding.GetBytes(body));
    }
}

public sealed class DocException(string message, Exception? inner = null) : Exception(message, inner);
