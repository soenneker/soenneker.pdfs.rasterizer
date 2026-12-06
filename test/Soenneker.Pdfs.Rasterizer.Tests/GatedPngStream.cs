using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Rasterizer.Tests;

internal sealed class GatedPngStream : Stream
{
    private readonly MemoryStream _bytes = new();
    internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Writes { get; private set; }
    internal byte[] ToArray() => _bytes.ToArray();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length > 32768 + 12) throw new InvalidOperationException("Oversized PNG write.");
        if (++Writes == 2)
        {
            Blocked.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
        _bytes.Write(buffer.Span);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => _bytes.CanWrite;
    protected override void Dispose(bool disposing)
    {
        if (disposing) _bytes.Dispose();
        base.Dispose(disposing);
    }
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
