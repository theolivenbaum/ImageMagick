#!/usr/bin/env python3
"""Makes the multi-picture files in jpeg/ and JPEG files of processes that libjpeg-turbo 2.1 refuses.

Usage: make-mpo.py PATH-OF-MAGICK (the original, makes the single pictures)"""
import os, struct, subprocess, sys

here = os.path.join(os.path.dirname(os.path.abspath(__file__)), "jpeg")


def jpeg(size, *options):
    a = [sys.argv[1], "-size", size, "plasma:tomato-steelblue", *options, "jpeg:-"]
    return subprocess.run(a, check=True, stdout=subprocess.PIPE).stdout


def segment(marker, data):
    return struct.pack(">BBH", 0xFF, marker, len(data) + 2) + data


def mpf(sizes):
    """The index IFD of CIPA DC-007: version, number of pictures, 16 bytes for each."""
    entries = b"".join(struct.pack(">IIIHH", 0x030000 if i == 0 else 0x020002, s, 0, 0, 0) for i, s in enumerate(sizes))
    ifd = struct.pack(">H", 3) + struct.pack(">HHI4s", 0xB000, 7, 4, b"0100") + struct.pack(">HHII", 0xB001, 4, 1, len(sizes)) \
        + struct.pack(">HHII", 0xB002, 7, len(entries), 8 + 2 + 36 + 4) + struct.pack(">I", 0)
    return b"MPF\0MM\0*\0\0\0\x08" + ifd + entries


def insert(data, *segments):
    """After SOI and APP0."""
    at = 4 + struct.unpack(">H", data[4:6])[0] if data[2:4] == b"\xff\xe0" else 2
    return data[:at] + b"".join(segments) + data[at:]


def save(name, data):
    with open(os.path.join(here, name), "wb") as f:
        f.write(data)


a, b, c = jpeg("61x43", "-seed", "1"), jpeg("61x43", "-seed", "2", "-colorspace", "gray"), jpeg("33x20", "-seed", "3", "-interlace", "JPEG")
index = segment(0xE2, mpf([len(a), len(b), len(c)]))
# Fill bytes between the pictures, one of which pretends to start a signature.
save("three.mpo", insert(a, index) + b"\0\xff\xff\xd8\0" + b + b"\xff" + insert(c, segment(0xE1, b"Exif\0\0")))
save("no-index.mpo", a + b)
save("exif-second.mpo", insert(a, index) + b"\xff\xd8" + segment(0xE1, b"Exif\0\0II*\0\x08\0\0\0\0\0") + b[2:])
save("other-second.mpo", insert(a, index) + b"\xff\xd8" + segment(0xE3, b"Meta") + b[2:] + c)
sof = a.index(b"\xff\xc0")
save("12-bit.jpg", a[:sof] + b"\xff\xc1" + a[sof + 2:sof + 4] + b"\x0c" + a[sof + 5:])
save("lossless.jpg", a[:sof] + b"\xff\xc3" + a[sof + 2:])
save("g3fax.jpg", insert(a, segment(0xED, b"Photoshop 3.0\0G3FAX\0\0\0\0\0\0\0\0")))
