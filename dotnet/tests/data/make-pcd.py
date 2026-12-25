"""Makes levels.pcd: smooth pictures up to 768x512 and a few rows of detail for the two larger sizes."""
import os
import struct

SECTOR = 0x800
CODES = [("0", 0), ("10", 3), ("110", 253), ("1110", 40), ("11110", 200), ("111110", 255)]


def base(width, height):
    out = bytearray()
    for y in range(0, height, 2):
        for r in (y, y + 1):
            out += bytes(((x >> 5) * 9 + (r >> 5) * 5) & 255 for x in range(width))
        out += bytes(100 + (y >> 5) + (x >> 5) for x in range(width // 2))
        out += bytes(180 - (y >> 5) - (x >> 4) for x in range(width // 2))
    return bytes(out)


def detail(columns, rows, chroma):
    table = bytes([len(CODES) - 1]) + b"".join(
        struct.pack(">BHB", len(c) - 1, int(c, 2) << (16 - len(c)), key) for c, key in CODES)
    data = 3 * table + bytes(7) + b"\xff" * 5
    bits = ""
    for plane, row in [(p, r) for p, r in [(0, 0), (0, 1), (2, 0), (3, 2), (0, 8), (0, rows - 1), (2, rows - 2), (3, rows - 2)] if chroma or p < 3]:
        bits += "1" * 23 + "0" + f"{plane:02b}{row:013b}0"
        for x in range(columns if plane == 0 else columns // 2):
            bits += CODES[(x * x // 97 + row) % 23 % len(CODES)][0]
    bits += "1" * 23 + "0" + f"00{rows:013b}0"
    bits += "0" * (-len(bits) % 8)
    data += int(bits, 2).to_bytes(len(bits) // 8, "big")
    return data + bytes(8)


def pad(data, sectors):
    return data + bytes(sectors * SECTOR - len(data))


header = bytearray(3 * SECTOR)
header[:32] = b"\xff" * 32
header[SECTOR:SECTOR + 7] = b"PCD_IPI"
parts = pad(bytes(header), 4) + pad(base(192, 128), 19) + pad(base(384, 256), 73) + base(768, 512) + bytes(4 * SECTOR)
first = detail(1536, 1024, False)
parts += pad(first, (len(first) + SECTOR - 1) // SECTOR + 12)
second = detail(3072, 2048, True)
parts += pad(second, (len(second) + SECTOR - 1) // SECTOR + 1)
with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "levels.pcd"), "wb") as f:
    f.write(parts)
