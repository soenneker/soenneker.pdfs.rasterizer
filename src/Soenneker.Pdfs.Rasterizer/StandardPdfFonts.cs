using System;
using System.Collections.Concurrent;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal static class StandardPdfFonts
{
    private static readonly ConcurrentDictionary<string, Lazy<TrueTypeFont>> Fonts = new();

    internal static TrueTypeFont? Find(string name)
    {
        string? file = name switch
        {
            "/Symbol" => "Symbol",
            "/ZapfDingbats" => "ZapfDingbats",
            "/Helvetica" or "/ArialMT" or "/Arial" or "/ArialNarrow" => "Sans-Regular",
            "/Helvetica-Bold" or "/Arial-BoldMT" or "/Arial,Bold" or "/Arial-Bold" or "/ArialNarrow-Bold" or "/Helvetica,Bold" => "Sans-Bold",
            "/Helvetica-Oblique" or "/Arial-ItalicMT" or "/Arial,Italic" or "/Arial-Italic" => "Sans-Italic",
            "/Helvetica-BoldOblique" or "/Arial-BoldItalicMT" or "/Arial,BoldItalic" or "/Arial-BoldItalic" => "Sans-BoldItalic",
            "/Times-Roman" or "/TimesNewRomanPSMT" or "/TimesNewRoman" or "/Times New Roman" => "Serif-Regular",
            "/Times-Bold" or "/TimesNewRomanPS-BoldMT" or "/Times New Roman,Bold" or "/TimesNewRoman,Bold" => "Serif-Bold",
            "/Times-Italic" or "/TimesNewRomanPS-ItalicMT" or "/Times New Roman,Italic" or "/TimesNewRoman,Italic" => "Serif-Italic",
            "/Times-BoldItalic" or "/TimesNewRomanPS-BoldItalicMT" or "/Times New Roman,BoldItalic" or "/TimesNewRoman,BoldItalic" => "Serif-BoldItalic",
            "/Courier" or "/CourierNewPSMT" or "/CourierNew" => "Mono-Regular",
            "/Courier-Bold" or "/CourierNewPS-BoldMT" => "Mono-Bold",
            "/Courier-Oblique" or "/CourierNewPS-ItalicMT" => "Mono-Italic",
            "/Courier-BoldOblique" or "/CourierNewPS-BoldItalicMT" => "Mono-BoldItalic",
            _ => null
        };
        return file == null ? null : Fonts.GetOrAdd(file, static f => new Lazy<TrueTypeFont>(() => Load(f))).Value;
    }

    private static TrueTypeFont Load(string file)
    {
        using var source = typeof(StandardPdfFonts).Assembly.GetManifestResourceStream(file is "Symbol" or "ZapfDingbats" ? $"{file}.ttf" : $"Liberation{file}.ttf")!;
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return new TrueTypeFont(buffer.ToArray(), false);
    }
}
