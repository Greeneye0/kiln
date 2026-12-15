#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Keep the two alternative Market providers in separate package directories.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: local-data.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
community=mods/samples/Community/Local
export KILN_NUMBER_PACKAGES="$out/prices" KILN_MINT_PACKAGES="$out/mint" KILN_LIBRARY_LOCAL=1
mkdir -p "$KILN_NUMBER_PACKAGES" "$KILN_MINT_PACKAGES"
python3 - "$community/Amber" "$KILN_MINT_PACKAGES" <<'PY'
import json, pathlib, sys, zipfile
root, out = map(pathlib.Path, sys.argv[1:])
manifest = json.loads((root / "kiln.mod.json").read_bytes())
target = out / (manifest["id"] + "-" + manifest["version"] + ".kiln")
with zipfile.ZipFile(target, "x", zipfile.ZIP_DEFLATED) as archive:
    for name in ("kiln.mod.json", "registries/currencies.json"):
        archive.write(root / name, name)
PY
for name in Shop Guild Rates MarketPrices MintShop Mint Loyalty Market; do
    case "$name" in
        Shop|Guild|Rates|MarketPrices) dest=$KILN_NUMBER_PACKAGES ;;
        *) dest=$KILN_MINT_PACKAGES ;;
    esac
    dotnet build "$community/$name/$name.csproj" -c Release -v quiet -nologo -m:4 \
        -t:KilnPack -p:KilnPackageOutputPath="$dest"
done
cp "$KILN_NUMBER_PACKAGES"/{shop,guild}-*.kiln "$KILN_MINT_PACKAGES/"
cmp "$community/../contracts/mint.contract.json" "$community/Mint/obj/Release/net10.0/mint.contract.json"
(cd "$out" && sha256sum */*.kiln > checksums.sha256)
source "$here/number-host.sh"
dotnet test managed/tests/Kiln.Host.Tests -c Release -m:4 -v quiet -p:KilnCurrencyTests=true \
    --logger "console;verbosity=normal" --blame-hang-timeout 4m --blame-hang-dump-type none \
    --filter 'FullyQualifiedName~LibraryAppliedPrices|FullyQualifiedName~LibraryNumberTests|FullyQualifiedName~LibraryCurrencyTests|FullyQualifiedName~LibraryInstallationTests'
(cd "$out" && sha256sum -c checksums.sha256)
