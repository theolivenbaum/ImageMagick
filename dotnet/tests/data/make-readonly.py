"""Writes files in formats that the original reads but cannot write: MacPaint, PIX, TIM, SCR, RLA, RLE, CUT, IPL."""
import os
import struct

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
