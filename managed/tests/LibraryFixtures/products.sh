#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Run the packaged consumer against a controlled Blocks content generation and the real C# broker.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: products.sh <new absolute package output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
export KILN_PRODUCT_PACKAGES="$out"
mkdir -p "$out"
community=mods/samples/Community
for name in Wick CampLights; do
    dotnet build "$community/$name/$name.csproj" -c Release -v quiet -nologo -m:4 \
        -t:KilnPack -p:KilnPackageOutputPath="$out"
done
cmp "$community/contracts/wick.contract.json" "$(find "$community/Wick/obj/Release" -name wick.contract.json -print -quit)"
cmp docs/kiln/modding/libraries/wick.api.md "$(find "$community/Wick/obj/Release" -name wick.api.md -print -quit)"
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
check=$(mktemp -d)
trap 'rm -rf -- "$check"' EXIT
dotnet build managed/Kiln.LibraryCheck -c Release --nologo -v quiet -m:4 -o "$check"
python3 - "$check/Kiln.LibraryCheck.dll" "$out" <<'PY'
import hashlib, json, pathlib, subprocess, sys, zipfile

checker, root = sys.argv[1], pathlib.Path(sys.argv[2])

def inspect(packages, rejection=None):
    files = [dict(id=name, version="1.0.0", path=str(path),
                  archiveSha256=hashlib.sha256(path.read_bytes()).hexdigest())
             for name, path in packages.items()]
    data = json.dumps(dict(format=1, mode="server", order=list(packages), files=files)).encode()
    result = subprocess.run(["dotnet", checker], input=data, stdout=subprocess.PIPE)
    reply = json.loads(result.stdout)
    assert reply["digest"] == hashlib.sha256(data).hexdigest(), reply
    assert result.returncode == (1 if rejection else 0), reply
    assert reply["accepted"] == (rejection is None), reply
    if rejection:
        assert rejection in reply["reason"], reply
    print("LibraryCheck", reply)

packages = {"wick": root / "wick-1.0.0.kiln"}
inspect(packages)
source = root / "camp-lights-1.0.0.kiln"
inspect(dict(packages, **{"camp-lights": source}), "product queries require the matching host service")
for change, reason in [("private", "additional DLL Kiln.Blocks.dll"), ("vanilla", "clients kiln or mod")]:
    altered = pathlib.Path(checker).parent / (change + ".kiln")
    with zipfile.ZipFile(source) as archive, zipfile.ZipFile(altered, "w") as target:
        for name in archive.namelist():
            content = archive.read(name)
            if change == "vanilla" and name == "kiln.mod.json":
                content = json.dumps(dict(json.loads(content), clients="none")).encode()
            target.writestr(name, content)
        if change == "private":
            target.writestr("Kiln.Blocks.dll", b"never opened")
    inspect(dict(packages, **{"camp-lights": altered}), reason)
PY
dotnet test managed/tests/Kiln.Blocks.Tests -c Release --nologo -v quiet -m:4 -p:KilnProductTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~LibraryLanterns|FullyQualifiedName~KindLibraryTests|FullyQualifiedName~CivilianBrainRuntimeTests'
(cd "$out" && sha256sum -c checksums.sha256)
