#!/usr/bin/env bash
# Publish a release: ./release.sh   (bump VERSION in QCoop/Plugin.cs + <Version> in QCoop/QCoop.csproj first)
# Builds locally (the game's interop assemblies can't go in a public repo, so there is no CI build), tags vX.Y.Z,
# pushes, and creates the GitHub release with the assets from package.sh. Players' updaters pick it up within
# ~15 minutes, or immediately when they hit a version mismatch.
set -euo pipefail
cd "$(dirname "$0")"
GH="${GH:-gh}"
VERSION=$(grep -oP 'VERSION = "\K[^"]+' QCoop/Plugin.cs)
grep -q "<Version>$VERSION</Version>" QCoop/QCoop.csproj || { echo "QCoop.csproj <Version> doesn't match $VERSION"; exit 1; }
[[ -z "$(git status --porcelain)" ]] || { echo "Commit your changes first."; exit 1; }
git rev-parse "v$VERSION" >/dev/null 2>&1 && { echo "v$VERSION already exists - bump the version."; exit 1; }
./package.sh
NOTES="${1:-Quadrillion Co-op $VERSION}"
git tag "v$VERSION"
git push origin main "v$VERSION"
"$GH" release create "v$VERSION" dist/QCoop-full.zip dist/manifest.json dist/QCoop.dll dist/QCoop.pdb dist/HotReloader.dll dist/QCoopUpdater.dll \
    --title "Quadrillion Co-op $VERSION" --notes "$NOTES"
echo "Released v$VERSION"
