#!/usr/bin/env python3
"""Makes readonly/jbig-*.jbg with jbigkit (libjbig.so.0): orders and options that ImageMagick reads but never writes."""
import ctypes
import os
import struct

os.chdir(os.path.dirname(os.path.abspath(__file__)) + "/readonly")
lib = ctypes.CDLL("libjbig.so.0")
SINK = ctypes.CFUNCTYPE(None, ctypes.POINTER(ctypes.c_ubyte), ctypes.c_size_t, ctypes.c_void_p)
WIDTH, HEIGHT = 93, 61


def plane(kind):
    rows = b""
    for y in range(HEIGHT):
        v = 0
        for x in range(WIDTH):
            halftone = (x % 6 - 3) ** 2 + (y % 6 - 3) ** 2 < 2 + x // 9
            disc = (x - 40) ** 2 + (y - 30) ** 2 < 400
            v = v << 1 | [halftone, disc, halftone if y > 20 else disc, (x * 7919 + y * 104729 >> 3) % 3 == 0][kind]
        v <<= -WIDTH % 8
        rows += v.to_bytes((WIDTH + 7) // 8, "big")
    return rows


def encode(name, kinds, layers, order, options, stripe=0, reach=-1, edit=lambda b: b):
    out = bytearray()
    sink = SINK(lambda p, n, _: out.extend(p[:n]))
    state = ctypes.create_string_buffer(1 << 16)
    planes = [ctypes.create_string_buffer(plane(k), HEIGHT * ((WIDTH + 7) // 8)) for k in kinds]
    pointers = (ctypes.c_void_p * len(planes))(*[ctypes.addressof(p) for p in planes])
    lib.jbg_enc_init(state, ctypes.c_ulong(WIDTH), ctypes.c_ulong(HEIGHT), len(planes), pointers, sink, None)
    lib.jbg_enc_layers(state, layers)
    lib.jbg_enc_options(state, order, options, ctypes.c_ulong(stripe), reach, -1)
    lib.jbg_enc_out(state)
    lib.jbg_enc_free(state)
    with open(f"jbig-{name}.jbg", "wb") as f:
        f.write(edit(bytes(out)))


ILEAVE, SMID, SEQ = 2, 1, 4
TWO, VLENGTH, TPD, TPB, DP = 0x40, 0x20, 0x10, 8, 4
encode("order-pds", (0, 1), 2, 0, TPD | TPB | DP)
encode("order-dps", (2, 1), 2, ILEAVE, TPD | TPB | DP)
encode("order-dsp", (1, 3, 0), 2, ILEAVE | SMID, TPD | TPB | DP)
encode("order-spd", (0, 1), 2, SEQ, TPD | TPB | DP)
encode("order-psd", (2, 1), 2, SEQ | SMID, TPD | TPB | DP)
encode("order-sdp", (0, 1), 2, SEQ | ILEAVE, TPD | TPB | DP)
encode("plain", (0,), 0, ILEAVE | SMID, 0, HEIGHT)
encode("two-lines", (0,), 0, ILEAVE | SMID, TWO | TPB, 40, 20)
encode("two-lines-layers", (0,), 2, ILEAVE | SMID, TWO, 8, 60)
encode("template", (0,), 1, ILEAVE | SMID, TPB, 30, 100)
encode("reset", (2,), 2, ILEAVE | SMID, TPD | TPB | DP | 0x200, 4)
encode("reset-sequential", (2,), 1, SEQ | ILEAVE, TPB | DP | TWO | 0x200, 6)


def comment(b):
    return b[:20] + b"\xff\x07" + struct.pack(">I", 5) + b"hi\xff\x02!" + b[20:]



def announced(b):
    """The height is not known at first: the new length comes before the last stripe."""
    last = b.rindex(b"\xff\x02", 0, -2) + 2
    return b[:8] + b"\xff" * 4 + b[12:last] + b"\xff\x05" + struct.pack(">I", HEIGHT) + b[last:]


def shorter(b):
    """The new length lies inside the last stripe."""
    return b + b"\xff\x05" + struct.pack(">I", HEIGHT - 4)


encode("comment", (1,), 1, ILEAVE | SMID, TPD | TPB | DP, edit=comment)
encode("shorter", (2,), 0, ILEAVE | SMID, TPB | VLENGTH, 30, edit=shorter)
encode("length", (2,), 0, ILEAVE | SMID, TPB | VLENGTH, 70, edit=shorter)
# A private table for deterministic prediction that predicts nothing.
encode("private", (1,), 2, ILEAVE | SMID, TPD | TPB, edit=lambda b: b[:19] + bytes([b[19] | DP | 2]) + b"\xaa" * 1728 + b[20:])
encode("trailing", (1,), 1, ILEAVE | SMID, TPD | TPB | DP, edit=lambda b: b + b"\n\0garbage")
encode("announced", (2,), 1, ILEAVE | SMID, TPD | TPB | DP | VLENGTH, 10, edit=announced)


def tiff(photometric, order=1):
    """A TIFF file with a JBIG strip in place of the bare data. For libtiff, FillOrder has the opposite meaning in these."""
    def edit(b):
        if order == 1:
            b = bytes(int(f"{v:08b}"[::-1], 2) for v in b)
        tags = [(256, 3, WIDTH), (257, 3, HEIGHT), (258, 3, 1), (259, 3, 34661), (262, 3, photometric), (266, 3, order), (273, 4, 8), (277, 3, 1), (278, 3, HEIGHT), (279, 4, len(b))]
        directory = struct.pack("<H", len(tags)) + b"".join(struct.pack("<HHII", t, k, 1, v) for t, k, v in tags) + bytes(4)
        return b"II*\0" + struct.pack("<I", 8 + len(b) + len(b) % 2) + b + bytes(len(b) % 2) + directory
    return edit


for name, arguments in (("tiff-white", (0,)), ("tiff-black", (1,)), ("tiff-lsb", (0, 2))):
    encode(name, (2,), 0, ILEAVE | SMID, TPD | TPB | DP, edit=tiff(*arguments))
    os.replace(f"jbig-{name}.jbg", f"jbig-{name}.tif")
