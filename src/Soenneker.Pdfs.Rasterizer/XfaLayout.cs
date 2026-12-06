using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class XfaLayout
{
    private readonly PdfDocument _document;
    private readonly XfaBinding _binding;
    private readonly XfaTextLayout _text;
    private readonly List<XfaPage> _pages = [];
    private readonly float _width, _height, _left, _top, _bodyWidth, _bodyHeight;
    private readonly XfaBlock _master;
    private readonly int _masterMaximum;
    private int _instances;
    private long _retainedChars;
    private float _cursor;
    private bool _pendingBreak;

    internal static XfaPage[] Build(PdfDocument document, XfaPackets packets)
    {
        if (packets.HasSavedOverrides) throw new NotSupportedException("Unsupported XFA saved form overrides.");
        var template = packets.Template ?? throw new NotSupportedException("Missing XFA dynamic layout template.");
        Validate(template, document.Budget);
        var root = One(template, "subform");
        var records = packets.Data?.Elements().Take(2).ToArray();
        if (records?.Length > 1) throw new NotSupportedException("Multiple XFA data records.");
        var record = records?.FirstOrDefault();
        var layout = new XfaLayout(document, root, record);
        layout.NewPage();
        layout.Flow(root, record, layout._bodyWidth);
        return layout._pages.ToArray();
    }

    private XfaLayout(PdfDocument document, XElement root, XElement? record)
    {
        _document = document;
        _binding = new XfaBinding(record, document.Budget);
        _text = new XfaTextLayout(document);
        var master = One(One(root, "pageSet"), "pageArea");
        _masterMaximum = (int?)Child(master, "occur")?.Attribute("max") ?? -1;
        var medium = Child(master, "medium");
        float shortEdge = medium == null ? 612 : Length(medium, "short", 612);
        float longEdge = medium == null ? 792 : Length(medium, "long", 792);
        bool landscape = (string?)medium?.Attribute("orientation") == "landscape";
        (_width, _height) = landscape ? (longEdge, shortEdge) : (shortEdge, longEdge);
        var area = One(master, "contentArea");
        _left = Length(area, "x", 0);
        _top = Length(area, "y", 0);
        _bodyWidth = Length(area, "w", _width - _left);
        _bodyHeight = Length(area, "h", _height - _top);
        if (Math.Min(Math.Min(_width, _height), Math.Min(_bodyWidth, _bodyHeight)) <= 0)
            throw new InvalidDataException("Invalid XFA page dimensions.");
        _master = new XfaBlock();
        foreach (var (item, data) in Items(master, record))
            _master.Place(Block(item, data, _width, null), Length(item, "x", 0), Length(item, "y", 0));
    }

    internal static XElement? Child(XElement parent, string name) => parent.Element(parent.Name.Namespace + name);

    private static XElement One(XElement parent, string name)
    {
        var items = parent.Elements(parent.Name.Namespace + name).Take(2).ToArray();
        if (items.Length != 1) throw new NotSupportedException($"XFA dynamic layout requires one {name} in {parent.Name.LocalName}.");
        return items[0];
    }

    internal static float Length(XElement e, string attr, float fallback) =>
        (string?)e.Attribute(attr) is { } value ? Measure(value) : fallback;

    private static float Measure(string raw)
    {
        string value = raw.Trim();
        int split = value.Length;
        while (split > 0 && char.IsAsciiLetter(value[split - 1])) split--;
        float unit = value[split..] switch
        {
            "" or "in" => 72, "pt" => 1, "mm" => 72f / 25.4f, "cm" => 72f / 2.54f,
            _ => throw new NotSupportedException($"Unsupported XFA measure '{raw}'.")
        };
        float result = float.Parse(value.AsSpan(0, split), NumberStyles.Float, CultureInfo.InvariantCulture) * unit;
        if (!float.IsFinite(result) || Math.Abs(result) > 1_000_000) throw new InvalidDataException("Invalid XFA measure.");
        return result;
    }

    private static void Validate(XElement template, PdfParseBudget budget)
    {
        if (template.Descendants().Any(e => e.Name.LocalName == "script" && !string.IsNullOrWhiteSpace(e.Value)))
            throw new NotSupportedException("XFA script execution is required.");
        foreach (var e in template.DescendantsAndSelf())
        {
            budget.Value();
            if (e.AncestorsAndSelf().Any(a => a.Name.Namespace == template.Name.Namespace && a.Name.LocalName is "desc" or "extras")) continue;
            if (e.Name.Namespace != template.Name.Namespace) throw new NotSupportedException($"Unsupported XFA element {e.Name}.");
            string attributes = e.Name.LocalName switch
            {
                "template" => "",
                "subform" => "layout x y w h columnWidths presence",
                "pageSet" => "relation",
                "pageArea" => "",
                "medium" => "short long orientation stock",
                "contentArea" => "x y w h",
                "draw" or "field" => "x y w h presence minH access",
                "border" or "rectangle" => "presence",
                "edge" => "thickness stroke presence",
                "breakBefore" or "breakAfter" => "targetType startNew",
                "script" => throw new NotSupportedException("XFA script execution is required."),
                "bind" => "match ref",
                "occur" => "min max initial",
                "font" => "typeface size weight posture",
                "para" => "hAlign vAlign lineHeight",
                "margin" => "leftInset rightInset topInset bottomInset",
                "color" => "value",
                "textEdit" => "multiLine",
                "checkButton" => "size shape mark",
                "choiceList" => "open textEntry commitOn",
                "items" => "save presence",
                "numericEdit" or "dateTimeEdit" or "defaultUi" or "boolean" => "",
                "caption" => "placement reserve presence",
                "ui" or "value" or "text" or "integer" or "decimal" or "float" or "date" or "time" or "dateTime" or "fill" or "solid" => "",
                _ => throw new NotSupportedException($"Unsupported XFA feature <{e.Name.LocalName}>.")
            };
            foreach (var attr in e.Attributes())
            {
                string key = attr.Name.LocalName;
                if (attr.Name.Namespace == XNamespace.Xml && key == "space") continue;
                if (attr.Name.Namespace != XNamespace.None || key is not ("name" or "id") &&
                    !attributes.Split(' ').Contains(key, StringComparer.Ordinal))
                    throw new NotSupportedException($"Unsupported XFA {e.Name.LocalName} attribute '{attr.Name}'.");
            }
        }
    }

    private IEnumerable<(XElement Element, XElement? Data)> Items(XElement parent, XElement? scope)
    {
        var consumed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in parent.Elements())
        {
            if (node.Name.LocalName is not ("subform" or "draw" or "field")) continue;
            string? presence = (string?)node.Attribute("presence");
            if (presence == "hidden") continue;
            if (presence is not (null or "visible" or "invisible")) throw new NotSupportedException($"Unsupported XFA presence '{presence}'.");
            foreach (var instance in _binding.Instances(node, scope, consumed))
            {
                _document.Budget.Value();
                if (++_instances > 100_000) throw new InvalidDataException("XFA instance limit exceeded.");
                yield return (node, instance);
            }
        }
    }

    private void NewPage()
    {
        if (_masterMaximum != -1 && _pages.Count >= _masterMaximum)
            throw new NotSupportedException("XFA page master occurrence limit reached.");
        if (_pages.Count >= _document.Limits.MaxPages) throw new InvalidDataException("XFA page count limit exceeded.");
        var page = new XfaPage(_width, _height);
        page.Marks.AddRange(_master.Marks);
        Account(_master);
        _pages.Add(page);
        _cursor = 0;
    }

    private void Account(XfaBlock block)
    {
        foreach (var line in block.Marks) _retainedChars += (line is XfaTextRun run ? run.Text.Length : 0) + 32;
        if (_retainedChars > Math.Min(_document.Limits.MaxDecodedBytes, 8 * 1024 * 1024))
            throw new InvalidDataException("XFA layout size limit exceeded.");
    }

    private void Flow(XElement node, XElement? data, float width, float[]? columns = null)
    {
        if ((_pendingBreak || PageBreak(node, "breakBefore")) && _cursor > 0) NewPage();
        _pendingBreak = false;
        string? layout = (string?)node.Attribute("layout");
        if (node.Name.LocalName == "subform" && layout is ("tb" or "table") && node.Attribute("h") == null &&
            (string?)node.Attribute("presence") != "invisible" && Child(node, "border") == null && Child(node, "margin") == null)
        {
            columns = Columns(node);
            foreach (var (item, instance) in Items(node, data))
                Flow(item, instance, Length(node, "w", width), columns);
            _pendingBreak |= PageBreak(node, "breakAfter");
            return;
        }
        var block = Block(node, data, width, columns);
        if (block.Height > _bodyHeight + .001f)
        {
            if (node.Name.LocalName is not ("field" or "draw") || node.Attribute("h") != null ||
                block.Marks.Count == 0 || block.Marks.Any(m => m is not XfaTextRun) || Child(node, "caption") != null)
                throw new NotSupportedException("XFA content requires splitting a fixed or composite item across pages.");
            PlaceParagraph(block);
            _pendingBreak = PageBreak(node, "breakAfter");
            return;
        }
        if (_cursor > 0 && _cursor + block.Height > _bodyHeight + .001f) NewPage();
        Account(block);
        foreach (var line in block.Marks)
            _pages[^1].Marks.Add(line with { X = _left + line.X, Y = _top + _cursor + line.Y });
        _cursor += block.Height;
        _pendingBreak = PageBreak(node, "breakAfter");
    }

    private void PlaceParagraph(XfaBlock block)
    {
        Account(block);
        float start = 0;
        for (int i = 0; i < block.Marks.Count; i++)
        {
            var line = (XfaTextRun)block.Marks[i];
            float end = i + 1 == block.Marks.Count ? block.Height : ((XfaTextRun)block.Marks[i + 1]).Y - .9f * line.Size;
            float lineHeight = end - start;
            if (lineHeight > _bodyHeight) throw new NotSupportedException("XFA text line exceeds the page height.");
            if (_cursor > 0 && _cursor + lineHeight > _bodyHeight + .001f) NewPage();
            _pages[^1].Marks.Add(line with { X = _left + line.X, Y = _top + _cursor + line.Y - start });
            _cursor += lineHeight;
            start = end;
        }
    }

    private static bool PageBreak(XElement node, string name)
    {
        var directive = Child(node, name);
        if (directive == null) return false;
        return (string?)directive.Attribute("targetType") switch
        {
            "pageArea" or "contentArea" => true,
            null or "auto" => (string?)directive.Attribute("startNew") == "1",
            _ => throw new NotSupportedException("Unsupported XFA break target.")
        };
    }

    private static void Decorate(XfaBlock block, XElement? border, float width)
    {
        if (border == null || (string?)border.Attribute("presence") is "hidden" or "invisible") return;
        var edges = border.Elements(border.Name.Namespace + "edge").Take(2).ToArray();
        if (edges.Length > 1) throw new NotSupportedException("XFA borders with different edges.");
        var edge = edges.FirstOrDefault();
        if ((string?)edge?.Attribute("stroke") is not (null or "solid"))
            throw new NotSupportedException("Unsupported XFA border stroke.");
        var fill = Child(border, "fill");
        float thickness = edge == null ? .5f : Length(edge, "thickness", .5f);
        if ((string?)edge?.Attribute("presence") is "invisible" or "hidden") thickness = 0;
        block.Marks.Insert(0, new XfaRectangle(0, 0, width, block.Height,
            fill == null ? null : XfaTextLayout.Color(fill), XfaTextLayout.Color(edge), thickness));
    }

    private static float[]? Columns(XElement node)
    {
        if (node.Attribute("columnWidths") is not { } attr) return null;
        var values = attr.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (values.Length > 256) throw new InvalidDataException("XFA table column limit exceeded.");
        return Array.ConvertAll(values, Measure);
    }

    private XfaBlock Block(XElement node, XElement? data, float width, float[]? columns)
    {
        width = Length(node, "w", width);
        XfaBlock result;
        var shape = Child(node, "value")?.Element(node.Name.Namespace + "rectangle");
        if (shape != null)
        {
            result = new XfaBlock { Height = Length(node, "h", 0) };
            Decorate(result, shape, width);
        }
        else if (node.Name.LocalName == "subform")
        {
            result = new XfaBlock();
            var margin = Child(node, "margin");
            float left = margin == null ? 0 : Length(margin, "leftInset", 0);
            float top = margin == null ? 0 : Length(margin, "topInset", 0);
            float right = margin == null ? 0 : Length(margin, "rightInset", 0);
            float bottom = margin == null ? 0 : Length(margin, "bottomInset", 0);
            result.Height = top;
            string mode = (string?)node.Attribute("layout") ?? "position";
            if (mode is not ("tb" or "table" or "row" or "position")) throw new NotSupportedException($"Unsupported XFA layout '{mode}'.");
            float nextX = 0;
            int column = 0;
            var childColumns = Columns(node);
            foreach (var (item, instance) in Items(node, data))
            {
                if (PageBreak(item, "breakBefore") || PageBreak(item, "breakAfter"))
                    throw new NotSupportedException("XFA page break inside a positioned or fixed-height item.");
                float cellWidth = mode == "row" && columns != null && column < columns.Length ? columns[column] : Length(item, "w", width - left - right);
                float x = left + (mode == "row" ? nextX : mode == "position" ? Length(item, "x", 0) : 0);
                float y = mode == "position" ? top + Length(item, "y", 0) : mode == "row" ? top : result.Height;
                result.Place(Block(item, instance, cellWidth, childColumns), x, y);
                nextX += cellWidth;
                column++;
            }
            result.Height = Math.Max(result.Height + bottom, Length(node, "h", 0));
        }
        else result = _text.Build(node, data, width);
        Decorate(result, Child(node, "ui")?.Elements().FirstOrDefault()?.Element(node.Name.Namespace + "border"), width);
        Decorate(result, Child(node, "border"), width);
        if ((string?)node.Attribute("presence") == "invisible") result.Marks.Clear();
        return result;
    }
}
