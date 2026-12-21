using System;
using System.Globalization;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal readonly record struct PdfRichStyle(string? Family, float? Size, int? Color, bool Bold, bool Italic,
    bool Underline, bool Strike, int? Alignment, int Baseline)
{
    internal PdfRichStyle Apply(string? css)
    {
        var style=this;
        if (css==null) return style;
        ReadOnlySpan<char> declarations = css.ToLowerInvariant();
        foreach (Range range in declarations.Split(';'))
        {
            ReadOnlySpan<char> declaration = declarations[range].Trim();
            if (declaration.IsEmpty) continue;
            int split=declaration.IndexOf(':');
            if (split<1) throw new InvalidDataException("Invalid rich text style.");
            ReadOnlySpan<char> key=declaration[..split].Trim(),value=declaration[(split+1)..].Trim();
            style=key switch
            {
                "color"=>style with {Color=ParseColor(value)},
                "font-family"=>style with {Family=FirstFamily(value)},
                "font-size"=>style with {Size=FontSize(value)},
                "font-weight"=>style with {Bold=value switch {"normal" or "400"=>false,"bold" or "700"=>true,_=>throw Unsupported(key.ToString())}},
                "font-style"=>style with {Italic=value switch {"normal"=>false,"italic" or "oblique"=>true,_=>throw Unsupported(key.ToString())}},
                "text-align"=>style with {Alignment=value switch {"left"=>0,"center"=>1,"right"=>2,_=>throw Unsupported(key.ToString())}},
                "vertical-align"=>style with {Baseline=value switch {"super"=>1,"sub"=>-1,"baseline"=>0,_=>throw Unsupported(key.ToString())}},
                "text-decoration"=>style.Decoration(value),
                "font"=>style.Font(value),
                "xfa-spacerun" when value is "no"=>style,
                _=>throw Unsupported(key.ToString())
            };
        }
        return style;
    }

    private static string FirstFamily(ReadOnlySpan<char> value)
    {
        int comma = value.IndexOf(',');
        if (comma >= 0) value = value[..comma];
        return value.Trim(" '\"").ToString();
    }

    private PdfRichStyle Font(ReadOnlySpan<char> value)
    {
        var style=this with {Bold=false,Italic=false};
        foreach (Range range in value.Split(' '))
        {
            ReadOnlySpan<char> word=value[range];
            if (word.IsEmpty) continue;
            if (word is "bold") style=style with {Bold=true};
            else if (word is "italic" or "oblique") style=style with {Italic=true};
            else if (word is not "normal")
            {
                ReadOnlySpan<char> rest=value[range.End..].TrimStart(' ');
                if (rest.IsEmpty) throw Unsupported("font");
                float size = FontSize(word);
                string family = FirstFamily(rest);
                if (family.Contains("  ",StringComparison.Ordinal))
                    family = string.Join(' ',family.Split(' ',StringSplitOptions.RemoveEmptyEntries));
                return style with {Size=size,Family=family};
            }
        }
        throw Unsupported("font");
    }

    private PdfRichStyle Decoration(ReadOnlySpan<char> value)
    {
        bool underline=false,strike=false;
        foreach (Range range in value.Split(' '))
            switch(value[range])
            {
                case "": case "none": break;
                case "underline": underline=true;break;
                case "line-through": strike=true;break;
                default: throw Unsupported("text-decoration");
            }
        return this with {Underline=underline,Strike=strike};
    }

    private static float FontSize(ReadOnlySpan<char> value)
    {
        float factor=value.EndsWith("px",StringComparison.Ordinal)?.75f:1;
        if (!(value.EndsWith("px",StringComparison.Ordinal)||value.EndsWith("pt",StringComparison.Ordinal))) throw Unsupported("font-size");
        float size=PdfDocument.ParseNumber(value[..^2])*factor;
        return size is >0 and <=10000?size:throw new InvalidDataException("Invalid rich text font size.");
    }

    private static int ParseColor(ReadOnlySpan<char> value)
    {
        if (value.Length is 4 or 7 && value[0]=='#')
        {
            int n=int.Parse(value[1..],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture);
            return value.Length==7?n:((n&0xf00)<<8|(n&0xf0)<<4|n&15)*17;
        }
        return value switch {"black"=>0,"white"=>0xffffff,"red"=>0xff0000,"green"=>0x008000,
            "blue"=>0x0000ff,"gray" or "grey"=>0x808080,"yellow"=>0xffff00,_=>throw Unsupported("color")};
    }

    private static NotSupportedException Unsupported(string key)=>new($"Unsupported rich text style {key}.");
}
