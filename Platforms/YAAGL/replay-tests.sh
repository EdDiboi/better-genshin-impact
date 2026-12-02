#!/usr/bin/env bash
set -euo pipefail
repo=$(cd "$(dirname "$0")/../.." && pwd)
out="${1:?Usage: replay-tests.sh BUILD_DIRECTORY ABSOLUTE_WINE_LOADER}"
wine="${2:?Pass the Wine loader and set WINEPREFIX to the test prefix}"
mkdir -p "$out"
out=$(cd "$out" && pwd)
cd "$repo"
git submodule update --init --depth 1 Test/BetterGenshinImpact.UnitTest/Assets
# The upstream image tests resolve their recorded game frames three levels above the executable.
if [[ ! -e "$out/Assets" ]]; then ln -s "$repo/Test/BetterGenshinImpact.UnitTest/Assets" "$out/Assets"; fi
dotnet publish Test/YaaglReplay/YaaglReplay.csproj -c Release -r win-x64 --self-contained true \
  -p:Platform=x64 -p:YaaglBuild=true -p:EnableWindowsTargeting=true -o "$out/bin/Release/app"
cd "$out/bin/Release/app"
"$wine" "$PWD/YaaglReplay.exe"
