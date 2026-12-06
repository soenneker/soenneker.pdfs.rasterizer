using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfShadingFunction(Func<object, byte[]> readStream)
{
    private int _functionCount;

    internal PdfColorFunction Parse(PdfDocument doc, object reference, int channels)
    {
        object functions = doc.Resolve(reference);
        if (functions is List<object> list)
        {
            if (list.Count != channels) throw new InvalidDataException("Invalid shading function count.");
            var transforms = list.Select(f => Function(doc, f, 1, 0)).ToArray();
            return (t, output) => { for (int i = 0; i < channels; i++) transforms[i](t, output.Slice(i, 1)); };
        }
        return Function(doc, reference, channels, 0);
    }

    internal static double[] Numbers(PdfDocument doc, object value, int length)
    {
        var values = doc.ArrayValue(value);
        if (values.Count != length) throw new InvalidDataException("Invalid shading parameter count.");
        return values.Select(n => (double)doc.Number(n)).ToArray();
    }

    private PdfColorFunction Function(PdfDocument doc, object reference, int channels, int depth)
    {
        if (depth > 8 || ++_functionCount > 512) throw new InvalidDataException("Shading function nesting limit exceeded.");
        var data = doc.Dictionary(reference);
        double[] domain = Numbers(doc, data["/Domain"], 2);
        if (domain[0] >= domain[1]) throw new InvalidDataException("Invalid function domain.");
        double[]? range = data.TryGetValue("/Range", out var bounds) ? Numbers(doc, bounds, 2 * channels) : null;
        PdfColorFunction evaluate;
        switch (doc.Number(data["/FunctionType"]))
        {
            case 0:
                if (range == null) throw new InvalidDataException("Missing sampled function range.");
                int size = checked((int)Numbers(doc, data["/Size"], 1)[0]);
                int bits = checked((int)doc.Number(data["/BitsPerSample"]));
                if (size < 1 || bits is not (1 or 2 or 4 or 8 or 12 or 16 or 24 or 32))
                    throw new InvalidDataException("Invalid sampled function dimensions.");
                float order = data.TryGetValue("/Order", out var interpolation) ? doc.Number(interpolation) : 1;
                if (order is not (1 or 3)) throw new InvalidDataException("Invalid sampled function interpolation.");
                var encoded = data.TryGetValue("/Encode", out var enc) ? Numbers(doc, enc, 2) : [0, size - 1d];
                var decoded = data.TryGetValue("/Decode", out var dec) ? Numbers(doc, dec, channels * 2) : range;
                var samples = readStream(reference);
                if (((long)size * channels * bits + 7) / 8 != samples.Length) throw new InvalidDataException("Invalid sampled function stream length.");
                double Sample(int index, int component)
                {
                    long offset = ((long)index * channels + component) * bits;
                    uint sample = 0;
                    for (int i = 0; i < bits; i++, offset++)
                        sample = sample << 1 | (uint)((samples[offset / 8] >> (7 - (int)(offset % 8))) & 1);
                    return sample / (double)((1UL << bits) - 1);
                }
                double[]? table = null;
                if ((long)size * channels <= 1024)
                {
                    table = new double[size * channels];
                    for (int j = 0; j < table.Length; j++) table[j] = Sample(j / channels, j % channels);
                }
                evaluate = (x, result) =>
                {
                    double position = Math.Clamp(encoded[0] + (x - domain[0]) / (domain[1] - domain[0]) * (encoded[1] - encoded[0]), 0, size - 1);
                    int left = (int)position, right = Math.Min(left + 1, size - 1);
                    double fraction = position - left;
                    for (int i = 0; i < channels; i++)
                    {
                        double a = table == null ? Sample(left, i) : table[left * channels + i];
                        double b = table == null ? Sample(right, i) : table[right * channels + i];
                        double value = a * (1 - fraction) + b * fraction;
                        if (order == 3 && size >= 4)
                        {
                            int before = Math.Max(0, left - 1), after = Math.Min(size - 1, right + 1);
                            double p = table == null ? Sample(before, i) : table[before * channels + i];
                            double q = table == null ? Sample(after, i) : table[after * channels + i];
                            value = a + .5 * fraction * (b - p + fraction * (2*p - 5*a + 4*b - q +
                                fraction * (3*a - 3*b + q - p)));
                        }
                        result[i] = decoded[2*i] + value * (decoded[2*i+1] - decoded[2*i]);
                    }
                };
                break;
            case 2:
                var c0 = data.TryGetValue("/C0", out var a) ? Numbers(doc, a, channels) : channels == 1 ? [0d] : throw new InvalidDataException("Missing shading endpoints.");
                var c1 = data.TryGetValue("/C1", out var b) ? Numbers(doc, b, channels) : channels == 1 ? [1d] : throw new InvalidDataException("Missing shading endpoints.");
                double exponent = doc.Number(data["/N"]);
                evaluate = (x, result) =>
                {
                    double p = exponent == 1 ? x : Math.Pow(x, exponent);
                    if (!double.IsFinite(p)) throw new InvalidDataException("Invalid exponential shading function.");
                    for (int i = 0; i < channels; i++) result[i] = c0[i] + p * (c1[i] - c0[i]);
                };
                break;
            case 3:
                var parts = doc.ArrayValue(data["/Functions"]);
                if (parts.Count is < 1 or > 256) throw new InvalidDataException("Invalid stitching function count.");
                var functions = parts.Select(p => Function(doc, p, channels, depth + 1)).ToArray();
                var splits = Numbers(doc, data["/Bounds"], parts.Count - 1);
                var encode = Numbers(doc, data["/Encode"], 2 * parts.Count);
                double previous = domain[0];
                foreach (double split in splits)
                {
                    if (split <= previous || split >= domain[1]) throw new InvalidDataException("Invalid shading bounds.");
                    previous = split;
                }
                evaluate = (x, result) =>
                {
                    int index = Array.BinarySearch(splits, x);
                    index = index >= 0 ? index + 1 : ~index;
                    double lo = index == 0 ? domain[0] : splits[index - 1], hi = index == splits.Length ? domain[1] : splits[index];
                    double u = (x - lo) / (hi - lo);
                    functions[index](encode[2 * index] * (1 - u) + encode[2 * index + 1] * u, result);
                };
                break;
            case 4:
                if (range == null) throw new InvalidDataException("Missing calculator function range.");
                evaluate = new PdfCalculator(readStream(reference), doc.Budget).Evaluate;
                break;
            default: throw new NotSupportedException("Unsupported PDF shading function.");
        }
        return (x, result) =>
        {
            evaluate(Math.Clamp(x, domain[0], domain[1]), result);
            if (range != null)
                for (int i = 0; i < channels; i++) result[i] = Math.Clamp(result[i], range[2 * i], range[2 * i + 1]);
        };
    }

    internal static int Color(ReadOnlySpan<double> values)
    {
        int color = 0;
        foreach (double v in values) color = (color << 8) + (int)Math.Floor(Math.Clamp(v, 0, 1) * 255 + .5);
        return values.Length == 1 ? color * 0x010101 : color;
    }

}
