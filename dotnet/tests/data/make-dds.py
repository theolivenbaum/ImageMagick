"""Writes small DDS files of the kinds that the original can only read. Random blocks reach every mode of BC5 and BC7."""
import os, random, struct
random.seed(5)
out = os.path.join(os.path.dirname(os.path.abspath(__file__)), "dds")

def dds(name, w, h, data, flags, code=b"\0\0\0\0", bits=0, masks=(0, 0, 0, 0), caps=0x1000, caps2=0, mips=0, depth=0, dxgi=None):
    head = struct.pack("<4s7I44x", b"DDS ", 124, 0x1007, h, w, 0, depth, mips)
    head += struct.pack("<2I4s5I", 32, flags, code, bits, *masks) + struct.pack("<5I", caps, caps2, 0, 0, 0)
    if dxgi: head += struct.pack("<5I", dxgi, 3, 0, 1, 0)
    open(os.path.join(out, name + ".dds"), "wb").write(head + data)

def rnd(n): return bytes(random.getrandbits(8) for _ in range(n))
def blocks(w, h, size): return rnd((w + 3) // 4 * ((h + 3) // 4) * size)

def bc7(w, h):
    r = b""
    for i in range((w + 3) // 4 * ((h + 3) // 4)):
        b = bytearray(rnd(16)); m = i % 9
        b[0] = 0 if m == 8 else (b[0] >> m | 1) << m & 255
        r += bytes(b)
    return r

dds("dxt1", 23, 18, blocks(23, 18, 8), 4, b"DXT1")
dds("dxt3", 23, 18, blocks(23, 18, 16), 4, b"DXT3")
dds("dxt5", 23, 18, blocks(23, 18, 16), 4, b"DXT5")
dds("ati2", 23, 18, blocks(23, 18, 16), 4, b"ATI2")
dds("bc7", 61, 50, bc7(61, 50), 4, b"DX10", dxgi=98)
for n, f, s in (("r8", 61, 1), ("b5g6r5", 85, 2), ("b5g5r5a1", 86, 2), ("b8g8r8a8", 87, 4), ("b8g8r8x8", 93, 4), ("r8g8b8a8", 29, 4), ("r10g10b10a2", 24, 4)):
    dds(n, 13, 7, rnd(13 * 7 * s), 4, b"DX10", dxgi=f)
dds("rgb565", 13, 7, rnd(182), 0x40, bits=16, masks=(0xf800, 0x7e0, 0x1f, 0))
dds("rgba4444", 13, 7, rnd(182), 0x41, bits=16, masks=(0xf00, 0xf0, 0xf, 0xf000))
dds("la88", 13, 7, rnd(182), 0x20001, bits=16, masks=(0xff, 0, 0, 0xff00))
dds("l8", 13, 7, rnd(91), 0x20000, bits=8, masks=(0xff, 0, 0, 0))
dds("a8", 13, 7, rnd(91), 2, bits=8, masks=(0, 0, 0, 0xff))
dds("rgb888", 13, 7, rnd(273), 0x40, bits=24, masks=(0xff, 0xff00, 0xff0000, 0))
dds("xrgb", 13, 7, rnd(364), 0x40, bits=32, masks=(0xff0000, 0xff00, 0xff, 0))
dds("rgba", 13, 7, rnd(364), 0x41, bits=32, masks=(0xff, 0xff00, 0xff0000, 0xff000000))
dds("cube", 8, 8, rnd(6 * (32 + 8 + 8 + 8)), 4, b"DXT1", caps=0x401008, caps2=0xfe00, mips=4)
dds("volume", 8, 4, rnd(5 * 32), 4, b"DXT5", caps2=0x200000, depth=5)
