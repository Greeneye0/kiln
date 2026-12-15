#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Synthetic server only. The migration deliberately supplies no production alias.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here"
out=${1:?"usage: prove.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
mkdir -p "$out"
build() {
    local name=$1
    shift
    dotnet build "$name/$name.csproj" -m:4 -c Release -t:KilnPack -v quiet --nologo -p:KilnPackageOutputPath="$out" "$@"
}
# Neither client needs provider code to compile. Both are built only once.
build Pilot
build PilotCore
for version in Original Forward Missing; do
    build VoyageRelay -p:Edition="$version"
    ref=VoyageRelay/obj/Release/net10.0/voyager.contract.json
    if [[ "$version" != Missing ]]; then cmp voyager.contract.json "$ref"; fi
    cp "$ref" "$out/$version.contract.json"
done
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
export KILN_ADOPTION_PACKAGES="$out"
bash "$here/../native-site.sh" 'FullyQualifiedName~LibraryAdoptionTests'
(cd "$out" && sha256sum -c checksums.sha256)
