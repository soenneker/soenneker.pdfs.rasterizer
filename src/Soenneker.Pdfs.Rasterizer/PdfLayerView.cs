namespace Soenneker.Pdfs.Rasterizer;

/// <summary>Viewing conditions used by a PDF to select the visible optional-content groups.</summary>
public sealed record PdfLayerView
{
    /// <summary>Document magnification used for layer visibility. One represents the nominal view and is independent of output DPI.</summary>
    public double Zoom { get; init; } = 1;
    /// <summary>Language tag, such as en-US. An unspecified language preserves the configured layer state.</summary>
    public string? Language { get; init; }
    /// <summary>Display name for layers addressed to an individual user.</summary>
    public string? UserName { get; init; }
    /// <summary>Title for layers addressed to a role.</summary>
    public string? Title { get; init; }
    /// <summary>Organization for layers addressed to a company or group.</summary>
    public string? Organization { get; init; }
}
