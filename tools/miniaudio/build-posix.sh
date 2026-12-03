#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
SRC="$SCRIPT_DIR/src/ninjavideo_audio.c"

case "$(uname -s)" in
  Linux)
    OUT_DIR="$SCRIPT_DIR/linux64"
    mkdir -p "$OUT_DIR"
    cc -O2 -std=c11 -fPIC -shared -I"$SCRIPT_DIR/src" "$SRC" -o "$OUT_DIR/libninjavideo_audio.so" -lpthread -lm -ldl
    ;;
  Darwin)
    ARCH="$(uname -m)"
    OUT_DIR="$SCRIPT_DIR/$([ "$ARCH" = "arm64" ] && echo osxarm64 || echo osx64)"
    mkdir -p "$OUT_DIR"
    cc -O2 -std=c11 -fPIC -shared -I"$SCRIPT_DIR/src" "$SRC" -o "$OUT_DIR/libninjavideo_audio.dylib" \
      -framework CoreAudio -framework AudioToolbox -framework CoreFoundation -lpthread -lm
    ;;
esac
