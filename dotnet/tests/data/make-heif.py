"""Writes HEIF files with structures that the original reads but never writes itself. Needs ffmpeg with libx265 and numpy."""
import os
import struct
import subprocess

import numpy as np

FOLDER = os.path.join(os.path.dirname(os.path.abspath(__file__)), "heif")
CHROMA = {0: "gray", 1: "yuv420p", 2: "yuv422p", 3: "yuv444p"}


def planes(w, h, chroma, depth, seed=0):
    """Waves, edges and a little noise."""
    y, x = np.mgrid[0:h, 0:w]
    r = np.random.default_rng(seed)
    out = []
    for c in range(1 if chroma == 0 else 3):
        v = 0.5 + 0.35 * np.sin((x + 3 * seed) / (9 + 4 * c)) * np.cos(y / (7 + 5 * c)) + 0.15 * ((x // 11 + y // 13 + c + seed) % 2)
        v += r.normal(0, 0.02, v.shape)
        if c and chroma in (1, 2):
            v = v[:, ::2]
        if c and chroma == 1:
            v = v[::2]
        out.append(np.clip(v * ((1 << depth) - 1), 0, (1 << depth) - 1).astype(np.int64))
    return out


def hevc(p, chroma, depth, params, preset="medium"):
    h, w = p[0].shape
    fmt = CHROMA[chroma] + ("" if depth == 8 else f"{depth}le")
    data = b"".join(a.astype("<u2" if depth > 8 else "u1").tobytes() for a in p)
    command = ["ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", fmt, "-s", f"{w}x{h}", "-i", "-",
               "-c:v", "libx265", "-preset", preset, "-x265-params", "log-level=error:info=0:" + params, "-frames:v", "1", "-f", "hevc", "-"]
    for _ in range(4):
        # The encoder sometimes hangs.
        try:
            return subprocess.run(command, input=data, stdout=subprocess.PIPE, check=True, timeout=10).stdout
        except subprocess.TimeoutExpired:
            pass
    raise RuntimeError("encoder hangs with " + params)


def units(stream):
    out, i = [], stream.find(b"\0\0\1")
    while i >= 0:
        j = stream.find(b"\0\0\1", i + 3)
        out.append(stream[i + 3:j].rstrip(b"\0") if j >= 0 else stream[i + 3:])
        i = j
    return out


def kind(unit):
    return unit[0] >> 1 & 63


def box(tag, *content):
    b = b"".join(content)
    return struct.pack(">I", 8 + len(b)) + tag + b


def full(tag, version, flags, *content):
    return box(tag, struct.pack(">I", version << 24 | flags), *content)


def config(ns, chroma, depth, sets=True):
    sps = next(n for n in ns if kind(n) == 33).replace(b"\0\0\3", b"\0\0")
    b = b"\1" + sps[3:15] + b"\xf0\0\xfc" + bytes([0xfc | chroma, 0xf8 | depth - 8, 0xf8 | depth - 8]) + b"\0\0\x0f"
    if not sets:
        return box(b"hvcC", b + b"\0")
    b += b"\3"
    for t in (32, 33, 34):
        group = [n for n in ns if kind(n) == t]
        b += bytes([0x80 | t]) + struct.pack(">H", len(group)) + b"".join(struct.pack(">H", len(n)) + n for n in group)
    return box(b"hvcC", b)


def ispe(w, h): return full(b"ispe", 0, 0, struct.pack(">II", w, h))
def nclx(p, t, m, f): return box(b"colr", b"nclx", struct.pack(">HHHB", p, t, m, f << 7))
def irot(a): return box(b"irot", bytes([a]))
def imir(a): return box(b"imir", bytes([a]))
def auxc(urn=b"urn:mpeg:hevc:2015:auxid:1"): return full(b"auxC", 0, 0, urn + b"\0")


def clap(*fractions):
    return box(b"clap", *[struct.pack(">ii", *(f if isinstance(f, tuple) else (f, 1))) for f in fractions])


class Item:
    def __init__(self, tag, data, props=(), hidden=False, method=0, extents=None, content=None):
        """method 0: in mdat, 1: in idat, 2: (offset, length) of another item."""
        self.tag, self.data, self.props, self.hidden, self.method, self.extents, self.content = tag, data, props, hidden, method, extents, content


def coded(w, h, chroma=1, depth=8, params="crf=20", props=(), seed=0, inband=False, preset="medium", **k):
    ns = units(hevc(planes(w, h, chroma, depth, seed), chroma, depth, params, preset))
    data = b"".join(struct.pack(">I", len(n)) + n for n in ns if kind(n) < 32 or inband and kind(n) < 35)
    return Item(b"hvc1", data, (config(ns, chroma, depth, not inband), ispe(w, h), *props), **k)


def save(name, items, refs=(), primary=1, iloc_version=1, wide=False):
    """refs: (type, from, [to]); items are numbered from 1."""
    ftyp = box(b"ftyp", b"heic\0\0\0\0mif1heicmiaf")
    props, assoc = [], b""
    for i, item in enumerate(items):
        assoc += struct.pack(">HB", i + 1, len(item.props))
        for p in item.props:
            if p not in props:
                props.append(p)
            assoc += bytes([(0x80 if p[4:8] in (b"hvcC", b"clap", b"irot", b"imir") else 0) | props.index(p) + 1])
    iprp = box(b"iprp", box(b"ipco", *props), full(b"ipma", 0, 0, struct.pack(">I", len(items)), assoc))
    infe = [full(b"infe", 2, 1 if t.hidden else 0, struct.pack(">HH", i + 1, 0) + t.tag + b"\0" + (t.content + b"\0" if t.content else b"")) for i, t in enumerate(items)]
    iinf = full(b"iinf", 0, 0, struct.pack(">H", len(items)), *infe)
    iref = full(b"iref", 0, 0, *[box(t, struct.pack(">HH", f, len(to)), *[struct.pack(">H", x) for x in to]) for t, f, to in refs]) if refs else b""
    idat = b"".join(t.data for t in items if t.method == 1)
    mdat = b"".join(t.data for t in items if t.method == 0)

    def meta(base):
        used, entries = [0, 0], b""
        for i, t in enumerate(items):
            number = struct.pack(">I" if iloc_version == 2 else ">H", i + 1)
            entries += number + (struct.pack(">H", t.method) if iloc_version else b"") + b"\0\0"
            if t.method == 2:
                parts = [t.data]
            else:
                parts = []
                for n in t.extents or [len(t.data)]:
                    parts.append(((base if t.method == 0 else 0) + used[t.method], n))
                    used[t.method] += n
            entries += struct.pack(">H", len(parts))
            for offset, length in parts:
                if iloc_version:
                    entries += struct.pack(">I", 1)
                entries += struct.pack(">QI" if wide else ">II", offset, length)
        iloc = full(b"iloc", iloc_version, 0, b"\x84" if wide else b"\x44", b"\4" if iloc_version else b"\0",
                    struct.pack(">I" if iloc_version == 2 else ">H", len(items)), entries)
        return full(b"meta", 0, 0, full(b"hdlr", 0, 0, b"\0\0\0\0pict" + b"\0" * 13), full(b"pitm", 0, 0, struct.pack(">H", primary)),
                    iloc, iinf, iprp, iref, box(b"idat", idat) if idat else b"")

    size = len(meta(0))
    data = ftyp + meta(len(ftyp) + size + 8) + box(b"mdat", mdat)
    with open(os.path.join(FOLDER, name + ".heic"), "wb") as f:
        f.write(data)


def grid(rows, columns, w, h, wide=False):
    return bytes([0, wide, rows - 1, columns - 1]) + struct.pack(">II" if wide else ">HH", w, h)


def overlay(w, h, offsets, color=(0x2000, 0x8000, 0xc000, 0xffff)):
    return b"\0\0" + struct.pack(">HHHH", *color) + struct.pack(">HH", w, h) + b"".join(struct.pack(">hh", *o) for o in offsets)


os.makedirs(FOLDER, exist_ok=True)

# Codec features that the encoder uses only when told to.
save("slices", [coded(200, 152, params="crf=24:slices=3:ctu=16")])
save("wavefront", [coded(264, 136, params="crf=24:wpp=1:ctu=32")])
# With 32x32 blocks of 4:4:4 chroma, the original's decoder scales wrongly (it is alone in that: ours agrees with ffmpeg).
save("scaling-lists", [coded(136, 104, 3, 8, "crf=26:scaling-list=default:max-tu-size=16")])
save("scaling-lists-422", [coded(136, 104, 2, 10, "crf=26:scaling-list=default")])
save("transform-skip", [coded(136, 104, 3, 8, "crf=14:tskip=1:tu-intra-depth=3")])
save("quantisation-groups", [coded(200, 152, 1, 8, "crf=26:aq-mode=2:aq-strength=3:qg-size=8:cbqpoffs=5:crqpoffs=-7")])
save("lossless-blocks", [coded(136, 104, 1, 8, "crf=8:cu-lossless=1:tskip=1", preset="slower")])
save("deblocking", [coded(136, 104, 1, 8, "crf=40:deblock=6,-6")])
save("sao-only", [coded(200, 136, 1, 8, "crf=35:no-deblock=1:sao=1")])
save("small-units", [coded(136, 104, 2, 8, "crf=24:ctu=16:max-tu-size=8:signhide=0:strong-intra-smoothing=0")])
save("in-band-sets", [coded(72, 56, inband=True)])
save("yuv422-12bit", [coded(136, 104, 2, 12, "crf=18")])
save("yuv444-10bit", [coded(136, 104, 3, 10, "crf=18")])
save("monochrome-10bit", [coded(136, 104, 0, 10, "crf=18")])

# Colour descriptions.
for name, chroma, depth, color in [("identity", 3, 8, (1, 13, 0, 1)), ("identity-limited", 3, 8, (1, 13, 0, 0)), ("ycgco", 3, 8, (1, 13, 8, 1)),
                                   ("bt709", 1, 8, (1, 1, 1, 0)), ("bt2020", 2, 10, (9, 16, 9, 0)), ("from-primaries", 3, 8, (12, 13, 12, 1)), ("unknown", 1, 8, (2, 2, 2, 1)),
                                   ("fcc", 1, 12, (4, 4, 4, 0)), ("smpte240", 3, 10, (7, 7, 7, 1))]:
    save("color-" + name, [coded(72, 56, chroma, depth, "crf=16", (nclx(*color),))])
save("color-of-stream", [coded(72, 56, 1, 8, "crf=16:colorprim=bt709:transfer=bt709:colormatrix=bt709:range=limited")])

# Derived images.
tiles = [coded(64, 64, params="crf=26", seed=i, hidden=True) for i in range(6)]
save("grid", [Item(b"grid", grid(2, 3, 170, 109), (ispe(170, 109),), method=1), *tiles], [(b"dimg", 1, [2, 3, 4, 5, 6, 7])])
save("grid-turned", [Item(b"grid", grid(2, 3, 170, 109, True), (ispe(170, 109), clap(150, 101, (-3, 2), 2), irot(1), imir(1))), *tiles], [(b"dimg", 1, [2, 3, 4, 5, 6, 7])])
masks = [coded(64, 64, 0, params="crf=26", seed=9 + i, hidden=True, props=(auxc(),)) for i in range(2)]
save("grid-alpha", [Item(b"grid", grid(1, 2, 128, 64), (ispe(128, 64),), method=1), *tiles[:2], Item(b"grid", grid(1, 2, 128, 64), (ispe(128, 64), auxc()), method=1), *masks],
     [(b"dimg", 1, [2, 3]), (b"dimg", 4, [5, 6]), (b"auxl", 4, [1])])
save("overlay", [Item(b"iovl", overlay(150, 120, [(-10, 5), (70, 60), (40, -20)]), (ispe(150, 120),), method=1), *tiles[:3], *masks[:1]],
     [(b"dimg", 1, [2, 3, 4]), (b"auxl", 5, [3])])
save("identity", [Item(b"iden", b"", (ispe(64, 64), irot(3))), coded(72, 64, params="crf=22", seed=3, hidden=True, props=(clap(65, 40, 1, (-3, 2)),))], [(b"dimg", 1, [2])])

# Alpha, thumbnails, transformations.
main, half = coded(128, 96, params="crf=22"), coded(64, 48, 0, params="crf=22", seed=5, props=(auxc(),))
save("alpha-small", [main, half], [(b"auxl", 2, [1])])
save("alpha-premultiplied", [main, coded(128, 96, 0, params="crf=22", seed=5, props=(auxc(b"urn:mpeg:mpegB:cicp:systems:auxiliary:alpha"),))], [(b"auxl", 2, [1]), (b"prem", 1, [2])])
save("thumbnail", [coded(64, 48), main, coded(64, 48, 0, params="crf=22", seed=6, props=(auxc(b"urn:mpeg:hevc:2015:auxid:2"),))], [(b"thmb", 1, [2]), (b"auxl", 3, [2])], primary=2)
save("several", [coded(72, 56, seed=1), coded(64, 88, 3, 10, seed=2), coded(80, 40, 0, seed=3)], primary=2)
for i, turns in enumerate([(irot(1), imir(0)), (imir(1), irot(1)), (imir(0), irot(3), imir(1)), (irot(2), clap(51, 33, (5, 2), -3))]):
    save(f"transform-{i + 1}", [coded(72, 56, props=turns)])

# Where the data is.
save("extents", [Item(main.tag, main.data, main.props, extents=[7, 100, len(main.data) - 107])])
save("in-meta", [Item(main.tag, main.data, main.props, method=1)], wide=True)
# The original does not know this one; a unit test reads it.
save("item-offset", [Item(main.tag, (3, len(main.data)), main.props, method=2), Item(b"mime", b"abc" + main.data + b"xyz", content=b"text/plain")], [(b"iloc", 1, [2])])
save("wide-numbers", [main], iloc_version=2, wide=True)
save("old-numbers", [main], iloc_version=0)

# Metadata.
tiff = b"MM\0*\0\0\0\x08\0\2" + struct.pack(">HHIHHHHIHH", 0x112, 3, 1, 6, 0, 0x128, 3, 1, 2, 0) + b"\0\0\0\0"
xmp = b"<?xpacket begin='' id='W5M0MpCehiHzreSzNTczkc9d'?><x:xmpmeta xmlns:x='adobe:ns:meta/'/><?xpacket end='w'?>"
small = coded(72, 56, props=(irot(3),))
save("exif", [small, Item(b"Exif", struct.pack(">I", 6) + b"Exif\0\0" + tiff), Item(b"mime", xmp, content=b"application/rdf+xml")], [(b"cdsc", 2, [1]), (b"cdsc", 3, [1])])
save("exif-bare", [small, Item(b"Exif", b"\0\0\0\0" + tiff)], [(b"cdsc", 2, [1])])
