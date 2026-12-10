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
cp "$J/wasm/jassub-worker.js" "$OUT/jassub-wasm.js"
cp "$J/wasm/jassub-worker.wasm" "$OUT/jassub-worker.wasm"
cp "$J/default.woff2" "$OUT/default.woff2"
cp node_modules/jassub/LICENSE "$OUT/LICENSE.txt"
echo "JASSUB $V bundled into $OUT (update JassubVersion in StreamController.cs)"
