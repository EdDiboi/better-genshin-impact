#!/usr/bin/env bash
set -euo pipefail
src=$(cd "$(dirname "$0")" && pwd)
app="${1:?Usage: build-host.sh OUTPUT_FOLDER}/BetterGI for YAAGL.app"
mkdir -p "$app/Contents/MacOS"
cp "$src/Info.plist" "$app/Contents/"
# CI stamps its run number so BetterGI can tell whether a published package is newer than the installed one.
build_number="${BUILD_NUMBER:-0}"
[[ $build_number =~ ^[0-9]+$ ]] || { echo "BUILD_NUMBER must be a number" >&2; exit 1; }
sed -i.bak -e "s|<key>CFBundleVersion</key><string>[0-9]*</string>|<key>CFBundleVersion</key><string>$build_number</string>|" \
  ${UPDATE_REPOSITORY:+-e "s|<key>BetterGIUpdateRepository</key><string>[^<]*</string>|<key>BetterGIUpdateRepository</key><string>$UPDATE_REPOSITORY</string>|"} \
  "$app/Contents/Info.plist"
rm "$app/Contents/Info.plist.bak"
"${CC:-clang}" -arch "${HOST_ARCH:-arm64}" -mmacosx-version-min=15.0 -fobjc-arc -fblocks -O2 -Wall -Wextra -Werror \
  -framework Cocoa -framework CoreGraphics -framework CoreVideo -framework CoreMedia \
  -framework CoreFoundation -framework IOKit -framework ScreenCaptureKit -framework WebKit "$src/main.m" "$src/CaptureServer.m" "$src/WebWindow.m" \
  -o "$app/Contents/MacOS/BetterGIHost"
if [[ $(uname -s) == Darwin ]]; then
  codesign --force --sign "${SIGN_IDENTITY:--}" "$app"
  codesign --verify --strict "$app"
else
  "${RCODESIGN:?Set RCODESIGN to the apple-codesign executable when cross compiling}" sign "$app"
fi
