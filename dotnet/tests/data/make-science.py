"""Writes VICAR, FITS and VIFF files with the sample types that the original never writes itself."""
import math
import os
import struct

FOLDER = os.path.join(os.path.dirname(os.path.abspath(__file__)), "science")
W, H = 13, 9
VALUES = [math.sin(x * 0.4) * math.cos(y * 0.5) for y in range(H) for x in range(W)]


def save(name, data):
    with open(os.path.join(FOLDER, name), "wb") as f:
        f.write(data)


def pack(kind, order, values):
    return struct.pack(f"{order}{len(values)}{kind}", *values)


def ints(bits, signed=True):
    top = 2 ** (bits - 1) - 1
    return [int(v * top) if signed else int((v + 1) / 2 * 255) for v in VALUES]


def vicar(name, form, data, extra=""):
    label = f"LBLSIZE=512 FORMAT='{form}' TYPE='IMAGE' {extra} NL={H} NS={W} NB=1"
    save(name, label.ljust(512).encode() + data)


vicar("byte.vicar", "BYTE", bytes(ints(8, False)))
vicar("half-low.vicar", "HALF", pack("h", "<", ints(16)), "INTFMT='LOW'")
vicar("full-high.vicar", "FULL", pack("i", ">", ints(32)), "INTFMT='HIGH'")
vicar("real.vicar", "REAL", pack("f", "<", VALUES), "REALFMT='RIEEE' HISTORY=(a b c)")
vicar("doub.vicar", "DOUB", pack("d", ">", VALUES), "REALFMT='IEEE' NAME=\"x y\"")


def fits(name, bitpix, data, planes=1, extra=()):
    records = ["SIMPLE  =                    T", f"BITPIX  = {bitpix:20}", f"NAXIS   = {3 if planes > 1 else 2:20}",
               f"NAXIS1  = {W:20}", f"NAXIS2  = {H:20}"]
    if planes > 1:
        records.append(f"NAXIS3  = {planes:20}")
    records += list(extra) + ["COMMENT first part", "COMMENT second part", "END"]
    header = "".join(r.ljust(80) for r in records)
    header = header.ljust((len(header) + 2879) // 2880 * 2880).encode()
    return header + data + bytes(-len(data) % 2880)


save("i16.fits", fits("", 16, pack("h", ">", ints(16)), extra=["BZERO   =              32768.0", "BSCALE  =                  1.0"]))
save("i32-scaled.fits", fits("", 32, pack("i", ">", ints(32)), extra=["BZERO   =              2.147E9", "BSCALE  = 0.75 / comment"]))
save("i64.fits", fits("", 64, pack("q", ">", ints(64))))
save("f32-planes.fits", fits("", -32, pack("f", ">", VALUES + [2 * v for v in VALUES] + [-v for v in VALUES]), planes=3))
save("f64-range.fits", fits("", -64, pack("d", ">", VALUES), extra=["DATAMIN = -1.5", "DATAMAX = 2.5"]))
save("f64-little.fits", fits("", -64, pack("d", "<", VALUES), extra=["XENDIAN = 'SMALL'"]))
save("i16-little-two.fits", fits("", 16, pack("h", "<", ints(16)), extra=["XENDIAN = 'SMALL'"]) + fits("", 8, bytes(ints(8, False))))


def viff(name, kind, data, bands=1, order=">", bits=1, scheme=0, map_type=0, map_rows=0, map_columns=0, model=0):
    header = bytes([0xab, 1, 1, 3, 2 if order == ">" else 8, 0, 0, 0]) + b"a comment".ljust(512, b"\0")
    header += struct.pack(order + "21I", W, H, 0, 0xffffffff, 0xffffffff, bits, bits, 1, 0, 1, bands, kind, 0, scheme, map_type,
                          map_rows, map_columns, 0, 1, 0, model)
    save(name, header.ljust(1024, b"\0") + data)


row = (W + 7) // 8
viff("bit.viff", 0, bytes((i * 37) & 255 for i in range(row * H)))
viff("i16.viff", 2, pack("h", ">", ints(16)))
viff("i32.viff", 4, pack("i", "<", ints(32)), order="<")
viff("f32.viff", 5, pack("f", ">", VALUES), bits=16)
viff("f64-rgb.viff", 9, pack("d", ">", [v * 1e-4 for v in VALUES] + VALUES + [-v for v in VALUES]), bands=3, model=15)
MAP = [i * 12 for i in range(21)]
viff("i16-map.viff", 2, pack("f", ">", MAP) + pack("h", ">", [i % 9 for i in range(W * H)]), scheme=1, map_type=5, map_rows=3, map_columns=7)
viff("shared-map.viff", 1, pack("h", ">", MAP[:20]) + bytes(i % 20 for i in range(W * H)), scheme=3, map_type=2, map_rows=1, map_columns=20)
