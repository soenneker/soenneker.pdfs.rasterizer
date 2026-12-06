using System;
using System.IO;
using Soenneker.Pdfs.Rasterizer;
using Soenneker.Pdfs.Rasterizer.Tests;

if (args.Length != 1) throw new ArgumentException("Expected the PDF fixtures directory.");
var references = Directory.GetFiles(args[0], "*.ppm.gz");
if (references.Length == 0) throw new InvalidDataException("Missing reference rasters.");
foreach (string reference in references)
    ReferenceRaster.Verify(args[0], Path.GetFileName(reference));
using var input = File.OpenRead(Path.Combine(args[0], "chrome-photo-record.pdf"));
using var png = new MemoryStream();
await new PdfRasterizer(input).RenderAntialiasedPage().WritePngAsync(png);
if (!png.ToArray().AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw new InvalidDataException("Invalid PNG.");
Console.WriteLine($"Native AOT verified {references.Length} reference rasters and antialiased PNG output.");
