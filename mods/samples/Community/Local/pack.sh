#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A fresh output directory keeps old archives out of the selection.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?"usage: pack.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
mkdir -p "$out"
for name in Shop Guild Ledger Loyalty FirstQuote QuoteReminder Dungeon Timetable Chime Market Travel Clockbook; do
    dotnet build "$here/$name/$name.csproj" -c Release -v quiet -nologo -m:4 -t:KilnPack -p:KilnPackageOutputPath="$out"
    case "$name" in
        Market|Travel|Clockbook)
            source="$here/$name/obj/Release/net10.0"
            id=${name,,}
            cmp "$here/../contracts/$id.contract.json" "$source/$id.contract.json"
            cmp "$here/../../../../docs/kiln/modding/libraries/$id.api.md" "$source/$id.api.md"
            cp "$source/$id.contract.json" "$source/$id.api.md" "$out/"
            ;;
    esac
done
python3 -I "$here/selection.py" "$out/libraries.lock.json" server Guild Ledger Shop Loyalty Market
python3 -I "$here/selection.py" "$out/travel.lock.json" server Dungeon Timetable Travel
python3 -I "$here/selection.py" "$out/clock.lock.json" client Chime Clockbook
python3 -I "$here/selection.py" "$out/listeners.lock.json" hosted FirstQuote QuoteReminder Market Shop
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
echo "Packed the server and joined-client examples separately in $out"
