using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer;

// Layout tokens keep a variable-length PDF character code together during wrapping and alignment.
internal sealed class PdfWidgetEncoding
{
    private readonly Dictionary<string,(string Bytes,char Token)> _codewords=new(StringComparer.Ordinal);
    // Slot zero is reserved for the literal space. Other tokens start at 256.
    private readonly List<(string Bytes,int Cid)> _encoded = [default];
    private readonly PdfFont _font;
    private readonly PdfParseBudget _budget;
    private readonly string? _cmap;
    // Only probe longer sequences for characters that can start a multi-unit mapping.
    private Dictionary<char,int>? _prefixLengths;

    private void TrackLength(string word)
    {
        if (word.Length < 2) return;
        _prefixLengths ??= [];
        _prefixLengths[word[0]] = Math.Max(word.Length, _prefixLengths.GetValueOrDefault(word[0]));
    }

    internal PdfWidgetEncoding(PdfDocument document,Dictionary<string,object> font,PdfFont face,Func<object,byte[]> read)
    {
        _font=face;
        _budget=document.Budget;
        bool composite=Equals(font["/Subtype"],"/Type0");
        if (font.TryGetValue("/ToUnicode",out var reference)) PdfUnicodeMap.Read(document, reference, read, (bytes, text) =>
        {
            if (_codewords.Count >= 131072) throw new InvalidDataException("Oversized ToUnicode mapping.");
            TrackLength(text);
            _codewords[text] = (bytes, default);
        });
        if (composite) _cmap=document.Resolve(font["/Encoding"]) as string;
        else
        {
            var unicode=PdfFontEncoding.Map(document,font.GetValueOrDefault("/Encoding"));
            for (int i=0;i<unicode.Length;i++)
                if (unicode[i]!=0)
                {
                    string word = char.ConvertFromUtf32(unicode[i]);
                    if (_prefixLengths != null) TrackLength(word);
                    _codewords.TryAdd(word, (((char)i).ToString(), default));
                }
        }
    }


    internal char[] Encode(string label,bool multiline)
    {
        if (label.Length == 0) return [];
        var result = new char[label.Length];
        int count = Encode(label, multiline, result);
        return count == result.Length ? result : result.AsSpan(0, count).ToArray();
    }

    internal char EncodeGlyph(ReadOnlySpan<char> glyph)
    {
        if (glyph.IsEmpty || glyph.Length > 2) throw new ArgumentOutOfRangeException(nameof(glyph));
        Span<char> tokens = stackalloc char[2];
        Encode(glyph, false, tokens);
        return tokens[0];
    }

    private int Encode(ReadOnlySpan<char> label, bool multiline, Span<char> result)
    {
        var lookup = _codewords.GetAlternateLookup<ReadOnlySpan<char>>();
        int count = 0;
        for (int i=0;i<label.Length;)
        {
            _budget.Value();
            if (multiline && label[i]=='\n') {result[count++]='\n';i++;continue;}
            int len = 1;
            if (_prefixLengths != null && _prefixLengths.TryGetValue(label[i], out int longest))
                len = Math.Min(longest, label.Length - i);
            string? word = null;
            (string Bytes, char Token) entry = default;
            for (;len>0;len--)
                if (lookup.TryGetValue(label.Slice(i,len), out word, out entry)) break;

            if (entry.Token != default)
            {
                result[count++] = entry.Token;
                i += len;
                continue;
            }

            string? bytes = entry.Bytes;
            if (bytes==null)
            {
                if (Rune.DecodeFromUtf16(label[i..], out var rune, out _) != System.Buffers.OperationStatus.Done)
                    rune = Rune.GetRuneAt(label.ToString(), i); // Preserve the runtime exception for malformed UTF-16.
                len=rune.Utf16SequenceLength;
                word=rune.ToString();
                if (_cmap==null) throw new NotSupportedException("Character missing from widget font encoding.");
                bytes = EncodeRune(rune, _cmap);
                _codewords[word]=(bytes, default);
                TrackLength(word);
            }
            if (_encoded.Count + 255 > char.MaxValue) throw new InvalidDataException("Too many distinct widget glyphs.");
            char id=word==" "?' ':(char)(_encoded.Count + 255);
            int cursor=0;
            int code=_font.ReadCode(bytes,ref cursor);
            if (cursor!=bytes.Length) throw new InvalidDataException("Widget character code does not match its font encoding.");
            _codewords[word!]=(bytes,id);
            if (id == ' ') _encoded[0] = (bytes,code);
            else _encoded.Add((bytes,code));
            result[count++]=id;
            i+=len;
        }
        return count;
    }

    private string EncodeRune(Rune rune, string cmap)
    {
        Span<byte> raw = stackalloc byte[4];
        int length;
        if (cmap.Contains("-UTF16-",StringComparison.Ordinal) || cmap.Contains("-UCS2-",StringComparison.Ordinal))
        {
            Span<char> chars = stackalloc char[2];
            int count = rune.EncodeToUtf16(chars);
            length = Encoding.BigEndianUnicode.GetBytes(chars[..count], raw);
        }
        else if (cmap.Contains("-UTF8-",StringComparison.Ordinal))
            length = rune.EncodeToUtf8(raw);
        else if (cmap.Contains("-UTF32-",StringComparison.Ordinal))
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(raw, rune.Value);
            length = 4;
        }
        else if (cmap is "/Identity-H" or "/Identity-V")
        {
            int cid = _font.IdentityCidForUnicode(rune.Value);
            if (cid < 0) throw new NotSupportedException("Character missing from embedded widget font.");
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(raw, (ushort)cid);
            length = 2;
        }
        else throw new NotSupportedException("Composite widget character has no Unicode mapping.");
        return Encoding.Latin1.GetString(raw[..length]);
    }

    internal float Width(char token)=>token=='\n'?0:_font.Width(_encoded[token == ' ' ? 0 : token - 255].Cid);
    internal string Bytes(char token) => _encoded[token == ' ' ? 0 : token - 255].Bytes;

    internal string Bytes(string tokens)
    {
        if (tokens.Length == 1) return Bytes(tokens[0]);
        int length = 0;
        foreach (char token in tokens) length = checked(length + Bytes(token).Length);
        return string.Create(length, (tokens, encoding: this), static (destination, state) =>
        {
            foreach (char token in state.tokens)
            {
                string bytes = state.encoding.Bytes(token);
                if (bytes.Length == 1) destination[0] = bytes[0];
                else bytes.AsSpan().CopyTo(destination);
                destination = destination[bytes.Length..];
            }
        });
    }
}
