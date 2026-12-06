using System.Collections.Generic;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed record JpxPrecinct(int Resolution, int Component, long X, long Y)
{
    internal List<JpxPacketBand> Bands { get; } = [];
}
