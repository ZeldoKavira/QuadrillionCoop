#!/usr/bin/env bash
# Build and hot-deploy into the PC game.
#
#   ./deploy.sh              build QCoop -> BepInEx/scripts (HotReloader swaps it in ~2 s, game stays open)
#   ./deploy.sh --plugins    also build HotReloader + QCoopUpdater -> BepInEx/plugins (needs a game restart)
#   ./deploy.sh --log        tail the BepInEx log afterwards
set -euo pipefail
cd "$(dirname "$0")"

GAME="/c/Program Files (x86)/Steam/steamapps/common/Quadrillion Carrots"
DOTNET="${DOTNET:-dotnet}"     # set DOTNET to a dotnet.exe if it is not on PATH
[[ "$DOTNET" == */* ]] && export DOTNET_ROOT="$(dirname "$DOTNET")"; export DOTNET_CLI_TELEMETRY_OPTOUT=1

PLUGINS=0; LOG=0
for a in "$@"; do case "$a" in --plugins) PLUGINS=1 ;; --log) LOG=1 ;; esac; done

[[ -d refs/interop ]] || { echo "refs/interop missing: launch the game once with BepInEx, then ./refs.sh"; exit 1; }

if (( PLUGINS )); then
    "$DOTNET" build HotReloader -c Release -nologo -v q
    "$DOTNET" build QCoopUpdater -c Release -nologo -v q
    cp HotReloader/bin/Release/HotReloader.dll QCoopUpdater/bin/Release/QCoopUpdater.dll "$GAME/BepInEx/plugins/"
fi
"$DOTNET" build QCoop -c Release -nologo -v q
# pdb first: the reloader picks the dll up once it stops changing, and loads the pdb beside it
cp QCoop/bin/Release/QCoop.pdb "$GAME/BepInEx/scripts/"
cp QCoop/bin/Release/QCoop.dll "$GAME/BepInEx/scripts/"
echo "Deployed."
(( LOG )) && { sleep 4; tail -n 20 "$GAME/BepInEx/LogOutput.log"; }
exit 0
