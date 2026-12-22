using System;
using System.Collections.Generic;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfReader(byte[] data, PdfParseBudget budget, int position = 0, int? end = null)
{
    internal int Position { get; private set; } = position;

    private readonly int _end = end ?? data.Length;
    private int _objectsRead;

    private static bool Space(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;
    private static bool Delimiter(byte c) => Space(c) || "()<>[]{}/%".Contains((char)c);

    private static readonly SearchValues<byte> TokenDelimiters = SearchValues.Create("\0\t\n\f\r ()<>[]{}/%"u8);
    private static readonly SearchValues<byte> StringSpecials = SearchValues.Create("()\\\r"u8);

    private static readonly string[] SingleTokens = CreateSingleTokens();

    private static string[] CreateSingleTokens()
    {
        var tokens = new string[128];
        for (int i = 0; i < tokens.Length; i++)
            tokens[i] = ((char)i).ToString();
        return tokens;
    }

    internal string Token()
    {
        int entry = Position;
        while (Position < _end)
        {
            if ((Position & 16383) == 0) budget.Cancellation.ThrowIfCancellationRequested();
            if (Space(data[Position])) { Position++; continue; }
            if (data[Position] != '%') break;
            while (Position < _end && data[Position] is not (10 or 13))
            {
                Position++;
                if ((Position & 16383) == 0) budget.Cancellation.ThrowIfCancellationRequested();
            }
        }
        if (Position == _end) { budget.Scan(Position - entry); return ""; }
        int start = Position;
        byte first = data[Position++];
        if ((first is 60 or 62) && Position < _end && data[Position] == first) Position++;
        else if (first == '/' || !Delimiter(first))
        {
            int available = Math.Min(_end - Position, 65536);
            int delimiter = data.AsSpan(Position, available).IndexOfAny(TokenDelimiters);
            Position += delimiter < 0 ? available : delimiter;
            if (Position - start > 65536) throw new InvalidDataException("PDF token exceeds 64 KiB.");
        }
        budget.Scan(Position - entry);
        int length = Position - start;
        if (length == 1 && first < SingleTokens.Length) return SingleTokens[first];
        if (length == 2)
        {
            byte second = data[start + 1];
            if (first is >= (byte)'1' and <= (byte)'9' && char.IsAsciiDigit((char)second))
                return ((first - '0') * 10 + second - '0').ToString(CultureInfo.InvariantCulture);
            string? common = ((char)first, (char)second) switch
            {
                ('<', '<') => "<<", ('>', '>') => ">>", ('r', 'e') => "re", ('r', 'g') => "rg",
                ('B', 'T') => "BT", ('E', 'T') => "ET", ('T', 'f') => "Tf", ('T', 'j') => "Tj",
                ('T', 'J') => "TJ", ('T', 'd') => "Td", ('T', 'm') => "Tm", ('D', 'o') => "Do",
                ('c', 'm') => "cm", ('g', 's') => "gs", _ => null
            };
            if (common != null) return common;
        }
        if (first == '/')
        {
            ReadOnlySpan<byte> token = data.AsSpan(start, length);
            int escape = token.IndexOf((byte)'#');
            if (escape >= 0)
                return DecodeName(token, escape);
        }

        return Encoding.Latin1.GetString(data, start, length);
    }

    private static string DecodeName(ReadOnlySpan<byte> value, int escape)
    {
        static int HexDigit(byte digit)
        {
            int number = digit - '0';
            if ((uint)number <= 9)
                return number;
            int letter = (digit | 0x20) - 'a';
            return (uint)letter <= 5 ? letter + 10 : -1;
        }

        byte[]? rented = null;
        Span<byte> decoded = value.Length <= 256 ? stackalloc byte[256] : (rented = ArrayPool<byte>.Shared.Rent(value.Length));
        try
        {
            value[..escape].CopyTo(decoded);
            int written = escape;
            for (int i = escape; i < value.Length; i++)
            {
                byte current = value[i];
                if (current == '#')
                {
                    if (i + 2 >= value.Length)
                        throw new InvalidDataException("Invalid escape in PDF name.");

                    int high = HexDigit(value[++i]);
                    int low = HexDigit(value[++i]);
                    if ((high | low) < 0)
                        throw new InvalidDataException("Invalid escape in PDF name.");
                    current = (byte)((high << 4) | low);
                }

                decoded[written++] = current;
            }

            return Encoding.Latin1.GetString(decoded[..written]);
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal string ReadString(string token)
    {
        // Plain literal strings can be decoded directly from the PDF. Keep
        // lookahead local so the normal scan accounting still applies to long strings.
        if (token == "(")
        {
            int untilBudgetCheck = 4096 - (Position & 4095);
            var prefix = data.AsSpan(Position, Math.Min(untilBudgetCheck, _end - Position));
            int special = prefix.IndexOfAny(StringSpecials);
            if (special >= 0 && prefix[special] == ')')
            {
                if ((Position & 4095) == 0) budget.Scan(4096);
                Position += special + 1;
                return Encoding.Latin1.GetString(prefix[..special]);
            }
        }
        return ReadEncodedString(token);
    }

    private string ReadEncodedString(string token)
    {
        int start = Position;
        using var bytes = new PdfByteBuffer(stackalloc byte[256]);
        if (token == "<")
        {
            // Decode contiguous pairs in blocks. Resume scalar parsing at the first
            // block containing whitespace, a terminator, or a malformed digit.
            const int block = 256;
            while (_end - Position >= block && Position - start <= 4 * 1024 * 1024 - block &&
                   bytes.TryWriteHexBlock(data.AsSpan(Position, block)))
            {
                if (4096 - (Position & 4095) < block || (Position & 4095) == 0) budget.Scan(4096);
                Position += block;
            }

            int high = -1;
            while (Position < _end)
            {
                if (Position - start > 4 * 1024 * 1024) throw new InvalidDataException("PDF text operand exceeds 4 MiB.");
                if ((Position & 4095) == 0) budget.Scan(4096);
                byte c = data[Position++];
                if (c == '>')
                {
                    if (high >= 0) bytes.WriteByte((byte)(high << 4));
                    return Encoding.Latin1.GetString(bytes.Written);
                }
                if (Space(c)) continue;
                int digit = System.Uri.FromHex((char)c);
                if (high < 0) high = digit;
                else { bytes.WriteByte((byte)(high * 16 + digit)); high = -1; }
            }
        }
        else
        {
            int level = 1;
            while (Position < _end)
            {
                if (Position - start > 4 * 1024 * 1024) throw new InvalidDataException("PDF text operand exceeds 4 MiB.");
                if ((Position & 4095) == 0) budget.Scan(4096);
                byte c = data[Position++];
                if (c == '(') level++;
                else if (c == ')' && --level == 0) return Encoding.Latin1.GetString(bytes.Written);
                if (c == '\\')
                {
                    if (Position == _end) break;
                    c = data[Position++];
                    if (c is 10 or 13)
                    {
                        if (c == 13 && Position < _end && data[Position] == 10) Position++;
                        continue;
                    }
                    if (c is >= 48 and <= 55)
                    {
                        int value = c - 48;
                        for (int i = 1; i < 3 && Position < _end && data[Position] is >= 48 and <= 55; i++)
                            value = value * 8 + data[Position++] - 48;
                        c = (byte)value;
                    }
                    else c = c switch { 110 => 10, 114 => 13, 116 => 9, 98 => 8, 102 => 12, _ => c };
                }
                else if (c == 13)
                {
                    if (Position < _end && data[Position] == 10) Position++;
                    c = 10;
                }
                bytes.WriteByte(c);
            }
        }
        throw new InvalidDataException("Unterminated PDF text string.");
    }

    internal Memory<byte> Type1Binary(int length)
    {
        if (Position >= _end || !Space(data[Position++]) || length < 0 || length > _end - Position)
            throw new InvalidDataException("Invalid Type 1 binary string length.");
        var result = data.AsMemory(Position, length);
        Position += length;
        return result;
    }

    // Composite operands need lookahead inside BX/EX: extension operators can
    // take arbitrary PDF objects, while TJ and d have specialized readers.
    internal bool SkipExtensionOperands(string first)
    {
        int start = Position;
        string token = first;
        while (true)
        {
            if (token.Length == 0) throw new EndOfStreamException();
            if (token is "[" or "<<" or "(" or "<") Value(firstToken: token);
            else if (token[0] is not ('/' or '+' or '-' or '.') && !char.IsAsciiDigit(token[0]) &&
                     token is not ("null" or "true" or "false"))
            {
                if (token is not ("TJ" or "d" or "Tj" or "'" or "\"" or "BDC" or "DP")) return true;
                Position = start;
                return false;
            }
            token = Token();
        }
    }

    internal void Expect(string expected)
    {
        if (Token() != expected) throw new InvalidDataException($"Expected {expected}.");
    }

    internal int Integer() => int.Parse(Token(), NumberStyles.None, CultureInfo.InvariantCulture);

    internal object Value(int depth = 0, string? firstToken = null)
    {
        budget.Value();
        if (++_objectsRead > 250_000) throw new InvalidDataException("PDF object exceeds the item limit.");
        if (depth > 64) throw new InvalidDataException("PDF object nesting limit exceeded.");
        string token = firstToken ?? Token();
        if (token == "<<")
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            for (string key = Token(); key != ">>"; key = Token())
            {
                if (!key.StartsWith('/')) throw new InvalidDataException("Expected dictionary key.");
                var value = Value(depth + 1);
                if (!dict.TryAdd(key, value) && !(value is string name && name.StartsWith('/') && Equals(dict[key], name)))
                    throw new InvalidDataException($"Conflicting or repeated PDF dictionary entry {key}.");
            }
            return dict;
        }
        if (token == "[")
        {
            var items = new List<object>();
            while (true)
            {
                string item = Token();
                if (item == "]") return items;
                items.Add(Value(depth + 1, item));
            }
        }
        if (token is "(" or "<")
        {
            int start = Position - 1, level = 1;
            while (Position < _end)
            {
                if ((Position & 4095) == 0) budget.Scan(4096);
                byte c = data[Position++];
                if (token == "<")
                {
                    if (c != '>') continue;
                }
                else
                {
                    if (c == 92 && Position < _end) { Position++; continue; }
                    if (c == '(') level++;
                    if (c != ')' || --level != 0) continue;
                }
                return data.AsMemory(start, Position - start);
            }
            throw new InvalidDataException("Unterminated PDF string.");
        }
        if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            int mark = Position;
            if (int.TryParse(Token(), NumberStyles.None, CultureInfo.InvariantCulture, out int generation) && Token() == "R")
                return new PdfReference(number, generation);
            Position = mark;
        }
        if (token.Length == 0) throw new EndOfStreamException();
        return token;
    }

    internal ReadOnlyMemory<byte> InlineSamples(PdfDocument document, Dictionary<string, object> header, int? declaredLength, string? filter, long remaining, out byte[]? decodedFirst)
    {
        if (Position >= _end || !Space(data[Position])) throw new InvalidDataException("Missing inline image separator.");
        if (data[Position++] == 13 && Position < _end && data[Position] == 10) Position++;
        var rest = data.AsSpan(Position, _end - Position);
        PdfStreamFilters.ValidateImageDimensions(document, header);
        decodedFirst = null;
        int length;
        if (declaredLength == null && filter == "/FlateDecode")
        {
            // On a seekable stream .NET 11 rewinds inflater read-ahead at end-of-stream.
            // This locates EI without searching arbitrary binary data or inflating twice.
            using var source = new MemoryStream(data, Position, rest.Length, false);
            using var inflater = new ZLibStream(source, CompressionMode.Decompress, true);
            using var output = new MemoryStream();
            PdfDocument.CopyBounded(inflater, output, budget.Cancellation, remaining);
            length = checked((int)source.Position);
            budget.Scan(length);
            decodedFirst = output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
        }
        else if (declaredLength == null && filter == "/CCITTFaxDecode")
        {
            object? options = header.TryGetValue("/DecodeParms", out var item) ? document.Resolve(item) : null;
            if (options is List<object> list && list.Count == 1) options = document.Resolve(list[0]);
            var settings = options is null or "null" ? new Dictionary<string, object>() : document.Dictionary(options);
            var fax = new FaxDecoder(data.AsMemory(Position, rest.Length), budget.Cancellation);
            decodedFirst = fax.Decode(document, header, settings, remaining);
            length = fax.FinishInline(document, settings);
            budget.Scan(length);
        }
        else length = declaredLength ?? InlineEncodedLength(rest, filter);
        if (length < 0 || length > rest.Length) throw new InvalidDataException("Truncated inline image.");
        var samples = data.AsMemory(Position, length);
        Position += length;
        if (Position >= _end || !Space(data[Position])) throw new InvalidDataException("Missing inline image terminator.");
        Expect("EI");
        return samples;
    }

    private int InlineEncodedLength(ReadOnlySpan<byte> bytes, string? filter)
    {
        // Use the codec terminator. Binary samples and compressed payloads may legally contain EI.
        if (filter == "/ASCII85Decode" || filter == "/ASCIIHexDecode")
        {
            ReadOnlySpan<byte> end = filter == "/ASCII85Decode" ? "~>"u8 : ">"u8;
            int pos = bytes.IndexOf(end);
            if (pos < 0) throw new InvalidDataException("Missing inline ASCII filter terminator.");
            budget.Scan(pos + end.Length);
            return pos + end.Length;
        }
        if (filter == "/RunLengthDecode")
        {
            for (int pos = 0; pos < bytes.Length;)
            {
                int n = bytes[pos++];
                if (n == 128) return pos;
                int length = n < 128 ? n + 1 : 1;
                budget.Scan(length + 1);
                pos += length;
            }
            throw new InvalidDataException("Truncated inline RunLength image.");
        }
        throw new NotSupportedException("Inline image filter has no supported framing or explicit length.");
    }

    internal ReadOnlyMemory<byte> Stream(int length)
    {
        Expect("stream");
        if (Position < _end && data[Position] == 13) Position++;
        if (Position >= _end || data[Position++] != 10 || length < 0 || length > _end - Position)
            throw new InvalidDataException("Invalid PDF stream boundary.");
        var bytes = data.AsMemory(Position, length);
        Position += length;
        Expect("endstream");
        return bytes;
    }
}
