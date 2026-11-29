#!/bin/bash
# One-command Universal macOS .app & .dmg packager for Red Alert: The Revenge of Dr. Archer
# Usage:
#   ./build-mac-app.sh          # Fast rebuild (reuses existing .NET 6 runtimes in dist/ if present)
#   ./build-mac-app.sh --full   # Clean full rebuild (re-publishes self-contained arm64 + x86_64 .NET runtimes)

set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
ENGINE="${ROOT}/engine"
DIST="${ROOT}/dist"
APP_NAME="Red Alert - The Revenge of Dr. Archer.app"
APP="${DIST}/${APP_NAME}"
CONTENTS="${APP}/Contents"
MACOS="${CONTENTS}/MacOS"
RES="${CONTENTS}/Resources"
ART="${ROOT}/packaging/artwork"
DMG_SRC="${DIST}/dmg_stage"
if [ -f "${ROOT}/VERSION" ]; then
    APP_VERSION="$(tr -d '[:space:]' < "${ROOT}/VERSION")"
else
    APP_VERSION="$(awk -F': *' '/^[[:space:]]*Version:/ { print $2; exit }' "${ROOT}/mods/ratc/mod.yaml" | tr -d '\r[:space:]')"
fi
APP_VERSION="${APP_VERSION:-dev}"
DMG_OUT="${DIST}/RedAlert-RevengeOfDrArcher-${APP_VERSION}-macOS.dmg"
ENT="${ENGINE}/packaging/macos/entitlements.plist"
TAG="${1:-}"
FULL_REBUILD=0
if [ "${TAG}" = "--full" ]; then
    FULL_REBUILD=1
fi

DOTNET="${DOTNET:-$(command -v dotnet || echo /usr/local/share/dotnet/dotnet)}"
if [ ! -x "${DOTNET}" ]; then
    echo "ERROR: dotnet not found. Install .NET SDK or set DOTNET=/path/to/dotnet." >&2
    exit 1
fi

echo "=== [1/5] Checking mod DLL (OpenRA.Mods.Ratc.dll) ==="
if [ -f "${ROOT}/mods/ratc/src/RatcTraits.cs" ]; then
    NET6_DIR="$(dirname "${DOTNET}")/shared/Microsoft.NETCore.App"
    NET6_VER="$(ls -1 "${NET6_DIR}" 2>/dev/null | grep '^6\.' | sort -V | tail -n 1 || true)"
    CSC_DLL="$(find "$(dirname "${DOTNET}")/sdk" -name csc.dll 2>/dev/null | sort -V | tail -n 1 || true)"
    if [ -n "${NET6_VER}" ] && [ -n "${CSC_DLL}" ] && [ -f "${ENGINE}/bin/OpenRA.Game.dll" ]; then
        REFS=()
        for dll in "${NET6_DIR}/${NET6_VER}"/System.*.dll "${NET6_DIR}/${NET6_VER}"/netstandard.dll "${NET6_DIR}/${NET6_VER}"/mscorlib.dll; do
            [ -f "$dll" ] && REFS+=(-r:"$dll")
        done
        REFS+=(
            -r:"${ENGINE}/bin/Eluant.dll"
            -r:"${ENGINE}/bin/OpenRA.Game.dll"
            -r:"${ENGINE}/bin/OpenRA.Mods.Common.dll"
            -r:"${ENGINE}/bin/OpenRA.Mods.Cnc.dll"
        )
        "${DOTNET}" "${CSC_DLL}" -nologo -deterministic -target:library -langversion:10 -optimize+ \
            -out:"${ROOT}/mods/ratc/OpenRA.Mods.Ratc.dll" \
            "${REFS[@]}" "${ROOT}/mods/ratc/src/RatcTraits.cs"
        echo "  Compiled mods/ratc/OpenRA.Mods.Ratc.dll cleanly."
    else
        echo "  Using existing precompiled mods/ratc/OpenRA.Mods.Ratc.dll."
    fi
fi

NEED_RUNTIME=0
if [ "${FULL_REBUILD}" -eq 1 ] || [ ! -f "${MACOS}/arm64/OpenRA.dll" ] || [ ! -f "${MACOS}/x86_64/OpenRA.dll" ] || [ ! -f "${MACOS}/Launcher" ]; then
    NEED_RUNTIME=1
fi

if [ "${NEED_RUNTIME}" -eq 1 ]; then
    echo "=== [2/5] Publishing self-contained Universal (.NET 6 arm64 + x86_64) engine runtimes ==="
    rm -rf "${APP}" "${DIST}/stage_arm64" "${DIST}/stage_x64"
    mkdir -p "${DIST}/stage_arm64" "${DIST}/stage_x64" "${MACOS}/arm64" "${MACOS}/x86_64" "${RES}/mods"

    (cd "${ENGINE}" && "${DOTNET}" publish -c Release -p:TargetPlatform=osx-arm64 -p:CopyGenericLauncher=True -p:CopyCncDll=True -p:CopyD2kDll=False -r osx-arm64 -p:PublishDir="${DIST}/stage_arm64" --self-contained true)
    (cd "${ENGINE}" && "${DOTNET}" publish -c Release -p:TargetPlatform=osx-x64   -p:CopyGenericLauncher=True -p:CopyCncDll=True -p:CopyD2kDll=False -r osx-x64   -p:PublishDir="${DIST}/stage_x64"   --self-contained true)

    cp -R "${DIST}/stage_arm64/"* "${MACOS}/arm64/"
    cp -R "${DIST}/stage_x64/"*   "${MACOS}/x86_64/"
    rm -rf "${DIST}/stage_arm64" "${DIST}/stage_x64"
    find "${MACOS}" -name "*.pdb" -delete

    echo "  Compiling Universal macOS Launcher & apphosts..."
    clang "${ENGINE}/packaging/macos/apphost.c"  -o "${MACOS}/apphost-x86_64" -framework AppKit -target x86_64-apple-macos10.15
    clang "${ENGINE}/packaging/macos/apphost.c"  -o "${MACOS}/apphost-arm64"  -framework AppKit -target arm64-apple-macos10.15
    clang "${ENGINE}/packaging/macos/launcher.m" -o "${MACOS}/Launcher-x86_64" -framework AppKit -target x86_64-apple-macos10.15
    clang "${ENGINE}/packaging/macos/launcher.m" -o "${MACOS}/Launcher-arm64"  -framework AppKit -target arm64-apple-macos10.15
    lipo -create -output "${MACOS}/Launcher" "${MACOS}/Launcher-x86_64" "${MACOS}/Launcher-arm64"
    rm -f "${MACOS}/Launcher-x86_64" "${MACOS}/Launcher-arm64"

    echo "  Ad-hoc signing native Mach-O binaries & dylibs..."
    for arch in arm64 x86_64; do
        find "${MACOS}/${arch}" -type f -name "*.dylib" -exec codesign --force --sign - {} \;
        for bin in OpenRA OpenRA.Server OpenRA.Utility createdump; do
            [ -f "${MACOS}/${arch}/${bin}" ] && codesign --force --sign - --entitlements "${ENT}" "${MACOS}/${arch}/${bin}"
        done
    done
    codesign --force --sign - --entitlements "${ENT}" "${MACOS}/apphost-arm64"
    codesign --force --sign - --entitlements "${ENT}" "${MACOS}/apphost-x86_64"
    codesign --force --sign - --entitlements "${ENT}" "${MACOS}/Launcher"
else
    echo "=== [2/5] Reusing existing Universal arm64 + x86_64 runtimes (use --full to rebuild) ==="
fi

echo "=== [3/5] Updating Info.plist, icon, engine data, and latest RATC mod files (${APP_VERSION}) ==="
VER_TAG="${APP_VERSION}"
echo "APPL????" > "${CONTENTS}/PkgInfo"
sed \
  -e "s|{DEV_VERSION}|${VER_TAG}|g" \
  -e "s|{FAQ_URL}|https://wiki.openra.net/FAQ|g" \
  -e "s|{MOD_ID}|ratc|g" \
  -e "s|{MINIMUM_SYSTEM_VERSION}|10.15|g" \
  -e "s|{MOD_NAME}|Red Alert - The Revenge of Dr. Archer|g" \
  -e "s|{JOIN_SERVER_URL_SCHEME}|openra-ratc|g" \
  -e "s|<string>{DISCORD_URL_SCHEME}</string>||g" \
  "${ENGINE}/packaging/macos/Info.plist.in" > "${CONTENTS}/Info.plist"

mkdir -p "${RES}/mods"
for f in VERSION AUTHORS COPYING IP2LOCATION-LITE-DB1.IPV6.BIN.ZIP "global mix database.dat"; do
    [ -f "${ENGINE}/${f}" ] && cp -f "${ENGINE}/${f}" "${RES}/"
done
rm -rf "${RES}/glsl" "${RES}/mods/common" "${RES}/mods/ra" "${RES}/mods/modcontent" "${RES}/mods/ratc"
cp -R  "${ENGINE}/glsl"            "${RES}/"
cp -R  "${ENGINE}/mods/common"     "${RES}/mods/"
cp -R  "${ENGINE}/mods/ra"         "${RES}/mods/"
cp -R  "${ENGINE}/mods/modcontent" "${RES}/mods/"
cp -LR "${ROOT}/mods/ratc"         "${RES}/mods/"
find "${RES}" -name ".DS_Store" -delete

if [ ! -f "${RES}/ratc.icns" ] || [ "${FULL_REBUILD}" -eq 1 ]; then
    ICONSET="${DIST}/ratc.iconset"
    rm -rf "${ICONSET}"
    mkdir -p "${ICONSET}"
    cp "${ART}/icon_16x16.png"   "${ICONSET}/icon_16x16.png"
    cp "${ART}/icon_32x32.png"   "${ICONSET}/icon_16x16@2x.png"
    cp "${ART}/icon_32x32.png"   "${ICONSET}/icon_32x32.png"
    cp "${ART}/icon_64x64.png"   "${ICONSET}/icon_32x32@2x.png"
    cp "${ART}/icon_128x128.png" "${ICONSET}/icon_128x128.png"
    cp "${ART}/icon_256x256.png" "${ICONSET}/icon_128x128@2x.png"
    cp "${ART}/icon_256x256.png" "${ICONSET}/icon_256x256.png"
    cp "${ART}/icon_512x512.png" "${ICONSET}/icon_256x256@2x.png"
    cp "${ART}/icon_512x512.png" "${ICONSET}/icon_512x512.png"
    cp "${ART}/icon_1024x1024.png" "${ICONSET}/icon_512x512@2x.png"
    iconutil --convert icns "${ICONSET}" -o "${RES}/ratc.icns" || \
        python3 -c "from PIL import Image; Image.open('${ART}/icon_1024x1024.png').convert('RGBA').save('${RES}/ratc.icns', format='ICNS', sizes=[(16,16),(32,32),(64,64),(128,128),(256,256),(512,512),(1024,1024)])"
    rm -rf "${ICONSET}"
fi

echo "=== [4/5] Smoke-testing bundled app runtime (YAML & mod load check) ==="
HOST_ARCH="$(uname -m)"
TEST_BIN="${MACOS}/arm64/OpenRA.Utility"
[ "${HOST_ARCH}" = "x86_64" ] && TEST_BIN="${MACOS}/x86_64/OpenRA.Utility"
(cd "${RES}" && ENGINE_DIR="${RES}" "${TEST_BIN}" ratc --check-yaml | grep -E "Error:|Warning:|Testing mod:" || true)

echo "=== [5/5] Creating shareable compressed macOS installer (.dmg) ==="
rm -rf "${DMG_SRC}" "${DMG_OUT}"
mkdir -p "${DMG_SRC}"
cp -R "${APP}" "${DMG_SRC}/"
ln -s /Applications "${DMG_SRC}/Applications"

cat > "${DMG_SRC}/README - How to Open on Mac.txt" << 'EOF'
RED ALERT: THE REVENGE OF DR. ARCHER (macOS Universal App)
==========================================================

Works on Apple Silicon (M1/M2/M3/M4) AND Intel Macs (macOS 10.15+).
No .NET or OpenRA installation required!

HOW TO INSTALL & PLAY:
1. Drag "Red Alert - The Revenge of Dr. Archer.app" into the "Applications" folder.
2. FIRST LAUNCH (macOS Security Notice):
   Because this is an independent mod without a paid Apple Developer certificate,
   macOS may warn "cannot be verified" or "cannot be opened" the first time.
   - Right-click (or Control-click) the app in Applications and choose "Open".
   - If macOS Sequoia+ still blocks it, open:
       System Settings -> Privacy & Security -> scroll down -> click "Open Anyway".
   (Or run in Terminal: xattr -dr com.apple.quarantine "/Applications/Red Alert - The Revenge of Dr. Archer.app")
3. FIRST-TIME GAME FILES:
   If you don't already have Red Alert 1 base files installed, the game will
   automatically prompt to download EA's freeware Red Alert files (~15 MB, one-time).
   Click "Quick Install" and you're ready to play!
EOF

hdiutil create -volname "Revenge of Dr. Archer ${APP_VERSION}" -srcfolder "${DMG_SRC}" -ov -format UDZO "${DMG_OUT}"
rm -rf "${DMG_SRC}"

echo ""
echo "DONE! Ready to share:"
echo "  DMG: ${DMG_OUT} ($(du -h "${DMG_OUT}" | awk '{print $1}'))"
echo "  APP: ${APP} ($(du -sh "${APP}" | awk '{print $1}'))"
