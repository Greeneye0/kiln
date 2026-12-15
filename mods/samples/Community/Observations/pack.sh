#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# No provider DLL is a build input. Compare all generated public references after packing.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?"usage: pack.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
mkdir -p "$out"
build() {
    local name=$1 dest=$2
    shift 2
    dotnet build "$here/$name/$name.csproj" -c Release -nologo -v quiet -m:4 -t:KilnPack -p:KilnPackageOutputPath="$dest" "$@"
}
for name in Guide Pulse Watcher Voyager Pioneer; do
    build "$name" "$out"
    case "$name" in
        Watcher|Voyager|Pioneer)
            file="$(printf '%s' "$name" | tr '[:upper:]' '[:lower:]').contract.json"
            cmp "$here/contracts/$file" "$here/$name/obj/Release/net10.0/$file"
            cp "$here/contracts/$file" "$out/"
            ;;
    esac
done
if [[ "${KILN_OBSERVATION_CONTROLS:-}" = 1 ]]; then
    build Guide "$out/controls" -p:KilnLateFailure=true
    build Watcher "$out/controls" -p:KilnFaultFixture=true
    (cd "$out" && sha256sum controls/*.kiln > control-checksums.sha256)
fi
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
