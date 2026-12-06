"""Regenerate the two bundled symbol substitutes from pinned BSD-licensed PDFium font data."""
import io
import re
from pathlib import Path
from urllib.request import urlopen

from fontTools import agl
from fontTools.cffLib import CFFFontSet
from fontTools.fontBuilder import FontBuilder
from fontTools.pens.cu2quPen import Cu2QuPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from reportlab.pdfbase import _fontdata

BASE = "https://raw.githubusercontent.com/chromium/pdfium/a84323421e94f484faca52dd9d027934eba42ab8/"
FONTS = Path(__file__).resolve().parents[3] / "src/Soenneker.Pdfs.Rasterizer/Fonts"


def original(name):
    file = "FoxitSymbol" if name == "Symbol" else "FoxitDingbats"
    with urlopen(BASE+"core/fxge/fontdata/chromefontdata/"+file+".cpp") as response:
        return bytes(int(value,16) for value in re.findall(rb"0x([a-fA-F0-9]+)",response.read()))


def build(name):
    cff = CFFFontSet()
    cff.decompile(io.BytesIO(original(name)), None)
    top = cff[cff.fontNames[0]]
    order = top.charset
    encoding = _fontdata.encodings[name+"Encoding"]
    glyphs, metrics, cmap, rows = {}, {}, {}, []
    for glyph in order:
        char = top.CharStrings[glyph]
        pen = TTGlyphPen(None)
        char.draw(Cu2QuPen(pen, max_err=0.5, reverse_direction=True))
        glyphs[glyph] = pen.glyph()
        metrics[glyph] = (int(char.width), min((pt[0] for pt in getattr(glyphs[glyph],"coordinates",[])), default=0))
    for code,glyph in enumerate(encoding):
        if glyph is None:
            rows.append("- 0000")
            continue
        scalar = agl.toUnicode(glyph, isZapfDingbats=name=="ZapfDingbats")
        value = ord(scalar) if len(scalar)==1 else 0xe000+code
        if glyph in glyphs:
            cmap[value]=glyph
        rows.append(f"{glyph} {value:04X}")
    fb = FontBuilder(1000,isTTF=True)
    fb.setupGlyphOrder(order)
    fb.setupCharacterMap(cmap)
    fb.setupGlyf(glyphs)
    fb.setupHorizontalMetrics(metrics)
    fb.setupHorizontalHeader(ascent=1000,descent=-300)
    fb.setupNameTable({"familyName":"Rasterizer "+name,"styleName":"Regular","psName":"Rasterizer"+name})
    fb.setupOS2(sTypoAscender=1000,sTypoDescender=-300,usWinAscent=1200,usWinDescent=400)
    fb.setupPost()
    fb.font["head"].created = fb.font["head"].modified = 3660681600
    fb.save(FONTS/(name+".ttf"))
    return rows


if __name__ == "__main__":
    rows = zip(build("Symbol"),build("ZapfDingbats"))
    (FONTS/"SymbolEncodings.txt").write_text("".join(" ".join(row)+"\n" for row in rows),encoding="ascii")
    with urlopen(BASE+"LICENSE") as source:
        (FONTS/"LICENSE-SymbolFonts.txt").write_bytes(b"Original font data copyright 2014 Foxit Software Inc.\nAdapted from PDFium FoxitSymbol and FoxitDingbats.\n"+source.read())
