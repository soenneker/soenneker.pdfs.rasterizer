namespace Soenneker.Pdfs.Rasterizer;

internal readonly record struct PdfStrokeStyle(int Color, float Width, int Cap, int Join, float MiterLimit, float[]? Dash = null, float Phase = 0);
