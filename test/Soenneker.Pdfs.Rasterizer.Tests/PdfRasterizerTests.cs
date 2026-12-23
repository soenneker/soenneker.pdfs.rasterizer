using Soenneker.Utils.MemoryStream;
using Microsoft.Extensions.Logging.Abstractions;
using Soenneker.Utils.File.Abstract;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer.Tests;

public sealed class PdfRasterizerTests
{
    private static readonly IFileUtil _files = new Soenneker.Utils.File.FileUtil(NullLogger<Soenneker.Utils.File.FileUtil>.Instance, new MemoryStreamUtil());

    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    public static IEnumerable<string> References() => Directory.GetFiles(Fixtures, "*.ppm.gz").Select(path => Path.GetFileName(path)!);

    [Test, MethodDataSource(nameof(References))]
    public void MatchesPoppler(string reference) => ReferenceRaster.Verify(Fixtures, reference);

    [Test]
    public void IndexRecoveryDoesNotDiscardAnIncompleteLatestRevision()
    {
        var original = File.ReadAllBytes(Path.Combine(Fixtures, "damaged-index-pointer.pdf"));
        using var upload = new MemoryStream();
        upload.Write(original);
        upload.Write("trailer\n<< /Size 5 /Encrypt 7 0 R >>\nstartxref\n0\n%%EOF\n"u8);
        upload.Position = 0;
        try { _ = new PdfRasterizer(upload); }
        catch (InvalidDataException) { return; }
        throw new Exception("Accepted an earlier revision as the final index.");
    }

    [Test]
    public void PreviewKeepsCancellationAndArgumentErrorsDistinctFromPageFailures()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "preview-page-recovery.pdf"));
        var pdf = new PdfRasterizer(input);
        bool cancelled = false;
        try { pdf.RenderPagePreview(1, cancellationToken: new System.Threading.CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        if (!cancelled) throw new Exception("Expected preview cancellation.");
        try { pdf.RenderPagePreview(2); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new Exception("Expected an invalid page index.");
    }

    [Test, Arguments("invalid-state"), Arguments("invalid-incremental-cycle"), Arguments("invalid-jpeg-truncated"), Arguments("invalid-q-depth"), Arguments("invalid-content-length"), Arguments("invalid-form-cycle"), Arguments("oversized-page"), Arguments("invalid-image"), Arguments("cyclic-tree")]
    public void RejectsInvalidInput(string name)
    {
        using var file = _files.OpenRead(Path.Combine(Fixtures, name + ".pdf"));
        try { new PdfRasterizer(file).RenderPage(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Expected invalid PDF to fail.");
    }

    [Test]
    public void CancellationDoesNotAffectSubsequentRenders()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "color-overlap.pdf"));
        var pdf = new PdfRasterizer(input);
        try { pdf.RenderPage(cancellationToken: new System.Threading.CancellationToken(true)); }
        catch (OperationCanceledException) { if (pdf.RenderPage().Width == 96) return; }
        throw new Exception("Expected cancellation and a successful retry.");
    }

    [Test, Arguments("unsupported-shading", "sh"), Arguments("unsupported-type1", "unembedded"), Arguments("unsupported-transparency", "/BM")]
    public void RejectsUnsupportedOperator(string name, string message)
    {
        using var file = _files.OpenRead(Path.Combine(Fixtures, name + ".pdf"));
        try { new PdfRasterizer(file).RenderPage(); }
        catch (NotSupportedException e) when (e.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new Exception("Expected an unsupported shading error.");
    }

    [Test, Arguments("nested-pages", 2), Arguments("blank", 1)]
    public void DefaultRenderReturnsOneImagePerPageInOrder(string name, int count)
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, name + ".pdf"));
        var pdf = new PdfRasterizer(input);
        var images = pdf.Render().ToArray();
        if (images.Length != count) throw new Exception("Unexpected image count.");
        for (int i = 0; i < count; i++)
        {
            var expected = pdf.RenderPage(i);
            if (images[i].Width != expected.Width || images[i].Height != expected.Height ||
                !images[i].Pixels.Span.SequenceEqual(expected.Pixels.Span))
                throw new Exception($"Image differs for page index {i}.");
        }
    }

    [Test]
    public void CancelsBetweenPages()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "nested-pages.pdf"));
        var pdf = new PdfRasterizer(input);
        using var cancellation = new System.Threading.CancellationTokenSource();
        using var pages = pdf.Render(dpi: 144, cancellationToken: cancellation.Token).GetEnumerator();
        if (!pages.MoveNext() || pages.Current.Width != 128) throw new Exception("Expected first page at 144 DPI.");
        cancellation.Cancel();
        try { pages.MoveNext(); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Expected cancellation before rendering the second page.");
    }

    [Test]
    public void SupportsRepeatedAndConcurrentPageSelection()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "nested-pages.pdf"));
        var pdf = new PdfRasterizer(input);
        if (pdf.PageCount != 2 || !input.CanRead) throw new Exception("Page count or stream ownership incorrect.");
        input.Close();
        System.Threading.Tasks.Parallel.For(0, 32, i =>
        {
            var page = pdf.RenderPage(i % 2);
            if (page.Width != (i % 2 == 0 ? 64 : 96)) throw new Exception("Page selection failed.");
        });
    }

    [Test, Arguments(-1, 72), Arguments(1, 72), Arguments(0, 0)]
    public void ValidatesPageAndResolution(int page, int dpi)
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "blank.pdf"));
        var pdf = new PdfRasterizer(input);
        try { pdf.RenderPage(page, dpi); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new Exception("Expected invalid rendering argument.");
    }

    [Test]
    public void DefaultTextCoverageApproachesSupersampledInvoice()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "standard-helvetica.pdf"));
        var pdf = new PdfRasterizer(input);
        var page = pdf.RenderPage();
        var fitted = pdf.RenderPageToSize(0, page.Width);
        var preview = pdf.RenderPagePreview().Image;
        if (preview == null || !preview.Pixels.Span.SequenceEqual(page.Pixels.Span) ||
            !fitted.Pixels.Span.SequenceEqual(page.Pixels.Span))
            throw new Exception("Expected the same text coverage for equal-size renders.");

        var singleSample = pdf.RenderAntialiasedPage(samplesPerAxis: 1);
        var reference = pdf.RenderAntialiasedPage(samplesPerAxis: 4);
        long singleError = 0, defaultError = 0;
        for (int i = 0; i < page.Pixels.Length; i += 3)
        {
            int expected = reference.Pixels.Span[i];
            singleError += Math.Abs(singleSample.Pixels.Span[i] - expected);
            defaultError += Math.Abs(page.Pixels.Span[i] - expected);
        }
        if (defaultError * 2 >= singleError)
            throw new Exception($"Expected smoother text edges. Default error {defaultError}, single-sample error {singleError}.");
    }

    [Test]
    public void AntialiasPreservesSizeAndAddsEdgeCoverage()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "triangle.pdf"));
        var pdf = new PdfRasterizer(input);
        var nearest = pdf.RenderPage();
        var smooth = pdf.RenderAntialiasedPage(samplesPerAxis: 4);
        if (nearest.Width != smooth.Width || nearest.Height != smooth.Height ||
            !smooth.Pixels.Span.ContainsAnyExcept((byte)0, (byte)255) ||
            nearest.Pixels.Span.ContainsAnyExcept((byte)0, (byte)255))
            throw new Exception("Invalid antialiased edge coverage.");
    }

    [Test]
    public void TwiceSampledRgbMatchesBoxAverageAtOddEdges()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "color-overlap.pdf"));
        var pdf = new PdfRasterizer(input);
        var source = pdf.RenderPage(dpi: 158);
        var result = pdf.RenderAntialiasedPage(dpi: 79, samplesPerAxis: 2);
        if (source.Width % 2 != 1 || source.Height % 2 != 1 ||
            result.Width != (source.Width + 1) / 2 || result.Height != (source.Height + 1) / 2)
            throw new Exception("Expected odd source dimensions.");

        for (int y = 0; y < result.Height; y++)
        for (int x = 0; x < result.Width; x++)
        for (int channel = 0; channel < 3; channel++)
        {
            int sum = 0;
            for (int sy = 2 * y; sy < 2 * y + 2; sy++)
            for (int sx = 2 * x; sx < 2 * x + 2; sx++)
                sum += sx < source.Width && sy < source.Height ? source.Pixels.Span[(sy * source.Width + sx) * 3 + channel] : 255;
            if (result.Pixels.Span[(y * result.Width + x) * 3 + channel] != (sum + 2) / 4)
                throw new Exception($"Incorrect box average at ({x}, {y}), channel {channel}.");
        }
    }

    [Test]
    public void PngPayloadMatchesRaster()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "rgb-image.pdf"));
        var page = new PdfRasterizer(input).RenderPage();
        using var png = new MemoryStream();
        page.WritePng(png);
        VerifyPng(png.ToArray(), page);
    }

    [Test]
    public async System.Threading.Tasks.Task AsyncPngStreamsAndPreservesPixels()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "chrome-photo-record.pdf"));
        var page = new PdfRasterizer(input).RenderPage(dpi: 288);
        using var output = new GatedPngStream();
        var writing = page.WritePngAsync(output);
        await output.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (writing.IsCompleted) throw new Exception("Expected writer to await the destination.");
        output.Release.SetResult();
        await writing;
        if (output.Writes < 4) throw new Exception("Expected multiple IDAT chunks.");
        VerifyPng(output.ToArray(), page);
    }

    [Test]
    public async System.Threading.Tasks.Task AsyncPngCancelsBlockedDestination()
    {
        using var input = _files.OpenRead(Path.Combine(Fixtures, "rgb-image.pdf"));
        var page = new PdfRasterizer(input).RenderPage();
        using var output = new GatedPngStream();
        using var cancellation = new System.Threading.CancellationTokenSource();
        var writing = page.WritePngAsync(output, cancellation.Token);
        await output.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        try { await writing.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (OperationCanceledException) when (output.Writes == 2 && output.CanWrite) { return; }
        throw new Exception("Expected cancellation during IDAT output.");
    }

    private static void VerifyPng(byte[] bytes, RasterImage page)
    {
        if (!bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw new Exception("PNG signature.");
        int offset = 8;
        using var compressed = new MemoryStream();
        bool ended = false;
        while (offset < bytes.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset));
            var type = Encoding.ASCII.GetString(bytes, offset + 4, 4);
            if (ended || (offset == 8 ? type != "IHDR" : type != "IDAT" && type != "IEND")) throw new Exception("PNG chunk order.");
            uint crc = uint.MaxValue;
            foreach (byte b in bytes.AsSpan(offset + 4, length + 4))
            {
                crc ^= b;
                for (int j = 0; j < 8; j++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
            }
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 8 + length))) throw new Exception("PNG checksum.");
            if (type == "IHDR" && (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset + 8)) != page.Width ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset + 12)) != page.Height)) throw new Exception("PNG dimensions.");
            if (type == "IDAT")
            {
                compressed.Write(bytes, offset + 8, length);
            }
            if (type == "IEND") ended = length == 0;
            offset += 12 + length;
        }
        if (!ended || offset != bytes.Length) throw new Exception("Incomplete PNG.");
        compressed.Position = 0;
        using var z = new ZLibStream(compressed, CompressionMode.Decompress);
        var row = new byte[page.Width * 3];
        for (int y = 0; y < page.Height; y++)
        {
            if (z.ReadByte() != 0) throw new Exception("Unexpected PNG scanline filter.");
            z.ReadExactly(row);
            if (!page.Pixels.Span.Slice(y * row.Length, row.Length).SequenceEqual(row)) throw new Exception("PNG pixels.");
        }
        if (z.ReadByte() != -1) throw new Exception("Trailing image data.");
    }
}
