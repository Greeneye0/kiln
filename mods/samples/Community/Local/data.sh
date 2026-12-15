#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Each subdirectory gets one definition of Market and its own selection.
set -euo pipefail
out=${1:?"usage: data.sh <new absolute package output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
community=$(cd "$(dirname "$0")" && pwd)
KILN_NUMBER_PACKAGES="$out/prices" KILN_MINT_PACKAGES="$out/mint"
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
# The two providers share one public shape. Their pages pin different package
# versions, so keep both alongside their respective archives.
source="$community/MarketPrices/obj/Release/net10.0"
cmp "$community/../contracts/market.contract.json" "$source/market.contract.json"
cmp "$community/../../../../docs/kiln/modding/libraries/market-prices.api.md" "$source/market.api.md"
cp "$source/market.contract.json" "$source/market.api.md" "$KILN_NUMBER_PACKAGES/"
for provider in Market Mint; do
    id=${provider,,}
    source="$community/$provider/obj/Release/net10.0"
    cmp "$community/../contracts/$id.contract.json" "$source/$id.contract.json"
    cmp "$community/../../../../docs/kiln/modding/libraries/$id.api.md" "$source/$id.api.md"
    cp "$source/$id.contract.json" "$source/$id.api.md" "$KILN_MINT_PACKAGES/"
done
python3 -I "$community/selection.py" "$KILN_NUMBER_PACKAGES/libraries.lock.json" server Guild Rates MarketPrices Shop
python3 -I "$community/selection.py" "$KILN_MINT_PACKAGES/libraries.lock.json" server Amber Market Shop Loyalty Guild Mint MintShop
(cd "$out" && sha256sum */*.kiln > checksums.sha256)
