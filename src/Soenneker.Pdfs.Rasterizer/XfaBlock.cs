using System;
using System.Collections.Generic;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class XfaBlock
{
    internal float Height { get; set; }
    internal List<XfaMark> Marks { get; } = [];

    internal void Place(XfaBlock block, float x, float y)
    {
        Height = Math.Max(Height, y + block.Height);
        foreach (var line in block.Marks)
            Marks.Add(line with { X = line.X + x, Y = line.Y + y });
    }
}
