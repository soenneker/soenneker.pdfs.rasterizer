namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpegComponent(int id, int horizontal, int vertical, int table)
{
    internal int Id { get; } = id;
    internal int H { get; } = horizontal;
    internal int V { get; } = vertical;
    internal int Quantization { get; } = table;
    internal int BlocksWide, BlocksHigh, Width, Height, Dc;
    internal int[]? Quantizer;
    internal short[] Blocks = [];
    internal byte[] Samples = [];
    internal int[] Precision = new int[64];
    internal JpegHuffmanTable? DcTable, AcTable;
}
