#!/usr/bin/env python3
"""Makes tiff-tags/jbig-*.tif with jbigkit (libjbig.so.0): JBIG in TIFF, which ImageMagick reads but cannot write."""
import ctypes, os, runpy

tiff = runpy.run_path(os.path.join(os.path.dirname(os.path.abspath(__file__)), "make-tiff-tags.py"))["tiff"]
lib=ctypes.CDLL('libjbig.so.0'); SINK=ctypes.CFUNCTYPE(None,ctypes.POINTER(ctypes.c_ubyte),ctypes.c_size_t,ctypes.c_void_p)
def jb(w,h,f,planes=1,layers=0):
    out=bytearray(); sink=SINK(lambda p,n,_:out.extend(p[:n])); st=ctypes.create_string_buffer(1<<16); rows=b''
    for y in range(h):
        v=0
        for x in range(w): v=v<<1|f(x,y)
        v<<=-w%8; rows+=v.to_bytes((w+7)//8,'big')
    bs=[ctypes.create_string_buffer(rows,len(rows)) for _ in range(planes)]; ps=(ctypes.c_void_p*planes)(*[ctypes.addressof(b) for b in bs])
    lib.jbg_enc_init(st,ctypes.c_ulong(w),ctypes.c_ulong(h),planes,ps,sink,None)
    if layers: lib.jbg_enc_layers(st,layers)
    lib.jbg_enc_out(st); lib.jbg_enc_free(st); return bytes(out)
rev=lambda b: bytes(int(f'{c:08b}'[::-1],2) for c in b)
p=lambda x,y:int((x-15)**2+(y-12)**2<90) ^ int((x*7+y*3)%11==0)
C={259:(3,[34661])}
def t(name,strips,w=31,h=25,msb=True,**k):
    c={**C,266:(3,[1 if msb else 2]),**k.pop('change',{})}
    tiff('jbig-'+name,c,[rev(s) if msb else s for s in strips],width=w,height=h,bits=1,**k)
one=jb(31,25,p)
t('msb',[one]); t('lsb',[one],msb=False); t('white',[one],photometric=0)
S=[jb(31,min(8,25-y),lambda a,b,y=y:p(a,y+b)) for y in range(0,25,8)]
t('strips',S,change={278:(3,[8])})
T=[jb(16,16,lambda a,b:p(a+x,b+y)) for y in (0,16) for x in (0,16)]
t('tiles',T,change={322:(3,[16]),323:(3,[16])})
t('planes',[jb(31,25,p,2)])
t('wide',[jb(40,25,p)]); t('narrow',[jb(20,25,p)]); t('narrow-bits',[jb(28,25,p)]); t('low',[jb(31,20,p)]); t('high',[jb(31,30,p)])
t('layers',[jb(31,25,p,1,2)])
t('cut',[one[:len(one)//2]]); t('cut-head',[one[:10]]); t('bad-head',[b'\5'+one[1:]]); t('more',[one+b'abcdef'])
t('strips-high',[S[0]]*3+[jb(31,8,p)],change={278:(3,[8])})
t('gray2',[one],change={258:(3,[2])}); t('samples',[jb(93,25,p)],change={277:(3,[3]),258:(3,[1,1,1])},photometric=2)
t('bad-strip',[S[0],S[1][:12],S[2],S[3]],change={278:(3,[8])})
