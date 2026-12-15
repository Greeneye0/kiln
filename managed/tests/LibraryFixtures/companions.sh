#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Build the client consumer first, with only the checked-in contract. All inputs and results are offline.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: companions.sh <new absolute result directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute result directory" >&2; exit 2; }
export KILN_PEER_PACKAGES="$out"
mkdir -p "$out"
for name in Stall Orchard Signs; do
    dotnet build "mods/samples/Community/Companions/$name/$name.csproj" -c Release -v quiet -nologo -m:4 \
        -t:KilnPack -p:KilnPackageOutputPath="$out"
done
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
cmp mods/samples/Community/contracts/signs.contract.json "$(find mods/samples/Community/Companions/Signs/obj/Release -name signs.contract.json -print -quit)"
dotnet test managed/tests/Kiln.Host.Tests -c Release --nologo -v quiet -m:4 -p:KilnPeerTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~LibraryPeer'
(cd "$out" && sha256sum -c checksums.sha256)
