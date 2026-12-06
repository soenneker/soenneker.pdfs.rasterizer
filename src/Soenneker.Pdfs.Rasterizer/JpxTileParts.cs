using System;
using System.Collections.Generic;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxTileParts(JpxDecoder decoder)
{
    internal JpxDecoder Decoder => decoder;
    internal List<ReadOnlyMemory<byte>> Packets { get; } = [];
    internal int Expected { get; set; }
}
