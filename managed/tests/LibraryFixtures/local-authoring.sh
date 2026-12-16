#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Exercise exactly the editable source ZIP. A fresh, offline feed contains only
# the packed SDK and API. No repository references, user templates or installed mods.
set -euo pipefail
repo=$(cd "$(dirname "$0")/../../.." && pwd)
out=${1:?"usage: local-authoring.sh <new absolute results directory> [packed feed]"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a fresh absolute output directory" >&2; exit 2; }
mkdir -p "$out"
work=$(mktemp -d "${KILN_OUT:?}/authoring.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
feed=${2:-}
if [[ -z "$feed" ]]; then
    KILN_OUT="$work/pack" bash "$repo/managed/Kiln.Sdk/pack.sh"
    feed="$work/pack/nuget"
fi
sdks=("$feed"/Kiln.Sdk.*.nupkg)
[[ ${#sdks[@]} == 1 && -f ${sdks[0]} ]] || { echo "Choose a feed with one SDK" >&2; exit 2; }
sdk=${sdks[0]}
version=$(basename "$sdk" .nupkg)
version=${version#Kiln.Sdk.}
mkdir -p "$work/sdk" "$work/home"
cp "$sdk" "$feed/Kiln.Api.$version.nupkg" "$work/sdk/"
exporter="$repo/mods/samples/Community/Local/export.py"
python3 -I "$exporter" "$sdk" "$out/library-examples.zip"
python3 -I "$exporter" "$sdk" "$work/second.zip"
cmp "$out/library-examples.zip" "$work/second.zip"
python3 -I - "$out/library-examples.zip" "$work" <<'PY'
from pathlib import PurePosixPath
import sys, zipfile
with zipfile.ZipFile(sys.argv[1]) as package:
    assert len(package.namelist()) == len(set(package.namelist()))
    for name in package.namelist():
        path = PurePosixPath(name)
        assert path.parts[0] == "examples" and ".." not in path.parts and "\\" not in name
        assert name in ("examples/LICENSE", "examples/Directory.Build.props") or path.suffix in {".md", ".py", ".csproj", ".config", ".json", ".cs"}
    package.extractall(sys.argv[2])
PY
export HOME="$work/home" DOTNET_CLI_HOME="$work/home" NUGET_PACKAGES="$work/cache" NUGET_HTTP_CACHE_PATH="$work/http"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_NOLOGO=1
export MSBUILDDISABLENODEREUSE=1
unset MSBuildExtensionsPath MSBuildSDKsPath MSBUILD_EXE_PATH DisableTransitiveFrameworkReferenceDownloads
# With a full development kit, also run the exact template and source-archive
# checks used for the SDK folder. Supply a disposable root, hive and cache.
if [[ -f "$feed/Kiln.Templates.$version.nupkg" ]]; then
    (
        source "$repo/tools/release/checks.sh"
        src="$repo"
        ck="$work/checks"
        sdk_version="$version"
        mkdir -p "$ck" "$work/distribution/sdk"
        cp "$feed"/*."$version".nupkg "$work/distribution/sdk/"
        cp "$out/library-examples.zip" "$work/distribution/sdk/kiln-library-examples-$version.zip"
        out="$work/distribution"
        check_template
        echo 'PASS packed SDK templates, library package, contract, reference page and editable source ZIP'
    )
fi
cd "$work/examples"
# Shop compiles before Market. Each group's lock must refer to its own archives.
python3 -I selection.py build all "$work/packages"
python3 -I selection.py "$work/packages/quotes/three.lock.json" server Market Shop Guild
if python3 -I selection.py build travel "$work/packages/quotes"; then
    echo "An existing output was reused" >&2
    exit 1
fi
python3 -I - "$repo" "$work" "$out" "$version" <<'PY'
import hashlib, json, pathlib, shutil, sys, zipfile
repo, work, out = map(pathlib.Path, sys.argv[1:4])
pins = repo / "mods/samples/Community/contracts"
packages = work / "packages"
assert [s["id"] for s in json.loads((packages / "quotes/three.lock.json").read_bytes())["sources"]] == ["market", "shop", "guild"]
assert len(list(pathlib.Path(".").glob("*/*.csproj"))) == 29
assert {p.name for p in packages.iterdir()} == {"quotes","travel","clock","listeners","prices","mint","weather","blocks","orchard"}
archives = {}
for group in packages.iterdir():
    dest = out / "packages" / group.name
    dest.mkdir(parents=True)
    lock = group / "libraries.lock.json"
    rows = json.loads(lock.read_bytes())["sources"]
    assert sorted(row["path"] for row in rows) == sorted(p.name for p in group.glob("*.kiln"))
    shutil.copy2(lock, dest)
    for row in rows:
        path = group / row["path"]
        assert hashlib.sha256(path.read_bytes()).hexdigest() == row["sha256"], path
        archives.setdefault(path.name, []).append(path)
        shutil.copy2(path, dest)
assert len(archives) == 30 and sum(map(len, archives.values())) == 38, archives
providers = set()
for project in sorted(pathlib.Path(".").glob("*/*.csproj")):
    root = project.parent
    assert f'Sdk="Kiln.Sdk/{sys.argv[4]}"' in project.read_text()
    assert ".." not in project.read_text()
    manifest = json.loads((root / "kiln.mod.json").read_bytes())
    owner = manifest["id"]
    name = f"{owner}-{manifest['version']}.kiln"
    for archive in archives.pop(name):
        with zipfile.ZipFile(archive) as package:
            meta = json.loads(package.read("kiln.mod.json"))
            assert not meta.get("advanced") and not meta.get("native")
            assert [p for p in package.namelist() if p.lower().endswith(".dll")] == [manifest["entryAssembly"]], name
            for key in ("id", "version", "gate", "apiVersion", "libraries"):
                assert meta.get(key) == manifest.get(key), (name, key)
    for pin in root.glob("contracts/*.contract.json"):
        assert pin.read_bytes() == (pins / pin.name).read_bytes()
    if manifest.get("libraries", {}).get("provides"):
        generated = root / "obj/Release/net10.0"
        contract = generated / f"{owner}.contract.json"
        assert contract.read_bytes() == (pins / contract.name).read_bytes(), owner
        shutil.copy2(contract, out / contract.name)
        page = generated / f"{owner}.api.md"
        # The two Market builds deliberately share their public contract.
        # Each page pins a different provider package version.
        assert f"Package `{manifest['version']}`" in page.read_text()
        shutil.copy2(page, out / ("market-prices.api.md" if root.name == "MarketPrices" else page.name))
        providers.add(owner)
assert providers == {"barometer","clockbook","market","mint","skytime","travel","weatherlog","wick","orchard"}, providers
assert len(list(out.glob("*.api.md"))) == 10
assert len(list(out.glob("*.contract.json"))) == 9
assert list(archives) == ["amber-1.0.0.kiln"]
with zipfile.ZipFile(archives["amber-1.0.0.kiln"][0]) as amber:
    assert sorted(amber.namelist()) == ["kiln.mod.json", "registries/currencies.json"]
    for name in amber.namelist():
        assert amber.read(name) == (repo / "mods/samples/Community/Local/Amber" / name).read_bytes()
print("PASS 29 projects from the source ZIP, 29 private entry assemblies, 9 published contract pins, 1 data pack")
PY
python3 -I "$repo/managed/tests/LibraryFixtures/local-pages.py" "$version"
if [[ -n ${KILN_LIBRARY_TEST_CLI:-} ]]; then
    python3 -I "$repo/managed/tests/LibraryFixtures/local-scaffold.py" \
        "$KILN_LIBRARY_TEST_CLI" "$work/distribution/sdk" "$version"
fi
# Preserve the two matching, offline packages outside the source-only ZIP.
# A dev build has a unique version. Without these a second person cannot
# restore a single project from this exact rehearsal.
mv "$work/sdk" "$out/sdk"
(cd "$out" && sha256sum library-examples.zip sdk/*.nupkg *.api.md *.contract.json packages/*/{*.kiln,*.lock.json} > checksums.sha256)
