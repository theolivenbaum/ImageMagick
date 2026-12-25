"""Cases of every operator family on images with masks: mask_cases.py [all] > tests/cases/mask.txt

Without "all", a representative part: each operator with one mask and one kind of image, chosen by rotation."""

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


main()
