#!/usr/bin/env bash
set -euo pipefail
src=$(cd "$(dirname "$0")" && pwd)
app="${1:?Usage: build-host.sh OUTPUT_FOLDER}/BetterGI for YAAGL.app"
mkdir -p "$app/Contents/MacOS"
cp "$src/Info.plist" "$app/Contents/"
"${CC:-clang}" -arch "${HOST_ARCH:-arm64}" -mmacosx-version-min=15.0 -fobjc-arc -fblocks -O2 -Wall -Wextra -Werror \
  -framework Cocoa -framework CoreGraphics -framework CoreVideo -framework CoreMedia \
  -framework CoreFoundation -framework ScreenCaptureKit "$src/main.m" "$src/CaptureServer.m" \
  -o "$app/Contents/MacOS/BetterGIHost"
if [[ $(uname -s) == Darwin ]]; then
  codesign --force --sign "${SIGN_IDENTITY:--}" "$app"
  codesign --verify --strict "$app"
else
  "${RCODESIGN:?Set RCODESIGN to the apple-codesign executable when cross compiling}" sign "$app"
fi
