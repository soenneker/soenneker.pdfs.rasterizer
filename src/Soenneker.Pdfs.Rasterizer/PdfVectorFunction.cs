using System;

namespace Soenneker.Pdfs.Rasterizer;

internal delegate void PdfVectorFunction(ReadOnlySpan<double> input,Span<double> output);
