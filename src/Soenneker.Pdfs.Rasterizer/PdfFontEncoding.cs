using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal static class PdfFontEncoding
{
    private static readonly int[][] Encodings = [new int[256], new int[256], new int[256], new int[256], new int[256]];
    private static readonly string[][] GlyphNames = [new string[256], new string[256], new string[256], new string[256], new string[256]];
    internal static ReadOnlySpan<int> MacRoman => Encodings[2];
    internal static string[] StandardGlyphNames => GlyphNames[0];
    private static readonly Dictionary<string, int> Names = new(StringComparer.Ordinal)
    {
        ["/dotlessj"] = 0x0237,
        ["/ff"] = 0xFB00,
        ["/ffi"] = 0xFB03,
        ["/ffl"] = 0xFB04
    };

    static PdfFontEncoding()
    {
        using var stream = typeof(PdfFontEncoding).Assembly.GetManifestResourceStream("PdfEncodings.txt")!;
        using var reader = new StreamReader(stream);
        using var symbols = new StreamReader(typeof(PdfFontEncoding).Assembly.GetManifestResourceStream("SymbolEncodings.txt")!);
        for (int code = 0; code < 256; code++)
        {
            var cells = (reader.ReadLine() + " " + symbols.ReadLine()).Split(' ');
            for (int i = 0; i < 5; i++)
            {
                int scalar = int.Parse(cells[2 * i + 1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                Encodings[i][code] = scalar;
                GlyphNames[i][code] = cells[i * 2];
                if (scalar != 0) Names.TryAdd("/" + cells[i * 2], scalar);
            }
        }
    }

    internal static int[] NamedGlyphMap(int[] builtIn, Func<string, int> glyph, PdfDocument doc, object? entry)
    {
        object? encoding = entry == null ? null : doc.Resolve(entry);
        var dictionary = encoding as Dictionary<string, object>;
        var name = dictionary == null ? encoding : dictionary.GetValueOrDefault("/BaseEncoding");
        var result = name switch
        {
            null => (int[])builtIn.Clone(),
            "/StandardEncoding" => Array.ConvertAll(GlyphNames[0], name => glyph(name)),
            "/WinAnsiEncoding" => Array.ConvertAll(GlyphNames[1], name => glyph(name)),
            "/MacRomanEncoding" => Array.ConvertAll(GlyphNames[2], name => glyph(name)),
            _ => throw new NotSupportedException("Unsupported CFF base encoding.")
        };
        if (dictionary != null && dictionary.TryGetValue("/Differences", out var differences))
        {
            int index = -1;
            foreach (var item in doc.ArrayValue(differences))
            {
                string value = (string)doc.Resolve(item);
                if (value.StartsWith('/')) result[index++] = glyph(value[1..]);
                else index = int.Parse(value, CultureInfo.InvariantCulture);
            }
        }
        return result;
    }

    internal static int[] Map(PdfDocument doc, object? entry, string fallback = "/StandardEncoding")
    {
        object encoding = entry == null ? fallback : doc.Resolve(entry);
        var dictionary = encoding as Dictionary<string, object>;
        var name = dictionary?.GetValueOrDefault("/BaseEncoding") ?? (dictionary == null ? encoding : fallback);
        int table = name switch
        {
            "/StandardEncoding" => 0,
            "/WinAnsiEncoding" => 1,
            "/MacRomanEncoding" => 2,
            "/SymbolEncoding" => 3,
            "/ZapfDingbatsEncoding" => 4,
            _ => throw new NotSupportedException($"Unsupported PDF font encoding {name}.")
        };
        var codes = (int[])Encodings[table].Clone();
        if (dictionary != null && dictionary.TryGetValue("/Differences", out var item))
        {
            int code = -1;
            foreach (object value in doc.ArrayValue(item))
            {
                string token = (string)doc.Resolve(value);
                if (!token.StartsWith('/')) { code = int.Parse(token, CultureInfo.InvariantCulture); continue; }
                if ((uint)code >= 256) throw new InvalidDataException("Invalid font encoding difference.");
                if (!Names.TryGetValue(token, out int scalar))
                {
                    if (token == "/.notdef") scalar = 0;
                    else if (token.Length != 8 || !token.StartsWith("/uni", StringComparison.Ordinal) ||
                             !int.TryParse(token.AsSpan(4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out scalar))
                        throw new NotSupportedException($"Unsupported glyph name {token}.");
                }
                codes[code++] = scalar;
            }
        }
        return codes;
    }
}
