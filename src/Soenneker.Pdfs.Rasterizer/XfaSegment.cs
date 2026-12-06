namespace Soenneker.Pdfs.Rasterizer;

internal sealed record XfaSegment(float X, float Y, float Dx, float Dy, int Color, float Thickness) : XfaMark(X, Y);
