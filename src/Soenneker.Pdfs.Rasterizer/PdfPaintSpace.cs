namespace Soenneker.Pdfs.Rasterizer;

internal readonly record struct PdfPaintSpace(int Channels, PdfRgbProfile? Profile = null, bool IsPattern = false, object? Pattern = null);
