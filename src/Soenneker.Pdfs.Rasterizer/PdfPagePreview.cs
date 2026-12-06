using System.Collections.Generic;

namespace Soenneker.Pdfs.Rasterizer;

/// <summary>The outcome of one page preview. An unavailable page has a failure message and no image.</summary>
public sealed class PdfPagePreview
{
    internal PdfPagePreview(int pageIndex, RasterImage? image, string? failure, IReadOnlyDictionary<string, string> substitutions)
    {
        PageIndex = pageIndex;
        Image = image;
        Failure = failure;
        FontSubstitutions = substitutions;
    }

    /// <summary>The zero-based page index in the source document.</summary>
    public int PageIndex { get; }
    /// <summary>The rasterized image when the page was rendered.</summary>
    public RasterImage? Image { get; }
    /// <summary>The diagnostic reason the renderer could not produce the preview.</summary>
    public string? Failure { get; }
    /// <summary>Unembedded font names and the bundled replacements selected for this page.</summary>
    public IReadOnlyDictionary<string, string> FontSubstitutions { get; }
}
