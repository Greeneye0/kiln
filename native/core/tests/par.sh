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
_par_rc=()

# Reap one of our own children, even if it died before running the command. A token returned by the worker itself
# can be lost to a signal and block the next part forever. Older Bash, or all jobs already done: wait by pid.
_par_reap() {
    local pid i rc=0
    if ((BASH_VERSINFO[0] > 5 || BASH_VERSINFO[0] == 5 && BASH_VERSINFO[1] >= 1)); then
        wait -n -p pid "${_par_pid[@]}" 2>/dev/null || rc=$?
    fi
    if [[ -z ${pid:-} ]]; then
        for pid in "${_par_pid[@]}"; do break; done
        rc=0
        wait "$pid" 2>/dev/null || rc=$?
    fi
    for i in "${!_par_pid[@]}"; do
        [[ ${_par_pid[i]} == "$pid" ]] || continue
        _par_rc[i]=$rc
        unset '_par_pid[i]'
        return 0
    done
    return 1
}

par() {
    [[ -n $_par_dir ]] || _par_dir=$(mktemp -d "${TMPDIR:-/tmp}/par.XXXXXX")
    local i=$_par_n
    _par_name[i]=$1
    shift
    if ((${#_par_pid[@]} >= _par_places)); then _par_reap; fi
    : >"$_par_dir/$i.log"
    (set -e; "$@") </dev/null >"$_par_dir/$i.log" 2>&1 &
    _par_pid[i]=$!
    _par_n=$((i + 1))
}

par_wait() {
    local i rc first=0 bad=
    while ((${#_par_pid[@]})); do _par_reap; done
    for ((i = 0; i < _par_n; ++i)); do
        rc=${_par_rc[i]}
        cat "$_par_dir/$i.log"
        if ((rc)); then
            echo "FAIL (exit $rc): ${_par_name[i]}"
            # native-suite.sh reads 77 as a skip. It must never mask a failure in another part.
            if ((first == 0 || (first == 77 && rc != 77))); then first=$rc bad=${_par_name[i]}; fi
        fi
    done
    if [[ -n $_par_dir ]]; then rm -rf "$_par_dir"; fi
    _par_dir= _par_n=0 _par_name=() _par_pid=() _par_rc=()
    ((first == 0)) || echo "first red: $bad (exit $first)"
    return "$first"
}
