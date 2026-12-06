using System;
using System.IO;
using Soenneker.Pdfs.Rasterizer;
using Soenneker.Pdfs.Rasterizer.Tests;

if (args.Length != 1) throw new ArgumentException("Expected the PDF fixtures directory.");
var references = Directory.GetFiles(args[0], "*.ppm.gz");
if (references.Length == 0) throw new InvalidDataException("Missing reference rasters.");
foreach (string reference in references)
    ReferenceRaster.Verify(args[0], Path.GetFileName(reference));
PdfRasterizer Invoice(int rows)
{
    using var stream = File.OpenRead(Path.Combine(args[0], $"xfa-invoice-{rows}.pdf"));
    return new PdfRasterizer(stream);
}

var empty = Invoice(0);
var single = Invoice(1);
var overflow = Invoice(4);
if (empty.PageCount != 1 || single.PageCount != 1 || overflow.PageCount != 2)
    throw new InvalidDataException("Incorrect XFA invoice pagination.");
var continuation = overflow.RenderPage(1);
var oneRow = single.RenderPage();
int headerBytes = 32 * continuation.Width * 3;
if (continuation.Width != 240 || continuation.Height != 160 ||
    !continuation.Pixels.Span[..headerBytes].SequenceEqual(oneRow.Pixels.Span[..headerBytes]) ||
    !continuation.Pixels.Span[..headerBytes].ContainsAnyExcept((byte)255) ||
    !continuation.Pixels.Span[headerBytes..].ContainsAnyExcept((byte)255) ||
    continuation.Pixels.Span.SequenceEqual(oneRow.Pixels.Span) ||
    empty.RenderPage().Pixels.Span[headerBytes..].ContainsAnyExcept((byte)255) ||
    overflow.RenderPageToSize(1, 480).Height != 320)
    throw new InvalidDataException("Incorrect XFA saved rows or repeated header.");
using var input = File.OpenRead(Path.Combine(args[0], "chrome-photo-record.pdf"));
using var png = new MemoryStream();
var upload = await PdfRasterizer.OpenAsync(input);
var fit = upload.RenderPageToSize(0, 160);
if (Math.Max(fit.Width, fit.Height) != 160) throw new InvalidDataException("Invalid fitted page.");
await upload.RenderAntialiasedPage().WritePngAsync(png);
if (!png.ToArray().AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw new InvalidDataException("Invalid PNG.");
Console.WriteLine($"Native AOT verified {references.Length} reference rasters, XFA pagination and antialiased PNG output.");
