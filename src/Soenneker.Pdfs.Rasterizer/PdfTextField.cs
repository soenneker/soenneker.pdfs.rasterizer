using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfTextField
{
    private readonly PdfDocument _document;
    private readonly Dictionary<string, object> _form, _fields;
    private readonly int _flags;
    internal bool Multiline => (_flags & (1 << 12)) != 0;
    private readonly bool _choice;
    internal bool Button { get; }
    internal bool Push => Button && (_flags & (1<<16)) != 0;
    internal bool Radio => Button && !Push && (_flags & (1<<15)) != 0;
    internal bool Checked(Dictionary<string,object> widget)
    {
        if (widget.TryGetValue("/AS",out var state)) return _document.Resolve(state) is string name && name != "/Off";
        return !Radio && _fields.TryGetValue("/V",out var value) && _document.Resolve(value) is string v && v != "/Off";
    }
    internal string Label(object entry) => Decode(Bytes(entry));
    internal bool IsList => _choice && (_flags & (1 << 17)) == 0;
    private readonly string? _richText;
    internal List<(int Start,PdfRichStyle Style)> Runs { get; } = [];
    internal bool Styled => (_flags & (1<<13))==0 && Runs.Any(run=>run.Style!=default);
    internal int Cells { get; }
    internal int Alignment { get; }
    internal Dictionary<string, object> Resources => _form.TryGetValue("/DR", out var resources) ? _document.Dictionary(resources) : new();

    internal PdfTextField(PdfDocument document, Dictionary<string, object> widget, Func<object,byte[]> readStream)
    {
        _document = document;
        _form = document.AcroForm == null ? new() : document.Dictionary(document.AcroForm);
        _fields = new(widget);
        var node = widget;
        for (int depth = 0; node.TryGetValue("/Parent", out var parent); depth++)
        {
            if (depth >= 32) throw new InvalidDataException("Excessive widget field inheritance.");
            node = document.Dictionary(parent);
            foreach (var key in InheritableKeys)
                if (node.TryGetValue(key, out var value)) _fields.TryAdd(key, value);
        }
        object type = document.Resolve(_fields["/FT"]);
        _flags = _fields.TryGetValue("/Ff", out var ff) ? checked((int)document.Number(ff)) : 0;
        _choice = Equals(type, "/Ch");
        Button = Equals(type,"/Btn");
        if (type is not ("/Tx" or "/Ch" or "/Btn"))
            throw new NotSupportedException("Unsupported widget field type.");
        if (!Button && !_choice && (_flags & (1 << 25)) != 0 && _fields.TryGetValue("/RV",out var rich))
        {

            string markup=document.Resolve(rich) is Memory<byte>?Label(rich):new UTF8Encoding(false,true).GetString(readStream(rich));
            _richText=ReadRichText(markup);
        }
        if (!Button && !_choice && (_flags & (1 << 24)) != 0)
        {
            Cells = checked((int)document.Number(_fields["/MaxLen"]));
            if (Cells < 1 || Multiline || (_flags & ((1 << 13) | (1 << 20))) != 0)
                throw new InvalidDataException("Invalid comb text field.");
        }
        if ((_fields.GetValueOrDefault("/Q") ?? _form.GetValueOrDefault("/Q")) is {} q)
            Alignment = checked((int)document.Number(q));
    }

    private static readonly string[] InheritableKeys = ["/FT", "/V", "/RV", "/DS", "/Ff", "/DA", "/Q", "/Opt", "/MaxLen", "/TI", "/I"];

    private string ReadRichText(string markup)
    {
        using var reader=XmlReader.Create(new StringReader(markup),new XmlReaderSettings
        {
            DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=1_048_576
        });
        var output=new StringBuilder();
        var styles=new Stack<PdfRichStyle>();
        var style=default(PdfRichStyle).Apply(_fields.TryGetValue("/DS",out var css)?Label(css):null);
        void Mark()
        {
            if (Runs.Count>0 && Runs[^1].Style==style) return;
            if (Runs.Count>0 && Runs[^1].Start==output.Length) Runs.RemoveAt(Runs.Count-1);
            Runs.Add((output.Length,style));
        }
        bool paragraph=false,pendingSpace=false;
        try
        {
            while (reader.Read())
            {
                _document.Budget.Value();
                if (reader.Depth>32) throw new InvalidDataException("Excessive rich text nesting.");
                if (reader.NodeType==XmlNodeType.Element)
                {
                    if (reader.LocalName is not ("body" or "p" or "span" or "br" or "b" or "i" or "strong" or "em" or "sub" or "sup" or "u") ||
                        reader.NamespaceURI is not ("" or "http://www.w3.org/1999/xhtml") ||
                        reader.GetAttribute("dir") is not (null or "ltr"))
                        throw new NotSupportedException("Styled rich text field.");
                    var parent=style;
                    style=reader.LocalName switch
                    {
                        "b" or "strong"=>style with {Bold=true},"i" or "em"=>style with {Italic=true},
                        "sub"=>style with {Baseline=-1},"sup"=>style with {Baseline=1},"u"=>style with {Underline=true},_=>style
                    };
                    if (reader.GetAttribute("align") is {} alignment) style=style.Apply("text-align:"+alignment);
                    style=style.Apply(reader.GetAttribute("style"));
                    if (!reader.IsEmptyElement) styles.Push(parent);
                    Mark();
                    if (reader.LocalName=="br" || reader.LocalName=="p" && paragraph)
                    {
                        output.Append(Multiline?'\n':' ');
                        pendingSpace=false;
                    }
                    if (reader.LocalName=="p") paragraph=true;
                    if (reader.IsEmptyElement) style=parent;
                }
                else if (reader.NodeType==XmlNodeType.EndElement) style=styles.Pop();
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                {
                    Mark();
                    foreach (char c in reader.Value)
                    {
                        if (c is ' ' or '\r' or '\n' or '\t') pendingSpace=true;
                        else
                        {
                            if (pendingSpace && output.Length>0 && output[^1] is not ('\n' or ' ')) output.Append(' ');
                            pendingSpace=false;
                            output.Append(c);
                        }
                    }
                }
            }
        }
        catch (XmlException ex) { throw new InvalidDataException("Invalid rich text field markup.",ex); }
        return output.ToString();
    }

    private string Bytes(object value)
    {
        if (_document.Resolve(value) is not Memory<byte> raw) throw new InvalidDataException("Expected a widget string.");
        var reader = new PdfReader(raw.ToArray(), _document.Budget);
        return reader.ReadString(reader.Token());
    }

    internal string Text
    {
        get
        {
            if (_richText!=null) return (_flags & (1<<13))==0?_richText:new string('*',_richText.Length);
            if (!_fields.TryGetValue("/V", out var value)) return "";
            string raw = Bytes(value);
            if (_choice && _fields.TryGetValue("/Opt", out var choices))
            {
                foreach (var option in _document.ArrayValue(choices))
                {
                    _document.Budget.Value();
                    if (_document.Resolve(option) is not List<object> pair) continue;
                    if (pair.Count != 2) throw new InvalidDataException("Invalid choice field option.");
                    if (Bytes(pair[0]) != raw) continue;
                    raw = Bytes(pair[1]);
                    break;
                }
            }
            string text = Decode(raw).Replace("\r\n", "\n").Replace('\r', '\n');
            if ((_flags & (1 << 13)) != 0) return new string('*', text.Length);
            return Multiline ? text : text.Replace('\n', ' ');
        }
    }

    internal IEnumerable<(string Text, bool Selected)> ListItems()
    {
        var options = _fields.TryGetValue("/Opt", out var opt) ? _document.ArrayValue(opt) : [];
        int top = _fields.TryGetValue("/TI", out var ti) ? checked((int)_document.Number(ti)) : 0;
        if ((uint)top > options.Count) throw new InvalidDataException("Invalid list field top index.");
        var selected = new HashSet<int>();
        var values = new HashSet<string>(StringComparer.Ordinal);
        if (_fields.TryGetValue("/I", out var indices))
        {
            foreach (var value in _document.ArrayValue(indices))
            {
                int index = checked((int)_document.Number(value));
                if ((uint)index >= options.Count) throw new InvalidDataException("Invalid list field selection.");
                selected.Add(index);
            }
        }
        else if (_fields.TryGetValue("/V", out var entry))
        {
            if (_document.Resolve(entry) is List<object> list)
                foreach (var value in list) values.Add(Decode(Bytes(value)));
            else values.Add(Decode(Bytes(entry)));
        }
        for (int i=top; i<options.Count; i++)
        {
            _document.Budget.Value();
            object export=options[i], label=export;
            if (_document.Resolve(export) is List<object> pair)
            {
                if (pair.Count!=2) throw new InvalidDataException("Invalid list option.");
                export=pair[0]; label=pair[1];
            }
            yield return (Decode(Bytes(label)), selected.Contains(i) || values.Count>0 && values.Contains(Decode(Bytes(export))));
        }
    }

    internal static string Decode(string raw)
    {
        string text;
        if (raw.StartsWith("\u00fe\u00ff", StringComparison.Ordinal))
            text = new UnicodeEncoding(true, false, true).GetString(Encoding.Latin1.GetBytes(raw[2..]));
        else if (raw.StartsWith("\u00ef\u00bb\u00bf", StringComparison.Ordinal))
            text = new UTF8Encoding(false, true).GetString(Encoding.Latin1.GetBytes(raw[3..]));
        else
        {
            const string special = "\u2022\u2020\u2021\u2026\u2014\u2013\u0192\u2044\u2039\u203a\u2212\u2030\u201e\u201c\u201d\u2018\u2019\u201a\u2122\ufb01\ufb02\u0141\u0152\u0160\u0178\u017d\u0131\u0142\u0153\u0161\u017e";
            text = string.Create(raw.Length, raw, static (span, input) =>
            {
                for (int i = 0; i < span.Length; i++)
                    span[i] = input[i] switch
                    {
                        >= '\x18' and <= '\x1f' => "\u02d8\u02c7\u02c6\u02d9\u02dd\u02db\u02da\u02dc"[input[i] - 24],
                        >= '\x80' and <= '\x9e' => special[input[i] - 128],
                        '\xa0' => '\u20ac', '\x7f' or '\x9f' or '\xad' => '\ufffd', _ => input[i]
                    };
            });
        }
        return text;
    }

    internal (string Font, float Size, float[] Color) Appearance()
    {
        var defaults = _fields.GetValueOrDefault("/DA") ?? _form.GetValueOrDefault("/DA");
        if (defaults == null)
        {
            if (Button) return ("/Helv", 0, [0]);
            throw new InvalidDataException("Missing widget default appearance.");
        }
        var da = new PdfReader(Encoding.Latin1.GetBytes(Bytes(defaults)), _document.Budget);
        var operands = new List<string>(4);
        float[] color = [0];
        string? fontName = null;
        float size = 0;
        for (string op = da.Token(); op != ""; op = da.Token())
        {
            if (op == "Tf" && operands.Count == 2 && operands[0].StartsWith('/'))
            {
                fontName = operands[0];
                size = PdfDocument.ParseNumber(operands[1]);
                operands.Clear();
            }
            else if ((op, operands.Count) is ("g",1) or ("rg",3) or ("k",4))
            {
                color = operands.Select(PdfDocument.ParseNumber).ToArray();
                operands.Clear();
            }
            else
            {
                if (operands.Count == 4) throw new NotSupportedException("Unsupported widget appearance operator.");
                operands.Add(op);
            }
        }
        if (operands.Count != 0 || fontName == null || size < 0) throw new NotSupportedException("Unsupported widget default appearance.");
        return (fontName, size, color);
    }
}
