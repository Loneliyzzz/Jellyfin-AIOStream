#!/bin/sh
# Rebuilds the bundled JASSUB (libass for the browser) in Jellyfin.Plugin.AioStream/Web/jassub.
# Usage: sh tools/build-jassub.sh [version]   (needs Node.js)
set -e
V="${1:-2.5.38}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/Jellyfin.Plugin.AioStream/Web/jassub"
TMP="$(mktemp -d)"
cd "$TMP"
npm init -y >/dev/null
npm i "jassub@$V" esbuild --no-audit --no-fund >/dev/null
J=node_modules/jassub/dist
npx esbuild "$J/jassub.js" --bundle --format=esm --minify --target=es2020 --outfile="$OUT/jassub.js"
npx esbuild "$J/worker/worker.js" --bundle --format=esm --minify --target=es2020 --outfile="$OUT/jassub-worker.js"
# Patch: a "desynchronized" (low-latency) canvas can be shown by Chrome on Windows as a GPU overlay that
# loses transparency outside fullscreen, covering the video with a black box. Use normal canvases.
sed -i 's/desynchronized:!0/desynchronized:!1/g' "$OUT/jassub-worker.js"
grep -q 'desynchronized:!0' "$OUT/jassub-worker.js" && { echo "desynchronized patch failed"; exit 1; }
cp "$J/wasm/jassub-worker.js" "$OUT/jassub-wasm.js"
cp "$J/wasm/jassub-worker.wasm" "$OUT/jassub-worker.wasm"
cp "$J/default.woff2" "$OUT/default.woff2"
cp node_modules/jassub/LICENSE "$OUT/LICENSE.txt"
echo "JASSUB $V bundled into $OUT (update JassubVersion in StreamController.cs: <version>.<patch level>)"
