"""Compile numeric character mappings from adobe-type-tools/cmap-resources at
f5cf3bca7fdfeaceb77aa82847e974f2306c20b4. Pass its checkout as the argument.
"""
from pathlib import Path
import re
import struct
import sys
import zipfile

def key(text):
    return (1 << (4 * len(text))) | int(text,16)

def mapping(path):
    source=path.read_text(encoding="latin1")
    source=re.sub(r"%[^\n]*","",source)
    parent=re.search(r"/([^\s]+)\s+usecmap",source)
    base=parent[1].encode("ascii") if parent else b""
    mode=int(re.search(r"/WMode\s+([01])",source)[1])
    groups=[[],[],[]]
    for count,kind,block in re.findall(r"(\d+)\s+begin(codespacerange|cidchar|cidrange|notdefrange|notdefchar)(.*?)end\2",source,re.S):
        fields=re.findall(r"<([0-9a-fA-F]+)>|([0-9]+)",block)
        fields=[a or b for a,b in fields]
        pos=0
        for _ in range(int(count)):
            lo=key(fields[pos]); pos+=1
            hi=lo
            if kind.endswith("range"):
                hi=key(fields[pos]); pos+=1
            if kind=="codespacerange": groups[0].append((lo,hi))
            else:
                cid=int(fields[pos]); pos+=1
                groups[2 if kind.startswith("notdef") else 1].append((lo,hi,cid))
        assert pos==len(fields)
    result=bytearray([mode,len(base)])+base
    for i,rows in enumerate(groups):
        rows.sort()
        assert all(a[1]<b[0] for a,b in zip(rows,rows[1:])),path
        result+=struct.pack("<i",len(rows))
        for row in rows: result+=struct.pack("<QQ" if i==0 else "<QQH",*row)
    return result

if __name__=="__main__":
    target=Path(__file__).resolve().parents[3]/"src/Soenneker.Pdfs.Rasterizer/Fonts/AdobeCMaps.zip"
    files=sorted(Path(sys.argv[1]).glob("Adobe-*/CMap/*"),key=lambda p:p.name)
    assert len(files)==189
    with zipfile.ZipFile(target,"w") as archive:
        for file in files:
            info=zipfile.ZipInfo(file.name)
            archive.writestr(info,mapping(file),compress_type=zipfile.ZIP_DEFLATED,compresslevel=9)
