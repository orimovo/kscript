"""Diagnostic for ELF64 relocatable objects emitted by the Native AOT compiler."""
import collections
from pathlib import Path
import struct
import sys

path=Path(sys.argv[1])
data=bytearray(path.read_bytes())
def read(fmt, pos): return struct.unpack_from('<'+fmt,data,pos)
def write(fmt,pos,*values): struct.pack_into('<'+fmt,data,pos,*values)
def append(b,align=8):
    data.extend(b'\0'*(-len(data)%align))
    start=len(data)
    data.extend(b)
    return start
assert data[:6]==b'\x7fELF\x02\x01' and read('H',16)==(1,)
absolute,relative={62:(1,2),183:(257,261)}[read('H',18)[0]]
shoff=read('Q',40)[0]
stride,count,strings_index=read('HHH',58)
sections=[list(read('IIQQQQIIQQ',shoff+i*stride)) for i in range(count)]
def content(s): return data[s[4]:s[4]+s[5]]
names=content(sections[strings_index])
def name(s): return names[s[0]:names.index(0,s[0])].decode()
ids={name(s):i for i,s in enumerate(sections)}
rel=sections[ids['.rela.data']]
assert rel[7]==ids['.data']
symbols=sections[rel[6]]
syms=[read('IBBHQQ',x) for x in range(symbols[4],symbols[4]+symbols[5],symbols[9])]
base_sym=next(i for i,s in enumerate(syms) if s[3]==rel[7] and s[4]==0)
kept=bytearray(); moved=[]
for pos in range(rel[4],rel[4]+rel[5],rel[9]):
    slot,info,addend=read('QQq',pos)
    if info&0xffffffff != absolute:
        kept.extend(data[pos:pos+24])
        continue
    assert slot%8==0 and slot+8<=sections[rel[7]][5]
    n=info>>32
    assert syms[n][1]&15 not in [6,10]
    moved.append((slot,n,addend))
moved.sort()
assert len(moved)>100000 and len(set(s for s,_,_ in moved))==len(moved)
newrel=bytearray()
for i,(slot,symbol,addend) in enumerate(moved):
    newrel.extend(struct.pack('<QQq',i*8, base_sym<<32|relative,slot))
    newrel.extend(struct.pack('<QQq',i*8+4,symbol<<32|relative,addend))
rel[4]=append(kept);rel[5]=len(kept)
spec=[('ks_fixups',1,2,append(bytes(8*len(moved))),8*len(moved),0,0,8,0),
      ('.relaks_fixups',4,0x40,append(newrel),len(newrel),rel[6],count,8,24)]
for nm,tp,flags,off,size,link,info,align,entsize in spec:
    nmoff=len(names); names.extend(nm.encode()+b'\0')
    sections.append([nmoff,tp,flags,0,off,size,link,info,align,entsize])
sections[strings_index][4]=append(names);sections[strings_index][5]=len(names)
new_off=append(b''.join(struct.pack('<IIQQQQIIQQ',*s) for s in sections))
write('Q',40,new_off);write('H',60,len(sections))
path.write_bytes(data)
print(f'Moved {len(moved)} pointers into {8*len(moved)} bytes of static PC-relative entries.',flush=True)
