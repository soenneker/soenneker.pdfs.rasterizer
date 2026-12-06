using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class XfaTextLayout
{
    private readonly PdfDocument _document;
    private readonly Dictionary<string, object> _resources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Dictionary<string, object> Descriptor, PdfWidgetEncoding Encoding)> _fonts = [];
    private int _characters, _lines;

    internal XfaTextLayout(PdfDocument document)
    {
        _document = document;
        if (document.AcroForm == null || !document.Dictionary(document.AcroForm).TryGetValue("/DR", out var dr) ||
            !document.Dictionary(dr).TryGetValue("/Font", out var fonts)) return;
        foreach (var (key, value) in document.Dictionary(fonts))
        {
            document.Budget.Value();
            _resources.TryAdd(FontKey(key), value);
            if (document.Dictionary(value).GetValueOrDefault("/BaseFont") is string face)
                _resources.TryAdd(FontKey(face), value);
        }
    }

    private static string FontKey(string name)
    {
        name = name.TrimStart('/');
        if (name.Length > 7 && name[6] == '+') name = name[7..];
        return name.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
    }

    internal XfaBlock Build(XElement node, XElement? data, float width)
    {
        var result = new XfaBlock();
        var margin = XfaLayout.Child(node, "margin");
        float left = Inset(margin, "leftInset"), top = Inset(margin, "topInset");
        float right = Inset(margin, "rightInset"), bottom = Inset(margin, "bottomInset");
        float height = XfaLayout.Length(node, "h", 0);
        float available = width - left - right;
        float availableHeight = Math.Max(0, height - top - bottom);
        var caption = XfaLayout.Child(node, "caption");
        if (caption != null && (string?)caption.Attribute("presence") != "hidden")
        {
            float reserve = XfaLayout.Length(caption, "reserve", 0);
            string placement = (string?)caption.Attribute("placement") ?? "left";
            if (reserve <= 0 || placement is not ("left" or "top"))
                throw new NotSupportedException("XFA captions require an explicit left or top reserve.");
            var label = Lines(caption, DefaultValue(caption), placement == "left" ? reserve : available,
                placement == "left" ? availableHeight : reserve, true);
            if ((string?)caption.Attribute("presence") != "invisible") result.Place(label, left, top);
            if (placement == "left") { left += reserve; available -= reserve; }
            else { top += reserve; availableHeight = Math.Max(0, availableHeight - reserve); }
        }
        string text = DefaultValue(node);
        if (node.Name.LocalName == "field" && data != null)
        {
            if (data.HasElements) throw new NotSupportedException("Unsupported structured XFA field value.");
            text = data.Value;
        }
        var control = XfaLayout.Child(node, "ui")?.Elements().FirstOrDefault();
        if (control?.Name.LocalName == "choiceList") text = ChoiceLabel(node, control, text);
        bool wrap = node.Name.LocalName == "draw" || (string?)XfaLayout.Child(node, "ui")?
            .Element(node.Name.Namespace + "textEdit")?.Attribute("multiLine") == "1";
        var body = control?.Name.LocalName == "checkButton" ? CheckBox(node, control, text, availableHeight)
            : Lines(node, text, available, availableHeight, wrap);
        result.Place(body, left, top);
        result.Height = Math.Max(height > 0 ? height : result.Height + bottom, XfaLayout.Length(node, "minH", 0));
        return result;
    }

    private string ChoiceLabel(XElement field, XElement control, string value)
    {
        if ((string?)control.Attribute("open") is "always" or "multiSelect")
            throw new NotSupportedException("XFA scrolling or multi-select list appearance.");
        var lists = field.Elements(field.Name.Namespace + "items");
        var labels = lists.FirstOrDefault(e => (string?)e.Attribute("save") != "1");
        var values = lists.FirstOrDefault(e => (string?)e.Attribute("save") == "1");
        if (labels == null || values == null || value.Length == 0) return value;
        using var captions = labels.Elements().GetEnumerator();
        foreach (var item in values.Elements())
        {
            _document.Budget.Value();
            if (!captions.MoveNext()) throw new InvalidDataException("XFA choice labels and values differ in count.");
            if (item.Value == value) return captions.Current.Value;
        }
        return value;
    }

    private static XfaBlock CheckBox(XElement field, XElement control, string value, float height)
    {
        if ((string?)control.Attribute("shape") is not (null or "square") || XfaLayout.Child(control, "border") != null)
            throw new NotSupportedException("Unsupported XFA check button outline.");
        float size = XfaLayout.Length(control, "size", 10);
        if (size <= 0) throw new InvalidDataException("Invalid XFA check button size.");
        var items = XfaLayout.Child(field, "items")?.Elements().Take(3).Select(e => e.Value).ToArray() ?? [];
        string on = items.Length > 0 ? items[0] : "1", off = items.Length > 1 ? items[1] : "0";
        float top = Math.Max(0, (height - size) / 2);
        var block = new XfaBlock { Height = Math.Max(height, size) };
        block.Marks.Add(new XfaRectangle(0, top, size, size, null, 0, .5f));
        if (value == off || value.Length == 0) return block;
        if (items.Length > 2 && value == items[2])
        {
            block.Marks.Add(new XfaRectangle(size * .2f, top + size * .4f, size * .6f, size * .2f, 0, 0, 0));
            return block;
        }
        if (value != on) throw new NotSupportedException("Unrecognized XFA check button value.");
        float line = Math.Max(.5f, size * .09f);
        switch ((string?)control.Attribute("mark") ?? "default")
        {
            case "check":
                block.Marks.Add(new XfaSegment(size * .15f, top + size * .5f, size * .22f, size * .25f, 0, line));
                block.Marks.Add(new XfaSegment(size * .37f, top + size * .75f, size * .48f, -size * .55f, 0, line));
                break;
            case "default":
            case "cross":
                block.Marks.Add(new XfaSegment(size * .2f, top + size * .2f, size * .6f, size * .6f, 0, line));
                block.Marks.Add(new XfaSegment(size * .2f, top + size * .8f, size * .6f, -size * .6f, 0, line));
                break;
            default: throw new NotSupportedException("Unsupported XFA check button mark.");
        }
        return block;
    }

    private static float Inset(XElement? margin, string name) => margin == null ? 0 : XfaLayout.Length(margin, name, 0);

    private static string DefaultValue(XElement node) => XfaLayout.Child(node, "value")?.Elements().FirstOrDefault()?.Value ?? "";

    private XfaBlock Lines(XElement node, string text, float width, float height, bool wrap)
    {
        if (width <= 0) throw new NotSupportedException("XFA text requires a positive layout width.");
        _characters = checked(_characters + text.Length);
        if (_characters > Math.Min(4 * 1024 * 1024, _document.Limits.MaxDecodedBytes))
            throw new InvalidDataException("XFA text layout limit exceeded.");
        var font = XfaLayout.Child(node, "font");
        float size = font == null ? 10 : XfaLayout.Length(font, "size", 10);
        if (!(size > 0)) throw new InvalidDataException("Invalid XFA font size.");
        var para = XfaLayout.Child(node, "para");
        float leading = para == null ? size * 1.2f : XfaLayout.Length(para, "lineHeight", size * 1.2f);
        if (leading <= 0) leading = size * 1.2f;
        string family = Face(font);
        if (!_fonts.TryGetValue(family, out var face))
        {
            var descriptor = _resources.TryGetValue(FontKey(family), out var entry) ? _document.Dictionary(entry)
                : new Dictionary<string, object> { ["/Subtype"] = "/Type1", ["/BaseFont"] = family, ["/Encoding"] = "/WinAnsiEncoding" };
            var fontFace = new PdfFont(_document, descriptor, _document.ReadLayoutStream);
            if (fontFace.Vertical) throw new NotSupportedException("Vertical XFA text layout.");
            face = (descriptor, new PdfWidgetEncoding(_document, descriptor, fontFace, _document.ReadLayoutStream));
            _fonts.Add(family, face);
        }
        int color = Color(font);
        var encoding = face.Encoding;
        var block = new XfaBlock();
        var line = new StringBuilder();
        float advance = 0;
        int lastSpace = -1;
        float beforeSpace = 0;
        void Emit(int length, float measured)
        {
            _document.Budget.Value();
            if (++_lines > 100_000) throw new InvalidDataException("XFA text line limit exceeded.");
            float x = ((string?)para?.Attribute("hAlign") ?? "left") switch
            {
                "left" => 0, "right" => width - measured, "center" => (width - measured) / 2,
                _ => throw new NotSupportedException("Unsupported XFA horizontal alignment.")
            };
            block.Marks.Add(new XfaTextRun(x, block.Height + size * .9f, size, color, face.Descriptor, encoding.Bytes(line.ToString(0, length)), -x, -block.Height - size * .9f, width, height));
            block.Height += leading;
        }

        foreach (char ch in encoding.Encode(text.ReplaceLineEndings("\n"), true))
        {
            _document.Budget.Value();
            if (ch == '\n')
            {
                Emit(line.Length, advance);
                line.Clear(); advance = 0; lastSpace = -1;
                continue;
            }
            float delta = encoding.Width(ch) * size / 1000;
            if (wrap && line.Length > 0 && advance + delta > width)
            {
                if (lastSpace >= 0)
                {
                    Emit(lastSpace, beforeSpace);
                    line.Remove(0, lastSpace + 1);
                    advance -= beforeSpace + encoding.Width(' ') * size / 1000;
                }
                else { Emit(line.Length, advance); line.Clear(); advance = 0; }
                lastSpace = -1;
            }
            if (ch == ' ') { lastSpace = line.Length; beforeSpace = advance; }
            line.Append(ch);
            advance += delta;
        }
        Emit(line.Length, advance);
        float offset = ((string?)para?.Attribute("vAlign") ?? "top") switch
        {
            "top" => 0, "middle" => Math.Max(0, (height - block.Height) / 2), "bottom" => Math.Max(0, height - block.Height),
            _ => throw new NotSupportedException("Unsupported XFA vertical alignment.")
        };
        if (offset > 0)
        {
            for (int i = 0; i < block.Marks.Count; i++)
            {
                var run = (XfaTextRun)block.Marks[i];
                block.Marks[i] = run with { Y = run.Y + offset, ClipY = run.ClipY - offset };
            }
        }
        return block;
    }

    internal static int Color(XElement? parent)
    {
        if (parent?.DescendantsAndSelf(parent.Name.Namespace + "color").FirstOrDefault()?.Attribute("value") is not { } rgb)
            return 0;
        var parts = rgb.Value.Split(',');
        if (parts.Length != 3) throw new InvalidDataException("Invalid XFA color.");
        int color = 0;
        foreach (string part in parts) color = color * 256 + byte.Parse(part, CultureInfo.InvariantCulture);
        return color;
    }

    private string Face(XElement? font)
    {
        string requested = (string?)font?.Attribute("typeface") ?? "Courier";
        bool bold = (string?)font?.Attribute("weight") == "bold", italic = (string?)font?.Attribute("posture") == "italic";
        string resource = requested + (bold ? "Bold" : "") + (italic ? "Italic" : "");
        if (_resources.ContainsKey(FontKey(resource))) return "/" + resource;
        string family = requested switch
        {
            "Helvetica" or "Arial" => "/Helvetica", "Times" or "Times New Roman" => "/Times",
            "Courier" or "Courier New" => "/Courier", _ => throw new NotSupportedException($"Unsupported XFA typeface '{requested}'.")
        };
        string slant = family == "/Times" ? "Italic" : "Oblique";
        return family + ((bold, italic) switch
        {
            (true, true) => "-Bold" + slant, (true, false) => "-Bold", (false, true) => "-" + slant,
            _ => family == "/Times" ? "-Roman" : ""
        });
    }
}
