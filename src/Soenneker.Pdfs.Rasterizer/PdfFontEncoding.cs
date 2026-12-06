using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal static class PdfFontEncoding
{
    private static readonly int[][] Encodings = [new int[256], new int[256], new int[256]];
    private static readonly Dictionary<string, int> Names = new(StringComparer.Ordinal);

    static PdfFontEncoding()
    {
        using var stream = typeof(PdfFontEncoding).Assembly.GetManifestResourceStream("PdfEncodings.txt")!;
        using var reader = new StreamReader(stream);
        for (int code = 0; code < 256; code++)
        {
            var cells = reader.ReadLine()!.Split(' ');
            for (int i = 0; i < 3; i++)
            {
                int scalar = int.Parse(cells[2 * i + 1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                Encodings[i][code] = scalar;
                if (scalar != 0) Names.TryAdd("/" + cells[i * 2], scalar);
            }
        }
    }

    internal static int[] Map(PdfDocument doc, object? entry)
    {
        object encoding = entry == null ? "/StandardEncoding" : doc.Resolve(entry);
        var dictionary = encoding as Dictionary<string, object>;
        var name = dictionary?.GetValueOrDefault("/BaseEncoding") ?? (dictionary == null ? encoding : "/StandardEncoding");
        int table = name switch
        {
            "/StandardEncoding" => 0,
            "/WinAnsiEncoding" => 1,
            "/MacRomanEncoding" => 2,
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
