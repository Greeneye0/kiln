#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Independent packaging of a JSON-only currency, two providers and four consumers.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: currencies.sh <new absolute package output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
export KILN_MINT_PACKAGES="$out"
mkdir -p "$out"
community=mods/samples/Community
python3 - "$community/Amber" "$out" <<'PY'
import json, pathlib, sys, zipfile
root, out = map(pathlib.Path, sys.argv[1:])
manifest = json.loads((root / "kiln.mod.json").read_bytes())
target = out / (manifest["id"] + "-" + manifest["version"] + ".kiln")
with zipfile.ZipFile(target, "x", zipfile.ZIP_DEFLATED) as archive:
    for name in ("kiln.mod.json", "registries/currencies.json"):
        archive.write(root / name, name)
PY
for name in MintShop Guild Market Loyalty Shop Mint; do
    dotnet build "$community/$name/$name.csproj" -c Release -v quiet -nologo -m:4 \
        -t:KilnPack -p:KilnPackageOutputPath="$out"
done
cmp "$community/contracts/mint.contract.json" "$(find "$community/Mint/obj/Release" -name mint.contract.json -print -quit)"
cmp docs/kiln/modding/libraries/mint.api.md "$(find "$community/Mint/obj/Release" -name mint.api.md -print -quit)"
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
source "$here/number-host.sh"
dotnet test managed/tests/Kiln.Host.Tests -c Release --nologo -v quiet -m:4 -p:KilnCurrencyTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~LibraryCurrencyTests|FullyQualifiedName~LibraryNumberTests'
(cd "$out" && sha256sum -c checksums.sha256)
