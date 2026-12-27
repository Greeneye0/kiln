#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-labbot.dll, the players of the labs, for a finished release: $PIPE_OUT/tools/kiln/services/kiln-labbot.dll. No release has it, and this
# one never goes into one. It is built from the release's own source archive, with the version, commit and date that its runtime
# names: Kiln hooks nothing for a library with another build stamp.
#   gate-labbot.sh this|last
set -euo pipefail
case ${1:-} in
  this) source=("$PIPE_IN"/release/source/kiln-*-src.tar.gz) runtime=("$PIPE_IN"/release/runtime/kiln-runtime-*.zip) ;;
  last) source=("$PIPE_DEP"/fetch-last-source/kiln-*-src.tar.gz) runtime=("$PIPE_DEP"/fetch-last-runtime/kiln-runtime-*.zip) ;;
  *) echo "gate-labbot.sh this|last" >&2; exit 2 ;;
esac
[[ ${#source[@]} == 1 && -s ${source[0]} && ${#runtime[@]} == 1 && -s ${runtime[0]} ]] \
  || { echo "gate-labbot: one source archive and one runtime zip are needed, there are: ${source[*]} ${runtime[*]}" >&2; exit 1; }
read -r version git epoch build < <(python3 -I -c 'import datetime, json, sys, zipfile
m = json.loads(zipfile.ZipFile(sys.argv[1]).read("kiln-runtime.json"))
print(m["kiln"], m["git"], int(datetime.datetime.fromisoformat(m["created"]).timestamp()), m["version"])' "${runtime[0]}")
[[ -n ${build:-} ]] || { echo "gate-labbot: ${runtime[0]##*/} does not say what it was built from" >&2; exit 1; }

work=$TMPDIR/work src=$TMPDIR/work/src
mkdir -p "$src"
tar -xzf "${source[0]}" --no-same-owner --strip-components=1 -C "$src"
printf '%s\n' "$version" >"$src/VERSION"   # as release.sh does in its export; the archive has the working version
export KILN_OUT=$work/out KILN_GIT=$git SOURCE_DATE_EPOCH=$epoch KILN_RELEASE_BUILD=1
# Objects of earlier builds, as in native.sh: most of what the players need did not change since the last release
if [[ -d ${PIPE_CACHE:-/none}/cc-native ]]; then
  export CC_CACHE=$PIPE_CACHE/cc-native CC_FIXED=/opt CC_LOG=$work/cc.log
  export CMAKE_C_COMPILER_LAUNCHER="python3;-IS;$PIPE_SRC/tools/pipe/cc.py" CMAKE_CXX_COMPILER_LAUNCHER="python3;-IS;$PIPE_SRC/tools/pipe/cc.py"
fi
"$src/native/build.sh" kiln-labbot
dll=$KILN_OUT/cmake/bin/services/kiln-labbot.dll
stamp=${build#"$version"}
[[ ! $stamp =~ \.beta\.[0-9]+$ ]] || stamp=${stamp%.beta.*}   # a beta's number is not in the DLLs' stamp (native/cmake/kiln_build_stamp.sh)
grep -aqF "$stamp" "$dll" || { echo "gate-labbot: the DLL does not carry the stamp of Kiln $build" >&2; exit 1; }
install -D -m 644 "$dll" "$PIPE_OUT/tools/kiln/services/kiln-labbot.dll"
echo "kiln-labbot.dll for Kiln $build, from ${source[0]##*/}: in no release"
