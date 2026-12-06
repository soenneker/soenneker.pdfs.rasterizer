"""Regenerate with Poppler, Ghostscript, OpenJPEG, Pillow, ReportLab, pikepdf, and PyMuPDF."""
from pathlib import Path
import base64
import gzip
import io
from PIL import Image
import subprocess
import tempfile
import zlib

import pymupdf
import pikepdf
import reportlab
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen.canvas import Canvas

ROOT = Path(__file__).resolve().parent


def stream(data, header="", compressed=False):
    if isinstance(data, str):
        data = data.encode("ascii")
    if compressed:
        data = zlib.compress(data)
        header += " /Filter /FlateDecode"
    return f"<< /Length {len(data)} {header} >>\nstream\n".encode() + data + b"\nendstream"


def write(name, objects, *, trailer=""):
    pdf = bytearray(b"%PDF-1.4\n%\xe2\xe3\xcf\xd3\n")
    offsets = []
    for i, obj in enumerate(objects, 1):
        offsets.append(len(pdf))
        if isinstance(obj, str):
            obj = obj.encode("ascii")
        pdf.extend(f"{i} 0 obj\n".encode() + obj + b"\nendobj\n")
    xref = len(pdf)
    pdf.extend(f"xref\n0 {len(objects)+1}\n0000000000 65535 f \n".encode())
    for pos in offsets:
        pdf.extend(f"{pos:010} 00000 n \n".encode())
    pdf.extend(f"trailer\n<< /Size {len(objects)+1} /Root 1 0 R {trailer} >>\nstartxref\n{xref}\n%%EOF\n".encode())
    (ROOT / (name+".pdf")).write_bytes(pdf)


def single(name, ops, *, extra="", inherited="", contents="4 0 R", objects=(), compressed=False):
    write(name, ["<< /Type /Catalog /Pages 2 0 R >>",
                 f"<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 96 64] {inherited} >>",
                 f"<< /Type /Page /Parent 2 0 R /Contents {contents} {extra} >>",
                 stream(ops, compressed=compressed), *objects])


def xfa_fixtures():
    # Original script-free invoice. Its PDF page tree has one blank shell page.
    template = """<template xmlns="http://www.xfa.org/schema/xfa-template/3.3/">
      <subform name="Invoice" layout="tb"><pageSet><pageArea name="Page">
      <medium short="160pt" long="240pt" orientation="landscape"/><contentArea x="10pt" y="32pt" w="220pt" h="72pt"/>
      <draw x="10pt" y="6pt" w="200pt" h="16pt"><value><text>Invoice</text></value>
      <font typeface="Helvetica" size="12pt"/></draw></pageArea></pageSet>
      <subform layout="table" columnWidths="100pt 120pt"><subform name="Item" layout="row">
      <occur min="0" max="-1"/><field name="Code" w="100pt" h="24pt"><ui><textEdit/></ui>
      <font typeface="Helvetica" size="10pt"/></field><field name="Detail" w="120pt" h="24pt">
      <ui><textEdit multiLine="1"/></ui><font typeface="Helvetica" size="10pt"/></field>
      </subform></subform></subform></template>"""
    config = '<config xmlns="http://www.xfa.org/schema/xci/3.0/"><present><pdf><dynamicRender>required</dynamicRender></pdf></present></config>'
    for n in (0, 1, 4):
        rows = "".join(f"<Item><Code>Item {i+1}</Code><Detail>Line {i+1}&#10;Saved value</Detail></Item>" for i in range(n))
        data = f'<xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><Invoice>{rows}</Invoice></xfa:data></xfa:datasets>'
        if n == 1:
            packets = "5 0 R"
            streams = [stream('<xdp:xdp xmlns:xdp="http://ns.adobe.com/xdp/">' + config + template + data + '</xdp:xdp>')]
        else:
            packets = "[(config) 5 0 R (template) 6 0 R (datasets) 7 0 R]"
            streams = [stream(config), stream(template), stream(data)]
        write(f"xfa-invoice-{n}", [f"<< /Type /Catalog /Pages 2 0 R /NeedsRendering true /AcroForm << /Fields [] /XFA {packets} >> >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] >>", "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 240 160] /Contents 4 0 R >>", stream(""), *streams])

def print_state_inline_image():
    samples = zlib.compress(bytes([255, 0, 0]))
    single("print-state-inline-image",
           b"/GS gs /RelativeColorimetric ri q 16 0 0 16 0 0 cm BI /W 1 /H 1 /BPC 8 /CS /RGB /F /Fl ID "
           + samples + b" EI Q 0 g 24 0 16 16 re f",
           extra="/Resources << /ExtGState << /GS 5 0 R >> >>",
           objects=["<< /Type /ExtGState /Type /ExtGState /OPM 1 /op false /HT /Default /SA true >>"])


def fine_stroke_clip():
    single("fine-stroke-clip", "q 32 20 m 54 20 l 32 42 l h W n "
           "q 26 22 32 18 re W n 1 0 0 rg 0 0 96 64 re f Q Q "
           "0 G .25 w 8 12 m 72 12 l 78 18 l S")


def preview_fixtures():
    fine_stroke_clip()
    print_state_inline_image()
    xfa_fixtures()
    single("rectangular-clip-budget","q 4 4 80 48 re W n 8 8 8 8 re f Q "*12)
    single("mixed-rectangular-clips",
           "q 8 8 80 48 re 40 24 16 16 re W* n q 24 8 48 40 re W n 0 0 1 rg 0 0 96 64 re f "
           "q 8 48 8 8 re W n 1 0 0 rg 0 0 96 64 re f Q Q 0 1 0 rg 8 8 80 4 re f Q")
    single("subpixel-table-rules","0 g 8 16.0625 64 .125 re f 12.8125 24 .125 24 re f")
    for name in ("classic","stream"):
        prefixed=ROOT/("prefixed-index-"+name+".pdf")
        if name=="classic":
            single(prefixed.stem,".75 0 0 rg 8 16 32 24 re f")
        else:
            with pikepdf.open(io.BytesIO((ROOT/"prefixed-index-classic.pdf").read_bytes().split(b"\r\n",1)[1])) as doc:
                doc.save(prefixed,object_stream_mode=pikepdf.ObjectStreamMode.generate,deterministic_id=True)
        prefixed.write_bytes(b"# Print job preamble\r\n"+prefixed.read_bytes())
    single("damaged-index-pointer","0 0 1 rg 12 12 44 20 re f")
    damaged=ROOT/"damaged-index-pointer.pdf"
    head,tail=damaged.read_bytes().rsplit(b"startxref",1)
    damaged.write_bytes(head+b"startxref\n999999999\n%%EOF\n")
    write("preview-page-recovery",[
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 2 /MediaBox [0 0 96 64] >>",
        "<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>",stream("UnknownPaint"),
        "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>",stream("0 0 1 rg 8 8 24 48 re f")])
    write("unsupported-dynamic-form",[
        "<< /Type /Catalog /Pages 2 0 R /NeedsRendering true /AcroForm << /Fields [] /XFA 5 0 R >> >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 96 64] >>",
        "<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>",stream(""),stream("<xdp:xdp xmlns:xdp='http://ns.adobe.com/xdp/'/>")])
    for name,flags in [("serif",98),("mono",262177)]:
        single("preview-substitute-"+name,"BT /F 18 Tf 6 28 Td (Acme) Tj ET",
               extra="/Resources << /Font << /F 5 0 R >> >>",objects=[
                   "<< /Type /Font /Subtype /TrueType /BaseFont /AbsentFace /Encoding /WinAnsiEncoding /FontDescriptor 6 0 R >>",
                   f"<< /Type /FontDescriptor /FontName /AbsentFace /Flags {flags} /FontBBox [-50 -200 1100 800] /Ascent 800 /Descent -200 /ItalicAngle 0 /CapHeight 700 /StemV 70 >>"])

def customer_upload_fixtures():
    samples = bytes([0x1b, 0xe4])
    palette = bytes.fromhex("002040 e0a040 008040 e00040")
    attributes = "/Type /XObject /Subtype /Image /Width 4 /Height 2 /BitsPerComponent 2"
    paint = "q 64 0 0 32 16 16 cm /Im Do Q"
    resources = "/Resources << /XObject << /Im 5 0 R >> >>"
    single("indexed-string", paint, extra=resources, objects=[stream(samples,
           attributes+" /ColorSpace [/Indexed /DeviceRGB 3 <"+palette.hex()+">]")])
    single("indexed-stream", paint, extra=resources, objects=[stream(samples,
           attributes+" /ColorSpace [/Indexed /DeviceRGB 3 6 0 R]"),stream(palette,compressed=True)])
    resource = "/Resources << /ColorSpace << /BrandRGB /DeviceRGB >> >>"
    single("named-rgb", "/BrandRGB cs 1 0 0 scn 0 0 32 64 re f q /DeviceGray cs 0.5 sc 32 0 32 64 re f Q 0 0 1 sc 64 0 32 64 re f",extra=resource)
    # The sample data contains a whitespace-delimited EI sequence; it is image data.
    single("inline-raw-rgb", b"q 64 0 0 32 16 16 cm BI /W 2 /H 1 /BPC 8 /CS /RGB ID\n EI xy\nEI Q")
    single("inline-gray-stencil",b"q 1 0 0 rg 64 0 0 32 16 16 cm BI /W 4 /H 2 /IM true ID\n\x90\x60\nEI Q")

    encoded = base64.a85encode(zlib.compress(bytes.fromhex("ff00000080ff"))) + b"~>"
    single("inline-filter-chain", b"q 64 0 0 32 16 16 cm BI /W 2 /H 1 /BPC 8 /CS /RGB /F [/A85 /Fl] ID\n"
           + encoded + b"\nEI Q")

    ink = Image.new("CMYK",(4,2))
    ink.putdata([(255,0,0,0),(0,255,0,80),(0,0,255,64),(0,0,0,128)]*2)
    hdr = "/Type /XObject /Subtype /Image /Width 4 /Height 2 /BitsPerComponent 8 /ColorSpace /DeviceCMYK"
    single("device-cmyk-raw",paint,extra=resources,objects=[stream(ink.tobytes(),hdr)])
    jpeg=io.BytesIO()
    ink.save(jpeg,format="JPEG",quality=95)
    single("device-cmyk-jpeg",paint,extra=resources,objects=[stream(jpeg.getvalue(),hdr+" /Filter /DCTDecode /Decode [1 0 1 0 1 0 1 0]")])

    # Reinterpret the encoded component planes as Y, Cb, Cr, K using the APP14 marker.
    # Pillow/libjpeg independently decodes the transformed JPEG for the RGB reference.
    ycck = bytearray(jpeg.getvalue())
    ycck[ycck.index(b"Adobe")+11] = 2
    single("device-cmyk-ycck-jpeg",paint,extra=resources,objects=[stream(ycck,hdr+" /Filter /DCTDecode /Decode [1 0 1 0 1 0 1 0]")])

    # A classic table gives a conflicting free entry for the compressed page.
    # The supplemental xref stream in this revision takes precedence.
    objects = ["<< /Type /Catalog /Pages 2 0 R >>","<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
               None,stream("1 0 0 rg 8 8 80 48 re f")]
    page = b"3 0 << /Type /Page /Parent 2 0 R /MediaBox [0 0 96 64] /Contents 4 0 R >>"
    objects.append(stream(page,"/Type /ObjStm /N 1 /First 4"))
    objects.append(stream(bytes([2,5,0]),"/Type /XRef /Size 7 /W [1 1 1] /Index [3 1]"))
    data=bytearray(b"%PDF-1.5\n")
    offsets=[0]
    for number,obj in enumerate(objects,1):
        offsets.append(len(data) if obj is not None else 0)
        if obj is not None:
            data.extend(f"{number} 0 obj\n".encode()+(obj.encode() if isinstance(obj,str) else obj)+b"\nendobj\n")
    start=len(data)
    data.extend(b"xref\n0 7\n0000000000 65535 f \n")
    for address in offsets[1:]:
        data.extend(f"{address:010} 00000 {'n' if address else 'f'} \n".encode())
    data.extend(f"trailer\n<< /Root 1 0 R /Size 7 /XRefStm {offsets[6]} >>\nstartxref\n{start}\n%%EOF\n".encode())
    (ROOT/"hybrid-xref.pdf").write_bytes(data)


def embedded_cmap_fixture():
    import re
    with pikepdf.open(ROOT / "mupdf-unicode.pdf") as doc:
        font = doc.pages[0].Resources.Font.Vera
        mapping = b"""/CIDInit /ProcSet findresource begin 12 dict begin begincmap
/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> def
/CMapName /TestMixed def /CMapType 1 def /WMode 0 def
2 begincodespacerange <00> <7F> <810000> <81FFFF> endcodespacerange
1 begincidrange <00> <7F> 0 endcidrange
1 begincidrange <810000> <81FFFF> 0 endcidrange
endcmap CMapName currentdict /CMap defineresource pop end end"""
        font.Encoding = doc.make_stream(mapping)
        font.Encoding.Type = pikepdf.Name.CMap
        font.Encoding.CMapName = pikepdf.Name.TestMixed
        font.Encoding.CIDSystemInfo = font.DescendantFonts[0].CIDSystemInfo
        def replace(match):
            raw = bytes.fromhex(match[1].decode())
            chars = [int.from_bytes(raw[i:i+2], "big") for i in range(0,len(raw),2)]
            encoded = b"".join(bytes([n]) if n < 128 and n != 0x70 else bytes([129])+n.to_bytes(2,"big") for n in chars)
            return b"<"+encoded.hex().encode()+b">"
        for content in doc.pages[0].Contents:
            content.write(re.sub(rb"<([0-9a-fA-F]+)>", replace, content.read_bytes()))
        doc.save(ROOT/"reportlab-mixed-cmap.pdf", deterministic_id=True)
        parent = font.Encoding
        child = doc.make_stream(mapping[:mapping.index(b"2 begincodespacerange")].replace(b"/TestMixed",b"/TestChild")
            + b"/TestMixed usecmap 1 begincidchar <35> 54 endcidchar "
            + mapping[mapping.index(b"endcmap"):])
        child.Type = pikepdf.Name.CMap
        child.CMapName = pikepdf.Name.TestChild
        child.CIDSystemInfo = parent.CIDSystemInfo
        child.UseCMap = parent
        font.Encoding = child
        doc.save(ROOT/"inherited-cmap.pdf", deterministic_id=True)


def vertical_font_fixture():
    with pikepdf.open(ROOT/"mupdf-unicode.pdf") as doc:
        font=doc.pages[0].Resources.Font.Vera
        font.Encoding=pikepdf.Name("/Identity-V")
        desc=font.DescendantFonts[0]
        desc.DW2=[880,-950]
        desc.W2=[53,[-1050,350,870],112,112,-920,300,850]
        doc.pages[0].Contents=doc.make_stream(b"BT /Vera 16 Tf 1 0 0 1 45 108 Tm [<00350070> 120 <00560058>] TJ ET")
        doc.save(ROOT/"reportlab-vertical.pdf",deterministic_id=True)


def legacy_truetype_fixture():
    from fontTools.ttLib import TTFont as SfntFont
    with pikepdf.open(ROOT / "reportlab-invoice.pdf") as doc:
        font = doc.pages[0].Resources.Font["/F2+0"].FontDescriptor.FontFile2
        face = SfntFont(io.BytesIO(font.read_bytes()), recalcTimestamp=False)
        face.sfntVersion = "true"
        data = io.BytesIO()
        face.save(data)
        font.write(data.getvalue())
        font.Length1 = len(data.getvalue())
        doc.save(ROOT / "reportlab-legacy-truetype.pdf", deterministic_id=True)


def photographic_fixtures():
    for name, mode, progressive, sampling, restart in [
            ("gray", "L", False, 0, 0), ("gray-progressive", "L", True, 0, 0),
            ("rgb", "RGB", False, 0, 0), ("rgb-progressive", "RGB", True, 0, 0),
            ("420", "RGB", False, 2, 0), ("422-progressive", "RGB", True, 1, 0),
            ("restart", "RGB", False, 2, 2)]:
        width, height = 39, 27
        image = Image.new(mode, (width, height))
        for y in range(height):
            for x in range(width):
                gray = (7*x + 11*y + x*y) % 256
                image.putpixel((x,y), gray if mode == "L" else ((x*6)%256, (y*9)%256, (x*2+y*4)%256))
        encoded = io.BytesIO()
        image.save(encoded, format="JPEG", quality=86, progressive=progressive,
                   subsampling=sampling, restart_marker_blocks=restart)
        space = "DeviceGray" if mode == "L" else "DeviceRGB"
        hdr = f"/Type /XObject /Subtype /Image /Width {width} /Height {height} /BitsPerComponent 8 /ColorSpace /{space}"
        samples = encoded.getvalue()
        single("jpeg-"+name, "q 78 0 0 54 8 4 cm /Photo Do Q",
               extra="/Resources << /XObject << /Photo 5 0 R >> >>",
               objects=[stream(samples,hdr+" /Filter /DCTDecode")])
        if name == "gray":
            single("invalid-jpeg-truncated", "q 78 0 0 54 8 4 cm /Photo Do Q",
                   extra="/Resources << /XObject << /Photo 5 0 R >> >>",
                   objects=[stream(samples[:-12],hdr+" /Filter /DCTDecode")])


def jbig2_fixture():
    import struct
    with pikepdf.open(ROOT/"fax-group4.pdf") as doc:
        fax = doc.pages[0].Resources.XObject.Im.read_raw_bytes()
    def segment(number, kind, data):
        return struct.pack(">IBBBI", number, kind, 0, 1, len(data)) + data
    page = struct.pack(">IIIIBH", 91,47,0,0,0,0)
    region = struct.pack(">IIIIBB", 91,47,0,0,0,1)+fax
    payload = segment(1,48,page)+segment(2,38,region)
    single("jbig2-mmr", "q 91 0 0 47 2 8 cm /Im Do Q", extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(payload,"/Type /XObject /Subtype /Image /Width 91 /Height 47 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode")])

    def mmr(w,h,sample):
        bitmap=Image.new("1",(w,h))
        for y in range(h):
            for x in range(w): bitmap.putpixel((x,y),255 if sample(x,y) else 0)
        temp=io.BytesIO()
        bitmap.save(temp,format="TIFF",compression="group4")
        temp.seek(0)
        with Image.open(temp) as encoded:
            start=encoded.tag_v2[273][0]; length=encoded.tag_v2[279][0]
        return temp.getvalue()[start:start+length]

    patterns=struct.pack(">BBBI",1,4,4,3)+mmr(16,4,lambda x,y: (x%4+y)%4 < x//4)
    grid=lambda x,y:(x+y)%4
    planes=b"".join(mmr(10,7,lambda x,y: ((grid(x,y)^(grid(x,y)>>1))>>i)&1) for i in (1,0))
    halftone=struct.pack(">IIIIBBIIiiHH",40,28,0,0,0,1,10,7,0,0,1024,0)+planes
    for shared in (False,True):
        dictionary=struct.pack(">IBBBI",1,16,0,0 if shared else 1,len(patterns))+patterns
        page=segment(2,48,struct.pack(">IIIIBH",40,28,0,0,0,0))
        region=struct.pack(">IBBBBI",3,22,32,1,1,len(halftone))+halftone
        payload=(b"" if shared else dictionary)+page+region
        options=" /DecodeParms << /JBIG2Globals 6 0 R >>" if shared else ""
        objects=[stream(payload,"/Type /XObject /Subtype /Image /Width 40 /Height 28 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode"+options)]
        if shared: objects.append(stream(dictionary,compressed=True))
        single("jbig2-halftone-"+("global" if shared else "local"),"q 80 0 0 56 8 4 cm /Im Do Q",
               extra="/Resources << /XObject << /Im 5 0 R >> >>",objects=objects)

    # Arithmetic-coded pattern and bitplane payloads from T.88 Annex H, segments 12 and 13.
    patterns=bytes.fromhex("0604040000000f90716b6d99a7aa497df2e5481fdc68bc6e40bbffac")
    halftone=struct.pack(">IIIIBBIIiiHH",32,36,0,0,0,2,8,9,0,0,1024,0)+bytes.fromhex("87cb821e66a414eb3c4a15faccd6f3b16f4cedbfa7bfffac")
    payload=segment(1,48,struct.pack(">IIIIBH",32,36,0,0,0,0))+segment(2,16,patterns)+struct.pack(">IBBBBI",3,23,32,2,1,len(halftone))+halftone
    single("jbig2-halftone-arithmetic","q 32 0 0 36 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(payload,"/Type /XObject /Subtype /Image /Width 32 /Height 36 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode")])

    from random import Random
    for template in (0,1):
        for intermediate in (True,False):
            rng=Random(70+template)
            w,h=26,18
            page=segment(1,48,struct.pack(">IIIIBH",32,22,0,0,66,0))
            info=struct.pack(">IIIIB",w,h,3,2,4)
            seed=segment(2,36 if intermediate else 38,info+bytes([1])+mmr(w,h,lambda x,y: (x//5+y//4)%2))
            if intermediate: seed=seed[:5]+bytes([1])+seed[6:]
            encoded=bytes(rng.randrange(255) for _ in range(54+template))+bytes.fromhex("ffac")
            body=info+bytes([template])+(bytes.fromhex("fffffffe") if template==0 else b"")+encoded
            region=(struct.pack(">IBBBBI",3,42,32,2,1,len(body))+body) if intermediate else segment(3,42,body)
            single("jbig2-refine-"+str(template)+("-buffer" if intermediate else "-page"),"q 64 0 0 44 4 4 cm /Im Do Q",
                extra="/Resources << /XObject << /Im 5 0 R >> >>",objects=[stream(page+seed+region,
                "/Type /XObject /Subtype /Image /Width 32 /Height 22 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode")])

            if not intermediate:
                predicted=body[:8]+bytes(8)+body[16:17]+bytes([template+2])+body[18:]
                seed=segment(2,38,predicted[:17]+bytes([1])+mmr(w,h,lambda x,y: (x//5+y//4)%2))
                region=segment(3,42,predicted)
                single("jbig2-refine-typical-"+str(template),"q 64 0 0 44 4 4 cm /Im Do Q",
                    extra="/Resources << /XObject << /Im 5 0 R >> >>",objects=[stream(page+seed+region,
                    "/Type /XObject /Subtype /Image /Width 32 /Height 22 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode")])


def symbol_fixtures():
    for name in ("Symbol", "ZapfDingbats"):
        single("standard-"+name.lower(), "BT /F 15 Tf 4 40 Td <4142434445> Tj 0 -20 Td <A1A2A3A4A5> Tj ET",
               extra="/Resources << /Font << /F 5 0 R >> >>",
               objects=[f"<< /Type /Font /Subtype /Type1 /BaseFont /{name} >>"])


def knockout_fixtures():
    state="/Resources << /ExtGState << /Half << /ca .5 >> /Clear << /ca 0 >> >> >>"
    group="/Type /XObject /Subtype /Form /BBox [0 0 96 64] /Group << /S /Transparency /CS /DeviceRGB "
    paint="1 0 0 rg 8 6 60 46 re f /Half gs 0 1 0 rg 24 12 56 26 re f /Clear gs 42 16 12 10 re f"
    backdrop=".2 .4 .6 rg 0 0 96 64 re f "
    for isolate in ("true","false"):
        single("blend-knockout-"+isolate,backdrop+"/G Do",extra="/Resources << /XObject << /G 5 0 R >> >>",
               objects=[stream(paint,group+"/K true /I "+isolate+" >> "+state)])
    single("blend-knockout-page",paint,extra="/Group << /S /Transparency /K true /CS /DeviceRGB >> "+state)
    single("blend-knockout-nested",backdrop+"/G Do",extra="/Resources << /XObject << /G 5 0 R >> >>",
           objects=[stream("1 0 0 rg 4 4 82 52 re f /Child Do",group+"/K true /I true >> /Resources << /XObject << /Child 6 0 R >> >>"),
                    stream("/Half gs 0 1 0 rg 24 12 50 28 re f /Clear gs 36 45 10 8 re f",group+"/I false >> "+state)])

def image_matte_fixtures():
    for name,space,matte,src in [("rgb","DeviceRGB","[1 1 1]",[0,120,240]),("gray","DeviceGray","[1]",[60])]:
        levels=[0,85,170,255]
        pixels=bytes((v*a+255*(255-a)+127)//255 for a in levels for v in src)
        single("image-matte-"+name,"0 1 0 rg 0 0 96 64 re f q 64 0 0 40 8 8 cm /Im Do Q",
               extra="/Resources << /XObject << /Im 5 0 R >> >>",objects=[
               stream(pixels,f"/Type /XObject /Subtype /Image /Width 4 /Height 1 /ColorSpace /{space} /BitsPerComponent 8 /SMask 6 0 R"),
               stream(bytes(levels),f"/Type /XObject /Subtype /Image /Width 4 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Matte {matte}")])

def composite_widget_fixtures():
    with pikepdf.open(ROOT/"truetype-points.pdf") as source:
        raw=source.pages[0].Resources.Font.F.FontDescriptor.FontFile2.read_bytes()
    for variant in ("bfchar","range","array"):
        entry={"bfchar":"3 beginbfchar <0100> <0041> <0101> <0042> <0102> <D83DDE00> endbfchar",
               "range":"1 beginbfrange <0100> <0101> <0041> endbfrange 1 beginbfchar <0102> <D83DDE00> endbfchar",
               "array":"1 beginbfrange <0100> <0102> [<0041> <0042> <D83DDE00>] endbfrange"}[variant]
        prefix="/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /WidgetMap def 1 begincodespacerange <0000> <ffff> endcodespacerange "
        write("widget-cid-"+variant,[
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] /NeedAppearances true /DR << /Font << /F 6 0 R >> >> /DA (/F 16 Tf 0 g) >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 96 64] >>",
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [5 0 R] >>",stream(""),
            "<< /Subtype /Widget /FT /Tx /T (Sample) /V <FEFF00410042D83DDE00> /Rect [6 16 90 48] >>",
            "<< /Type /Font /Subtype /Type0 /BaseFont /Anchors /Encoding 9 0 R /DescendantFonts [7 0 R] /ToUnicode 10 0 R >>",
            "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Anchors /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 625 /CIDToGIDMap /Identity /FontDescriptor 8 0 R >>",
            "<< /Type /FontDescriptor /FontName /Anchors /Flags 4 /FontBBox [0 0 500 750] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 11 0 R >>",
            stream(prefix+"3 begincidchar <0100> 1 <0101> 2 <0102> 3 endcidchar endcmap end end","/Type /CMap /CMapName /WidgetMap"),
            stream(prefix+entry+" endcmap end end"),stream(raw,f"/Length1 {len(raw)}")])

    for mapped in (False,True):
        with pikepdf.open(ROOT/"widget-cid-bfchar.pdf") as doc:
            font=doc.Root.AcroForm.DR.Font.F
            del font["/ToUnicode"]
            font.Encoding=pikepdf.Name("/Identity-H")
            if mapped:
                font.DescendantFonts[0].CIDToGIDMap=doc.make_stream(bytes.fromhex("0000 0000 0000 0000 0003"))
            doc.Root.AcroForm.Fields[0].V=pikepdf.String("AA")
            doc.save(ROOT/("widget-cid-font-"+("mapped" if mapped else "identity")+".pdf"),deterministic_id=True)

def opentype_quadratic_fixtures():
    for name,source in [("simple","truetype-points"),("cid","widget-cid-font-mapped")]:
        with pikepdf.open(ROOT/(source+".pdf")) as doc:
            if name=="simple":
                descriptor=doc.pages[0].Resources.Font.F.FontDescriptor
            else:
                page=doc.pages[0]
                del page["/Annots"]
                page.Resources=doc.Root.AcroForm.DR
                page.Contents=doc.make_stream(b"BT /F 16 Tf 8 26 Td <00040004> Tj ET")
                descriptor=page.Resources.Font.F.DescendantFonts[0].FontDescriptor
            descriptor.FontFile3=descriptor.FontFile2
            descriptor.FontFile3.Subtype=pikepdf.Name("/OpenType")
            del descriptor["/FontFile2"]
            doc.save(ROOT/("opentype-quadratic-"+name+".pdf"),deterministic_id=True)

def supplied_font_fixtures():
    for name in ("simple","cid"):
        with pikepdf.open(ROOT/("opentype-quadratic-"+name+".pdf")) as doc:
            font=doc.pages[0].Resources.Font.F
            descriptor=(font if name=="simple" else font.DescendantFonts[0]).FontDescriptor
            (ROOT/"Anchors.ttf").write_bytes(descriptor.FontFile3.read_bytes())
            del descriptor["/FontFile3"]
            doc.save(ROOT/("supplied-font-"+name+".pdf"),deterministic_id=True)

def compatibility_section_fixture():
    single("compatibility-section","BX 1 false /Private [1 (ignored)] << /Key (value) >> EXvendor "
           "BX 1 0 0 rg 8 8 16 24 re f EX [4 2] 0 d 0 0 1 RG 2 w 8 40 m 80 40 l S EX "
           "0 1 0 rg 40 8 16 24 re f")

def reference_proxy_fixture():
    single("reference-form-proxy","q 2 0 0 2 8 16 cm /Proxy Do Q",
           extra="/Resources << /XObject << /Proxy 5 0 R >> >>",
           objects=[stream("0 0 1 rg 0 0 24 12 re f 1 1 0 rg 4 4 8 4 re f",
                           "/Type /XObject /Subtype /Form /BBox [0 0 24 12] /Ref << /F (source.pdf) /Page 0 >> /Resources << >>")])

def graphics_state_font_fixture():
    with pikepdf.open(ROOT/"truetype-points.pdf") as doc:
        page=doc.pages[0]
        page.Resources.ExtGState=pikepdf.Dictionary(G=pikepdf.Dictionary(Font=pikepdf.Array([page.Resources.Font.F,16])))
        del page.Resources["/Font"]
        page.Contents=doc.make_stream(b"/G gs BT 12 16 Td (A) Tj ET")
        doc.save(ROOT/"graphics-state-font.pdf",deterministic_id=True)

def calibrated_fixtures():
    cs={"calgray":"[/CalGray << /WhitePoint [.95047 1 1.08883] /Gamma 2 >>]",
        "calrgb":"[/CalRGB << /WhitePoint [.95047 1 1.08883] /Matrix [.4124564 .2126729 .0193339 .3575761 .7151522 .1191920 .1804375 .0721750 .9503041] >>]",
        "lab":"[/Lab << /WhitePoint [.9642 1 .8249] /Range [-100 100 -100 100] >>]"}
    for name,space in cs.items():
        components={"calgray":".5","calrgb":".5 .25 .125","lab":"60 16 -24"}[name]
        single("cie-"+name,"/C cs "+components+" sc 8 8 72 40 re f",extra=f"/Resources << /ColorSpace << /C {space} >> >>")
        samples={"calgray":[64,128,192],"calrgb":[128,64,32,64,32,128,32,128,64],"lab":[153,148,97,128,97,148,180,128,128]}[name]
        single("cie-image-"+name,"q 72 0 0 40 8 8 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(bytes(samples),f"/Type /XObject /Subtype /Image /Width 3 /Height 1 /BitsPerComponent 8 /ColorSpace {space}")])

def default_color_fixtures():
    calibrated="[/CalRGB << /WhitePoint [.95047 1 1.08883] /Matrix [.4124564 .2126729 .0193339 .3575761 .7151522 .1191920 .1804375 .0721750 .9503041] >>]"
    resources=f"/Resources << /ColorSpace << /DefaultRGB {calibrated} /DefaultGray [/CalGray << /WhitePoint [.95047 1 1.08883] >>] >> /XObject << /Im 5 0 R >> >>"
    single("default-device-colors",".5 .25 .125 rg 8 8 32 32 re f .25 G 4 w 8 48 m 72 48 l S q 32 0 0 32 40 8 cm /Im Do Q",
           extra=resources,objects=[stream(bytes([64,128,32]),"/Type /XObject /Subtype /Image /Width 1 /Height 1 /BitsPerComponent 8 /ColorSpace /DeviceRGB")])

def special_mesh_fixtures():
    base="[/CalRGB << /WhitePoint [.95047 1 1.08883] /Matrix [.4124564 .2126729 .0193339 .3575761 .7151522 .1191920 .1804375 .0721750 .9503041] >>]"
    idx=f"[/Indexed {base} 2 <800000008000000080>]"
    single("indexed-calibrated-path","/Palette cs 8 8 24 32 re f 1 sc 32 8 24 32 re f 2 sc 56 8 24 32 re f",extra=f"/Resources << /ColorSpace << /Palette {idx} >> >>")
    single("indexed-calibrated-image","q 72 0 0 32 8 8 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(bytes([0,1,2]),f"/Type /XObject /Subtype /Image /Width 3 /Height 1 /BitsPerComponent 8 /ColorSpace {idx}")])
    for name,space,values in [("calrgb",base,[128,64,32]),("separation","[/Separation /Brand /DeviceRGB << /FunctionType 2 /Domain [0 1] /C0 [1 1 1] /C1 [1 0 0] /N 1 >>]",[255])]:
        raw=bytes(v for xy in [(8,8),(80,8),(8,48),(80,48)] for v in (*xy,*values))
        single("mesh-"+name,"/S sh",extra="/Resources << /Shading << /S 5 0 R >> >>",
               objects=[stream(raw,f"/ShadingType 5 /ColorSpace {space} /VerticesPerRow 2 /BitsPerCoordinate 8 /BitsPerComponent 8 /Decode [0 255 0 255 "+"0 1 "*len(values)+"]")])

def tint_fixtures():
    cs="[/Separation /Brand /DeviceRGB << /FunctionType 2 /Domain [0 1] /C0 [1 1 1] /C1 [1 0 0] /N 1 >>]"
    single("separation-path","/Ink cs 1 scn 8 8 40 32 re f /Blank cs 1 scn 4 4 60 40 re f /Ink CS 1 SCN 4 w 8 48 m 68 48 l S",
           extra=f"/Resources << /ColorSpace << /Ink {cs} /Blank {cs.replace('/Brand','/None')} >> >>")
    single("separation-image","q 64 0 0 40 8 8 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(bytes([0,85,170,255]),f"/Type /XObject /Subtype /Image /Width 4 /Height 1 /BitsPerComponent 8 /ColorSpace {cs}")])
    dn="[/DeviceN [/Brand /Other] /DeviceRGB 5 0 R]"
    fn=stream("{ 0 }","/FunctionType 4 /Domain [0 1 0 1] /Range [0 1 0 1 0 1]")
    single("devicen-path","/Ink cs 1 0 scn 8 8 40 32 re f 0 1 scn 48 8 32 32 re f",extra=f"/Resources << /ColorSpace << /Ink {dn} >> >>",objects=[fn])
    single("devicen-image","q 64 0 0 40 8 8 cm /Im Do Q",extra="/Resources << /XObject << /Im 6 0 R >> >>",
           objects=[fn,stream(bytes([0,0,255,0,0,255,255,255]),f"/Type /XObject /Subtype /Image /Width 4 /Height 1 /BitsPerComponent 8 /ColorSpace {dn}")])
    single("gradient-separation","/S sh",extra="/Resources << /Shading << /S 5 0 R >> >>",
           objects=[f"<< /ShadingType 2 /ColorSpace {cs} /BBox [8 8 72 48] /Coords [8 8 72 8] /Function << /FunctionType 2 /Domain [0 1] /N 1 >> >>"])

def function_surface_fixtures():
    for name,fn in [("calculator",stream("{ pop .5 lt { 1 0 0 } { 0 0 1 } ifelse }","/FunctionType 4 /Domain [0 1 0 1] /Range [0 1 0 1 0 1]")),
                    ("sampled",stream(bytes([255,0,0,0,255,0,0,0,255,255,255,255]),"/FunctionType 0 /Domain [0 1 0 1] /Range [0 1 0 1 0 1] /BitsPerSample 8 /Size [2 2]"))]:
        single("gradient-surface-"+name,"/S sh",extra="/Resources << /Shading << /S 5 0 R >> >>",
               objects=["<< /ShadingType 1 /ColorSpace /DeviceRGB /Domain [0 1 0 1] /Matrix [64 0 0 32 8 16] /BBox [8 16 72 48] /Function 6 0 R >>",fn])
    single("gradient-axial-cmyk","/S sh",extra="/Resources << /Shading << /S 5 0 R >> >>",
           objects=["<< /ShadingType 2 /ColorSpace /DeviceCMYK /Coords [8 8 72 8] /BBox [8 8 72 48] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0 0] /C1 [1 0 0 0] /N 1 >> >>"])
    single("mesh-cmyk-bbox","/S sh",extra="/Resources << /Shading << /S 5 0 R >> >>",
           objects=[stream(bytes(v for xy in [(0,0),(96,0),(0,64),(96,64)] for v in (*xy,255,0,0,0)),
            "/ShadingType 5 /ColorSpace /DeviceCMYK /BBox [8 8 72 48] /VerticesPerRow 2 /BitsPerCoordinate 8 /BitsPerComponent 8 /Decode [0 255 0 255 0 1 0 1 0 1 0 1]")])

def line_detail_fixtures():
    for name,options in [("leaders","/LL 8 /LLE 3"),("arrows","/LE [/OpenArrow /ClosedArrow]"),
                         ("markers","/LE [/Square /Diamond]"),("reversed","/LE [/ROpenArrow /RClosedArrow]"),
                         ("bars","/LE [/Slash /Butt]"),("circle","/LE [/None /Circle]")]:
        single("annotation-line-"+name,"",extra="/Annots [5 0 R]",objects=[
            "<< /Type /Annot /Subtype /Line /Rect [4 4 92 60] /L [20 24 76 24] /C [1 0 0] /IC [0 1 0] /BS << /W 2 >> "+options+" >>"])

def layer_context_fixtures():
    for name,category,props in [
        ("zoom","Zoom",["/min 1 /max 2","/min 2 /max 3","/min 3"]),
        ("language","Language",["/Lang (en-GB) /Preferred /ON","/Lang (en-US)","/Lang (de-DE)"]),
        ("preferred","Language",["/Lang (en-GB) /Preferred /ON","/Lang (en-US)","/Lang (de-DE)"]),
        ("organization","User",["/Type /Org /Name [(Blue) (Green)]","/Type /Org /Name (Red)","/Type /Org /Name (Yellow)"])]:
        groups="[5 0 R 6 0 R 7 0 R]"
        objects=[f"<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs {groups} /D << /BaseState /OFF /AS [<< /Event /View /Category [/{category}] /OCGs {groups} >>] >> >> >>",
                 "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 96 64] >>",
                 "<< /Type /Page /Parent 2 0 R /Resources << /Properties << /A 5 0 R /B 6 0 R /C 7 0 R >> >> /Contents 4 0 R >>",
                 stream("/OC /A BDC 1 0 0 rg 8 8 20 32 re f EMC /OC /B BDC 0 1 0 rg 32 8 20 32 re f EMC /OC /C BDC 0 0 1 rg 56 8 20 32 re f EMC")]
        for i,detail in enumerate(props):
            objects.append(f"<< /Type /OCG /Name (Layer{i}) /Usage << /{category} << {detail} >> >> >>")
        write("layer-context-"+name,objects)

def free_text_fixtures():
    single("annotation-free-text","",extra="/Annots [5 0 R]",objects=[
        "<< /Type /Annot /Subtype /FreeText /Rect [8 8 80 48] /Contents (AB) /DA (/Helv 16 Tf 0 g) /BS << /W 0 >> /C [1 1 0] >>"])
    single("annotation-free-text-callout","",extra="/Annots [5 0 R]",objects=[
        "<< /Type /Annot /Subtype /FreeText /Rect [4 4 84 52] /RD [32 0 0 20] /CL [8 8 20 8 36 28] /LE /None /IT /FreeTextCallout /Contents () /DA (/Helv 12 Tf 0 g) /C [1 1 0] /BS << /W 2 >> >>"])
    single("annotation-free-text-aligned","",extra="/Annots [5 0 R]",objects=[
        "<< /Type /Annot /Subtype /FreeText /Rect [8 8 80 48] /Contents (ACME) /DA (/Helv 12 Tf 0 0 1 rg) /Q 2 /BS << /W 0 >> /C [1 1 1] >>"])

def fixed_annotation_fixtures():
    for name,flags,angle in [("zoom",8,0),("rotate",16,90),("both",24,270)]:
        single("annotation-fixed-"+name,"",extra=f"/Rotate {angle} /Annots [5 0 R]",
               objects=[f"<< /Type /Annot /Subtype /Square /F {flags} /Rect [12 16 36 32] /AP << /N 6 0 R >> >>",
                        stream("1 0 0 rg 0 0 24 16 re f 0 0 1 rg 0 0 8 4 re f","/Type /XObject /Subtype /Form /BBox [0 0 24 16]")])

def jp2_color_fixtures():
    import struct
    from PIL import ImageCms
    def box(tag,value): return struct.pack(">I",len(value)+8)+tag+value
    def profile():
        data=bytearray(ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes())
        data[24:36]=struct.pack(">6H",2020,1,1,0,0,0)
        for i in range(int.from_bytes(data[128:132],"big")):
            pos=132+12*i
            if data[pos:pos+4] in (b"rTRC",b"gTRC",b"bTRC"):
                offset=int.from_bytes(data[pos+4:pos+8],"big")
                data[offset:offset+16]=b"para"+bytes(8)+bytes.fromhex("00010000")
        return bytes(data)
    for name in ("sycc","icc","override"):
        im=Image.new("RGB",(8,8))
        im.putdata([((x*17+y*7)%256,48+15*x,48+17*y) for y in range(8) for x in range(8)])
        encoded=io.BytesIO()
        im.save(encoded,format="JPEG2000",mct=0)
        raw=encoded.getvalue()
        start=raw.index(b"jp2h")-4
        end=start+int.from_bytes(raw[start:start+4],"big")
        meta=raw[start+8:end]
        pos=meta.index(b"colr")-4
        stop=pos+int.from_bytes(meta[pos:pos+4],"big")
        value=(bytes.fromhex("020000")+profile()) if name=="icc" else bytes.fromhex("01000000000012")
        raw=raw[:start]+box(b"jp2h",meta[:pos]+box(b"colr",value)+meta[stop:])+raw[end:]
        color=" /ColorSpace /DeviceRGB" if name=="override" else ""
        single("jpx-colr-"+name,"q 32 0 0 32 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(raw,"/Type /XObject /Subtype /Image /Width 8 /Height 8 /Filter /JPXDecode"+color)])

def truetype_attachment_fixtures():
    from fontTools.fontBuilder import FontBuilder
    from fontTools.pens.ttGlyphPen import TTGlyphPen
    from fontTools.ttLib.tables._g_l_y_f import Glyph,GlyphComponent
    from fontTools.ttLib.tables._c_m_a_p import CmapSubtable
    for name,fmt in [("points",4),("format12",12),("format13",13)]:
        fb=FontBuilder(1000,isTTF=True)
        order=[".notdef","base","accent","joined"]
        fb.setupGlyphOrder(order)
        def outline(coords):
            pen=TTGlyphPen(None)
            pen.moveTo(coords[0])
            for point in coords[1:]: pen.lineTo(point)
            pen.closePath()
            return pen.glyph()
        base=outline([(0,0),(0,500),(500,500),(500,0)])
        accent=outline([(0,0),(0,250),(250,250),(250,0)])
        combined=Glyph()
        combined.numberOfContours=-1
        a,b=GlyphComponent(),GlyphComponent()
        a.glyphName="base"
        a.x,a.y,a.flags=0,0,0
        b.glyphName="accent"
        b.firstPt,b.secondPt,b.flags=1,0,0
        combined.components=[a,b]
        fb.setupGlyf({".notdef":Glyph(),"base":base,"accent":accent,"joined":combined})
        fb.setupHorizontalMetrics({n:(625,0) for n in order})
        fb.setupHorizontalHeader(ascent=800,descent=-200)
        fb.setupCharacterMap({65:"joined"})
        fb.setupNameTable({"familyName":"Anchors","styleName":"Regular","psName":"Anchors"})
        fb.setupOS2()
        fb.setupPost()
        fb.setupMaxp()
        cmap=CmapSubtable.newSubtable(fmt)
        cmap.platformID,cmap.platEncID,cmap.language=3,(1 if fmt==4 else 10),0
        cmap.cmap={65:"joined"}
        fb.font["cmap"].tables=[cmap]
        fb.font["head"].created=fb.font["head"].modified=3500000000
        output=io.BytesIO()
        fb.save(output)
        raw=output.getvalue()
        single("truetype-"+name,"BT /F 32 Tf 8 16 Td (AAA) Tj ET",extra="/Resources << /Font << /F 5 0 R >> >>",
               objects=["<< /Type /Font /Subtype /TrueType /BaseFont /Anchors /FirstChar 65 /LastChar 65 /Widths [625] /Encoding /WinAnsiEncoding /FontDescriptor 6 0 R >>",
               "<< /Type /FontDescriptor /FontName /Anchors /Flags 32 /FontBBox [0 0 700 800] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R >>",
               stream(raw,f"/Length1 {len(raw)}")])

def type3_fixtures():
    font="<< /Type /Font /Subtype /Type3 /FontBBox [0 0 8 8] /FontMatrix [.125 0 0 .125 0 0] /FirstChar 65 /LastChar 66 /Widths [8 8] /Encoding << /Type /Encoding /Differences [65 /Shape /Second] >> /CharProcs << /Shape 6 0 R /Second 7 0 R >> /Resources << /XObject << /Cell 8 0 R >> >> >>"
    for name,shape in [("inherited","8 0 0 0 8 8 d1 0 0 4 8 re f"),("colored","8 0 d0 0 0 1 rg 0 0 4 8 re f"),
                       ("form","8 0 d0 /Cell Do")]:
        single("type3-"+name,"0 1 0 rg BT /F 16 Tf 8 16 Td (ABA) Tj ET 1 0 0 rg 72 4 6 6 re f",
               extra="/Resources << /Font << /F 5 0 R >> >>",objects=[font,stream(shape),stream("8 0 0 0 8 8 d1 0 4 8 4 re f"),
               stream("1 0 1 rg 2 2 4 4 re f","/Type /XObject /Subtype /Form /BBox [0 0 8 8]")])

def graphics_mask_fixtures():
    resources="/Resources << /ExtGState << /Masked << /SMask 5 0 R >> /Clear << /SMask /None >> >> >>"
    for name,kind,extra,space in [("alpha","Alpha","","DeviceRGB"),("luminosity","Luminosity","","DeviceRGB"),
            ("backdrop","Luminosity","/BC [.5]","DeviceGray"),("transfer","Alpha","/TR 7 0 R","DeviceRGB")]:
        mask=f"<< /S /{kind} /G 6 0 R {extra} >>"
        form=stream("1 0 0 rg 8 8 32 32 re f /Half gs 0 1 0 rg 40 8 32 32 re f",
                f"/Type /XObject /Subtype /Form /BBox [0 0 80 48] /Group << /S /Transparency /CS /{space} /I true >> /Resources << /ExtGState << /Half << /ca .5 >> >> >>")
        single("blend-softmask-"+name,"q 1 0 0 1 4 2 cm /Masked gs 0 0 1 rg 0 0 88 56 re f q /Clear gs 1 0 0 rg 0 0 8 8 re f Q 0 1 0 rg 72 40 8 8 re f Q",
            extra=resources,objects=[mask,form,"<< /FunctionType 2 /Domain [0 1] /C0 [1] /C1 [0] /N 1 >>"])
    single("blend-gray-group","1 0 0 rg 0 0 96 64 re f /Form Do",extra="/Resources << /XObject << /Form 5 0 R >> >>",
           objects=[stream("0 1 0 rg 8 8 40 32 re f","/Type /XObject /Subtype /Form /BBox [0 0 96 64] /Group << /S /Transparency /CS /DeviceGray /I true >>")])

def isolated_group_fixture():
    single("blend-isolated-group",".2 .6 .8 rg 0 0 96 64 re f /Fade gs /Group Do",
           extra="/Resources << /XObject << /Group 5 0 R >> /ExtGState << /Fade << /ca .6 >> >> >>",
           objects=[stream(".8 .4 .2 rg 4 8 40 32 re f /Mix gs .3 .7 .9 rg 24 16 48 32 re f",
                           "/Type /XObject /Subtype /Form /BBox [0 0 96 64] /Group << /S /Transparency /CS /DeviceRGB /I true >> "
                           "/Resources << /ExtGState << /Mix << /BM /Multiply /ca .75 >> >> >>")])
    single("blend-nonisolated-group",".2 .6 .8 rg 0 0 96 64 re f /Fade gs /Group Do",
           extra="/Resources << /XObject << /Group 5 0 R >> /ExtGState << /Fade << /ca .6 >> >> >>",
           objects=[stream("/Mix gs .8 .4 .2 rg 4 8 40 32 re f /Mix gs .3 .7 .9 rg 24 16 48 32 re f",
                           "/Type /XObject /Subtype /Form /BBox [0 0 96 64] /Group << /S /Transparency /CS /DeviceRGB /I false >> "
                           "/Resources << /ExtGState << /Mix << /BM /Multiply /ca .75 >> >> >>")])

    resources = "/Resources << /ExtGState << /Fade << /ca .5 >> >> /XObject << /Inner 6 0 R >> >>"
    group = "/Type /XObject /Subtype /Form /BBox [0 0 96 64] /Group << /S /Transparency /CS /DeviceRGB /I "
    single("blend-nested-nonisolated",".2 .6 .8 rg 0 0 96 64 re f /Outer Do",extra="/Resources << /XObject << /Outer 5 0 R >> >>",
           objects=[stream("/Fade gs 1 .2 .4 rg 8 6 60 48 re f /Inner Do",group+"true >> "+resources),
                    stream("/Mix gs .2 .8 .3 rg 36 16 48 28 re f",group+"false >> /Resources << /ExtGState << /Mix << /ca .75 /BM /Multiply >> >> >>")])


def markup_fixtures():
    for kind in ("Highlight","Underline","StrikeOut","Squiggly"):
        single("annotation-markup-"+kind.lower(),"",extra="/Annots [5 0 R]",
               objects=[f"<< /Type /Annot /Subtype /{kind} /Rect [8 10 86 54] /C [0 0.5 1] /QuadPoints [14 48 74 48 14 32 74 32 22 29 82 29 22 13 82 13] >>"])

def geometric_annotation_fixtures():
    widget = [
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /NeedAppearances true /DR << /Font << /Helv 7 0 R >> >> /DA (/Helv 16 Tf 0 g) >> >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 96 64] >>",
        "<< /Type /Page /Parent 2 0 R /Annots [5 0 R] /Contents 4 0 R >>",stream(""),
        "<< /Type /Annot /Subtype /Widget /Rect [6 16 90 48] /Parent 6 0 R /MK << /BG [1 1 1] /BC [0] >> /BS << /W 1 /S /S >> >>",
        "<< /FT /Tx /T (Company) /V (ACME) /Kids [5 0 R] /Q 1 >>",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"]
    write("widget-text",widget)
    for name,style in [("dashed","/D /D [4 2]"),("underlined","/U"),("beveled","/B"),("inset","/I")]:
        case=widget.copy()
        case[4]=case[4].replace("/W 1 /S /S","/W 2 /S "+style).replace("/BG [1 1 1]","/BG [.75 .75 .75]")
        case[5]=case[5].replace("/V (ACME)","/V ()")
        write("widget-border-"+name,case)
    case=widget.copy()
    case[5]=case[5].replace("/FT /Tx","/FT /Tx /Ff 33554432")
    write("widget-text-rich-plain-value",case)
    for name,ds,markup in [("spans","text-align:left; font-size:16pt; color:#0000ff",
                        '<body><p>A<span style="color:#f00;font-size:12pt">B</span>C</p></body>'),
                        ("decorated","font: bold 16pt Courier; text-align:right",
                        '<body><p><u>AB</u></p></body>')]:
        case=widget.copy()
        case[5]=case[5].replace("/V (ACME)",f"/Ff 33554432 /DS ({ds}) /RV ({markup}) /V (Other)")
        write("widget-text-style-"+name,case)
    for name in ("stream","string"):
        case=widget.copy()
        markup='<body xmlns="http://www.w3.org/1999/xhtml"><p><span>AC</span>ME</p></body>'
        value="8 0 R" if name=="stream" else "("+markup+")"
        case[5]=case[5].replace("/V (ACME)",f"/Ff 33554432 /RV {value} /V (Other)")
        if name=="stream": case.append(stream(markup))
        write("widget-text-rich-"+name,case)

    case=widget.copy()
    case[4]=case[4].replace("[6 16 90 48]","[30 4 62 60]").replace("/BG [","/R 90 /BG [")
    write("widget-text-rotated",case)
    for name,field in [
        ("combo","/FT /Ch /Ff 131072 /Opt [[(X) (ACME)] (Other)] /V (X)"),
        ("combo-edit","/FT /Ch /Ff 393216 /Opt [(Other)] /V (ACME)"),
        ("comb","/FT /Tx /Ff 16777216 /MaxLen 6 /V (ACME)")]:
        case=widget.copy()
        case[5]=f"<< {field} /T (Company) /Kids [5 0 R] /Q 1 >>"
        write("widget-text-"+name,case)
    for name,flags,status,caption in [("push",65536,"Off","/CA (Send)"),("check",0,"Yes",""),("radio",32768,"Yes",""),("off",0,"Off","")]:
        case=widget.copy()
        case[4]=case[4].replace("/Parent",f"/AS /{status} /Parent").replace("/BG [1 1 1]",f"/BG [1 1 1] {caption}")
        if name!="push": case[4]=case[4].replace("[6 16 90 48]","[24 16 52 44]")
        if name=="check":
            case[0]=case[0].replace("/Helv 7 0 R","/Helv 7 0 R /ZaDb 8 0 R")
            case.append("<< /Type /Font /Subtype /Type1 /BaseFont /ZapfDingbats >>")
        case[5]=f"<< /FT /Btn /Ff {flags} /V /{status} /T (Button) /Kids [5 0 R] >>"
        write("widget-text-button-"+name,case)
    for name,fit in [("stretch","/S /A /FB true"),("aligned","/S /P /A [1 0]"),("original","/SW /N /A [0 1]")]:
        case=widget.copy()
        case[4]=case[4].replace("/BG [1 1 1]",f"/BG [1 1 1] /TP 1 /I 8 0 R /IF << {fit} >>")
        case[5]="<< /FT /Btn /Ff 65536 /T (Icon) /Kids [5 0 R] >>"
        case.append(stream("1 0 0 rg 2 4 12 8 re f 0 0 1 rg 2 4 4 3 re f",
                           "/Type /XObject /Subtype /Form /BBox [2 4 14 12]"))
        write("widget-icon-"+name,case)
    case=widget.copy()
    case[4]=case[4].replace("[6 16 90 48]","[6 3 90 61]")
    case[5]="<< /FT /Ch /Ff 2097152 /TI 1 /Opt [(Hidden) [(B) (Bravo)] (Charlie) (Delta)] /V [(B) (Delta)] /I [1 3] /Kids [5 0 R] /Q 0 >>"
    write("widget-text-list",case)
    for name,flags,value in [("utf16",0,"<FEFF00410043004D0045>"),("password",8192,"(ACME)"),("multiline",4096,"(ONE\\rTWO)")]:
        case = widget.copy()
        case[5] = case[5].replace("/V (ACME)",f"/Ff {flags} /V {value}")
        if name=="multiline":
            case[4]=case[4].replace("[6 16 90 48]","[6 3 90 61]")
        write("widget-text-"+name,case)


    single("annotation-inset-square","",extra="/Annots [5 0 R]",objects=[
        "<< /Type /Annot /Subtype /Square /Rect [8 8 80 48] /RD [4 6 8 10] /IC [0 1 0] /C [1 0 0] /BS << /W 2 >> >>"])
    for name, geometry in [("Square","/IC [0 1 0]"),("Circle","/IC [0 1 0]"),
                           ("Line","/L [20 25 72 25]"),("Polygon","/Vertices [20 20 70 20 70 40 20 40] /IC [0 1 0]"),
                           ("PolyLine","/Vertices [20 20 70 20 70 40]"),("Ink","/InkList [[20 20 70 20] [20 32 70 32]]")]:
        single("annotation-auto-"+name.lower(),"",extra="/Annots [5 0 R]", objects=[
            f"<< /Type /Annot /Subtype /{name} /Rect [8 8 80 48] /C [1 0 0] /BS << /W 2 /S /S >> {geometry} >>"])


def device_lut_fixture(mode, direct=False):
    import struct,itertools
    from PIL import ImageCms
    pack=lambda fmt,*args:struct.pack(">"+fmt,*args)
    channels=3 if mode=="RGB" else 1
    header=bytearray(128)
    header[8:12]=bytes.fromhex("02100000")
    header[12:24]=b"scnr"+(b"RGB " if channels==3 else b"GRAY")+b"Lab "
    header[36:40]=b"acsp"
    header[68:80]=pack("iii",63190,65536,54061)
    identity=pack("9i",65536,0,0,0,65536,0,0,0,65536)
    table=bytearray()
    for grid in itertools.product(range(2),repeat=channels):
        level=20+sum(grid)*(60//channels)
        table.extend(pack("3H",round(65280*level/100),32768,32768))
    curve=pack("2H",0,65535)
    lut=b"mft2"+bytes(4)+bytes([channels,3,2,0])+identity+pack("2H",2,2)+curve*channels+table+curve*3
    if direct:
        header[8:12]=bytes.fromhex("04300000")
        header[20:24]=b"XYZ "
        linear=b"curv"+bytes(8)
        lut=b"mAB "+bytes(4)+bytes([3,3,0,0])+pack("5I",32,0,0,0,0)+linear*3
    white=b"XYZ "+bytes(4)+header[68:80]
    profile=header+pack("I",2)+b"A2B0"+pack("2I",156,len(lut))+b"wtpt"+pack("2I",156+len(lut),len(white))+lut+white
    profile[:4]=pack("I",len(profile))
    samples=bytes((i*41+13)%256 for i in range(4*channels))
    single("icc-lookup-"+("direct" if direct else mode.lower()),"q 64 0 0 32 16 16 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(samples,"/Type /XObject /Subtype /Image /Width 4 /Height 1 /BitsPerComponent 8 /ColorSpace [/ICCBased 6 0 R]"),
                    stream(profile,f"/N {channels}")])
    return ImageCms.profileToProfile(Image.frombytes(mode,(4,1),samples),ImageCms.ImageCmsProfile(io.BytesIO(profile)),ImageCms.createProfile("sRGB"),renderingIntent=1,outputMode="RGB").tobytes()

def cmyk_profile_fixture(multistage=0):
    import struct
    from PIL import ImageCms
    # Synthetic ICC v2 CMYK -> Lab LUT. The independent LittleCMS transform
    # supplies the RGB oracle even on hosts with a different default CMYK profile.
    pack=lambda fmt,*v: struct.pack(">"+fmt,*v)
    header=bytearray(128)
    header[8:12]=bytes.fromhex("02100000")
    header[12:24]=b"prtrCMYKLab "
    header[36:40]=b"acsp"
    header[68:80]=pack("iii",63190,65536,54061)
    identity=pack("9i",65536,0,0,0,65536,0,0,0,65536)
    curves=pack("2H",0,65535)
    clut=bytearray()
    for i in range(16):
        L=85-8*((i>>3)&1)-9*((i>>2)&1)-6*((i>>1)&1)-40*(i&1)
        clut.extend(pack("3H",round(65280*L/100),32768,32768))
    lut=b"mft2"+bytes(4)+bytes([4,3,2,0])+identity+pack("2H",2,2)+curves*4+clut+curves*3
    if multistage:
        import itertools
        header[8:12]=bytes.fromhex("04300000")
        output=b"curv"+bytes(8)
        gamma=b"para"+bytes(8)+pack("i",int(1.5*65536))
        grid=(3,2,2,2)
        raw=bytearray()
        for c,m,y,k in itertools.product(*(range(n) for n in grid)):
            level=(85-8*c/2-9*m-6*y-40*k)/100
            if multistage==1: raw.extend(bytes([round(255*level),128,128]))
            else: raw.extend(pack("3H",round(65535*level),32896,32896))
        stages=[output*3,pack("12i",62259,0,0,0,65536,0,0,0,65536,0,0,0),output*3,
                bytes(grid)+bytes(12)+bytes([multistage,0,0,0])+raw,gamma+output*3]
        offsets=[]; tables=bytearray()
        for stage in stages:
            offsets.append(32+len(tables)); tables.extend(stage); tables.extend(bytes((-len(tables))%4))
        lut=b"mAB "+bytes(4)+bytes([4,3,0,0])+pack("5I",*offsets)+tables
    white=b"XYZ "+bytes(4)+header[68:80]
    tags=pack("I",2)+b"A2B0"+pack("2I",156,len(lut))+b"wtpt"+pack("2I",156+len(lut),len(white))
    profile=header+tags+lut+white
    profile[:4]=pack("I",len(profile))
    samples=bytes.fromhex("001122008000EE906699CCFFEE119922")
    ink=Image.frombytes("CMYK",(4,1),samples)
    ref=ImageCms.profileToProfile(ink,ImageCms.ImageCmsProfile(io.BytesIO(profile)),ImageCms.createProfile("sRGB"),
                                  renderingIntent=1,outputMode="RGB")
    paint="q 64 0 0 32 16 16 cm /Im Do Q"
    resource="/Resources << /XObject << /Im 5 0 R >> >>"
    hdr="/Type /XObject /Subtype /Image /Width 4 /Height 1 /BitsPerComponent 8 /ColorSpace "
    single("icc-cmyk-mab-"+str(multistage) if multistage else "icc-cmyk-lut",paint,extra=resource,objects=[stream(samples,hdr+"[/ICCBased 6 0 R]"),stream(profile,"/N 4")])
    return ref.tobytes()


def pattern_fixtures():
    for kind in (1,2):
        color = "1 0 0 rg " if kind==1 else ""
        settings = ("/Pattern cs /Tile scn" if kind==1 else "/Space cs .2 .6 .8 /Tile scn")
        single("tiling-pattern-"+str(kind),settings+" 8 8 72 40 re f",
            extra="/Resources << /ColorSpace << /Space [/Pattern /DeviceRGB] >> /Pattern << /Tile 5 0 R >> >>",
            objects=[stream(color+"0 0 8 4 re f",f"/Type /Pattern /PatternType 1 /PaintType {kind} /TilingType 1 /BBox [0 0 8 8] /XStep 16 /YStep 8 /Resources << >> /Matrix [1 0 0 1 2 2]")])
    single("gradient-pattern","/Pattern cs /P scn 8 8 72 40 re f",extra="/Resources << /Pattern << /P 5 0 R >> >>",
        objects=["<< /Type /Pattern /PatternType 2 /Matrix [1 0 0 1 8 0] /Shading << /ShadingType 2 /ColorSpace /DeviceRGB "
                 "/Coords [0 0 72 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [0 0 1] /C1 [1 0 0] /N 1 >> >> >>"])

    single("gradient-pattern-state","0 1 0 rg 0 0 96 64 re f /Pattern cs /P scn 8 8 72 40 re f 0 0 1 rg 4 4 12 16 re f",
        extra="/Resources << /Pattern << /P 5 0 R >> >>",
        objects=["<< /Type /Pattern /PatternType 2 /ExtGState << /ca 0.5 >> /Shading << /ShadingType 2 /ColorSpace /DeviceRGB "
                 "/Coords [0 0 96 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >> >>"])


def type1_fixtures():
    def encrypt(payload, key):
        out=bytearray()
        for value in payload:
            cipher=value^(key>>8)
            out.append(cipher)
            key=((cipher+key)*52845+22719)&65535
        return bytes(out)

    def number(v):
        if -107<=v<=107: return bytes([139+v])
        n=abs(v)-108
        return bytes([(247 if v>=0 else 251)+(n>>8),n&255])
    def op(code,*args):
        return b"".join(map(number,args))+bytes([code])
    header=(b"%!PS-AdobeFont-1.0: Fixture 1.0\n10 dict begin /FontName /Fixture def /FontType 1 def "
            b"/PaintType 0 def /FontMatrix [.001 0 0 .001 0 0] def /FontBBox [0 0 700 800] def /Encoding StandardEncoding def "
            b"currentdict end currentfile eexec\n")
    nd=op(13,0,650)+op(14)
    sub=op(5,260,700)+op(5,260,-700)+op(9)+op(11)
    glyph=op(13,0,650)+op(21,40,0)+op(10,0)+op(14)
    for name,hex_mode,padding in [("binary",False,4),("hex",True,-1),("stroke",False,4),("procedure",False,4)]:
        def block(raw):
            data=encrypt(bytes(padding)+raw,4330) if padding>=0 else raw
            return str(len(data)).encode()+b" RD "+data
        charstring=glyph
        if name=="procedure":
            charstring=(op(13,0,650)+b"".join(map(number,[70,110,2,4]))+bytes([12,16,12,17])
                        +op(21,0)+op(10,0)+op(14))
        private=(b"dup /Private 10 dict dup begin /RD {string currentfile exch readstring pop} executeonly def "
                 b"/ND {noaccess def} executeonly def /NP {noaccess put} executeonly def /BlueValues [] def "
                 b"/lenIV "+str(padding).encode()+b" def /Subrs 1 array dup 0 "+block(sub)+b" NP readonly def "
                 b"2 index /CharStrings 2 dict dup begin /.notdef "+block(nd)+b" ND /A "+block(charstring)+b" ND end end "
                 b"readonly put noaccess put dup /FontName get exch definefont pop mark currentfile closefile\n")
        if name=="procedure":
            private=private.replace(b"/BlueValues",b"/OtherSubrs [ {} {} {} {} {sub dup 0 lt {neg} if} bind ] def /BlueValues")
        clear=header.replace(b"/PaintType 0",b"/PaintType 2 def /StrokeWidth 72") if name=="stroke" else header
        encrypted=encrypt(bytes(4)+private,55665)
        if hex_mode: encrypted=encrypted.hex().encode()
        trailer=b"\n"+b"0"*512+b"\ncleartomark\n"
        single("type1-"+name,"BT /F 30 Tf 1 0 0 1 8 16 Tm (AAA) Tj ET",extra="/Resources << /Font << /F 5 0 R >> >>",objects=[
            "<< /Type /Font /Subtype /Type1 /BaseFont /Fixture /FirstChar 65 /LastChar 65 /Widths [650] /FontDescriptor 6 0 R >>",
            "<< /Type /FontDescriptor /FontName /Fixture /Flags 32 /FontBBox [0 0 700 800] /ItalicAngle 0 /Ascent 800 /Descent 0 /CapHeight 700 /StemV 80 /FontFile 7 0 R >>",
            stream(clear+encrypted+trailer,f"/Length1 {len(clear)} /Length2 {len(encrypted)} /Length3 {len(trailer)}")])

def cubic_fixture():
    single("gradient-cubic","/S sh",extra="/Resources << /Shading << /S << /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 96 0] /Function 5 0 R >> >> >>",
           objects=[stream(bytes([0,255,128,64]),"/FunctionType 0 /Order 3 /Domain [0 1] /Range [0 1] /Size [4] /BitsPerSample 8")])

def calculator_fixtures():
    functions={
        "branch": b"{ % two bands with nested conditions\n .5 lt { 1 0 0 } { true { 0 1 0 } if } ifelse }",
        "stack": b"{ pop 0 1 0 3 1 roll 1 index exch pop 1 copy add 2 div }",
        "arithmetic": b"{ pop -5 abs 2 idiv 1 sub 1 0 atan 90 div 1 4 bitshift 17 xor cvr }",
        "boolean": b"{ pop false not 1 2 lt and true eq { 0 1 0 } { 1 0 1 } ifelse }",
    }
    for name,program in functions.items():
        single("gradient-calculator-"+name,"/S sh",extra="/Resources << /Shading << /S << /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 96 0] /Function 5 0 R >> >> >>",
            objects=[stream(program,"/FunctionType 4 /Domain [0 1] /Range [0 1 0 1 0 1]")])

def simple_cff_fixtures():
    import struct
    def index(parts):
        if not parts: return bytes(2)
        offsets=[1]
        for part in parts: offsets.append(offsets[-1]+len(part))
        return struct.pack(">HB",len(parts),1)+bytes(offsets)+b"".join(parts)
    num=lambda value: b"\x1d"+struct.pack(">i",value)
    csnum=lambda value: b"\x1c"+struct.pack(">h",value)
    def op(code,*args): return b"".join(csnum(a) for a in args)+bytes([code])
    base=op(21,0,0)+op(5,450,0,0,400,-450,0)+op(14)
    accent=op(21,0,0)+op(5,150,0,0,100,-150,0)+op(14)
    for name,charset,encoded in [("expert",1,33),("expert-subset",2,36),("composite",0,65)]:
        prefix=bytes.fromhex("01000401")+index([b"Fixture"])
        composite=name=="composite"
        glyphs=index([op(14),base,accent,op(14,150,500,65,194)] if composite else [op(14),op(14),base])
        custom=bytes.fromhex("000022007d00ab") if composite else b""
        def top(offset):
            return index([num(offset if composite else charset)+bytes([15])+num(0 if composite else 1)+bytes([16])+
                          num(offset+len(custom))+bytes([17])+num(0)+num(offset+len(custom+glyphs))+bytes([18])])
        offset=len(prefix+top(0)+index([])*2)
        payload=prefix+top(offset)+index([])*2+custom+glyphs
        encoding="/Encoding << /Differences [65 /Aacute] >>" if composite else ""
        single("cff-"+name,f"BT /F 40 Tf 1 0 0 1 12 12 Tm <{encoded:02x}> Tj ET",extra="/Resources << /Font << /F 5 0 R >> >>",objects=[
          f"<< /Type /Font /Subtype /Type1 /BaseFont /Fixture /FirstChar {encoded} /LastChar {encoded} /Widths [600] /FontDescriptor 6 0 R {encoding} >>",
          "<< /Type /FontDescriptor /FontName /Fixture /Flags 4 /FontBBox [0 0 700 800] /ItalicAngle 0 /Ascent 800 /Descent 0 /CapHeight 700 /StemV 80 /FontFile3 7 0 R >>",
          stream(payload,"/Subtype /Type1C")])

def cid_cff_fixture():
    import struct
    # Tiny CID-keyed CFF with two nonconsecutive character identifiers.
    def index(parts):
        if not parts: return bytes(2)
        offsets=[1]
        for item in parts: offsets.append(offsets[-1]+len(item))
        return struct.pack(">HB",len(parts),1)+bytes(offsets)+b"".join(parts)
    num=lambda v:b"\x1d"+struct.pack(">i",v)
    esc=lambda n:bytes([12,n])
    prefix=b"\x01\x00\x04\x04"+index([b"ExampleCID"])
    strings=index([b"Adobe",b"Identity"])
    def top(charset,chars,fd,select):
        return index([num(391)+num(392)+num(0)+esc(30)+num(charset)+bytes([15])+num(chars)+bytes([17])
                      +num(fd)+esc(36)+num(select)+esc(37)])
    offset=len(prefix+top(0,0,0,0)+strings+index([]))
    charset=bytes.fromhex("00000A0014")
    # relative moveto, lines, endchar
    glyphs=index([bytes([14]),bytes.fromhex("8b8b15f8888b058bf95005fc888b050e"),
                  bytes.fromhex("8b8b15f9508b05fc88f950050e")])
    for variant in ("plain","matrix","arithmetic"):
        matrix = variant == "matrix"
        # Real DICT operands use decimal BCD nibble encoding.
        scale=bytes.fromhex("1e0a0015ff")
        fd_matrix = scale+num(0)+num(0)+bytes.fromhex("1e0a0008ff")+num(0)+num(0)+esc(7)
        fds=index([b"",fd_matrix] if matrix else [b""])
        if variant == "arithmetic":
            # Preserve the first line's 500-unit delta using transient storage, addition and duplication.
            calc=bytes.fromhex("1c00fa8b0c148b0c150c1b0c0a")
            glyphs=index([bytes([14]),bytes.fromhex("8b8b15")+calc+bytes.fromhex("8b058bf95005fc888b050e"),
                          bytes.fromhex("8b8b15f9508b05fc88f950050e")])
        payload=prefix+top(offset,offset+len(charset),offset+len(charset+glyphs),offset+len(charset+glyphs+fds))+strings+index([])+charset+glyphs+fds+(bytes([0,0,1,0]) if matrix else bytes(4))
        single("reportlab-cid-cff"+("-"+variant if variant!="plain" else ""),"BT /F 22 Tf 1 0 0 1 8 18 Tm <000a0014000a> Tj ET",
          extra="/Resources << /Font << /F 5 0 R >> >>",objects=[
            "<< /Type /Font /Subtype /Type0 /BaseFont /ExampleCID /Encoding /Identity-H /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /ExampleCID /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 700 /FontDescriptor 7 0 R >>",
            "<< /Type /FontDescriptor /FontName /ExampleCID /FontBBox [0 0 700 800] /Flags 4 /Ascent 800 /Descent 0 /CapHeight 700 /StemV 80 /ItalicAngle 0 /FontFile3 8 0 R >>",
            stream(payload,"/Subtype /CIDFontType0C")])



def print_state_fixture():
    single("print-rgb-state","/Print gs q .2 i 0 .4 .8 rg 8 8 40 28 re f Q",
           extra="/Resources << /ExtGState << /Print << /SA false /OP false /op false /SM .02 /FL 1 "
                 "/TR /Identity /UCR2 /Default /BG2 /Default >> >> >>")


def predefined_cmap_fixtures():
    import struct
    cases=[("UniJIS-UTF16-V","Japan1","300c65e5",7911,3284),("90ms-RKSJ-H","Japan1","93fa967b",3284,3722),
           ("UniKS-UTF16-H","Korea1","d55cae00",3296,1238),("UniCNS-UTF16-H","CNS1","81fa7063",4221,5956),
           ("UniGB-UTF8-H","GB1","e6b189e5ad97",1905,4659)]
    for cmap,collection,text,first,second in cases:
        with pikepdf.open(ROOT/"reportlab-cid-cff.pdf") as doc:
            page=doc.pages[0]
            font=page.Resources.Font.F
            font.Encoding=pikepdf.Name("/"+cmap)
            descendant=font.DescendantFonts[0]
            descendant.CIDSystemInfo.Ordering=collection
            cff=descendant.FontDescriptor.FontFile3
            program=cff.read_bytes()
            old=bytes.fromhex("00000A0014")
            assert program.count(old)==1
            cff.write(program.replace(old,struct.pack(">BHH",0,first,second)))
            baseline=54 if cmap.endswith("-V") else 28
            page.Contents=doc.make_stream(f"BT /F 20 Tf 1 0 0 1 30 {baseline} Tm <{text}> Tj ET".encode())
            doc.save(ROOT/("predefined-"+cmap+".pdf"),deterministic_id=True)

def jbig2_symbol_fixture():
    import struct
    def segment(number,kind,page,refs,body):
        return struct.pack(">IBB",number,kind,len(refs)<<5)+bytes(refs)+struct.pack(">BI",page,len(body))+body
    # The arithmetic dictionary and text payloads from ITU-T T.88 Annex H,
    # with two independent symbol dictionaries providing the three used IDs.
    dictionary=bytes.fromhex("080002ff00000002000000024fe78c200e1dc7cf0111c4b26fffac")
    text=bytes.fromhex("00000025000000080000000400000001000c08000000058d6e5a124085ffac")
    info=struct.pack(">IIIIBH",64,56,0,0,1,0)
    globals=segment(0,0,0,[],dictionary)
    local=segment(1,48,1,[],info)+segment(2,0,1,[],dictionary)+segment(3,7,1,[0,2],text)
    single("jbig2-arithmetic-symbols","q 64 0 0 56 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(local,"/Type /XObject /Subtype /Image /Width 64 /Height 56 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode /DecodeParms << /JBIG2Globals 6 0 R >>"),stream(globals)])

    # A retained empty dictionary seeds the arithmetic contexts used by the
    # first non-empty dictionary. Two later references use its exported symbols.
    empty=bytes.fromhex("0a0002ff0000000000000000ffac")
    inherited=bytes.fromhex("0900")+dictionary[2:]
    shared=segment(0,0,0,[],empty)+segment(1,0,0,[0],inherited)
    raw=segment(2,48,1,[],info)+segment(3,0,1,[],dictionary)+segment(4,7,1,[1,3],text)
    single("jbig2-retained-context","q 64 0 0 56 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(raw,"/Type /XObject /Subtype /Image /Width 64 /Height 56 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode /DecodeParms << /JBIG2Globals 6 0 R >>"),stream(shared)])

    # Annex H page 1 combines a global dictionary, a local collective bitmap,
    # and a text region using Huffman-coded symbol identifiers.
    common=bytes.fromhex("00010000000100000001e9cbf40026af04bff0782fe00040")
    second=bytes.fromhex("00010000000200000002e5cdf80079e0841081f08210861079f00080")
    region=bytes.fromhex("00000025000000080000000400000001000c0900100000000501100000000000000000000000000000000c4007087041d0")
    raw=segment(1,48,1,[],info)+segment(2,0,1,[],second)+segment(3,7,1,[0,2],region)
    single("jbig2-huffman-symbols","q 64 0 0 56 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(raw,"/Type /XObject /Subtype /Image /Width 64 /Height 56 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode /DecodeParms << /JBIG2Globals 6 0 R >>"),stream(segment(0,0,0,[],common))])

    # User-supplied equivalent of standard table A for collective bitmap sizes.
    bits="".join(f"{p:02b}{q:05b}" for p,q in [(1,4),(2,8),(3,16)])+"0011"
    table=bytes([0x42])+struct.pack(">ii",0,65808)+int(bits.ljust((len(bits)+7)//8*8,"0"),2).to_bytes((len(bits)+7)//8,"big")
    common=bytes([0,65])+common[2:]
    globals=segment(0,53,0,[],table)+segment(1,0,0,[0],common)
    local=segment(2,48,1,[],info)+segment(3,0,1,[],second)+segment(4,7,1,[1,3],region)
    single("jbig2-custom-huffman","q 64 0 0 56 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(local,"/Type /XObject /Subtype /Image /Width 64 /Height 56 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode /DecodeParms << /JBIG2Globals 6 0 R >>"),stream(globals)])

    # Aggregate the imported bitmap twice in one 16-by-8 symbol. The region
    # places that new symbol once, using a one-bit symbol-ID code.
    aggregated=struct.pack(">HII",0x1003,1,1)+bytes.fromhex("e9e14400023f8420")
    placed=struct.pack(">IIIIBHHI",16,8,4,4,0,0x11,0,1)+bytes.fromhex("0100000000000000000000000000000000000004")
    shared=segment(0,0,0,[],bytes.fromhex("00010000000100000001e9cbf40026af04bff0782fe00040"))
    raw=segment(1,48,1,[],info)+segment(2,0,1,[0],aggregated)+segment(3,7,1,[2],placed)
    single("jbig2-aggregate-huffman","q 64 0 0 56 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(raw,"/Type /XObject /Subtype /Image /Width 64 /Height 56 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode /DecodeParms << /JBIG2Globals 6 0 R >>"),stream(shared)])

    # Complete refinement/aggregation example on page three of ITU-T T.88 Annex H.
    raw=b"".join([
        segment(15,48,3,[],bytes.fromhex("00000025000000080000000000000000010000")),
        segment(16,0,0,[],bytes.fromhex("080002ff00000001000000014fe78d681b142f3fffac")),
        segment(17,0,3,[16],bytes.fromhex("080202ffffffffff00000003000000024fe9d7d590c3b526a7fb6d14983fffac")),
        segment(18,7,3,[17],bytes.fromhex("00000025000000080000000000000000008c1200000004a95c8bf4c37d966a28e5768fffac"))])
    single("jbig2-aggregate","q 74 0 0 16 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(raw,"/Type /XObject /Subtype /Image /Width 37 /Height 8 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode")])

def jpx_mapping_fixtures():
    import struct
    def box(tag, body):
        return struct.pack(">I", len(body)+8)+tag+body
    colors = [(216,48,12),(32,172,80),(64,96,220),(160,72,176)]
    for name in ("palette","palette-wide","order","alpha","premultiplied","ignore-alpha"):
        mode = "L" if name.startswith("palette") else "RGB" if name=="order" else "RGBA"
        source=Image.new(mode,(32,24))
        for y in range(24):
            for x in range(32):
                index=(x//8+y//6)%4
                rgb=colors[index]
                alpha=[0,64,128,255][y//6]
                if name=="premultiplied":
                    rgb=tuple((v*alpha+127)//255 for v in rgb)
                source.putpixel((x,y),index if mode=="L" else rgb if mode=="RGB" else (*rgb,alpha))
        emit=io.BytesIO()
        source.save(emit,format="JPEG2000",num_resolutions=2)
        raw=emit.getvalue()
        pos=raw.index(b"jp2h")-4
        end=pos+int.from_bytes(raw[pos:pos+4],"big")
        header=raw[pos+8:end]
        if name.startswith("palette"):
            header=header.replace(box(b"colr",bytes.fromhex("01000000000011")),box(b"colr",bytes.fromhex("01000000000010")))
            if name=="palette-wide":
                depths=[17,31,38]
                table=bytearray()
                for rgb in colors:
                    for c,(value,depth) in enumerate(zip(rgb,depths)):
                        sample=(value*((1<<depth)-1)+127)//255
                        if c==1: sample^=1<<(depth-1)
                        table.extend(sample.to_bytes((depth+7)//8,"big"))
                palette=bytes([16,128+30,37])+table
            else:
                palette=bytes([7]*3)+b"".join(bytes(rgb) for rgb in colors)
            header+=box(b"pclr",struct.pack(">HB",4,3)+palette)
            header+=box(b"cmap",b"".join(struct.pack(">HBB",0,1,c) for c in range(3)))
        if name=="order":
            header+=box(b"cdef",struct.pack(">H",3)+b"".join(struct.pack(">HHH",c,0,a) for c,a in [(2,1),(0,2),(1,3)]))
        if mode=="RGBA":
            definition=box(b"cdef",struct.pack(">H",4)+b"".join(struct.pack(">HHH",c,0,c+1) for c in range(3))
                           +struct.pack(">HHH",3,2 if name=="premultiplied" else 1,0))
            if b"cdef" in header:
                start=header.index(b"cdef")-4
                header=header[:start]+header[start+int.from_bytes(header[start:start+4],"big"):]
            header+=definition
        raw=raw[:pos]+box(b"jp2h",header)+raw[end:]
        mask={"alpha":1,"premultiplied":2}.get(name,0)
        single("jpx-map-"+name,"q 64 0 0 48 4 4 cm /Im Do Q",extra="/MediaBox [0 0 72 56] /Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(raw,f"/Type /XObject /Subtype /Image /Width 32 /Height 24 /Filter /JPXDecode /ColorSpace /DeviceRGB /SMaskInData {mask}")])

def jpx_coding_styles():
    import os
    with tempfile.TemporaryDirectory() as directory:
        path=Path(directory)
        source=Image.new("RGB",(47,31))
        source.putdata([((y*7+x*11)%256,(x*y*9)%256,(x*3+y*31)%256) for y in range(31) for x in range(47)])
        source.save(path/"source.ppm")
        for flags in (1,2,4,8,16,32,63):
            encoded=path/"image.jp2"
            subprocess.run([os.environ.get("OPJ_COMPRESS","opj_compress"),"-i",str(path/"source.ppm"),"-o",str(encoded),
                            "-n","3","-b","16,16","-M",str(flags),"-r","8,3,1"],check=True,stdout=subprocess.DEVNULL)
            single(f"jpx-style-{flags}","q 47 0 0 31 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
                   objects=[stream(encoded.read_bytes(),"/Type /XObject /Subtype /Image /Width 47 /Height 31 /Filter /JPXDecode")])

def jpx_roi_fixtures():
    import os
    with tempfile.TemporaryDirectory() as directory:
        path=Path(directory)
        image=Image.new("RGB",(32,24))
        image.putdata([((7*x+3*y)%256,(5*x+17*y)%256,(x*y+21)%256) for y in range(24) for x in range(32)])
        image.save(path/"source.ppm")
        for name,options in [("reversible",[]),("irreversible",["-I"])]:
            dest=path/"image.jp2"
            subprocess.run([os.environ["OPJ_COMPRESS"],"-i",str(path/"source.ppm"),"-o",str(dest),
                            "-n","3","-ROI","c=1,U=7",*options],check=True,stdout=subprocess.DEVNULL)
            single("jpx-roi-"+name,"q 64 0 0 48 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
                   objects=[stream(dest.read_bytes(),"/Type /XObject /Subtype /Image /Width 32 /Height 24 /Filter /JPXDecode")])

def jpx_component_fixtures():
    import struct
    def marker(kind,body):
        return bytes([255,kind])+struct.pack(">H",len(body)+2)+body
    for name,steps,levels in [("component-style",[1,1,1],[1,3,2]),("subsampled",[1,2,2],[3,2,1])]:
        channels=[]
        sizes=[]
        for c in range(3):
            step=steps[c]
            w,h=(32+step-1)//step,(24+step-1)//step
            im=Image.new("L",(w,h))
            im.putdata([(x*17+y*29+c*53)%256 for y in range(h) for x in range(w)])
            enc=io.BytesIO()
            im.save(enc,format="JPEG2000",no_jp2=True,tile_size=(16//step,16//step),num_resolutions=levels[c],plt=True)
            raw=enc.getvalue()
            def body(tag):
                i=raw.index(bytes([255,tag]))
                return raw[i+4:i+2+int.from_bytes(raw[i+2:i+4],"big")]
            sizes.append(body(81))
            cod,qcd=body(82),body(92)
            pos=raw.index(bytes.fromhex("ff90"))
            tiles=[]
            while raw[pos:pos+2]==bytes.fromhex("ff90"):
                end=pos+int.from_bytes(raw[pos+6:pos+10],"big")
                hpos=pos+12
                lengths=[]
                while raw[hpos:hpos+2]!=bytes.fromhex("ff93"):
                    length=int.from_bytes(raw[hpos+2:hpos+4],"big")
                    if raw[hpos+1]==88:
                        n=0
                        for b in raw[hpos+5:hpos+2+length]:
                            n=(n<<7)|(b&127)
                            if b<128: lengths.append(n);n=0
                    hpos+=2+length
                assert len(lengths)==levels[c]
                pieces=[]
                hpos+=2
                for n in lengths: pieces.append(raw[hpos:hpos+n]);hpos+=n
                assert hpos==end
                tiles.append(pieces)
                pos=end
            channels.append((cod,qcd,tiles))
        raw=bytes.fromhex("ff4f")+marker(81,sizes[0][:34]+bytes.fromhex("0003")+b"".join(bytes([7,step,step]) for step in steps))
        raw+=marker(82,channels[0][0])+marker(92,channels[0][1])
        for c in (1,2):
            cod,qcd,_=channels[c]
            raw+=marker(83,bytes([c,cod[0]&1])+cod[5:])+marker(93,bytes([c])+qcd)
        for t in range(len(channels[0][2])):
            payload=b"".join(channels[c][2][t][r] for r in range(max(levels)) for c in range(3) if r<levels[c])
            raw+=marker(144,struct.pack(">HIBB",t,14+len(payload),0,1))+bytes.fromhex("ff93")+payload
        raw+=bytes.fromhex("ffd9")
        single("jpx-"+name,"q 64 0 0 48 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(raw,"/Type /XObject /Subtype /Image /ColorSpace /DeviceRGB /Width 32 /Height 24 /Filter /JPXDecode")])

def jpx_quantization_fixtures():
    import struct
    source=Image.new("RGB",(32,24))
    source.putdata([(128+((x+y)%16)-8,128+((x+2*y)%64)-32,(x*11+y*5)%256) for y in range(24) for x in range(32)])
    for name in ("derived","component-quant","mixed-precision","extended-box"):
        encoded=io.BytesIO()
        source.save(encoded,format="JPEG2000",no_jp2=name!="extended-box",irreversible=name in ("derived","component-quant"),num_resolutions=3,mct=0)
        raw=encoded.getvalue()
        if name=="extended-box":
            pos=raw.index(b"jp2c")-4
            raw=raw[:pos]+struct.pack(">I4sQ",1,b"jp2c",len(raw)-pos+8)+raw[pos+8:]
        elif name=="mixed-precision":
            raw=bytearray(raw)
            siz=raw.index(bytes.fromhex("ff51"))+40
            raw[siz]=3
            raw[siz+3]=5
            raw=bytes(raw)
        else:
            pos=raw.index(bytes.fromhex("ff5c"))
            length=int.from_bytes(raw[pos+2:pos+4],"big")
            body=raw[pos+4:pos+2+length]
            assert body[0]&31==2
            if name=="derived":
                raw=raw[:pos]+bytes.fromhex("ff5c0005")+bytes([(body[0]&224)|1])+body[1:3]+raw[pos+2+length:]
            else:
                component=bytearray(body)
                component[2]^=64 # distinct LL mantissa on the green channel
                qcc=bytes.fromhex("ff5d")+struct.pack(">HB",len(component)+3,1)+component
                raw=raw[:pos+length+2]+qcc+raw[pos+length+2:]
        single("jpx-"+name,"q 64 0 0 48 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(raw,"/Type /XObject /Subtype /Image /ColorSpace /DeviceRGB /Width 32 /Height 24 /Filter /JPXDecode")])

def jpeg2000_fixtures():
    for name, mode, levels, boxed, transform in [("gray","L",1,False,0),("rgb","RGB",1,True,0),("wavelet","RGB",4,True,1),("blocks","L",3,True,0),("lossy","RGB",4,True,1),("tiled","RGB",3,True,1)]+[(prefix+order,"RGB",3,True,1) for prefix in ("layers-","precinct-") for order in ("LRCP","RLCP","RPCL","PCRL","CPRL")]:
        w,h=(131,91) if name in ("blocks","tiled") or name.startswith("precinct-") else (31,23)
        source=Image.new(mode,(w,h))
        for y in range(h):
            for x in range(w):
                value=(x*23+y*13+x*y*7)%256
                source.putpixel((x,y),value if mode=="L" else (value,(x*3+y*23)%256,(x*y*5+y)%256))
        data=io.BytesIO()
        source.save(data,format="JPEG2000",no_jp2=not boxed,tile_size=(43,37) if name=="tiled" or name.startswith("precinct-") else None,precinct_size=(16,16) if name.startswith("precinct-") else None,num_resolutions=levels,irreversible=name=="lossy",progression=name.split("-")[1] if "-" in name else "LRCP",quality_layers=[12,4,1] if "-" in name else [4] if name=="lossy" else [1],mct=transform,codeblock_size=(16,16))
        single("jpx-"+name,f"q {w} 0 0 {h} 4 4 cm /Im Do Q",extra=f"/MediaBox [0 0 {w+8} {h+8}] /Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(data.getvalue(),f"/Type /XObject /Subtype /Image /Width {w} /Height {h} /Filter /JPXDecode")])

    for mode in ("I;16","CMYK"):
        source=Image.new(mode,(35,27))
        for y in range(source.height):
            for x in range(source.width):
                source.putpixel((x,y),((x*3419+y*7753)&65535) if mode=="I;16" else (x*7%256,y*9%256,x*y%256,(x+y)*4%256))
        data=io.BytesIO()
        source.save(data,format="JPEG2000",no_jp2=mode=="CMYK",tile_size=(17,13) if mode=="CMYK" else None,num_resolutions=2)
        if mode=="I;16": assert list(Image.open(io.BytesIO(data.getvalue())).getdata())==list(source.getdata())
        hdr="/ColorSpace /DeviceCMYK /BitsPerComponent 8" if mode=="CMYK" else "/ColorSpace /DeviceGray /BitsPerComponent 16"
        single("jpx-"+("gray16" if mode=="I;16" else "cmyk"),"q 70 0 0 54 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(data.getvalue(),"/Type /XObject /Subtype /Image /Width 35 /Height 27 /Filter /JPXDecode "+hdr)])

    for precision in (1,2,4):
        # Losslessly encode the signed deviations around zero, then describe the
        # actual precision in both JP2 and SIZ. QCD is unchanged.
        w,h=29,17
        source=Image.new("L",(w,h))
        maximum=(1<<precision)-1
        values=[(3*x+5*y+x*y)&maximum for y in range(h) for x in range(w)]
        source.putdata([128-(1<<(precision-1))+v for v in values])
        blob=io.BytesIO()
        source.save(blob,format="JPEG2000",num_resolutions=2,tile_size=(15,11))
        encoded=bytearray(blob.getvalue())
        encoded[encoded.index(b"ihdr")+14]=precision-1
        encoded[encoded.index(bytes.fromhex("ff51"))+40]=precision-1
        single("jpx-packed-"+str(precision),"q 58 0 0 34 4 4 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(bytes(encoded),f"/Type /XObject /Subtype /Image /Width {w} /Height {h} /Filter /JPXDecode")])

    # Split OpenJPEG's packets into interleaved tile parts using its PLT packet lengths.
    # Each packet gets a sequential SOP marker and each tile repeats the default COD.
    import struct
    data=io.BytesIO()
    source=Image.new("RGB",(47,31))
    source.putdata([((13*x+7*y)%256,(x*y)%256,(x+29*y)%256) for y in range(31) for x in range(47)])
    source.save(data,format="JPEG2000",plt=True,tile_size=(17,15),num_resolutions=2,quality_layers=[4,1])
    boxed=data.getvalue()
    box=boxed.index(b"jp2c")-4
    raw=boxed[box+8:]
    pos=raw.index(b"\xff\x90")
    main=bytearray(raw[:pos])
    ci=main.index(b"\xff\x52"); main[ci+4]|=2
    cod=bytes(main[ci:ci+2+int.from_bytes(main[ci+2:ci+4],"big")])
    pieces=[]
    while raw[pos:pos+2]==b"\xff\x90":
        tile,length=struct.unpack(">HI",raw[pos+4:pos+10])
        end=pos+length
        h=pos+12
        packet_sizes=[]
        while raw[h:h+2]!=b"\xff\x93":
            size=int.from_bytes(raw[h+2:h+4],"big")
            if raw[h:h+2]==b"\xff\x58":
                n=0
                for b in raw[h+5:h+2+size]:
                    n=(n<<7)|(b&127)
                    if b<128: packet_sizes.append(n); n=0
            h+=2+size
        h+=2
        packets=[]
        for length in packet_sizes: packets.append(raw[h:h+length]); h+=length
        assert h==end
        split=len(packets)//2
        for i,group in enumerate((packets[:split],packets[split:])):
            body=(cod if i==0 else b"")+b"\xff\x93"+b"".join(b"\xff\x91"+struct.pack(">HH",4,j)+packet for j,packet in enumerate(group))
            pieces.append((i,tile,b"\xff\x90"+struct.pack(">HHIBB",10,tile,len(body)+12,i,2)+body))
        pos=end
    payload=bytes(main)+b"".join(part for _,_,part in sorted(pieces))+b"\xff\xd9"
    payload=boxed[:box]+struct.pack(">I",len(payload)+8)+b"jp2c"+payload
    w,h=source.size
    single("jpx-tile-parts",f"q {w} 0 0 {h} 4 4 cm /Im Do Q",extra=f"/MediaBox [0 0 {w+8} {h+8}] /Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(payload,f"/Type /XObject /Subtype /Image /Width {w} /Height {h} /Filter /JPXDecode")])


def triangle_mesh_fixtures():
    for kind in (6,7):
        # Two adjacent patches use a shared edge and continuous corner colors.
        points = [(8,8),(8,24),(8,40),(8,56),(20,56),(32,56),(44,56),(44,40),(44,24),(44,8),(32,8),(20,8)]
        inner = [(18,20),(17,44),(35,43),(34,21)] if kind==7 else []
        payload = bytes([0])+bytes(v for point in points+inner for v in point)+bytes([32,72,144, 32,110,144, 86,110,144, 86,72,144])
        first_patch = payload
        # Flag 2 takes points 7..10 in order (top right down to bottom right).
        points = [(56,8),(68,8),(80,8),(80,24),(80,40),(80,56),(68,56),(56,56)]
        inner = [(56,40),(56,24),(68,24),(68,40)] if kind==7 else []
        payload += bytes([2])+bytes(v for point in points+inner for v in point)+bytes([140,72,144, 140,110,144])
        header=f"/ShadingType {kind} /ColorSpace /DeviceRGB /BitsPerCoordinate 8 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 255 0 255 0 1 0 1 0 1]"
        if kind == 6:
            def packed_patch(record):
                value = "".join(f"{byte:08b}" for byte in record[1:])
                return f"{record[0]:02b}"+value+"000000"
            bits = packed_patch(first_patch)+packed_patch(payload[len(first_patch):])
            packed = int(bits.ljust((len(bits)+7)//8*8,"0"),2).to_bytes((len(bits)+7)//8,"big")
            single("mesh-patch-packed","/S sh",extra="/Resources << /Shading << /S 5 0 R >> >>",
                objects=[stream(packed,header.replace("/BitsPerFlag 8","/BitsPerFlag 2"))])
        single("mesh-patch-"+str(kind),"/S sh",extra="/Resources << /Shading << /S 5 0 R >> >>",objects=[stream(payload,header)])

    # Three RGB samples, four bits per channel, packed without padding between samples.
    single("gradient-sampled","/S sh",extra="/Resources << /Shading << /S << /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 96 0] /Function 5 0 R >> >> >>",
        objects=[stream(bytes.fromhex("f004c300f0"),"/FunctionType 0 /Domain [0 1] /Range [0 1 0 1 0 1] /Size [3] /BitsPerSample 4 /Encode [2 0]")])

    for kind in (4,5):
        vertices=[(8,8,30,90,150),(80,8,30,90,150),(8,56,30,90,150),(80,56,30,90,150)]
        vertices = [(x,y,30+2*x,50+2*y,150) for x,y,*_ in vertices]
        payload=b"".join((bytes([int(i==3)]) if kind==4 else b"")+bytes(v) for i,v in enumerate(vertices))
        hdr=f"/ShadingType {kind} /ColorSpace /DeviceRGB /BitsPerCoordinate 8 /BitsPerComponent 8 /Decode [0 255 0 255 0 1 0 1 0 1]"
        single("mesh-"+str(kind),"/M sh",extra="/Resources << /Shading << /M 5 0 R >> >>",objects=[
            stream(payload,hdr+(" /BitsPerFlag 8" if kind==4 else " /VerticesPerRow 2"))])
        payload=b"".join((bytes([int(i==3)]) if kind==4 else b"")+bytes([x,y,t]) for i,(x,y,t) in
                         enumerate([(8,8,0),(80,8,255),(8,56,0),(80,56,255)]))
        hdr=f"/ShadingType {kind} /ColorSpace /DeviceRGB /BitsPerCoordinate 8 /BitsPerComponent 8 /Decode [0 255 0 255 0 1]"
        function="/Function << /FunctionType 2 /Domain [0 1] /C0 [0 .25 .5] /C1 [.75 .5 0] /N 2 >>"
        single("mesh-function-"+str(kind),"/M sh",extra="/Resources << /Shading << /M 5 0 R >> >>",objects=[
            stream(payload,hdr+" "+function+(" /BitsPerFlag 8" if kind==4 else " /VerticesPerRow 2"))])



def jbig2_arithmetic_fixtures():
    import struct
    from random import Random
    def segment(n,t,data):
        return struct.pack(">IBBBI",n,t,0,1,len(data))+data
    for template in range(4):
        w,h=54,44
        page=struct.pack(">IIIIBH",w,h,0,0,0,0)
        params=bytes.fromhex("03fffdff02fefefe") if template==0 else bytes([3 if template==1 else 2,255])
        # Annex H.2 segment 11 contains a TPGD-coded region for template zero.
        # For the other templates use deterministic MQ decisions and Poppler as oracle.
        rng=Random(template)
        encoded=bytes.fromhex("04eeed87fbcb2bffac") if template==0 else bytes(rng.randrange(255) for _ in range((0,196,119,133)[template]))+bytes.fromhex("ffac")
        region=struct.pack(">IIIIBB",w,h,0,0,0,8+2*template)+params+encoded
        payload=segment(1,48,page)+segment(2,39,region)
        single("jbig2-arith-"+str(template),"q 54 0 0 44 8 8 cm /Im Do Q",extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(payload,"/Type /XObject /Subtype /Image /Width 54 /Height 44 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode")])


def blend_fixtures():
    for mode in ("Multiply","Screen","Overlay","Darken","Lighten","ColorDodge","ColorBurn","HardLight",
                 "SoftLight","Difference","Exclusion","Hue","Saturation","Color","Luminosity"):
        single("blend-"+mode.lower(), ".2 .6 .8 rg 0 0 96 64 re f q /G gs .9 .4 .1 rg 8 8 64 40 re f Q 0 0 0 rg 72 0 24 16 re f",
               extra=f"/Resources << /ExtGState << /G << /BM /{mode} /ca .75 >> >> >>")


def interpolated_images():
    for kind in ("rgb","stencil"):
        hdr="/ImageMask true /BitsPerComponent 1" if kind=="stencil" else "/ColorSpace /DeviceRGB /BitsPerComponent 8"
        data=bytes([64,128]) if kind=="stencil" else bytes([255,0,0,0,255,0,0,0,255,255,255,255])
        single("interpolation-"+kind,"q 1 0 0 rg 32 0 0 32 4 4 cm /Im Do Q",extra="/MediaBox [0 0 40 40] /Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(data,"/Type /XObject /Subtype /Image /Width 2 /Height 2 /Interpolate true "+hdr)])

def layer_fixtures():
    def create(name,content,config="",group=""):
        write("layer-"+name,[
            "<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [5 0 R 6 0 R] /D << /BaseState /OFF /ON [5 0 R] "+config+" >> >> >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 96 64] /Resources << /Properties << /On 5 0 R /Off 6 0 R /Either 7 0 R >> /XObject << /Logo 8 0 R >> >> /Contents 4 0 R >>",
            stream(content),"<< /Type /OCG /Name (Shown) >>","<< /Type /OCG /Name (Hidden) "+group+" >>",
            "<< /Type /OCMD /VE [/And 5 0 R [/Not 6 0 R]] >>",
            stream("1 0 0 rg 0 0 90 55 re f","/Type /XObject /Subtype /Form /BBox [0 0 96 64] /OC 6 0 R")])
    create("nested","/OC /On BDC 0 1 0 rg 5 5 75 50 re f /OC /Off BDC 1 0 0 rg 0 0 96 64 re f EMC 12 12 16 16 re f EMC /Logo Do")
    create("expression","/OC /Either BDC 0 0 1 rg 10 12 64 24 re f EMC")
    create("usage","/OC /Off BDC 0 1 0 rg 4 12 56 24 re f EMC","/AS [<< /Event /View /Category [/View] /OCGs [6 0 R] >>]",
           "/Usage << /View << /ViewState /ON >> >>")

def text_clip_fixtures():
    for mode in range(4,8):
        with pikepdf.open(ROOT/"type1-binary.pdf") as doc:
            ops=f"q 11 4 81 52 re W n 1 0 0 rg 0 0 1 RG 2 w BT /F 30 Tf {mode} Tr 8 16 Td (A) Tj (AA) Tj ET 0 1 0 rg 0 26 96 38 re f Q 0 0 0 rg 87 2 3 3 re f"
            doc.pages[0].Contents=doc.make_stream(ops.encode())
            doc.save(ROOT/f"type1-textclip-{mode}.pdf",deterministic_id=True)

def fixtures():
    device_lut_fixture("RGB", True)
    device_lut_fixture("RGB")
    device_lut_fixture("L")
    layer_context_fixtures()
    line_detail_fixtures()
    free_text_fixtures()
    default_color_fixtures()
    special_mesh_fixtures()
    calibrated_fixtures()
    tint_fixtures()
    function_surface_fixtures()
    fixed_annotation_fixtures()
    truetype_attachment_fixtures()
    composite_widget_fixtures()
    opentype_quadratic_fixtures()
    supplied_font_fixtures()
    graphics_state_font_fixture()
    reference_proxy_fixture()
    compatibility_section_fixture()
    image_matte_fixtures()
    jp2_color_fixtures()
    type3_fixtures()
    graphics_mask_fixtures()
    interpolated_images()
    layer_fixtures()
    symbol_fixtures()
    print_state_fixture()
    type1_fixtures()
    text_clip_fixtures()
    cubic_fixture()
    calculator_fixtures()
    simple_cff_fixtures()
    cid_cff_fixture()
    predefined_cmap_fixtures()
    jbig2_symbol_fixture()
    jpx_coding_styles()
    jpx_mapping_fixtures()
    jpx_roi_fixtures()
    jpx_component_fixtures()
    jpx_quantization_fixtures()
    jpeg2000_fixtures()
    pattern_fixtures()
    for precision in (0,1,2): cmyk_profile_fixture(precision)
    triangle_mesh_fixtures()
    markup_fixtures()
    geometric_annotation_fixtures()
    knockout_fixtures()
    isolated_group_fixture()
    blend_fixtures()
    bars = "0 0 1 rg 8 8 20 16 re f 1 0 0 rg 28 18 20 30 re f"
    preview_fixtures()
    customer_upload_fixtures()
    photographic_fixtures()
    single("stroke-dash-odd", "4 w [8 4 2] 3 d 4 16 m 40 16 l 40 48 l 88 48 l S")
    single("stroke-dash-closed", "2 j 4 w [6 2] 2 d 12 12 68 36 re S")
    single("stroke-dash-reset", "q [0 8] 0 d 1 J 4 w 8 16 m 88 16 l S Q [] 0 d 4 w 8 42 m 88 42 l S")
    single("color-overlap", bars)
    single("grayscale", "0 g 0 0 16 64 re f 0.5 g 16 0 24 64 re f 0.75 g 40 0 32 64 re f")
    single("blank", "")
    single("flate-stream", bars, compressed=True)
    single("negative-rectangle", "0.5 g 72 32 -46 -18 re f")
    single("evenodd-hole", "4 4 88 56 re 16 16 64 32 re f*")
    single("nonzero-hole", "4 4 88 56 re 16 48 64 -32 re f")
    single("nonzero-solid", "4 4 88 56 re 16 16 64 32 re f")
    single("translated-state", "q 1 0 0 1 8 10 cm 1 0 0 rg 0 0 20 12 re f Q 0 0 8 10 re f")
    single("nested-scale", "q 2 0 0 2 4 6 cm q 1 0 0 1 8 6 cm 0 1 0 rg 0 0 20 12 re f Q 0 0 4 4 re f Q")
    single("off-page", "0 0 1 rg -32 -10 64 32 re f 1 0 0 rg 70 50 80 50 re f")
    single("crop-offset", bars, inherited="/CropBox [8 4 84 48]")
    for rotation in (90, 180, 270):
        single(f"rotate-{rotation}", bars, inherited=f"/Rotate {rotation}")
    single("split-stream", "0 0 1 rg q 1 0 0 1", contents="[4 0 R 5 0 R]", objects=[stream("12 8 cm 0 0 20 30 re f Q")])
    for cap in (0,1,2):
        single(f"stroke-cap-{cap}", f"{cap} J 8 w 0 0 1 RG 12 20 m 80 44 l S")
    for join in (0,1,2):
        single(f"stroke-join-{join}", f"{join} j 8 w 0 G 10 12 m 50 52 l 84 20 l S")
    single("stroke-fill", "0 1 0 rg 0 0 1 RG 4 w 8 8 64 36 re B")
    single("stroke-scale", "q 2 0 0 1 4 4 cm 4 w 4 4 32 32 re S Q")
    single("clip-restore", "q 10 10 50 40 re W n 1 0 0 rg 0 0 96 64 re f Q 0 0 16 16 re f")
    single("clip-evenodd", "4 4 88 56 re 16 16 64 32 re W* n 0 0 1 rg 0 0 96 64 re f")
    single("form-matrix", "q 1 0 0 1 12 8 cm /Stamp Do Q 0 0 8 8 re f",
           extra="/Resources << /XObject << /Stamp 5 0 R >> >>",
           objects=[stream("0 0 1 rg -16 -16 64 64 re f","/Type /XObject /Subtype /Form /BBox [0 0 20 32] /Matrix [2 0 0 1 0 0]")])
    single("ascii85-flate", "", contents="5 0 R", objects=[
        stream(base64.a85encode(zlib.compress(bars.encode()))+b"~>", "/Filter [/ASCII85Decode /FlateDecode]")])
    for predictor in (2,10,11,12,13,14,15):
        rows = [[20,60,90],[80,110,150],[10,200,244]]
        encoded = bytearray()
        for y,row in enumerate(rows):
            f = (y+1) if predictor == 15 else 1 if predictor == 2 else predictor-10
            if predictor != 2:
                encoded.append(f)
            for x,v in enumerate(row):
                a = row[x-1] if x else 0
                b = rows[y-1][x] if y else 0
                c = rows[y-1][x-1] if x and y else 0
                p = a+b-c
                paeth = min((a,b,c), key=lambda n:abs(p-n))
                encoded.append((v-[0,a,b,(a+b)//2,paeth][f])%256)
        single(f"predictor-{predictor}", "q 30 0 0 30 8 8 cm /Im Do Q",
               extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(encoded, "/Type /XObject /Subtype /Image /Width 3 /Height 3 /ColorSpace /DeviceGray " +
                               f"/BitsPerComponent 8 /DecodeParms << /Predictor {predictor} /Columns 3 >>", True)])
    single("invalid-form-cycle", "/Loop Do", extra="/Resources << /XObject << /Loop 5 0 R >> >>",
           objects=[stream("/Loop Do","/Type /XObject /Subtype /Form /BBox [0 0 20 32]")])
    single("triangle", "6 8 m 88 12 l 25 56 l h f")
    single("bezier", "4 8 m 16 78 72 72 92 8 c h f")
    single("bezier-shorthand", "6 8 m 32 62 48 28 v 72 4 90 52 y 90 8 l h f")
    for name, space, samples, compressed in [
            ("rgb-image", "DeviceRGB", bytes.fromhex("ff0000 00ff00 0000ff 000000"), False),
            ("gray-image", "DeviceGray", bytes([0,96,160,255]), True)]:
        single(name, "q 24 0 0 24 16 16 cm /Im Do Q", extra="/Resources << /XObject << /Im 5 0 R >> >>",
               objects=[stream(samples, f"/Type /XObject /Subtype /Image /Width 2 /Height 2 /BitsPerComponent 8 /ColorSpace /{space}", compressed)])
    write("nested-pages", ["<< /Type /Catalog /Pages 2 0 R >>",
          "<< /Type /Pages /Kids [5 0 R 3 0 R] /Count 2 /MediaBox [0 0 96 64] >>",
          "<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>", stream(bars),
          "<< /Type /Pages /Parent 2 0 R /Kids [6 0 R] /Count 1 /Rotate 90 >>",
          "<< /Type /Page /Parent 5 0 R /Contents 7 0 R >>", stream("4 4 16 16 re f")])
    for font_name in ("Helvetica","Helvetica-Bold","Helvetica-Oblique","Helvetica-BoldOblique",
                      "Times-Roman","Times-Bold","Times-Italic","Times-BoldItalic",
                      "Courier","Courier-Bold","Courier-Oblique","Courier-BoldOblique"):
        single("standard-"+font_name.lower(), "/Span << /MCID 0 >> BDC BT /F 12 Tf 1 0 0 1 3 39 Tm (Invoice 123) Tj 14 TL (Total: $4.50) ' ET EMC",
               extra="/Resources << /Font << /F 5 0 R >> >>",
               objects=[f"<< /Type /Font /Subtype /Type1 /BaseFont /{font_name} /Encoding /WinAnsiEncoding >>"])
    single("standard-differences","BT /F 15 Tf 1 0 0 1 6 32 Tm (AB) Tj ET",
           extra="/Resources << /Font << /F 5 0 R >> >>",
           objects=["<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding << /BaseEncoding /WinAnsiEncoding /Differences [65 /Euro /eacute] >> >>"])
    single("unsupported-type1", "BT /F 12 Tf 1 0 0 1 5 20 Tm (Hello) Tj ET",
           extra="/Resources << /Font << /F 5 0 R >> >>",
           objects=["<< /Type /Font /Subtype /Type1 /BaseFont /ArbitraryMissingFont >>"])
    single("alpha-fill", "/G gs 0 0 10 10 re f",
           extra="/Resources << /ExtGState << /G << /Type /ExtGState /ca 0.5 >> >> >>")
    single("unsupported-transparency", "/G gs 0 0 10 10 re f",
           extra="/Resources << /ExtGState << /G << /Type /ExtGState /BM /UnknownMode >> >> >>")
    resources = "/Resources << /XObject << /Im 5 0 R >> >>"
    paint = "0 1 0 rg 0 0 96 64 re f 1 0 0 rg q 64 0 0 32 12 12 cm /Im Do Q"
    for depth in (1,2,4,16):
        values = [(0,1,(1 << depth)-1), ((1 << depth)-1,0,1)]
        samples = bytearray()
        for row in values:
            bits = "".join(format(n, "0%db" % depth) for n in row)
            samples.extend(int(bits.ljust((len(bits)+7)//8*8,"0"),2).to_bytes((len(bits)+7)//8,"big"))
        hdr = f"/Type /XObject /Subtype /Image /Width 3 /Height 2 /BitsPerComponent {depth} /ColorSpace /DeviceGray /Decode [1 0]"
        single(f"packed-gray-{depth}",paint,extra=resources,objects=[stream(samples,hdr)])
        for predictor in (2,15):
            delta=bytearray()
            stride=len(samples)//2
            for y,row in enumerate(values):
                if predictor == 2:
                    residual=[(n-(row[i-1] if i else 0))% (1<<depth) for i,n in enumerate(row)]
                    packed="".join(format(n,"0%db" % depth) for n in residual)
                    delta.extend(int(packed.ljust(stride*8,"0"),2).to_bytes(stride,"big"))
                else:
                    delta.append(2)
                    for i in range(stride):
                        delta.append((samples[y*stride+i]-(samples[i] if y else 0))%256)
            params=f"/DecodeParms << /Predictor {predictor} /Columns 3 /BitsPerComponent {depth} >>"
            single(f"packed-predictor-{predictor}-{depth}",paint,extra=resources,objects=[stream(delta,hdr+" "+params,True)])
    stencil = "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ImageMask true"
    single("stencil",paint,extra=resources,objects=[stream(bytes([64,128]),stencil)])
    image = "/Type /XObject /Subtype /Image /Width 2 /Height 2 /BitsPerComponent 8 /ColorSpace /DeviceRGB"
    rgb = bytes.fromhex("ff0000 0000ff 000000 ff0000")
    single("key-mask",paint,extra=resources,objects=[stream(rgb,image+" /Mask [255 255 0 0 0 0]")])
    single("explicit-mask",paint,extra=resources,objects=[stream(rgb,image+" /Mask 6 0 R"),stream(bytes([64,128]),stencil)])
    single("soft-mask",paint,extra=resources,objects=[stream(rgb,image+" /SMask 6 0 R"),
          stream(bytes([255,64,128,0]),"/Type /XObject /Subtype /Image /Width 2 /Height 2 /BitsPerComponent 8 /ColorSpace /DeviceGray")])
    single("alpha-state", "q /G gs 0 0 1 rg 4 4 60 30 re f 1 0 0 RG 4 w 10 10 24 16 re S Q 4 4 10 10 re f",
           extra="/Resources << /ExtGState << /G << /BM /Normal /ca 0.25 /CA 0.75 >> >> >>")
    base = (ROOT / "color-overlap.pdf").read_bytes()
    previous = int(base.split(b"startxref")[-1].split()[0])
    change = b"4 0 obj\n"+stream("0 1 0 rg 4 4 64 48 re f")+b"\nendobj\n"
    tail = f"xref\n4 1\n{len(base):010} 00000 n \ntrailer\n<< /Root 1 0 R /Size 5 /Prev {previous} >>\nstartxref\n{len(base)+len(change)}\n%%EOF\n".encode()
    (ROOT / "incremental-content.pdf").write_bytes(base+change+tail)
    (ROOT / "invalid-incremental-cycle.pdf").write_bytes(base+change+tail.replace(f"/Prev {previous}".encode(),f"/Prev {len(base)+len(change)}".encode()))
    single("annot-appearance", "q 1 0 0 rg 0 0 96 48 re f Q", extra="/Annots [5 0 R]",
           objects=["<< /Type /Annot /Subtype /Square /Rect [12 12 60 36] /F 4 /AP << /N 6 0 R >> >>",
                    stream("0 0 1 rg 4 4 24 12 re f", "/Type /XObject /Subtype /Form /BBox [4 4 36 20] /Matrix [0 1 -1 0 32 0]")])
    single("annot-state",bars,extra="/Annots [5 0 R 7 0 R]",
           objects=["<< /Type /Annot /Subtype /Stamp /F 4 /Rect [10 8 74 40] /AS /On /AP << /N << /On 6 0 R >> >> >>",
                    stream("0 1 0 rg 0 0 16 16 re f", "/Type /XObject /Subtype /Form /BBox [0 0 16 16]"),
                    "<< /Type /Annot /Subtype /Text /Rect [0 0 90 60] /F 2 >>"])
    single("invisible-link",bars,extra="/Annots [5 0 R]",objects=[
           "<< /Type /Annot /Subtype /Link /Rect [4 8 84 48] /Border [0 0 0] >>"])
    single("asciihex-content","",contents="5 0 R",objects=[stream(bars.encode().hex().encode()+b">", "/Filter /ASCIIHexDecode")])
    single("runlength-content","",contents="5 0 R",objects=[stream(bytes([len(bars)-1])+bars.encode()+bytes([248,32,128]),"/Filter /RunLengthDecode")])
    # Literal codes exercise all dictionary-width transitions; Poppler checks both EarlyChange conventions.
    for early in (0,1):
        raw = bars.encode()+b" "*3900
        codes = [(256,9)]
        width,next_code = 9,258
        for n,byte in enumerate(raw):
            codes.append((byte,width))
            if n and next_code < 4096:
                next_code+=1
                if width < 12 and next_code+early == 1 << width: width+=1
        codes.append((257,width))
        bits="".join(format(code,"0%db" % length) for code,length in codes)
        packed=int(bits.ljust((len(bits)+7)//8*8,"0"),2).to_bytes((len(bits)+7)//8,"big")
        single(f"lzw-width-{early}","",contents="5 0 R",objects=[
            stream(packed,f"/Filter /LZWDecode /DecodeParms << /EarlyChange {early} >>")])
    # Clear, a literal space, the not-yet-entered dictionary code, another reference, EOD.
    codes=[256,32,258,258,257]
    bits="".join(format(n,"09b") for n in codes)
    packed=int(bits.ljust(48,"0"),2).to_bytes(6,"big")
    single("lzw-dictionary",bars,contents="[4 0 R 5 0 R]",objects=[stream(packed,"/Filter /LZWDecode")])
    for name,compression,k in [("group4","group4",-1),("group3","group3",0),("mixed","group3",2)]:
        fax = Image.new("1",(91,47),1)
        for y in range(47):
            for x in range(91):
                if ((x//7+y//9)%3==0 or (x*3+y*11)%37==1): fax.putpixel((x,y),0)
        encoded=io.BytesIO()
        fax.save(encoded,format="TIFF",compression=compression,tiffinfo={292:1} if name=="mixed" else {})
        encoded.seek(0)
        with Image.open(encoded) as tif:
            offset=tif.tag_v2[273][0]
            length=tif.tag_v2[279][0]
        fax_data=encoded.getvalue()[offset:offset+length]
        params=f"/Columns 91 /Rows 47 /K {k} /BlackIs1 true"
        single("fax-"+name,"q 91 0 0 47 2 8 cm /Im Do Q",extra=resources,objects=[
            stream(fax_data,"/Type /XObject /Subtype /Image /Width 91 /Height 47 /ColorSpace /DeviceGray /BitsPerComponent 1 "+
                   f"/Filter /CCITTFaxDecode /DecodeParms << {params} >>")])
    single("invalid-q-depth", "q "*257)
    single("invalid-content-length", "", contents="5 0 R", objects=[b"<< /Length 99999 >>\nstream\nq\nendstream"])
    single("unsupported-shading", "/S sh",extra="/Resources << /Shading << /S << /ShadingType 8 >> >> >>")
    fn = "<< /FunctionType 2 /Domain [0 1] /C0 [0 0 1] /C1 [1 0 0] /N 1 >>"
    fn2 = "<< /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 1 0] /N 2 >>"
    stitching = f"<< /FunctionType 3 /Domain [0 1] /Functions [{fn} {fn2}] /Bounds [.5] /Encode [0 1 0 1] >>"
    for name,kind,coords,function in [("linear",2,"8 32 88 32",fn),("radial",3,"48 32 0 48 32 28",fn),("stitched",2,"8 32 88 32",stitching)]:
        single("gradient-"+name,"/S sh",extra=f"/Resources << /Shading << /S << /ShadingType {kind} /ColorSpace /DeviceRGB /Coords [{coords}] /Extend [true true] /Function {function} >> >> >>")
    single("invalid-state", "Q")
    single("oversized-page", "", extra="/MediaBox [0 0 100000 100000]")
    single("invalid-image", "q 24 0 0 24 16 16 cm /Im Do Q", extra="/Resources << /XObject << /Im 5 0 R >> >>",
           objects=[stream(b"abc", "/Type /XObject /Subtype /Image /Width 2 /Height 2 /BitsPerComponent 8 /ColorSpace /DeviceRGB")])
    write("cyclic-tree", ["<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [2 0 R] /Count 1 >>"])
    font = Path(reportlab.__file__).parent / "fonts" / "Vera.ttf"
    pdfmetrics.registerFont(TTFont("Vera", str(font)))
    for name, compress in [("reportlab-invoice",0), ("reportlab-statement",1)]:
        from reportlab import rl_config
        rl_config.useA85 = bool(compress)
        canvas = Canvas(str(ROOT / (name+".pdf")), pagesize=(240,120), invariant=True, pageCompression=compress)
        canvas.setFillColorRGB(0,0.2,0.4)
        canvas.rect(0,88,240,32,fill=1,stroke=0)
        canvas.setFillColorRGB(1,1,1)
        canvas.setFont("Vera",18)
        canvas.drawString(10,96,"Invoice" if not compress else "Statement")
        canvas.setFillColorRGB(0,0,0)
        canvas.setFont("Vera",12)
        canvas.drawString(10,62,"Order 0173")
        canvas.drawString(10,30,"Total: $1,234.56")
        canvas.save()

    with pymupdf.open() as document:
        page = document.new_page(width=240,height=120)
        page.insert_text((12,30),"Résumé 0173",fontname="Vera",fontfile=str(font),fontsize=18)
        page.insert_text((12,80),"Total: €2,345.60",fontname="Vera",fontfile=str(font),fontsize=14)
        document.save(str(ROOT / "mupdf-unicode.pdf"),deflate=True,no_new_id=True)

    jbig2_fixture()
    jbig2_arithmetic_fixtures()
    embedded_cmap_fixture()
    vertical_font_fixture()
    legacy_truetype_fixture()
    standard_font_reference(ROOT/"standard-symbol.pdf",ROOT/"reportlab-embedded-cff.pdf")
    for source in ('nested-pages','reportlab-invoice','rgb-image'):
        with pikepdf.Pdf.open(ROOT / (source+'.pdf')) as pdf:
            pdf.save(ROOT / (source+'-objstm.pdf'), object_stream_mode=pikepdf.ObjectStreamMode.generate, deterministic_id=True)


def standard_font_reference(pdf, destination):
    # Pin Poppler's fallback face across operating systems. The PDF under test still
    # has no embedded font. Widths come independently from the standard AFM metrics.
    from reportlab.pdfbase import _fontdata
    import pikepdf as q
    with q.open(pdf) as doc:
        font = doc.Root.AcroForm.DR.Font.Helv if pdf.stem.startswith("widget-text") else doc.pages[0].Resources.Font.F
        if pdf.stem=="widget-text-button-check": font=doc.Root.AcroForm.DR.Font.ZaDb
        if pdf.stem in ("widget-text-rich-stream","widget-text-rich-string"):
            field=doc.Root.AcroForm.Fields[0]
            field.V="ACME"
            field.Ff=0
            del field["/RV"]
        if pdf.stem.startswith("widget-text-style-"):
            page=doc.pages[0]
            del page["/Annots"]
            page.Resources=q.Dictionary(Font=q.Dictionary(F=font))
            border="1 g 6 16 84 32 re f 0 G 1 w 6.5 16.5 83 31 re S "
            if pdf.stem.endswith("decorated"):
                font.BaseFont=q.Name("/Courier-Bold")
                content="0 g BT /F 16 Tf 68.8 26 Td (AB) Tj ET 68.8 23.92 19.2 .96 re f"
            else:
                content="0 0 1 rg BT /F 16 Tf 8 26 Td (A) Tj ET 1 0 0 rg BT /F 12 Tf 18.672 26 Td (B) Tj ET 0 0 1 rg BT /F 16 Tf 26.676 26 Td (C) Tj ET"
            page.Contents=doc.make_stream((border+content).encode())
        if pdf.stem.startswith("preview-substitute-"):
            font.BaseFont=q.Name("/Times-Italic" if pdf.stem.endswith("serif") else "/Courier-Bold")
        name = str(font.BaseFont)[1:]
        if name in ("Symbol", "ZapfDingbats"):
            from symbol_fonts import original
            embedded = doc.make_stream(original(name))
            embedded.Subtype = q.Name.Type1C
            font.FontDescriptor = doc.make_indirect(q.Dictionary(Type=q.Name.FontDescriptor, FontName=font.BaseFont,
                Flags=4, FontBBox=[-300,-400,1300,1200],ItalicAngle=0,Ascent=1000,Descent=-300,CapHeight=700,StemV=80,FontFile3=embedded))
            names = _fontdata.encodings[name+"Encoding"]
            font.Encoding = q.Dictionary(Differences=q.Array([0]+[q.Name("/"+(g or ".notdef")) for g in names]))
            font.FirstChar, font.LastChar = 0, 255
            font.Widths=[_fontdata.widthsByFontGlyph[name].get(g,0) for g in _fontdata.encodings[name+"Encoding"]]
            doc.save(destination)
            return
        family = "Sans" if name.startswith("Helvetica") else "Mono" if name.startswith("Courier") else "Serif"
        style = ("Bold" if "Bold" in name else "") + ("Italic" if "Italic" in name or "Oblique" in name else "")
        font_path = ROOT.parents[2] / "src" / "Soenneker.Pdfs.Rasterizer" / "Fonts" / f"Liberation{family}-{style or 'Regular'}.ttf"
        raw = font_path.read_bytes()
        descriptor = q.Dictionary(Type=q.Name.FontDescriptor, FontName=font.BaseFont, Flags=32, FontBBox=[-600,-400,2100,1200],
                                  ItalicAngle=0, Ascent=1000,Descent=-300, CapHeight=700, StemV=80, FontFile2=doc.make_stream(raw))
        descriptor.FontFile2.Length1=len(raw)
        font.FontDescriptor=doc.make_indirect(descriptor)
        font.Subtype=q.Name.TrueType
        encoding=list(_fontdata.encodings["WinAnsiEncoding"])
        if isinstance(font.Encoding,q.Dictionary):
            for item in font.Encoding.Differences:
                if isinstance(item,int): idx=item
                else:
                    encoding[idx]=str(item)[1:]
                    idx+=1
        widths=_fontdata.widthsByFontGlyph[name]
        font.FirstChar=0
        font.LastChar=255
        font.Widths=[widths.get(g,0) for g in encoding]
        doc.save(destination)


def references(pattern="*.pdf"):
    with tempfile.TemporaryDirectory() as temporary:
        for pdf in sorted(ROOT.glob(pattern)):
            if pdf.stem.startswith(("unsupported-", "invalid-", "oversized-", "cyclic-", "xfa-")):
                continue
            reference_pdf = pdf
            if pdf.stem.startswith("prefixed-index-"):
                reference_pdf=Path(temporary)/pdf.name
                reference_pdf.write_bytes(pdf.read_bytes().split(b"\r\n",1)[1])
            if pdf.stem=="damaged-index-pointer":
                # Restore the original final index pointer for the independent renderer.
                raw=pdf.read_bytes()
                head,tail=raw.rsplit(b"startxref",1)
                address=head.rindex(b"\nxref\n")+1
                reference_pdf=Path(temporary)/pdf.name
                reference_pdf.write_bytes(head+b"startxref\n"+str(address).encode()+b"\n%%EOF\n")
            if pdf.stem=="subpixel-table-rules":
                for dpi in (72,144):
                    scale=dpi//72
                    w,h=96*scale,64*scale
                    pixels=bytearray([255])*(w*h*3)
                    for x,y,dx,dy in [(8,16.0625,64,.125),(12.8125,24,.125,24)]:
                        for row in range(h):
                            for col in range(w):
                                area=max(0,min(col+1,(x+dx)*scale)-max(col,x*scale))*max(0,min(h-row,(y+dy)*scale)-max(h-row-1,y*scale))
                                if area: pixels[(row*w+col)*3:(row*w+col)*3+3]=bytes([255-round(255*area)])*3
                    (ROOT/f"{pdf.stem}-{dpi}-1.ppm.gz").write_bytes(gzip.compress(f"P6\n{w} {h}\n255\n".encode()+pixels,mtime=0))
                continue
            if pdf.stem.startswith("interpolation-"):
                # PDF leaves the interpolation kernel to the renderer. Use the
                # known four texels to independently integrate the bilinear color
                # or stencil coverage at every device pixel center.
                for dpi in (72,144):
                    scale=dpi//72
                    n=40*scale
                    data=bytearray([255])*(n*n*3)
                    for y in range(4*scale,36*scale):
                        fy=max(0,min(1,(y+.5-4*scale)/(16*scale)-.5))
                        for x in range(4*scale,36*scale):
                            fx=max(0,min(1,(x+.5-4*scale)/(16*scale)-.5))
                            w=[(1-fx)*(1-fy),fx*(1-fy),(1-fx)*fy,fx*fy]
                            samples=[w[0]+w[3],fx,fy]
                            if pdf.stem.endswith("stencil"):
                                coverage=int(255*(w[0]+w[3])+.5)
                                pixel=bytes([255,255-coverage,255-coverage])
                            else: pixel=bytes(int(255*v+.5) for v in samples)
                            pos=3*(y*n+x)
                            data[pos:pos+3]=pixel
                    (ROOT/f"{pdf.stem}-{dpi}-1.ppm.gz").write_bytes(gzip.compress(f"P6\n{n} {n}\n255\n".encode()+data,mtime=0))
                continue
            if pdf.stem in ("jpx-colr-sycc","jpx-colr-icc"):
                # Poppler ignores the JP2 colour box. Independently convert
                # the input samples using Pillow / LittleCMS before placement.
                from PIL import ImageCms
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    image=doc.pages[0].Resources.XObject.Im
                    raw=image.read_raw_bytes()
                    pos=raw.index(b"colr")
                    sycc=pdf.stem.endswith("sycc")
                    samples=Image.new("YCbCr" if sycc else "RGB",(8,8))
                    samples.putdata([((x*17+y*7)%256,48+15*x,48+17*y) for y in range(8) for x in range(8)])
                    if sycc: rgb=samples.convert("RGB")
                    else:
                        size=int.from_bytes(raw[pos-4:pos],"big")
                        profile=ImageCms.ImageCmsProfile(io.BytesIO(raw[pos+7:pos-4+size]))
                        rgb=ImageCms.profileToProfile(samples,profile,ImageCms.createProfile("sRGB"))
                    image.write(rgb.tobytes())
                    image.ColorSpace=pikepdf.Name.DeviceRGB
                    image.BitsPerComponent=8
                    doc.save(reference_pdf)
            if pdf.stem=="annotation-free-text-callout":
                # Explicit paths for the leader and inset text rectangle avoid
                # viewer-specific choices when synthesizing the callout.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    page=doc.pages[0]
                    del page["/Annots"]
                    page.Contents=doc.make_stream(b"0 G 2 w 8 8 m 20 8 l 36 28 l S 1 1 0 rg 36 24 48 28 re f 37 25 46 26 re S")
                    doc.save(reference_pdf)
            if pdf.stem.startswith("supplied-font-"):
                reference_pdf=ROOT/(pdf.stem.replace("supplied-font-","opentype-quadratic-")+".pdf")
            if pdf.stem.startswith("widget-cid-"):
                # The field value is A, B and a surrogate-pair character. Draw
                # their known two-byte PDF codes with the original embedded font.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    page=doc.pages[0]
                    del page["/Annots"]
                    page.Resources=doc.Root.AcroForm.DR
                    codes={"widget-cid-font-identity":"00030003","widget-cid-font-mapped":"00040004"}.get(pdf.stem,"010001010102")
                    page.Contents=doc.make_stream(f"BT /F 16 Tf 8 26 Td <{codes}> Tj ET".encode())
                    doc.save(reference_pdf)
            if pdf.stem.startswith("layer-context-"):
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    config=doc.Root.OCProperties.D
                    index=1 if pdf.stem.endswith(("zoom","language")) else 0
                    config.ON=pikepdf.Array([doc.Root.OCProperties.OCGs[index]])
                    del config["/AS"]
                    doc.save(reference_pdf)
            if pdf.stem=="layer-usage":
                # pdftoppm uses the base state without applying /AS View events.
                # Make the independently known effective View state explicit.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    config=doc.Root.OCProperties.D
                    config.ON=doc.Root.OCProperties.OCGs
                    del config["/AS"]
                    doc.save(reference_pdf)
            if pdf.stem=="annotation-inset-square":
                # ISO 32000-1 Table 178 defines RD in left, top, right,
                # bottom order. Poppler's generated appearance ignores RD.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    annot=doc.pages[0].Annots[0]
                    annot.Rect=[12,18,72,42]
                    del annot["/RD"]
                    doc.save(reference_pdf)
            if pdf.stem.startswith("type1-textclip-"):
                # Convert the three known charstrings to page paths, so the
                # reference does not depend on a renderer's font hinting.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    mode=int(pdf.stem[-1])
                    paths=" ".join(f"{x+1.2} 16 m {x+9} 37 l {x+16.8} 16 l h" for x in [8,27.5,47])
                    paint={4:"f",5:"S",6:"B",7:"n"}[mode]
                    ops=f"q 11 4 81 52 re W n 1 0 0 rg 0 0 1 RG 2 w {paths} {paint} {paths} W n 0 1 0 rg 0 26 96 38 re f Q 0 0 0 rg 87 2 3 3 re f"
                    doc.pages[0].Contents=doc.make_stream(ops.encode())
                    doc.save(reference_pdf)
            if pdf.stem.startswith("widget-icon-"):
                # Paint the specified normal icon directly at the analytically
                # derived device position. The icon's BBox starts at (2,4).
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    page=doc.pages[0]
                    page.Resources=pikepdf.Dictionary(XObject=pikepdf.Dictionary(Icon=page.Annots[0].MK.I))
                    del page["/Annots"]
                    placement={"stretch":"7 0 0 4 -8 0","aligned":"3.75 0 0 3.75 36.5 2",
                               "original":"1 0 0 1 5 35"}[pdf.stem.split("-")[-1]]
                    page.Contents=doc.make_stream(("1 g 6 16 84 32 re f 0 G 1 w 6.5 16.5 83 31 re S q "+placement+" cm /Icon Do Q").encode())
                    doc.save(reference_pdf)
            if pdf.stem=="jpx-map-palette-wide":
                reference_pdf=ROOT/"jpx-map-palette.pdf"
            if pdf.stem in ("jpx-map-alpha","jpx-map-premultiplied"):
                # Poppler ignores embedded JPX opacity here. Flatten the known
                # source samples onto white, then let Poppler render the PDF.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    image=doc.pages[0].Resources.XObject.Im
                    data=bytearray()
                    colors=[(216,48,12),(32,172,80),(64,96,220),(160,72,176)]
                    for y in range(24):
                        alpha=[0,64,128,255][y//6]
                        for x in range(32):
                            for v in colors[(x//8+y//6)%4]:
                                data.append(255-alpha+(v*alpha+127)//255)
                    image.write(bytes(data))
                    image.BitsPerComponent=8
                    del image["/SMaskInData"]
                    doc.save(reference_pdf)
            if pdf.stem.startswith("jbig2-refine-typical"):
                # Use MuPDF's standalone JBIG2 decoder for typical refinement.
                # Poppler produces a different bitmap for these two segments.
                reference_pdf = Path(temporary)/pdf.name
                with pymupdf.open(pdf) as src, pikepdf.open(pdf) as doc:
                    image = doc.pages[0].Resources.XObject.Im
                    pix = pymupdf.Pixmap(src,image.objgen[0])
                    assert (pix.width,pix.height,pix.n)==(32,22,1)
                    image.write(pix.samples)
                    image.BitsPerComponent=8
                    doc.save(reference_pdf)
            if pdf.stem=="type1-procedure":
                # Its procedure computes the same x displacement as the literal
                # 40 in type1-binary. FreeType does not execute OtherSubrs.
                reference_pdf=ROOT/"type1-binary.pdf"
            if pdf.stem=="type1-stroke":
                # Poppler fills PaintType 2 glyphs. Render the equivalent stroked
                # charstring centerlines with the font matrix and advances applied.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    draws=" ".join(f"q .03 0 0 .03 {8+19.5*i} 16 cm 72 w 40 0 m 300 700 l 560 0 l h S Q" for i in range(3))
                    doc.pages[0].Contents=doc.make_stream(draws.encode())
                    doc.save(reference_pdf)
            if pdf.stem=="jpx-subsampled":
                # Poppler rejects unequal component dimensions; the fixture's
                # original independent sample grids define its reference image.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    image=doc.pages[0].Resources.XObject.Im
                    image.write(bytes(((x//step)*17+(y//step)*29+c*53)%256
                        for y in range(24) for x in range(32) for c,step in enumerate([1,2,2])))
                    image.BitsPerComponent=8
                    doc.save(reference_pdf)
            if pdf.stem=="jpx-mixed-precision":
                # Poppler left-shifts lower-precision channels. Use the known
                # sample codes scaled over the full PDF DeviceRGB interval.
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    image=doc.pages[0].Resources.XObject.Im
                    samples=bytearray()
                    for y in range(24):
                        for x in range(32):
                            samples.extend([17*((x+y)%16),round(255*((x+2*y)%64)/63),(x*11+y*5)%256])
                    image.write(bytes(samples))
                    image.BitsPerComponent=8
                    doc.save(reference_pdf)
            if pdf.stem.startswith("jpx-packed-"):
                # OpenJPEG expands sub-byte samples by left shift. Compare its
                # recovered codes, then render the same codes with DeviceGray scaling.
                precision=int(pdf.stem[-1])
                codes=[(3*x+5*y+x*y)&((1<<precision)-1) for y in range(17) for x in range(29)]
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    image=doc.pages[0].Resources.XObject.Im
                    decoded=Image.open(io.BytesIO(image.read_raw_bytes()))
                    recovered=[v>>(8-precision) for v in decoded.convert("L").getdata()]
                    assert recovered==codes
                    image.write(bytes(round(255*v/((1<<precision)-1)) for v in codes))
                    image.BitsPerComponent=8
                    image.ColorSpace=pikepdf.Name.DeviceGray
                    doc.save(reference_pdf)
            if pdf.stem in ("jpx-gray16","jpx-cmyk"):
                # Render a lossless RGB twin from the original analytic samples. This pins
                # 16-to-8-bit rounding and the unprofiled CMYK preview convention.
                reference_pdf = Path(temporary)/pdf.name
                rgb=Image.new("RGB",(35,27))
                for y in range(27):
                    for x in range(35):
                        if pdf.stem=="jpx-gray16":
                            v=round(((x*3419+y*7753)&65535)/257)
                            rgb.putpixel((x,y),(v,v,v))
                        else:
                            ink=(x*7%256,y*9%256,x*y%256,(x+y)*4%256)
                            rgb.putpixel((x,y),tuple(round((255-v)*(255-ink[3])/255) for v in ink[:3]))
                with pikepdf.open(pdf) as doc:
                    image=doc.pages[0].Resources.XObject.Im
                    image.write(rgb.tobytes())
                    image.BitsPerComponent=8
                    image.ColorSpace=pikepdf.Name.DeviceRGB
                    doc.save(reference_pdf)
            if pdf.stem == "gradient-pattern-state":
                # Render the equivalent explicit clip and shading. Poppler skips the
                # pattern dictionary's ExtGState when drawing the original pattern.
                reference_pdf = Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    page = doc.pages[0]
                    pattern = page.Resources.Pattern.P
                    page.Resources.Shading = pikepdf.Dictionary(S=pattern.Shading)
                    page.Resources.ExtGState = pikepdf.Dictionary(G=pattern.ExtGState)
                    page.Contents = doc.make_stream(b"0 1 0 rg 0 0 96 64 re f q 8 8 72 40 re W n /G gs /S sh Q 0 0 1 rg 4 4 12 16 re f")
                    doc.save(reference_pdf)
            if pdf.stem == "inherited-cmap":
                # Poppler resolves stream usecmap names from its font installation.
                # Express the known parent mapping and the one child override explicitly.
                reference_pdf = Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    font = doc.pages[0].Resources.Font.Vera
                    font.Encoding = font.Encoding.UseCMap
                    font.Encoding.write(font.Encoding.read_bytes().replace(
                        b"1 begincidrange <00> <7F> 0", b"3 begincidrange <00> <34> 0 <35> <35> 54 <36> <7F> 54"))
                    doc.save(reference_pdf)
            if pdf.stem.startswith("icc-lookup-"):
                rgb=device_lut_fixture("L" if pdf.stem.endswith("-l") else "RGB", pdf.stem.endswith("-direct"))
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    image=doc.pages[0].Resources.XObject.Im
                    image.write(rgb)
                    image.ColorSpace=pikepdf.Name.DeviceRGB
                    doc.save(reference_pdf)
            if pdf.stem=="icc-cmyk-lut" or pdf.stem.startswith("icc-cmyk-mab-"):
                rgb=cmyk_profile_fixture(int(pdf.stem[-1]) if "mab-" in pdf.stem else 0)
                reference_pdf=Path(temporary)/pdf.name
                with pikepdf.open(pdf) as doc:
                    image=doc.pages[0].Resources.XObject.Im
                    image.write(rgb)
                    image.ColorSpace=pikepdf.Name.DeviceRGB
                    doc.save(reference_pdf)
            if pdf.stem.startswith("device-cmyk-"):
                # Device previews use the same unprofiled convention as Pillow. Pin that
                # conversion for the oracle instead of relying on Poppler's local print profile.
                reference_pdf = Path(temporary)/(pdf.stem+".pdf")
                with pikepdf.open(pdf) as doc:
                    obj = doc.pages[0].Resources.XObject.Im
                    if pdf.stem.endswith("-jpeg"):
                        ink = Image.open(io.BytesIO(obj.read_raw_bytes()))
                        del obj.Decode
                    else:
                        ink = Image.frombytes("CMYK",(int(obj.Width),int(obj.Height)),obj.read_bytes())
                    obj.write(ink.convert("RGB").tobytes())
                    obj.ColorSpace = pikepdf.Name.DeviceRGB
                    doc.save(reference_pdf)
            if pdf.stem == "packed-predictor-2-16":
                # Poppler 26.11 decodes 16-bit TIFF horizontally predicted data incorrectly.
                # Verify equivalence with MuPDF before using the unfiltered twin for Poppler.
                reference_pdf = ROOT / "packed-gray-16.pdf"
                with pymupdf.open(pdf) as filtered, pymupdf.open(reference_pdf) as plain:
                    assert filtered[0].get_pixmap().samples == plain[0].get_pixmap().samples
            if pdf.stem.startswith(("preview-substitute-", "standard-", "widget-text")):
                reference_pdf = Path(temporary) / (pdf.stem+".pdf")
                standard_font_reference(pdf,reference_pdf)
            for dpi in (72,144):
                prefix = Path(temporary) / f"{pdf.stem}-{dpi}"
                if pdf.stem.startswith("blend-knockout-") or pdf.stem in ("blend-softmask-transfer","blend-gray-group","gradient-axial-cmyk","mesh-cmyk-bbox"):
                    import os
                    raster=prefix.with_suffix(".ppm")
                    subprocess.run([os.environ.get("GHOSTSCRIPT","gs"),"-q","-dBATCH","-dNOPAUSE",*(["-dUseFastColor"] if pdf.stem in ("blend-gray-group","gradient-axial-cmyk","mesh-cmyk-bbox") else []),"-sDEVICE=ppmraw",f"-r{dpi}",f"-sOutputFile={raster}",str(pdf)],check=True)
                    with Image.open(io.BytesIO(raster.read_bytes())) as image:
                        if pdf.stem=="blend-knockout-nested":
                            # ISO 32000-1, intrinsic shape: group shape is the union of its
                            # objects' shapes. Ghostscript omits this one zero-opacity
                            # rectangle inside the non-knockout child group.
                            unit=dpi//72
                            image.paste((51,102,153),tuple(v*unit for v in (36,11,46,19)))
                        width,height=image.size
                        pixels=image.tobytes()
                    (ROOT/(prefix.name+"-1.ppm.gz")).write_bytes(gzip.compress(f"P6\n{width} {height}\n255\n".encode()+pixels,mtime=0))
                    continue
                if pdf.stem=="gradient-cubic":
                    # Sample Ghostscript's cubic function directly via a Separation tint at
                    # each pixel center. This bypasses adaptive shading tessellation.
                    import os
                    scale=dpi//72
                    width,height=96*scale,64*scale
                    with pikepdf.open(pdf) as doc:
                        page=doc.pages[0]
                        fn=page.Resources.Shading.S.Function
                        page.Resources.ColorSpace=pikepdf.Dictionary(C=pikepdf.Array([pikepdf.Name.Separation,pikepdf.Name.Test,pikepdf.Name.DeviceGray,fn]))
                        bars=" ".join(f"{(x+.5)/width:.9f} scn {x/scale} 0 {1/scale} 64 re f" for x in range(width))
                        page.Contents=doc.make_stream(("/C cs "+bars).encode())
                        twin=Path(temporary)/"bars.pdf"
                        doc.save(twin)
                    raster=prefix.with_suffix(".pgm")
                    subprocess.run([os.environ.get("GHOSTSCRIPT","gs"),"-q","-dBATCH","-dNOPAUSE","-sDEVICE=pgmraw",f"-r{dpi}",f"-sOutputFile={raster}",str(twin)],check=True)
                    with Image.open(io.BytesIO(raster.read_bytes())) as image: pixels=image.convert("RGB").tobytes()
                    (ROOT/(prefix.name+"-1.ppm.gz")).write_bytes(gzip.compress(f"P6\n{width} {height}\n255\n".encode()+pixels,mtime=0))
                    continue
                scale = 9 if pdf.stem == "chrome-photo-record" else 4
                subprocess.run(["pdftoppm", "-r", str(dpi*scale), "-cropbox", "-aa", "no", "-aaVector", "no",
                                str(reference_pdf), str(prefix)], check=True)
                for ppm in sorted(prefix.parent.glob(prefix.name+"-*.ppm")):
                    if pdf.stem=="preview-page-recovery" and ppm.name.endswith("-1.ppm"): continue
                    # Sample pixel centers to compare the same unantialiased coverage convention.
                    with Image.open(ppm) as large:
                        width, height = (large.width+scale-1)//scale, (large.height+scale-1)//scale
                        # Map by the requested DPI. Stretching the rounded page dimensions can
                        # shift a fractional-position photograph by an entire source pixel.
                        pixels = large.transform((width,height), Image.Transform.AFFINE,
                            (scale,0,0,0,scale,0),Image.Resampling.NEAREST,fillcolor="white").tobytes()
                    header = f"P6\n{width} {height}\n255\n".encode("ascii")
                    (ROOT / (ppm.name+".gz")).write_bytes(gzip.compress(header+pixels, mtime=0))


if __name__ == "__main__":
    fixtures()
    references()
