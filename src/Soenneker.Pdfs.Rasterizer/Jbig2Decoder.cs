using System;
using System.Buffers.Binary;
using System.IO;
using System.Collections.Generic;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class Jbig2Decoder
{
    private static int Integer(ReadOnlySpan<byte> data) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(data));

    internal static byte[] Decode(ReadOnlyMemory<byte> stream, int width, int height, long budget, CancellationToken cancellation, ReadOnlyMemory<byte> globals = default)
    {
        if (width is < 1 or > 250000 || height < 1 || (long)width * height > 128000000)
            throw new InvalidDataException("Invalid JBIG2 page size.");
        int stride = (width + 7) / 8;
        int length = checked(stride * height);
        if (length > budget) throw new InvalidDataException("JBIG2 bitmap exceeds stream budget.");
        var page = new byte[length];
        long remainingPixels = 128000000;
        bool initialized = false, ended = false;
        int pageFlags = 0, association = 0;
        var patterns = new Dictionary<uint,Jbig2Patterns>();
        var intermediates = new Dictionary<uint,(byte[] Pixels,int Width,int Height,int X,int Y,int Op)>();
        var huffmanTables = new Dictionary<uint,Jbig2HuffmanTable>();
        var savedContexts=new Dictionary<uint,Jbig2Contexts>();
        var dictionaries = new Dictionary<uint,Jbig2Symbol[]>();
        long dictionaryBytes = 0;
        if (!globals.IsEmpty) Parse(globals,true);
        Parse(stream,false);
        if (!initialized) throw new InvalidDataException("Missing JBIG2 page.");
        for (int i = 0; i < page.Length; i++) page[i] = (byte)~page[i];
        return page;

        void Parse(ReadOnlyMemory<byte> input, bool global)
        {
            long previous = -1;
            for (int pos = 0; pos < input.Length;)
            {
                cancellation.ThrowIfCancellationRequested();
                var header = input.Span[pos..];
                uint number = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (number <= previous) throw new InvalidDataException("Unordered JBIG2 segments.");
                previous = number;
                int type = header[4] & 63;
                int refs = header[5] >> 5;
                int offset = 6;
                if (refs == 7)
                {
                    refs = (int)(BinaryPrimitives.ReadUInt32BigEndian(header[5..]) & 0x1fffffff);
                    if (refs > 65536) throw new InvalidDataException("Too many JBIG2 segment references.");
                    offset = 9 + (refs + 8) / 8;
                }
                else if (refs is 5 or 6) throw new InvalidDataException("Invalid JBIG2 reference count.");
                int refSize = number <= 256 ? 1 : number <= 65536 ? 2 : 4;
                uint reference = 0;
                Jbig2Contexts? previousContexts=null;
                List<Jbig2Symbol>? symbols = type is 0 or 4 or 6 or 7 ? [] : null;
                var tables = new Queue<Jbig2HuffmanTable>();
                for (int i=0; i<refs; i++,offset+=refSize)
                {
                    reference = refSize switch { 1=>header[offset], 2=>BinaryPrimitives.ReadUInt16BigEndian(header[offset..]),
                        _=>BinaryPrimitives.ReadUInt32BigEndian(header[offset..]) };
                    if (reference >= number) throw new InvalidDataException("Invalid forward JBIG2 reference.");
                    if (symbols == null) continue;
                    if (huffmanTables.TryGetValue(reference,out var table)) { tables.Enqueue(table); continue; }
                    if (!dictionaries.TryGetValue(reference,out var imported)) throw new NotSupportedException("Expected JBIG2 symbol dictionary reference.");
                    if (symbols.Count + imported.Length > 65536 || (symbols.Count+imported.Length)*8L > budget-length-dictionaryBytes)
                        throw new InvalidDataException("Too many imported JBIG2 symbols.");
                    savedContexts.TryGetValue(reference,out previousContexts);
                    symbols.AddRange(imported);
                }
                if (symbols == null && refs > 1) throw new InvalidDataException("Unexpected JBIG2 references.");
                int associationLength = (header[4] & 64) == 0 ? 1 : 4;
                int pageNumber = associationLength == 1 ? header[offset] : Integer(header[offset..]);
                int size = Integer(header[(offset + associationLength)..]);
                pos = checked(pos + offset + 4 + associationLength);
                var segment = input.Slice(pos, size);
                var bytes = segment.Span;
                pos += size;
                if (type == 51 && size == 0 && pos == input.Length) break;
                if (type == 53)
                {
                    if (refs!=0 || ended || global && pageNumber!=0 || initialized && pageNumber!=0 && pageNumber!=association)
                        throw new InvalidDataException("Invalid JBIG2 Huffman table association.");
                    huffmanTables.Add(number,Jbig2HuffmanTable.Parse(segment,budget-length-dictionaryBytes,out long retained));
                    dictionaryBytes+=retained;
                    if (dictionaryBytes>budget-length) throw new InvalidDataException("JBIG2 tables exceed budget.");
                    continue;
                }
                if (type == 0)
                {
                    if ((global ? pageNumber != 0 : initialized && pageNumber != 0 && pageNumber != association) || ended)
                        throw new InvalidDataException("Invalid JBIG2 dictionary association.");
                    var exported = Jbig2SymbolDictionary.Decode(segment,symbols!,tables,ref remainingPixels,budget-length-dictionaryBytes,previousContexts,out var saved,out long retained,cancellation);
                    if (saved!=null)
                    {
                        savedContexts.Add(number,saved);
                        retained+=128L+saved.Generic.Length+saved.Refinement.Length;
                    }
                    dictionaryBytes += retained;
                    if (dictionaryBytes > budget - length) throw new InvalidDataException("JBIG2 dictionaries exceed budget.");
                    dictionaries.Add(number,exported);
                    continue;
                }
                if (type == 16)
                {
                    if (refs != 0 || (global ? pageNumber != 0 : pageNumber != 0 && initialized && pageNumber != association) || ended)
                        throw new InvalidDataException("Invalid JBIG2 pattern segment.");
                    var pattern = new Jbig2Patterns(segment,budget - length - dictionaryBytes,ref remainingPixels,cancellation);
                    dictionaryBytes += pattern.Bytes + 128L;
                    if (dictionaryBytes > budget - length) throw new InvalidDataException("JBIG2 dictionaries exceed budget.");
                    patterns.Add(number, pattern);
                    continue;
                }
                if (global) throw new NotSupportedException("Unsupported JBIG2 global segment.");
                if (refs != 0 && type is not (4 or 6 or 7 or 20 or 22 or 23 or 40 or 42 or 43)) throw new NotSupportedException("Unsupported JBIG2 segment reference.");
                if (pageNumber < 1 || initialized && pageNumber != association || ended)
                    throw new InvalidDataException("Unexpected JBIG2 page association.");
                if (type == 48)
                {
                    if (initialized || size != 19 || Integer(bytes) != width || Integer(bytes[4..]) != height)
                        throw new InvalidDataException("Invalid JBIG2 page information.");
                    initialized = true;
                    association = pageNumber;
                    pageFlags = bytes[16];
                    if ((pageFlags & 4) != 0) Array.Fill(page, byte.MaxValue);
                    continue;
                }
                if (!initialized) throw new InvalidDataException("Missing JBIG2 page information.");
                if (type == 49 && size == 0) { ended = true; continue; }
                if (type is not (4 or 6 or 7 or 20 or 22 or 23 or 36 or 38 or 39 or 40 or 42 or 43))
                    throw new NotSupportedException("Unsupported JBIG2 segment type.");
                int w = Integer(bytes), h = Integer(bytes[4..]), x = Integer(bytes[8..]), y = Integer(bytes[12..]);
                if (w < 1 || h < 1 || (long)x + w > width || (long)y + h > height || (remainingPixels -= (long)w * h) < 0)
                    throw new InvalidDataException("Invalid or oversized JBIG2 region.");
                int op = (pageFlags & 64) != 0 ? bytes[16] & 7 : (pageFlags >> 3) & 3;
                long available = budget - length - dictionaryBytes;
                byte[] region;
                if (type is 4 or 6 or 7)
                    region = Jbig2TextRegion.Decode(segment,symbols!,tables,w,h,available,ref remainingPixels,cancellation);
                else if (type is 20 or 22 or 23)
                {
                    if (refs != 1 || !patterns.TryGetValue(reference, out var pattern))
                        throw new InvalidDataException("Missing JBIG2 halftone pattern dictionary.");
                    region = pattern.Halftone(segment,w,h,available,ref remainingPixels,cancellation);
                }
                else if (type is 40 or 42 or 43)
                {
                    if (refs == 0)
                    {
                        if ((bytes[16] & 7) != 4) throw new InvalidDataException("Expected page refinement to replace its source.");
                        region = Jbig2Refinement.Decode(segment,w,h,page,stride,x,y,available,cancellation);
                    }
                    else
                    {
                        if (!intermediates.TryGetValue(reference, out var source) ||
                            (source.Width,source.Height,source.X,source.Y,source.Op) != (w,h,x,y,bytes[16]&7))
                            throw new InvalidDataException("Invalid JBIG2 refinement reference.");
                        region = Jbig2Refinement.Decode(segment,w,h,source.Pixels,(w+7)/8,0,0,available,cancellation);
                    }
                }
                else region = bytes[17] == 1 ? new FaxDecoder(segment[18..], cancellation).DecodeMmr(w, h, available)
                    : Jbig2GenericRegion.Decode(segment, w, h, available, cancellation);
                if (type is 4 or 20 or 36 or 40)
                {
                    dictionaryBytes += region.Length + 96L;
                    if (dictionaryBytes > budget - length) throw new InvalidDataException("JBIG2 intermediate bitmaps exceed budget.");
                    intermediates.Add(number,(region,w,h,x,y,bytes[16]&7));
                    continue;
                }
                int regionStride = (w + 7) / 8;
                for (int row = 0; row < h; row++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (int col = 0; col < w; col++)
                    {
                        int index = (y + row) * stride + (x + col) / 8;
                        int mask = 128 >> ((x + col) & 7);
                        bool a = (page[index] & mask) != 0, b = (region[row * regionStride + col / 8] & (128 >> (col & 7))) != 0;
                        bool bit = op switch
                        {
                            0 => a | b,
                            1 => a & b,
                            2 => a ^ b,
                            3 => a == b,
                            4 => b,
                            _ => throw new InvalidDataException("Invalid JBIG2 combination operator.")
                        };
                        page[index] = (byte)(bit ? page[index] | mask : page[index] & ~mask);
                    }
                }
            }
        }
    }
}
