[![NuGet](https://img.shields.io/nuget/v/soenneker.pdfs.rasterizer.svg?style=for-the-badge)](https://www.nuget.org/packages/soenneker.pdfs.rasterizer/)
[![Build](https://img.shields.io/github/actions/workflow/status/soenneker/soenneker.pdfs.rasterizer/publish-package.yml?style=for-the-badge)](https://github.com/soenneker/soenneker.pdfs.rasterizer/actions/workflows/publish-package.yml)
[![Downloads](https://img.shields.io/nuget/dt/soenneker.pdfs.rasterizer.svg?style=for-the-badge)](https://www.nuget.org/packages/soenneker.pdfs.rasterizer/)

# Soenneker.Pdfs.Rasterizer

Turn a PDF page into a PNG or read its RGB pixels directly from C#. The library targets .NET 11 and uses the .NET standard library, so there are no native PDF tools to install.

## Save the first page as a PNG

Add the package to your .NET 11 project.

```sh
dotnet add package Soenneker.Pdfs.Rasterizer
```

Put `invoice.pdf` in your working directory and run this console example. It writes `invoice-page-1.png` next to the PDF.

```csharp
using System.IO;
using Soenneker.Pdfs.Rasterizer;

using var input = File.OpenRead("invoice.pdf");
var pdf = await PdfRasterizer.OpenAsync(input);

RasterImage page = pdf.RenderPage(pageIndex: 0, dpi: 144);

using var output = File.Create("invoice-page-1.png");
await page.WritePngAsync(output);
```

Page indices start at **0**. The default resolution is **72 DPI**. At 144 DPI, a US Letter page (8.5 × 11 inches) renders at 1224 × 1584 pixels.

## Save every page

With the same `pdf`, use `Render()` to process pages in document order. Each image is rendered as the loop reaches it.

```csharp
int pageNumber = 1;
foreach (RasterImage page in pdf.Render(dpi: 144))
{
    using var output = File.Create($"page-{pageNumber}.png");
    await page.WritePngAsync(output);
    pageNumber++;
}
```

## Choose an image size or get pixels

| If you need | Use |
| --- | --- |
| A specific page | `pdf.RenderPage(pageIndex: 2, dpi: 144)` renders the third page. `pdf.PageCount` gives the total. |
| A thumbnail | `pdf.RenderPageToSize(pageIndex: 0, longestEdgePixels: 320)` makes the longer edge 320 pixels and preserves the aspect ratio. |
| Smoother text and curves | `pdf.RenderAntialiasedPage(pageIndex: 0, dpi: 144, samplesPerAxis: 2)` samples four points per output pixel. The intermediate image also counts toward the pixel limit. |
| Raw RGB data | `page.Pixels` returns a `ReadOnlyMemory<byte>` with three bytes per pixel in red, green, blue order. Rows run from top to bottom and each contains `page.Width * 3` bytes. |

## Show a preview when some pages may fail

Use `RenderPagePreview` when you want to show the pages you can render and report a reason for each unavailable page.

```csharp
for (int i = 0; i < pdf.PageCount; i++)
{
    var preview = pdf.RenderPagePreview(pageIndex: i, dpi: 144);
    if (preview.Image is not { } image)
    {
        Console.WriteLine($"Page {i + 1}: {preview.Failure}");
        continue;
    }

    using var output = File.Create($"preview-{i + 1}.png");
    await image.WritePngAsync(output);
}
```

A successful preview can use substitute fonts, reduce the image size to fit the pixel limit, or approximate a transparency group's colors in RGB. Inspect `FontSubstitutions`, `ReducedPageSize`, and `UsesRgbGroupApproximation` if you need to report those adjustments. Opening a malformed document, passing an invalid argument, or cancelling an operation can still throw.

## Work with streams and uploads

`OpenAsync` reads from the input stream's current position and leaves it open. Once it returns, you can close the stream and render pages repeatedly. `WritePngAsync` accepts a writable stream, including a memory stream or an HTTP response body.

For uploads, pass a `PdfRasterizerLimits` instance when opening the document. Here, `input` is the upload stream and `cancellationToken` comes from the request. Pass the token to each operation you want to cancel.

```csharp
var limits = new PdfRasterizerLimits
{
    MaxInputBytes = 10 * 1024 * 1024,
    MaxPages = 100
};

var pdf = await PdfRasterizer.OpenAsync(input, limits, cancellationToken);
RasterImage page = pdf.RenderPageToSize(0, 800, cancellationToken);
```

The defaults allow 64 MiB of input, 25,000 pages, and 16,777,216 pixels per rendered image. Embedded images and masks have a separate limit of 67,108,864 pixels each.

## PDF compatibility

The renderer handles text, vector graphics, embedded images, layers, annotations, common form fields, and a subset of dynamic XFA forms. It bundles substitutes for standard PDF fonts. If a document omits a specific TrueType font, call `pdf.WithTrueTypeFont(baseFontName, fontData)` and render from the returned document view.

Password-encrypted PDFs, XFA scripts and calculations, and some specialized font and graphics features are unsupported. Strict rendering methods such as `RenderPage` throw `NotSupportedException` for unsupported features and `InvalidDataException` for malformed data or exceeded processing limits.
