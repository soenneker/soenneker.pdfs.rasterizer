namespace Soenneker.Pdfs.Rasterizer;

internal readonly record struct PdfTextStyle(string? Font, float Size, float Leading, float CharacterSpacing, float WordSpacing, float HorizontalScale, float Rise, int Mode = 0);
