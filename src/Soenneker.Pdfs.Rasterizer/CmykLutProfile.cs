using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

// ICC lut8Type and lut16Type convert device CMYK to the D50 profile connection space.
internal sealed class CmykLutProfile
{
    private readonly ReadOnlyMemory<byte> _table;
    private readonly int _size, _grid, _input, _output, _curves, _clut, _outputCurves;
    private readonly bool _lab, _legacyLab;

    internal CmykLutProfile(ReadOnlyMemory<byte> table, bool lab, int version)
    {
        _table = table;
        var data = table.Span;
        _size = data.StartsWith("mft1"u8) ? 1 : data.StartsWith("mft2"u8) ? 2 : throw new NotSupportedException("Unsupported ICC CMYK transform.");
        _lab = lab;
        _legacyLab = lab && _size == 2 && version < 4;
        _grid = data[10];
        if (data[8] != 4 || data[9] != 3 || _grid < 2) throw new InvalidDataException("Invalid ICC CMYK lookup dimensions.");
        _input = _size == 1 ? 256 : BinaryPrimitives.ReadUInt16BigEndian(data[48..]);
        _output = _size == 1 ? 256 : BinaryPrimitives.ReadUInt16BigEndian(data[50..]);
        if (_input is < 2 or > 4096 || _output is < 2 or > 4096) throw new InvalidDataException("Invalid ICC table length.");
        _curves = _size == 1 ? 48 : 52;
        _clut = checked(_curves + 4 * _input * _size);
        _outputCurves = checked(_clut + 3 * _size * _grid * _grid * _grid * _grid);
        if (checked(_outputCurves + 3 * _output * _size) > data.Length) throw new InvalidDataException("Truncated CMYK profile.");
    }

    private float Sample(int offset, int index) => _size == 1 ? _table.Span[offset + index] / 255f :
        BinaryPrimitives.ReadUInt16BigEndian(_table.Span[(offset + 2 * index)..]) / 65535f;

    private float Curve(int offset, int entries, float value)
    {
        float position = Math.Clamp(value, 0, 1) * (entries - 1);
        int low = Math.Min((int)position, entries - 2);
        float fraction = position - low;
        return (1 - fraction) * Sample(offset, low) + fraction * Sample(offset, low + 1);
    }

    internal int Convert(int cmyk)
    {
        Span<int> indices = stackalloc int[4];
        Span<float> fractions = stackalloc float[4];
        for (int i = 0; i < 4; i++)
        {
            float value = ((cmyk >> (24 - i * 8)) & 255) / 255f;
            float p = Curve(_curves + i * _input * _size, _input, value) * (_grid - 1);
            indices[i] = Math.Min((int)p, _grid - 2);
            fractions[i] = p - indices[i];
        }
        var pcs = Vector3.Zero;
        for (int corner = 0; corner < 16; corner++)
        {
            int index = 0;
            float weight = 1;
            for (int i = 0; i < 4; i++)
            {
                int bit = (corner >> i) & 1;
                index = index * _grid + indices[i] + bit;
                weight *= bit == 0 ? 1 - fractions[i] : fractions[i];
            }
            if (weight > 0) pcs += weight * new Vector3(Sample(_clut, index * 3), Sample(_clut, index * 3 + 1), Sample(_clut, index * 3 + 2));
        }
        float x = Curve(_outputCurves, _output, pcs.X), y = Curve(_outputCurves + _size * _output, _output, pcs.Y),
            z = Curve(_outputCurves + 2 * _size * _output, _output, pcs.Z);
        if (_lab)
        {
            float scale = _legacyLab ? 65535f / 65280 : 1;
            float fy = (100 * x * scale + 16) / 116;
            float fx = fy + (255 * y * scale - 128) / 500;
            float fz = fy - (255 * z * scale - 128) / 200;
            static float Inverse(float t) => t > 6f / 29 ? t * t * t : (t - 16f / 116) * 108f / 841;
            x = .9642f * Inverse(fx); y = Inverse(fy); z = .8249f * Inverse(fz);
        }
        else { float scale = _size == 1 ? 255f / 128 : 65535f / 32768; x *= scale; y *= scale; z *= scale; }
        static int Srgb(float light)
        {
            double value = light <= .0031308 ? 12.92 * light : 1.055 * Math.Pow(light, 1 / 2.4) - .055;
            return (int)Math.Floor(255 * Math.Clamp(value, 0, 1) + .5);
        }
        return Srgb(3.1338561f * x - 1.6168667f * y - .4906146f * z) << 16 |
               Srgb(-.9787684f * x + 1.9161415f * y + .0334540f * z) << 8 |
               Srgb(.0719453f * x - .2289914f * y + 1.4052427f * z);
    }
}
