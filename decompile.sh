#!/usr/bin/env bash
# Dump Quadrillion Carrots IL2CPP code into decomp/ (git-ignored). Re-run after a game update.
#   decomp/dummy/   stub DLLs (signatures)          decomp/cs/   one .cs per type
#   decomp/isil/    per-method disassembly + ISIL   Helpers: ./sig.sh Type, ./isil.sh Type MethodRegex
# Uses tools/il2dump (our own wrapper around the Cpp2IL.Core dev package; the 2022.1 release can't read metadata v108).
set -euo pipefail
cd "$(dirname "$0")"
GAME="C:/Program Files (x86)/Steam/steamapps/common/Quadrillion Carrots"
DOTNET="${DOTNET:-dotnet}"     # set DOTNET to a dotnet.exe if it is not on PATH
[[ "$DOTNET" == */* ]] && export DOTNET_ROOT="$(dirname "$DOTNET")"; export DOTNET_CLI_TELEMETRY_OPTOUT=1
"$DOTNET" build tools/il2dump -c Release -nologo -v q
"$DOTNET" build tools/decomp -c Release -nologo -v q
rm -rf decomp
"$DOTNET" tools/il2dump/bin/Release/net8.0/il2dump.dll "$GAME" Quadrillion_Carrots decomp
for asm in Assembly-CSharp TryMyGames.Common TryMyGames.Platform TryMyGames.Platform.Steam TryMyGames.UIManager ECM2; do
    "$DOTNET" tools/decomp/bin/Release/net8.0/decomp.dll "decomp/dummy/$asm.dll" dumpall "decomp/cs/$asm"
done
echo "Done."
