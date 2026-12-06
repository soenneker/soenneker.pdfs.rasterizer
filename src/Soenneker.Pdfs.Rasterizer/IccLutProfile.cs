using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

// Device-to-PCS transforms for ICC LUT8, LUT16 and multistage A-to-B tables.
internal sealed class IccLutProfile
{
    private readonly ReadOnlyMemory<byte> _table;
    private readonly int _size, _output, _clut, _outputCurves;
    private readonly int[] _grid;
    private readonly bool _direct;
    private readonly (int Index, float Fraction)[] _inputs = new (int, float)[1024];
    private readonly ReadOnlyMemory<byte>[]? _middle, _final;
    private readonly float[]? _matrix;
    private readonly bool _lab, _legacyLab;

    internal IccLutProfile(ReadOnlyMemory<byte> table, bool lab, int version,int channels)
    {
        _table = table;
        var data = table.Span;
        _lab = lab;
        _grid=new int[channels];
        if (data[8] != channels || data[9] != 3) throw new InvalidDataException("Invalid ICC lookup channel count.");
        if (data.StartsWith("mAB "u8))
        {
            int Offset(int pos) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(table.Span[pos..]));
            _final = Curves(table, Offset(12), 3);
            int matrix = Offset(16), middle = Offset(20), lookup = Offset(24), first = Offset(28);
            if ((matrix == 0) != (middle == 0)) throw new InvalidDataException("Unpaired ICC matrix and M curves.");
            if (matrix != 0)
            {
                _middle = Curves(table,middle,3);
                _matrix = new float[12];
                for (int i = 0; i < 12; i++) _matrix[i] = BinaryPrimitives.ReadInt32BigEndian(data[(matrix+i*4)..]) / 65536f;
            }
            if (lookup==0 && first==0 && channels==3) {_direct=true;return;}
            var input = Curves(table,first,channels);
            if (lookup < 32) throw new InvalidDataException("Missing ICC color lookup table.");
            for (int i=0; i<channels; i++) _grid[i]=data[lookup+i];
            _size = data[lookup+16];
            if (_size is not (1 or 2)) throw new InvalidDataException("Invalid ICC CLUT precision.");
            _clut = checked(lookup+20);
            CheckTable();
            for (int c=0; c<channels; c++)
                for (int i=0; i<256; i++) SetInput(c,i,(float)PdfRgbProfile.Curve(input[c].Span,i/255d));
            return;
        }
        _size = data.StartsWith("mft1"u8) ? 1 : data.StartsWith("mft2"u8) ? 2 : throw new NotSupportedException("Unsupported ICC lookup transform.");
        _legacyLab = lab && _size == 2 && version < 4;
        Array.Fill(_grid,(int)data[10]);
        int entries = _size == 1 ? 256 : BinaryPrimitives.ReadUInt16BigEndian(data[48..]);
        _output = _size == 1 ? 256 : BinaryPrimitives.ReadUInt16BigEndian(data[50..]);
        if (entries is < 2 or > 4096 || _output is < 2 or > 4096) throw new InvalidDataException("Invalid ICC table length.");
        int curves = _size == 1 ? 48 : 52;
        _clut = checked(curves + channels * entries * _size);
        _outputCurves = CheckTable();
        if (checked(_outputCurves + 3 * _output * _size) > data.Length) throw new InvalidDataException("Truncated ICC profile.");
        for (int c=0; c<channels; c++)
            for (int i=0; i<256; i++) SetInput(c,i,Curve(curves+c*entries*_size,entries,i/255f));
    }

    private int CheckTable()
    {
        long bytes=3*_size;
        foreach (int grid in _grid)
        {
            if (grid < 2) throw new InvalidDataException("Invalid ICC CLUT dimension.");
            bytes *= grid;
        }
        if (bytes > _table.Length - _clut) throw new InvalidDataException("Truncated ICC color lookup table.");
        return _clut+(int)bytes;
    }

    private void SetInput(int channel,int sample,float value)
    {
        if (!float.IsFinite(value)) throw new InvalidDataException("Invalid ICC input curve.");
        float position=Math.Clamp(value,0,1)*(_grid[channel]-1);
        int index=Math.Min((int)position,_grid[channel]-2);
        _inputs[channel*256+sample]=(index,position-index);
    }

    private static ReadOnlyMemory<byte>[] Curves(ReadOnlyMemory<byte> data,int offset,int channels)
    {
        if (offset < 32 || (offset & 3) != 0) throw new InvalidDataException("Invalid ICC curve offset.");
        var curves = new ReadOnlyMemory<byte>[channels];
        for (int i=0;i<channels;i++)
        {
            var bytes=data.Span[offset..];
            int size;
            if (bytes.StartsWith("curv"u8)) size=checked(12+2*(int)BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]));
            else if(bytes.StartsWith("para"u8))
            {
                int count=BinaryPrimitives.ReadUInt16BigEndian(bytes[8..]) switch { 0=>1,1=>3,2=>4,3=>5,4=>7,_=>throw new InvalidDataException("Invalid ICC parametric curve type.") };
                size=12+4*count;
            }
            else throw new NotSupportedException("Unsupported ICC curve stage.");
            curves[i]=data.Slice(offset,size);
            offset=checked(offset+((size+3)&~3));
        }
        return curves;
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

    internal int Convert(int packed)
    {
        Span<int> indices = stackalloc int[4];
        Span<float> fractions = stackalloc float[4];
        int channels=_grid.Length;
        for (int i = 0; i < channels; i++)
        {
            (indices[i],fractions[i])=_inputs[i*256+((packed >> (8*(channels-1-i))) & 255)];
        }
        var pcs = _direct?new Vector3((packed>>16)&255,(packed>>8)&255,packed&255)/255f:Vector3.Zero;
        for (int corner = 0; corner < (_direct?0:1<<channels); corner++)
        {
            int index = 0;
            float weight = 1;
            for (int i = 0; i < channels; i++)
            {
                int bit = (corner >> i) & 1;
                index = index * _grid[i] + indices[i] + bit;
                weight *= bit == 0 ? 1 - fractions[i] : fractions[i];
            }
            if (weight > 0) pcs += weight * new Vector3(Sample(_clut, index * 3), Sample(_clut, index * 3 + 1), Sample(_clut, index * 3 + 2));
        }
        float x, y, z;
        if (_final == null)
        {
            x = Curve(_outputCurves, _output, pcs.X);
            y = Curve(_outputCurves + _size * _output, _output, pcs.Y);
            z = Curve(_outputCurves + 2 * _size * _output, _output, pcs.Z);
        }
        else
        {
            if (_matrix is { } m && _middle != null)
            {
                float a=Stage(_middle[0],pcs.X), b=Stage(_middle[1],pcs.Y), c=Stage(_middle[2],pcs.Z);
                pcs=new Vector3(m[0]*a+m[1]*b+m[2]*c+m[9],m[3]*a+m[4]*b+m[5]*c+m[10],m[6]*a+m[7]*b+m[8]*c+m[11]);
            }
            x=Stage(_final[0],pcs.X); y=Stage(_final[1],pcs.Y); z=Stage(_final[2],pcs.Z);
        }
        if (_lab)
        {
            float scale = _legacyLab ? 65535f / 65280 : 1;
            float fy = (100 * x * scale + 16) / 116;
            float fx = fy + (255 * y * scale - 128) / 500;
            float fz = fy - (255 * z * scale - 128) / 200;
            static float Inverse(float t) => t > 6f / 29 ? t * t * t : (t - 16f / 116) * 108f / 841;
            x = .9642f * Inverse(fx); y = Inverse(fy); z = .8249f * Inverse(fz);
        }
        else { float scale = _final == null && _size == 1 ? 255f / 128 : 65535f / 32768; x *= scale; y *= scale; z *= scale; }
        return PdfRgbProfile.Encode(3.1338561f * x - 1.6168667f * y - .4906146f * z) << 16 |
               PdfRgbProfile.Encode(-.9787684f * x + 1.9161415f * y + .0334540f * z) << 8 |
               PdfRgbProfile.Encode(.0719453f * x - .2289914f * y + 1.4052427f * z);

        static float Stage(ReadOnlyMemory<byte> curve,float input)
        {
            double value = PdfRgbProfile.Curve(curve.Span,Math.Clamp(input,0,1));
            if (!double.IsFinite(value)) throw new InvalidDataException("Invalid ICC curve output.");
            return (float)Math.Clamp(value,0,1);
        }
    }
}
