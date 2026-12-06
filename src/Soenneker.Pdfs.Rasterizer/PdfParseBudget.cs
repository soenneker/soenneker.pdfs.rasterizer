using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfParseBudget(int values, CancellationToken cancellation)
{
    private int _remaining = values;
    private long _bytes = 512L * 1024 * 1024;
    internal CancellationToken Cancellation => cancellation;

    internal void Value()
    {
        if ((_remaining & 1023) == 0) cancellation.ThrowIfCancellationRequested();
        if (--_remaining < 0) throw new InvalidDataException("PDF parsed value limit exceeded.");
    }

    internal void Scan(int bytes)
    {
        cancellation.ThrowIfCancellationRequested();
        _bytes -= bytes;
        if (_bytes < 0) throw new InvalidDataException("PDF syntax scanning limit exceeded.");
    }
}
