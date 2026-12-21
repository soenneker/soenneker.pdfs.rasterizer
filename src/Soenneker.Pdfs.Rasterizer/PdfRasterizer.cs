using System;
using System.Collections.Generic;
using System.Buffers;
using System.IO;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Rasterizer;

/// <summary>Opens a PDF and rasterizes supported graphical page content into RGB images.</summary>
public sealed class PdfRasterizer
{
    private static readonly PdfRasterizerLimits DefaultLimits = new();
    private readonly PdfDocument _document;

    /// <summary>Reads a PDF from the current stream position. The caller retains ownership of the stream.</summary>
    public PdfRasterizer(Stream input) : this(input, DefaultLimits) { }

    /// <summary>Opens a document with explicit resource ceilings and cooperative cancellation.</summary>
    public PdfRasterizer(Stream input, PdfRasterizerLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        using var bytes = CreateInputBuffer(input, limits, cancellationToken);
        PdfDocument.CopyBounded(input, bytes, cancellationToken, limits.MaxInputBytes);
        _document = Parse(bytes, limits, cancellationToken);
    }

    private PdfRasterizer(PdfDocument document) => _document = document;

    /// <summary>Reads an upload asynchronously with bounded buffering. The caller owns the input stream.</summary>
    public static async Task<PdfRasterizer> OpenAsync(Stream input, PdfRasterizerLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        limits ??= DefaultLimits;
        limits.Validate();
        using var bytes = CreateInputBuffer(input, limits, cancellationToken);
        // A seekable stream normally fits the preallocated document buffer exactly.
        // Read into it directly, then probe for EOF in case the reported length changed.
        int capacity = bytes.Capacity;
        if (capacity > 0)
        {
            bytes.SetLength(capacity);
            int read = 0;
            var storage = bytes.GetBuffer();
            while (read < capacity)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = await input.ReadAsync(storage.AsMemory(read, Math.Min(81920, capacity - read)), cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                read += count;
            }
            bytes.SetLength(read);
            bytes.Position = read;
            if (read < capacity) return new PdfRasterizer(Parse(bytes, limits, cancellationToken));
        }
        int bufferSize = (int)Math.Min(capacity > 0 ? 4096 : 81920, limits.MaxInputBytes - bytes.Length + 1);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length,
                       limits.MaxInputBytes - bytes.Length + 1)), cancellationToken).ConfigureAwait(false)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (bytes.Length + count > limits.MaxInputBytes) throw new InvalidDataException("PDF input exceeds the byte limit.");
                bytes.Write(buffer, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return new PdfRasterizer(Parse(bytes, limits, cancellationToken));
    }

    private static MemoryStream CreateInputBuffer(Stream input, PdfRasterizerLimits limits, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!input.CanSeek) return new MemoryStream();
        long remaining = input.Length - input.Position;
        if (remaining > limits.MaxInputBytes) throw new InvalidDataException("PDF input exceeds the byte limit.");
        return new MemoryStream((int)Math.Max(0, remaining));
    }

    private static PdfDocument Parse(MemoryStream bytes, PdfRasterizerLimits limits, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try { return new PdfDocument(bytes.Capacity == bytes.Length ? bytes.GetBuffer() : bytes.ToArray(), limits, cancellation); }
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

    /// <summary>Renders a zero-based page at the requested dots per inch with antialiased filled text.</summary>
    /// <exception cref="NotSupportedException">The page uses a feature outside the supported PDF subset.</exception>
    public RasterImage RenderPage(int pageIndex = 0, int dpi = 72, CancellationToken cancellationToken = default) =>
        RenderPageCore(pageIndex, dpi, true, cancellationToken);

    private RasterImage RenderPageCore(int pageIndex, int dpi, bool antialiasText, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dpi);
        cancellationToken.ThrowIfCancellationRequested();
        try { return new PageRenderer(_document.ForRender(cancellationToken), cancellationToken, antialiasText).Render(pageIndex, dpi); }
        catch (Exception error) when (IsSyntaxError(error)) { throw new InvalidDataException("Invalid PDF page.", error); }
    }

    /// <summary>Renders a zero-based page with its longest edge at the requested pixel length, preserving aspect ratio.
    /// The page crop, rotation and configured pixel ceiling apply.</summary>
    public RasterImage RenderPageToSize(int pageIndex, int longestEdgePixels, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(longestEdgePixels);
        cancellationToken.ThrowIfCancellationRequested();
        try { return new PageRenderer(_document.ForRender(cancellationToken), cancellationToken).Render(pageIndex, 72, longestEdgePixels); }
        catch (Exception error) when (IsSyntaxError(error)) { throw new InvalidDataException("Invalid PDF page.", error); }
    }

    /// <summary>Previews one page, reporting substitutions, color approximations and page-level failures.
    /// If the requested raster exceeds the pixel ceiling, the preview fits within that ceiling and a 2048-pixel longest edge.
    /// Cancellation and invalid arguments propagate to the caller.</summary>
    public PdfPagePreview RenderPagePreview(int pageIndex = 0, int dpi = 72, CancellationToken cancellationToken = default) =>
        RenderPagePreviewCore(pageIndex, dpi, 1, true, cancellationToken);

    /// <summary>Previews a page with one to four samples per pixel axis. Oversized intermediate rasters are fitted to
    /// the pixel ceiling and a 2048-pixel longest edge before downsampling. Inspect ReducedPageSize on the result.</summary>
    public PdfPagePreview RenderPagePreview(int pageIndex, int dpi, int samplesPerAxis, CancellationToken cancellationToken = default) =>
        RenderPagePreviewCore(pageIndex, dpi, samplesPerAxis, false, cancellationToken);

    private PdfPagePreview RenderPagePreviewCore(int pageIndex, int dpi, int samplesPerAxis, bool antialiasText, CancellationToken cancellationToken)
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
            var renderer = new PageRenderer(document, cancellationToken, antialiasText);
            var image = renderer.Render(pageIndex, dpi * samplesPerAxis, fitPreview: true);
            if (samplesPerAxis > 1) image = image.Downsample(samplesPerAxis, cancellationToken);
            return new PdfPagePreview(pageIndex, image, null, diagnostics, renderer.ReducedPageSize, renderer.UsesRgbGroupApproximation);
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
        var image = RenderPageCore(pageIndex, dpi * samplesPerAxis, false, cancellationToken);
        return samplesPerAxis == 1 ? image : image.Downsample(samplesPerAxis, cancellationToken);
    }

    private static bool IsSyntaxError(Exception error) => error is FormatException or OverflowException or InvalidCastException
        or System.Collections.Generic.KeyNotFoundException or ArgumentException or IndexOutOfRangeException or EndOfStreamException;
}
