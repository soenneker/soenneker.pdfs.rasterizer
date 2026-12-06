using System;

namespace Soenneker.Pdfs.Rasterizer;

// Bounds are half-open device pixel coordinates. A complex path additionally
// carries a full-size mask, which rectangular intersections can share.
internal sealed class PdfClip(int left, int top, int right, int bottom, byte[]? mask = null)
{
    internal int Left { get; } = left;
    internal int Top { get; } = top;
    internal int Right { get; } = right;
    internal int Bottom { get; } = bottom;
    internal byte[]? Mask { get; } = mask;

    internal bool Contains(int x, int y, int stride) =>
        x >= Left && x < Right && y >= Top && y < Bottom && (Mask == null || Mask[y * stride + x] != 0);

    internal PdfClip Intersect(int x0, int y0, int x1, int y1)
    {
        x0 = Math.Max(Left, x0);
        y0 = Math.Max(Top, y0);
        return new PdfClip(x0, y0, Math.Max(x0, Math.Min(Right, x1)), Math.Max(y0, Math.Min(Bottom, y1)), Mask);
    }
}
