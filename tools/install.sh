#!/usr/bin/env bash
# Installs the mod into a BepInEx folder (Gale / r2modman profile or the game folder).
# Usage: tools/install.sh <BepInEx folder> [zip]
#   without zip: the freshly built bin/Release DLL + thunderstore/ files
#   with zip:    a packed Thunderstore zip (e.g. test-builds/HideAndSeekMonster-x.y.z-beta.zip)
# Layout like Gale / r2modman: plugins/HideAndSeekMonster/{manifest.json,…,HideAndSeekMonster/HideAndSeekMonster.dll}
set -euo pipefail
cd "$(dirname "$0")/.."
BEPINEX="${1:?BepInEx folder missing}"
DEST="$BEPINEX/plugins/HideAndSeekMonster"
mkdir -p "$DEST/HideAndSeekMonster"
if [ $# -ge 2 ]; then
  python -c "
import sys, zipfile, os
z = zipfile.ZipFile(sys.argv[1]); dest = sys.argv[2]
for i in z.infolist():
    if i.is_dir(): continue
    n = i.filename
    out = os.path.join(dest, 'HideAndSeekMonster', os.path.basename(n)) if n.startswith('BepInEx/plugins/') else os.path.join(dest, n)
    with open(out, 'wb') as f: f.write(z.read(i))
" "$2" "$DEST"
else
  cp thunderstore/manifest.json thunderstore/icon.png thunderstore/README.md thunderstore/CHANGELOG.md "$DEST/"
  cp bin/Release/netstandard2.1/HideAndSeekMonster.dll "$DEST/HideAndSeekMonster/"
fi
echo "Installed $(python -c "import json,sys;print(json.load(open(sys.argv[1]))['version_number'])" "$DEST/manifest.json") into $DEST"
