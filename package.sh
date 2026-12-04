#!/usr/bin/env bash
# Build the release assets into dist/:
#   QCoop-full.zip   everything a new player unzips into the game folder (install/install.ps1 does that):
#                    BepInEx be.793 with the patched core from this PC's working install (stock BepInEx can't load
#                    this Unity 6000.6 game), HotReloader + QCoopUpdater, QCoop, and a BepInEx.cfg with the
#                    base-libraries fix and the console window off. Interop is generated on the player's first launch.
#   QCoop.dll/.pdb, HotReloader.dll, QCoopUpdater.dll + manifest.json (sha256 + target folder per file): what the
#                    in-game updater downloads.
set -euo pipefail
cd "$(dirname "$0")"
GAME="C:/Program Files (x86)/Steam/steamapps/common/Quadrillion Carrots"
DOTNET="${DOTNET:-dotnet}"     # set DOTNET to a dotnet.exe if it is not on PATH
[[ "$DOTNET" == */* ]] && export DOTNET_ROOT="$(dirname "$DOTNET")"; export DOTNET_CLI_TELEMETRY_OPTOUT=1
VERSION=$(grep -oP 'VERSION = "\K[^"]+' QCoop/Plugin.cs)
for p in HotReloader QCoopUpdater QCoop; do "$DOTNET" build $p -c Release -nologo -v q | grep -E " error |rror\(s\)" || true; done
rm -rf dist && mkdir -p dist
cp QCoop/bin/Release/QCoop.dll QCoop/bin/Release/QCoop.pdb HotReloader/bin/Release/HotReloader.dll QCoopUpdater/bin/Release/QCoopUpdater.dll dist/
python - "$GAME" "$VERSION" <<'PY'
import hashlib, json, os, sys, zipfile
game, version = sys.argv[1], sys.argv[2]
import re
def proj_version(proj): return re.search(r"<Version>([^<]+)</Version>", open(f"{proj}/{proj}.csproj").read()).group(1)
files = [("QCoop.pdb", "scripts", version), ("QCoop.dll", "scripts", version),
         ("HotReloader.dll", "plugins", proj_version("HotReloader")), ("QCoopUpdater.dll", "plugins", proj_version("QCoopUpdater"))]
manifest = {"version": version, "files": [
    {"name": n, "target": t, "version": v, "sha256": hashlib.sha256(open(os.path.join("dist", n), "rb").read()).hexdigest()}
    for n, t, v in files]}
json.dump(manifest, open("dist/manifest.json", "w"), indent=2)

cfg = open(os.path.join(game, "BepInEx/config/BepInEx.cfg"), encoding="utf-8").read()
out, section = [], None
for line in cfg.splitlines():
    if line.startswith("["): section = line.strip()
    if section == "[Logging.Console]" and line.startswith("Enabled ="): line = "Enabled = false"
    out.append(line)
cfg = "\n".join(out) + "\n"

with zipfile.ZipFile("dist/QCoop-full.zip", "w", zipfile.ZIP_DEFLATED) as z:
    for item in ["winhttp.dll", "doorstop_config.ini", ".doorstop_version", "dotnet", "BepInEx/core"]:
        p = os.path.join(game, item)
        if not os.path.exists(p): continue
        if os.path.isdir(p):
            for root, _, names in os.walk(p):
                for f in names:
                    full = os.path.join(root, f)
                    z.write(full, os.path.relpath(full, game).replace("\\", "/"))
        else:
            z.write(p, item)
    for n, t, _ in files: z.write(os.path.join("dist", n), f"BepInEx/{t}/{n}")
    z.writestr("BepInEx/config/BepInEx.cfg", cfg)
print("dist:", ", ".join(f"{f} {os.path.getsize('dist/' + f) // 1024} KB" for f in sorted(os.listdir("dist"))))
PY
