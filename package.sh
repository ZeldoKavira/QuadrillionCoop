#!/usr/bin/env bash
# Build dist/QCoop-<version>-full.zip: everything a friend needs, unzipped into their Quadrillion Carrots folder.
# Taken from this PC's working install: BepInEx be.793 with the swapped Cpp2IL/AsmResolver/Il2CppInterop core
# (stock BepInEx can't load this Unity 6000.6 game), HotReloader, QCoop and BepInEx.cfg (base-libs URL fix).
# Interop assemblies are not included; BepInEx generates them on the first launch (about a minute).
set -euo pipefail
cd "$(dirname "$0")"
GAME="C:/Program Files (x86)/Steam/steamapps/common/Quadrillion Carrots"
VERSION=$(grep -oP 'VERSION = "\K[^"]+' QCoop/Plugin.cs)
mkdir -p dist
OUT="dist/QCoop-$VERSION-full.zip"
python - "$GAME" "$OUT" <<'PY'
import os, sys, zipfile
game, out = sys.argv[1], sys.argv[2]
items = ["winhttp.dll", "doorstop_config.ini", ".doorstop_version", "dotnet", "BepInEx/core",
         "BepInEx/plugins/HotReloader.dll", "BepInEx/scripts/QCoop.dll", "BepInEx/config/BepInEx.cfg"]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for it in items:
        p = os.path.join(game, it)
        if not os.path.exists(p): continue
        if os.path.isdir(p):
            for root, _, files in os.walk(p):
                for f in files:
                    full = os.path.join(root, f)
                    z.write(full, os.path.relpath(full, game))
        else:
            z.write(p, it)
print(out, os.path.getsize(out) // (1024 * 1024), "MB")
PY
