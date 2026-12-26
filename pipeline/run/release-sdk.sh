#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# What a release has for mod authors, built by .NET, each with today's own script.
#   release-sdk.sh packages         release/sdk/*.nupkg (managed/Kiln.Sdk/pack.sh); mdk-stage/ and testkit-stage/: what the modding site reads
#   release-sdk.sh samples          release/samples/*.zip: every project of mods/samples as a mod to install
#   release-sdk.sh library-check    unsigned/: its Windows files, rest/: the others (tools/package/library-check.sh build)
#   release-sdk.sh library-check-pack   release/sdk/library-check and its zip, with the signed files
#   release-sdk.sh vsix             release/sdk/kiln-vscode-VERSION.vsix (tools/vscode/scripts/package.mjs)
#   release-sdk.sh site             release/sdk/api/: the modding site, guide and API reference (tools/docs-site/build.sh)
#   release-sdk.sh nuget-list       by hand, in a checkout, with the network and .NET's SDK (it only restores): prints pipeline/nuget-pack.txt anew
if [[ ${1:-} == nuget-list ]]; then
  set -euo pipefail
  . pipeline/run/dotnet-env.sh
  tmp=$(mktemp -d) && trap 'rm -rf "$tmp"' EXIT
  export NUGET_PACKAGES=$tmp/packages TMPDIR=$tmp
  {
    echo '<Solution>'
    printf '  <Project Path="%s" />\n' "$PWD"/managed/{Kiln.Api,Kiln.Testing,Kiln.Game,Kiln.TestKit,Kiln.LibraryCheck}/*.csproj "$PWD"/managed/services/*/*.csproj \
      "$PWD"/managed/Kiln.Analyzers/src/*/Kiln.{GameIds,Sigs.Generator,ImpactNatives}.csproj "$PWD"/managed/Kiln.Analyzers/src/Kiln.Analyzers/CodeFixes/*.csproj \
      "$PWD"/managed/Kiln.Sdk/{,packages/,bake/}*.csproj "$PWD"/mods/samples/*/*.csproj
    echo '</Solution>'
  } >"$tmp/all.slnx"
  dotnet restore "$tmp/all.slnx" --artifacts-path "$tmp/art" -v q -nologo >&2
  for rid in linux-x64 win-x64; do dotnet restore managed/Kiln.LibraryCheck/Kiln.LibraryCheck.csproj -r $rid -p:SelfContained=false --artifacts-path "$tmp/$rid" -v q -nologo >&2; done
  echo "# The NuGet packages of a release's SDK packages, sample mods and Kiln.LibraryCheck: id, version, SHA-256 of the .nupkg on nuget.org. After"
  echo "# a change of a package: pipeline/run/release-sdk.sh nuget-list >pipeline/nuget-pack.new && mv pipeline/nuget-pack.new pipeline/nuget-pack.txt,"
  echo "# then pipeline/run/fetch.py update fetch-pack-nuget."
  for f in "$NUGET_PACKAGES"/*/*/*.nupkg; do
    v=$(dirname "$f") sum=$(sha256sum "$f")
    echo "$(basename "$(dirname "$v")") $(basename "$v") ${sum%% *}"
  done | LC_ALL=C sort
  exit
fi

. pipeline/run/runtime-env.sh
version=$("$src/tools/release/version.sh" build)
cd "$src"
if [[ $1 == library-check-pack ]]; then
  sdk=$PIPE_OUT/release/sdk
  mkdir -p "$sdk"
  cp -r "$PIPE_DEP/library-check/rest" "$sdk/library-check"
  chmod -R u+w "$sdk/library-check"   # what a step takes is read-only, and its folders are copied that way
  cp "$PIPE_DEP"/sign-library-check/signed/* "$sdk/library-check/"
  chmod 644 "$sdk"/library-check/*
  chmod 755 "$sdk/library-check/Kiln.LibraryCheck"
  tools/package/library-check.sh finalize "$sdk" "$version"
  exit
fi
if [[ $1 == vsix ]]; then
  export KILN_OUT=$KILN_OUT/vscode SOURCE_DATE_EPOCH=${SOURCE_DATE_EPOCH:-1577836800}   # vsce packs with this time, else with now. Any fixed day (pack-env.sh)
  # the pinned debugger where fetch-netcoredbg.mjs keeps it: it checks the file and loads nothing
  debugger=$(sed -n 's/^const VERSION = "\(.*\)";$/\1/p' tools/vscode/scripts/fetch-netcoredbg.mjs)
  mkdir -p "$KILN_OUT/netcoredbg/$debugger"
  cp "$PIPE_DEP"/fetch-netcoredbg/netcoredbg-win64.zip "$KILN_OUT/netcoredbg/$debugger/"
  python3 pipeline/run/unpack.py npm "$PIPE_DEP/fetch-vscode-npm/npm.tar"
  cd tools/vscode
  npm ci --offline --no-audit --no-fund
  node scripts/package.mjs
  mkdir -p "$PIPE_OUT/release/sdk"
  cp "$KILN_OUT"/kiln-vscode-*.vsix "$PIPE_OUT/release/sdk/"
  exit
fi

. pipeline/run/dotnet-env.sh
if [[ $1 == site ]]; then
  export KILN_DOCS_STRICT=1 KILN_SDK_VERSION=${KILN_SDK_VERSION:-$version} KILN_DOCS_TRACKED=$work/files
  (cd "$PIPE_SRC" && find . -type f -printf '%P\0') | LC_ALL=C sort -z >"$KILN_DOCS_TRACKED"   # what release.sh lists of its export
  mkdir -p "$KILN_OUT" "$PIPE_OUT/release/sdk"
  cp -r "$PIPE_DEP"/sdk-packages/{mdk-stage,testkit-stage} "$KILN_OUT/"
  chmod -R u+w "$KILN_OUT"
  pipeline/run/tool-package.sh "$PIPE_DEP"/docfx/*.nupkg "$KILN_OUT/tools/docfx"
  tools/docs-site/build.sh "$PIPE_OUT/release/sdk/api"
  exit
fi

# as managed.sh: the packages of the one list, unpacked for this build alone, and no assembly says where it was built
export NUGET_PACKAGES=$work/packages PathMap="$src/=/kiln/,$KILN_OUT/=/build/work/out/"
python3 pipeline/run/unpack.py nuget "$work/nuget" "$PIPE_DEP/fetch-pack-nuget/nuget.tar"
case $1 in
  packages)
    export KILN_SDK_VERSION=${KILN_SDK_VERSION:-$version} KILN_NUGET_UPSTREAM=$work/nuget
    # (without KILN_API_BASELINE: the comparison with the last release is the check api-compat, on the same commit)
    managed/Kiln.Sdk/pack.sh 2>&1 | tee "$work/pack.log"
    # pack.sh leaves out what does not build and only warns. That is for a developer's own packages, never for a release's
    if grep '^pack: WARNING:' "$work/pack.log"; then echo "release-sdk: a release's packages have to be whole (the warnings above)" >&2; exit 1; fi
    mkdir -p "$PIPE_OUT/release/sdk"
    cp "$KILN_OUT"/nuget/*."$KILN_SDK_VERSION".nupkg "$PIPE_OUT/release/sdk/"
    python3 pipeline/run/steady-nupkg.py "$PIPE_OUT"/release/sdk/*.nupkg
    keep mdk-stage testkit-stage ;;
  samples)
    others=$(grep -l 'Sdk="Kiln.Sdk' mods/samples/*/*.csproj) || true
    [[ -z $others ]] || { echo "release-sdk: ${others//$'\n'/, } is built with the Kiln.Sdk package, which no sample was so far: pack it with -t:KilnPack here (tools/release/release.sh does)" >&2; exit 1; }
    printf '%s\n' "$src"/mods/samples/*/*.csproj >"$work/projects.txt"
    { echo '<Solution>'; sed 's|.*|  <Project Path="&" />|' "$work/projects.txt"; echo '</Solution>'; } >"$work/samples.slnx"
    export KILN_CATALOG=$PIPE_DEP/game-catalog/catalog   # Kiln.GameIds makes the game's ids out of it
    UseSharedCompilation=true dotnet build "$work/samples.slnx" -c Release --artifacts-path "$KILN_OUT/dotnet" -v q -nologo -nodeReuse:false
    # each project's own output folder: not `-o`, which every project that it references would write to as well
    dotnet msbuild tools/release/lib/sample-outdirs.proj -nologo -t:Show -p:KilnSampleList="$work/projects.txt" -p:ArtifactsPath="$KILN_OUT/dotnet" |
      awk -F'|' '/KILN-OUTDIR\|/ {print $2 "\t" $3}' >"$work/folders.tsv"
    [[ $(wc -l <"$work/folders.tsv") == $(wc -l <"$work/projects.txt") ]] ||
      { echo "release-sdk: MSBuild named the output folders of $(wc -l <"$work/folders.tsv") of $(wc -l <"$work/projects.txt") samples (tools/release/lib/sample-outdirs.proj)" >&2; exit 1; }
    mkdir -p "$PIPE_OUT/release/samples"
    cut -f2 "$work/folders.tsv" | xargs -d '\n' python3 pipeline/run/sample-zip.py "$PIPE_OUT/release/samples" ;;
  library-check)
    tools/package/library-check.sh build "$work/library-check" --version "$version" --artifacts "$work/library-check-dotnet"
    mkdir -p "$PIPE_OUT/unsigned"
    find "$work/library-check" -maxdepth 1 -type f \( -iname '*.dll' -o -iname '*.exe' \) -exec mv -t "$PIPE_OUT/unsigned" {} +
    cp -r "$work/library-check" "$PIPE_OUT/rest" ;;
  *) echo "release-sdk: what is $1?" >&2; exit 2 ;;
esac
# the build image waits 10 seconds for a compiler server that nobody ends (managed-check.sh does the same)
[[ -n ${PIPE_MARK:-} ]] || dotnet build-server shutdown --vbcscompiler
