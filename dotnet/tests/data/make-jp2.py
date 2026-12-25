#!/usr/bin/env python3
"""Makes jp2/ht-*.j2k: HTJ2K codestreams (ISO/IEC 15444-15) whose code blocks hold random bytes.

There is no free encoder for them, and random bytes reach every branch of the block decoder anyway: what they decode to
is arbitrary, but fixed. Each file is kept only if the original (path of magick as the first argument) decodes it.
The other files of jp2/ come from make-jp2.sh."""
import os, random, struct, subprocess, sys

MAGICK, OUT = sys.argv[1], os.path.join(os.path.dirname(os.path.abspath(__file__)), "jp2")


class Bits:
    """Packet header bits, with a stuffed zero after FF."""
    def __init__(self): self.out, self.cur, self.left = bytearray(), 0, 8
    def bit(self, b):
        self.left -= 1
        self.cur |= b << self.left
        if self.left == 0:
            self.out.append(self.cur)
            self.left = 7 if self.cur == 0xFF else 8
            self.cur = 0
    def put(self, v, n):
        for i in reversed(range(n)): self.bit(v >> i & 1)
    def done(self):
        if self.left < 8 or (self.out and self.out[-1] == 0xFF):
            self.out.append(self.cur)
        return bytes(self.out)


def block(rnd, size, passes, suffix):
    body = bytearray(rnd.randrange(256) if rnd.random() < .7 else rnd.choice((0, 0xFF, 0x7F)) for _ in range(size))
    body[-1], body[-2] = suffix >> 4, body[-2] & 0xF0 | suffix & 15
    refine = bytes(rnd.randrange(256) for _ in range(passes and rnd.randrange(2, 60)))
    return bytes(body), refine


def make(seed, w, h, passes, reversible, causal):
    """One component, no decomposition, one precinct, one tile; blocks of 32 by 32."""
    rnd = random.Random(seed)
    cols, rows = (w + 31) // 32, (h + 31) // 32
    assert cols <= 2 and rows == 1
    d = b"\xff\x4f\xff\x51" + struct.pack(">HHIIIIIIIIH3B", 41, 0x4000, w, h, 0, 0, w, h, 0, 0, 1, 15, 1, 1)
    d += b"\xff\x50" + struct.pack(">HIH", 8, 0x00020000, 0)
    d += b"\xff\x52" + struct.pack(">HBBHB5B", 12, 0, 0, 1, 0, 0, 3, 3, 0x40 | (8 if causal else 0), 1 if reversible else 0)
    d += b"\xff\x5c" + (struct.pack(">HBB", 4, 0x40, 26 << 3) if reversible else struct.pack(">HBH", 5, 0x42, 26 << 11 | 100))
    bits, data = Bits(), b""
    bits.bit(1)
    for i in range(cols):
        zero = rnd.randrange(16, 27)
        size = rnd.randrange(30, 900)
        first, second = block(rnd, size, passes, rnd.randrange(4, min(size, 400)))
        # Inclusion and zero bit planes are tag trees of one or two leaves with a common parent of value 0.
        if cols == 1 or i == 0: bits.bit(1)
        if cols == 2: bits.bit(1)
        if cols == 2 and i == 0: bits.bit(1)
        for _ in range(zero): bits.bit(0)
        bits.bit(1)
        bits.put(*{0: (0, 1), 1: (2, 2), 2: (12, 4)}[passes])
        lengths = [len(first)] + ([len(second)] if passes else [])
        extra = [0, passes - 1 if passes else 0]
        need = max(max(n.bit_length() - e for n, e in zip(lengths, extra)), 3)
        for _ in range(need - 3): bits.bit(1)
        bits.bit(0)
        for n, e in zip(lengths, extra): bits.put(n, need + e)
        data += first + second
    packet = bits.done() + data
    d += b"\xff\x90" + struct.pack(">HHIBB", 10, 0, 14 + len(packet), 0, 1) + b"\xff\x93" + packet + b"\xff\xd9"
    return d


def decoded(path):
    r = subprocess.run([MAGICK, path, "-depth", "16", "gray:-"], capture_output=True)
    return r.stdout if r.returncode == 0 and not r.stderr else b""


seed = 1
for name, w, h, passes, reversible, causal in (
        ("cleanup", 32, 32, 0, True, False), ("cleanup2", 57, 29, 0, True, False), ("sigprop", 32, 31, 1, True, False),
        ("magref", 63, 32, 2, True, False), ("causal", 32, 32, 2, True, True), ("real", 61, 30, 2, False, False)):
    path, kept = os.path.join(OUT, f"ht-{name}.j2k"), 0
    for seed in range(seed + 1, seed + 20000):
        with open(path, "wb") as f: f.write(make(seed, w, h, passes, reversible, causal))
        if len(set(decoded(path))) > 40: break
    else: sys.exit("no usable seed for " + name)
    print(name, seed, flush=True)
