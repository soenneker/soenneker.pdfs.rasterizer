using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfTextField
{
    private readonly PdfDocument _document;
    private readonly Dictionary<string, object> _form, _fields;
    private readonly int _flags;
    internal bool Multiline => (_flags & (1 << 12)) != 0;
    internal int Alignment { get; }
    internal Dictionary<string, object> Resources => _document.Dictionary(_form["/DR"]);

    internal PdfTextField(PdfDocument document, Dictionary<string, object> widget)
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
        if (!Equals(document.Resolve(_fields["/FT"]), "/Tx")) throw new NotSupportedException("Unsupported widget field type.");
        _flags = _fields.TryGetValue("/Ff", out var ff) ? checked((int)document.Number(ff)) : 0;
        if ((_flags & ((1 << 20) | (1 << 24) | (1 << 25))) != 0)
            throw new NotSupportedException("File, comb or rich text widget appearance.");
        if ((_fields.GetValueOrDefault("/Q") ?? _form.GetValueOrDefault("/Q")) is {} q)
            Alignment = checked((int)document.Number(q));
    }

    private static readonly string[] InheritableKeys = ["/FT", "/V", "/Ff", "/DA", "/Q"];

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
            if (!_fields.TryGetValue("/V", out var value)) return "";
            string raw = Bytes(value);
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
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            if ((_flags & (1 << 13)) != 0) return new string('*', text.Length);
            return Multiline ? text : text.Replace('\n', ' ');
        }
    }

    internal (string Font, float Size, float[] Color) Appearance()
    {
        var defaults = _fields.GetValueOrDefault("/DA") ?? _form.GetValueOrDefault("/DA") ?? throw new InvalidDataException("Missing widget default appearance.");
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
