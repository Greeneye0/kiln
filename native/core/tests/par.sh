# SPDX-License-Identifier: MIT
# Sourced by native test suites: parts of a suite that do not depend on each other run side by side, up to $PIPE_CORES (2 without it) at a time.
#   . "$here/../../../core/tests/par.sh"
#   par NAME COMMAND…    starts it as soon as a place is free. A function with "compile, then run" keeps `set -e` inside, so a failed
#                        compile fails the part. What it prints is kept until par_wait
#   par_wait             waits for all of them, prints what each one said in the order they were started, names the red ones and
#                        returns the exit code of the first red one
# A part must not write a file that another part reads or writes: give each one its own.
_par_places=${PIPE_CORES:-2}
[[ $_par_places =~ ^[1-9][0-9]*$ ]] || _par_places=2
_par_dir=
_par_n=0
_par_name=()
_par_pid=()

_par_open() {
    _par_dir=$(mktemp -d "${TMPDIR:-/tmp}/par.XXXXXX")
    mkfifo "$_par_dir/places"
    exec {_par_sem}<>"$_par_dir/places"
    local i
    for ((i = 0; i < _par_places; ++i)); do echo >&"$_par_sem"; done
}

par() {
    [[ -n $_par_dir ]] || _par_open
    local i=$_par_n
    _par_name[i]=$1
    shift
    read -r -u "$_par_sem"
    (
        set +e
        (
            set -e
            "$@"
        ) </dev/null >"$_par_dir/$i.log" 2>&1
        echo $? >"$_par_dir/$i.rc"
        echo >&"$_par_sem"
    ) &
    _par_pid[i]=$!
    _par_n=$((i + 1))
}

par_wait() {
    local i rc first=0 bad=
    for ((i = 0; i < _par_n; ++i)); do
        wait "${_par_pid[i]}" 2>/dev/null || true
        rc=$(cat "$_par_dir/$i.rc" 2>/dev/null) || rc=
        [[ $rc =~ ^[0-9]+$ ]] || rc=127 # no code: the part's shell was killed
        cat "$_par_dir/$i.log"
        if ((rc)); then
            echo "FAIL (exit $rc): ${_par_name[i]}"
            ((first)) || { first=$rc bad=${_par_name[i]}; }
        fi
    done
    if [[ -n $_par_dir ]]; then
        exec {_par_sem}>&-
        rm -rf "$_par_dir"
    fi
    _par_dir= _par_n=0 _par_name=() _par_pid=()
    ((first == 0)) || echo "first red: $bad (exit $first)"
    return "$first"
}
