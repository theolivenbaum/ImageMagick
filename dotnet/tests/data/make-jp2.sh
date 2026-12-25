#!/bin/bash
# Codestreams with options that ImageMagick cannot write. Needs opj_compress 2.5.0 and magick: make-jp2.sh OPJ_COMPRESS MAGICK
set -e
cd "$(dirname "$0")/jp2"; B=$1; M=$2; T=$(mktemp -d)
$M -size 83x61 plasma:tomato-steelblue -seed 5 -attenuate .3 +noise gaussian -depth 8 $T/a.ppm
$M $T/a.ppm -colorspace Gray $T/a.pgm
python3 -I - $T <<'P'
import sys
T = sys.argv[1]
open(T + "/yuv.raw", "wb").write(bytes((x * 3 + y * c) & 255 for c in (1, 2, 3) for y in range(48 if c == 1 else 24) for x in range(64 if c == 1 else 32)))
open(T + "/s12.raw", "wb").write(b"".join((((x * y >> 1) + x * 13) % 4096 - 2048 ^ x * y * 7 & 63).to_bytes(2, "big", signed=True) for y in range(41) for x in range(53)))
open(T + "/m6.raw", "wb").write(bytes((x * 3 + y * c) & 255 for c in range(1, 7) for y in range(24) for x in range(32)))
P
c() { n=$1; shift; "$B" "$@" -o $n.j2k > /dev/null; }
c styles-lossless -i $T/a.pgm -M 63 -b 32,16
c styles-lossy -i $T/a.ppm -I -r 20,8,3 -M 55
c bypass -i $T/a.pgm -M 1 -r 6,2
c tiles-cprl -i $T/a.ppm -I -n 4 -p CPRL -r 20,4 -t 37,31 -T 3,5 -d 11,13
c tiles-rpcl -i $T/a.ppm -p RPCL -t 37,31 -T 3,5 -d 11,13 -c [32,32],[16,16] -b 8,8 -n 3
c tiles-pcrl -i $T/a.pgm -p PCRL -t 50,50 -c [32,16],[16,16],[8,8] -b 4,16 -n 4 -r 10,2
c parts -i $T/a.ppm -n 5 -TP R -t 50,50 -r 10,3
c sop-eph -i $T/a.ppm -n 4 -r 10,3 -SOP -EPH
c roi -i $T/a.ppm -I -r 10,4 -ROI c=1,U=7
c poc -i $T/a.ppm -n 5 -r 8,2 -POC T1=0,0,1,5,3,CPRL/T1=0,0,2,5,3,RPCL
c yuv420 -i $T/yuv.raw -F 64,48,3,8,u@1x1:2x2:2x2
c signed12 -i $T/s12.raw -F 53,41,1,12,s
c components6 -i $T/m6.raw -F 32,24,6,8,u -n 4
rm -r $T
