namespace Soenneker.Pdfs.Rasterizer;

internal sealed record XfaRectangle(float X, float Y, float Width, float Height, int? Fill, int Stroke, float Thickness)
    : XfaMark(X, Y);
