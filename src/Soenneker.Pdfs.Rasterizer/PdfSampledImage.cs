using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfSampledImage
{
    private readonly byte[] _samples;
    private readonly int[]? _palette;
    private readonly PdfRgbProfile? _profile;
    private readonly int _bits, _maximum, _stride;
    private readonly float[] _decode;
    private readonly bool _directRgb;
    private readonly int[]? _keyMask;
    internal int Width { get; }
    internal int Height { get; }
    internal int Channels { get; }
    internal bool Stencil { get; }

    internal PdfSampledImage(PdfDocument doc, Dictionary<string, object> header, byte[] samples, Func<object, byte[]> readStream)
    {
        PdfDocument.Reject(header, "/OC", "/Alternates", "/Matte");
        if (header.TryGetValue("/Interpolate", out var interpolate) && Equals(doc.Resolve(interpolate), "true"))
            throw new NotSupportedException("Image interpolation is unsupported.");
        Stencil = header.TryGetValue("/ImageMask", out var stencil) && Equals(doc.Resolve(stencil), "true");
        object space = Stencil ? "/DeviceGray" : doc.Resolve(header["/ColorSpace"]);
        Channels = ChannelCount(doc, space);
        if (space is List<object> { Count: 4 } indexed && Equals(indexed[0], "/Indexed"))
        {
            if (Stencil) throw new InvalidDataException("Unexpected palette on stencil.");
            _palette = Palette(doc, indexed, readStream);
        }
        else if (space is List<object> list)
        {
            _profile = PdfRgbProfile.Load(doc, list[1], Channels, readStream);
        }
        Width = Integer(doc, header["/Width"]);
        Height = Integer(doc, header["/Height"]);
        _bits = header.TryGetValue("/BitsPerComponent", out var bpc) ? Integer(doc, bpc) : Stencil ? 1 : 0;
        if (_bits is not (1 or 2 or 4 or 8 or 16) || Stencil && _bits != 1)
            throw new NotSupportedException("Unsupported image bit depth.");
        _maximum = (1 << _bits) - 1;
        if (Width < 1 || Height < 1) throw new InvalidDataException("Invalid PDF image dimensions.");
        _stride = checked((int)(((long)Width * Channels * _bits + 7) / 8));
        if ((long)_stride * Height != samples.Length) throw new InvalidDataException("Invalid image sample count.");
        _samples = samples;
        _decode = header.TryGetValue("/Decode", out var decode) ? doc.ArrayValue(decode).Select(doc.Number).ToArray()
            : _palette != null ? [0, _maximum] : Channels == 1 ? [0, 1] : Channels == 4 ? [0, 1, 0, 1, 0, 1, 0, 1] : [0, 1, 0, 1, 0, 1];
        if (_decode.Length != 2 * Channels) throw new InvalidDataException("Invalid image decode array.");
        if (header.TryGetValue("/Mask", out var mask) && doc.Resolve(mask) is List<object> key)
        {
            _keyMask = key.Select(v => Integer(doc, v)).ToArray();
            if (_keyMask.Length != 2 * Channels) throw new InvalidDataException("Invalid image color key.");
        }
        _directRgb = Channels == 3 && _bits == 8 && _keyMask == null && _palette == null &&
            _decode[0] == 0 && _decode[1] == 1 && _decode[2] == 0 && _decode[3] == 1 && _decode[4] == 0 && _decode[5] == 1;
    }

    internal static int ChannelCount(PdfDocument doc, object space) => space switch
    {
        "/DeviceGray" => 1,
        "/DeviceRGB" => 3,
        "/DeviceCMYK" => 4,
        List<object> indexed when indexed.Count == 4 && Equals(indexed[0], "/Indexed") => 1,
        List<object> list when list.Count == 2 && Equals(list[0], "/ICCBased") && Integer(doc, doc.Dictionary(list[1])["/N"]) is int channels and (1 or 3 or 4) => channels,
        _ => throw new NotSupportedException("Unsupported image color space.")
    };

    private static int[] Palette(PdfDocument doc, List<object> indexed, Func<object, byte[]> readStream)
    {
        int size = checked(Integer(doc, indexed[2]) + 1);
        if (size is < 1 or > 256) throw new InvalidDataException("Invalid indexed color count.");
        object space = doc.Resolve(indexed[1]);
        int channels = space switch
        {
            "/DeviceGray" => 1,
            "/DeviceRGB" => 3,
            "/DeviceCMYK" => 4,
            _ => throw new NotSupportedException("Unsupported palette base color space.")
        };
        var lookup = doc.Resolve(indexed[3]);
        byte[] bytes;
        if (lookup is Memory<byte> literal)
        {
            if (literal.Length > 65536) throw new InvalidDataException("Oversized palette string.");
            var reader = new PdfReader(literal.ToArray(), doc.Budget);
            bytes = System.Text.Encoding.Latin1.GetBytes(reader.ReadString(reader.Token()));
        }
        else bytes = readStream(indexed[3]);
        if (bytes.Length < size * channels) throw new InvalidDataException("Truncated indexed color table.");
        var palette = new int[size];
        for (int i = 0; i < size; i++)
        {
            int offset = i * channels;
            palette[i] = channels switch
            {
                1 => bytes[offset] * 0x010101,
                3 => bytes[offset] << 16 | bytes[offset + 1] << 8 | bytes[offset + 2],
                _ => DeviceCmyk.ToRgb(bytes[offset], bytes[offset + 1], bytes[offset + 2], bytes[offset + 3])
            };
        }
        return palette;
    }

    private static int Integer(PdfDocument doc, object value)
    {
        float n = doc.Number(value);
        if (n != MathF.Truncate(n)) throw new InvalidDataException("Expected an integer image parameter.");
        return checked((int)n);
    }

    internal int Color(float u, float v, out bool transparent)
    {
        int x = Math.Min((int)(u * Width), Width - 1);
        int y = Math.Min((int)((1 - v) * Height), Height - 1);
        if (_directRgb)
        {
            int pos = y * _stride + x * 3;
            int rgb = _samples[pos] << 16 | _samples[pos+1] << 8 | _samples[pos+2];
            transparent = false;
            return _profile?.Convert(rgb) ?? rgb;
        }
        int result = 0;
        transparent = _keyMask != null;
        for (int c = 0; c < Channels; c++)
        {
            long bit = ((long)x * Channels + c) * _bits;
            int pos = y * _stride + (int)(bit / 8);
            int raw = _bits switch
            {
                16 => _samples[pos] * 256 + _samples[pos + 1],
                8 => _samples[pos],
                _ => (_samples[pos] >> (8 - _bits - (int)(bit % 8))) & _maximum
            };
            if (_keyMask != null) transparent &= raw >= _keyMask[c * 2] && raw <= _keyMask[c * 2 + 1];
            double normalized = (1 - raw / (double)_maximum) * _decode[2 * c] + raw / (double)_maximum * _decode[2 * c + 1];
            if (_palette != null) return _palette[(int)Math.Clamp(Math.Floor(normalized + .5), 0, _palette.Length - 1)];
            int component = (int)Math.Floor(Math.Clamp(normalized, 0, 1) * 255 + .5);
            if (Stencil) transparent = component >= 128;
            result = result * 256 + component;
        }
        if (Channels == 4) return _profile?.Convert(result) ?? DeviceCmyk.ToRgb((int)((uint)result >> 24), (result >> 16) & 255, (result >> 8) & 255, result & 255);
        if (Channels == 1) result *= 0x010101;
        return _profile?.Convert(result) ?? result;
    }
}
