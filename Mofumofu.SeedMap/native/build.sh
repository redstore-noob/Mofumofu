#!/bin/sh
# This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
# Copyright (c) 2026 RZeroF1.
# If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
set -eu

SRC=$(CDPATH= cd -- "$(dirname -- "$0")/cubiomes" && pwd)
OUT=${1:?usage: build.sh <output-directory> <runtime-identifier>}
RID=${2:?usage: build.sh <output-directory> <runtime-identifier>}
mkdir -p "$OUT"
OUT=$(CDPATH= cd -- "$OUT" && pwd)
CC=${CC:-cc}

case "$RID" in
  linux-x64) ARCH_FLAGS="-m64" ;;
  linux-arm64) ARCH_FLAGS="-march=armv8-a" ;;
  osx-x64) ARCH_FLAGS="-arch x86_64" ;;
  osx-arm64) ARCH_FLAGS="-arch arm64" ;;
  *) echo "Unsupported runtime identifier: $RID" >&2; exit 1 ;;
esac

case "$RID" in
  linux-*)
    "$CC" -std=c11 -O2 -fwrapv -fno-strict-aliasing -ffp-contract=off -fno-fast-math -fPIC $ARCH_FLAGS \
      -I"$SRC" \
      "$SRC/seedmap.c" "$SRC/terrain.c" \
      "$SRC/upstream/generator.c" "$SRC/upstream/layers.c" "$SRC/upstream/biomenoise.c" \
      "$SRC/upstream/biomes.c" "$SRC/upstream/noise.c" "$SRC/upstream/finders.c" "$SRC/upstream/util.c" \
      -shared -Wl,-soname,librzero_seedmap.so -lm -o "$OUT/librzero_seedmap.so"
    ;;
  osx-*)
    "$CC" -std=c11 -O2 -fwrapv -fno-strict-aliasing -ffp-contract=off -fno-fast-math -fPIC $ARCH_FLAGS \
      -I"$SRC" \
      "$SRC/seedmap.c" "$SRC/terrain.c" \
      "$SRC/upstream/generator.c" "$SRC/upstream/layers.c" "$SRC/upstream/biomenoise.c" \
      "$SRC/upstream/biomes.c" "$SRC/upstream/noise.c" "$SRC/upstream/finders.c" "$SRC/upstream/util.c" \
      -dynamiclib -Wl,-install_name,@rpath/librzero_seedmap.dylib -lm -o "$OUT/librzero_seedmap.dylib"
    ;;
esac
