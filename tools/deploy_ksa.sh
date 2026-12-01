#!/usr/bin/env bash
#
# Builds the KsaBridge mod (src/KsaBridge) and installs it into KSA's user mods folder, and makes sure the game's
# manifest enables it. Refuses while KSA runs: the game locks the mod DLL and rewrites its manifest.
#
#   ./tools/deploy_ksa.sh
#
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
USERDIR="${KSA_USER_DIR:-$USERPROFILE/Documents/My Games/Kitten Space Agency}"
export PATH="$USERPROFILE/.dotnet:$PATH"   # the .NET 10 SDK; the default dotnet is 9

if ps -W 2>/dev/null | grep -qiE '[\/](KSA|StarMap)(\.exe)?$'; then
    echo "error: KSA is running; it locks the mod DLL and rewrites its manifest. Close it first." >&2
    exit 1
fi

if ! BUILD_LOG="$(dotnet build "$REPO/src/KsaBridge/KsaBridge.csproj" -c Release -v quiet -nologo 2>&1)"; then
    echo "$BUILD_LOG" | grep -E " error " | sort -u >&2
    echo "error: build failed; nothing deployed" >&2
    exit 1
fi
OUT="$REPO/src/KsaBridge/bin/Release/net10.0"
DEST="$USERDIR/mods/KsaBridge"
rm -rf "$DEST"
mkdir -p "$DEST"
cp "$OUT/KsaBridge.dll" "$OUT/mod.toml" "$DEST/"

MANIFEST="$USERDIR/manifest.toml"
if ! grep -q 'id = "KsaBridge"' "$MANIFEST"; then
    printf '\n[[mods]]\nid = "KsaBridge"\nenabled = true\n' >> "$MANIFEST"
    echo "enabled KsaBridge in $MANIFEST"
fi
echo "deployed to $DEST"
