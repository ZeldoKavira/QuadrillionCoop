#!/usr/bin/env bash
# Copy BepInEx core + the interop assemblies BepInEx generated in the game folder into refs/ for building.
# Re-run after a game update (BepInEx regenerates interop on the first launch after one).
set -euo pipefail
cd "$(dirname "$0")"
GAME="/c/Program Files (x86)/Steam/steamapps/common/Quadrillion Carrots"
rm -rf refs/core refs/interop && mkdir -p refs
cp -r "$GAME/BepInEx/core" refs/core
cp -r "$GAME/BepInEx/interop" refs/interop
# TerraFX is 17 MB of Windows headers nothing here compiles against
rm -f refs/core/TerraFX.Interop.Windows.dll
echo "refs: $(ls refs/core | wc -l) core, $(ls refs/interop | wc -l) interop"
