using System;
using System.Buffers.Binary;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxQuantization
{
    private readonly ushort[] _steps;
    private readonly bool _derived;
    internal int Guard { get; }

    internal JpxQuantization(ReadOnlySpan<byte> body)
    {
        if (body.Length < 2) throw new InvalidDataException("Missing JPEG 2000 quantization steps.");
        int style = body[0] & 31;
        Guard = body[0] >> 5;
        _derived = style == 1;
        int width = style == 0 ? 1 : 2;
        if (style > 2 || _derived && body.Length != 3 || (body.Length - 1) % width != 0)
            throw new InvalidDataException("Invalid JPEG 2000 quantization steps.");
        _steps = new ushort[(body.Length - 1) / width];
        for (int i = 0; i < _steps.Length; i++)
            _steps[i] = style == 0 ? (ushort)((body[1 + i] & 248) << 8) : BinaryPrimitives.ReadUInt16BigEndian(body[(1 + 2*i)..]);
    }

    internal void Validate(int levels)
    {
        if (!_derived && _steps.Length < 1 + 3 * levels) throw new InvalidDataException("Missing JPEG 2000 subband step.");
    }

    internal int Exponent(int band) => _derived ? Math.Max(0, (_steps[0] >> 11) - Math.Max(0, band - 1) / 3) : _steps[band] >> 11;
    internal int Mantissa(int band) => _steps[_derived ? 0 : band] & 2047;
}
