using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanChat.Docs;
using LanChat.Docs.Print;

namespace LanChat.App.Views;

/// <summary>Plain text (editable, find &amp; replace, print) and images (zoom, rotate, copy, print, save rotated).</summary>
public sealed partial class DocumentWindow
{
    private void ShowText()
    {
        var doc = TextDoc.Load(_source);
        var ext = Path.GetExtension(_source).ToLowerInvariant();
        var prose = ext is ".txt" or ".md" or ".log" or ".srt";
        var box = new TextBox
        {
            Text = doc.Text, AcceptsReturn = true, AcceptsTab = true, BorderThickness = new Thickness(0), Padding = new Thickness(16, 12, 16, 12),
            FontFamily = new FontFamily(prose ? "Segoe UI" : "Cascadia Mono, Consolas"), FontSize = prose ? 14.5 : 13,
            TextWrapping = prose ? TextWrapping.Wrap : TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, IsInactiveSelectionHighlightEnabled = true,
        };
        AutomationName(box, "Text");
        SpellCheck.SetIsEnabled(box, prose);
        box.TextChanged += (_, _) => MarkDirty();
        _body.Content = box;

        void Exec(RoutedCommand c) { box.Focus(); if (c.CanExecute(null, box)) c.Execute(null, box); }
        var cmp = (bool mc) => mc ? StringComparison.CurrentCulture : StringComparison.CurrentCultureIgnoreCase;
        bool Find(string term, bool matchCase, bool back)
        {
            var text = box.Text;
            var c = cmp(matchCase);
            int i;
            if (!back)
            {
                var from = box.SelectionStart + box.SelectionLength;
                i = text.IndexOf(term, Math.Min(from, text.Length), c);
                if (i < 0) i = text.IndexOf(term, c);
            }
            else
            {
                var from = box.SelectionStart - 1;
                i = from < 0 ? -1 : text.LastIndexOf(term, from, c);
                if (i < 0) i = text.LastIndexOf(term, c);
            }
            if (i < 0) return false;
            box.Select(i, term.Length);
            var line = box.GetLineIndexFromCharacterIndex(i);
            if (line >= 0) box.ScrollToLine(line);
            return true;
        }
        bool ReplaceOne(string term, string replacement, bool matchCase)
        {
            if (!string.Equals(box.SelectedText, term, cmp(matchCase))) return Find(term, matchCase, false) && ReplaceOne(term, replacement, matchCase);
            box.SelectedText = replacement;
            box.Select(box.SelectionStart + replacement.Length, 0);
            return true;
        }
        int ReplaceAll(string term, string replacement, bool matchCase)
        {
            var c = cmp(matchCase);
            var n = 0;
            for (var i = box.Text.IndexOf(term, c); i >= 0; i = box.Text.IndexOf(term, i + term.Length, c)) n++;
            if (n > 0) box.Text = box.Text.Replace(term, replacement, c);
            return n;
        }
        Searchable(Find, ReplaceOne, ReplaceAll);

        var home = AddTab("Home");
        var clip = AddGroup(home, "Clipboard");
        clip.Children.Add(Big("", "Paste", "Paste (Ctrl+V)", () => Exec(ApplicationCommands.Paste)));
        clip.Children.Add(Col(
            Small("", "Cut", "Cut (Ctrl+X)", () => Exec(ApplicationCommands.Cut)),
            Small("", "Copy", "Copy (Ctrl+C)", () => Exec(ApplicationCommands.Copy)),
            Small("", "Select all", "Select all (Ctrl+A)", () => Exec(ApplicationCommands.SelectAll))));
        var edit = AddGroup(home, "Editing");
        edit.Children.Add(Col(
            Small("", "Undo", "Undo (Ctrl+Z)", () => Exec(ApplicationCommands.Undo)),
            Small("", "Redo", "Redo (Ctrl+Y)", () => Exec(ApplicationCommands.Redo))));
        edit.Children.Add(Col(
            Small("", "Find", "Find (Ctrl+F)", () => ShowFind(false)),
            Small("", "Replace", "Replace (Ctrl+H)", () => ShowFind(true))));
        var view = AddGroup(home, "View");
        var wrap = Toggle("", "Word wrap", "Wrap long lines", on => box.TextWrapping = on ? TextWrapping.Wrap : TextWrapping.NoWrap);
        wrap.IsChecked = prose;
        var spell = Toggle("", "Spelling", "Underline spelling mistakes", on => SpellCheck.SetIsEnabled(box, on));
        spell.IsChecked = prose;
        view.Children.Add(Col(wrap, spell));
        var print = AddGroup(home, "Print");
        print.Children.Add(Big("", "Print", "Print (Ctrl+P)", ShowPrint));

        box.ContextMenu = new ContextMenu();
        box.ContextMenuOpening += (_, _) =>
        {
            var m = box.ContextMenu;
            m.Items.Clear();
            if (SpellCheck.GetIsEnabled(box) && box.GetSpellingError(box.CaretIndex) is { } error)
            {
                foreach (var s in error.Suggestions.Take(5))
                {
                    var word = s;
                    var mi = Mi(word, null, () => error.Correct(word));
                    mi.FontWeight = FontWeights.SemiBold;
                    m.Items.Add(mi);
                }
                m.Items.Add(Mi("Ignore all", "", error.IgnoreAll));
                m.Items.Add(new Separator());
            }
            m.Items.Add(Mi("Undo", "", () => Exec(ApplicationCommands.Undo), "Ctrl+Z", box.CanUndo));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("Cut", "", () => Exec(ApplicationCommands.Cut), "Ctrl+X", box.SelectionLength > 0));
            m.Items.Add(Mi("Copy", "", () => Exec(ApplicationCommands.Copy), "Ctrl+C", box.SelectionLength > 0));
            m.Items.Add(Mi("Paste", "", () => Exec(ApplicationCommands.Paste), "Ctrl+V", Clipboard.ContainsText()));
            m.Items.Add(Mi("Select all", "", () => Exec(ApplicationCommands.SelectAll), "Ctrl+A"));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("Find…", "", () => ShowFind(false), "Ctrl+F"));
            m.Items.Add(Mi("Replace…", "", () => ShowFind(true), "Ctrl+H"));
            m.Items.Add(Mi("Print…", "", ShowPrint, "Ctrl+P"));
        };

        Editable(path =>
        {
            doc.Text = box.Text;
            doc.Save(path);
            return Task.CompletedTask;
        });
        Printable(() => PrintJob.ForText(box.Text, _host.FileName));
        var scale = new ScaleTransform(1, 1);
        box.LayoutTransform = scale;
        Zoomable(z => { scale.ScaleX = z; scale.ScaleY = z; }, 1);
        Status(doc.Encoding.WebName.ToUpperInvariant() + (doc.Encoding.GetPreamble().Length > 0 ? " with BOM" : "") + " · " + (doc.NewLine == "\n" ? "LF" : "CRLF"));
        box.Focus();
    }

    private void ShowImage()
    {
        var bmp = new BitmapImage();
        using (var fs = File.OpenRead(_source))
        {
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            bmp.EndInit();
        }
        bmp.Freeze();
        var rotation = 0;
        var rotate = new RotateTransform(0);
        var img = new Image { Source = bmp, Stretch = Stretch.Fill, Width = bmp.Width, Height = bmp.Height, LayoutTransform = rotate };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        AutomationName(img, "Picture");
        var scroller = new ScrollViewer
        {
            Background = Brush("#1F2326"), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false,
            Content = new Grid { Children = { img }, Margin = new Thickness(12) },
        };
        _body.Content = scroller;

        BitmapSource Current() => rotation == 0 ? bmp : Frozen(new TransformedBitmap(bmp, new RotateTransform(rotation)));
        static BitmapSource Frozen(BitmapSource b) { b.Freeze(); return b; }
        double Fit()
        {
            var turned = rotation is 90 or 270;
            double w = turned ? bmp.Height : bmp.Width, h = turned ? bmp.Width : bmp.Height;
            var vw = scroller.ViewportWidth > 0 ? scroller.ViewportWidth : ActualWidth - 60;
            var vh = scroller.ViewportHeight > 0 ? scroller.ViewportHeight : ActualHeight - 260;
            return Math.Clamp(Math.Min((vw - 30) / w, (vh - 30) / h), 0.05, 4);
        }
        void Rotate(int by)
        {
            rotation = ((rotation + by) % 360 + 360) % 360;
            rotate.Angle = rotation;
            if (_zoom > Fit() + 0.001) Zoom(Math.Min(1, Fit()));   // turned, it no longer fits: fit it again
            if (rotation != 0) MarkDirty();
            else if (_savedPath is null) { _dirty = false; _save.IsEnabled = false; Title = _host.FileName + " — LanChat"; UpdateSendButtons(); }
            Status(rotation == 0 ? $"{bmp.PixelWidth} × {bmp.PixelHeight} pixels" : $"Rotated {rotation}° — Save keeps a rotated copy you can send back");
        }
        void CopyImage()
        {
            try { Clipboard.SetImage(Current()); Status("Picture copied"); }
            catch (Exception ex) { Status("Could not copy: " + ex.Message); }
        }

        var home = AddTab("Home");
        var rot = AddGroup(home, "Rotate");
        rot.Children.Add(Big("", "Rotate left", "Rotate 90° to the left (Ctrl+L)", () => Rotate(-90)));
        rot.Children.Add(Big("", "Rotate right", "Rotate 90° to the right (Ctrl+R)", () => Rotate(90)));
        var zoom = AddGroup(home, "Zoom");
        zoom.Children.Add(Big("", "Fit", "Fit the picture to the window", () => Zoom(Fit())));
        zoom.Children.Add(Col(
            Small("", "100%", "Actual size", () => Zoom(1)),
            Small("", "Zoom in", "Zoom in (Ctrl +)", () => Zoom(_zoom * 1.2)),
            Small("", "Zoom out", "Zoom out (Ctrl −)", () => Zoom(_zoom / 1.2))));
        var tools = AddGroup(home, "Picture");
        tools.Children.Add(Big("", "Copy", "Copy the picture (Ctrl+C)", CopyImage));
        tools.Children.Add(Big("", "Print", "Print (Ctrl+P)", ShowPrint));

        scroller.ContextMenu = new ContextMenu();
        scroller.ContextMenuOpening += (_, _) =>
        {
            var m = scroller.ContextMenu;
            m.Items.Clear();
            m.Items.Add(Mi("Copy picture", "", CopyImage, "Ctrl+C"));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("Rotate left", "", () => Rotate(-90), "Ctrl+L"));
            m.Items.Add(Mi("Rotate right", "", () => Rotate(90), "Ctrl+R"));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("Fit to window", "", () => Zoom(Fit())));
            m.Items.Add(Mi("Actual size", "", () => Zoom(1)));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("Print…", "", ShowPrint, "Ctrl+P"));
            m.Items.Add(Mi(rotation == 0 ? "Save to Downloads" : "Save rotated copy", "", async () =>
            {
                if (rotation != 0) await SaveAsync();
                else if (_host.SaveOriginal() is { } p) Status("Saved to " + Pretty(p), p);
            }));
        };
        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key == Key.C) { CopyImage(); e.Handled = true; }
            else if (e.Key == Key.L) { Rotate(-90); e.Handled = true; }
            else if (e.Key == Key.R) { Rotate(90); e.Handled = true; }
        };

        // Rotating makes an edited copy (re-encoded in the same format where Windows can write it).
        Editable(path =>
        {
            BitmapEncoder enc = Path.GetExtension(_source).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 92 },
                ".bmp" => new BmpBitmapEncoder(),
                ".gif" => new GifBitmapEncoder(),
                ".tif" or ".tiff" => new TiffBitmapEncoder(),
                _ => new PngBitmapEncoder(),
            };
            enc.Frames.Add(BitmapFrame.Create(Current()));
            using var fs = File.Create(path);
            enc.Save(fs);
            return Task.CompletedTask;
        });
        Printable(() => PrintJob.ForImage(bmp, _host.FileName, rotation));
        Zoomable(z => { img.Width = bmp.Width * z; img.Height = bmp.Height * z; }, Math.Min(1, Fit()));
        Status($"{bmp.PixelWidth} × {bmp.PixelHeight} pixels");
    }
}
