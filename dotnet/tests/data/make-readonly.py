"""Writes files in formats that the original reads but cannot write: MacPaint, PIX, TIM, SCR, RLA, RLE, CUT, IPL."""
import os
import struct
import zlib

FOLDER = os.path.join(os.path.dirname(os.path.abspath(__file__)), "readonly")
os.makedirs(FOLDER, exist_ok=True)


class Random:
    """A small generator, so that the files do not depend on the Python version."""

    def __init__(self, seed):
        self.state = seed

    def below(self, n):
        self.state = (self.state * 1103515245 + 12345) & 0x7fffffff
        return (self.state >> 12) % n


def save(name, *parts):
    with open(os.path.join(FOLDER, name), "wb") as f:
        f.write(b"".join(parts))


def runs(rnd, total, longest):
    """(length, is a run) until total samples are covered."""
    while total > 0:
        n = min(1 + rnd.below(longest), total)
        yield n, rnd.below(2) == 0
        total -= n


def noise(rnd, n):
    return bytes(rnd.below(256) for _ in range(n))


def mac(name, header, stop=1.0):
    rnd = Random(1)
    out = b""
    for n, run in runs(rnd, 72 * 720, 127):
        out += bytes([257 - n]) + noise(rnd, 1) if run and n > 1 else bytes([n - 1]) + noise(rnd, n) if n > 1 else b"\0" + noise(rnd, 1)
    save(name, header, out[:int(len(out) * stop)])


mac("full.mac", bytes(512))
mac("header.mac", b"\0\5" + bytes(638), 0.5)


def pix(w, h, bits, seed):
    rnd = Random(seed)
    data = b"".join(bytes([n]) + noise(rnd, bits // 8) for n, _ in runs(rnd, w * h, 255))
    return struct.pack(">5H", w, h, 0, 0, bits) + data


save("gray.pix", pix(31, 17, 8, 2))
save("two.pix", pix(31, 17, 24, 3), pix(7, 40, 8, 4))
save("short.pix", pix(31, 17, 24, 5)[:60])


def tim(w16, h, mode, clut, seed):
    rnd = Random(seed)
    out = struct.pack("<II", 16, mode | (8 if clut else 0))
    if clut:
        n = 256 if mode == 1 else 16
        out += struct.pack("<IHHHH", 12 + 2 * n, 0, 0, n, 1) + noise(rnd, 2 * n)
    return out + struct.pack("<IHHHH", 12 + 2 * w16 * h, 0, 0, w16, h) + noise(rnd, 2 * w16 * h)


save("4.tim", tim(5, 9, 0, True, 6))
save("8.tim", tim(11, 9, 1, True, 7))
save("16.tim", tim(23, 9, 2, False, 8))
save("16-clut.tim", tim(23, 9, 2, True, 8))
save("24.tim", tim(24, 9, 3, False, 9))
save("no-clut.tim", tim(5, 9, 0, False, 9))
save("two.tim", tim(5, 9, 0, True, 10), tim(24, 5, 3, False, 11))
save("screen.scr", noise(Random(12), 6912))


def rla(name, w, h, channels, mattes, seed, damage=0):
    rnd = Random(seed)
    head = struct.pack(">8h", 0, w - 1, 0, h - 1, 3, w + 2, 5, h + 4) + struct.pack(">6h", 1, 0, channels, mattes, 0, -2)
    head += bytes(16 + 96 + 4) + b"name".ljust(128, b"\0") + b"a description".ljust(128, b"\0")
    head = head.ljust(740, b"\0")
    rows = []
    for _ in range(h):
        row = b""
        for _ in range((channels or 3) + mattes):
            data = b""
            for n, run in runs(rnd, w, 60):
                data += bytes([n - 1]) + noise(rnd, 1) if run else bytes([256 - n]) + noise(rnd, n)
            row += struct.pack(">h", len(data)) + data
        rows.append(row)
    at, offsets = 740 + 4 * h, b""
    for row in rows:
        offsets += struct.pack(">i", at)
        at += len(row)
    data = head + offsets + b"".join(rows)
    save(name, data[:len(data) - damage])


rla("rgb.rla", 45, 13, 3, 0, 13)
rla("rgba.rla", 45, 13, 3, 1, 14)
rla("gray-matte.rla", 45, 13, 1, 1, 15)


def rle(w, h, planes, flags, maps=0, map_bits=0, comment=b"", seed=17, long=False):
    rnd = Random(seed)
    out = b"\x52\xcc" + struct.pack("<4H", 3, 4, w, h) + bytes([flags, planes, 8, maps, map_bits])
    out += b"\0" if flags & 2 else bytes([20, 90, 200, 7][:planes])
    if planes % 2 == 0:
        out += b"\0"
    out += b"".join(struct.pack("<H", rnd.below(65536)) for _ in range(maps << map_bits))
    if flags & 8:
        out += struct.pack("<H", len(comment) + 1) + comment + b"\0" * (1 + (len(comment) + 1) % 2 if len(comment) % 2 else 0)
    for y in range(h):
        if y == 3:
            out += bytes([1, 2])
        if y in (4, 5):
            continue
        for c in list(range(planes)) + ([255] if flags & 4 else []):
            out += bytes([2, c, 3, 2])
            left = w - 3
            for n, run in runs(rnd, left, 40):
                if long:
                    code = bytes([0x46 if run else 0x45, 0]) + struct.pack("<H", n - 1)
                else:
                    code = bytes([6 if run else 5, n - 1])
                out += code + (noise(rnd, 1) + b"\0" if run else noise(rnd, n) + b"\0" * (n % 2))
        out += bytes([1, 1])
    return out + bytes([7, 0])


save("gray.rle", rle(43, 11, 1, 1))
save("rgb.rle", rle(43, 11, 3, 1, long=True))
save("rgba-comment.rle", rle(43, 11, 3, 1 | 4 | 8, comment=b"odd"))
save("no-background.rle", rle(43, 11, 3, 2))
save("four.rle", rle(43, 11, 4, 1))
save("map-1.rle", rle(43, 11, 1, 1, 1, 8))
save("map-1-rgb.rle", rle(43, 11, 3, 1, 1, 6))
save("map-3.rle", rle(43, 11, 3, 1, 3, 8), b"", rle(20, 9, 1, 0))


def cut(name, w, h, bits, seed, top=256, damage=0):
    rnd = Random(seed)
    out = struct.pack("<3H", w, h, 0)
    for _ in range(h):
        data = b""
        for n, run in runs(rnd, w * bits // 8, 100):
            data += bytes([128 + n, rnd.below(top)]) if run else bytes([n]) + bytes(rnd.below(top) for _ in range(n))
        out += struct.pack("<H", len(data) + 1) + data + b"\0"
    save(name, out[:len(out) - damage])


cut("8.cut", 45, 13, 8, 18)
cut("4.cut", 46, 13, 4, 19)
cut("1.cut", 48, 13, 1, 20)
cut("8-binary.cut", 45, 13, 8, 21, 2)


def ipl(name, w, h, kind, planes, seed, big=False, frames=1):
    rnd, order = Random(seed), ">" if big else "<"
    size = {0: 1, 1: 2, 3: 4, 4: 4, 10: 8}[kind]
    n = w * h * planes * frames
    if kind in (4, 10):
        data = struct.pack(f"{order}{n}{'f' if kind == 4 else 'd'}", *[rnd.below(65536) / 65536 for _ in range(n)])
    else:
        data = noise(rnd, n * size)
    save(name, (b"mmmm" if big else b"iiii") + struct.pack(order + "I", 4) + b"100fdata",
         struct.pack(order + "7I", 28 + len(data), w, h, planes, frames, 1, kind), data, b"fini\0\0\0\0")


ipl("gray8.ipl", 23, 9, 0, 1, 30)
ipl("rgb16-big.ipl", 23, 9, 1, 3, 31, True)
ipl("gray32.ipl", 23, 9, 3, 1, 32)
ipl("float.ipl", 23, 9, 4, 3, 33, False, 2)
ipl("double.ipl", 23, 9, 10, 1, 34, True)


def jnx(name, version, tiles):
    """tiles: per level, JPEG files."""
    head = struct.pack("<11iI", version, 1, 1 << 30, 1 << 29, 1 << 28, 1 << 27, len(tiles), 0, 0, 0, 0, 0)
    head += struct.pack("<i", 30) if version > 3 else b""
    level_size = 12 + (4 + 4 if version > 3 else 0)
    at = len(head) + level_size * len(tiles)
    levels, entries, data = b"", b"", b""
    table_end = at + 28 * sum(len(t) for t in tiles)
    for level in tiles:
        levels += struct.pack("<iiI", len(level), at, 100) + (struct.pack("<I2sH", 2, b"ab", 0) if version > 3 else b"")
        for jpeg in level:
            entries += struct.pack("<iiiiHHIi", 1 << 30, 3 << 28, 1 << 28, -(1 << 28), 0, 0, len(jpeg) - 2, table_end + len(data))
            data += jpeg[2:]
            at += 28
    save(name, head, levels, entries, data)


DATA = os.path.dirname(os.path.abspath(__file__))
with open(os.path.join(DATA, "metadata-le.jpg"), "rb") as f:
    JPEG = f.read()
jnx("three.jnx", 3, [[JPEG], [JPEG, JPEG]])
jnx("four.jnx", 4, [[JPEG]])


def palm(name, w, h, bits, flags, compression, seed, transparent=0, extra=b"", chain=b""):
    rnd = Random(seed)
    row = (w * bits + 15) // 16 * 2
    out = b""
    if bits == 16:
        out += bytes([5, 6, 5, 0, 0]) + noise(rnd, 3)
    out += extra
    if flags & 0x8000:
        out += b"\0\0"
    rows = [bytes(rnd.below(4) * 17 for _ in range(row)) for _ in range(h)]
    for y, r in enumerate(rows):
        if not flags & 0x8000:
            out += r
        elif compression == 1:
            out += b"".join(bytes([1, b]) for b in r[:-1]) + bytes([9, r[-1]])
        else:
            for i in range(0, row, 8):
                part, above = r[i:i + 8], rows[y - 1][i:i + 8] if y else None
                keep = [above is None or a != b for a, b in zip(part, above or part)]
                out += bytes([sum(128 >> k for k, v in enumerate(keep) if v)]) + bytes(b for b, v in zip(part, keep) if v)
    size = 16 + len(out)
    out += bytes(-size % 4)
    save(name, struct.pack(">4HBBHBBH", w, h, row, flags, bits, 1, (16 + len(out)) // 4 if chain else 0, transparent, compression, 0), out, chain)
    return size


palm("1.palm", 23, 9, 1, 0, 255, 40)
palm("2-rle.palm", 23, 9, 2, 0x8000, 1, 41)
palm("4-scan.palm", 23, 9, 4, 0x8000, 0, 42)
palm("8.palm", 23, 9, 8, 0, 255, 43)
palm("8-map.palm", 23, 9, 8, 0x4000 | 0x2000, 255, 44, 17, struct.pack(">H", 200) + noise(Random(45), 800))
palm("16.palm", 23, 9, 16, 0x0400, 255, 46)
with open(os.path.join(FOLDER, "1.palm"), "rb") as f:
    FIRST = f.read()
palm("chain.palm", 24, 9, 4, 0x2000, 255, 47, 2, b"", FIRST)

save("canvas.six", b"\x1bPq\"1;1;40;20#1;1;120;50;80#2;2;10;60;90#1~~@@vv@@~~$#2??}}GG}}??-!14@#3!300~-???~\x1b\\")
save("transparent.six", b"\x90;1q#0;2;0;0;0#5;1;300;20;100!9~$#7!20N\r\n--A B~\x9c")


def xcf(name, version, gray, packing, w, h, layers, seed):
    """layers: (width, height, bytes per pixel, opacity or None, mode, visible, x, y), the top one first."""
    rnd, wide = Random(seed), version >= 11
    offset = (lambda v: struct.pack(">Q", v)) if wide else (lambda v: struct.pack(">I", v))

    def prop(kind, data=b""):
        return struct.pack(">II", kind, len(data)) + data

    def rle(plane):
        out = b""
        while plane:
            n = 1
            while n < len(plane) and plane[n] == plane[0]:
                n += 1
            if n > 127 or n > 3:
                out += (bytes([n - 1]) if n < 128 else bytes([127]) + struct.pack(">H", n)) + plane[:1]
            else:
                n = 1
                while n < len(plane) and n < 300 and plane[n] != plane[n - 1]:
                    n += 1
                out += (bytes([256 - n]) if n < 128 else bytes([128]) + struct.pack(">H", n)) + plane[:n]
            plane = plane[n:]
        return out

    def tile(tw, th, n):
        # Flat areas and gradients.
        base, step = [rnd.below(256) for _ in range(n)], rnd.below(3)
        planes = [bytes((base[c] + (x * 5 + y * 3) * step * (y % 9 > 4)) & 255 for y in range(th) for x in range(tw)) for c in range(n)]
        return b"".join(map(rle, planes)) if packing == 1 else bytes(planes[c][i] for i in range(tw * th) for c in range(n))

    head = b"gimp xcf " + (b"file" if version == 0 else b"v%03d" % version) + b"\0" + struct.pack(">3I", w, h, 1 if gray else 0)
    if version >= 4:
        head += struct.pack(">I", 150)
    head += prop(17, bytes([packing])) + prop(19, struct.pack(">ff", 96, 120)) + prop(18, bytes(5)) + prop(2) + prop(21, bytes(9)) + prop(0)
    size = 8 if wide else 4
    at, table, body = len(head) + size * (len(layers) + 1), b"", b""
    for i, (lw, lh, n, opacity, mode, visible, x, y) in enumerate(layers):
        table += offset(at)
        label = b"layer %d\0" % i
        layer = struct.pack(">3I", lw, lh, 0) + struct.pack(">I", len(label)) + label
        layer += prop(8, struct.pack(">I", visible)) + prop(15, struct.pack(">ii", x, y)) + prop(7, struct.pack(">I", mode)) + prop(77, b"unknown")
        if opacity is not None:
            layer += prop(33, struct.pack(">f", opacity)) if isinstance(opacity, float) else prop(6, struct.pack(">I", opacity))
        layer += prop(0)
        hierarchy = at + len(layer) + 2 * size
        layer += offset(hierarchy) + offset(0)
        level = hierarchy + 12 + 2 * size
        layer += struct.pack(">3I", lw, lh, n) + offset(level) + offset(0)
        tiles = [tile(min(64, lw - tx), min(64, lh - ty), n) for ty in range(0, lh, 64) for tx in range(0, lw, 64)]
        pos, offsets = level + 8 + size * (len(tiles) + 1), b""
        for t in tiles:
            offsets += offset(pos)
            pos += len(t)
        layer += struct.pack(">2I", lw, lh) + offsets + offset(0) + b"".join(tiles)
        body += layer
        at += len(layer)
    # The last tile may be read up to 24576 bytes further.
    save(name, head, table + offset(0), body)


xcf("layers.xcf", 0, False, 1, 90, 70, [(40, 30, 4, 200, 3, 1, 10, 20), (30, 60, 3, 0.5, 6, 1, -5, 7), (20, 20, 4, None, 0, 0, 3, 3),
                                        (90, 70, 3, None, 0, 1, 0, 0)], 50)
xcf("gray.xcf", 11, True, 1, 150, 9, [(50, 9, 2, 100, 0, 1, 0, 0), (150, 9, 1, None, 0, 1, 0, 0)], 51)
xcf("plain.xcf", 4, False, 0, 20, 21, [(9, 9, 4, 0.25, 30, 1, 5, 4), (20, 21, 3, None, 28, 1, 0, 0)], 52)
xcf("large.xcf", 3, False, 1, 200, 140, [(200, 140, 4, None, 0, 1, 0, 0)], 53)
xcf("no-layers.xcf", 3, False, 1, 20, 14, [], 54)


def matrix(order, cell, w, h, planes, seed, dims=None, flags=0, imaginary=None, name=b"M", compressed=False, frames=1):
    """One level 5 element; imaginary is the cell type of that part."""
    rnd = Random(seed)
    code = {1: "b", 2: "B", 3: "h", 4: "H", 5: "i", 6: "I", 7: "f", 9: "d", 12: "q", 13: "Q"}

    def samples(kind):
        n, c = w * h * planes * frames, code[kind]
        if c in "fd":
            return struct.pack(f"{order}{n}{c}", *[(rnd.below(4001) - 1500) / 37 for _ in range(n)])
        return noise(rnd, n * struct.calcsize("=" + c))

    classes = {1: 8, 2: 9, 3: 10, 4: 11, 5: 12, 6: 13, 7: 7, 9: 6, 12: 14, 13: 15}
    dims = dims or ([w, h] if planes == 1 and frames == 1 else [w, h, planes] + ([frames] if frames > 1 else []))
    out = struct.pack(order + "4I", 6, 8, flags << 8 | classes[cell], 0)
    out += struct.pack(f"{order}2I{len(dims)}I", 5, 4 * len(dims), *dims) + bytes(4 * (len(dims) % 2))
    if len(name) <= 4:
        out += struct.pack(order + "2H", 1, len(name)) + name.ljust(4, b"\0")
    else:
        out += struct.pack(order + "2H", 1, 0) + struct.pack(order + "I", len(name)) + name.ljust((len(name) + 7) // 8 * 8, b"\0")
    data = samples(cell)
    out += struct.pack(order + "2I", cell, len(data)) + data
    if imaginary:
        data = samples(imaginary)
        out += struct.pack(order + "2I", imaginary, len(data)) + data
    out += bytes(-len(out) % 8)
    out = struct.pack(order + "2I", 14, len(out)) + out
    if compressed:
        out = zlib.compress(out)
        out = struct.pack(order + "2I", 15, len(out)) + out
    return out


def mat(name, order, *elements):
    save(name, b"MATLAB 5.0 MAT-file, made by make-readonly.py".ljust(124), struct.pack(order + "H", 0x100), b"MI" if order == ">" else b"IM",
         *elements, bytes(8))


mat("cells.mat", "<", *[matrix("<", c, 9, 5, 1, 60 + c) for c in (1, 2, 3, 4, 5, 6, 7, 9, 12, 13)])
mat("cells-big.mat", ">", *[matrix(">", c, 7, 4, 1, 80 + c) for c in (3, 4, 6, 7, 9, 13)])
mat("rgb.mat", "<", matrix("<", 2, 9, 33, 3, 100), matrix("<", 9, 5, 4, 3, 101), matrix("<", 3, 5, 4, 3, 102), matrix("<", 2, 9, 7, 3, 103, frames=3))
mat("logical.mat", "<", matrix("<", 2, 9, 5, 1, 104, flags=2), matrix("<", 1, 9, 5, 3, 105, flags=2))
# Both parts have the same type: with double and single the original reads the second with the row size of the first.
mat("complex.mat", "<", matrix("<", 9, 9, 5, 1, 106, flags=8, imaginary=9), matrix("<", 7, 9, 5, 1, 107, flags=8, imaginary=7))
mat("complex-big.mat", ">", matrix(">", 9, 9, 5, 1, 109, flags=8, imaginary=9))
mat("compressed.mat", "<", matrix("<", 2, 33, 5, 1, 110, compressed=True), matrix("<", 9, 9, 5, 1, 111, compressed=True), matrix("<", 2, 9, 5, 3, 112))


def mat4(name, *elements):
    """(code, rows, columns, imaginary): the original takes the hundreds of the code for the type of the samples."""
    rnd, out = Random(120), b""
    for code, w, h, imaginary in elements:
        order, kind = ">" if code >= 1000 else "<", code // 100 % 10
        out += struct.pack("<I", code) + struct.pack(order + "4I", w, h, imaginary, 2) + b"M\0"
        n = w * h * (1 + imaginary)
        if kind < 2:
            out += struct.pack(f"{order}{n}{'df'[kind]}", *[rnd.below(100000) - 30000 for _ in range(n)])
        else:
            out += noise(rnd, n * (2 if kind < 4 else 1))
    save(name, out)


mat4("level4.mat", (0, 9, 5, 0), (100, 9, 5, 0), (200, 9, 5, 0), (300, 9, 5, 0), (400, 9, 5, 0), (500, 9, 5, 0), (1000, 3, 5, 0), (1400, 3, 5, 0))
mat4("level4-complex.mat", (0, 9, 5, 1), (100, 9, 5, 1))


# QuickDraw pictures: each op pads itself to a word.
def packbits(row, unit=1):
    """Literal runs of 5 and repeats, whatever suits the data."""
    out, i = b"", 0
    while i < len(row):
        n = unit
        while row[i:i + unit] == row[i + n:i + n + unit] and n < 128 * unit and i + n < len(row):
            n += unit
        if n > 2 * unit:
            out += bytes([257 - n // unit]) + row[i:i + unit]
        else:
            n = min(5 * unit, len(row) - i)
            out += bytes([n // unit - 1]) + row[i:i + n]
        i += n
    return out


def rect(x, y, w, h):
    return struct.pack(">4H", y, x, y + h, x + w)


def pixmap(bits, components, depth):
    return struct.pack(">HHIHHHHHHHHIII", 0, 0, 0, 90, 0, 75, 0, 16 if bits > 8 else 0, bits, components, depth, 0, 0, 0)


def pixels(code, w, h, bits, components, seed, target, colors=0, flags=0):
    rnd = Random(seed)
    row = (w * bits + 7) // 8 if bits <= 8 else 2 * w if bits == 16 else components * w
    out = struct.pack(">H", code)
    out += struct.pack(">IH", 0xFF, row | 0x8000) if code in (0x9A, 0x9B) else struct.pack(">H", row | (0x8000 if colors else 0))
    out += rect(0, 0, w, h)
    if colors or code in (0x9A, 0x9B):
        out += pixmap(bits, components, 5 if bits == 16 else min(bits, 8))
    if colors:
        out += struct.pack(">IHH", 0, flags, colors - 1)
        for i in range(colors):
            out += struct.pack(">4H", colors - 1 - i, *[rnd.below(65536) for _ in range(3)])
    out += rect(0, 0, w, h) + rect(*target) + bytes(2)
    if code & 1:
        out += struct.pack(">H", 10) + rect(0, 0, w, h)
    size = 0
    for _ in range(h):
        data = bytes((b if rnd.below(3) else 0x55) % (colors if bits == 8 else 256) for b in noise(rnd, row))
        data = data[:row // 2] + bytes([data[0], data[-1]]) * (row // 4) + data[row // 2 + row // 4 * 2:]
        if row >= 8 or code >= 0x9A:
            data = packbits(data, 2 if bits == 16 else 1)
            data = struct.pack(">H" if row > 250 else "B", len(data)) + data
        out += data
        size += len(data)
    return out + bytes(size % 2)


def pict(name, w, h, *ops, header=bytes(512)):
    save(name, header, struct.pack(">H", 0), rect(0, 0, w, h), b"\x00\x11\x02\xff\x0c\x00", bytes(24), *ops, b"\x00\xff")


END = struct.pack(">HH", 0x1F, 0) + bytes(4)
pict("indexed.pict", 40, 30, END, pixels(0x98, 21, 9, 8, 1, 130, (0, 0, 21, 9), 256), pixels(0x98, 21, 9, 4, 1, 131, (15, 12, 21, 9), 16, 0x8000),
     pixels(0x99, 33, 9, 2, 1, 132, (4, 20, 33, 9), 4), pixels(0x90, 9, 9, 1, 1, 133, (30, 1, 9, 9), 2))
pict("resized.pict", 90, 40, pixels(0x98, 21, 9, 8, 1, 134, (0, 0, 50, 20), 40), pixels(0x9A, 20, 9, 32, 3, 135, (50, 10, 30, 30)),
     pixels(0x9A, 20, 18, 32, 3, 136, (3, 22, 15, 7)))
pict("direct.pict", 60, 40, pixels(0x9A, 21, 9, 16, 3, 137, (0, 0, 21, 9)), pixels(0x9B, 21, 9, 32, 4, 138, (25, 0, 21, 9)),
     pixels(0x9A, 90, 9, 32, 3, 139, (5, 25, 90, 9)))
pict("bitmap.pict", 60, 40, pixels(0x90, 48, 9, 1, 1, 140, (0, 0, 48, 9)), pixels(0x98, 80, 9, 1, 1, 141, (0, 0, 48, 9)), pixels(0x98, 80, 9, 1, 1, 142, (0, 10, 80, 9), 2),
     header=b"PICT")
pict("ops.pict", 60, 40, struct.pack(">HH", 1, 10), rect(3, 4, 50, 30), struct.pack(">HHII", 0x12, 2, 0, 0), bytes(6), struct.pack(">H4H", 0x20, 1, 2, 3, 4),
     struct.pack(">HH", 0x70, 12), bytes(10), struct.pack(">H3H", 0x1B, 1, 2, 3), struct.pack(">HHHI", 0xA1, 0xE0, 4, 2), struct.pack(">HHHI", 0xA1, 100, 8, 2), bytes(4),
     struct.pack(">HH", 0x200, 0) + bytes(2), struct.pack(">HH", 0xD0, 4), bytes(4), pixels(0x9A, 21, 9, 16, 3, 143, (7, 8, 21, 9)))
save("version1.pict", bytes(514), rect(0, 0, 50, 20), b"\x11\x01", b"\x01", struct.pack(">H", 10), rect(0, 0, 40, 20),
     *[pixels(0x98, 21, 9, 8, 1, seed, (seed % 20, 5, 21, 9), 7)[1:].rstrip(b"\0") + bytes(1) for seed in (144, 155)], b"\xff")


def pes(name, colors, blocks):
    """Stitches as (dx, dy); far ones take 12 bits."""
    out = b"#PES0001" + struct.pack("<i", 20) + bytes(8) + bytes(48)
    out = out[:12].ljust(12 + 20 + 36, b"\0") + bytes([len(colors) - 1]) + bytes(colors)
    out += bytes(532 - len(colors) - 21)

    def number(v):
        return bytes([v & 0x7F]) if -64 <= v < 64 else bytes([0x80 | v >> 8 & 15, v & 255])

    for i, block in enumerate(blocks):
        if i:
            out += b"\xfe\xb0\x01"
        for dx, dy in block:
            out += number(dx) + number(dy)
    save(name, out, b"\xff\0")


pes("stitches.pes", [1, 5, 70, 13], [[(10, 10), (30, 0), (0, 25), (-70, 3), (9, -40)], [], [(20, 90), (5, 5), (-5, 5), (-5, -5), (5, -5)], [(100, -60)] + [(3, 9), (3, -8)] * 9])
