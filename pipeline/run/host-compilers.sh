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
  # -g becomes -g1: the lines and functions that a sanitizer names, without the types and variables that only a debugger asks for. That is a
  # fifth of a large source's time, and half of its object. A script that wants more says -g2 or -g3
  printf '#!/bin/sh\nfor a; do shift; [ "$a" != -g ] || a=-g1; set -- "$@" "$a"; done\nexec %s%q "$@"\n' "$by" "$2" >"$TMPDIR/bin/$1"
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
    find "/tmp/kiln-suites-$UID/memo" -type f -mmin +2880 -delete 2>/dev/null
    find "/tmp/kiln-suites-$UID/places" -mindepth 1 -maxdepth 1 -mmin +2880 -exec rm -rf {} + 2>/dev/null
  fi
  python3 -IS "$PIPE_SRC/tools/pipe/cc.py" --sum "$CC_LOG"
}

# The paths of the sources and of $KILN_OUT are in the debug information and in __FILE__, so they are part of an object's name in the
# cache. The step's own folders are new each time: a test works through links that are called the same in every run, on every machine.
# All tests of one entry read the same files, so they also go through the same link to them, and what one of them compiled is there for the
# others. $KILN_OUT and TMPDIR are each test's own; an option that names a folder in there, for a source that never asks for it, does not make
# another object of it (CC_LOOSE, cc.py). A second test of that name at the same time (another run) takes the next room. In no room at all it
# only compiles more.
same_names() { # NAME: goes to $src; the test gets $KILN_OUT and TMPDIR=$room/tmp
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
  trap 'rm -f "$room/out" "$room/tmp"' EXIT
  mkdir "$TMPDIR/out"
  ln -sfn "$TMPDIR/out" "$room/out" && ln -sfn "$TMPDIR" "$room/tmp" && _same_sources "$base" && cd "$src" || return
  export KILN_OUT=$room/out CC_LINKED=$src CC_LOOSE=$room/out
  [[ $room != "$base"/* ]] || export CC_MEMO=$base/memo
  # one limit for all steps of this run (its name is the first part of PIPE_MARK). A run of another job has its own share of the machine
  local places=$base/places/${PIPE_MARK%-*}
  if [[ -n ${PIPE_ALL_CORES:-} && $room == "$base"/* ]] && mkdir -p "$places"; then export CC_PLACES=$places:$PIPE_ALL_CORES; fi
}

# $src: a link to $PIPE_SRC that all steps of this entry share as long as they see the same folder. Whoever uses it holds its lock with the
# others; it is turned to another folder only by one who has the lock alone. The gate is held for the moment in which that is decided.
_same_sources() { # BASE
  local at how n
  src=$room/src
  if [[ $room == "$1"/* ]] && exec 7>"$1/gate" && flock -w 60 7; then
    # the link that this run's other steps use already, else the first that nobody uses
    for how in shared alone; do
      for n in 1 2 3 4 5 6 7 8; do
        at=$1/of.${PIPE_STEP%%/*}.$n
        [[ $how == alone || $(readlink "$at/src") == "$PIPE_SRC" ]] || continue
        mkdir -p "$at" && exec 8>"$at/lock" || continue
        if [[ $how == shared ]]; then
          flock -n -s 8 && src=$at/src && break 2
        elif flock -n 8 && ln -sfn "$PIPE_SRC" "$at/src" && flock -n -s 8; then
          src=$at/src
          break 2
        fi
        exec 8>&-
      done
    done
  fi
  exec 7>&-
  [[ $src == "$room/src" ]] || return 0
  trap 'rm -f "$room/out" "$room/tmp" "$room/src"' EXIT
  ln -sfn "$PIPE_SRC" "$src"
}
