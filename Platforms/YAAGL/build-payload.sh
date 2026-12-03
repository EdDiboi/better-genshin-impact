#!/usr/bin/env bash
set -euo pipefail
src=$(cd "$(dirname "$0")" && pwd)
out="${1:?Usage: build-payload.sh OUTPUT_FOLDER}"
mkdir -p "$out"
out=$(cd "$out" && pwd)
cd "$src/../.."
# Publishing the probe also publishes its BetterGI project reference, with both apphosts and assets.
dotnet publish Test/YaaglProbe/YaaglProbe.csproj -c Release -r win-x64 --self-contained true \
  -p:Platform=x64 -p:YaaglBuild=true -p:EnableWindowsTargeting=true -o "$out/BetterGI"
for file in BetterGI.exe BetterGI.dll BetterGI.runtimeconfig.json YaaglProbe.exe Assets/Model/Domain/bgi_tree.onnx; do
  test -s "$out/BetterGI/$file"
done
python3 "$src/web-assets.py" "$out/BetterGI"
cp LICENSE "$out/BetterGI/LICENSE"
cp "$src/NOTICE.md" "$out/NOTICE.md"
