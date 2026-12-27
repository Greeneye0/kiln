#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# core/src/clr_imports.h under plain Wine, no game and no window: another tool's DLL beside the game under a system DLL's
# name must not keep .NET from starting, and the tool must go on working. Shows the fault without the repair first.
# Fails when Wine, .NET or the build is missing.
#   KILN_OUT=<build dir> [KILN_TEST_WINE=<wine binary>] native/core/tests/test-clr-foreign-dll-wine.sh
# Needs wine, dotnet and the xwin SDK (clang-cl).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
export KILN_OUT=${KILN_OUT:-$here/../../build}
wine=${KILN_TEST_WINE:-wine}
"$here/../../build.sh" clr-foreign-dll-host
run=$KILN_OUT/clr-foreign-dll; app=$run/app; dlls=$KILN_OUT/cmake/bin/tests
rm -rf "$app" "$run/pub"; mkdir -p "$run/pfx" "$app"
# clr_wine_apc's program, published with its own runtime: here that runtime laid out as in kiln/dotnet, and an assembly to
# load: a library for any processor, as Kiln's are (Wine asks its mscoree.dll about those, and not about ClrWineApc.dll)
dotnet publish "$here/clr_wine_apc/ClrWineApc.csproj" -c Release -v q -nologo -o "$run/pub" \
  -p:BaseIntermediateOutputPath="$run/obj/" -p:BaseOutputPath="$run/bin/"
mkdir -p "$run/lib"
echo 'public static class ALibrary;' >"$run/lib/ALibrary.cs"
echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>' >"$run/lib/ALibrary.csproj"
dotnet build "$run/lib/ALibrary.csproj" -c Release -v q -nologo -o "$run/libout"
v=$(python3 -I - "$run/pub" <<'PY'
import json, pathlib, sys
pub = pathlib.Path(sys.argv[1])
targets = json.loads((pub / "ClrWineApc.deps.json").read_text())["targets"]
target, name, files = next((t, k, v) for t, libraries in targets.items() for k, v in libraries.items() if k.startswith("runtimepack.Microsoft.NETCore.App.Runtime."))
name = name.removeprefix("runtimepack.")
# hostfxr takes a folder for the framework only with this file in it
(pub / "Microsoft.NETCore.App.deps.json").write_text(json.dumps({"runtimeTarget": {"name": target, "signature": ""}, "targets": {target: {name: files}},
    "libraries": {name: {"type": "package", "serviceable": True, "sha512": ""}}}))
print(name.split("/")[1])
PY
)
net=$app/kiln/dotnet; mkdir -p "$net/host/fxr/$v" "$net/shared/Microsoft.NETCore.App"
cp "$run/libout/ALibrary.dll" "$app/"; mv "$run/pub/hostfxr.dll" "$net/host/fxr/$v/"
rm -f "$run"/pub/ClrWineApc.*; mv "$run/pub" "$net/shared/Microsoft.NETCore.App/$v"
echo "{\"runtimeOptions\":{\"tfm\":\"net10.0\",\"framework\":{\"name\":\"Microsoft.NETCore.App\",\"version\":\"$v\"}}}" >"$app/test.runtimeconfig.json"
cp "$dlls/clr-foreign-dll-host.exe" "$app/"
export WINEPREFIX=$run/pfx WINEDEBUG=-all DOTNET_EnableWriteXorExecute=0 DOTNET_gcServer=0  # as clr.cpp
unset DISPLAY; export WAYLAND_DISPLAY=kiln-no-display
trap '"$(dirname "$(command -v "$wine")")/wineserver" -k 2>/dev/null || true' EXIT
[[ -f $WINEPREFIX/system.reg ]] || WINEDLLOVERRIDES="mscoree=;mshtml=" "$wine" wineboot -i >/dev/null 2>&1
bad=0
# <wanted exit code or any> <DLL overrides> <file=stand-in,...> <words to the host>...
try() {
  local want=$1 overrides=$2 files=$3 rc=0 f; shift 3
  find "$app" -maxdepth 1 -name '*.dll' ! -name ALibrary.dll -delete
  for f in ${files//,/ }; do cp "$dlls/clr-foreign-${f#*=}.dll" "$app/${f%%=*}.dll"; done
  echo "== ${files:-no foreign DLL} ($overrides) $*"
  out=$(WINEDLLOVERRIDES="winedbg.exe=d;$overrides" timeout -k 5 60 "$wine" "$app/clr-foreign-dll-host.exe" ALibrary.dll "$@" 2>/dev/null) || rc=$?
  echo "$out"
  [[ $want == any || $rc == "$want" ]] || { echo "FAIL: exit $rc, wanted $want"; bad=1; }
}
has() { [[ $out == *"$1"* ]] || { echo "FAIL: not said: $1"; bad=1; }; }
hasnt() { [[ $out != *"$1"* ]] || { echo "FAIL: said: $1"; bad=1; }; }
try 0 "dbghelp=n,b" "" repair; hasnt repaired; hasnt foreign:
has "searches=0 files=0 loads=0 proxy-lookups=0 writes=0"
try 3 "dbghelp=n,b" dbghelp=one; has 0x8007013d                      # the fault: the missing functions alone ...
try 0 "dbghelp=n,b" dbghelp=whole; has "game function: the tool's"   # ... and not that the tool redirects a game function
for kind in one hook; do
  try 0 "dbghelp=n,b" dbghelp=$kind repair
  has "mscoree.dll: ImageNtHeader of dbghelp.dll: repaired"; has "MiniDumpWriteDump: the tool's"
  has "proxy-lookups=0"
done
has "game function: the tool's"
try 0 "dbghelp=n,b" dbghelp=whole repair; has "writes=0"; has "tool ImageNtHeader called: yes"; has "MiniDumpWriteDump: the tool's"
for kind in partial forward; do
  try 0 "dbghelp=n,b" dbghelp=$kind repair
  hasnt "ImageNtHeader of dbghelp.dll: repaired"; has "ImageRvaToVa of dbghelp.dll: repaired"
  [[ $kind != partial ]] || has "tool ImageNtHeader called: yes"
done
try 0 "dbghelp=n,b" dbghelp=one repair race
try 0 "dbghelp=n,b" dbghelp=one repair wrong-target
try 0 "dbghelp=n,b" dbghelp=one repair retry-restore
try 3 "dbghelp=n,b" dbghelp=one repair no-system; has "loads=0"; has "writes=0"
try 0 "dbghelp=n" dbghelp=one repair                                 # Wine's own dbghelp.dll cannot load at all
# the same fault under another name: mscoree.dll and shell32.dll import shlwapi.dll
try any "shlwapi=n,b" shlwapi=other load:shlwapi.dll
try 0 "shlwapi=n,b" shlwapi=other load:shlwapi.dll repair
[[ $out != *"foreign: shlwapi.dll"* ]] || has "of shlwapi.dll: repaired"   # newer Wine takes the system's all the same
hasnt "shell32.dll:"
try 0 "version,winmm,dbgcore=n,b" version=other,winmm=other,dbgcore=other load:version.dll load:winmm.dll load:dbgcore.dll repair
has "loads=0"; has "writes=0"
try 0 "dxgi,d3d12=n,b" dxgi=other,d3d12=other load:dxgi.dll load:d3d12.dll repair
hasnt foreign:; has "loads=0"; has "writes=0"
((bad == 0)) && echo "PASS: .NET starts beside another tool's DLL, and the tool keeps working"
exit "$bad"
