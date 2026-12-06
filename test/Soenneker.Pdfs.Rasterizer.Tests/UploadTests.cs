using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Rasterizer.Tests;

public sealed class UploadTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".pdf"));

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

    private static void RequireInvalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Expected a document limit or format error.");
    }
}
