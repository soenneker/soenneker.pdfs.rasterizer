using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer;

// Layout tokens keep a variable-length PDF character code together during wrapping and alignment.
internal sealed class PdfWidgetEncoding
{
    private readonly Dictionary<string,string> _codewords=new(StringComparer.Ordinal);
    private readonly Dictionary<string,char> _tokens=new(StringComparer.Ordinal);
    private readonly Dictionary<char,(string Bytes,int Cid)> _encoded=[];
    private readonly PdfFont _font;
    private readonly PdfParseBudget _budget;
    private readonly string? _cmap;
    private int _longest=1, _next=256;

    internal PdfWidgetEncoding(PdfDocument document,Dictionary<string,object> font,PdfFont face,Func<object,byte[]> read)
    {
        _font=face;
        _budget=document.Budget;
        bool composite=Equals(font["/Subtype"],"/Type0");
        if (font.TryGetValue("/ToUnicode",out var reference)) ReadMap(document,reference,read,0);
        if (composite) _cmap=document.Resolve(font["/Encoding"]) as string;
        else
        {
            var unicode=PdfFontEncoding.Map(document,font.GetValueOrDefault("/Encoding"));
            for (int i=0;i<unicode.Length;i++)
                if (unicode[i]!=0) _codewords.TryAdd(char.ConvertFromUtf32(unicode[i]),((char)i).ToString());
        }
    }

    private void ReadMap(PdfDocument document,object reference,Func<object,byte[]> read,int depth)
    {
        if (depth>=16) throw new InvalidDataException("Excessive ToUnicode inheritance.");
        var dict=document.Dictionary(reference);
        if (dict.TryGetValue("/UseCMap",out var parent)) ReadMap(document,parent,read,depth+1);
        var reader=new PdfReader(read(reference),_budget);
        string Hex() {reader.Expect("<");return reader.ReadString("<");}
        int count=0;
        var utf16=new UnicodeEncoding(true,false,true);
        for (string op=reader.Token();op!="";op=reader.Token())
        {
            if (int.TryParse(op,NumberStyles.None,CultureInfo.InvariantCulture,out int n)) {count=n;continue;}
            if (op is not ("beginbfchar" or "beginbfrange")) {count=0;continue;}
            if (count>65536) throw new InvalidDataException("Oversized ToUnicode table.");
            for (int i=0;i<count;i++)
            {
                var low=Hex();
                var high=op=="beginbfchar"?low:Hex();
                if (low.Length is <1 or >4 || low.Length!=high.Length) throw new InvalidDataException("Invalid ToUnicode source code.");
                static uint Number(string raw) {uint v=0;foreach (char c in raw) v=v*256+c;return v;}
                uint start=Number(low),end=Number(high);
                if (end<start || end-start>=65536) throw new InvalidDataException("Invalid ToUnicode range.");
                string token=reader.Token();
                bool array=token=="[";
                if (!array && token!="<") throw new InvalidDataException("Invalid ToUnicode destination.");
                byte[] dest=array?[]:Encoding.Latin1.GetBytes(reader.ReadString("<"));
                for (uint j=0;j<=end-start;j++)
                {
                    _budget.Value();
                    if (array) dest=Encoding.Latin1.GetBytes(Hex());
                    if (dest.Length is <2 or >64 || dest.Length%2!=0) throw new InvalidDataException("Invalid ToUnicode character sequence.");
                    var text=utf16.GetString(dest);
                    _longest=Math.Max(_longest,text.Length);
                    var bytes=string.Create(low.Length,start+j,static (span,v)=>
                    {for (int k=span.Length-1;k>=0;k--) {span[k]=(char)(v&255);v>>=8;}});
                    if (_codewords.Count>=131072) throw new InvalidDataException("Oversized ToUnicode mapping.");
                    _codewords[text]=bytes;
                    if (!array && j<end-start)
                        for (int k=dest.Length-1;k>=0 && ++dest[k]==0;k--) {}
                }
                if (array) reader.Expect("]");
            }
            reader.Expect(op=="beginbfchar"?"endbfchar":"endbfrange");
            count=0;
        }
    }

    internal char[] Encode(string label,bool multiline)
    {
        var result=new List<char>(label.Length);
        for (int i=0;i<label.Length;)
        {
            _budget.Value();
            if (multiline && label[i]=='\n') {result.Add('\n');i++;continue;}
            int len=Math.Min(_longest,label.Length-i);
            string? word=null,bytes=null;
            for (;len>0;len--)
            {
                word=label.Substring(i,len);
                if (_codewords.TryGetValue(word,out bytes)) break;
            }
            if (bytes==null)
            {
                var rune=Rune.GetRuneAt(label,i);
                len=rune.Utf16SequenceLength;
                word=rune.ToString();
                if (_cmap==null) throw new NotSupportedException("Character missing from widget font encoding.");
                byte[] raw;
                if (_cmap.Contains("-UTF16-",StringComparison.Ordinal) || _cmap.Contains("-UCS2-",StringComparison.Ordinal))
                    raw=Encoding.BigEndianUnicode.GetBytes(word);
                else if (_cmap.Contains("-UTF8-",StringComparison.Ordinal)) raw=Encoding.UTF8.GetBytes(word);
                else if (_cmap.Contains("-UTF32-",StringComparison.Ordinal)) raw=new UTF32Encoding(true,false).GetBytes(word);
                else if (_cmap is "/Identity-H" or "/Identity-V")
                {
                    int cid = _font.IdentityCidForUnicode(rune.Value);
                    if (cid < 0) throw new NotSupportedException("Character missing from embedded widget font.");
                    raw = [(byte)(cid >> 8), (byte)cid];
                }
                else throw new NotSupportedException("Composite widget character has no Unicode mapping.");
                bytes=Encoding.Latin1.GetString(raw);
                _codewords[word]=bytes;
                _longest=Math.Max(_longest,len);
            }
            if (!_tokens.TryGetValue(word!,out char id))
            {
                if (_next>char.MaxValue) throw new InvalidDataException("Too many distinct widget glyphs.");
                id=word==" "?' ':(char)_next++;
                int cursor=0;
                int cid=_font.ReadCode(bytes,ref cursor);
                if (cursor!=bytes.Length) throw new InvalidDataException("Widget character code does not match its font encoding.");
                _tokens.Add(word!,id);
                _encoded[id]=(bytes,cid);
            }
            result.Add(id);
            i+=len;
        }
        return result.ToArray();
    }

    internal float Width(char token)=>token=='\n'?0:_font.Width(_encoded[token].Cid);
    internal string Bytes(string tokens)
    {
        var result=new StringBuilder(tokens.Length);
        foreach (char token in tokens) result.Append(_encoded[token].Bytes);
        return result.ToString();
    }
}
