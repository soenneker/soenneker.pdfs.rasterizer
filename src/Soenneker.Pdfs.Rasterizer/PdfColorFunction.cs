using System;

namespace Soenneker.Pdfs.Rasterizer;

internal delegate void PdfColorFunction(double input, Span<double> output);
