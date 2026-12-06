using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class Jbig2Integer(MqDecoder decoder)
{
    private readonly byte[] _contexts = new byte[512];

    internal int? Read()
    {
        int previous = 1;
        int Bit()
        {
            int bit = decoder.Bit(ref _contexts[previous]);
            previous = previous < 256 ? previous * 2 + bit : 256 | ((previous * 2 + bit) & 255);
            return bit;
        }
        bool negative = Bit() != 0;
        int bits = 2, offset = 0;
        if (Bit() != 0)
        {
            bits = 4; offset = 4;
            if (Bit() != 0)
            {
                bits = 6; offset = 20;
                if (Bit() != 0)
                {
                    bits = 8; offset = 84;
                    if (Bit() != 0) { bits = 12; offset = 340; if (Bit() != 0) { bits = 32; offset = 4436; } }
                }
            }
        }
        long value = 0;
        for (int i = 0; i < bits; i++) value = value * 2 + Bit();
        value += offset;
        if (negative && value == 0) return null;
        return checked((int)(negative ? -value : value));
    }

    internal int Required() => Read() ?? throw new InvalidDataException("Unexpected JBIG2 out-of-band integer.");
}
