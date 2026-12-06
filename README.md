# Soenneker.Pdfs.Rasterizer

Render supported PDF pages to top-down RGB pixels or lossless PNG using .NET 11 and the standard library.

```csharp
using Soenneker.Pdfs.Rasterizer;

using var input = File.OpenRead("invoice.pdf");
var pdf = await PdfRasterizer.OpenAsync(input);
int pageNumber = 1;
foreach (RasterImage page in pdf.Render(dpi: 144))
{
    using var output = File.Create($"invoice-{pageNumber++}.png");
    await page.WritePngAsync(output);
}
```

To render only page 3 of a document, call `pdf.RenderPage(pageIndex: 2, dpi: 144)`. The default `pdf.Render()` yields one image per page at 72 DPI and renders each page on demand.

The constructor reads from the current stream position and leaves the stream open. After construction, pages can be rendered repeatedly or concurrently. Page indices are zero-based. Each render returns an independent image. `Pixels` exposes packed RGB bytes with no row padding. Supply a cancellation token to `RenderPage` to cancel rendering.

For smoother text and curves, call `RenderAntialiasedPage(pageIndex: 0, dpi: 144, samplesPerAxis: 2)`. This averages a higher-resolution render into the requested output size. Both operations return opaque RGB on a white background.

## Supported documents

- Classic, stream-based, and hybrid cross-references, compressed objects, incremental revisions, inherited page boxes, rotation, scaling, and multiple content streams.
- Colored and device-color uncolored tiling patterns, shading patterns, filled and stroked paths with solid or dashed strokes, cubic Béziers, clipping, form XObjects, and linear and radial gradients using linear or cubic sampled, exponential, stitched or PostScript calculator color functions. Free-form and lattice triangles, Coons patches and tensor-product patches support RGB or gray colors and scalar color functions.
- Baseline and progressive Huffman JPEG images in grayscale or RGB, including chroma subsampling and restart markers. Four-channel JPEG supports Adobe CMYK and YCCK. JPEG 2000 supports tiled grayscale and RGB images with interleaved tile parts and tile-specific coding, component quantization overrides or scalar-derived quantization, reversible 5/3 or irreversible 9/7 wavelets, multiple quality layers, explicit precinct sizes, all five packet progression orders, and selective arithmetic bypass, context reset, per-pass termination, vertical causal coding, predictable termination, segmentation symbols, component-specific decomposition levels, precinct sizes, subsampling grids and mixed or equal precision up to 16 bits in JP2 boxes or raw codestreams. Four-component codestreams support an explicit PDF color space. Bilevel images support CCITT Group 3, Group 4, and embedded JBIG2 pages containing immediate MMR and arithmetic-coded generic regions, including the four standard templates and typical line prediction. Halftone regions support local and shared pattern dictionaries and MMR or arithmetic-coded gray planes. Generic refinement regions support both templates, typical prediction, and references to page content or intermediate bitmaps. Text regions can place or refine symbols from local, shared and aggregate dictionaries with retained bitmap contexts using arithmetic coding or predefined and user-supplied Huffman tables.
- Grayscale, RGB, and device CMYK images with 1, 2, 4, 8, or 16 bits per component. Supports decode arrays, color-key masks, stencils, explicit masks, grayscale soft masks, and indexed palettes, grayscale tone curves, and RGB matrix/TRC ICC profiles. Device CMYK uses an unprofiled RGB preview. Embedded CMYK profiles support lut8/lut16 device-to-Lab or device-to-XYZ transforms, using the relative colorimetric table when available. Inline images support fixed-length raw samples and self-terminating ASCIIHex, ASCII85, and RunLength framing.
- Flate, LZW, RunLength, ASCII85 and ASCIIHex stream filters. TIFF and PNG predictors support packed, eight-bit and sixteen-bit samples.
- Embedded TrueType fonts including horizontal and vertical embedded CID character maps and Identity-H/V CIDFontType2, simple built-in Macintosh byte maps, and Unicode format 4 maps for supported single-byte encodings. Simple and CID-keyed CFF1 fonts can render cubic Type 2 charstrings with local and global subroutines. Simple CFF fonts support composite endchar glyphs and the predefined Expert encoding and charsets. Text can be filled, stroked, or invisible.
- Unembedded Helvetica, Times, and Courier families in all twelve standard styles. The package includes unmodified Liberation 2.1.5 font data for deterministic substitution. Their SIL Open Font License is included under `licenses/` in the NuGet package. [Font distribution](https://deb.debian.org/debian/pool/main/f/fonts-liberation2/)
- Tagged content, all sixteen standard RGB blend modes with fill and stroke opacity, isolated, non-isolated and knockout RGB transparency groups, normal annotation appearance streams, and synthesized square, circle, line, polygon, polyline, ink, and simple link borders.

### Compatibility limits

The renderer works with a subset of PDF. Remaining gaps include password encryption, Type 1 procedures requiring general PostScript dictionaries or operators beyond the numeric calculator subset, and advanced XHTML layout and specialized annotation appearances. Default layer rendering supports on/off groups, membership policies, visibility expressions and View-state settings. Text rendering supports all eight PDF rendering modes, including glyph clipping at the end of a text object. Rich-text fields support inherited styles, mixed font sizes and colors, bold and italic faces, underlining, strike-through, subscript, superscript and paragraph alignment. Composite field fonts can use ToUnicode character and range mappings, including surrogate pairs. Additional limits include environment-dependent layer settings (such as zoom and language), transparency blending spaces beyond DeviceRGB and DeviceGray and composite widget fonts without a usable Unicode mapping. CalGray, CalRGB, Lab, Separation, DeviceN and indexed colors are supported in common painting and image paths. Shadings support two-input function surfaces, CMYK gradients and clipped meshes. Annotations can preserve their orientation on rotated pages. Graphics-state soft masks support group alpha and luminosity, backdrop colors and transfer functions. Soft-masked images can undo matte preblending. Type 3 fonts execute glyph content streams with font resources. TrueType supports point-attached composite glyphs and grouped Unicode character maps. JP2 images can use embedded matrix/TRC ICC profiles or enumerated sYCC. The renderer synthesizes text highlights, underlines, strikeouts and squiggles from annotation quadrilaterals. Images requesting interpolation use bilinear sampling with alpha-weighted colors and stencil coverage. JPEG 2000 images support palette lookups, component reordering and embedded opacity. Button widgets support fitted form icons, text captions, check marks and radio selections. List boxes render display labels, selected rows and the initial scroll position. Text and combo-box widgets can generate single-line, multiline, comb and masked password appearances with a simple font, inherited field values and form default resources. Filled and stroked embedded Type 1 fonts support binary and hexadecimal eexec data, subroutines and relative outline operators. ICC v4 CMYK input profiles can use multistage A-to-B transforms with input curves, nonuniform lookup grids, intermediate curves, a matrix and output curves. Embedded encoding CMaps can inherit embedded and predefined maps. The package includes numeric character mappings from Adobe�s CMap Resources for Japanese, Korean, Simplified Chinese and Traditional Chinese text, with their license under `licenses/`. The renderer uses unhinted glyph outlines. Unsupported painting operations raise `NotSupportedException`. Malformed structures and exceeded processing limits raise `InvalidDataException`.

Symbol and Zapf Dingbats use bundled quadratic outlines derived from PDFium’s Foxit symbol fonts. The package includes their copyright notices under `licenses/`.

## Resource limits

The input and individual decoded streams are each limited to 64 MiB. A single render allows up to 16,777,216 output pixels, 128 MiB of decoded stream work, and a bounded drawing workload. Page trees, form recursion, and graphics state nesting have separate limits. Use `PdfRasterizerLimits` to lower the input, page count, pixel, decoded byte, or parsed value ceiling. For uploads, `await PdfRasterizer.OpenAsync(input, limits, cancellationToken)` honors cancellation while reading and parsing. Pass a cancellation token separately for each render. Concurrent requests have independent budgets, so upload services should also bound worker concurrency and memory.

## Verification

CI consumes the packed NuGet on Linux x64, Windows x64, and macOS Arm64 using desktop Native AOT. A separate browser project uses WebAssembly AOT and runs in headless Chrome through Soenneker.Playwrights.Session. Each target compares its pixels against the same checked-in references. Browser callers can supply a memory stream and write PNG output to another stream.

The corpus includes ReportLab invoices, MuPDF text, qpdf object-stream rewrites, and a tagged Chrome/Skia PDF containing an ICC-profiled JPEG, embedded text, and a hyperlink. The photograph in the Chrome fixture is NASA Apollo 11 image AS11-40-5875. [NASA image record](https://images.nasa.gov/details/as11-40-5875)

Tests compare checked-in reference images at 72 and 144 DPI. Flat graphics and packed sample cases require byte equality. JPEG decoding, compositing, text edges, gradients, and fractional image placement have separate tolerances. For unembedded standard fonts, the reference generator pins the substitute face and gets advances independently from standard font metrics. For sixteen-bit TIFF prediction, it verifies the encoded and plain inputs with MuPDF before rendering their equivalent samples with Poppler. Tests run without external rendering tools. The fixture generator records the oracle settings.
