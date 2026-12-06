using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer;

internal static class PdfUnicodeMap
{
    internal static void Read(PdfDocument document,object reference,Func<object,byte[]> read,Action<string, string> add, int depth = 0)
    {
        if (depth>=16) throw new InvalidDataException("Excessive ToUnicode inheritance.");
        var dict=document.Dictionary(reference);
        if (dict.TryGetValue("/UseCMap",out var parent)) Read(document,parent,read,add,depth+1);
        var reader=new PdfReader(read(reference),document.Budget);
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
                    document.Budget.Value();
                    if (array) dest=Encoding.Latin1.GetBytes(Hex());
                    if (dest.Length is <2 or >64 || dest.Length%2!=0) throw new InvalidDataException("Invalid ToUnicode character sequence.");
                    var text=utf16.GetString(dest);
                    var bytes=string.Create(low.Length,start+j,static (span,v)=>
                    {for (int k=span.Length-1;k>=0;k--) {span[k]=(char)(v&255);v>>=8;}});
                    add(bytes, text);
                    if (!array && j<end-start)
                        for (int k=dest.Length-1;k>=0 && ++dest[k]==0;k--) {}
                }
                if (array) reader.Expect("]");
            }
            reader.Expect(op=="beginbfchar"?"endbfchar":"endbfrange");
            count=0;
        }
    }
}
