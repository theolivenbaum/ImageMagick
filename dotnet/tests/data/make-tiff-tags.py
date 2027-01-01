#!/usr/bin/env python3
"""Makes tiff-tags/*.tif: small TIFF files with odd, missing and wrong fields, for what libtiff says about them.

Files that come from elsewhere (fuzzing of files that libtiff wrote): fax-length.tif, jpeg-*.tif, webp-*.tif, ycc-*.tif, lerc-ycc.tif."""
import os, struct

HERE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "tiff-tags")
SIZE = {1: 1, 2: 1, 3: 2, 4: 4, 5: 8, 6: 1, 7: 1, 8: 2, 9: 4, 10: 8, 11: 4, 12: 8, 13: 4, 16: 8, 17: 8}
CODE = {1: "B", 3: "H", 4: "I", 6: "b", 8: "h", 9: "i", 11: "f", 12: "d", 13: "I", 16: "Q", 17: "q"}


def value(e, t, v):
    if isinstance(v, bytes): return v
    if t in (5, 10): return b"".join(struct.pack(e + ("II" if t == 5 else "ii"), *x) for x in v)
    return struct.pack(e + CODE.get(t, "I") * len(v), *v)


def directory(out, e, fields, keep=False):
    """Appends a directory and returns its place. A field is tag: (type, values[, count[, raw value]])."""
    items, todo = [], []
    for tag, f in (fields.items() if keep else sorted(fields.items())):
        data = value(e, f[0], f[1])
        count = f[2] if len(f) > 2 else len(data) // SIZE.get(f[0], 4)
        items.append([tag, f[0], count, data, f[3] if len(f) > 3 else None])
    for i in items:
        if i[4] is None and len(i[3]) > 4:
            i[4] = len(out)
            out += i[3] + b"\0" * (len(i[3]) & 1)
    at = len(out)
    out += struct.pack(e + "H", len(items))
    for tag, t, n, data, where in items:
        out += struct.pack(e + "HHI", tag, t, n) + (data.ljust(4, b"\0") if where is None else struct.pack(e + "I", where))
    out += bytes(4)
    return at


def tiff(name, change={}, strips=None, pages=1, e="<", link=None, keep=False, width=5, height=4, samples=1, bits=8, photometric=1, tail=b""):
    """A picture without compression; change replaces fields (None takes one out), strips are its bytes."""
    out = bytearray((b"II" if e == "<" else b"MM") + struct.pack(e + "HI", 42, 0))
    last, seen = 4, []
    for page in range(pages):
        if strips is None: data = [bytes((37 * i + page * 11) & 255 for i in range(height * ((width * samples * bits + 7) // 8)))]
        else: data = strips
        offsets = []
        for d in data:
            offsets.append(len(out))
            out += d + b"\0" * (len(d) & 1)
        fields = change(out, e) if callable(change) else change
        f = {256: (3, [width]), 257: (3, [height]), 258: (3, [bits] * samples), 259: (3, [1]), 262: (3, [photometric]), 273: (4, offsets),
             277: (3, [samples]), 278: (3, [height]), 279: (4, [len(d) for d in data]), 282: (5, [(72, 1)]), 283: (5, [(50, 1)]), 296: (3, [2])}
        tiled = 322 in fields
        if tiled: f[324], f[325] = f.pop(273), f.pop(279); f.pop(278)
        f.update(fields)
        at = directory(out, e, {k: v for k, v in f.items() if v is not None}, keep)
        struct.pack_into(e + "I", out, last, at)
        seen.append(at)
        last = len(out) - 4
    if link is not None: struct.pack_into(e + "I", out, last, link(seen, len(out)))
    with open(os.path.join(HERE, name + ".tif"), "wb") as f: f.write(out + tail)


def custom(out, e):
    """EXIF and GPS data in the same directory, which has wrong fields."""
    at = directory(out, e, {33434: (5, [(1, 3)]), 34855: (4, [100]), 60001: (4, [7]), 36864: (7, b"0230")}, True)
    return {34665: (4, [at]), 34853: (4, [at]), 60000: (4, [3])}


os.makedirs(HERE, exist_ok=True)
# Directories
tiff("loop-first", pages=2, link=lambda d, n: d[0])
tiff("loop-last", pages=2, link=lambda d, n: d[1])
tiff("next-outside", pages=2, link=lambda d, n: 1000000)
tiff("next-at-end", pages=2, link=lambda d, n: n)
tiff("next-in-data", pages=2, link=lambda d, n: 9)
tiff("pages", pages=3)
tiff("unsorted", {700: (1, b"abcd"), 305: (2, b"soft\0")}, keep=True)
tiff("unknown", {60000: (4, [1]), 60001: (2, b"text\0")})
tiff("exif-gps", custom)
# Values
tiff("unknown-type", {60000: (77, [1], 1)})
tiff("unknown-long8", {60000: (16, [1 << 40])})
tiff("count-unit", {296: (3, [2, 2])})
tiff("type-orientation", {274: (5, [(1, 1)])})
tiff("bad-orientation", {274: (3, [9])})
tiff("bits-differ", {258: (3, [8, 8, 4])}, samples=3, photometric=2)
tiff("bits-few", {258: (3, [8, 8])}, samples=3, photometric=2)
tiff("format-seven", {339: (3, [7])})
tiff("outside", {305: (2, b"software text\0", 14, 99999), 282: (5, [(72, 1)], 1, 99999)})
tiff("huge-count", {305: (2, b"soft", 0xFFFFFFF0, 8)})
tiff("text-end", {305: (2, b"software"), 269: (2, b"one\0two\0")})
tiff("only-x-resolution", {283: None})
tiff("only-y-position", {287: (5, [(3, 2)])})
tiff("extra-unexplained", samples=5, photometric=2)
tiff("extra-corel", {338: (3, [999])}, samples=4, photometric=2)
tiff("no-colormap-4", bits=4, photometric=3)
tiff("no-colormap-8", photometric=3)
tiff("no-size", {256: None, 257: None, 60000: (4, [1])})
# Strips and tiles
tiff("strips-bytes", {279: (1, [20])})
tiff("counts-differ", {278: (3, [1]), 273: (4, [8, 13, 18, 23]), 279: (4, [5, 6, 5, 5])})
tiff("many-values", {60000: (4, [1], 2000)})
tiff("no-byte-counts", {279: None})
tiff("no-offsets", {273: None})
tiff("byte-count-zero", {279: (4, [0])})
tiff("byte-count-low", {279: (4, [10])})
tiff("strips-few", {278: (3, [2])})
tiff("strips-many", {273: (4, [8, 9, 10]), 279: (4, [20, 1, 1])})
tiff("strips-too-many", {273: (4, [8], 99999, 30), 279: (4, [20], 1)}, tail=bytes(8))
tiff("strip-outside", {273: (4, [5000]), 279: (4, [20]), 259: (3, [32773])})
tiff("strip-huge", {279: (4, [1 << 24]), 259: (3, [32773])})
tiff("tile-width", {322: (3, [20]), 323: (3, [16])}, [bytes(range(256)) + bytes(64)])
tiff("tile-outside", {322: (3, [16]), 323: (3, [16]), 324: (4, [90000]), 325: (4, [256]), 259: (3, [32773])}, [bytes(256)])
tiff("packbits-long", {259: (3, [32773])}, [b"\xe0\x55"])
tiff("packbits-short", {259: (3, [32773])}, [b"\x13abc"])
# Samples that the original reads in its own way
for b in (1, 2, 4, 5, 8, 12): tiff(f"float-{b}", {339: (3, [3])}, bits=b, width=9)
tiff("float-24-large", {339: (3, [3])}, [b"\x12\x34\x7e\xff\xff\x7e\x00\x00\x7f\x00\x00\xff\x01\x00\x00" * 4], bits=24)
tiff("fax-float", {339: (3, [3]), 259: (3, [3])}, bits=1, width=17, e=">")
colors = {320: (3, [(i * 9973) & 65535 for i in range(48)])}
tiff("palette-4-extra", {**colors, 338: (3, [0])}, samples=2, bits=4, photometric=3)
tiff("palette-4-alpha", {**colors, 338: (3, [2])}, samples=2, bits=4, photometric=3)
tiff("palette-8-alpha", {320: (3, [(i * 9973) & 65535 for i in range(768)]), 338: (3, [1])}, samples=2, photometric=3)
tiff("palette-8-two", {320: (3, [(i * 9973) & 65535 for i in range(768)]), 338: (3, [0, 0])}, samples=3, photometric=3)
tiff("mask-extra", {338: (3, [0, 0])}, samples=3, photometric=4)
tiff("gray-5-extra", {338: (3, [0, 0])}, samples=3, bits=5)
tiff("rgb-12-extra", {338: (3, [0, 0])}, samples=5, bits=12, photometric=2)
tiff("rgb-10-alpha", {338: (3, [2, 0])}, samples=5, bits=10, photometric=2, e=">")
tiff("cmyk-4-extra", {338: (3, [0])}, samples=5, bits=4, photometric=5)
