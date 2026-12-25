"""Writes data/cut: Dr. Halo pictures with and without their palettes."""
import os
import struct

HERE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "cut")


def row(values):
    """One row, stored as it is, in pieces of at most 127 bytes."""
    out = b""
    for i in range(0, len(values), 100):
        piece = values[i:i + 100]
        out += bytes([len(piece)]) + bytes(piece)
    out += b"\0"
    return struct.pack("<H", len(out)) + out


def picture(width, height, top):
    return struct.pack("<HHH", width, height, 0) + b"".join(row([(x * 7 + y * 3) % top for x in range(width)]) for y in range(height))


def palette(count, highest, value):
    out = b"AH" + struct.pack("<HHBBHHHHHH", 0xE3, 0, 10, 0, 0, 0, count - 1, *highest) + b"Dr. Halo\0".ljust(20, b"\0")
    for i in range(count):
        if len(out) % 512 > 506:
            out = out.ljust((len(out) // 512 + 1) * 512, b"\0")
        out += struct.pack("<HHH", *value(i))
    return out


def write(name, data):
    with open(os.path.join(HERE, name), "wb") as f:
        f.write(data)


os.makedirs(HERE, exist_ok=True)
full = palette(256, (255, 255, 255), lambda i: (i, 255 - i, i * 5 % 256))
write("upper.cut", picture(61, 23, 256))
write("upper.PAL", full)
write("lower.cut", picture(61, 23, 256))
write("lower.pal", palette(256, (63, 31, 1000), lambda i: (i // 4, i // 8, i * 3)))
write("wide.cut", picture(31, 9, 256))
write("wide.PAL", palette(256, (65535, 0, 65535), lambda i: (i * 257, i * 200, 65535 - i)))
write("few.cut", picture(31, 9, 12))
write("few.PAL", palette(16, (255, 255, 255), lambda i: (i * 16, 0, 255 - i * 16)))
write("beyond.cut", picture(31, 9, 40))
write("beyond.PAL", palette(16, (255, 255, 255), lambda i: (i * 16, 9, 255 - i * 16)))
write("many.cut", picture(31, 9, 256))
write("many.PAL", palette(700, (255, 255, 255), lambda i: (i % 256, i // 3, 7)))
write("high.cut", picture(31, 9, 256))
write("high.PAL", palette(256, (100, 100, 100), lambda i: (i, i * 9, 100)))
write("wrong.cut", picture(31, 9, 256))
write("wrong.PAL", b"XX" + full[2:])
write("one.cut", picture(31, 9, 256))
write("one.PAL", palette(1, (255, 255, 255), lambda i: (1, 2, 3)))
write("short.cut", picture(31, 9, 256))
write("short.PAL", full[:300])
write("header.cut", picture(31, 9, 256))
write("header.PAL", full[:30])
write("empty.cut", picture(31, 9, 256))
write("empty.PAL", b"")
write("binary.cut", picture(31, 9, 2))
write("bare.cut", picture(31, 9, 256))
write("bare", full)
write("gray.cut", picture(31, 9, 256))
write("gray.PAL", palette(256, (255, 255, 255), lambda i: (i, i, i)))
