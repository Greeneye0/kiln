#!/usr/bin/env bash
# A test that is a script, shell or Python, and builds what it needs into $KILN_OUT: script-test.sh PATH. It works in a copy of the sources.
# A Python test is started by python-test.py, which counts what ran; its entry has that file in src.
set -euo pipefail
export KILN_OUT=${KILN_OUT:-$TMPDIR/out}
[[ -z ${PIPE_CACHE:-} ]] || export NUGET_PACKAGES=$PIPE_CACHE/nuget
cp -r . "$TMPDIR/tree" && chmod -R u+w "$TMPDIR/tree" && cd "$TMPDIR/tree"
case $1 in
  *.py) exec python3 pipeline/run/python-test.py "$1" ;;
  *) exec bash "$1" ;;
esac
