#!/usr/bin/env bash
# Every Linux ELF of the given files (in the AppImage, deb, rpm and zips too) runs on glibc 2.35: the Steam Deck and Ubuntu 22.04.
# The release is built in an Ubuntu 22.04 container; a build on a newer host fails here.
# usage: check-glibc.sh FILE | rest     rest: what the other check-glibc steps don't name, the same patterns as in its src
# It names its files itself, because a red step's second try sees the whole release.
set -euo pipefail
own=("$1")
if [[ $1 == rest ]]; then
  own=(. -not -name '*.AppImage' -not -name '*.deb' -not -path ./SHA256SUMS -not -path './source/*' -not -path './windows/*' -not -path './updates/*'
    -not -path './nexus/windows/*')
fi
mapfile -d '' -t files < <(cd "$PIPE_IN/release" && find "${own[@]}" -not -type d -print0 | sort -z)
((${#files[@]})) || { echo "no file to look at: $1"; exit 1; }
files=("${files[@]#./}")
python3 -I tools/release/lib/release.py glibc "$PIPE_IN/release" "${files[@]/#/$PIPE_IN/release/}" --max 2.35 --tmp "$TMPDIR"
