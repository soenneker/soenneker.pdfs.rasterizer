using System;
using System.Collections.Generic;
using System.IO;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Rasterizer;

/// <summary>Opens a PDF and rasterizes supported graphical page content into RGB images.</summary>
public sealed class PdfRasterizer
{
    private readonly PdfDocument _document;

    /// <summary>Reads a PDF from the current stream position. The caller retains ownership of the stream.</summary>
    public PdfRasterizer(Stream input) : this(input, new PdfRasterizerLimits()) { }

    /// <summary>Opens a document with explicit resource ceilings and cooperative cancellation.</summary>
    public PdfRasterizer(Stream input, PdfRasterizerLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        using var bytes = new MemoryStream();
        PdfDocument.CopyBounded(input, bytes, cancellationToken, limits.MaxInputBytes);
        _document = Parse(bytes, limits, cancellationToken);
    }

    private PdfRasterizer(PdfDocument document) => _document = document;

    /// <summary>Reads an upload asynchronously with bounded buffering. The caller owns the input stream.</summary>
    public static async Task<PdfRasterizer> OpenAsync(Stream input, PdfRasterizerLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        limits ??= new PdfRasterizerLimits();
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        using var bytes = new MemoryStream();
        var buffer = new byte[Math.Min(81920, limits.MaxInputBytes + 1)];
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes.Length + count > limits.MaxInputBytes) throw new InvalidDataException("PDF input exceeds the byte limit.");
            bytes.Write(buffer, 0, count);
        }
        return new PdfRasterizer(Parse(bytes, limits, cancellationToken));
    }

    private static PdfDocument Parse(MemoryStream bytes, PdfRasterizerLimits limits, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try { return new PdfDocument(bytes.ToArray(), limits, cancellation); }
        catch (Exception error) when (IsSyntaxError(error)) { throw new InvalidDataException("Invalid PDF structure.", error); }
    }

    /// <summary>Returns a view of the same document with optional-content visibility evaluated for the supplied viewing conditions.</summary>
    public PdfRasterizer WithLayerView(PdfLayerView view,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (!(view.Zoom>0) || !double.IsFinite(view.Zoom)) throw new ArgumentOutOfRangeException(nameof(view));
        cancellationToken.ThrowIfCancellationRequested();
        try { return new PdfRasterizer(_document.WithLayerView(view,cancellationToken)); }
        catch (Exception error) when (IsSyntaxError(error)) { throw new InvalidDataException("Invalid PDF layer settings.",error); }
    }

    /// <summary>Returns a view that uses the supplied TrueType font for an unembedded font with the given PDF BaseFont name.
    /// The name is case-sensitive and may include the leading slash. The input bytes are copied.</summary>
    public PdfRasterizer WithTrueTypeFont(string baseFontName, ReadOnlySpan<byte> fontData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseFontName);
        string name = baseFontName.StartsWith('/') ? baseFontName : "/" + baseFontName;
        if (name.Length == 1) throw new ArgumentException("Expected a PDF font name.", nameof(baseFontName));
        if (fontData.IsEmpty || fontData.Length > _document.Limits.MaxInputBytes)
            throw new ArgumentOutOfRangeException(nameof(fontData));
        return new PdfRasterizer(_document.WithTrueTypeFont(name, fontData.ToArray()));
    }

    public int PageCount => _document.Count;

    /// <summary>Renders one independent image per page in document order. Each page is rendered when the sequence advances.</summary>
    public IEnumerable<RasterImage> Render(int dpi = 72, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dpi);
        cancellationToken.ThrowIfCancellationRequested();
        return Pages();

        IEnumerable<RasterImage> Pages()
        {
            for (int pageIndex = 0; pageIndex < PageCount; pageIndex++)
                yield return RenderPage(pageIndex, dpi, cancellationToken);
        }
    }

    /// <summary>Renders a zero-based page at the requested dots per inch.</summary>
    /// <exception cref="NotSupportedException">The page uses a feature outside the supported PDF subset.</exception>
    public RasterImage RenderPage(int pageIndex = 0, int dpi = 72, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dpi);
        cancellationToken.ThrowIfCancellationRequested();
        try { return new PageRenderer(_document.ForRender(cancellationToken), cancellationToken).Render(pageIndex, dpi); }
        catch (Exception error) when (IsSyntaxError(error)) { throw new InvalidDataException("Invalid PDF page.", error); }
    }

    /// <summary>Previews one page, reporting substitutions and page-level failures. Cancellation and invalid arguments propagate to the caller.</summary>
    public PdfPagePreview RenderPagePreview(int pageIndex = 0, int dpi = 72, CancellationToken cancellationToken = default) =>
        RenderPagePreview(pageIndex, dpi, 1, cancellationToken);

    /// <summary>Previews a page with one to four samples per pixel axis. Resource ceilings apply to the intermediate raster.</summary>
    public PdfPagePreview RenderPagePreview(int pageIndex, int dpi, int samplesPerAxis, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(samplesPerAxis, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(samplesPerAxis, 4);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dpi, int.MaxValue / samplesPerAxis);
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dpi);
        cancellationToken.ThrowIfCancellationRequested();
        var substitutions = new Dictionary<string, string>(StringComparer.Ordinal);
        var diagnostics = new ReadOnlyDictionary<string, string>(substitutions);
        try
        {
            var document = _document.ForRender(cancellationToken, substitutions);
            var image = new PageRenderer(document, cancellationToken).Render(pageIndex, dpi * samplesPerAxis);
            if (samplesPerAxis > 1) image = image.Downsample(samplesPerAxis, cancellationToken);
            return new PdfPagePreview(pageIndex, image, null, diagnostics);
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException || IsSyntaxError(error))
        {
            return new PdfPagePreview(pageIndex, null, error.Message, diagnostics);
        }
    }

    /// <summary>Renders at the requested DPI with one, two, three, or four samples per pixel axis.
    /// The pixel limit also applies to the intermediate supersampled image.</summary>
    public RasterImage RenderAntialiasedPage(int pageIndex = 0, int dpi = 72, int samplesPerAxis = 2, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(samplesPerAxis, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(samplesPerAxis, 4);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dpi);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dpi, int.MaxValue / samplesPerAxis);
        var image = RenderPage(pageIndex, dpi * samplesPerAxis, cancellationToken);
        return samplesPerAxis == 1 ? image : image.Downsample(samplesPerAxis, cancellationToken);
    }

    private static bool IsSyntaxError(Exception error) => error is FormatException or OverflowException or InvalidCastException
        or System.Collections.Generic.KeyNotFoundException or ArgumentException or IndexOutOfRangeException or EndOfStreamException;
}
