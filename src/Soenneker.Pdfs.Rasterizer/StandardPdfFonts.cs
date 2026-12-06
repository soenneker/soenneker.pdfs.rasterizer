using System;
using System.Collections.Concurrent;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal static class StandardPdfFonts
{
    private static readonly ConcurrentDictionary<string, Lazy<TrueTypeFont>> Fonts = new();

    internal static TrueTypeFont Get(string name)
    {
        string file = name switch
        {
            "/Symbol" => "Symbol",
            "/ZapfDingbats" => "ZapfDingbats",
            "/Helvetica" or "/ArialMT" => "Sans-Regular",
            "/Helvetica-Bold" or "/Arial-BoldMT" => "Sans-Bold",
            "/Helvetica-Oblique" or "/Arial-ItalicMT" => "Sans-Italic",
            "/Helvetica-BoldOblique" or "/Arial-BoldItalicMT" => "Sans-BoldItalic",
            "/Times-Roman" or "/TimesNewRomanPSMT" => "Serif-Regular",
            "/Times-Bold" or "/TimesNewRomanPS-BoldMT" => "Serif-Bold",
            "/Times-Italic" or "/TimesNewRomanPS-ItalicMT" => "Serif-Italic",
            "/Times-BoldItalic" or "/TimesNewRomanPS-BoldItalicMT" => "Serif-BoldItalic",
            "/Courier" or "/CourierNewPSMT" => "Mono-Regular",
            "/Courier-Bold" or "/CourierNewPS-BoldMT" => "Mono-Bold",
            "/Courier-Oblique" or "/CourierNewPS-ItalicMT" => "Mono-Italic",
            "/Courier-BoldOblique" or "/CourierNewPS-BoldItalicMT" => "Mono-BoldItalic",
            _ => throw new NotSupportedException($"Unsupported unembedded font {name}.")
        };
        return Fonts.GetOrAdd(file, static f => new Lazy<TrueTypeFont>(() => Load(f))).Value;
    }

    private static TrueTypeFont Load(string file)
    {
        using var source = typeof(StandardPdfFonts).Assembly.GetManifestResourceStream(file is "Symbol" or "ZapfDingbats" ? $"{file}.ttf" : $"Liberation{file}.ttf")!;
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return new TrueTypeFont(buffer.ToArray(), false);
    }
}
