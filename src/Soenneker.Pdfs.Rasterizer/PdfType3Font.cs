using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfType3Font
{
    internal Matrix3x2 Matrix { get; }
    internal Dictionary<string,object> Form { get; } = new();
    private readonly int[] _encoding;
    private readonly List<object?> _procedures = [null];
    private readonly Dictionary<int,byte[]> _decoded = [];
    private readonly Func<object,byte[]> _read;

    internal PdfType3Font(PdfDocument document,Dictionary<string,object> font,Func<object,byte[]> read)
    {
        _read=read;
        var m=PdfShadingFunction.Numbers(document,font["/FontMatrix"],6);
        Matrix=new((float)m[0],(float)m[1],(float)m[2],(float)m[3],(float)m[4],(float)m[5]);
        if (font.TryGetValue("/Resources",out var resources)) Form.Add("/Resources",resources);
        var indices=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach (var (name,reference) in document.Dictionary(font["/CharProcs"]))
        {
            indices.Add(name[1..],_procedures.Count);
            _procedures.Add(reference);
        }
        int Index(string name)=>indices.GetValueOrDefault(name,indices.GetValueOrDefault(".notdef"));
        var defaults=Array.ConvertAll(PdfFontEncoding.StandardGlyphNames,Index);
        _encoding=PdfFontEncoding.NamedGlyphMap(defaults,Index,document,font["/Encoding"]);
    }

    internal byte[]? Procedure(int code)
    {
        int index=_encoding[code];
        if (_procedures[index] is not { } reference) return null;
        if (_decoded.TryGetValue(index,out var bytes)) return bytes;
        bytes=_read(reference);
        _decoded.Add(index,bytes);
        return bytes;
    }
}
