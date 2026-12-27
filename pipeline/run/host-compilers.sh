# Sourced by what compiles tests for this machine. It puts g++, c++, gcc, cc, clang++ and clang first on the PATH, each of them behind
# tools/pipe/cc.py: what one suite compiled the next one, and the next run, takes out of $PIPE_CACHE/cc-tests, and no more compilers are at work
# at once than the step has cores. The entry that uses it has cache = ["cc-tests"], needs = ["g++-16"] and tools/pipe/cc.py in src.
#   KILN_PLAIN_COMPILERS=1    without cc.py: is the verdict the same?
_newest() { # NAME: that compiler, 15 or newer. The effects' cooker has files that it takes in with #embed, and an older g++ does not know that
  local n v
  for n in "$1" "$1-16" "$1-15"; do
    v=$(command -v "$n") && v=$("$n" -dumpversion 2>/dev/null) && ((${v%%.*} >= 15)) && command -v "$n" && return
  done
  echo "no $1 of version 15 or newer is on the PATH: install g++-16" >&2
  return 1
}
_gxx=$(_newest g++) && _gcc=$(_newest gcc) || exit 1
mkdir -p "$TMPDIR/bin"
_front() { # NAME COMPILER
  local by=
  [[ -n ${KILN_PLAIN_COMPILERS:-} ]] || by="python3 -IS $(printf %q "$PIPE_SRC/tools/pipe/cc.py") "
  printf '#!/bin/sh\nexec %s%q "$@"\n' "$by" "$2" >"$TMPDIR/bin/$1"
  chmod +x "$TMPDIR/bin/$1"
}
_front g++ "$_gxx"; _front c++ "$_gxx"; _front gcc "$_gcc"; _front cc "$_gcc"
for _n in clang++ clang; do
  if _c=$(command -v "$_n"); then _front "$_n" "$_c"; fi
done
export PATH=$TMPDIR/bin:$PATH CXX=g++ CC=gcc CC_CACHE=$PIPE_CACHE/cc-tests CC_LOG=$TMPDIR/cc.log

compiler_facts() { # what cc.py did, as JSON; and now and then the oldest objects go
  if [[ -z $(find "$CC_CACHE/.trimmed" -mmin -720 2>/dev/null) ]] && mkdir -p "$CC_CACHE" && touch "$CC_CACHE/.trimmed"; then
    python3 -IS "$PIPE_SRC/tools/pipe/cc.py" --trim "${CC_KEEP_GB:-16}" >/dev/null
    find "/tmp/kiln-suites-$UID/places" -mindepth 1 -maxdepth 1 -mmin +2880 -exec rm -rf {} + 2>/dev/null
  fi
  python3 -IS "$PIPE_SRC/tools/pipe/cc.py" --sum "$CC_LOG"
}

# The paths of the sources and of $KILN_OUT are in the debug information and in __FILE__, so they are part of an object's name in the
# cache. The step's own folders are new each time: a test works through links that are called the same in every run, on every machine.
# A second test of that name at the same time (another run) takes the next room. In no room at all it only compiles more.
same_names() { # NAME: goes to $room/src; the test gets $KILN_OUT and TMPDIR=$room/tmp
  local base=/tmp/kiln-suites-$UID n
  room=
  if mkdir -p -m 700 "$base" && [[ -O $base && ! -L $base ]]; then
    for n in 1 2 3 4 5 6 7 8; do
      room=$base/$(tr / . <<<"$1").$n
      if mkdir -p "$room" && exec 9>"$room/lock" && flock -n 9; then break; fi
      room=
    done
  fi
  if [[ -z $room ]]; then room=$TMPDIR/room; mkdir "$room" || return; fi
  trap 'rm -f "$room/src" "$room/out" "$room/tmp"' EXIT
  mkdir "$TMPDIR/out"
  ln -sfn "$PIPE_SRC" "$room/src" && ln -sfn "$TMPDIR/out" "$room/out" && ln -sfn "$TMPDIR" "$room/tmp" && cd "$room/src" || return
  export KILN_OUT=$room/out CC_LINKED=$room/src
  # one limit for all steps of this run (its name is the first part of PIPE_MARK). A run of another job has its own share of the machine
  local places=$base/places/${PIPE_MARK%-*}
  if [[ -n ${PIPE_ALL_CORES:-} && $room == "$base"/* ]] && mkdir -p "$places"; then export CC_PLACES=$places:$PIPE_ALL_CORES; fi
}
