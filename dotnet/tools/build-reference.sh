#!/usr/bin/env bash
# Builds the reference ImageMagick from this repository's C sources, out of tree, plus the imref oracle.
# Usage: build-reference.sh [--patch-only | --imref-only]      Prefix: $IMREF_HOME (default /opt/im-ref)
# Needs: build tools and dev packages (libjpeg-dev libpng-dev libtiff-dev libwebp-dev zlib1g-dev libbz2-dev
#        liblcms2-dev libfftw3-dev liblqr-1-0-dev libfreetype-dev libxml2-dev libopenexr-dev libjxl-dev
#        libopenjp2-7-dev libheif-dev libheif-plugin-{x265,libde265,aomenc,aomdec} libx11-dev libxext-dev libxt-dev),
#        and ghostscript for PS, EPS and PDF.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); repo=$(cd "$here/../.." && pwd); home=${IMREF_HOME:-/opt/im-ref}
if [[ "${1:-}" != --imref-only ]]; then
  mkdir -p "$home/src" "$home/build"
  git -C "$repo" archive HEAD | tar -x -C "$home/src"
  cd "$home/build"
  ../src/configure --prefix="$home/install" --with-quantum-depth=16 --enable-hdri --enable-openmp --disable-docs \
    --without-perl --without-magick-plus-plus --with-x --disable-static --disable-opencl \
    CFLAGS="-O3 -march=native" > configure.out
  make -j"$(nproc)" > make.out 2>&1
fi
if [[ "${1:-}" != --imref-only ]]; then
  cd "$home/build"
  flags=$(sed -n 's/^CFLAGS = //p' Makefile | head -1); lib=MagickCore/libMagickCore_7_Q16HDRI_la
  rm -f $lib-fx.lo $lib-fourier.lo
  # GCC 13.3 miscompiles GetFunction() at -O3: for() and do() then run their body once, whatever the condition.
  make $lib-fx.lo CFLAGS="$flags -O2" > patch.out 2>&1
  # FFTW for -fft and -ift only: enabled everywhere, it would also replace the exact search of compare -subimage-search.
  make $lib-fourier.lo CFLAGS="$flags -DMAGICKCORE_FFTW_DELEGATE=1" >> patch.out 2>&1
  make -j"$(nproc)" LIBS=-lfftw3 >> patch.out 2>&1
  if [[ "${1:-}" == --patch-only && -n "${IMREF_NO_INSTALL:-}" ]]; then exit 0; fi
  make LIBS=-lfftw3 install > install.out 2>&1
  # DejaVu only: configure lists the fonts of Ghostscript too when they are installed, and the default font would depend on that.
  sed -i -E 's:<include file="type-(ghostscript|urw-base35|urw-base35-type1)\.xml" />::g' "$home"/install/etc/ImageMagick-7/type.xml
fi
export PKG_CONFIG_PATH="$home/install/lib/pkgconfig"
# The private wand headers live in the source tree; generated config headers in the build tree.
gcc -O2 -fopenmp -DHAVE_CONFIG_H -I"$home/build" -I"$home/src" \
  $(pkg-config --cflags MagickWand) "$here/imref/imref.c" -o "$home/imref.new" \
  $(pkg-config --libs MagickWand) -Wl,-rpath,"$home/install/lib"
mv "$home/imref.new" "$home/imref"  # atomic: running harnesses keep the old binary
echo version | "$home/imref"
