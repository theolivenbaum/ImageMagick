#!/usr/bin/env python3
"""Makes tiff-tags/lzma-*.tif: LZMA in TIFF with every filter, check and layout of .xz files, and with damage. Needs the xz program."""
import os, random, runpy, struct, subprocess

tiff = runpy.run_path(os.path.join(os.path.dirname(os.path.abspath(__file__)), "make-tiff-tags.py"))["tiff"]
R = random.Random(5)
WIDTH, HEIGHT = 32, 24


def xz(data, *options, check="crc32"):
    return subprocess.run(["xz", "-T1", "-c", "--check=" + check, *options, "--lzma2=preset=1"], input=data, capture_output=True, check=True).stdout


def code(kind):
    """Something like machine code, with many jumps."""
    b = bytearray()
    while len(b) < WIDTH * HEIGHT:
        n = R.randrange(1 << 32)
        if kind == "x86": b += bytes(R.choice([0xE8, 0xE9, 0, 0xFF, 0xE8, R.randrange(256)]) for _ in range(5))
        elif kind == "powerpc": b += struct.pack(">I", R.choice([0x48000001 | n & 0x3FFFFFC, n]))
        elif kind == "arm": b += struct.pack("<I", R.choice([0xEB000000 | n & 0xFFFFFF, n]))
        elif kind == "armthumb": b += struct.pack("<HH", 0xF000 | n & 2047, 0xF800 | n >> 21) if n & 0x1000 else struct.pack("<H", n >> 16)
        elif kind == "sparc": b += struct.pack(">I", R.choice([0x40000000 | n & 0x3FFFFF, 0x7FC00000 | n & 0x3FFFFF, n]))
        elif kind == "arm64": b += struct.pack("<I", R.choice([0x94000000 | n & 0x3FFFFFF, 0x90000000 | n & 0x6007FFFF, 0x90E00000 | n & 0x607FFFFF, n]))
        else:
            v = R.randrange(1 << 128)
            for p in (5, 46, 87):
                if R.random() < .7: v = v & ~(0xF << p + 37 | 7 << p + 9) | 5 << p + 37
            b += (v & ~31 | R.choice([16, 17, 18, 19, 22, 23, 24, 28, 29, 3])).to_bytes(16, "little")
    return bytes(b[:WIDTH * HEIGHT])


def image(name, strip, **change):
    tiff("lzma-" + name, {259: (3, [34925]), **change.pop("change", {})}, [strip], width=WIDTH, height=change.get("height", HEIGHT))


for kind in ("x86", "powerpc", "ia64", "arm", "armthumb", "sparc", "arm64"):
    image(kind, xz(code(kind), "--" + kind))
image("x86-start", xz(code("x86"), "--x86=start=70001"))
image("ia64-start", xz(code("ia64"), "--ia64=start=4096", "--delta=dist=3"))
image("three-filters", xz(code("x86"), "--arm", "--delta=dist=7", "--x86"))
image("x86-part", xz(code("x86"), "--x86"), height=HEIGHT - 5)
picture = bytes(x * y >> 1 & 255 for y in range(HEIGHT) for x in range(WIDTH))
half = len(picture) // 2


def damage(data, at, bits=4):
    b = bytearray(data)
    b[at] ^= bits
    return bytes(b)


for check in ("none", "crc32", "crc64", "sha256"):
    good = xz(picture, check=check)
    image(check, good)
    # The check is the last thing of the only block, and the index has 8 bytes before the footer.
    image(check + "-bad", damage(good, len(good) - 12 - 12 - 1))
good = xz(picture, check="crc64")
image("bad-magic", damage(good, 1))
image("bad-flags", damage(good, 9))
image("bad-header", damage(good, 14))
image("bad-data", damage(good, 60))
image("bad-index", damage(good, -14))
image("bad-footer", damage(good, -1))
image("cut", good[:len(good) // 2])
image("cut-check", good[:-26])
image("longer", xz(picture + b"abc", check="crc64"))
image("two-streams", xz(picture[:half]) + xz(picture[half:]))
blocks = subprocess.run(["xz", "-T2", "-c", "--check=sha256", "--block-size=300", "-1"], input=picture, capture_output=True, check=True).stdout
image("blocks", blocks)
image("blocks-bad", damage(blocks, len(blocks) // 2))
