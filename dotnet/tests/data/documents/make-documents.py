#!/usr/bin/env python3
"""Makes the PDF and PostScript test files of this folder. Everything is drawn here; no third-party document is involved.

Needs Pillow and numpy; text-embedded.pdf needs reportlab and the font DejaVu Sans (Bitstream Vera licence, a subset is
embedded); encrypted-*.pdf and object-streams.pdf need Ghostscript, which rewrites files made here.
"""
import base64, io, math, os, subprocess, sys, zlib
import numpy
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))


class Pdf:
    """Objects are strings or (dictionary, stream). Object 1 is the catalog and object 2 the page tree."""

    def __init__(self, version='1.4'):
        self.version, self.objects, self.pages, self.catalog = version, [None, None], [], ''

    def add(self, body, stream=None):
        self.objects.append((body, stream))
        return len(self.objects)

    def page(self, box, content, resources='', extra=''):
        if isinstance(content, str): content = content.encode('latin-1')
        c = self.add('', content)
        self.pages.append(self.add(f'<< /Type /Page /Parent 2 0 R /MediaBox [{box}] {extra} /Resources << {resources} >> /Contents {c} 0 R >>'))

    def save(self, name):
        self.objects[0] = (f'<< /Type /Catalog /Pages 2 0 R {self.catalog} >>', None)
        self.objects[1] = (f'<< /Type /Pages /Count {len(self.pages)} /Kids [ {" ".join(f"{p} 0 R" for p in self.pages)} ] >>', None)
        out, xref = bytearray(f'%PDF-{self.version}\n%\xe2\xe3\xcf\xd3\n'.encode('latin-1')), []
        for i, (body, stream) in enumerate(self.objects):
            xref.append(len(out))
            out += f'{i + 1} 0 obj\n'.encode()
            if stream is None: out += body.encode('latin-1')
            else: out += f'<< {body} /Length {len(stream)} >>\nstream\n'.encode('latin-1') + stream + b'\nendstream'
            out += b'\nendobj\n'
        start = len(out)
        out += f'xref\n0 {len(xref) + 1}\n0000000000 65535 f \n'.encode()
        for x in xref: out += f'{x:010d} 00000 n \n'.encode()
        out += f'trailer\n<< /Size {len(xref) + 1} /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n'.encode()
        open(os.path.join(HERE, name), 'wb').write(out)


PATHS = '''
0.8 0.1 0.1 rg 10 10 30 20 re f
0.1 0.6 0.2 rg 50 10 m 80 10 l 65 35 l h f
0 0 0.7 RG 4 w 1 J 1 j 12 45 m 30 70 l 48 45 l S
0.2 0.2 0.2 RG 1.5 w [6 3 1 3] 0 d 55 45 m 60 80 95 20 110 70 c S [] 0 d
0.9 0.7 0.1 rg 0 G 0.5 w 85 60 m 110 60 l 90 80 l 97 50 l 107 80 l b*
0 J 0 j 10 w 0.5 0.2 0.6 RG 90 12 m 112 32 l S
0.25 w 0 G 5 85 m 115 85 l S 0 w 5 88 m 115 88 l S
'''


def paths():
    p = Pdf()
    p.page('0 0 120 90', PATHS + 'q 20 72 m 32 84 l 44 72 l h W n 0 0.6 0.8 rg 20 72 24 6 re f Q')
    p.save('paths.pdf')


def text_standard():
    fonts = ['Helvetica', 'Times-Roman', 'Courier-Bold', 'Symbol', 'ZapfDingbats', 'Helvetica-BoldOblique', 'Times-Italic']
    p = Pdf()
    ids = [p.add(f'<< /Type /Font /Subtype /Type1 /BaseFont /{f} ' + ('' if f in ('Symbol', 'ZapfDingbats') else '/Encoding /WinAnsiEncoding ') + '>>') for f in fonts]
    c = 'BT 0 0 0 rg\n'
    for i, f in enumerate(fonts):
        c += f'/F{i} {[14, 12, 11, 12, 12, 10, 9][i]} Tf 1 0 0 1 8 {120 - 16 * i} Tm (Quick fox 123 \xe4\xe9) Tj\n'
    c += '/F0 30 Tf 1 Tr 0.8 w 0.7 0 0 RG 1 0 0 1 125 80 Tm (Ab) Tj 0 Tr 0 0.4 0.7 rg 0.7 0.7 -0.7 0.7 140 20 Tm /F1 24 Tf (Cd) Tj ET'
    p.page('0 0 190 140', c, '/Font << ' + ' '.join(f'/F{i} {o} 0 R' for i, o in enumerate(ids)) + ' >>')
    p.save('text-standard.pdf')


def text_embedded():
    from reportlab import rl_config
    rl_config.invariant = 1
    from reportlab.pdfgen import canvas
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    pdfmetrics.registerFont(TTFont('DejaVu', '/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf'))
    c = canvas.Canvas(os.path.join(HERE, 'text-embedded.pdf'), pagesize=(200, 80))
    c.setFont('DejaVu', 18)
    c.drawString(8, 50, 'Hamburg \u00dfen \u0416\u0424')
    c.setFillColorRGB(0.1, 0.3, 0.7)
    c.setFont('DejaVu', 9)
    c.drawString(8, 32, 'Small text, 0123456789 (parentheses)')
    c.setFont('DejaVu', 5)
    c.drawString(8, 18, 'Tiny text is what hinting changes most.')
    c.save()


def photo(w, h, channels=3):
    y, x = numpy.mgrid[0:h, 0:w].astype(float)
    planes = [127 + 120 * numpy.sin(x / 9 + c) * numpy.cos(y / 7 - c) for c in range(channels)]
    return numpy.stack(planes, -1).clip(0, 255).astype(numpy.uint8)


def run_length(data):
    out = bytearray()
    for i in range(0, len(data), 128):
        part = data[i:i + 128]
        out += bytes([len(part) - 1]) + part
    return bytes(out + b'\x80')


def images():
    p = Pdf('1.5')
    rgb, gray = photo(40, 30), photo(40, 30, 1)[..., 0]
    raw, bits = rgb.tobytes(), numpy.packbits(gray > 127, axis=1).tobytes()
    names, cells = [], []

    def image(entries, data, w=40, h=30, space='/DeviceRGB', depth=8):
        cells.append(p.add(f'/Type /XObject /Subtype /Image /Width {w} /Height {h} '
                           + (f'/ColorSpace {space} ' if space else '') + f'/BitsPerComponent {depth} {entries}', data))

    image('/Filter /FlateDecode', zlib.compress(raw, 9))
    png = b''.join(b'\x01' + (numpy.diff(r.astype(int), axis=0, prepend=numpy.zeros((1, 3), int)) & 255).astype(numpy.uint8).tobytes() for r in rgb)
    image('/Filter /FlateDecode /DecodeParms << /Predictor 15 /Colors 3 /Columns 40 >>', zlib.compress(png, 9))
    image('/Filter /RunLengthDecode', run_length(raw))
    image('/Filter [ /ASCII85Decode /FlateDecode ]', base64.a85encode(zlib.compress(raw, 9)) + b'~>')
    image('/Filter /ASCIIHexDecode', gray.tobytes().hex().encode() + b'>', space='/DeviceGray')
    b = io.BytesIO(); Image.fromarray(rgb).save(b, 'JPEG', quality=90); image('/Filter /DCTDecode', b.getvalue())
    b = io.BytesIO(); Image.fromarray(gray).save(b, 'JPEG', quality=90); image('/Filter /DCTDecode', b.getvalue(), space='/DeviceGray')
    b = io.BytesIO(); Image.fromarray(gray > 127).save(b, 'TIFF', compression='group4')
    t = Image.open(io.BytesIO(b.getvalue()))
    image(f'/Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 40 /Rows 30 /BlackIs1 {"true" if t.tag_v2[262] == 0 else "false"} >>',
          b.getvalue()[t.tag_v2[273][0]:][:t.tag_v2[279][0]], space='/DeviceGray', depth=1)
    image('/Decode [1 0]', bits, space='/DeviceGray', depth=1)
    q = (gray // 64).reshape(30, 10, 4)
    image('', (q[..., 0] << 6 | q[..., 1] << 4 | q[..., 2] << 2 | q[..., 3]).astype(numpy.uint8).tobytes(), space='[ /Indexed /DeviceRGB 3 <000000 E02020 20C040 F0F0A0> ]', depth=2)
    image('/ImageMask true', bits, space='', depth=1)
    mask = p.add('/Type /XObject /Subtype /Image /Width 40 /Height 30 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode', zlib.compress(gray.tobytes(), 9))
    image(f'/SMask {mask} 0 R /Filter /FlateDecode', zlib.compress(raw, 9))
    image('/Mask [0 90 0 255 0 255] /Filter /FlateDecode', zlib.compress(raw, 9))
    image('/Filter /FlateDecode', zlib.compress((gray.astype('>u2') * 257).tobytes(), 9), space='/DeviceGray', depth=16)
    b = io.BytesIO(); Image.fromarray(rgb).save(b, 'JPEG2000', irreversible=False); image('/Filter /JPXDecode', b.getvalue(), space='')
    c = '0.8 0.9 0.8 rg 0 0 220 150 re f 0.5 0 0.5 rg\n'
    for i in range(len(cells)):
        c += f'q 40 0 0 30 {4 + 43 * (i % 5)} {114 - 34 * (i // 5)} cm /I{i} Do Q\n'
    c += 'q 30 10 -10 20 14 14 cm /I0 Do Q q 8 0 0 6 60 20 cm /I5 Do Q q 3 0 0 30 80 6 cm /I2 Do Q\n'
    c += 'q 20 0 0 20 100 8 cm BI /W 4 /H 4 /BPC 8 /CS /G /F /AHx ID 004080C0 4080C0FF 80C0FF00 C0FF0040> EI Q'
    p.page('0 0 220 150', c, '/XObject << ' + ' '.join(f'/I{i} {o} 0 R' for i, o in enumerate(cells)) + ' >>')
    p.save('images.pdf')


def transparency():
    p = Pdf()
    group = p.add('/Type /XObject /Subtype /Form /BBox [0 0 60 60] /Group << /S /Transparency /I true /K true >>',
                  b'1 0 0 rg 0 0 40 40 re f 0 0 1 rg 20 20 40 40 re f')
    shade = p.add('<< /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 60 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >> /Extend [true true] >>')
    lum = p.add(f'/Type /XObject /Subtype /Form /BBox [0 0 200 160] /Group << /S /Transparency /CS /DeviceGray >> /Resources << /Shading << /S {shade} 0 R >> >>', b'1 0 0 1 130 10 cm /S sh')
    modes = ['Multiply', 'Screen', 'Overlay', 'Darken', 'Lighten', 'ColorDodge', 'ColorBurn', 'HardLight', 'SoftLight', 'Difference', 'Exclusion', 'Hue', 'Saturation', 'Color', 'Luminosity']
    gs = '/A << /ca 0.5 /CA 0.4 >> /M << /SMask << /S /Luminosity /G ' + f'{lum} 0 R >> >> ' + ' '.join(f'/B{i} << /BM /{m} >>' for i, m in enumerate(modes))
    c = '0.2 0.7 0.3 rg 0 0 100 60 re f q /A gs 1 0 0 rg 10 10 40 40 re f 0 0 0 RG 6 w 5 5 m 60 55 l S Q q /A gs 1 0 0 1 62 8 cm /G Do Q\n'
    c += 'q /M gs 0.8 0 0.6 rg 130 10 60 50 re f Q\n'
    for i in range(len(modes)):
        x, y = 5 + 38 * (i % 5), 128 - 30 * (i // 5)
        c += f'q 0.9 0.5 0.2 rg {x} {y} 20 24 re f /B{i} gs 0.3 0.4 0.8 rg {x + 10} {y + 5} 20 14 re f Q\n'
    p.page('0 0 200 160', c, f'/ExtGState << {gs} >> /XObject << /G {group} 0 R >>')
    p.save('transparency.pdf')


def cmyk():
    p = Pdf()
    spot = p.add('[ /Separation /Dark#20Orange /DeviceCMYK << /FunctionType 2 /Domain [0 1] /C0 [0 0 0 0] /C1 [0 0.6 1 0.1] /N 1 >> ]')
    c = ''
    for i, k in enumerate(['1 0 0 0', '0 1 0 0', '0 0 1 0', '0 0 0 1', '1 1 0 0', '0 1 1 0', '1 0 1 0', '0.3 0.5 0.2 0.4', '0.6 0.4 0.4 1', '0.1 0.05 0 0']):
        c += f'{k} k {5 + 22 * (i % 5)} {30 - 24 * (i // 5)} 20 20 re f\n'
    c += '/Spot cs 0.7 scn 115 6 14 20 re f 0.5 0.1 0.1 rg 115 30 14 20 re f'
    p.page('0 0 134 56', c, f'/ColorSpace << /Spot {spot} 0 R >>')
    p.save('cmyk.pdf')


def shadings():
    p = Pdf()
    ramp = '<< /FunctionType 2 /Domain [0 1] /C0 [1 0.9 0.1] /C1 [0.1 0.1 0.7] /N 1 >>'
    stitch = f'<< /FunctionType 3 /Domain [0 1] /Bounds [0.4] /Encode [0 1 1 0] /Functions [ {ramp} {ramp} ] >>'
    axial = p.add(f'<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [5 5 55 45] /Function {ramp} /Extend [false true] >>')
    radial = p.add(f'<< /ShadingType 3 /ColorSpace /DeviceRGB /Coords [90 30 4 95 28 24] /Function {stitch} /Extend [true false] >>')
    calc = p.add('/FunctionType 4 /Domain [0 1 0 1] /Range [0 1 0 1 0 1]', b'{ 2 copy mul 3 1 roll 360 mul sin abs exch }')
    function = p.add(f'<< /ShadingType 1 /ColorSpace /DeviceRGB /Domain [0 1 0 1] /Matrix [40 0 0 40 125 8] /Function {calc} 0 R >>')
    points = [(0, 5, 60, (255, 0, 0)), (0, 55, 62, (0, 255, 0)), (0, 30, 105, (0, 0, 255)), (1, 60, 104, (255, 255, 0))]
    mesh = b''.join(bytes([f]) + int(x / 170 * 65535).to_bytes(2, 'big') + int(y / 110 * 65535).to_bytes(2, 'big') + bytes(c) for f, x, y, c in points)
    gouraud = p.add('/ShadingType 4 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 170 0 110 0 1 0 1 0 1]', mesh)
    tile = p.add('/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 8 8] /XStep 8 /YStep 8 /Resources << >>', b'0.9 0.2 0.2 rg 0 0 4 4 re f 0.2 0.2 0.9 rg 4 4 4 4 re f')
    stencil = p.add('/Type /Pattern /PatternType 1 /PaintType 2 /TilingType 1 /BBox [0 0 5 5] /XStep 6 /YStep 5 /Resources << >> /Matrix [0.8 0.3 -0.3 0.8 0 0]', b'1 1 3 3 re f')
    c = 'q 5 5 50 40 re W n /A sh Q q 62 2 60 54 re W n /R sh Q /F sh /G sh /Pattern cs /T scn 70 62 40 40 re f /U cs 0.1 0.5 0.3 /S scn 118 62 45 40 re f'
    p.page('0 0 170 110', c, f'/Shading << /A {axial} 0 R /R {radial} 0 R /F {function} 0 R /G {gouraud} 0 R >> /Pattern << /T {tile} 0 R /S {stencil} 0 R >> /ColorSpace << /U [ /Pattern /DeviceRGB ] >>')
    p.save('shadings.pdf')


def pages():
    p = Pdf('1.6')
    marks = '0.9 0.3 0.2 rg 4 4 30 12 re f 0.2 0.3 0.9 rg 4 20 8 30 re f 0 g 40 30 6 6 re f'
    p.page('0 0 70 60', marks)
    p.page('0 0 70 60', marks, extra='/Rotate 90')
    p.page('0 0 70.4 60.6', marks, extra='/Rotate 180')
    p.page('0 0 80 50', marks, extra='/Rotate 270')
    p.page('0 0 40 30', marks, extra='/UserUnit 2')
    p.save('pages.pdf')
    for turn in (90, 180, 270):
        p = Pdf()
        p.page('0 0 70 55', marks, extra=f'/Rotate {turn}')
        p.save(f'rotate-{turn}.pdf')


def boxes():
    p = Pdf()
    p.page('-10 5 110 95', '0.8 1 0.8 rg -10 5 120 90 re f 1 0.8 0.8 rg 10 20 80 60 re f 0.8 0.8 1 rg 20 30 50 35 re f 0 G -10 5 m 110 95 l 110 5 m -10 95 l S',
           extra='/CropBox [10 20 90 80] /TrimBox [20 30 70 65]')
    p.save('boxes.pdf')


def fields():
    p = Pdf()
    look = p.add('/Type /XObject /Subtype /Form /BBox [0 0 60 16] /Resources << /Font << /H << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >>',
                 b'0.9 0.95 1 rg 0 0 60 16 re f 0 G 0.5 0.5 59 15 re S /Tx BMC BT /H 10 Tf 0 g 3 4 Td (Field) Tj ET EMC')
    on = p.add('/Type /XObject /Subtype /Form /BBox [0 0 14 14]', b'0 G 0.5 0.5 13 13 re S 2 w 3 3 m 11 11 l 3 11 m 11 3 l S')
    off = p.add('/Type /XObject /Subtype /Form /BBox [0 0 14 14]', b'0 G 0.5 0.5 13 13 re S')
    note = p.add('/Type /XObject /Subtype /Form /BBox [0 0 20 20]', b'1 0.8 0 rg 0 0 20 20 re f')
    # Bit 3 of /F: print. The last two show on the screen only, and not at all.
    text = p.add(f'<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V (Field) /DA (/H 10 Tf 0 g) /F 4 /Rect [10 50 70 66] /AP << /N {look} 0 R >> >>')
    check = p.add(f'<< /Type /Annot /Subtype /Widget /FT /Btn /T (check) /V /On /AS /On /F 4 /Rect [80 50 94 64] /AP << /N << /On {on} 0 R /Off {off} 0 R >> >> >>')
    stamp = p.add(f'<< /Type /Annot /Subtype /Stamp /F 4 /Rect [10 10 40 40] /AP << /N {note} 0 R >> >>')
    screen = p.add(f'<< /Type /Annot /Subtype /Stamp /F 0 /Rect [50 10 70 30] /AP << /N {note} 0 R >> >>')
    hidden = p.add(f'<< /Type /Annot /Subtype /Stamp /F 6 /Rect [80 10 100 30] /AP << /N {note} 0 R >> >>')
    p.catalog = f'/AcroForm << /Fields [ {text} 0 R {check} 0 R ] /DA (/H 0 Tf 0 g) >>'
    p.page('0 0 110 75', '0.85 g 0 0 110 5 re f', extra=f'/Annots [ {text} 0 R {check} 0 R {stamp} 0 R {screen} 0 R {hidden} 0 R ]')
    p.save('form.pdf')


EPS = '''%!PS-Adobe-3.0 EPSF-3.0
%%Creator: make-documents.py
%%Title: (drawing)
%%BoundingBox: 20 30 121 111
%%HiResBoundingBox: 20.25 30.5 120.75 110.25
%%LanguageLevel: 2
%%EndComments
'''
DRAWING = '''gsave 0.9 0.95 1 setrgbcolor 0 0 400 400 rectfill grestore
0.8 0.2 0.1 setrgbcolor newpath 45 55 20 0 360 arc fill
0 0.5 0.3 setrgbcolor 3 setlinewidth newpath 70 40 moveto 115 40 lineto 90 100 lineto closepath stroke
0 setgray /Helvetica findfont 14 scalefont setfont 25 90 moveto (Sample) show
gsave 100 80 translate 15 rotate 0 1 5 { 10 div 0.4 1 sethsbcolor 0 0 6 4 rectfill 0 6 translate } for grestore
'''


def postscript():
    def save(name, text): open(os.path.join(HERE, name), 'w').write(text)
    save('drawing.eps', EPS + DRAWING + 'showpage\n%%EOF\n')
    save('no-showpage.eps', EPS + DRAWING + '%%EOF\n')
    save('no-box.ps', '%!\n' + DRAWING + 'showpage\n')
    save('pages.ps', '%!PS-Adobe-3.0\n%%Title: pages\n%%Pages: 3\n%%BoundingBox: 0 0 150 120\n%%EndComments\n'
         + ''.join(f'%%Page: {i} {i}\n{DRAWING}{i * 20} 5 10 15 rectfill showpage\n' for i in (1, 2, 3)) + '%%Trailer\n%%EOF\n')
    save('sizes.ps', '%!PS-Adobe-3.0\n%%Pages: 2\n%%EndComments\n%%Page: 1 1\n<< /PageSize [ 90 70 ] >> setpagedevice\n' + DRAWING
         + 'showpage\n%%Page: 2 2\n<< /PageSize [ 60 100 ] >> setpagedevice\n' + DRAWING + 'showpage\n%%EOF\n')
    save('process-colors.eps', '%!PS-Adobe-3.0 EPSF-3.0\n%%BoundingBox: 0 0 80 40\n%%DocumentProcessColors: Cyan Magenta Yellow Black\n'
         '%%DocumentCustomColors: (Warm Red)\n%%+ (Deep Blue)\n%%EndComments\n'
         '1 0 0 0 setcmykcolor 0 0 20 20 rectfill 0 1 0 0 setcmykcolor 20 0 20 20 rectfill 0 0 1 0 setcmykcolor 40 0 20 20 rectfill\n'
         '0 0 0 1 setcmykcolor 60 0 20 20 rectfill 0.4 0.2 0.1 0.3 setcmykcolor 0 20 40 20 rectfill 0.7 0.1 0.2 setrgbcolor 40 20 40 20 rectfill showpage\n%%EOF\n')
    w, h = 30, 20
    data = photo(w, h).tobytes().hex().upper()
    save('image.ps', f'%!PS-Adobe-3.0\n%%BoundingBox: 0 0 100 80\n%%Pages: 1\n%%EndComments\n%%Page: 1 1\n/s {w * 3} string def gsave 10 10 translate 80 60 scale\n'
         f'{w} {h} 8 [ {w} 0 0 -{h} 0 {h} ] {{ currentfile s readhexstring pop }} false 3 colorimage\n'
         + '\n'.join(data[i:i + 72] for i in range(0, len(data), 72)) + '\ngrestore showpage\n%%EOF\n')


def rewritten():
    def gs(name, source, *options):
        subprocess.run(['gs', '-q', '-dBATCH', '-dNOPAUSE', '-sDEVICE=pdfwrite', *options, f'-sOutputFile={HERE}/{name}', f'{HERE}/{source}'], check=True)
    gs('object-streams.pdf', 'pages.pdf', '-dCompatibilityLevel=1.7')
    gs('encrypted-rc4.pdf', 'paths.pdf', '-sUserPassword=user', '-sOwnerPassword=owner', '-dKeyLength=128', '-dEncryptionR=3')
    gs('encrypted-owner.pdf', 'paths.pdf', '-sOwnerPassword=owner', '-dKeyLength=128', '-dEncryptionR=3')


for make in (paths, text_standard, text_embedded, images, transparency, cmyk, shadings, pages, boxes, fields, postscript, rewritten): make()
