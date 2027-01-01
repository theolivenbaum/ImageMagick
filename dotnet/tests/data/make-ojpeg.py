#!/usr/bin/env python3
"""Old-style JPEG in TIFF (compression 6), which no program writes any more: make-ojpeg.py MAGICK

Takes JPEG files apart and puts them into TIFF files in the ways that the TIFF 6.0 specification, and those who did not
read it, had in mind."""
import os, struct, subprocess, sys

HERE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "ojpeg")
W, H = 45, 37


def jpeg(options, size=(W, H)):
    command = [sys.argv[1], "-size", "%dx%d" % size, "plasma:tomato-steelblue", "-seed", "3", "-strip", *options, "jpeg:-"]
    command[3:3] = []
    return subprocess.run([sys.argv[1], "-seed", "3", *command[1:4], *options, "-strip", "jpeg:-"], check=True, capture_output=True).stdout


def parse(j):
    """Quantisation tables, Huffman tables and scans of a baseline file."""
    at, q, dc, ac, scans, sof = 2, {}, {}, {}, [], None
    while j[at + 1] != 0xD9:
        marker, n = j[at + 1], struct.unpack(">H", j[at + 2:at + 4])[0]
        body = j[at + 4:at + 2 + n]
        at += 2 + n
        if marker == 0xDB:
            while body:
                q[body[0]] = body[1:65]
                body = body[65:]
        elif marker == 0xC4:
            while body:
                m = 17 + sum(body[1:17])
                (ac if body[0] & 16 else dc)[body[0] & 15] = body[1:m]
                body = body[m:]
        elif marker == 0xC0:
            sof = body
        elif marker == 0xDA:
            end = at
            while not (j[end] == 255 and j[end + 1] != 0 and not 0xD0 <= j[end + 1] <= 0xD7):
                end += 1
            scans.append((at, j[at:end]))
            at = end
    return q, dc, ac, scans, sof


def segments(scan):
    """The parts of a scan between restart markers."""
    parts, last = [], 0
    for i in range(len(scan) - 1):
        if scan[i] == 255 and 0xD0 <= scan[i + 1] <= 0xD7:
            parts.append(scan[last:i])
            last = i + 2
    return parts + [scan[last:]]


def tiff(name, tags, blobs, size=(W, H)):
    """Tags: number -> (type, values); values may name blobs to stand for their offsets."""
    where, data = {}, b""
    for key, blob in blobs.items():
        where[key] = 8 + len(data)
        data += blob + bytes(len(blob) & 1)
    entries = {256: (4, [size[0]]), 257: (4, [size[1]]), 258: (3, [8, 8, 8]), 259: (3, [6]), 262: (3, [6]), 277: (3, [3]), 278: (4, [size[1]]), 284: (3, [1])}
    entries.update(tags)
    entries = {k: v for k, v in entries.items() if v}
    ifd = 8 + len(data)
    rest, table = b"", b""
    base = ifd + 2 + 12 * len(entries) + 4
    for tag, (kind, values) in sorted(entries.items()):
        values = [where.get(v, v) if isinstance(v, str) else v for v in values]
        packed = b"".join(struct.pack({1: "<B", 3: "<H", 4: "<I", 7: "<B"}[kind], v) for v in values)
        if len(packed) <= 4:
            field = packed.ljust(4, b"\0")
        else:
            field = struct.pack("<I", base + len(rest))
            rest += packed + bytes(len(packed) & 1)
        table += struct.pack("<HHI", tag, kind, len(values)) + field
    with open(os.path.join(HERE, name + ".tif"), "wb") as f:
        f.write(b"II*\0" + struct.pack("<I", ifd) + data + struct.pack("<H", len(entries)) + table + bytes(4) + rest)


def tables(j, planes=3):
    q, dc, ac, scans, _ = parse(j)
    blobs = {}
    for i in range(planes):
        t = min(i, 1)
        blobs["q%d" % i] = q[t]
        blobs["d%d" % i] = dc[t]
        blobs["a%d" % i] = ac[t]
    tags = {512: (3, [1]), 519: (4, ["q%d" % i for i in range(planes)]), 520: (4, ["d%d" % i for i in range(planes)]), 521: (4, ["a%d" % i for i in range(planes)])}
    return tags, blobs, scans


BASE = ["-define", "jpeg:optimize-coding=false", "-quality", "85"]
SAMPLINGS = {"420": (2, 2), "422": (2, 1), "444": (1, 1), "440": (1, 2), "411": (4, 1)}
for s, (h, v) in SAMPLINGS.items():
    j = jpeg([*BASE, "-sampling-factor", "%dx%d" % (h, v)])
    _, _, _, scans, _ = parse(j)
    # The whole file as interchange format; the strip is all of it, or its scan alone.
    tiff("jif-" + s, {512: (3, [1]), 513: (4, ["jpeg"]), 514: (4, [len(j)]), 530: (3, [h, v]), 273: (4, ["jpeg"]), 279: (4, [len(j)])}, {"jpeg": j})
    if s == "420":
        tiff("jif-scan", {512: (3, [1]), 513: (4, ["jpeg"]), 514: (4, [len(j)]), 530: (3, [h, v]), 273: (4, [8 + scans[0][0]]), 279: (4, [len(scans[0][1])])}, {"jpeg": j})
        head = j[:scans[0][0]]
        tiff("jif-head", {512: (3, [1]), 513: (4, ["head"]), 514: (4, [len(head)]), 530: (3, [h, v]), 273: (4, ["scan"]), 279: (4, [len(scans[0][1])])}, {"head": head, "scan": scans[0][1]})
        # The tag says something else than the file.
        tiff("jif-wrong-sampling", {512: (3, [1]), 513: (4, ["jpeg"]), 514: (4, [len(j)]), 530: (3, [2, 1]), 273: (4, ["jpeg"]), 279: (4, [len(j)])}, {"jpeg": j})
        tiff("jif-no-sampling", {512: (3, [1]), 513: (4, ["jpeg"]), 514: (4, [len(j)]), 273: (4, ["jpeg"]), 279: (4, [len(j)])}, {"jpeg": j})
        tiff("jif-in-strip", {530: (3, [h, v]), 273: (4, ["jpeg"]), 279: (4, [len(j)])}, {"jpeg": j})
        tiff("jif-no-rows", {278: None, 512: (3, [1]), 513: (4, ["jpeg"]), 514: (4, [len(j)]), 530: (3, [h, v]), 273: (4, ["jpeg"]), 279: (4, [len(j)])}, {"jpeg": j})
    tags, blobs, scans = tables(j)
    tiff("tables-" + s, {**tags, 530: (3, [h, v]), 273: (4, ["scan"]), 279: (4, [len(scans[0][1])])}, {**blobs, "scan": scans[0][1]})

    # Strips of one or two rows of data units.
    across = (W + 8 * h - 1) // (8 * h)
    for units in (1, 2):
        j = jpeg([*BASE, "-sampling-factor", "%dx%d" % (h, v), "-define", "jpeg:restart-interval=%d" % (across * units)])
        tags, blobs, scans = tables(j)
        parts = segments(scans[0][1])
        if len(parts) == 1:
            continue
        strips = {"s%d" % i: p for i, p in enumerate(parts)}
        tiff("strips-%s-%d" % (s, units), {**tags, 278: (4, [8 * v * units]), 530: (3, [h, v]), 273: (4, list(strips)), 279: (4, [len(p) for p in parts])}, {**blobs, **strips})

j = jpeg([*BASE, "-colorspace", "gray"])
q, dc, ac, scans, _ = parse(j)
gray = {258: (3, [8]), 262: (3, [1]), 277: (3, [1])}
tiff("jif-gray", {**gray, 512: (3, [1]), 513: (4, ["jpeg"]), 514: (4, [len(j)]), 273: (4, ["jpeg"]), 279: (4, [len(j)])}, {"jpeg": j})
tiff("tables-gray", {**gray, 512: (3, [1]), 519: (4, ["q"]), 520: (4, ["d"]), 521: (4, ["a"]), 273: (4, ["scan"]), 279: (4, [len(scans[0][1])])}, {"q": q[0], "d": dc[0], "a": ac[0], "scan": scans[0][1]})


def picture(options, *more):
    """A JPEG file made from the usual picture cut into pieces of the given size, one below the other."""
    picture = [sys.argv[1], "-size", "%dx%d" % (W, H), "plasma:tomato-steelblue"]
    return subprocess.run([picture[0], "-seed", "3", *picture[1:], *more, *options, "-strip", "jpeg:-"], check=True, capture_output=True).stdout


def tiles(w, h, *more):
    return ["-background", "teal", "-extent", "%dx%d" % ((W + w - 1) // w * w, (H + h - 1) // h * h), "-crop", "%dx%d" % (w, h), "+repage", "-append", *more]


TW, TH = 16, 32
for s, (h, v) in SAMPLINGS.items():
    tw = TW * 2 if s == "411" else TW
    stacked = ((W + tw - 1) // tw) * ((H + TH - 1) // TH)
    j = picture([*BASE, "-sampling-factor", "%dx%d" % (h, v), "-define", "jpeg:restart-interval=%d" % (tw // (8 * h) * (TH // (8 * v)))], *tiles(tw, TH))
    tags, blobs, scans = tables(j)
    parts = segments(scans[0][1])
    names = {"t%d" % i: p for i, p in enumerate(parts)}
    where = {278: None, 322: (4, [tw]), 323: (4, [TH]), 324: (4, list(names)), 325: (4, [len(p) for p in parts]), 530: (3, [h, v])}
    # A header made from the tags has room for the first column of tiles only.
    tiff("tiles-tables-" + s, {**tags, **where}, {**blobs, **names})
    tiff("tiles-narrow-" + s, {**tags, **where, 324: (4, list(names)[:2]), 325: (4, [len(p) for p in parts[:2]])}, {**blobs, **names}, (tw - 3, H))
    head = j[:scans[0][0]]
    tiff("tiles-jif-" + s, {512: (3, [1]), 513: (4, ["head"]), 514: (4, [len(head)]), **where}, {"head": head, **names})

# Planes, each with a scan of its own, made from gray files, which all have the same tables.
for name, photometric in (("rgb", 2), ("ycc", 6)):
    space = ["-colorspace", "sRGB" if name == "rgb" else "YCbCr"]
    for kind in ("one", "strips", "tiles"):
        cut, w, h = [], W, H
        if kind == "strips":
            h = 16
        elif kind == "tiles":
            w, h, cut = TW, 16, tiles(TW, 16)
        restart = ["-define", "jpeg:restart-interval=%d" % ((w + 7) // 8 * (h // 8))] if kind != "one" else []
        files = [picture([*BASE, *restart], *cut, *space, "-channel", "RGB"[c], "-separate", "+channel", "-colorspace", "gray") for c in range(3)]
        q, dc, ac, scans, sof = parse(files[0])
        head = b"\xff\xd8\xff\xdb\0\x43\0" + q[0]
        for i, t in ((0, dc[0]), (16, ac[0])):
            head += b"\xff\xc4" + struct.pack(">HB", 3 + len(t), i) + t
        head += b"\xff\xc0" + struct.pack(">H", 17) + sof[:5] + b"\3" + b"".join(bytes([c, 0x11, 0]) for c in range(3))
        names, first = {}, None
        for c in range(3):
            sos = b"\xff\xda\0\x08\1" + bytes([c, 0, 0, 63, 0])
            parts = segments(parse(files[c])[3][0][1])
            for i, p in enumerate(parts):
                names["p%d-%d" % (c, i)] = (sos if i == 0 and c > 0 else b"") + p
            if c == 0:
                head += sos
        where = {273: (4, list(names)), 279: (4, [len(p) for p in names.values()])}
        if kind == "tiles":
            where = {322: (4, [w]), 323: (4, [h]), 324: where[273], 325: where[279]}
        tiff("planes-%s-%s" % (name, kind), {512: (3, [1]), 513: (4, ["head"]), 514: (4, [len(head)]), 262: (3, [photometric]), 278: (4, [h]) if kind != "tiles" else None,
             284: (3, [2]), **where, **({530: (3, [1, 1])} if name == "ycc" else {})}, {"head": head, **names})


def damage(name, source, tag, change):
    """A file made above with the value field of a tag changed (restart-missing.tif and short-interchange.tif come from fuzzing)."""
    with open(os.path.join(HERE, source + ".tif"), "rb") as f:
        b = bytearray(f.read())
    o, = struct.unpack_from("<I", b, 4)
    for i in range(struct.unpack_from("<H", b, o)[0]):
        t, _, _, v = struct.unpack_from("<HHII", b, o + 2 + 12 * i)
        if t == tag:
            change(b, v)
    with open(os.path.join(HERE, name + ".tif"), "wb") as f:
        f.write(b)


damage("no-tables", "tables-420", 519, lambda b, v: struct.pack_into("<I", b, v, 0))
damage("tables-outside", "tables-420", 520, lambda b, v: struct.pack_into("<I", b, v, 99999))
damage("strips-short", "strips-420-2", 279, lambda b, v: struct.pack_into("<I", b, v + 4, 20))
