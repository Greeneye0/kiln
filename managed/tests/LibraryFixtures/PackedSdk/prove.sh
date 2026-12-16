#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Prove real distributed C# library authoring using ONLY packed Kiln.Api, Kiln.Sdk,
# Kiln.Templates and Kiln.TestKit NuGet packages in isolated local feed/template homes.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../../.." && pwd)
out=${1:?"usage: prove.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
mkdir -p "$out/packages" "$out/contracts"

work=$(mktemp -d "${TMPDIR:-/tmp}/kiln-packed-sdk-XXXXXX")
trap 'rm -rf -- "$work"' EXIT

echo "=== 1. Prepare local non-Kiln NuGet mirror for offline TestKit/xUnit tests ==="
host_nuget=$(dotnet nuget locals global-packages --list | sed -n 's/.*global-packages: *//p' | head -1)
host_nuget=${host_nuget%/}
[[ -n "$host_nuget" && -d "$host_nuget" ]] || { echo "Cannot locate host NuGet global-packages cache" >&2; exit 2; }
if [[ ! -f "$host_nuget/xunit.v3/3.1.0/xunit.v3.3.1.0.nupkg" || ! -f "$host_nuget/microsoft.net.test.sdk/17.14.1/microsoft.net.test.sdk.17.14.1.nupkg" || ! -f "$host_nuget/xunit.runner.visualstudio/3.1.4/xunit.runner.visualstudio.3.1.4.nupkg" ]]; then
    dotnet restore "$repo/managed/tests/Kiln.Sdk.Tests/Kiln.Sdk.Tests.csproj" -v q -nologo >/dev/null
fi
deps_feed="$work/deps-feed"
mkdir -p "$deps_feed"
python3 - "$host_nuget" "$deps_feed" <<'PY'
import os, pathlib, shutil, sys
src = pathlib.Path(sys.argv[1])
dst = pathlib.Path(sys.argv[2])
count = 0
for pkg_dir in src.iterdir():
    if not pkg_dir.is_dir():
        continue
    if pkg_dir.name.lower().startswith("kiln"):
        continue
    for nupkg in pkg_dir.glob("*/*.nupkg"):
        target = dst / nupkg.name
        if target.exists():
            continue
        try:
            os.link(nupkg, target)
        except OSError:
            shutil.copy2(nupkg, target)
        count += 1
assert not list(dst.glob("kiln*")) and not list(dst.glob("Kiln*")), "Kiln package leaked into deps_feed"
for required in (
    "xunit.v3.extensibility.core.3.1.0.nupkg",
    "xunit.v3.3.1.0.nupkg",
    "microsoft.net.test.sdk.17.14.1.nupkg",
    "xunit.runner.visualstudio.3.1.4.nupkg",
):
    assert (dst / required).is_file(), f"Missing cached non-Kiln test dependency: {required}"
print(f"PASS local non-Kiln mirror ready ({count} packages, 0 Kiln.*)")
PY

echo "=== 2. Pack Kiln.Api, Kiln.Sdk, Kiln.TestKit, Kiln.Templates ==="
pack_out="$work/pack"
mkdir -p "$pack_out"
KILN_OUT="$pack_out" KILN_NUGET_UPSTREAM="$deps_feed" bash "$repo/managed/Kiln.Sdk/pack.sh"
feed="$pack_out/nuget"
sdk_pkg=$(find "$feed" -maxdepth 1 -name 'Kiln.Sdk.*.nupkg' | head -1)
[[ -f "$sdk_pkg" ]] || { echo "Missing packed Kiln.Sdk nupkg in $feed" >&2; exit 1; }
version=$(basename "$sdk_pkg" .nupkg)
version=${version#Kiln.Sdk.}
echo "Packed local version: $version"

python3 - "$feed" "$version" <<'PY'
import json, pathlib, sys, zipfile
feed = pathlib.Path(sys.argv[1])
version = sys.argv[2]
assert "-dev.local." in version, f"Expected non-release local pack version, got {version}"

def open_pkg(name):
    p = feed / f"{name}.{version}.nupkg"
    assert p.is_file(), f"Missing {p}"
    return zipfile.ZipFile(p)

with open_pkg("Kiln.Sdk") as z:
    names = set(z.namelist())
    for req in ("Sdk/Kiln.Libraries.targets", "Sdk/Kiln.Mod.targets", "Sdk/Kiln.Version.props", "tasks/net10.0/Kiln.Sdk.Tasks.dll"):
        assert req in names, f"Kiln.Sdk missing {req}"
    vp = z.read("Sdk/Kiln.Version.props").decode("utf-8")
    assert f"<KilnSdkVersion>{version}</KilnSdkVersion>" in vp, vp
    assert "<KilnModApiVersion>0.2.64</KilnModApiVersion>" in vp, vp

with open_pkg("Kiln.Api") as z:
    names = set(z.namelist())
    assert "lib/net10.0/Kiln.Api.dll" in names
    assert "kiln/lib/Kiln.Testing.dll" in names

with open_pkg("Kiln.TestKit") as z:
    names = set(z.namelist())
    for req in ("lib/net10.0/Kiln.TestKit.dll", "lib/net10.0/Kiln.Host.dll", "ref/net10.0/Kiln.TestKit.dll",
                "ref/net10.0/Kiln.TestKit.xml", "build/Kiln.TestKit.targets", "build/Kiln.TestKit.props"):
        assert req in names, f"Kiln.TestKit missing {req}"
    props = z.read("build/Kiln.TestKit.props").decode("utf-8")
    assert f"<KilnTestKitVersion>{version}</KilnTestKitVersion>" in props, props

with open_pkg("Kiln.Templates") as z:
    names = set(z.namelist())
    tj_path = "content/kiln-library/.template.config/template.json"
    assert tj_path in names, "Kiln.Templates missing kiln-library template"
    tj = json.loads(z.read(tj_path).decode("utf-8"))
    assert tj["symbols"]["kilnSdkVersion"]["defaultValue"] == version, tj["symbols"]["kilnSdkVersion"]
    mj = json.loads(z.read("content/kiln-library/kiln.mod.json").decode("utf-8"))
    assert mj["apiVersion"] == "0.2.63" and mj["gate"] == 1
    assert "advanced" not in mj and "native" not in mj
print("PASS all four distributed NuGet packages verified")
PY

echo "=== 3. Isolate HOME, NuGet cache, template hive and block network ==="
iso_home="$work/iso-home"
iso_pkgs="$work/iso-packages"
iso_http="$work/iso-httpcache"
iso_hive="$work/iso-hive"
empty_org="$work/empty-org"
mkdir -p "$iso_home/.nuget/NuGet" "$iso_pkgs" "$iso_http" "$iso_hive" "$empty_org"
cat > "$iso_home/.nuget/NuGet/NuGet.Config" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
  </packageSources>
</configuration>
XML

iso_dotnet() {
    env -u NUGET_PACKAGES -u NUGET_HTTP_CACHE_PATH -u DOTNET_CLI_HOME \
        -u MSBuildExtensionsPath -u MSBuildSDKsPath -u MSBUILD_EXE_PATH \
        HOME="${ISO_HOME:-$iso_home}" \
        DOTNET_CLI_HOME="${ISO_HOME:-$iso_home}" \
        NUGET_PACKAGES="${ISO_NUGET_PACKAGES:-$iso_pkgs}" \
        NUGET_HTTP_CACHE_PATH="${ISO_NUGET_HTTP_CACHE:-$iso_http}" \
        DOTNET_CLI_TELEMETRY_OPTOUT=1 \
        DOTNET_NOLOGO=1 \
        DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
        MSBUILDDISABLENODEREUSE=1 \
        HTTP_PROXY=http://127.0.0.1:9 \
        HTTPS_PROXY=http://127.0.0.1:9 \
        ALL_PROXY=http://127.0.0.1:9 \
        NO_PROXY="" \
        DisableTransitiveFrameworkReferenceDownloads=true \
        dotnet "$@"
}

expect_fail() {
    local name="$1" expected="$2"
    shift 2
    local log="$work/neg-$name.log"
    if "$@" > "$log" 2>&1; then
        echo "FAIL: negative control $name unexpectedly succeeded" >&2
        cat "$log" >&2
        exit 1
    fi
    if ! grep -F "$expected" "$log" | head -1; then
        echo "FAIL: negative control $name missed expected text: $expected" >&2
        cat "$log" >&2
        exit 1
    fi
    echo "PASS negative control $name"
}

rewrite_org() {
    local cfg="$1" target="$2"
    python3 - "$cfg" "$target" <<'PY'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
text = p.read_text(encoding="utf-8")
assert "https://api.nuget.org/v3/index.json" in text, text
p.write_text(text.replace("https://api.nuget.org/v3/index.json", sys.argv[2]), encoding="utf-8")
PY
}

iso_dotnet new install "$feed/Kiln.Templates.$version.nupkg" --debug:custom-hive "$iso_hive"
iso_dotnet new list --debug:custom-hive "$iso_hive" | grep -F 'kiln-library' >/dev/null
echo "PASS Kiln.Templates installed into isolated hive"

echo "=== 3b. Early negative control: template without --feed fails restore before any positive restore ==="
iso_dotnet new kiln-library -n NoFeedLib -o "$work/NoFeedLib" --debug:custom-hive "$iso_hive" >/dev/null
grep -F 'PUT-THE-KILN-MDK-NUGET-FOLDER-HERE' "$work/NoFeedLib/nuget.config" >/dev/null
rewrite_org "$work/NoFeedLib/nuget.config" "$empty_org"
nofeed_home="$work/neg-nofeed/home"
nofeed_pkgs="$work/neg-nofeed/packages"
nofeed_http="$work/neg-nofeed/httpcache"
mkdir -p "$nofeed_home/.nuget/NuGet" "$nofeed_pkgs" "$nofeed_http"
cat > "$nofeed_home/.nuget/NuGet/NuGet.Config" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
  </packageSources>
</configuration>
XML
ISO_HOME="$nofeed_home" ISO_NUGET_PACKAGES="$nofeed_pkgs" ISO_NUGET_HTTP_CACHE="$nofeed_http" \
    expect_fail no-feed-restore "PackageSourceMapping is enabled" \
    iso_dotnet restore "$work/NoFeedLib/NoFeedLib.csproj" --configfile "$work/NoFeedLib/nuget.config"
grep -F "Unable to find package Kiln.Sdk" "$work/neg-no-feed-restore.log" | head -1

echo "=== 4. Create, build and pack provider from kiln-library template ==="
iso_dotnet new kiln-library -n AcmeMarket -o "$work/AcmeMarket" --feed "$feed" --debug:custom-hive "$iso_hive"
rewrite_org "$work/AcmeMarket/nuget.config" "$empty_org"

python3 - "$work/AcmeMarket" "$version" <<'PY'
import json, pathlib, sys
root = pathlib.Path(sys.argv[1])
ver = sys.argv[2]
csproj = (root / "AcmeMarket.csproj").read_text(encoding="utf-8")
assert f'Sdk="Kiln.Sdk/{ver}"' in csproj, csproj
assert "<KilnModId>acme-market</KilnModId>" in csproj, csproj
assert "KilnAdvanced" not in csproj
manifest = json.loads((root / "kiln.mod.json").read_text(encoding="utf-8"))
assert manifest["id"] == "acme-market"
assert manifest["apiVersion"] == "0.2.63"
assert manifest["gate"] == 1
assert manifest["entryAssembly"] == "AcmeMarket.dll"
assert "advanced" not in manifest and "native" not in manifest
mod_cs = (root / "AcmeMarketMod.cs").read_text(encoding="utf-8")
assert "global::Kiln.Contracts.Acme_2Dmarket.Api.Quote" in mod_cs, mod_cs
PY

iso_dotnet build "$work/AcmeMarket/AcmeMarket.csproj" -c Release -t:KilnPack \
    -p:TreatWarningsAsErrors=true -p:KilnPackageOutputPath="$out/packages" -m:1 -v m

provider_kiln="$out/packages/acme-market-0.1.0.kiln"
provider_contract="$work/AcmeMarket/obj/Release/net10.0/acme-market.contract.json"
provider_doc="$work/AcmeMarket/obj/Release/net10.0/acme-market.api.md"
[[ -f "$provider_kiln" && -f "$out/packages/acme-market-0.1.0.zip" ]]
[[ -f "$provider_contract" && -f "$provider_doc" ]]
cp "$provider_contract" "$provider_doc" "$out/contracts/"

python3 - "$provider_kiln" "$provider_contract" "$provider_doc" "$work" <<'PY'
import json, pathlib, sys, zipfile
kiln_path, contract_path, doc_path, work = sys.argv[1:]
with zipfile.ZipFile(kiln_path) as z:
    names = sorted(z.namelist())
    expected = ["AcmeMarket.dll", "AcmeMarket.pdb", "kiln.mod.json", "mod-icon.png"]
    assert names == expected, f"unexpected provider archive entries: {names}"
    print(f"PASS provider archive entries: {names}")
    manifest = json.loads(z.read("kiln.mod.json").decode("utf-8"))
    assert manifest["apiVersion"] == "0.2.63"
    assert manifest["gate"] == 1
    assert manifest["kilnBuild"]["api"] == "0.2.64"
contract = json.loads(pathlib.Path(contract_path).read_text(encoding="utf-8"))
assert contract["owner"] == "acme-market" and contract["format"] == 1 and contract["binding"] == 1
assert {m["shape"]["id"] for m in contract["members"]} == {
    "acme-market:api.quote", "acme-market:api.adjust", "acme-market:api.quoted"
}
doc = pathlib.Path(doc_path).read_text(encoding="utf-8")
assert "global::Kiln.Contracts.Acme_2Dmarket.Api.Quote" in doc
assert "Check each language adapter separately." in doc
assert "C and Lua adapters are unavailable" not in doc
assert "AcmeMarket.dll" not in doc
assert work not in doc
print("PASS provider built, generated contract + docs, and packed cleanly")
PY

echo "=== 4b. Package a provider for a simulated game action with only the distributed SDK ==="
engine="$work/OrchardEngine"
mkdir -p "$engine/sigdb"
cp "$here"/../OrchardEngine/{kiln.mod.json,OrchardEngine.cs} "$engine/"
cp "$work/AcmeMarket/nuget.config" "$engine/"
# The host integration tests supply the fictional game operation. There is no game executable here.
printf '{}' > "$engine/sigdb/server.json"
sed -e '/<Import Project=/d' -e "s|<Project>|<Project Sdk=\"Kiln.Sdk/$version\">|" \
    "$here/../OrchardEngine/OrchardEngine.csproj" > "$engine/OrchardEngine.csproj"
iso_dotnet build "$engine/OrchardEngine.csproj" -c Release -t:KilnPack \
    -p:TreatWarningsAsErrors=true -p:KilnPackageOutputPath="$out/engine" -m:1 -v m
cmp "$engine/obj/Release/net10.0/orchard.contract.json" "$repo/mods/samples/Community/contracts/orchard.contract.json"
python3 - "$out/engine/orchard-1.0.0.kiln" <<'PY'
import json, sys, zipfile
with zipfile.ZipFile(sys.argv[1]) as z:
    assert sorted(n for n in z.namelist() if n.endswith(".dll")) == ["OrchardEngine.dll"], z.namelist()
    assert z.read("sigdb/server.json") == b"{}"
    member, = json.loads(z.read("kiln.mod.json"))["libraries"]["provides"]
    assert member["name"] == "api.harvest" and member["kind"] == "gameFunction"
print("PASS distributed SDK builds the game provider and includes its mapping and no service DLLs")
PY

echo "=== 5. Verify tricky owner IDs compile out-of-the-box from kiln-library ==="
for pair in "Shop9:9shop" "Api:api" "Mod:mod" "DotLib:dot.lib" "UnderLib:under_lib"; do
    proj=${pair%%:*}
    mid=${pair#*:}
    dir="$work/Edge_$proj"
    iso_dotnet new kiln-library -n "$proj" --modId "$mid" -o "$dir" --feed "$feed" --debug:custom-hive "$iso_hive" >/dev/null
    rewrite_org "$dir/nuget.config" "$empty_org"
    iso_dotnet build "$dir/$proj.csproj" -c Release -p:TreatWarningsAsErrors=true -m:1 -v q
done
echo "PASS all five edge-case owner spellings (9shop, api, mod, dot.lib, under_lib) built cleanly"

echo "=== 6. Create, pin, build and pack independent consumer AcmeShop (NO provider ProjectReference) ==="
iso_dotnet new kiln-mod -n AcmeShop -o "$work/AcmeShop" --feed "$feed" --debug:custom-hive "$iso_hive"
rewrite_org "$work/AcmeShop/nuget.config" "$empty_org"
mkdir -p "$work/AcmeShop/contracts"
cp "$provider_contract" "$work/AcmeShop/contracts/acme-market.contract.json"

cat > "$work/AcmeShop/AcmeShop.csproj" <<XML
<Project Sdk="Kiln.Sdk/$version">
  <PropertyGroup>
    <KilnModId>acme-shop</KilnModId>
    <KilnModName>AcmeShop</KilnModName>
    <Version>0.1.0</Version>
    <NoWarn>\$(NoWarn);KILNX036</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <KilnLibraryReference Include="contracts/acme-market.contract.json" />
  </ItemGroup>
</Project>
XML

python3 - "$provider_contract" "$work/AcmeShop/kiln.mod.json" <<'PY'
import json, pathlib, sys
contract = json.loads(pathlib.Path(sys.argv[1]).read_text(encoding="utf-8"))
uses = []
for row in contract["members"]:
    shape = dict(row["shape"])
    shape["range"] = "^1.0"
    uses.append(shape)
manifest = {
    "id": "acme-shop",
    "name": "AcmeShop",
    "version": "0.1.0",
    "apiVersion": "0.2.63",
    "side": "server",
    "clients": "none",
    "gate": 1,
    "entryAssembly": "AcmeShop.dll",
    "dependencies": {"acme-market": "^0.1"},
    "libraries": {"format": 1, "binding": 1, "uses": uses},
}
pathlib.Path(sys.argv[2]).write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
PY

cat > "$work/AcmeShop/AcmeShopMod.cs" <<'CS'
using Kiln;
using Kiln.Contracts;

namespace AcmeShop;

public sealed class AcmeShopMod : Mod
{
    private LibraryBinding<(string item, long amount), long> _quote;
    private LibraryStatus? _lastWait;
    private bool _done;

    public override void OnLoad()
    {
        _quote = Context.Libraries.Bind(Acme_2Dmarket.Api.Quote);
        Context.Libraries.Subscribe(Acme_2Dmarket.Api.Adjust, (_, _, current) =>
            current >= 15 ? LibraryChange<long>.Replace(current - 15) : LibraryChange<long>.Pass());
        Context.Libraries.Subscribe(Acme_2Dmarket.Api.Quoted, price => Log.Info($"AcmeShop observed {price}"));
        Context.Tick.Pre += OnPre;
    }

    private void OnPre(in TickInfo tick)
    {
        if (_done) return;
        var answer = _quote.TryCall(Context.Libraries.World, ("acme:lantern", 100L));
        if (answer.Succeeded)
        {
            _done = true;
            Log.Info($"AcmeShop quoted {answer.Value}");
            return;
        }
        if (_lastWait == answer.Status) return;
        _lastWait = answer.Status;
        Log.Info($"AcmeShop waiting {answer.Status}");
    }
}
CS

iso_dotnet build "$work/AcmeShop/AcmeShop.csproj" -c Release -t:KilnPack \
    -p:TreatWarningsAsErrors=true -p:KilnPackageOutputPath="$out/packages" -m:1 -v m

consumer_kiln="$out/packages/acme-shop-0.1.0.kiln"
[[ -f "$consumer_kiln" ]]
python3 - "$consumer_kiln" <<'PY'
import sys, zipfile
with zipfile.ZipFile(sys.argv[1]) as z:
    names = sorted(z.namelist())
    expected = ["AcmeShop.dll", "AcmeShop.pdb", "kiln.mod.json", "mod-icon.png"]
    assert names == expected, f"unexpected consumer archive entries: {names}"
print(f"PASS consumer packed with zero provider assembly reference: {names}")
PY

echo "=== 7. Create, pin, build and pack optional consumer AcmeWatcher ==="
iso_dotnet new kiln-mod -n AcmeWatcher -o "$work/AcmeWatcher" --feed "$feed" --debug:custom-hive "$iso_hive"
rewrite_org "$work/AcmeWatcher/nuget.config" "$empty_org"
mkdir -p "$work/AcmeWatcher/contracts"
cp "$provider_contract" "$work/AcmeWatcher/contracts/acme-market.contract.json"

cat > "$work/AcmeWatcher/AcmeWatcher.csproj" <<XML
<Project Sdk="Kiln.Sdk/$version">
  <PropertyGroup>
    <KilnModId>acme-watcher</KilnModId>
    <KilnModName>AcmeWatcher</KilnModName>
    <Version>0.1.0</Version>
    <NoWarn>\$(NoWarn);KILNX036</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <KilnLibraryReference Include="contracts/acme-market.contract.json" />
  </ItemGroup>
</Project>
XML

python3 - "$provider_contract" "$work/AcmeWatcher/kiln.mod.json" <<'PY'
import json, pathlib, sys
contract = json.loads(pathlib.Path(sys.argv[1]).read_text(encoding="utf-8"))
quoted = [dict(r["shape"], range="^1.0") for r in contract["members"] if r["shape"]["id"] == "acme-market:api.quoted"]
assert len(quoted) == 1
manifest = {
    "id": "acme-watcher",
    "name": "AcmeWatcher",
    "version": "0.1.0",
    "apiVersion": "0.2.63",
    "side": "server",
    "clients": "none",
    "gate": 1,
    "entryAssembly": "AcmeWatcher.dll",
    "dependencies": {"acme-market": {"version": "^0.1", "optional": True}},
    "libraries": {"format": 1, "binding": 1, "uses": quoted},
}
pathlib.Path(sys.argv[2]).write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
PY

cat > "$work/AcmeWatcher/AcmeWatcherMod.cs" <<'CS'
using Kiln;
using Kiln.Contracts;

namespace AcmeWatcher;

public sealed class AcmeWatcherMod : Mod
{
    private bool _ticked;

    public override void OnLoad()
    {
        var sub = Context.Libraries.Subscribe(Acme_2Dmarket.Api.Quoted, price => Log.Info($"AcmeWatcher saw {price}"));
        if (sub.Status == LibraryStatus.Unavailable)
            Log.Info($"AcmeWatcher absent {sub.Reason}");
        Context.Tick.Pre += OnPre;
    }

    private void OnPre(in TickInfo tick)
    {
        if (_ticked) return;
        _ticked = true;
        Log.Info("AcmeWatcher tick active");
    }
}
CS

iso_dotnet build "$work/AcmeWatcher/AcmeWatcher.csproj" -c Release -t:KilnPack \
    -p:TreatWarningsAsErrors=true -p:KilnPackageOutputPath="$out/packages" -m:1 -v m
watcher_kiln="$out/packages/acme-watcher-0.1.0.kiln"
[[ -f "$watcher_kiln" ]]
python3 - "$watcher_kiln" <<'PY'
import sys, zipfile
with zipfile.ZipFile(sys.argv[1]) as z:
    names = sorted(z.namelist())
    expected = ["AcmeWatcher.dll", "AcmeWatcher.pdb", "kiln.mod.json", "mod-icon.png"]
    assert names == expected, f"unexpected watcher archive entries: {names}"
print(f"PASS optional consumer packed cleanly: {names}")
PY

echo "=== 8. Build generated TestKit provider double from relative KilnLibraryTestContract outside its folder ==="
mkdir -p "$work/AcmeMarketDouble/contracts" "$work/elsewhere" "$work/neg-double-pack"
cp "$work/AcmeMarket/nuget.config" "$work/AcmeMarketDouble/nuget.config"
cp "$provider_contract" "$work/AcmeMarketDouble/contracts/acme-market.contract.json"
cat > "$work/AcmeMarketDouble/AcmeMarketDouble.csproj" <<XML
<Project Sdk="Kiln.Sdk/$version">
  <PropertyGroup>
    <KilnModId>acme-market</KilnModId>
    <Version>0.1.0</Version>
    <NoWarn>\$(NoWarn);KILNX036</NoWarn>
    <KilnLibraryTestContract>contracts/acme-market.contract.json</KilnLibraryTestContract>
  </PropertyGroup>
</Project>
XML
cat > "$work/AcmeMarketDouble/AcmeMarketDouble.cs" <<'CS'
using Kiln;

namespace Kiln.Contracts;

public sealed partial class ProviderDouble
{
    partial void Configure()
    {
        Reply_Api_Quote = request =>
        {
            var world = Context.Libraries.World;
            var adjusted = Source_Api_Adjust.Apply(world, request.item, 42L);
            if (!adjusted.Succeeded) return LibraryAnswer<long>.Reject();
            if (Source_Api_Quoted.Publish(world, adjusted.Value) != LibraryStatus.Success) return LibraryAnswer<long>.Reject();
            return LibraryAnswer<long>.Accept(adjusted.Value);
        };
    }
}
CS
(cd "$work/elsewhere" && iso_dotnet build "$work/AcmeMarketDouble/AcmeMarketDouble.csproj" -c Release -p:TreatWarningsAsErrors=true -m:1 -v m)
if iso_dotnet build "$work/AcmeMarketDouble/AcmeMarketDouble.csproj" -c Release -t:KilnPack \
    -p:KilnPackageOutputPath="$work/neg-double-pack" -m:1 > "$work/neg-double-pack.log" 2>&1; then
    echo "FAIL: test provider double packed unexpectedly" >&2
    exit 1
fi
grep -F 'error KILN043' "$work/neg-double-pack.log" | head -1
[[ -z "$(ls -A "$work/neg-double-pack")" ]]
echo "PASS generated test double built from relative path and refused KilnPack (KILN043)"

echo "=== 9. Build-time and pack-time negative controls ==="

# Neg 1: Missing explicit gate
cp -a "$work/AcmeMarket" "$work/neg-no-gate"
rm -rf "$work/neg-no-gate/bin" "$work/neg-no-gate/obj"
python3 - "$work/neg-no-gate/kiln.mod.json" <<'PY'
import json, pathlib, sys
p = pathlib.Path(sys.argv[1])
m = json.loads(p.read_text(encoding="utf-8"))
del m["gate"]
p.write_text(json.dumps(m, indent=2) + "\n", encoding="utf-8")
PY
expect_fail no-gate "error KILN041" iso_dotnet build "$work/neg-no-gate/AcmeMarket.csproj" -c Release -m:1

# Neg 2: Invalid apiVersion (0.2.62 and ^0.2.63)
for bad_api in "0.2.62" "^0.2.63"; do
    tag=${bad_api//[^a-zA-Z0-9]/_}
    cp -a "$work/AcmeMarket" "$work/neg-api-$tag"
    rm -rf "$work/neg-api-$tag/bin" "$work/neg-api-$tag/obj"
    python3 - "$work/neg-api-$tag/kiln.mod.json" "$bad_api" <<'PY'
import json, pathlib, sys
p = pathlib.Path(sys.argv[1])
m = json.loads(p.read_text(encoding="utf-8"))
m["apiVersion"] = sys.argv[2]
p.write_text(json.dumps(m, indent=2) + "\n", encoding="utf-8")
PY
    expect_fail "api-$tag" "error KILN041" iso_dotnet build "$work/neg-api-$tag/AcmeMarket.csproj" -c Release -m:1
done

# Neg 3: Mismatched consumer units against pinned contract
cp -a "$work/AcmeShop" "$work/neg-units"
rm -rf "$work/neg-units/bin" "$work/neg-units/obj"
sed -i 's/"minorUnits"/"goldMinor"/g' "$work/neg-units/kiln.mod.json"
expect_fail units-mismatch "error KILN041" iso_dotnet build "$work/neg-units/AcmeShop.csproj" -c Release -m:1

# Neg 4: Tampered contract pin hash
cp -a "$work/AcmeShop" "$work/neg-hash"
rm -rf "$work/neg-hash/bin" "$work/neg-hash/obj"
python3 - "$work/neg-hash/contracts/acme-market.contract.json" <<'PY'
import json, pathlib, sys
p = pathlib.Path(sys.argv[1])
c = json.loads(p.read_text(encoding="utf-8"))
c["members"][0]["sha256"] = "0" * 64
p.write_text(json.dumps(c, indent=2) + "\n", encoding="utf-8")
PY
expect_fail tampered-hash "error KILN041" iso_dotnet build "$work/neg-hash/AcmeShop.csproj" -c Release -m:1

# Neg 5: Direct CLR reference to provider DLL in consumer
cp -a "$work/AcmeShop" "$work/neg-clr"
rm -rf "$work/neg-clr/bin" "$work/neg-clr/obj"
python3 - "$work/neg-clr/AcmeShop.csproj" "$work/AcmeMarket/bin/Release/net10.0/AcmeMarket.dll" <<'PY'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
dll = sys.argv[2]
text = p.read_text(encoding="utf-8").replace(
    "</ItemGroup>",
    f'    <Reference Include="AcmeMarket"><HintPath>{dll}</HintPath><Private>false</Private></Reference>\n  </ItemGroup>',
    1,
)
p.write_text(text, encoding="utf-8")
PY
python3 - "$work/neg-clr/AcmeShopMod.cs" <<'PY'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
text = p.read_text(encoding="utf-8").replace(
    "public override void OnLoad()\n    {",
    "public override void OnLoad()\n    {\n        _ = typeof(global::AcmeMarket.AcmeMarketMod).FullName;",
    1,
)
p.write_text(text, encoding="utf-8")
PY
expect_fail clr-reference "cannot reference CLR assembly AcmeMarket" iso_dotnet build "$work/neg-clr/AcmeShop.csproj" -c Release -m:1

# Neg 6: async void OnLoad
cp -a "$work/AcmeMarket" "$work/neg-async"
rm -rf "$work/neg-async/bin" "$work/neg-async/obj"
sed -i 's/public override void OnLoad()/public override async void OnLoad()/' "$work/neg-async/AcmeMarketMod.cs"
python3 - "$work/neg-async/AcmeMarketMod.cs" <<'PY'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
text = p.read_text(encoding="utf-8").replace(
    "public override async void OnLoad()\n    {",
    "public override async void OnLoad()\n    {\n        await System.Threading.Tasks.Task.Yield();",
    1,
)
p.write_text(text, encoding="utf-8")
PY
expect_fail async-onload "OnLoad must complete synchronously" iso_dotnet build "$work/neg-async/AcmeMarket.csproj" -c Release -m:1

# Neg 7: Extra DLL in OutDir before KilnPack
cp -a "$work/AcmeMarket" "$work/neg-extra-dll"
rm -rf "$work/neg-extra-dll/bin" "$work/neg-extra-dll/obj"
mkdir -p "$work/neg-extra-out"
iso_dotnet build "$work/neg-extra-dll/AcmeMarket.csproj" -c Release -m:1 -v q
cp "$work/AcmeShop/bin/Release/net10.0/AcmeShop.dll" "$work/neg-extra-dll/bin/Release/net10.0/Extra.dll"
expect_fail extra-dll "AmbiguousExport: additional DLL Extra.dll" iso_dotnet build "$work/neg-extra-dll/AcmeMarket.csproj" -c Release -t:KilnPack -p:KilnPackageOutputPath="$work/neg-extra-out" -m:1
[[ -z "$(ls -A "$work/neg-extra-out")" ]]

# Neg 8: Fixture-only apiVersion (=0.2.63-libraries.1) still builds for legacy fixtures,
# and is verified to be refused by public TestKit below.
cp -a "$work/AcmeMarket" "$work/neg-fixture"
rm -rf "$work/neg-fixture/bin" "$work/neg-fixture/obj"
mkdir -p "$work/neg-fixture-out"
sed -i 's/"apiVersion": "0.2.63"/"apiVersion": "=0.2.63-libraries.1"/' "$work/neg-fixture/kiln.mod.json"
iso_dotnet build "$work/neg-fixture/AcmeMarket.csproj" -c Release -t:KilnPack -p:KilnPackageOutputPath="$work/neg-fixture-out" -m:1 -v q
fixture_kiln="$work/neg-fixture-out/acme-market-0.1.0.kiln"
[[ -f "$fixture_kiln" ]]
echo "PASS fixture-only apiVersion pack preserved for TestKit refusal check"

(cd "$out/packages" && sha256sum ./*.kiln > checksums.sha256)

echo "=== 10. Verify distributed Kiln.TestKit via kiln-unit-test AND archive-only tests ==="
# 10a: kiln-unit-test referencing AcmeMarket (exercises Kiln.TestKit.targets KilnTestKitModFolders + Load<TMod>)
iso_dotnet new kiln-unit-test -n PackedUnitTests -o "$work/PackedUnitTests" \
    --mod ../AcmeMarket/AcmeMarket.csproj --feed "$feed" --debug:custom-hive "$iso_hive"
rewrite_org "$work/PackedUnitTests/nuget.config" "$deps_feed"
python3 - "$work/PackedUnitTests/PackedUnitTests.csproj" <<'PY'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
text = p.read_text(encoding="utf-8").replace(
    "</PropertyGroup>",
    "    <NoWarn>$(NoWarn);KILNX036</NoWarn>\n  </PropertyGroup>",
    1,
)
p.write_text(text, encoding="utf-8")
PY
cat > "$work/PackedUnitTests/ModTests.cs" <<'CS'
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace PackedUnitTests;

public sealed class ModTests
{
    [Fact]
    public void Template_provider_loads_through_TestKit_targets_when_opted_in()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true });
        var mod = kiln.Load<AcmeMarket.AcmeMarketMod>();
        kiln.Step(2);
        Assert.True(mod.IsLoaded, mod.Error ?? kiln.DumpLogs());
    }

    [Fact]
    public void Default_harness_without_opt_in_refuses_template_provider()
    {
        using var kiln = new KilnHarness();
        kiln.Load<AcmeMarket.AcmeMarketMod>();
        Assert.Throws<ModLoadException>(() => kiln.Step());
    }
}
CS
iso_dotnet test "$work/PackedUnitTests/PackedUnitTests.csproj" -c Release -m:1 --logger "console;verbosity=normal"

# 10b: Archive-only TestKit project with ZERO ProjectReference to provider or consumer
mkdir -p "$work/ArchiveOnlyTests"
cp "$work/PackedUnitTests/nuget.config" "$work/ArchiveOnlyTests/nuget.config"
cat > "$work/ArchiveOnlyTests/ArchiveOnlyTests.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <OutputType>Exe</OutputType>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
    <NoWarn>\$(NoWarn);KILNX036</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Kiln.TestKit" Version="$version" />
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
    <PackageReference Include="xunit.v3" Version="3.1.0" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
  </ItemGroup>
</Project>
XML
cat > "$work/ArchiveOnlyTests/PackedSdkTests.cs" <<'CS'
using System.IO.Compression;
using Kiln.TestKit;
using Xunit;

namespace ArchiveOnlyTests;

public sealed class PackedSdkTests
{
    private static string Env(string key) => Environment.GetEnvironmentVariable(key)
        ?? throw new InvalidOperationException($"Missing env {key}");

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    public void Packed_provider_consumer_and_watcher_work_with_reload_and_unload(HarnessSide side)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions
        {
            CommunityLibraries = true,
            Side = side,
            WaitForWorldRunning = true,
        });
        var market = kiln.LoadLibraryPackage(Env("KILN_PROVIDER_KILN"));
        var shop = kiln.LoadLibraryPackage(Env("KILN_CONSUMER_KILN"));
        var watcher = kiln.LoadLibraryPackage(Env("KILN_WATCHER_KILN"));

        kiln.Step(2);
        Assert.True(kiln.HasLog("AcmeShop waiting", "acme-shop"), kiln.DumpLogs());
        Assert.Empty(kiln.FindLogs("AcmeShop quoted", "acme-shop"));

        kiln.ReportWorldRunning();
        kiln.Step();
        Assert.False(kiln.World.Loaded);
        Assert.Empty(kiln.FindLogs("AcmeShop quoted", "acme-shop"));

        kiln.Step(2);
        Assert.True(kiln.World.Loaded);
        Assert.Single(kiln.FindLogs("AcmeShop quoted 85", "acme-shop"));
        Assert.Single(kiln.FindLogs("AcmeShop observed 85", "acme-shop"));
        Assert.Single(kiln.FindLogs("AcmeWatcher saw 85", "acme-watcher"));

        Assert.Same(market, kiln.Reload(market));
        kiln.Step(3);
        Assert.Equal(2, kiln.FindLogs("AcmeShop quoted 85", "acme-shop").Count);

        Assert.Throws<InvalidOperationException>(() => kiln.Unload(market));
        kiln.Unload(shop, checkCollected: true);
        kiln.Unload(market, checkCollected: true);
        Assert.True(watcher.IsLoaded);
    }

    [Fact]
    public void Optional_consumer_runs_without_provider()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true });
        var watcher = kiln.LoadLibraryPackage(Env("KILN_WATCHER_KILN"));
        kiln.Step(3);
        Assert.True(watcher.IsLoaded, watcher.Error ?? kiln.DumpLogs());
        Assert.True(kiln.HasLog("AcmeWatcher absent MissingDependency", "acme-watcher"), kiln.DumpLogs());
        Assert.True(kiln.HasLog("AcmeWatcher tick active", "acme-watcher"), kiln.DumpLogs());
    }

    [Fact]
    public void Generated_test_double_serves_packed_consumer_without_provider_assembly()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true });
        kiln.LoadFolder(Env("KILN_DOUBLE_DIR"));
        kiln.LoadLibraryPackage(Env("KILN_CONSUMER_KILN"));
        kiln.Step(3);
        Assert.Single(kiln.FindLogs("AcmeShop quoted 27", "acme-shop"));
        Assert.Single(kiln.FindLogs("AcmeShop observed 27", "acme-shop"));
    }

    [Fact]
    public void Public_TestKit_refuses_fixture_only_apiVersion_archive()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true });
        kiln.LoadLibraryPackage(Env("KILN_FIXTURE_KILN"));
        Assert.Throws<ModLoadException>(() => kiln.Step());
    }

    [Fact]
    public void Repackaged_test_double_is_refused()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true });
        var zip = Path.Combine(kiln.KilnDirectory, "repacked-double.kiln");
        ZipFile.CreateFromDirectory(Env("KILN_DOUBLE_DIR"), zip);
        var ex = Assert.Throws<InvalidDataException>(() => kiln.LoadLibraryPackage(zip));
        Assert.Contains("loose TestKit folder", ex.Message, StringComparison.Ordinal);
    }
}
CS

KILN_PROVIDER_KILN="$provider_kiln" \
KILN_CONSUMER_KILN="$consumer_kiln" \
KILN_WATCHER_KILN="$watcher_kiln" \
KILN_DOUBLE_DIR="$work/AcmeMarketDouble/bin/Release/net10.0" \
KILN_FIXTURE_KILN="$fixture_kiln" \
iso_dotnet test "$work/ArchiveOnlyTests/ArchiveOnlyTests.csproj" -c Release -m:1 --logger "console;verbosity=normal"

(cd "$out/packages" && sha256sum -c checksums.sha256)
echo "ALL PACKED-SDK AND PUBLIC TESTKIT CHECKS PASSED"
