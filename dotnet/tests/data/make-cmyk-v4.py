#!/usr/bin/env python3
"""Writes tests/profiles/cmyk-v4.icc: a small output profile of version 4 for CMYK, with a black that is not quite black."""
import os
import struct

GRID_IN, GRID_OUT = 3, 5


def lab(l, a, b):
    """The encoding of lut16Type, where 0xff00 is 100."""
    clamp = lambda v: max(0, min(65535, round(v)))
    return [clamp(l * 652.8), clamp((a + 128) * 256), clamp((b + 128) * 256)]


def paper(c, m, y, k):
    light = 96 * (1 - 0.35 * c) * (1 - 0.45 * m) * (1 - 0.08 * y) * (1 - 0.8 * k)
    light = 9 + light * 0.9
    scale = 1 - 0.9 * k
    return lab(light, (-35 * c + 70 * m - 5 * y) * scale, (-45 * c - 3 * m + 85 * y) * scale)


def ink(l, a, b):
    """A rough inverse; nothing needs it to be exact."""
    k = max(0.0, 1 - l / 60) ** 1.5
    c, m, y = 1 - l / 100 - a / 120, 1 - l / 100 + a / 120 - b / 400, 1 - l / 100 + b / 110
    return [round(65535 * max(0.0, min(1.0, v))) for v in (c, m, y, k)]


def lut16(inputs, outputs, grid, nodes):
    head = struct.pack(">4s4xBBBx9i2H", b"mft2", inputs, outputs, grid, *[v << 16 for v in (1, 0, 0, 0, 1, 0, 0, 0, 1)], 2, 2)
    ramp = struct.pack(">2H", 0, 65535)
    return head + ramp * inputs + struct.pack(f">{len(nodes)}H", *nodes) + ramp * outputs


def text(s):
    return struct.pack(">4s4xII2s2sII", b"mluc", 1, 12, b"en", b"US", 2 * len(s), 28) + s.encode("utf-16-be")


a2b, b2a, n, o = [], [], GRID_IN - 1, GRID_OUT - 1
for c in range(GRID_IN):
    for m in range(GRID_IN):
        for y in range(GRID_IN):
            for k in range(GRID_IN):
                a2b += paper(c / n, m / n, y / n, k / n)
for l in range(GRID_OUT):
    for a in range(GRID_OUT):
        for b in range(GRID_OUT):
            b2a += ink(l / o * 100.39, a / o * 255.996 - 128, b / o * 255.996 - 128)
to_lab, from_lab = lut16(4, 3, GRID_IN, a2b), lut16(3, 4, GRID_OUT, b2a)
white = struct.pack(">4s4x3i", b"XYZ ", 63190, 65536, 54061)
tags = [(b"desc", text("CMYK, version 4")), (b"cprt", text("Public domain")), (b"wtpt", white)]
tags += [(name, to_lab) for name in (b"A2B0", b"A2B1")] + [(name, from_lab) for name in (b"B2A0", b"B2A1")]
table, body, where = b"", b"", {}
start = 132 + 12 * len(tags)
for name, data in tags:
    if data not in where:
        body += bytes(-len(body) % 4)
        where[data] = start + len(body)
        body += data
    table += struct.pack(">4sII", name, where[data], len(data))
size = start + len(body)
header = struct.pack(">I4xI4s4s4s12x4s24xI3i48x", size, 0x04200000, b"prtr", b"CMYK", b"Lab ", b"acsp", 1, 63190, 65536, 54061)
assert len(header) == 128
path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "profiles", "cmyk-v4.icc")
with open(path, "wb") as file:
    file.write(header + struct.pack(">I", len(tags)) + table + body)
