# MagickSharp: port status

Status: `[x]` done and validated, `[~]` in progress or partial, `[ ]` not started. A box is checked only when its cases pass
against the original and its benchmarks are within 2x.

## Foundation
- [x] Solution, no-unsafe enforcement, CI definitions disabled
- [x] Reference build script and oracle (imref)
- [x] Harness: validation, warmed-up benchmarks, system fingerprint
- [x] Pool checks for tests: `MAGICKSHARP_CHECK_POOLS=1` fills rented buffers with NaN and reports misuse
- [x] Image model with copy-on-write, geometry, colours, options, command-line pipeline, virtual pixels

## Operators (MagickCore)
- [~] transform.c: validated; final benchmark pending
- [~] resize.c, liquid-rescale: validated; final benchmark pending
- [~] effect.c, local-contrast, guided-filter: validated, also on CMYK, Lab and linear input; final benchmark pending
- [~] morphology.c: validated; final benchmark pending
- [~] statistic.c: validated; final benchmark pending
- [~] colorspace.c, colour syntax, illuminants: validated; final benchmark pending; to do: the rest of gem.c
- [~] enhance.c: validated; final benchmark pending
- [~] threshold.c: validated; final benchmark pending
- [~] composite.c: all operators, validated; final benchmark pending
- [~] compare.c: metrics, -compare and subimage search validated; final benchmark pending
- [~] decorate.c, paint.c: validated; to do: tile patterns as floodfill fill
- [~] channel.c: alpha, separate, combine, -channel-fx validated; to do: meta channels
- [~] layer.c, append, smush, montage: validated; to do: montage cases in the harness, borders wider than half a labelled tile
- [~] distort.c, resample.c, shear.c, deskew: validated; final benchmark pending. Random virtual pixels match on one thread, except in
  operators that fetch a pixel several times (motion blur, kuwahara ...)
- [~] quantize.c, k-means, dithering, unique colours, -remap FILE, -type, -monochrome, -depth, segment.c: validated; to do: rest
  of histogram.c
- [~] visual-effects.c: validated; final benchmark pending. Wavelet denoise under 32 pixels differs where the original reads out of bounds
- [~] fx.c, with `%[fx:]` escapes: validated; final benchmark pending
- [~] draw.c, annotate.c, type.c: drawing, text, font lookup, colour and bitmap glyphs validated; to do: `+antialias` text (waits for
  HarfBuzz.Net PR 4, see dotnet/patches), partial image after a drawing error
- [~] Image masks (read, write, composite; -region, -clip-path): validated for every operator family; to do: -colors followed by
  -colorspace, seamless blend on CMYK with alpha. -canny ends where the original loops for ever
- [~] property.c, EXIF/IPTC/XMP, identify (plain, verbose, JSON, YAML), command line and the programs convert, mogrify, composite,
  compare, montage: validated through whole command lines; to do: conjure, stream, usage texts, `xmp:validate`
- [~] profile.c: managed ICC engine (port of Little CMS) validated; to do: floating-point tags, named colours, 2 or 5+ channels
- [~] fourier.c, vision.c (connected components), feature.c (texture, Hough lines, mean shift): validated; final benchmark pending

## Coders
- [~] PNM family, PNG, MNG, JNG, BMP, GIF, QOI, farbfeld, TGA, PCX, SGI, MIFF, ICO, raw: read and write validated; to do: MIFF LZMA,
  when PNG writes tIME
- [~] JPEG: baseline, progressive and arithmetic, bit-exact reading, byte-identical writing; final benchmark pending; to do:
  12-bit and lossless JPEG, float DCT, `jpeg:dct-method` on read, MPO, JPS
- [~] TIFF: strips, tiles, BigTIFF, 1-32 bit, None/LZW/Deflate/PackBits/JPEG/old-style JPEG/Zstd/LZMA/WebP/CCITT/JBIG, PTIF, EXIF
  directories validated; final benchmark pending; to do: LERC, LogLuv, old-style JPEG in tiles or planes, Photoshop layers
- [~] WebP: lossy, lossless, alpha and animation validated; final benchmark pending; to do: keyframe spacing of animations
- [~] Pseudo formats: xc, canvas, gradients, pattern, tile, plasma, label, caption, text, inline, `null:`, `mpr:`, `info:` and built-in images validated
- [~] SVG (the original's internal renderer) and MVG: validated; external references are never allowed
- [~] PSD, HDR, DPX, CIN, DDS, SUN, XBM, XPM, WBMP, PICT, VIFF, VICAR, FITS, PCD, PALM, SIXEL, XCF, MAT, IPL, JNX, JBIG, TXT, YUV and
  about 25 smaller formats: validated; final benchmark pending; to do: PICON writer, IPL float output, CUT palette file
- [ ] XWD (needs a reference with X11); EXR, JPEG XL, JPEG 2000 and HEIC/AVIF (need a reference with their libraries); PDF
- [ ] `benchread` in imref.c: accept a format, to benchmark formats without a magic number
- [ ] Pixel model: meta channels (5-component files lose a channel)
