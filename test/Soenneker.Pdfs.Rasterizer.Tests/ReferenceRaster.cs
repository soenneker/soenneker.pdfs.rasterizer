using System;
using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer.Tests;

internal static class ReferenceRaster
{
    internal static void Verify(string fixtures, string reference) => Verify(name => File.OpenRead(Path.Combine(fixtures, name)), reference);

    internal static void Verify(Func<string, Stream> open, string reference)
    {
        string[] parts = reference[..^7].Split('-');
        string name = string.Join('-', parts[..^2]);
        int dpi = int.Parse(parts[^2], CultureInfo.InvariantCulture);
        int page = int.Parse(parts[^1], CultureInfo.InvariantCulture) - 1;
        using var file = open(name + ".pdf");
        var pdf = new PdfRasterizer(file);
        if (name.StartsWith("layer-context-",StringComparison.Ordinal))
            pdf=pdf.WithLayerView(new PdfLayerView {Zoom=2,Language=name.EndsWith("preferred",StringComparison.Ordinal)?"en-AU":"en-US",Organization="Green"});
        if (name.StartsWith("supplied-font-", StringComparison.Ordinal))
        {
            using var font = open("Anchors.ttf");
            using var data = new MemoryStream();
            font.CopyTo(data);
            pdf = pdf.WithTrueTypeFont("Anchors", data.ToArray());
        }
        // The Poppler reference files use single-sample text rasterization.
        RasterImage rendered;
        if (name.StartsWith("preview-substitute-", StringComparison.Ordinal))
        {
            var preview = pdf.RenderPagePreview(page, dpi, samplesPerAxis: 1);
            if (preview.FontSubstitutions["/AbsentFace"] != (name.EndsWith("serif", StringComparison.Ordinal) ? "/Times-Italic" : "/Courier-Bold"))
                throw new Exception("Unexpected substitute font.");
            rendered = preview.Image ?? throw new Exception(preview.Failure);
        }
        else if (name == "preview-page-recovery")
        {
            var first = pdf.RenderPagePreview(0, dpi);
            if (first.Image != null || first.Failure?.Contains("UnknownPaint", StringComparison.Ordinal) != true)
                throw new Exception("Expected an unavailable first page.");
            using var dynamicInput = open("unsupported-dynamic-form.pdf");
            var dynamicPage = new PdfRasterizer(dynamicInput).RenderPagePreview();
            if (dynamicPage.Image != null || dynamicPage.Failure?.Contains("dynamic layout", StringComparison.Ordinal) != true)
                throw new Exception("Dynamic form was presented as a static preview.");
            var second = pdf.RenderPagePreview(page, dpi, samplesPerAxis: 3);
            rendered = second.Image ?? throw new Exception(second.Failure);
        }
        else rendered = pdf.RenderAntialiasedPage(page, dpi, samplesPerAxis: 1);
        using var golden = open(reference);
        using var unzip = new GZipStream(golden, CompressionMode.Decompress);
        using var ppm = new MemoryStream();
        unzip.CopyTo(ppm);
        var bytes = ppm.ToArray();
        byte[] header = Encoding.ASCII.GetBytes($"P6\n{rendered.Width} {rendered.Height}\n255\n");
        if (!bytes.AsSpan().StartsWith(header)) throw new Exception("Page dimensions differ from Poppler.");
        var expected = bytes.AsSpan(header.Length).ToArray();
        var actual = rendered.Pixels.ToArray();
        if (expected.Length != actual.Length) throw new Exception("Invalid reference raster.");
        bool shapes = name.StartsWith("annotation-line-",StringComparison.Ordinal) || name.StartsWith("annotation-markup-", StringComparison.Ordinal) || name.StartsWith("stroke-", StringComparison.Ordinal) || name.StartsWith("bezier", StringComparison.Ordinal) || name is "triangle" or "annotation-auto-circle";
        bool functionMesh = name.StartsWith("mesh-function-", StringComparison.Ordinal);
        bool standardFont = name.StartsWith("preview-substitute-", StringComparison.Ordinal) || name.StartsWith("standard-", StringComparison.Ordinal);
        bool chrome = name == "chrome-photo-record";
        bool text = name.StartsWith("annotation-free-text",StringComparison.Ordinal) || chrome || standardFont || name.StartsWith("predefined-", StringComparison.Ordinal) || name.StartsWith("type1-", StringComparison.Ordinal) || name is "mupdf-unicode" or "inherited-cmap" || name.StartsWith("widget-text", StringComparison.Ordinal) || name.StartsWith("reportlab-", StringComparison.Ordinal);
        int different = 0;
        long photoError = 0;
        int photoSamples = 0;
        int radius = text ? 2 : shapes ? 1 : 0;
        for (int i = 0; i < actual.Length; i += 3)
        {
            if (chrome)
            {
                double x = (i / 3 % rendered.Width + .5) * 72 / dpi, y = (i / 3 / rendered.Width + .5) * 72 / dpi;
                if (x >= 21 && x < 131 && y >= 58 && y < 168)
                {
                    // The fractional image placement makes a supersampled oracle select
                    // adjacent source samples near some pixel boundaries.
                    photoError += Math.Abs(actual[i] - expected[i]) + Math.Abs(actual[i + 1] - expected[i + 1]) + Math.Abs(actual[i + 2] - expected[i + 2]);
                    photoSamples += 3;
                    continue;
                }
            }
            if (functionMesh)
            {
                double x = (i / 3 % rendered.Width + .5) * 72 / dpi;
                double y = (rendered.Height - i / 3 / rendered.Width - .5) * 72 / dpi;
                if (x is >= 8 and < 80 && y is >= 8 and < 56)
                {
                    double t = Math.Pow((x - 8) / 72, 2);
                    if (Math.Abs(actual[i] - 255 * .75 * t) > .501 ||
                        Math.Abs(actual[i+1] - 255 * (.25 + .25 * t)) > .501 ||
                        Math.Abs(actual[i+2] - 255 * (.5 - .5 * t)) > .501)
                        throw new Exception("Mesh color differs from its analytic quadratic function.");
                    if (Math.Abs(actual[i]-expected[i]) <= 4 && Math.Abs(actual[i+1]-expected[i+1]) <= 4 &&
                        Math.Abs(actual[i+2]-expected[i+2]) <= 4) continue;
                }
            }
            if (Same(expected, i, actual, i)) continue;
            if ((name is "alpha-state" or "jpx-lossy" or "jpx-colr-sycc" or "jpx-colr-icc" || name.StartsWith("gradient-", StringComparison.Ordinal)) && Math.Abs(actual[i] - expected[i]) <= 1 && Math.Abs(actual[i + 1] - expected[i + 1]) <= 1 &&
                Math.Abs(actual[i + 2] - expected[i + 2]) <= 1) continue;
            // Independent blend implementations round source, blend and opacity stages separately.
            if (name.StartsWith("blend-", StringComparison.Ordinal) && Math.Abs(actual[i] - expected[i]) <= 2 &&
                Math.Abs(actual[i + 1] - expected[i + 1]) <= 2 && Math.Abs(actual[i + 2] - expected[i + 2]) <= 2) continue;
            // Independent IDCT rounding and mesh scanline interpolation can differ by a few sample levels.
            if ((name.StartsWith("mesh-", StringComparison.Ordinal) || name.StartsWith("jpeg-", StringComparison.Ordinal) || name is "device-cmyk-jpeg" or "device-cmyk-ycck-jpeg") &&
                Math.Abs(actual[i] - expected[i]) <= 3 && Math.Abs(actual[i + 1] - expected[i + 1]) <= 3 &&
                Math.Abs(actual[i + 2] - expected[i + 2]) <= 3) continue;
            different++;
            if (!Nearby(expected, i, actual, rendered.Width, rendered.Height, radius) ||
                !Nearby(actual, i, expected, rendered.Width, rendered.Height, radius))
                throw new Exception($"Pixel at ({i / 3 % rendered.Width},{i / 3 / rendered.Width}) expected RGB ({expected[i]},{expected[i + 1]},{expected[i + 2]}), got ({actual[i]},{actual[i + 1]},{actual[i + 2]}) beyond the {radius}-pixel edge allowance.");
        }
        if (chrome && (photoSamples == 0 || photoError > 4L * photoSamples)) throw new Exception($"Photograph mean channel error: {photoError / (double)photoSamples}.");
        double fraction = different / (double)(rendered.Width * rendered.Height);
        if (fraction > (text ? .04 : shapes ? .045 : 0))
            throw new Exception($"Too many differing pixels: {fraction:P2}.");
    }

    private static bool Same(byte[] a, int i, byte[] b, int j) =>
        a[i] == b[j] && a[i + 1] == b[j + 1] && a[i + 2] == b[j + 2];

    private static bool Nearby(byte[] source, int i, byte[] target, int width, int height, int radius)
    {
        int x = i / 3 % width, y = i / 3 / width;
        for (int row = Math.Max(0, y - radius); row <= Math.Min(height - 1, y + radius); row++)
            for (int col = Math.Max(0, x - radius); col <= Math.Min(width - 1, x + radius); col++)
                if (Same(source, i, target, (row * width + col) * 3)) return true;
        return false;
    }

}
