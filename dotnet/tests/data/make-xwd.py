"""Makes the window dumps of tests/data/xwd: all layouts of pixels that XGetPixel() knows, and damaged headers."""
import os, struct, sys

W, H = 37, 11
folder = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'xwd')
os.makedirs(folder, exist_ok=True)


def write(name, visual, fmt, depth, bpp, *, order=1, unit=32, bits=1, pad=32, masks=(0, 0, 0), colors=0, flags=7, xoff=0, row=None,
          comment=b'made by make-xwd.py\0', width=W, height=H, entries=None, version=7, cut=0, zero_row=False, seed=1):
    span = width * bpp if fmt == 2 else width + xoff
    line = max((span + pad - 1) // pad * (pad // 8), (span + unit - 1) // unit * (unit // 8) if fmt != 2 else 0) if row is None else row
    header = [100 + len(comment), version, fmt, depth, width, height, xoff, order, unit, bits, pad, bpp, 0 if zero_row else line, visual, *masks,
              8, colors or 256 if entries is None else entries, colors, width, height, 0, 0, 0]
    data = struct.pack('>25I', *header) + comment
    for i in range(colors):
        data += struct.pack('>I3HBB', i, i * 65535 // max(colors - 1, 1), i * 40503 & 65535, 65535 - i * 7919 % 65536, flags, 0)
    count = line * height * (1 if fmt == 2 else depth)
    state = seed
    body = bytearray()
    for i in range(count):
        state = (state * 1103515245 + 12345) & 0x7fffffff
        body.append(state >> 16 & 255)
    data += bytes(body)
    with open(os.path.join(folder, name + '.xwd'), 'wb') as f:
        f.write(data[:len(data) - cut])


rgb = (0xff0000, 0xff00, 0xff)
for order in 0, 1:
    write(f'z32-{order}', 4, 2, 24, 32, order=order, masks=rgb)
    write(f'z24-{order}', 4, 2, 24, 24, order=order, masks=rgb)
    write(f'z16-{order}', 4, 2, 16, 16, order=order, masks=(0xf800, 0x7e0, 0x1f))
    write(f'z4-{order}', 3, 2, 4, 4, order=order, colors=16)
    for bits in 0, 1:
        write(f'bits-{order}{bits}', 0, 0, 1, 1, order=order, bits=bits, unit=32, colors=2, xoff=5)
        write(f'bits16-{order}{bits}', 0, 2, 1, 1, order=order, bits=bits, unit=16, pad=16, colors=2)
        write(f'planes-{order}{bits}', 3, 1, 5, 8, order=order, bits=bits, unit=16, colors=32, xoff=3)
write('z32-10', 4, 2, 30, 32, masks=(0x3ff00000, 0xffc00, 0x3ff))
write('z32-bgr', 4, 2, 32, 32, masks=(0xff, 0xff00, 0xff000000))
write('z32-gap', 4, 2, 24, 32, masks=(0xf0f000, 0, 0xff))
write('z16-15', 4, 2, 15, 16, masks=(0x7c00, 0x3e0, 0x1f))
write('z8', 3, 2, 8, 8, colors=256, unit=8, pad=8)
write('z8-depth', 3, 2, 6, 8, colors=64, unit=8, pad=8)
write('z8-few', 3, 2, 8, 8, colors=100, unit=8, pad=8)
write('z5', 2, 2, 5, 5, colors=32, pad=8)
write('z12', 3, 2, 12, 12, colors=4096, pad=16)
write('z9', 3, 2, 9, 9, colors=512, pad=8, width=1)
write('mapped', 5, 2, 24, 32, masks=rgb, colors=256)
write('mapped-few', 5, 2, 24, 32, masks=rgb, colors=77)
write('mapped-flags', 5, 2, 24, 32, masks=rgb, colors=256, flags=0)
write('planes24', 4, 1, 24, 24, masks=rgb, pad=8, unit=8)
write('bitmap-bpp', 3, 0, 1, 8, colors=4)
write('no-mask', 4, 2, 24, 32)
write('gray-direct', 1, 2, 1, 1)
write('no-comment', 4, 2, 24, 24, masks=rgb, comment=b'')
write('zero-row', 4, 2, 24, 24, masks=rgb, zero_row=True)
write('wide-row', 4, 2, 24, 24, masks=rgb, row=150)
write('bad-version', 4, 2, 24, 24, masks=rgb, version=6)
write('bad-row', 4, 2, 24, 24, masks=rgb, row=100)
write('bad-pad-row', 4, 2, 24, 24, masks=rgb, row=111)
write('bad-offset', 4, 2, 24, 24, masks=rgb, xoff=40)
write('bad-entries', 3, 2, 8, 8, colors=4, entries=0)
write('cut', 4, 2, 24, 24, masks=rgb, cut=300)
write('cut-pixels', 3, 2, 8, 8, colors=256, cut=30)
write('cut-colors', 3, 2, 8, 8, colors=20, cut=600)
write('cut-header', 4, 2, 24, 24, masks=rgb, cut=112 * 11 + 25)
