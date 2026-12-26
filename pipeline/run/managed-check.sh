#!/usr/bin/env bash
# The one build of all managed projects for the full check: managed-check.sh [PROJECT.csproj …]   (without names: all of them)
#   managed-check.sh packages     by hand, in a checkout, with the network and .NET's SDK: prints pipeline/nuget-check.txt anew
#
# Every project with a PublicAPI.Shipped.txt (so the PublicApiAnalyzers see it), Kiln.Host and every unit test project, as one
# solution, so that each project is built once. Leaves bin/<project>/release/…: the whole folder of Kiln.Host, the tests and the
# mods they need, and DLL, XML and PDB of a library (each test has its own copy of the libraries it uses). Leaves api/ for the
# checks of the API: DLL, XML and list of source files (<project>.sources) of every library, and Kiln.Host.dll, which docfx
# needs beside them. A change that touches only tests leaves api/ as it was, and those checks have nothing to do.
#
# The build must not know where it ran, since the tests run elsewhere: the paths in the assemblies lead from a test's own folder
# (bin/<project>/release) to ../../../src, and lists of assemblies say @bin@ for the folder bin. dotnet-test.sh lays both out.
set -euo pipefail
. pipeline/run/dotnet-env.sh

stop() {   # MESSAGE [LOG]
  echo "managed-check: $1" >&2
  [[ -z ${PIPE_REPORT:-} ]] || python3 -I pipeline/run/dotnet_errors.py "$@" >"$PIPE_REPORT"
  exit 1
}

packages=
if [[ ${1:-} == packages ]]; then
  packages=1 TMPDIR=$(mktemp -d) PIPE_CORES=$(nproc)
  trap 'rm -rf "$TMPDIR"' EXIT
  shift
fi
art=$TMPDIR/art
mkdir -p "$art"

libraries=()
while IFS= read -r f; do
  p=("${f%/*}"/*.csproj)
  [[ ${#p[@]} == 1 && -f ${p[0]} ]] || stop "${f%/*} has a PublicAPI.Shipped.txt but not exactly one .csproj"
  libraries+=("${p[0]}")
done < <(find managed -name PublicAPI.Shipped.txt | LC_ALL=C sort)
if (($#)); then
  projects=("$@")
else
  projects=("${libraries[@]}" managed/Kiln.Host/Kiln.Host.csproj
    managed/tests/*/*.csproj managed/Kiln.Analyzers/tests/*/*.csproj managed/services/Kiln.DevTools/tests/*.csproj
    mods/samples/Paperwing/tests/Paperwing.Tests.csproj
    mods/tests/registry-proof-test/host-tests/RegistryProofTest.Tests.csproj
    managed/Kiln.Analyzers/tools/ApiScan/ApiScan.csproj tools/release/apicompat-report/ApiCompatReport.csproj)
  # A test project in any other folder would never run, and nothing would say so.
  other=$(grep -rl --include='*.csproj' 'Include="xunit\.v3"' managed | grep -vxF "$(printf '%s\n' "${projects[@]}")") || true
  [[ -z $other ]] || stop "no step runs the test project ${other//$'\n'/, }: move it to managed/tests/<name>/, or name its folder in managed-check.sh and in managed.toml"
fi
{
  echo '<Solution>'
  printf '  <Project Path="%s" />\n' "${projects[@]/#/$PWD/}"
  echo '</Solution>'
} >"$TMPDIR/check.slnx"

# A fixed commit and time in Kiln.Api's stamp: a commit that changes nothing here must not give another build.
export SOURCE_DATE_EPOCH=946684800 KILN_GIT=0000000
export PathMap="$PWD/=../../../src/,$art/=../../../art/" KilnTestRepository=../../../src/
export KILN_OUT=$art          # where mods built in the repository put Kiln's build tasks
options=("$TMPDIR/check.slnx" --artifacts-path "$art" -v q -nologo -nodeReuse:false "-m:$PIPE_CORES"
  -p:Configuration=Release -p:ShouldUnsetParentConfigurationAndPlatform=false -p:EnableSourceControlManagerQueries=false -p:KilnWriteSources=true)

# Each build unpacks the packages into a folder of its own, from the one file that the fetch step brought: two restores that unpack
# the same package into one folder at once end with "Could not find file …/packages/…".
export NUGET_PACKAGES=$TMPDIR/packages
if [[ $packages ]]; then
  dotnet restore "${options[@]}" >&2
  echo "# The NuGet packages of managed-check: id, version, SHA-256 of the .nupkg on nuget.org. After a change of a package:"
  echo "# pipeline/run/managed-check.sh packages >pipeline/nuget-check.new && mv pipeline/nuget-check.new pipeline/nuget-check.txt,"
  echo "# then pipeline/run/fetch.py update fetch-check-nuget."
  for f in "$NUGET_PACKAGES"/*/*/*.nupkg; do
    v=$(dirname "$f") sum=$(sha256sum "$f")
    echo "$(basename "$(dirname "$v")") $(basename "$v") ${sum%% *}"
  done | LC_ALL=C sort
  exit
fi
SECONDS=0
python3 pipeline/run/unpack.py nuget "$TMPDIR/nuget" "$PIPE_DEP/fetch-check-nuget/nuget.tar"
# A version that the list does not have is an error: NuGet would take a higher one and only warn, so this would not be the real build.
dotnet restore "${options[@]}" "-warnaserror:NU1601;NU1602;NU1603;NU1604;NU1608" 2>&1 | tee "$TMPDIR/restore.log" ||
  stop "dotnet restore failed. If it misses a package (NU1101, NU1102, NU1603): pipeline/nuget-check.txt says how to add it" "$TMPDIR/restore.log"
echo "restore: ${SECONDS}s"

SECONDS=0
# One compiler server for all projects. The image switches it off, since it outlives the build: here it is ended.
UseSharedCompilation=true dotnet build "${options[@]}" --no-restore 2>&1 | tee "$TMPDIR/build.log" || stop "dotnet build failed" "$TMPDIR/build.log"
[[ -n ${PIPE_MARK:-} ]] || dotnet build-server shutdown --vbcscompiler   # outside the image the engine ends it, by its name
echo "build: ${SECONDS}s, ${#projects[@]} projects named, $(find "$art/bin" -mindepth 1 -maxdepth 1 | wc -l) built"

# What the solution leaves out is not built, and the build is green all the same. So everything named must be there, and every service.
absent=()
while IFS= read -r f; do
  n=$(basename "$f" .csproj) dll=$(sed -n 's:.*<AssemblyName>\(.*\)</AssemblyName>.*:\1:p' "$f")
  [[ -f $art/bin/$n/release/${dll:-$n}.dll ]] || absent+=("$f")
done < <({ printf '%s\n' "${projects[@]}"
           (($#)) || printf '%s\n' managed/Kiln.Testing/Kiln.Testing.csproj managed/services/*/*.csproj; } | LC_ALL=C sort -u)
((!${#absent[@]})) || stop "not built, though the build is green: ${absent[*]}"

mkdir "$PIPE_OUT/bin" "$PIPE_OUT/api"
for f in "${libraries[@]}"; do
  n=$(basename "$f" .csproj)
  from=$art/bin/$n/release to=$PIPE_OUT/bin/$n/release
  [[ -d $from ]] || continue     # only when single projects were named
  mkdir -p "$to"
  mv "$from/$n.sources" "$PIPE_OUT/api/"
  for x in dll xml; do [[ ! -f $from/$n.$x ]] || cp "$from/$n.$x" "$PIPE_OUT/api/"; done
  for x in dll xml pdb; do [[ ! -f $from/$n.$x ]] || mv "$from/$n.$x" "$to/"; done
  rm -rf "$art/bin/$n"
done
# lists of coverage tools: they name the folder of the build, and no test reads them
find "$art/bin" -name '.msCoverageSourceRootsMapping_*' -delete
[[ ! -f $art/bin/Kiln.Host/release/Kiln.Host.dll ]] || cp "$art/bin/Kiln.Host/release/Kiln.Host.dll" "$PIPE_OUT/api/"
mv "$art"/bin/* "$PIPE_OUT/bin/"
# A mod says in its manifest when it was built, down to the second: here always the moment of the stamp, or no two builds are the same.
find "$PIPE_OUT/bin" -mindepth 3 -maxdepth 3 -name kiln.mod.json -exec sed -i -E \
  "s/(\"built\": \")[^\"]*/\1$(date -u -d "@$SOURCE_DATE_EPOCH" +%FT%TZ)/" {} +

lists=$(find "$PIPE_OUT/bin" -name '*.txt' -exec grep -lF "$art/bin/" {} +) || true
[[ -z $lists ]] || sed -i "s|$art/bin/|@bin@/|g" $lists
# Whatever still names the build's folder (as UTF-8, or as UTF-16 in an assembly) would send a test to a place that is gone.
wide() { sed 's/./\\Q&\\E\\x00/g' <<<"$1"; }
names=
for p in "$art/" "$NUGET_PACKAGES/" "$PWD/"; do names+="|\Q$p\E|$(wide "$p")"; done
bad=$(cd "$PIPE_OUT" && find bin api -type f -print0 | LC_ALL=C xargs -0 -P "$PIPE_CORES" -n 100 grep -laP "${names:1}") || true
[[ -z $bad ]] || stop "these outputs name the folder they were built in: $(head -20 <<<"$bad" | paste -sd' ')"
