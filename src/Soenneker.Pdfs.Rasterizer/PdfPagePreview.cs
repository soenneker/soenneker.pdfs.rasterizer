using System.Collections.Generic;

namespace Soenneker.Pdfs.Rasterizer;

/// <summary>The outcome of one page preview. An unavailable page has a failure message and no image.</summary>
public sealed class PdfPagePreview
{
    internal PdfPagePreview(int pageIndex, RasterImage? image, string? failure, IReadOnlyDictionary<string, string> substitutions,
        bool reducedPageSize = false, bool usesRgbGroupApproximation = false)
    {
        PageIndex = pageIndex;
        Image = image;
        Failure = failure;
        FontSubstitutions = substitutions;
        ReducedPageSize = reducedPageSize;
        UsesRgbGroupApproximation = usesRgbGroupApproximation;
    }

    /// <summary>The zero-based page index in the source document.</summary>
    public int PageIndex { get; }
    /// <summary>The rasterized image when the page was rendered.</summary>
    public RasterImage? Image { get; }
    /// <summary>The diagnostic reason the renderer could not produce the preview.</summary>
    public string? Failure { get; }
    /// <summary>Unembedded font names and the bundled replacements selected for this page.</summary>
    public IReadOnlyDictionary<string, string> FontSubstitutions { get; }
    /// <summary>True when the requested DPI exceeded the pixel limit and the preview was scaled to fit.</summary>
    public bool ReducedPageSize { get; }
    /// <summary>True when a transparency group used the display RGB blending space in place of its declared color space.</summary>
    public bool UsesRgbGroupApproximation { get; }
}
