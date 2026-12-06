using System;

namespace Soenneker.Pdfs.Rasterizer;

// Bounds are half-open device pixel coordinates. A complex path additionally
// carries a mask, which intersections share without changing its origin.
internal sealed class PdfClip(int left, int top, int right, int bottom, byte[]? mask = null,
    int maskLeft = 0, int maskTop = 0, int maskWidth = 0)
{
    internal int Left { get; } = left;
    internal int Top { get; } = top;
    internal int Right { get; } = right;
    internal int Bottom { get; } = bottom;
    internal byte[]? Mask { get; } = mask;

    internal bool Contains(int x, int y, int stride) =>
        x >= Left && x < Right && y >= Top && y < Bottom && (Mask == null || Mask[Index(x, y, stride)] != 0);

    internal int Index(int x, int y, int stride) => (y - maskTop) * (maskWidth == 0 ? stride : maskWidth) + x - maskLeft;

    internal PdfClip? LocalMask(int parentStride) => Mask == null ? null :
        new PdfClip(0, 0, Right - Left, Bottom - Top, Mask, maskLeft - Left, maskTop - Top, maskWidth == 0 ? parentStride : maskWidth);

    internal PdfClip Intersect(int x0, int y0, int x1, int y1)
    {
        x0 = Math.Max(Left, x0);
        y0 = Math.Max(Top, y0);
        return new PdfClip(x0, y0, Math.Max(x0, Math.Min(Right, x1)), Math.Max(y0, Math.Min(Bottom, y1)), Mask, maskLeft, maskTop, maskWidth);
    }
}
