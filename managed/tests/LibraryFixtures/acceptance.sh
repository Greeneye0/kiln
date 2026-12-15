#!/usr/bin/env bash
# Run via tools/run exec. All input and rejected output here is disposable fixture data.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../.." && pwd)
out=${1:?"usage: acceptance.sh <new absolute output directory>"}
export KILN_LIBRARY_PACKAGES="$out" KILN_LIBRARY_ACCEPTANCE=1
bash "$root/mods/samples/Community/pack.sh" "$out"
build() {
    local name=$1
    shift
    dotnet build "$here/$name/$name.csproj" -c Release -v quiet -nologo -m:4 -t:KilnPack "$@"
}
build LateFailure -p:KilnPackageOutputPath="$out"
build Compass -p:KilnPackageOutputPath="$out"
# The optional-CLR control needs the ordinary exporting provider to load
# on the same prerelease as Market. The SDK's current floor is newer. Build
# this copy independently so the normal SampleLib keeps its real SDK floor.
dotnet build "$root/mods/samples/SampleLib/SampleLib.csproj" -c Release -v quiet -nologo -m:4 \
    -t:KilnPack -p:KilnApiVersion==0.2.63-libraries.1 -p:KilnPackageOutputPath="$out/controls" \
    --artifacts-path "${KILN_OUT:?}/fixture-sample-lib"
for name in MarketNext ChangedQuote; do
    build "$name" -p:KilnPackageOutputPath="$out/updates"
done
mkdir -p "$out/rejected"
expect_refusal() {
    local gate=$1 expected=$2
    shift 2
    if build ClrOptional -p:KilnPackageOutputPath="$out/rejected" "$@" > "$out/$gate.log" 2>&1; then
        echo "Expected rejection at $gate" >&2
        exit 1
    fi
    if ! grep -F 'error KILN042' "$out/$gate.log" | grep -F "$expected" | head -1; then
        cat "$out/$gate.log"
        exit 1
    fi
    [[ ! -e "$out/rejected/clr-optional-1.0.0.kiln" ]]
}
# A clean negative control rules out incidental SDK failures. Do not ship or load the rejected file.
build ClrOptional -p:KilnPackageOutputPath="$out/controls"
optional='cannot reference CLR assembly SampleLib.Api'
expect_refusal build "$optional" -p:IncludeOptionalClr=true
cp "$here/ClrOptional/obj/Release/net10.0/ClrOptional.dll" "$out/rejected/"
cp "$here/ClrOptional/kiln.mod.json" "$out/rejected/"
expect_refusal pack "$optional" -p:LateImage="$out/rejected/ClrOptional.dll"
grep -q 'library package:' "$out/pack.log"
for phase in OnLoad OnUnload; do
    dir="$out/rejected/$phase"
    mkdir "$dir"
    expect_refusal "build-$phase" "$phase must complete synchronously" -p:AsyncPhase="$phase"
    cp "$here/ClrOptional/obj/Release/net10.0/ClrOptional.dll" "$here/ClrOptional/kiln.mod.json" "$dir/"
    expect_refusal "pack-$phase" "$phase must complete synchronously" -p:LateImage="$dir/ClrOptional.dll"
    grep -q 'library package:' "$out/pack-$phase.log"
done
(
    cd "$out"
    sha256sum -c checksums.sha256
    sha256sum ./*.kiln updates/*.kiln controls/*.kiln > all.sha256
)
cd "$root"
source "$here/require-groups.sh"
require_library_groups Kiln.Host.Tests \
    'FullyQualifiedName~LibraryIntegrationTests|FullyQualifiedName~TheOptionalClrGetterInAMethodBodyIsRefusedEvenWithTheProviderInstalled'
(cd "$out" && sha256sum -c all.sha256)
