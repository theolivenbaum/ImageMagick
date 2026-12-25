#!/usr/bin/env python3
"""Makes metadata-le.jpg and metadata-be.jpg, small JPEG files with every kind of profile that MagickSharp reads,
and exif-le.tif and exif-be.tif with EXIF and GPS directories.

Usage: make-metadata.py PATH-OF-MAGICK (the original, only used to make the pixels)"""
import os, struct, subprocess, sys

here = os.path.dirname(os.path.abspath(__file__))


def exif(e, tiff=False):
    p = lambda f, *v: struct.pack(e + f, *v)
    ascii_ = lambda s: (2, len(s) + 1, s.encode() + b"\0")
    u8 = lambda *v: (1, len(v), bytes(v))
    u16 = lambda *v: (3, len(v), p("%dH" % len(v), *v))
    u32 = lambda *v: (4, len(v), p("%dI" % len(v), *v))
    rational = lambda *v: (5, len(v) // 2, p("%dI" % len(v), *v))
    s8 = lambda *v: (6, len(v), struct.pack("%db" % len(v), *v))
    undefined = lambda b: (7, len(b), b)
    s16 = lambda *v: (8, len(v), p("%dh" % len(v), *v))
    s32 = lambda *v: (9, len(v), p("%di" % len(v), *v))
    srational = lambda *v: (10, len(v) // 2, p("%di" % len(v), *v))
    f32 = lambda *v: (11, len(v), p("%df" % len(v), *v))
    f64 = lambda *v: (12, len(v), p("%dd" % len(v), *v))
    ifd0 = [
        (0x100, u16(9999)), (0x101, u32(8888)), (0x10f, ascii_("Maker & Co")), (0x110, ascii_("M1")), (0x112, u16(6)),
        (0x11a, rational(300, 2)), (0x11b, rational(100, 1)), (0x128, u16(2)), (0x13e, rational(3127, 10000, 329, 1000)),
        (0x13f, rational(64, 100, 33, 100, 21, 100, 71, 100, 15, 100, 6, 100)), (0x8769, None), (0x8825, None), (0x9999, u16(7)),
    ]
    sub = [
        (0x829a, rational(1, 125)), (0x9000, undefined(b"0232")), (0x9201, srational(-7, 2)), (0x9204, srational(-1, 3)),
        (0x9214, u16(1, 2, 3, 4)), (0x927c, undefined(bytes(range(20, 140)))), (0xa000, undefined(b"0100")), (0xa002, u32(4000)),
        (0xa003, u16(3000)), (0xa005, None), (0xa302, s8(-1, 2, -3)), (0xa401, s16(-5)), (0xa402, s32(-70000, 5)),
        (0xa404, f32(1.1)), (0xa406, f64(0.1, 1e30)), (0xa420, u8(65, 0, 200)), (0xa500, rational(22, 10)),
    ]
    gps = [
        (0, u8(2, 3, 0, 0)), (1, ascii_("N")), (2, rational(47, 1, 30, 1, 2150, 100)), (3, ascii_("E")),
        (4, rational(8, 1, 15, 1, 1, 3)), (6, rational(4321, 10)), (7, rational(12, 1, 34, 1, 56, 1)), (0x1d, ascii_("2024:01:02")),
    ]
    interop = [(1, ascii_("R98")), (2, undefined(b"0100"))]
    thumb = [(0x103, u16(6)), (0x11a, rational(72, 1)), (0x11b, rational(72, 1)), (0x112, u16(3))]
    if tiff:
        pixels = bytes(range(0, 24 * 8, 3))
        ifd0 = [(0x100, u16(8)), (0x101, u32(8)), (0x102, u16(8)), (0x103, u16(1)), (0x106, u16(1)), (0x10f, ascii_("Maker & Co")),
                (0x111, None), (0x112, u16(1)), (0x115, u16(1)), (0x116, u16(8)), (0x117, u32(64)), (0x11a, rational(300, 2)),
                (0x11b, rational(100, 1)), (0x128, u16(2)), (0x8769, None), (0x8825, None)]
        # libtiff insists on the types of the standard.
        sub = [e for e in sub if e[0] not in (0xa302, 0xa401, 0xa402, 0xa404, 0xa406, 0xa420)]
        interop = [interop[0]]
    size = lambda d: 6 + 12 * len(d)
    order = [ifd0, sub, gps, interop, thumb]
    at, position = [], 8
    for d in order:
        at.append(position)
        position += size(d)
    links = {0x8769: at[1], 0x8825: at[2], 0xa005: at[3]}
    extra, out = b"", b""
    if tiff:
        links[0x111] = position
        extra = pixels
    for i, d in enumerate(order):
        out += p("H", len(d))
        for tag, v in d:
            kind, count, data = v if v else u32(links[tag])
            if len(data) > 4:
                offset = position + len(extra)
                extra += data + b"\0" * (len(data) & 1)
                data = p("I", offset)
            out += p("HHI", tag, kind, count) + data.ljust(4, b"\0")
        out += p("I", at[4] if i == 0 and not tiff else 0)
    return (b"II*\0" if e == "<" else b"MM\0*") + p("I", 8) + out + extra


def resource(number, data, name=b""):
    pascal = bytes([len(name)]) + name
    return (b"8BIM" + struct.pack(">H", number) + pascal + b"\0" * (len(pascal) & 1) + struct.pack(">I", len(data)) + data
            + b"\0" * (len(data) & 1))


def path():
    fixed = lambda v: int(v * (1 << 24))
    knot = lambda selector, *v: struct.pack(">H6i", selector, *map(fixed, v))
    head = lambda selector, n: struct.pack(">HH22x", selector, n)
    return (struct.pack(">H24x", 6) + head(0, 4)
            + knot(2, .1, .1, .1, .1, .1, .1) + knot(2, .1, .9, .1, .9, .1, .9)      # straight
            + knot(1, .7, .95, .8, .9, .9, .8) + knot(1, .9, .1, .9, .1, .7, .05)    # curved
            + head(3, 2) + knot(4, .3, .3, .3, .3, .35, .3) + knot(5, .6, .6, .6, .6, .6, .6))


def iptc():
    record = lambda r, n, s: bytes([0x1c, r, n]) + struct.pack(">H", len(s)) + s
    return (record(1, 90, b"\x1b%G") + record(2, 5, b"Title") + record(2, 25, b"one") + record(2, 25, b"two")
            + record(2, 120, "Käse caption".encode()))


XMP = """<?xpacket begin="" id="W5M0MpCehiHzreSzNTczkc9d"?>
<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
 <rdf:Description rdf:about="" xmlns:tiff="http://ns.adobe.com/tiff/1.0/" xmlns:exif="http://ns.adobe.com/exif/1.0/">
  <tiff:Make>Brand &amp; Söhne</tiff:Make>
  <tiff:XResolution>720000/10000</tiff:XResolution>
  <tiff:YResolution>720000/10000</tiff:YResolution>
  <tiff:ResolutionUnit>2</tiff:ResolutionUnit>
  <tiff:Orientation>1</tiff:Orientation>
  <exif:ExposureTime>1/125</exif:ExposureTime>
  <exif:Flash rdf:parseType="Resource"><exif:Fired>True</exif:Fired><exif:Mode>2</exif:Mode></exif:Flash>
 </rdf:Description>
 <rdf:Description rdf:about="" xmlns:dc="http://purl.org/dc/elements/1.1/">
  <dc:format>image/jpeg</dc:format>
  <dc:subject><rdf:Bag><rdf:li>first</rdf:li><rdf:li>second</rdf:li></rdf:Bag></dc:subject>
 </rdf:Description>
</rdf:RDF></x:xmpmeta>
<?xpacket end="w"?>""".encode()


def icc():
    def desc(s):
        return b"desc" + struct.pack(">II", 0, len(s) + 1) + s + b"\0" + b"\0" * 78

    def mluc(*texts):
        table, data = b"", b""
        for lang, s in texts:
            s = s.encode("utf-16-be")
            table += lang + struct.pack(">II", len(s), 16 + 12 * len(texts) + len(data))
            data += s
        return b"mluc" + struct.pack(">III", 0, len(texts), 12) + table + data

    tags = [(b"desc", mluc((b"deDE", "Deutsch"), (b"enUS", "English name"))), (b"dmnd", desc(b"Some manufacturer")),
            (b"dmdd", mluc((b"frFR", "Modele"))), (b"cprt", b"text\0\0\0\0Public domain\0")]
    position, table, data = 132 + 12 * len(tags), b"", b""
    for name, value in tags:
        value += b"\0" * (-len(value) % 4)
        table += name + struct.pack(">II", position + len(data), len(value))
        data += value
    head = struct.pack(">I4sI4s4s4s12s4s4sI4s4sQI", position + len(data), b"test", 0x02400000, b"mntr", b"RGB ", b"XYZ ",
                       struct.pack(">6H", 2024, 1, 2, 3, 4, 5), b"acsp", b"APPL", 0, b"none", b"none", 0, 0)
    head += struct.pack(">3I", 0xf6d6, 0x10000, 0xd32d)
    return head.ljust(128, b"\0") + struct.pack(">I", len(tags)) + table + data


for name, endian in (("le", "<"), ("be", ">")):
    jpeg = subprocess.run([sys.argv[1], "-size", "24x16", "gradient:", "-strip", "JPEG:-"], check=True, capture_output=True).stdout
    segment = lambda marker, data: bytes([0xff, marker]) + struct.pack(">H", len(data) + 2) + data
    photoshop = (resource(0x3ed, struct.pack(">IHHIHH", 200 << 16, 1, 1, 150 << 16, 1, 1)) + resource(0x404, iptc())
                 + resource(2000, path(), b"Path 1") + resource(2001, path()[:26 * 6], "Käse".encode("mac_roman"))
                 + resource(2999, b"Path 1"))
    segments = (segment(0xe1, b"Exif\0\0" + exif(endian)) + segment(0xe1, b"http://ns.adobe.com/xap/1.0/\0" + XMP)
                + segment(0xe2, b"ICC_PROFILE\0\1\1" + icc()) + segment(0xed, b"Photoshop 3.0\0" + photoshop))
    with open(os.path.join(here, f"metadata-{name}.jpg"), "wb") as f:
        f.write(jpeg[:2] + segments + jpeg[2:])
    with open(os.path.join(here, f"exif-{name}.tif"), "wb") as f:
        f.write(exif(endian, True))
