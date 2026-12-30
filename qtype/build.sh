#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$ROOT/.." && pwd)"
DIST="$ROOT/dist"
DATA_SRC="$REPO_ROOT/engine/data"
DATA_DST="$DIST/data"

mkdir -p "$DIST" "$DATA_DST"
rm -f "$DIST"/qtype.exe "$DIST"/*.pdb

echo "==> Publishing qtype (win-x64 framework-dependent single-file)..."
dotnet publish "$ROOT/src/QType.App/QType.App.csproj" \
  -c Release -r win-x64 --no-self-contained -o "$DIST" \
  -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -v minimal

rm -f "$DIST"/*.pdb

echo "==> Syncing stock engine tables in $DATA_DST (preserving any personal files)..."
for js in words-en.js words-cs.js words-ext-en.js words-ext-cs.js bigrams-en.js bigrams-cs.js trigrams-en.js trigrams-cs.js; do
  if [ ! -f "$DATA_DST/$js.gz" ] || [ "$DATA_SRC/$js" -nt "$DATA_DST/$js.gz" ]; then
    gzip -9 -c "$DATA_SRC/$js" > "$DATA_DST/$js.gz"
  fi
done
cp -u "$DATA_SRC/lm-en.bin" "$DATA_DST/lm-en.bin"
cp -u "$DATA_SRC/lm-cs.bin" "$DATA_DST/lm-cs.bin"

echo ""
echo "Ready in $DIST:"
ls -lh "$DIST"
