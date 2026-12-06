using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer;

// ICC matrix/TRC RGB profiles have a D50 XYZ profile connection space.
internal sealed class PdfRgbProfile
{
    private readonly IccLutProfile? _lookup;
    private readonly double[] _linear;
    internal bool IsSrgb { get; }
    private static readonly double[] Thresholds = BuildThresholds();
    private static readonly byte[] LinearBuckets = BuildBuckets();

    private static double[] BuildThresholds()
    {
        var result = new double[256];
        for (int i = 0; i < 255; i++)
        {
            double encoded = (i + .5) / 255;
            result[i] = encoded <= .04045 ? encoded / 12.92 : Math.Pow((encoded + .055) / 1.055, 2.4);
        }
        result[255] = double.PositiveInfinity;
        return result;
    }

    private static byte[] BuildBuckets()
    {
        var result = new byte[4096];
        byte code = 0;
        for (int i = 0; i < result.Length; i++)
        {
            while (i / 4096d >= Thresholds[code]) code++;
            result[i] = code;
        }
        return result;
    }

    internal static int Encode(double linear)
    {
        if (linear <= 0) return 0;
        if (linear >= 1) return 255;
        int code = LinearBuckets[(int)(linear * 4096)];
        // Even the steepest section of the transfer curve crosses at most one
        // half-byte-level threshold per bucket. Resolve roundoff at ties directly.
        double threshold = Thresholds[code];
        if (Math.Abs(linear - threshold) < 1e-14 || code > 0 && Math.Abs(linear - Thresholds[code-1]) < 1e-14)
        {
            double encoded = linear <= .0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - .055;
            return (int)Math.Floor(encoded * 255 + .5);
        }
        return linear >= threshold ? code + 1 : code;
    }
    private static readonly double[,] ToSrgb = { { 3.1338561, -1.6168667, -.4906146 }, { -.9787684, 1.9161415, .0334540 }, { .0719453, -.2289914, 1.4052427 } };

    internal PdfRgbProfile(byte[] profile, int channels = 3)
    {
        var data = profile.AsSpan();
        if (U32(data, 0) != data.Length || !data.Slice(36, 4).SequenceEqual("acsp"u8)) throw new InvalidDataException("Invalid ICC header.");
        bool lab = data.Slice(20, 4).SequenceEqual("Lab "u8);
        if (!data.Slice(16,4).SequenceEqual(channels switch {1=>"GRAY"u8,3=>"RGB "u8,4=>"CMYK"u8,_=>throw new InvalidDataException("Invalid ICC channel count.")}) ||
            !lab && !data.Slice(20,4).SequenceEqual("XYZ "u8)) throw new NotSupportedException("Unsupported ICC device or connection space.");
        int count = U32(data, 128);
        if (count > 1024) throw new InvalidDataException("Too many ICC profile tags.");
        var tags = new Dictionary<string, ReadOnlyMemory<byte>>();
        for (int i = 0; i < count; i++)
        {
            int pos = 132 + 12 * i;
            string id = Encoding.ASCII.GetString(data.Slice(pos, 4));
            tags.Add(id, profile.AsMemory(U32(data, pos + 4), U32(data, pos + 8)));
        }
        if (tags.TryGetValue("A2B1",out var table) || tags.TryGetValue("A2B0",out table))
        {
            _linear=[];
            _lookup=new IccLutProfile(table,lab,data[8],channels);
            return;
        }
        if (channels==4 || lab) throw new NotSupportedException("Missing device-to-PCS lookup table.");
        _linear = new double[3 * 256 * 3];
        if (channels == 1)
        {
            if (!tags.TryGetValue("kTRC", out var curve)) throw new NotSupportedException("Missing gray ICC tone response.");
            for (int sample = 0; sample < 256; sample++)
            {
                double light = Curve(curve.Span, sample / 255d);
                if (!double.IsFinite(light)) throw new InvalidDataException("Invalid gray tone response.");
                for (int c = 0; c < 3; c++) _linear[sample * 3 + c] = light;
            }
            return;
        }
        bool srgb = true;
        Span<double> gains = stackalloc double[3];
        for (int c = 0; c < 3; c++)
        {
            string key = "rgb"[c].ToString();
            if (!tags.TryGetValue(key + "TRC", out var trc) || !tags.TryGetValue(key + "XYZ", out var xyz))
                throw new NotSupportedException("Expected an ICC matrix/TRC profile.");
            if (!xyz.Span.StartsWith("XYZ "u8)) throw new InvalidDataException("Invalid ICC colorant.");
            for (int to = 0; to < 3; to++)
            {
                double gain = 0;
                for (int axis = 0; axis < 3; axis++) gain += ToSrgb[to, axis] * Fixed(xyz.Span, 8 + axis * 4);
                gains[to] = gain;
            }
            for (int sample = 0; sample < 256; sample++)
            {
                double light = Curve(trc.Span, sample / 255d);
                if (!double.IsFinite(light)) throw new InvalidDataException("Invalid ICC tone response.");
                for (int to = 0; to < 3; to++)
                {
                    double contribution = light * gains[to];
                    _linear[(c*256+sample)*3+to] = contribution;
                    // Compare all entries in the three separable 8-bit transfer tables.
                    srgb &= Math.Abs(contribution - (c == to ? SrgbLinear[sample] : 0)) <= .001;
                }
            }
        }
        IsSrgb = srgb;
    }

    private static readonly double[] SrgbLinear = Array.ConvertAll(Enumerable.Range(0, 256).ToArray(),
        sample => sample / 255d <= .04045 ? sample / (255d * 12.92) : Math.Pow((sample / 255d + .055) / 1.055, 2.4));

    internal static PdfRgbProfile Load(PdfDocument document, object reference, int channels, Func<object, byte[]> readStream)
    {
        var settings = document.Dictionary(reference);
        if (settings.TryGetValue("/Range", out var range))
        {
            var values = document.ArrayValue(range);
            if (values.Count != 2 * channels) throw new InvalidDataException("Invalid ICC component range.");
            for (int i = 0; i < values.Count; i++)
                if (document.Number(values[i]) != i % 2) throw new NotSupportedException("Non-default ICC component ranges are unsupported.");
        }
        return new PdfRgbProfile(readStream(reference), channels);
    }

    private static int U32(ReadOnlySpan<byte> data, int pos) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(data[pos..]));
    private static int U16(ReadOnlySpan<byte> data, int pos) => BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);
    private static double Fixed(ReadOnlySpan<byte> data, int pos) => BinaryPrimitives.ReadInt32BigEndian(data[pos..]) / 65536d;

    internal static double Curve(ReadOnlySpan<byte> data, double x)
    {
        if (data.StartsWith("curv"u8))
        {
            int n = U32(data, 8);
            if (n == 0) return x;
            if (n == 1) return Math.Pow(x, U16(data, 12) / 256d);
            if (n > (data.Length - 12) / 2) throw new InvalidDataException("Invalid ICC sampled curve.");
            double position = x * (n - 1);
            int left = (int)position, right = Math.Min(left + 1, n - 1);
            return ((right == left ? 1 : right - position) * U16(data, 12 + 2 * left) + (position - left) * U16(data, 12 + 2 * right)) / 65535d;
        }
        if (!data.StartsWith("para"u8)) throw new NotSupportedException("Unsupported ICC tone curve.");
        int type = U16(data, 8);
        double g = Fixed(data, 12);
        if (type == 0) return Math.Pow(x, g);
        double a = Fixed(data, 16), b = Fixed(data, 20);
        if (type == 1) return x >= -b / a ? Math.Pow(a * x + b, g) : 0;
        double c = Fixed(data, 24);
        if (type == 2) return x >= -b / a ? Math.Pow(a * x + b, g) + c : c;
        double d = Fixed(data, 28);
        return type switch
        {
            3 => x >= d ? Math.Pow(a * x + b, g) : c * x,
            4 => x >= d ? Math.Pow(a * x + b, g) + Fixed(data, 32) : c * x + Fixed(data, 36),
            _ => throw new NotSupportedException("Unsupported ICC parametric curve.")
        };
    }

    internal int Convert(int color)
    {
        if (_lookup != null) return _lookup.Convert(color);
        int r = ((color >> 16) & 255) * 3, g = (256 + ((color >> 8) & 255)) * 3, b = (512 + (color & 255)) * 3;
        int red = Encode(_linear[r] + _linear[g] + _linear[b]);
        int green = Encode(_linear[r+1] + _linear[g+1] + _linear[b+1]);
        int blue = Encode(_linear[r+2] + _linear[g+2] + _linear[b+2]);
        return red << 16 | green << 8 | blue;
    }
}
