#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Rehearse an unchanged provider, an additive update and a unit mismatch against the saved public pin.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: author-ci.sh <new absolute output directory>"}
[[ "$out" == /* ]] || exit 2
mkdir -- "$out"
cli=$(cargo build -j 4 -p kiln-cli --bin kiln --message-format=json | python3 -c '
import json, sys
paths = [r["executable"] for r in map(json.loads, sys.stdin)
         if r.get("executable") and r["target"]["name"] == "kiln"]
assert len(paths) == 1, paths
print(paths[0])')
sample=mods/samples/Community
old="$sample/contracts/market.contract.json"
check() { bash "$sample/check-contract.sh" "$cli" "$old" "$1/$2/$2.csproj" "$out/$2"; }
check "$sample" Market
check "$here" MarketNext
# The baseline stays byte-identical and every projected contract equals the SDK output.
cmp "$old" "$out/Market/current.contract.json"
if check "$here" ChangedQuote; then
    echo "An incompatible unit change passed the contract check" >&2
    exit 1
else
    [[ $? == 1 ]] || exit 1
fi
for name in Market MarketNext ChangedQuote; do
    root="$here"
    [[ "$name" == Market ]] && root="$sample"
    cmp "$root/$name/obj/Release/net10.0/market.contract.json" "$out/$name/current.contract.json"
done
"$cli" library --json history market:api.quote "$out/Market/market-2.3.1.kiln" \
    "$out/MarketNext/market-2.4.0.kiln" "$out/ChangedQuote/market-2.4.1.kiln" > "$out/history.json"
python3 - "$out" <<'PY'
import hashlib, json, pathlib, sys
root = pathlib.Path(sys.argv[1])
for name, added, changed, breaking in [
    ("Market", [], [], []),
    ("MarketNext", ["market:api.accepts"], ["market:api.quote"], []),
    ("ChangedQuote", [], [], ["market:api.quote"]),
]:
    path = root / name
    report = json.loads((path / "changes.json").read_bytes())
    assert report["owner"] == "market"
    assert report["added"] == added and report["changedVersions"] == changed and report["breaking"] == breaking, report
    identity = json.loads((path / "identity.json").read_bytes())
    assert identity["archiveSha256"] == hashlib.sha256(next(path.glob("*.kiln")).read_bytes()).hexdigest()
    assert identity["referenceSha256"] == hashlib.sha256((path / "current.contract.json").read_bytes()).hexdigest()
    print(f"PASS {name} exact package, contract and diff")
history = json.loads((root / "history.json").read_bytes())["history"]
assert [h["change"] for h in history] == ["baseline", "version changed", "breaking"], history
print("PASS public member history")
PY
