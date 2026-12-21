using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class PdfStreamFilters
{
    internal static byte[] Decode(PdfDocument document, Dictionary<string, object> header, ReadOnlyMemory<byte> data, CancellationToken cancellation, ref long remaining, byte[]? decodedFirstFilter = null, bool reduceJpeg = false)
    {
        if (Equals(header.GetValueOrDefault("/Subtype"), "/Image"))
        {
            ValidateImageDimensions(document, header);
        }

        if (!header.TryGetValue("/Filter", out var entry))
        {
            Charge(ref remaining, data.Length);
            return data.ToArray();
        }
        var filters = document.Resolve(entry) as List<object>;
        int filterCount = filters?.Count ?? 1;
        if (filterCount is 0 or > 4) throw new NotSupportedException("Unsupported PDF filter chain length.");

        List<object>? parameters = null;
        if (header.TryGetValue("/DecodeParms", out var options))
        {
            parameters = document.Resolve(options) as List<object>;
            if ((parameters?.Count ?? 1) != filterCount) throw new InvalidDataException("Filter parameter count mismatch.");
        }

        byte[] decoded = [];
        for (int index = 0; index < filterCount; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            object filter = filters == null ? entry : filters[index];
            object? parameter = parameters == null ? options : parameters[index];
            switch (document.Resolve(filter))
            {
                case "/ASCIIHexDecode": decoded = PdfLegacyFilters.Hex(data.Span, remaining, cancellation); break;
                case "/RunLengthDecode": decoded = PdfLegacyFilters.RunLength(data.Span, remaining, cancellation); break;
                case "/LZWDecode":
                    int earlyChange = 1;
                    if (parameter != null && document.Resolve(parameter) is not "null" &&
                        document.Dictionary(parameter).TryGetValue("/EarlyChange", out var early))
                        earlyChange = int.Parse((string)document.Resolve(early), System.Globalization.CultureInfo.InvariantCulture);
                    decoded = PdfLegacyFilters.Lzw(data.Span, earlyChange, remaining, cancellation);
                    break;
                case "/FlateDecode" when index == 0 && decodedFirstFilter != null:
                case "/CCITTFaxDecode" when filterCount == 1 && decodedFirstFilter != null:
                    decoded = decodedFirstFilter;
                    break;
                case "/FlateDecode":
                    System.Runtime.InteropServices.MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment);
                    using (var source = new MemoryStream(segment.Array!, segment.Offset, segment.Count, false))
                    using (var inflater = new ZLibStream(source, CompressionMode.Decompress))
                    {
                        int? expected = null;
                        if (index == filterCount - 1 && Equals(header.GetValueOrDefault("/Subtype"), "/Image") &&
                            (parameter == null || document.Resolve(parameter) is "null"))
                        {
                            expected = ImageSampleLength(document, header);
                        }
                        decoded = Inflate(inflater, data.Length, expected, remaining, cancellation);
                    }
                    break;
                case "/JBIG2Decode":
                    if (!Equals(header.GetValueOrDefault("/Subtype"), "/Image") || index != filterCount - 1)
                        throw new NotSupportedException("JBIG2 decoding requires a final image filter.");
                    byte[] globals = [];
                    if (parameter != null && document.Resolve(parameter) is not "null" &&
                        document.Dictionary(parameter).TryGetValue("/JBIG2Globals", out var shared))
                    {
                        var globalHeader = document.Dictionary(shared);
                        if (globalHeader.ContainsKey("/Subtype")) throw new InvalidDataException("Invalid JBIG2 global stream subtype.");
                        globals = document.ReadStream(shared, cancellation, ref remaining).Bytes;
                    }
                    decoded = Jbig2Decoder.Decode(data, checked((int)document.Number(header["/Width"])),
                        checked((int)document.Number(header["/Height"])), remaining, cancellation, globals);
                    break;
                case "/CCITTFaxDecode":
                    if (!Equals(header.GetValueOrDefault("/Subtype"), "/Image") || index != filterCount - 1)
                        throw new NotSupportedException("Fax decoding requires an image XObject.");
                    var faxOptions = parameter == null || document.Resolve(parameter) is "null"
                        ? new Dictionary<string, object>() : document.Dictionary(parameter);
                    decoded = new FaxDecoder(data, cancellation).Decode(document, header, faxOptions, remaining);
                    break;
                case "/JPXDecode":
                    if (!Equals(header.GetValueOrDefault("/Subtype"), "/Image") || index != filterCount - 1)
                        throw new NotSupportedException("JPX decoding requires a final image filter.");
                    var jpx = new JpxDecoder(checked((int)document.Number(header["/Width"])), checked((int)document.Number(header["/Height"])), remaining, cancellation);
                    int maskMode=header.TryGetValue("/SMaskInData",out var embeddedMask)?checked((int)document.Number(embeddedMask)):0;
                    if (maskMode is <0 or >2) throw new InvalidDataException("Invalid JPX opacity mode.");
                    int colors=header.TryGetValue("/ColorSpace",out var cs)?PdfSampledImage.ChannelCount(document,document.Resolve(cs)):0;
                    decoded = jpx.Decode(data,maskMode,colors);
                    if (jpx.Profile is {} profile) header["DecodedJpxProfile"]=profile;
                    if (jpx.Opacity is { } opacity) { Charge(ref remaining,opacity.Length); header["DecodedJpxOpacity"]=opacity; }
                    if (!header.ContainsKey("/ColorSpace"))
                        header.Add("/ColorSpace",jpx.Channels switch {1 => "/DeviceGray", 3 => "/DeviceRGB", 4 when jpx.Profile!=null => "/DeviceCMYK", _ => throw new NotSupportedException("Four-channel JPEG 2000 requires a PDF color space.")});
                    if ((jpx.HasMixedPrecision || jpx.Precision != jpx.SampleBits) && header.TryGetValue("/Mask", out var keyMask) && document.Resolve(keyMask) is List<object>)
                        throw new NotSupportedException("Color-key mask with scaled JPEG 2000 samples.");
                    if (PdfSampledImage.ChannelCount(document, document.Resolve(header["/ColorSpace"])) != jpx.Channels ||
                        header.TryGetValue("/BitsPerComponent", out var declared) && document.Number(declared) != jpx.Precision)
                        throw new InvalidDataException("PDF image and JPEG 2000 sample metadata differ.");
                    header["/BitsPerComponent"] = jpx.SampleBits.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "/DCTDecode":
                    if (!Equals(header.GetValueOrDefault("/Subtype"), "/Image") || index != filterCount - 1)
                        throw new NotSupportedException("DCTDecode is supported as the final image filter.");
                    int width = checked((int)document.Number(header["/Width"])), height = checked((int)document.Number(header["/Height"]));
                    int channels = PdfSampledImage.ChannelCount(document, document.Resolve(header["/ColorSpace"]));
                    int? transform = null;
                    if (parameter != null && document.Resolve(parameter) is not "null" &&
                        document.Dictionary(parameter).TryGetValue("/ColorTransform", out var colorTransform))
                        transform = checked((int)document.Number(colorTransform));
                    var jpeg = new JpegDecoder(data, width, height, channels, remaining, cancellation, reduceJpeg);
                    decoded = jpeg.Decode(transform);
                    if (reduceJpeg)
                    {
                        header["/Width"] = jpeg.OutputWidth.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        header["/Height"] = jpeg.OutputHeight.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }
                    break;
                case "/ASCII85Decode":
                    decoded = Ascii85(data.Span, remaining, cancellation);
                    break;
                default: throw new NotSupportedException($"Unsupported PDF stream filter {filter}.");
            }
            Charge(ref remaining, decoded.Length);
            if (parameter != null && document.Resolve(parameter) is not "null")
                decoded = Predictor(document, document.Dictionary(parameter), decoded, cancellation);
            data = decoded;
        }
        return decoded;
    }

    internal static void ValidateImageDimensions(PdfDocument document, Dictionary<string, object> header)
    {
        double width = document.Number(header["/Width"]);
        double height = document.Number(header["/Height"]);
        if (width < 1 || height < 1 || width != Math.Truncate(width) || height != Math.Truncate(height))
            throw new InvalidDataException("Invalid PDF image dimensions.");
        if (width * height > document.Limits.MaxImagePixels)
            throw new InvalidDataException("Embedded image pixel limit exceeded.");
    }

    private static int ImageSampleLength(PdfDocument document, Dictionary<string, object> header)
    {
        bool stencil = header.TryGetValue("/ImageMask", out var mask) && Equals(document.Resolve(mask), "true");
        int bits = header.TryGetValue("/BitsPerComponent", out var bpc) ? checked((int)document.Number(bpc)) : stencil ? 1 : 0;
        if (bits is not (1 or 2 or 4 or 8 or 16)) throw new NotSupportedException("Unsupported image bit depth.");
        int channels = stencil ? 1 : PdfSampledImage.ChannelCount(document, document.Resolve(header["/ColorSpace"]));
        long stride = ((long)document.Number(header["/Width"]) * channels * bits + 7) / 8;
        return checked((int)(stride * (long)document.Number(header["/Height"])));
    }

    private static byte[] Inflate(Stream inflater, int compressedLength, int? expected, long remaining, CancellationToken cancellation)
    {
        long limit = Math.Min(64 * 1024 * 1024, remaining);
        if (expected is int length)
        {
            if (length > limit) throw new InvalidDataException("Image exceeds the decoded stream limit.");
            // Only reserve the entire result when the input already accounts for comparable storage.
            // Highly compressed images grow incrementally as bytes actually arrive.
            if (length <= 4L * compressedLength)
            {
                var bytes = GC.AllocateUninitializedArray<byte>(length);
                int offset = 0;
                while (offset < length)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int read = inflater.Read(bytes.AsSpan(offset, Math.Min(65536, length - offset)));
                    if (read == 0) throw new InvalidDataException("Truncated image samples.");
                    offset += read;
                }
                // Rows are sized by the image dictionary. Some producers append unused samples.
                return bytes;
            }
            using var image = new MemoryStream();
            Span<byte> chunk = stackalloc byte[8192];
            while (image.Length < length)
            {
                cancellation.ThrowIfCancellationRequested();
                int read = inflater.Read(chunk[..(int)Math.Min(chunk.Length, length - image.Length)]);
                if (read == 0) throw new InvalidDataException("Truncated image samples.");
                image.Write(chunk[..read]);
            }
            return image.Length == image.Capacity ? image.GetBuffer() : image.ToArray();
        }

        using var output = new MemoryStream();
        PdfDocument.CopyBounded(inflater, output, cancellation, limit);
        return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
    }

    private static void Charge(ref long remaining, int amount)
    {
        remaining -= amount;
        if (remaining < 0) throw new InvalidDataException("Page exceeds the decoded stream budget.");
    }

    private static byte[] Ascii85(ReadOnlySpan<byte> data, long limit, CancellationToken cancellation)
    {
        using var output = new MemoryStream();
        ulong value = 0;
        int digits = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            byte c = data[i];
            if (c is 0 or 9 or 10 or 12 or 13 or 32) continue;
            if (c == '~' && i + 1 < data.Length && data[i + 1] == '>')
            {
                if (digits == 1) throw new InvalidDataException("Invalid final ASCII85 group.");
                if (digits > 1)
                {
                    for (int j = digits; j < 5; j++) value = value * 85 + 84;
                    WriteGroup(output, value, digits - 1, limit);
                }
                return output.ToArray();
            }
            if (c == 'z' && digits == 0) { WriteGroup(output, 0, 4, limit); continue; }
            if (c < '!' || c > 'u') throw new InvalidDataException("Invalid ASCII85 character.");
            value = value * 85 + c - 33u;
            if (++digits == 5)
            {
                WriteGroup(output, value, 4, limit);
                value = 0;
                digits = 0;
            }
        }
        throw new InvalidDataException("Missing ASCII85 end marker.");
    }

    private static void WriteGroup(Stream output, ulong value, int count, long limit)
    {
        if (output.Length + count > Math.Min(limit, 64 * 1024 * 1024)) throw new InvalidDataException("ASCII85 stream exceeds limit.");
        if (value > uint.MaxValue) throw new InvalidDataException("Invalid ASCII85 group.");
        for (int i = 0; i < count; i++) output.WriteByte((byte)(value >> (24 - i * 8)));
    }

    private static byte[] Predictor(PdfDocument document, Dictionary<string, object> values, byte[] input, CancellationToken cancellation)
    {
        int Get(string key, int fallback) => values.TryGetValue(key, out var value) ? checked((int)document.Number(value)) : fallback;
        int predictor = Get("/Predictor", 1);
        if (predictor == 1) return input;
        int colors = Get("/Colors", 1), columns = Get("/Columns", 1);
        int bits = Get("/BitsPerComponent", 8);
        if (bits is not (1 or 2 or 4 or 8 or 16) || colors is < 1 or > 4)
            throw new NotSupportedException("Unsupported predictor bit depth or component count.");
        if (columns <= 0) throw new InvalidDataException("Invalid predictor columns.");
        int rowSamples = checked(columns * colors);
        int stride = checked((int)(((long)rowSamples * bits + 7) / 8));
        int bytesPerPixel = (colors * bits + 7) / 8;
        if (predictor == 2)
        {
            if (input.Length % stride != 0) throw new InvalidDataException("Invalid TIFF predictor rows.");
            for (int row = 0; row < input.Length; row += stride)
            {
                cancellation.ThrowIfCancellationRequested();
                if (bits == 8)
                {
                    for (int x = colors; x < stride; x++) input[row + x] += input[row + x - colors];
                }
                else
                {
                    for (int x = colors; x < rowSamples; x++)
                    {
                        int current = ReadSample(input.AsSpan(row, stride), x, bits);
                        int previous = ReadSample(input.AsSpan(row, stride), x - colors, bits);
                        WriteSample(input.AsSpan(row, stride), x, bits, current + previous);
                    }
                }
            }
            return input;
        }
        if (predictor is < 10 or > 15) throw new NotSupportedException("Unknown PDF predictor.");
        int encodedStride = checked(stride + 1);
        if (input.Length % encodedStride != 0) throw new InvalidDataException("Invalid PNG predictor rows.");
        var output = new byte[input.Length / encodedStride * stride];
        int pos = 0;
        for (int row = 0; row < output.Length; row += stride)
        {
            cancellation.ThrowIfCancellationRequested();
            int filter = input[pos++];
            if (filter == 0)
            {
                input.AsSpan(pos, stride).CopyTo(output.AsSpan(row));
                pos += stride;
                continue;
            }
            for (int x = 0; x < stride; x++)
            {
                int left = x >= bytesPerPixel ? output[row + x - bytesPerPixel] : 0;
                int up = row > 0 ? output[row + x - stride] : 0;
                int corner = row > 0 && x >= bytesPerPixel ? output[row + x - stride - bytesPerPixel] : 0;
                int prediction = filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Paeth(left, up, corner),
                    _ => throw new InvalidDataException("Invalid PNG predictor filter.")
                };
                output[row + x] = (byte)(input[pos++] + prediction);
            }
        }
        return output;
    }

    private static int ReadSample(ReadOnlySpan<byte> row, int index, int bits)
    {
        if (bits == 16) return row[index * 2] * 256 + row[index * 2 + 1];
        int perByte = 8 / bits, shift = (perByte - 1 - index % perByte) * bits;
        return (row[index / perByte] >> shift) & ((1 << bits) - 1);
    }

    private static void WriteSample(Span<byte> row, int index, int bits, int value)
    {
        if (bits == 16) { row[index * 2] = (byte)(value >> 8); row[index * 2 + 1] = (byte)value; return; }
        int perByte = 8 / bits, shift = (perByte - 1 - index % perByte) * bits, mask = (1 << bits) - 1;
        row[index / perByte] = (byte)((row[index / perByte] & ~(mask << shift)) | ((value & mask) << shift));
    }

    private static int Paeth(int left, int up, int corner)
    {
        int p = left + up - corner;
        int a = Math.Abs(p - left), b = Math.Abs(p - up), c = Math.Abs(p - corner);
        return a <= b && a <= c ? left : b <= c ? up : corner;
    }
}
