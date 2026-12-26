"""Cases of every operator family on images with masks: mask_cases.py [all] > tests/cases/mask.txt

Without "all", a representative part: each operator with one mask and one kind of image, chosen by rotation."""

import re
import sys

# A hard mask, soft ones, one with single pixels, a mask smaller than the image, and one that covers everything.
MASKS = {
    'region': '-region 31x19+11+7',
    'soft': '-size 53x37 -write-mask gradient:white-gray5',
    'radial': '-size 53x37 -clip-mask radial-gradient:',
    'dots': '-write-mask pattern:gray60',
    'small': '-size 20x20 -write-mask gradient:white-gray30',
}
INPUTS = ['photo:53x37:rgb', 'photo:53x37:rgba', 'photo:53x37:gray', 'noise:53x37:graya', 'photo:53x37:cmyk', 'flat:53x37:rgb']
RGB = [0, 1, 5]

# name: arguments. A second operator afterwards shows what became of the mask.
OPERATORS = {
    'adaptive-blur': '-adaptive-blur 0x1.5', 'adaptive-sharpen': '-adaptive-sharpen 0x1.5', 'blur': '-blur 0x2',
    'gaussian-blur': '-gaussian-blur 0x1.2', 'motion-blur': '-motion-blur 0x3+30', 'rotational-blur': '-rotational-blur 12',
    'selective-blur': '-selective-blur 0x2+20%', 'bilateral-blur': '-bilateral-blur 5x5', 'sharpen': '-sharpen 0x1',
    'unsharp': '-unsharp 0x2+1.5+0.02', 'edge': '-edge 1', 'emboss': '-emboss 0x1', 'despeckle': '-despeckle',
    'kuwahara': '-kuwahara 1.5', 'shade': '-shade 30x40', 'canny': '-canny 0x1+10%+30%', 'mean-shift': '-mean-shift 5x5+10%',
    'convolve': '-convolve 1,2,1,2,4,2,1,2,1', 'morphology': '-morphology Close Disk:2', 'erode': '-morphology Erode Square:1',
    'morphology-iterate': '-morphology Dilate:3 Diamond', 'edgein': '-morphology EdgeIn Disk:1.5', 'tophat': '-morphology TopHat Square',
    'distance': '-morphology Distance Euclidean:4', 'smooth': '-morphology Smooth Disk:1.5', 'statistic-median': '-statistic Median 5x3',
    'statistic-mean': '-statistic Mean 3x3', 'statistic-gradient': '-statistic Gradient 3x3', 'local-contrast': '-local-contrast 5x30%',
    'guided-filter': '-guided-filter 3x0.02', 'wavelet-denoise': '-wavelet-denoise 5%',
    'charcoal': '-charcoal 1', 'sketch-none': '-solarize 50%', 'sepia-tone': '-sepia-tone 80%', 'colorize': '-fill orange -colorize 30,40,50',
    'implode': '-implode 0.4', 'swirl': '-swirl 60', 'wave': '-wave 4x20', 'tint': '-fill gold -tint 60', 'vignette': '-vignette 0x3+3+3',
    'blue-shift': '-blue-shift 1.3', 'shadow': '-shadow 60x2+3+3', 'paint': '-paint 2', 'raise': '-raise 5', 'raise-plus': '+raise 5',
    'level': '-level 10%,80%,1.3', 'level-plus': '+level 10%,80%,0.7', 'level-colors': '-level-colors navy,gold',
    'contrast-stretch': '-contrast-stretch 5%x10%', 'linear-stretch': '-linear-stretch 5%x10%', 'normalize': '-normalize',
    'equalize': '-equalize', 'auto-level': '-auto-level', 'auto-gamma': '-auto-gamma', 'gamma': '-gamma 1.6', 'negate': '-negate',
    'negate-gray': '+negate', 'modulate': '-modulate 110,70,130', 'brightness-contrast': '-brightness-contrast 10x30',
    'sigmoidal': '-sigmoidal-contrast 5,40%', 'clahe': '-clahe 25x25%+64+3', 'white-balance': '-white-balance', 'cdl-none': '-evaluate Multiply 0.7',
    'grayscale': '-grayscale Rec709Luma', 'evaluate-log': '-evaluate Log 20', 'evaluate-set': '-channel G -evaluate Set 30%',
    'function': '-function Polynomial 2,-1,0.3', 'clamp': '-clamp', 'perceptible': '-perceptible 0.5',
    'color-matrix': "-color-matrix '0.5 0.3 0.1 0.2 0.8 0.1 0.1 0.1 0.9'", 'color-threshold': '-color-threshold navy-gold',
    'threshold': '-threshold 45%', 'black-threshold': '-black-threshold 40%', 'white-threshold': '-white-threshold 60%',
    'range-threshold': '-range-threshold 20%,35%,60%,75%', 'auto-threshold': '-auto-threshold OTSU', 'lat': '-lat 7x7-3%',
    'ordered-dither': '-ordered-dither o4x4,3', 'colors': '-colors 7', 'colors-plain': '+dither -colors 9', 'posterize': '-posterize 4',
    'posterize-plain': '+dither -posterize 3', 'remap': '-size 40x40 -remap gradient:red-lime', 'kmeans': '-kmeans 5', 'monochrome': '-monochrome',
    'segment': '-segment 1.5x1.5', 'depth': '-depth 3', 'type-gray': '-type Grayscale', 'type-bilevel': '-type Bilevel', 'type-palette': '-type Palette',
    'colorspace-lab': '-colorspace Lab', 'colorspace-hsl': '-colorspace HSL', 'colorspace-gray': '-colorspace Gray',
    'colorspace-cmyk': '-colorspace CMYK', 'colorspace-rgb': '-colorspace RGB', 'colorspace-srgb': '-colorspace sRGB',
    'opaque': '-fuzz 25% -fill lime -opaque gray50', 'transparent': '-fuzz 20% -transparent gray50', 'floodfill': '-fuzz 15% -fill red -floodfill +20+15 gray50',
    'fx': "-fx 'u*0.5+u.p[3,2]*0.3'", 'channel-fx': "-channel-fx 'red<=>blue'", 'sparse-color': "-sparse-color Shepards '3,3 red 40,30 lime'",
    'alpha-set': '-alpha Set', 'alpha-off': '-alpha Off', 'alpha-extract': '-alpha Extract', 'alpha-opaque': '-alpha Opaque',
    'alpha-transparent': '-alpha Transparent', 'alpha-copy': '-alpha Copy', 'alpha-shape': '-background teal -alpha Shape',
    'alpha-remove': '-background teal -alpha Remove', 'alpha-background': '-background teal -alpha Background', 'alpha-associate': '-alpha Associate',
    'flip': '-flip', 'flop': '-flop', 'transpose': '-transpose', 'transverse': '-transverse', 'rotate-90': '-rotate 90', 'rotate-180': '-rotate 180',
    'rotate-17': '-rotate 17', 'shear': '-shear 10x5', 'crop': '-crop 30x20+9+5', 'chop': '-chop 9x5+20+11', 'shave': '-shave 5x3',
    'roll': '-roll +7+5', 'splice': '-splice 5x4+20+10', 'extent': '-extent 60x40-4-2', 'extent-same': '-extent 53x37', 'trim': '-trim', 'border': '-border 4x3', 'frame': '-frame 6x6+2+2',
    'resize-down': '-resize 31x23!', 'resize-up': '-resize 80x60!', 'resize-same-width': '-resize 53x60!', 'scale': '-scale 31x50!', 'sample': '-sample 70x20!',
    'magnify': '-magnify', 'adaptive-resize': '-adaptive-resize 40x40!', 'interpolative-resize': '-interpolative-resize 40x50!', 'liquid-rescale': '-liquid-rescale 45x37!',
    'distort-srt': '-distort SRT 20', 'distort-perspective': "-distort Perspective '0,0 5,3 52,0 50,4 0,36 2,33 52,36 48,36'",
    'draw': "-fill red -draw 'rectangle 5,5 45,30'", 'draw-stroke': "-fill none -stroke blue -strokewidth 3 -draw 'circle 26,18 26,4'",
    'connected': '-connected-components 4', 'hough': '-hough-lines 9x9+20', 'cycle-none': '-separate', 'separate-r': '-channel R -separate',
    'identity': '', 'strip': '-strip', 'repage': '-repage 60x50+3+2', 'contrast': '-contrast', 'unique-colors': '-unique-colors',
}
# Never end in the original: a mask that keeps a black pixel undoes the mark that -canny leaves on it, so that it comes back
# to that pixel for ever (TraceEdges() in feature.c). MaskTests.cs has a test that ours ends.
ENDLESS = [('region', image) for image in INPUTS[:5]] + [('dots', INPUTS[1]), ('dots', INPUTS[3])]
# Lists of images; both have masks, of different kinds.
LISTS = {
    'composite-over': '-composite', 'composite-multiply': '-compose Multiply -composite', 'composite-blend': '-define compose:args=40 -compose Blend -composite',
    'composite-dst-in': '-compose Dst_In -composite', 'composite-copy': '-geometry +9+6 -compose Copy -composite',
    'composite-difference': '-compose Difference -composite', 'composite-copy-opacity': '-compose Copy_Opacity -composite', 'composite-hue': '-compose Hue -composite',
    'append': '-append', 'append-plus': '+append', 'smush': '-smush 3', 'flatten': '-flatten', 'mosaic': '-mosaic', 'merge': '-layers Merge', 'coalesce': '-coalesce',
    'mean': '-evaluate-sequence Mean', 'max': '-evaluate-sequence Max', 'poly': "-poly '0.5,1 0.5,1'", 'fx': "-fx '(u+v)/2'", 'clut': '-clut', 'hald-clut': '-negate',
    'combine': '-colorspace Gray -combine', 'swap': '-swap 0,1', 'reverse': '-reverse', 'duplicate': '-duplicate 1', 'morph': '-morph 1', 'compare-any': '-layers CompareAny',
    'complex': '-complex Add', 'blur': '-blur 0x1', 'remap-plus': '+remap', 'stereo': '-compose Stereo -composite',
}
# After the operator, or none: shows whether the mask is still in effect, or removes it.
AFTER = ['', '-negate', '+write-mask -negate', '-blur 0x1']
# These overshoot so far that the blur's rounding exceeds a quantum.
WILD = ['adaptive-sharpen', 'sharpen', 'unsharp', 'edge', 'brightness-contrast']


def main():
    full = sys.argv[1:] == ['all']
    print('# Operators on masked images. Generated by tools/fuzz/mask_cases.py; edit that instead.')
    if sys.argv[1:]: print('# The full set.')
    k = 0
    for name, text in OPERATORS.items():
        for m, (mask, setting) in enumerate(MASKS.items()):
            for i, image in enumerate(INPUTS):
                for a, after in enumerate(AFTER):
                    pick = (m, i, a) in ((k % 5, k % 6, 0), ((k + 2) % 5, (k + 1) % 6, 1), ((k + 1) % 5, (k + 4) % 6, 0))
                    if name == 'canny' and (mask, image) in ENDLESS: continue
                    if not (pick or full and (m + i + a) % 3 == k % 3): continue
                    # Levels of the black channel go up to 1e20, where a float has no digits left to compare.
                    if a == 3 and name == 'level-colors': continue
                    if a == 3 and name in WILD: after = '-clamp ' + after
                    print('op | %s-%s-%s-%d | %s | %s' % (name, mask, image.split(':')[0][0] + image.split(':')[2], a, image, ' '.join([setting, text, after]).strip()))
        k += 1
    for name, text in LISTS.items():
        for i, (one, two) in enumerate((('photo:53x37:rgb', 'noise:53x37:rgb'), ('photo:53x37:rgba', 'noise:53x37:rgba'), ('photo:53x37:gray', 'flat:53x37:gray'))):
            for m, (first, second) in enumerate((('region', 'soft'), ('soft', None), (None, 'dots'), ('dots', 'radial'))):
                if not full and (m + i) % 4 not in (k % 4, (k + 1) % 4): continue
                first, second = [MASKS[x] if x else '+repage' for x in (first, second)]
                # Each image gets its mask while it is alone in the list.
                print('op | list-%s-%d-%d | %s | %s' % (name, i, m, one + '+' + two, '( -clone 0 %s ) ( -clone 1 %s ) -delete 0,1 %s' % (first, second, text)))
        k += 1


# imref stays alive between cases, and -read-mask keeps the picture it read in the registry under its name: every size needs
# names of its own.
SIZES = ['41x33', '31x23', '29x23', '27x25', '47x35']
PATTERNS = ['checkerboard', 'crosshatch45', 'hexagons', 'bricks', 'gray50']
KINDS = ['rgb', 'rgba', 'gray', 'graya', 'cmyk']
METRICS = ['AE', 'DPC', 'DSSIM', 'Fuzz', 'MAE', 'MEPP', 'MSE', 'NCC', 'PAE', 'PDC', 'PHASE', 'PHASH', 'PSNR', 'RMSE', 'SSIM']


def read(text):
    i = SIZES.index(re.search(r'-size (\d+x\d+)', text)[1])
    text = text.replace('pattern:checkerboard', 'pattern:' + PATTERNS[i])
    print(re.sub(r'(radial-)?gradient:(?=[ )])', lambda k: k[0] + f'white-#00000{i + 1}', text))


def read_masks():
    print('# Read masks: what -read-mask hides does not count when measuring.')
    masks = ['radial-gradient:', 'pattern:checkerboard', 'gradient:']
    for i, m in enumerate(METRICS):
        for j, which in enumerate(['both', 'first', 'second', 'virtual']):
            for k in [(i + j) % 5, (i + j + 2) % 5]:
                kind, mask = KINDS[k], masks[(i + j) % 3]
                setup = {'both': '-read-mask ' + mask, 'first': f'( -clone 0 -read-mask {mask} ) -delete 0 +swap',
                         'second': f'( -clone 0 -read-mask {mask} ) -delete 0',
                         'virtual': '-define compare:virtual-pixels=true -read-mask ' + mask}[which]
                b = 'flat:35x40' if which == 'virtual' else 'flat:41x33'
                read(f"cli | read-{m}-{which}-{kind} | photo:41x33:{kind}+{b}:{kind} | -size 41x33 {{in}} {setup} -fuzz 5% -metric {m} -compare -format '%[distortion]\\n' info: | errors digits=6")
    for i, m in enumerate(METRICS):
        k, mask = KINDS[i % 5], masks[i % 3]
        if i < 5: read(f'op | read-map-{k} | photo:41x33:{k}+flat:41x33:{k} | -size 41x33 -read-mask {mask} -fuzz {i * 3}% -compare -clamp -blur 0x1')
        # The others are not deterministic in the original even without masks.
        if m not in ('NCC', 'DPC', 'PSNR', 'SSIM', 'PHASE'):
            read(f'op | read-subimage-{m} | photo:31x23:{k}+flat:14x12:{k} | -size 31x23 -read-mask {mask} -metric {m} -subimage')
    for k in KINDS:
        start, end = f'photo:29x23:{k} | -size 29x23 {{in}}', '| errors digits=6'
        for q, mask in enumerate(['-read-mask radial-gradient:', '-write-mask gradient:', '-read-mask xc:black', '-read-mask pattern:checkerboard -region 9x7+3+4']):
            for f in ['-verbose info:'] if q in (1, 3) else ['-verbose info:', 'json:-', 'yaml:-']:
                read(f"cli | read-describe-{k}-{q}-{f[-5:-2 if f[-1] == '-' else -1]} | {start} {mask} {f} {end}")
        start += ' -read-mask radial-gradient:'
        read(f'cli | read-moments-{k} | {start} -define identify:moments=true -verbose info: {end}')
        read(f'cli | read-features-{k} | {start} -define identify:features=1 -verbose info: {end}')
        read(f'cli | read-locate-{k} | {start} -define identify:locate=minimum -define identify:limit=3 -verbose info: {end}')
        read(f"cli | read-escapes-{k} | {start} -format '%# %[channels] %[mean] %[min] %[max] %[median] %[entropy] %[kurtosis] %[bit-depth] %[type] %k %[fx:mean] %[fx:maxima.r]\\n' info: {end}")
        if k in ('rgb', 'graya'):
            for f in ('json', 'yaml'):
                read(f'cli | read-moments-{k}-{f} | {start} -region 9x9+2+2 -define identify:moments=true -define identify:locate=maximum -define identify:limit=2 {f}:- {end}')
    for a, b in [('rgb', 'rgb'), ('rgb', 'rgba'), ('rgba', 'rgba'), ('gray', 'graya'), ('cmyk', 'rgba')]:
        for mode in ('Saliency_Blend', 'Seamless_Blend'):
            start, end = f'{mode}-{a}-{b} | photo:47x35:{a}+flat:27x25:{b} |', f'-define compose:args=40 -compose {mode} -geometry +9+5 -composite'
            read(f'op | read-{start} -size 27x25 ( -clone 1 -read-mask pattern:checkerboard ) -delete 1 {end}')
            read(f'op | read-canvas-{start} -size 47x35 ( -clone 0 -read-mask radial-gradient: ) -delete 0 +swap {end} -clamp -blur 0x1')
            read(f'op | write-canvas-{start} -size 47x35 ( -clone 0 -region 20x20+12+6 ) -delete 0 +swap {end} -clamp -blur 0x1')


# Errors print as well. paths.8bim holds a triangle, a round path with a second part, an empty path and the name of the first.
OPTIONS = """\
# The options that set masks (MagickWand/operation.c).
cli | clip | photo:53x37:rgb | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim -clip -negate -depth 16 {out}/a.miff | errors
cli | clip-path | photo:53x37:rgb | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim -clip-path 'Path 1' -negate -depth 16 {out}/a.miff | errors
cli | clip-path-outside | photo:53x37:rgba | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim +clip-path 'Path 1' -negate -depth 16 {out}/a.miff | errors
cli | clip-path-round | photo:53x37:cmyk | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim -clip-path #2 -negate +clip-path #2 -blur 0x2 -depth 16 {out}/a.miff | errors
cli | clip-path-name | photo:53x37:graya | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim -clip-path Körper -negate +clip-mask -flip -depth 16 {out}/a.miff | errors
cli | clip-path-empty | photo:53x37:graya | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim -clip-path empty -negate -depth 16 {out}/a.miff | errors
cli | clip-path-missing | photo:53x37:rgb | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim -clip-path #9 -negate -depth 16 {out}/a.miff | errors
cli | clip-path-none | photo:53x37:rgb | {in} -clip-path x -negate -depth 16 {out}/a.miff | errors
cli | clip-none | photo:53x37:rgb | {in} -clip -negate +clip -depth 16 {out}/a.miff | errors
cli | clip-properties | photo:53x37:rgb | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim -format '%[8BIM:1999,2998:#1]|%[8bim:2000,2100:#2]|%[8BIM:2999,2999]|%[8BIM:1,2]' info: | errors
cli | clip-verbose | photo:9x7:rgb | {in} -profile {repo}/dotnet/tests/data/8bim/paths.8bim -verbose info: | errors digits=6
cli | clip-json | photo:9x7:rgb | {in} -profile 8bim:{repo}/dotnet/tests/data/8bim/paths.8bim json:- | errors digits=6
cli | mask-removed | photo:9x7:rgb | {in} -mask xc:red -negate {out}/a.miff | errors
cli | mask-removed-plus | photo:9x7:rgb | {in} +mask -negate {out}/a.miff | errors
cli | mask-missing-file | photo:9x7:rgb | {in} -write-mask {out}/none.png -negate {out}/a.miff | errors
cli | read-mask-missing-file | photo:9x7:rgb | {in} -read-mask {out}/none.png -negate {out}/a.miff | errors
cli | clip-mask-own | photo:9x7:rgb | {in} -clip-mask {in} -negate {out}/a.miff | errors
cli | mask-no-image | - | -read-mask xc:red {out}/a.miff | errors
cli | mask-no-argument | photo:9x7:rgb | {in} -write-mask | errors
cli | region-no-argument | photo:9x7:rgb | {in} -region | errors
cli | region-percent | photo:53x37:rgb | {in} -region 50.5%x30%+5+4 -negate {out}/a.miff | errors
cli | region-fraction | photo:53x37:rgb | {in} -region 26.4x10.7+3.6+3.4 -negate {out}/a.miff | errors
cli | region-gravity | photo:53x37:rgb | {in} -gravity SouthEast -region 20x10+5+4 -negate {out}/a.miff | errors
cli | region-gravity-center | photo:53x37:rgb | {in} -gravity Center -region 20x10-5+4 -negate {out}/a.miff | errors
cli | region-offset-only | photo:53x37:rgb | {in} -region +10+12 -negate {out}/a.miff | errors
cli | region-width-only | photo:53x37:rgb | {in} -region 12 -negate {out}/a.miff | errors
cli | region-flags | photo:53x37:rgb | {in} -region 40x40! -negate -region 60x10> -flop -region 10x10^ -negate {out}/a.miff | errors
cli | region-outside | photo:53x37:rgb | {in} -region 10x10+100+100 -negate -region 10x10-5-5 -flop {out}/a.miff | errors
cli | region-negative-all | photo:53x37:rgb | {in} -region 10x10-50-50 -negate +region -flop {out}/a.miff | errors
cli | region-twice | photo:53x37:rgb | {in} -region 30x30+3+3 -negate -region 10x10+20+20 -negate +region -negate {out}/a.miff | errors
cli | region-parentheses | photo:53x37:rgb | {in} ( -clone 0 -region 30x30+3+3 ) -negate +append {out}/a.miff | errors
cli | region-escapes | photo:53x37:rgb | {in} -region '%[fx:w/2]x10+3+3' -negate {out}/a.miff | errors
"""


main()
read_masks()
print(OPTIONS, end='')
