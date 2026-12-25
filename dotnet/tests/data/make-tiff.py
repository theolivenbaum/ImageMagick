#!/usr/bin/env python3
"""TIFF files that libtiff only reads: NeXT and ThunderScan. The others in tiff/ come from mktiff.c."""
import os, random, struct

HERE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "tiff")
W, H = 45, 37
random.seed(5)


def tiff(name, tags, chunks, e="<", size=(W, H)):
    data, where = b"", []
    for c in chunks:
        where.append(8 + len(data))
        data += c + bytes(len(c) & 1)
    tiled = 322 in tags
    entries = {256: (4, [size[0]]), 257: (4, [size[1]]), 277: (3, [1]), 324 if tiled else 273: (4, where), 325 if tiled else 279: (4, [len(c) for c in chunks]), **tags}
    ifd, table, rest = 8 + len(data), b"", b""
    base = ifd + 2 + 12 * len(entries) + 4
    for tag, (kind, values) in sorted(entries.items()):
        packed = struct.pack(e + str(len(values)) + {3: "H", 4: "I"}[kind], *values)
        if len(packed) <= 4:
            field = packed.ljust(4, b"\0")
        else:
            field = struct.pack(e + "I", base + len(rest))
            rest += packed
        table += struct.pack(e + "HHI", tag, kind, len(values)) + field
    with open(os.path.join(HERE, name + ".tif"), "wb") as f:
        f.write((b"II*\0" if e == "<" else b"MM\0*") + struct.pack(e + "I", ifd) + data + struct.pack(e + "H", len(entries)) + table + bytes(4) + rest)


def runs(row):
    while row:
        n = 1
        while n < len(row) and row[n] == row[0]:
            n += 1
        yield row[0], n
        row = row[n:]


def pack(row, bits):
    row = row + [0] * (-len(row) % (8 // bits))
    out = bytearray()
    for i in range(0, len(row), 8 // bits):
        v = 0
        for p in row[i:i + 8 // bits]:
            v = v << bits | p
        out.append(v)
    return bytes(out)


def next_rows(rows, kind):
    out = b""
    for y, row in enumerate(rows):
        k = y % 3 if kind == "mixed" else 0
        if k == 0:  # runs
            for v, n in runs(row):
                while n:
                    m = min(n, 63)
                    # 0x00 and 0x40 as the first byte of a row have other meanings.
                    out += bytes([v << 6 | m])
                    n -= m
        elif k == 1:  # the whole row
            out += b"\0" + pack(row, 2)
        else:  # a span; the rest is white
            out += b"\x40" + struct.pack(">HH", 2, 5) + pack(row, 2)[2:7]
    return out


def thunder_rows(rows):
    two, three = {0: 0, 1: 1, -1: 3}, {0: 0, 1: 1, 2: 2, 3: 3, -3: 5, -2: 6, -1: 7}
    out = bytearray()
    for row in rows:
        last, x = 0, 0
        while x < len(row):
            n = 0
            while x + n < len(row) and row[x + n] == last and n < 63:
                n += 1
            if n > 1:
                out.append(n)
                x += n
                continue
            d = [row[x + i] - (row[x + i - 1] if i else last) for i in range(min(3, len(row) - x))]
            if len(d) == 3 and all(v in two for v in d):
                out.append(0x40 | two[d[0]] << 4 | two[d[1]] << 2 | two[d[2]])
                x += 3
            elif len(d) >= 2 and all(v in three for v in d[:2]):
                out.append(0x80 | three[d[0]] << 3 | three[d[1]])
                x += 2
            else:
                out.append(0xC0 | row[x])
                x += 1
            last = row[x - 1]
    return bytes(out)


def picture(levels, smooth):
    return [[(x * x // (90 if smooth else 9) + y) // 4 % levels if random.random() < 0.9 else random.randrange(levels) for x in range(W)] for y in range(H)]


rows = picture(4, True)
for kind in ("runs", "mixed"):
    for e in "<>":
        order = "le" if e == "<" else "be"
        tiff("next-%s-%s" % (kind, order), {258: (3, [2]), 259: (3, [32766]), 262: (3, [1]), 278: (4, [16])}, [next_rows(rows[y:y + 16], kind) for y in range(0, H, 16)], e)
tiff("next-white", {258: (3, [2]), 259: (3, [32766]), 262: (3, [0]), 278: (4, [H])}, [next_rows(rows, "mixed")])
# libtiff refuses this: a tile is not a whole number of image rows.
# tiff("next-tiles", {258: (3, [2]), 259: (3, [32766]), 262: (3, [1]), 322: (4, [16]), 323: (4, [16])}, tiles)
rows = picture(16, True)
for e in "<>":
    tiff("thunder-" + ("le" if e == "<" else "be"), {258: (3, [4]), 259: (3, [32809]), 262: (3, [1]), 278: (4, [16])}, [thunder_rows(rows[y:y + 16]) for y in range(0, H, 16)], e)
tiff("thunder-white", {258: (3, [4]), 259: (3, [32809]), 262: (3, [0]), 278: (4, [H])}, [thunder_rows(rows)])
