namespace Soenneker.Pdfs.Rasterizer;

internal readonly record struct PdfPaintSpace(int Channels, PdfRgbProfile? Profile = null, bool IsPattern = false, object? Pattern = null, PdfTintSpace? Tint=null, PdfCalibratedColor? Calibrated=null, int[]? Palette=null);
