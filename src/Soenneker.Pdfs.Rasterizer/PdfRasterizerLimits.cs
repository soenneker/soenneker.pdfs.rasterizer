using System;

namespace Soenneker.Pdfs.Rasterizer;

/// <summary>Per-document and per-render ceilings. Defaults can be lowered for customer upload workloads.</summary>
public sealed record PdfRasterizerLimits
{
    /// <summary>Maximum bytes read from the current position of the input stream.</summary>
    public int MaxInputBytes { get; init; } = 64 * 1024 * 1024;
    /// <summary>Maximum page count accepted when opening the document.</summary>
    public int MaxPages { get; init; } = 25_000;
    /// <summary>Maximum pixel count per render, including the supersampled image for antialiasing.</summary>
    public int MaxPixels { get; init; } = 16_777_216;
    /// <summary>Maximum source pixels in one embedded image or mask, independent of the rendered page size. Individual codecs may have lower limits.</summary>
    public int MaxImagePixels { get; init; } = 64 * 1024 * 1024;
    /// <summary>Total decoded stream bytes during opening or during a single page render.</summary>
    public int MaxDecodedBytes { get; init; } = 128 * 1024 * 1024;
    /// <summary>Maximum number of parsed values during opening or during a single page render, including repeated references.</summary>
    public int MaxParsedValues { get; init; } = 2_000_000;

    /// <summary>Maximum drawing work per page. The renderer charges for operations, path complexity and affected pixels.</summary>
    public int MaxDrawingWork { get; init; } = 100_000_000;

    internal void Validate()
    {
        Check(MaxDrawingWork, 100_000_000, nameof(MaxDrawingWork));
        Check(MaxInputBytes, 64 * 1024 * 1024, nameof(MaxInputBytes));
        Check(MaxPages, 25_000, nameof(MaxPages));
        Check(MaxImagePixels, 64 * 1024 * 1024, nameof(MaxImagePixels));
        Check(MaxPixels, 16_777_216, nameof(MaxPixels));
        Check(MaxDecodedBytes, 128 * 1024 * 1024, nameof(MaxDecodedBytes));
        Check(MaxParsedValues, 2_000_000, nameof(MaxParsedValues));
    }

    private static void Check(int value, int maximum, string name)
    {
        if (value < 1 || value > maximum) throw new ArgumentOutOfRangeException(name, value, $"Expected a value between 1 and {maximum}.");
    }
}
