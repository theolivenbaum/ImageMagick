#!/usr/bin/env bash
# Builds the reference ImageMagick from this repository's C sources, out of tree, plus the imref oracle.
# Usage: build-reference.sh [--imref-only]      Prefix: $IMREF_HOME (default /opt/im-ref)
# Needs: build tools and dev packages (libjpeg-dev libpng-dev libtiff-dev libwebp-dev zlib1g-dev libbz2-dev
#        liblcms2-dev libfftw3-dev libfreetype-dev libxml2-dev).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); repo=$(cd "$here/../.." && pwd); home=${IMREF_HOME:-/opt/im-ref}
if [[ "${1:-}" != --imref-only ]]; then
  mkdir -p "$home/src" "$home/build"
  git -C "$repo" archive HEAD | tar -x -C "$home/src"
  cd "$home/build"
  ../src/configure --prefix="$home/install" --with-quantum-depth=16 --enable-hdri --enable-openmp --disable-docs \
    --without-perl --without-magick-plus-plus --without-x --disable-static --disable-opencl \
    CFLAGS="-O3 -march=native" > configure.out
  make -j"$(nproc)" > make.out 2>&1
  make install > install.out 2>&1
fi
export PKG_CONFIG_PATH="$home/install/lib/pkgconfig"
# The private wand headers live in the source tree; generated config headers in the build tree.
gcc -O2 -fopenmp -DHAVE_CONFIG_H -I"$home/build" -I"$home/src" \
  $(pkg-config --cflags MagickWand) "$here/imref/imref.c" -o "$home/imref.new" \
  $(pkg-config --libs MagickWand) -Wl,-rpath,"$home/install/lib"
mv "$home/imref.new" "$home/imref"  # atomic: running harnesses keep the old binary
echo version | "$home/imref"
