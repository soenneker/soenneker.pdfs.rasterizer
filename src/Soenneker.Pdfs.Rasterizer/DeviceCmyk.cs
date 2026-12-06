namespace Soenneker.Pdfs.Rasterizer;

// Multiplicative device preview when no CMYK output profile is applied.
internal static class DeviceCmyk
{
    internal static int ToRgb(int cyan, int magenta, int yellow, int black)
    {
        int light = 255 - black;
        int red = ((255 - cyan) * light + 127) / 255;
        int green = ((255 - magenta) * light + 127) / 255;
        int blue = ((255 - yellow) * light + 127) / 255;
        return red << 16 | green << 8 | blue;
    }
}
