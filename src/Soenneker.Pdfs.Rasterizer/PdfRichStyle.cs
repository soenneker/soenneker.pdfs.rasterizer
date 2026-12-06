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
        foreach (var declaration in css.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            int split=declaration.IndexOf(':');
            if (split<1) throw new InvalidDataException("Invalid rich text style.");
            string key=declaration[..split].Trim().ToLowerInvariant(),value=declaration[(split+1)..].Trim().ToLowerInvariant();
            style=key switch
            {
                "color"=>style with {Color=ParseColor(value)},
                "font-family"=>style with {Family=value.Split(',')[0].Trim(' ','\'','"')},
                "font-size"=>style with {Size=FontSize(value)},
                "font-weight"=>style with {Bold=value switch {"normal" or "400"=>false,"bold" or "700"=>true,_=>throw Unsupported(key)}},
                "font-style"=>style with {Italic=value switch {"normal"=>false,"italic" or "oblique"=>true,_=>throw Unsupported(key)}},
                "text-align"=>style with {Alignment=value switch {"left"=>0,"center"=>1,"right"=>2,_=>throw Unsupported(key)}},
                "vertical-align"=>style with {Baseline=value switch {"super"=>1,"sub"=>-1,"baseline"=>0,_=>throw Unsupported(key)}},
                "text-decoration"=>style.Decoration(value),
                "font"=>style.Font(value),
                "xfa-spacerun" when value=="no"=>style,
                _=>throw Unsupported(key)
            };
        }
        return style;
    }

    private PdfRichStyle Font(string value)
    {
        var words=value.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        var style=this with {Bold=false,Italic=false};
        for (int i=0;i<words.Length;i++)
        {
            if (words[i]=="bold") style=style with {Bold=true};
            else if (words[i] is "italic" or "oblique") style=style with {Italic=true};
            else if (words[i]!="normal")
            {
                if (i+1>=words.Length) throw Unsupported("font");
                return style with {Size=FontSize(words[i]),Family=string.Join(" ",words[(i+1)..]).Split(',')[0].Trim(' ','\'','"')};
            }
        }
        throw Unsupported("font");
    }

    private PdfRichStyle Decoration(string value)
    {
        bool underline=false,strike=false;
        foreach (var word in value.Split(' ',StringSplitOptions.RemoveEmptyEntries))
            switch(word)
            {
                case "none": break;
                case "underline": underline=true;break;
                case "line-through": strike=true;break;
                default: throw Unsupported("text-decoration");
            }
        return this with {Underline=underline,Strike=strike};
    }

    private static float FontSize(string value)
    {
        float factor=value.EndsWith("px",StringComparison.Ordinal)?.75f:1;
        if (!(value.EndsWith("px",StringComparison.Ordinal)||value.EndsWith("pt",StringComparison.Ordinal))) throw Unsupported("font-size");
        float size=PdfDocument.ParseNumber(value[..^2])*factor;
        return size is >0 and <=10000?size:throw new InvalidDataException("Invalid rich text font size.");
    }

    private static int ParseColor(string value)
    {
        if (value.StartsWith('#') && value.Length is 4 or 7)
        {
            int n=int.Parse(value.AsSpan(1),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture);
            return value.Length==7?n:((n&0xf00)<<8|(n&0xf0)<<4|n&15)*17;
        }
        return value switch {"black"=>0,"white"=>0xffffff,"red"=>0xff0000,"green"=>0x008000,
            "blue"=>0x0000ff,"gray" or "grey"=>0x808080,"yellow"=>0xffff00,_=>throw Unsupported("color")};
    }

    private static NotSupportedException Unsupported(string key)=>new($"Unsupported rich text style {key}.");
}
