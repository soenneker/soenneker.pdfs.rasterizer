using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal static class PdfBlendMode
{
    internal static string Select(PdfDocument document, object value)
    {
        static bool Known(string name) => name is "/Normal" or "/Compatible" or "/Multiply" or "/Screen" or "/Overlay"
            or "/Darken" or "/Lighten" or "/ColorDodge" or "/ColorBurn" or "/HardLight" or "/SoftLight"
            or "/Difference" or "/Exclusion" or "/Hue" or "/Saturation" or "/Color" or "/Luminosity";

        if (document.Resolve(value) is List<object> choices)
        {
            foreach (var option in choices)
            {
                if (document.Resolve(option) is not string name) throw new InvalidDataException("Invalid /BM array.");
                if (Known(name)) return name == "/Compatible" ? "/Normal" : name;
            }
            return "/Normal";
        }
        if (document.Resolve(value) is string mode && Known(mode)) return mode == "/Compatible" ? "/Normal" : mode;
        throw new NotSupportedException("Unsupported /BM blend mode.");
    }

    internal static int Apply(string mode, ReadOnlySpan<byte> backdrop, int source)
    {
        if (mode == "/Multiply")
        {
            // Byte products divided by 255 never land on a half-integer.
            int red = (backdrop[0] * ((source >> 16) & 255) + 127) / 255;
            int green = (backdrop[1] * ((source >> 8) & 255) + 127) / 255;
            int blue = (backdrop[2] * (source & 255) + 127) / 255;
            return red << 16 | green << 8 | blue;
        }
        var b = new Vector3(backdrop[0], backdrop[1], backdrop[2]) / 255;
        var s = new Vector3((source >> 16) & 255, (source >> 8) & 255, source & 255) / 255;
        var result = mode switch
        {
            "/Hue" => WithLuminosity(WithSaturation(s, Saturation(b)), Luminosity(b)),
            "/Saturation" => WithLuminosity(WithSaturation(b, Saturation(s)), Luminosity(b)),
            "/Color" => WithLuminosity(s, Luminosity(b)),
            "/Luminosity" => WithLuminosity(b, Luminosity(s)),
            _ => new Vector3(Component(mode, b.X, s.X), Component(mode, b.Y, s.Y), Component(mode, b.Z, s.Z))
        };
        static int Byte(float x) => (int)MathF.Round(Math.Clamp(x, 0, 1) * 255);
        return Byte(result.X) << 16 | Byte(result.Y) << 8 | Byte(result.Z);
    }

    private static float Component(string mode, float b, float s) => mode switch
    {
        "/Screen" => b + s - b * s,
        "/Overlay" => HardLight(s, b),
        "/HardLight" => HardLight(b, s),
        "/Darken" => Math.Min(b, s),
        "/Lighten" => Math.Max(b, s),
        "/ColorDodge" => b == 0 ? 0 : s == 1 ? 1 : Math.Min(1, b / (1 - s)),
        "/ColorBurn" => b == 1 ? 1 : s == 0 ? 0 : 1 - Math.Min(1, (1 - b) / s),
        "/SoftLight" => s <= .5f ? b - (1 - 2 * s) * b * (1 - b)
            : b + (2 * s - 1) * ((b <= .25f ? ((16 * b - 12) * b + 4) * b : MathF.Sqrt(b)) - b),
        "/Difference" => Math.Abs(b - s),
        "/Exclusion" => b + s - 2 * b * s,
        _ => throw new InvalidOperationException("Unexpected blend mode.")
    };

    private static float HardLight(float b, float s) => s <= .5f ? 2 * b * s : 1 - 2 * (1 - b) * (1 - s);
    private static float Luminosity(Vector3 c) => Vector3.Dot(c, new Vector3(.30f, .59f, .11f));
    private static float Min(Vector3 c) => Math.Min(c.X, Math.Min(c.Y, c.Z));
    private static float Max(Vector3 c) => Math.Max(c.X, Math.Max(c.Y, c.Z));
    private static float Saturation(Vector3 c) => Max(c) - Min(c);

    private static Vector3 WithSaturation(Vector3 c, float saturation) =>
        Saturation(c) == 0 ? Vector3.Zero : (c - new Vector3(Min(c))) * (saturation / Saturation(c));

    private static Vector3 WithLuminosity(Vector3 c, float luminosity)
    {
        var center = new Vector3(luminosity);
        c += new Vector3(luminosity - Luminosity(c));
        float min = Min(c), max = Max(c);
        if (min < 0) c = center + (c - center) * (luminosity / (luminosity - min));
        if (max > 1) c = center + (c - center) * ((1 - luminosity) / (max - luminosity));
        return c;
    }
}
