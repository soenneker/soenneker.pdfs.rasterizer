using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Rasterizer.Tests;

public sealed class UploadTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".pdf"));

    [Test]
    public void OversizedPreviewFitsThePixelBudgetAndReportsTheChange()
    {
        using var stream = new MemoryStream(Sample("color-overlap"));
        var pdf = new PdfRasterizer(stream, new PdfRasterizerLimits { MaxPixels = 96 * 64 });
        var original = pdf.RenderPagePreview(0, 72);
        var fitted = pdf.RenderPagePreview(0, 7200);
        if (original.ReducedPageSize || !fitted.ReducedPageSize || fitted.Image is not { Width: 96, Height: 64 } image ||
            !image.Pixels.Span.SequenceEqual(original.Image!.Pixels.Span))
            throw new Exception("Expected a correctly scaled preview inside the original pixel budget.");
        RequireInvalid(() => pdf.RenderPage(0, 7200));
    }

    [Test]
    public void IntersectedPathMaskKeepsItsOriginAndFineStrokesCoverBothRows()
    {
        using var input = new MemoryStream(Sample("fine-stroke-clip"));
        var page = new PdfRasterizer(input).RenderPage();
        byte Channel(int x, int y, int channel) => page.Pixels.Span[(y * page.Width + x) * 3 + channel];
        if (Channel(35, 38, 0) != 255 || Channel(35, 38, 1) != 0 || Channel(50, 29, 1) != 255 ||
            Channel(35, 43, 1) != 255) throw new Exception("Incorrect intersection of a triangle and an offset rectangle.");
        for (int y = 51; y <= 52; y++)
            if (Channel(30, y, 0) is < 215 or > 230) throw new Exception("Expected fractional coverage of both rows.");
    }

    [Test]
    public void PrintGraphicsStatePreservesInlineImageAndFollowingDrawing()
    {
        using var input = new MemoryStream(Sample("print-state-inline-image"));
        var image = new PdfRasterizer(input).RenderPage(0, 72);
        var row = image.Pixels.Span.Slice(55 * image.Width * 3, image.Width * 3);
        if (!row.Slice(8 * 3, 3).SequenceEqual(new byte[] { 255, 0, 0 }) ||
            !row.Slice(20 * 3, 3).SequenceEqual(new byte[] { 255, 255, 255 }) ||
            !row.Slice(32 * 3, 3).SequenceEqual(new byte[] { 0, 0, 0 }))
            throw new Exception("Expected a red inline image, white gap and black rectangle.");
    }

    [Test]
    public async Task OpenAsyncHonorsExactByteAndPixelBoundaries()
    {
        byte[] data = Sample("color-overlap");
        var limits = new PdfRasterizerLimits { MaxInputBytes = data.Length, MaxPixels = 96 * 64 };
        using var input = new MemoryStream(data);
        var pdf = await PdfRasterizer.OpenAsync(input, limits);
        if (!input.CanRead || pdf.RenderPage().Pixels.Length != 96 * 64 * 3) throw new Exception("Invalid exact-limit render.");
        RequireInvalid(() => pdf.RenderAntialiasedPage());
        input.Position = 0;
        try { await PdfRasterizer.OpenAsync(input, limits with { MaxInputBytes = data.Length - 1 }); }
        catch (InvalidDataException) { return; }
        throw new Exception("Expected asynchronous input size rejection.");
    }

    [Test]
    public async Task OpeningHonorsCallerCancellationAndStreamOwnership()
    {
        var token = new CancellationToken(true);
        using var stream = new MemoryStream(Sample("blank"));
        try { _ = new PdfRasterizer(stream, new PdfRasterizerLimits(), token); throw new Exception("Expected cancellation."); }
        catch (OperationCanceledException e) when (e.CancellationToken == token) { }
        try { await PdfRasterizer.OpenAsync(stream, cancellationToken: token); throw new Exception("Expected cancellation."); }
        catch (OperationCanceledException e) when (e.CancellationToken == token) { }
        if (!stream.CanRead || stream.Position != 0) throw new Exception("Canceled open consumed or closed caller stream.");
    }

    [Test]
    public void OpeningTokenDoesNotCancelLaterRenders()
    {
        using var cts = new CancellationTokenSource();
        using var stream = new MemoryStream(Sample("nested-pages"));
        var pdf = new PdfRasterizer(stream, new PdfRasterizerLimits { MaxPages = 2 }, cts.Token);
        cts.Cancel();
        if (pdf.PageCount != 2 || pdf.RenderPage(1).Width != 96) throw new Exception("Expected independent render.");
    }

    [Test]
    public void RejectsOverBudgetInputsBeforeReturningAnImage()
    {
        var data = Sample("nested-pages");
        void Open(PdfRasterizerLimits limits)
        {
            using var input = new MemoryStream(data);
            _ = new PdfRasterizer(input, limits);
        }
        RequireInvalid(() => Open(new() { MaxPages = 1 }));
        RequireInvalid(() => Open(new() { MaxParsedValues = 1 }));
        RequireInvalid(() => Open(new() { MaxInputBytes = data.Length - 1 }));
        using var stream = new MemoryStream(Sample("flate-stream"));
        var pdf = new PdfRasterizer(stream, new PdfRasterizerLimits { MaxDecodedBytes = 1 });
        RequireInvalid(() => pdf.RenderPage());
        RequireInvalid(() => pdf.RenderPage());
    }

    [Test]
    public void MalformedUploadSweepReturnsOnlyDocumentedInputErrors()
    {
        var random = new Random(15391);
        var limits = new PdfRasterizerLimits { MaxPages = 8, MaxPixels = 200000, MaxDecodedBytes = 2 * 1024 * 1024, MaxParsedValues = 20000 };
        foreach (string name in new[] { "indexed-string", "nested-pages-objstm", "jpeg-rgb-progressive", "reportlab-invoice", "hybrid-xref", "jpx-wavelet", "jpx-lossy", "jpx-blocks",
                     "reportlab-embedded-cff", "reportlab-cid-cff", "reportlab-vertical", "icc-cmyk-lut",
                     "jbig2-mmr", "jbig2-arith-0", "tiling-pattern-2", "mesh-4", "blend-isolated-group" })
        {
            byte[] clean = Sample(name);
            for (int i = 0; i < 64; i++)
            {
                byte[] data = (byte[])clean.Clone();
                int length = i % 4 == 0 ? random.Next(data.Length) : data.Length;
                data[random.Next(data.Length)] ^= (byte)(1 << random.Next(8));
                using var input = new MemoryStream(data, 0, length, false);
                try
                {
                    var pdf = new PdfRasterizer(input, limits);
                    for (int page = 0; page < pdf.PageCount; page++) pdf.RenderPage(page);
                }
                catch (InvalidDataException) { }
                catch (NotSupportedException) { }
            }
        }
    }

    [Test]
    public void RectangularClipsDoNotConsumeAFullPageOfDrawingWork()
    {
        using var stream = new MemoryStream(Sample("rectangular-clip-budget"));
        var pdf = new PdfRasterizer(stream, new PdfRasterizerLimits { MaxDrawingWork = 50_000 });
        if (pdf.RenderAntialiasedPage(samplesPerAxis: 3).Width != 96)
            throw new Exception("Unexpected page width.");
    }

    [Test]
    public void PreviewHonorsCallerDrawingLimit()
    {
        using var input = new MemoryStream(Sample("color-overlap"));
        var pdf = new PdfRasterizer(input, new PdfRasterizerLimits { MaxDrawingWork = 1 });
        var result = pdf.RenderPagePreview();
        if (result.Image != null || result.Failure?.Contains("complexity limit", StringComparison.Ordinal) != true)
            throw new Exception("Expected the caller's drawing budget to stop the preview.");
        RequireInvalid(() => pdf.RenderPage());
    }

    [Test]
    public void ConcurrentPagePreviewsHaveIndependentDiagnostics()
    {
        using var input = new MemoryStream(Sample("preview-substitute-serif"));
        var pdf = new PdfRasterizer(input);
        var first = pdf.RenderPagePreview();
        var expected = first.Image ?? throw new Exception(first.Failure);
        Parallel.For(0, 16, _ =>
        {
            var result = pdf.RenderPagePreview();
            if (result.Image == null || !result.Image.Pixels.Span.SequenceEqual(expected.Pixels.Span) ||
                ReferenceEquals(result.FontSubstitutions, first.FontSubstitutions) ||
                result.FontSubstitutions["/AbsentFace"] != "/Times-Italic")
                throw new Exception("Concurrent preview results differ.");
        });
    }

    [Test, Arguments("color-overlap"), Arguments("rotate-90"), Arguments("crop-offset")]
    public async Task FittedPagesPreserveOrientationAndUploadOwnership(string name)
    {
        byte[] data = Sample(name);
        using var stream = new MemoryStream();
        stream.WriteByte(0);
        stream.Write(data);
        stream.Position = 1;
        var pdf = await PdfRasterizer.OpenAsync(stream);
        Array.Clear(stream.GetBuffer());
        var expected = pdf.RenderPage(dpi: 144);
        var fitted = pdf.RenderPageToSize(0, Math.Max(expected.Width, expected.Height));
        if (fitted.Width != expected.Width || fitted.Height != expected.Height ||
            !expected.Pixels.Span.SequenceEqual(fitted.Pixels.Span))
            throw new Exception("Fitted image differs from the reference DPI render.");
        var small = pdf.RenderPageToSize(0, 17);
        if (Math.Max(small.Width, small.Height) != 17) throw new Exception("Incorrect fitted dimensions.");
        RequireInvalid(() => pdf.RenderPageToSize(0, 100_000));
    }

    [Test, Arguments("inline-raw-rgb"), Arguments("jbig2-mmr"), Arguments("jpeg-rgb-progressive")]
    public void EmbeddedImageLimitAppliesEvenToThumbnailOutput(string name)
    {
        using var stream = new MemoryStream(Sample(name));
        var pdf = new PdfRasterizer(stream, new PdfRasterizerLimits { MaxImagePixels = 1 });
        try { pdf.RenderPageToSize(0, 1); }
        catch (InvalidDataException error) when (error.Message.Contains("image pixel limit", StringComparison.Ordinal)) { return; }
        throw new Exception("Expected the source image limit before thumbnail rendering.");
    }

    [Test]
    public async Task NonSeekableUploadsHonorTheExactByteLimit()
    {
        byte[] data = Sample("color-overlap");
        using var compressed = new MemoryStream();
        using (var encoder = new BrotliStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            encoder.Write(data);

        var limits = new PdfRasterizerLimits { MaxInputBytes = data.Length };
        compressed.Position = 0;
        using (var input = new BrotliStream(compressed, CompressionMode.Decompress, leaveOpen: true))
        {
            var pdf = await PdfRasterizer.OpenAsync(input, limits);
            if (pdf.RenderPage().Width != 96 || !input.CanRead) throw new Exception("Invalid streamed upload.");
        }
        compressed.Position = 0;
        using var oversized = new BrotliStream(compressed, CompressionMode.Decompress);
        try { await PdfRasterizer.OpenAsync(oversized, limits with { MaxInputBytes = data.Length - 1 }); }
        catch (InvalidDataException) { return; }
        throw new Exception("Expected rejection of a streamed upload one byte above the limit.");
    }

    private static void RequireInvalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Expected a document limit or format error.");
    }
}
