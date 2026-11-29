#!/bin/bash
# One-command release script for Red Alert: The Revenge of Dr. Archer
#
# What it does:
#   1. Increments the build number in VERSION & mods/ratc/mod.yaml (e.g. v1.1-b001 -> v1.1-b002)
#   2. Deterministically compiles mods/ratc/OpenRA.Mods.Ratc.dll
#   3. Validates mod YAML (--check-yaml)
#   4. Commits changes, creates a matching git tag, and pushes branch + tags to origin
#   5. Builds the Universal macOS .app & versioned .dmg installer in dist/
#
# Usage:
#   ./release.sh                  # Auto-bump build number (v1.1-b001 -> v1.1-b002) and release
#   ./release.sh v1.2-b001        # Set an explicit version string and release
#   ./release.sh --no-bump        # Release the current VERSION as-is (no increment)
#   ./release.sh --full           # Auto-bump + clean full .NET runtime rebuild for .dmg
#   ./release.sh --no-dmg         # Bump, validate, commit & push only (skip macOS .dmg build)

set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
VERSION_FILE="${ROOT}/VERSION"
MOD_YAML="${ROOT}/mods/ratc/mod.yaml"
ENGINE="${ROOT}/engine"

EXPLICIT_VER=""
DO_BUMP=1
BUILD_DMG=1
FULL_FLAG=""

for arg in "$@"; do
    case "$arg" in
        --no-bump)
            DO_BUMP=0
            ;;
        --no-dmg)
            BUILD_DMG=0
            ;;
        --full)
            FULL_FLAG="--full"
            ;;
        -h|--help)
            sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        -*)
            echo "ERROR: Unknown option: $arg" >&2
            exit 1
            ;;
        *)
            EXPLICIT_VER="$arg"
            ;;
    esac
done

CURRENT_VER="v1.1-b000"
if [ -f "${VERSION_FILE}" ]; then
    CURRENT_VER="$(tr -d '[:space:]' < "${VERSION_FILE}")"
fi

if [ -n "${EXPLICIT_VER}" ]; then
    NEW_VER="${EXPLICIT_VER}"
elif [ "${DO_BUMP}" -eq 0 ]; then
    NEW_VER="${CURRENT_VER}"
else
    # Auto-increment trailing build number: v1.1-b001 -> v1.1-b002 (or v1.1.1 -> v1.1.2)
    NEW_VER="$(python3 -c '
import re, sys
v = sys.argv[1]
m = re.match(r"^(.*-b)(\d+)$", v)
if m:
    prefix, num = m.group(1), m.group(2)
    print(f"{prefix}{int(num) + 1:0{len(num)}d}")
else:
    m2 = re.match(r"^(.*\.)(\d+)$", v)
    if m2:
        print(f"{m2.group(1)}{int(m2.group(2)) + 1}")
    else:
        print(f"{v}-b001")
' "${CURRENT_VER}")"
fi

# Validate filename-safe version (OpenRA uses Metadata.Version in Replay/Save/ModMetadata paths)
if ! printf '%s' "${NEW_VER}" | grep -Eq '^[A-Za-z0-9._-]+$'; then
    echo "ERROR: Version '${NEW_VER}' must contain only letters, digits, '.', '_', or '-'." >&2
    exit 1
fi

echo "============================================================"
echo " Releasing Red Alert: The Revenge of Dr. Archer: ${NEW_VER}"
echo " (previous: ${CURRENT_VER})"
echo "============================================================"

echo "=== [1/5] Stamping VERSION and mods/ratc/mod.yaml -> ${NEW_VER} ==="
printf '%s\n' "${NEW_VER}" > "${VERSION_FILE}"
python3 -c '
import re, sys
path, ver = sys.argv[1], sys.argv[2]
txt = open(path, "r", encoding="utf-8").read()
txt, n1 = re.subn(r"^([ \t]*Version:[ \t]*).*$", rf"\g<1>{ver}", txt, count=1, flags=re.M)
txt, n2 = re.subn(
    r"^([ \t]*WindowTitle:[ \t]*).*$",
    rf"\g<1>OpenRA - Red Alert: The Revenge of Dr. Archer [{ver}]",
    txt, count=1, flags=re.M
)
if n1 != 1 or n2 != 1:
    sys.exit(f"ERROR: Could not update Version ({n1}) or WindowTitle ({n2}) in {path}")
open(path, "w", encoding="utf-8").write(txt)
' "${MOD_YAML}" "${NEW_VER}"

echo "=== [2/5] Compiling mods/ratc/OpenRA.Mods.Ratc.dll ==="
DOTNET="${DOTNET:-$(command -v dotnet || echo /usr/local/share/dotnet/dotnet)}"
if [ -f "${ROOT}/mods/ratc/src/RatcTraits.cs" ] && [ -x "${DOTNET}" ]; then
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
    fi
fi

echo "=== [3/5] Validating mod YAML (--check-yaml) ==="
YAML_OUT="$(cd "${ROOT}" && HOME=/tmp/openra-home ./utility.sh --check-yaml)"
printf '%s\n' "${YAML_OUT}" | grep -E "Error:|Warning:|Testing mod:" || true
if printf '%s\n' "${YAML_OUT}" | grep -Eq "^(Error|Warning):"; then
    echo "ERROR: YAML validation reported errors or warnings. Aborting release." >&2
    exit 1
fi
echo "  YAML validation passed with 0 errors and 0 warnings."

echo "=== [4/5] Committing, tagging (${NEW_VER}), and pushing to origin ==="
cd "${ROOT}"
git add -A
git reset -q -- dist 2>/dev/null || true
if ! git diff --cached --quiet; then
    git commit -m "Release ${NEW_VER}"
else
    echo "  Working tree already clean; tagging current HEAD."
fi
git tag -f "${NEW_VER}"
git -c http.postBuffer=524288000 -c http.version=HTTP/1.1 push origin main
git -c http.postBuffer=524288000 -c http.version=HTTP/1.1 push origin "refs/tags/${NEW_VER}" --force

if [ "${BUILD_DMG}" -eq 1 ]; then
    echo "=== [5/5] Building Universal macOS installer (.dmg) ==="
    if [ -n "${FULL_FLAG}" ]; then
        "${ROOT}/build-mac-app.sh" "${FULL_FLAG}"
    else
        "${ROOT}/build-mac-app.sh"
    fi
else
    echo "=== [5/5] Skipping macOS .dmg build (--no-dmg) ==="
fi

echo ""
echo "============================================================"
echo " RELEASE ${NEW_VER} COMPLETE!"
echo "   - Git pushed to origin/main (tag: ${NEW_VER})"
if [ "${BUILD_DMG}" -eq 1 ]; then
    echo "   - Mac DMG: ${ROOT}/dist/RedAlert-RevengeOfDrArcher-${NEW_VER}-macOS.dmg"
fi
echo "   - Kids on Git:  git pull origin main"
echo "   - Kids on Mac:  install RedAlert-RevengeOfDrArcher-${NEW_VER}-macOS.dmg"
echo "============================================================"
