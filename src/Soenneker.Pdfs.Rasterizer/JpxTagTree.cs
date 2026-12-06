using System;
using System.Collections.Generic;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxTagTree
{
    private readonly List<(int Width, int[] Low, bool[] Known)> _levels = [];
    internal JpxTagTree(int columns, int rows)
    {
        while (true)
        {
            int length = checked(columns * rows);
            _levels.Add((columns, new int[length], new bool[length]));
            if (length == 1) break;
            columns = (columns + 1) / 2; rows = (rows + 1) / 2;
        }
    }

    internal int Read(JpxPacketReader reader, int x, int y, int threshold)
    {
        int low = 0;
        for (int i = _levels.Count - 1; i >= 0; i--)
        {
            var level = _levels[i];
            int index = (x >> i) + (y >> i) * level.Width;
            low = Math.Max(low, level.Low[index]);
            while (low < threshold && !level.Known[index])
            {
                if (reader.Bits(1) == 1) level.Known[index] = true;
                else low++;
            }
            level.Low[index] = low;
            if (low >= threshold) return low;
        }
        return low;
    }
}
