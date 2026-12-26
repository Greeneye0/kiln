# SPDX-License-Identifier: MIT
# The release's checks side by side: release.sh sources this in its stage "checks" when KILN_PIPE_STAGES has the word checks
# (docs/kiln/launcher/releasing.md, "The checks side by side"). pipe_checks fills results=() with the same lines as run_checks of
# checks.sh, from `pipe run release-checks`: every line but a PASS comes back as a FAIL. The steps are in pipeline/checks/.
# With the word gate the labs on real servers (`pipe run release-gate`, pipeline/checks/gate.toml) are more such lines.

# Files in which this checkout may be newer than the released commit: the release tools, the pipeline itself and the labs.
pipe_checks_tools=(':(exclude)labs' ':(exclude)tools/release' ':(exclude)tools/pipe' ':(exclude)pipeline' ':(exclude)tools/test-nexus-disabled.sh'
  ':(exclude)docs/kiln/launcher/releasing.md')

# Prints why this build needs the checks of checks.sh; nothing if the steps fit it.
pipe_checks_refused() {
  if ((worktree)); then echo "a build of the working tree"
  elif [[ $channel == beta ]]; then echo "a test build ($name)"
  elif ((launcher_only)); then echo "a build of the launcher alone"
  elif ((skip_windows)); then echo "a build without the Windows files"
  elif ((!signing)); then echo "the Windows files are not signed"
  elif ((host_build)); then echo "a build with this machine's own glibc"
  elif [[ -n ${KILN_RELEASE_OVERLAY:-} ]]; then echo "a build with other build scripts (KILN_RELEASE_OVERLAY)"
  elif [[ $feed_url != "https://frostdev.io/kiln/downloads/$name/sdk/feed/" ]]; then echo "another address for the NuGet feed (KILN_FEED_URL)"
  # (1.0) goes as soon as a step of release.toml reads the pin and the download as checks.sh does (check_runtime_pack, --runtime-pin)
  elif [[ -e $repo/tools/release/lib/runtimepack.py ]] && ! grep -qsF runtimepack.py "$repo/pipeline/checks/release.toml"; then
    echo "the direct launchers download their runtime, and the steps do not check that download and its pin yet"
  elif [[ -n $(git -C "$repo" status --porcelain -- . "${pipe_checks_tools[@]}") ]]; then echo "this checkout has uncommitted files (git status)"
  elif ! git -C "$repo" diff --quiet "$full" HEAD -- . "${pipe_checks_tools[@]}"; then
    echo "this checkout's sources are not the ones of ${full:0:7}, and the steps read them"
  fi
}

pipe_gate() { [[ " ${KILN_PIPE_STAGES:-} " == *" gate "* ]]; }
# in this release's own work folder: a run holds a copy of the release's files (about 2 GB) until it ends.
# The gate has journals of its own, since it runs beside the checks. A server that gets its time late misses blows, so the labs go first.
pipe_env() {   # [TARGET]
  export PIPE_STORE=$work/pipe/store PIPE_RUNS=$work/pipe/runs KILN_BUILD_HOME=$HOME
  if [[ ${1:-} == release-gate ]]; then export PIPE_RUNS=$work/pipe/gate-runs PIPE_FIRST=gate-lab; fi
  export KILN_SECRET_FILES=$key.password:$key:${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}:$HOME/.config/kiln-release/nexus.env
}
pipe_run() (   # TARGET ARG...
  pipe_env "$1"
  more=()
  [[ $1 != release-gate ]] || more=(--keep-going)   # it is over in minutes: all that is red, not only the first
  cd "$repo" && exec tools/pipe/pipe run "$1" --here "${more[@]}" "${@:2}"
)
# once per machine; a release on a rented machine gets the images from the one that starts it. Without them two checks say so.
pipe_images() {
  "$here/linux-build/start-image.sh" >>"$log" 2>&1 || note "the images of the start test are not here and cannot be built (see $log)"
  ! pipe_gate || "$here/linux-build/start-image.sh" --update >>"$log" 2>&1 || note "the image of the self-update is not here and cannot be built (see $log)"
}

# With the word files too, release.sh calls this once its stages are planned: a run beside the build, whose checks begin when the stages
# they need are listed (lib/early-files.sh). It has half the machine until the last list, and the lowest priority. pipe_checks waits for it.
# It ends with this script, also when that is killed (setpriv).
pipe_checks_early() {
  early_failed && return 0
  [[ -z $(pipe_checks_refused) ]] || return 0   # pipe_checks says why
  early_since=$(date +%s.%N)
  (
    pipe_images
    pipe_env
    cd "$repo"
    exec setpriv --pdeathsig TERM nice -n 19 tools/pipe/pipe run release-checks --here --input "release=$early_dir/release" \
      --stages "$early_dir/lists" --early-cores $((($(nproc) + 1) / 2)) \
      --ram-gb $(($(sed -n 's/^MemTotal: *\([0-9]*\) kB/\1/p' /proc/meminfo) / 2097152))
  ) >"$early_dir/checks.txt" 2>&1 &
  early_pid=$!
  note "checks: they begin when their files are finished, beside the build (log: $early_dir/checks.txt)"
  if pipe_gate; then
    (
      pipe_env release-gate
      cd "$repo"
      exec setpriv --pdeathsig TERM tools/pipe/pipe run release-gate --here --keep-going --input "release=$early_dir/release" --stages "$early_dir/lists"
    ) >"$early_dir/gate.txt" 2>&1 &
    early_gate_pid=$!
    note "gate: the labs begin when the runtime is finished, beside the build (log: $early_dir/gate.txt)"
  fi
}
# pipe_wait TARGET PID LOG: the end of such a run, its lines in $work/checks/TARGET.results. Fails when it gave no answer about the files of the
# finished folder.
pipe_wait() {
  local rc=0 why
  if early_failed; then end_tree "$2"; fi
  wait "$2" || rc=$?
  early_failed && return 1   # early_give_up has said why
  cp "$3" "$work/checks/$1.txt"
  why=$(pipe_lines "$1" "$rc" "$early_since" "$out" "$early_dir/lists/folder.json" 2>&1) && return
  note "the checks beside the build gave no answer: $(tail -1 <<<"$why") (see $3). They run again, on the finished folder"
  return 1
}
# pipe_lines TARGET EXIT_CODE SINCE [FOLDER LIST]: a run's lines into $work/checks/TARGET.results, what it printed into the log
pipe_lines() {
  sed 's/^/  | /' "$work/checks/$1.txt" >>"$log" || true # it is there for people; the lines come from the run's own files
  (pipe_env "$1"; python3 -I "$lib/pipe_checks.py" "$repo/tools/pipe" "$1" "$2" "$3" "$work/checks" "$log" "${@:4}") >>"$log"
}

pipe_checks() {
  local why rc since target answered=" "
  why=$(pipe_checks_refused)
  if [[ -n $why ]]; then
    note "the checks run one after another, not in tools/pipe: $why"
    # shellcheck disable=SC2086
    end_tree ${early_pid:-} ${early_gate_pid:-}
    early_pid="" early_gate_pid=""
    # shellcheck source=../checks.sh
    source "$here/checks.sh"
    run_checks
    ! pipe_gate || results+=("FAIL  the labs of the release gate did not run: they are for a release, and this is $why")
    return
  fi
  rm -rf "$work/checks" && mkdir -p "$work/checks"
  if [[ -n ${early_pid:-} ]] && pipe_wait release-checks "$early_pid" "$early_dir/checks.txt"; then answered+="release-checks "; else pipe_images; fi
  if [[ -n ${early_gate_pid:-} ]] && pipe_wait release-gate "$early_gate_pid" "$early_dir/gate.txt"; then answered+="release-gate "; fi
  early_pid="" early_gate_pid=""
  for target in release-checks ${rpm:+check-rpm} $(! pipe_gate || echo release-gate); do
    rc=0 since=$(date +%s.%N)
    if [[ $answered != *" $target "* ]]; then
      pipe_run "$target" --input "release=$out" >"$work/checks/$target.txt" 2>&1 || rc=$?
      pipe_lines "$target" "$rc" "$since" 2>>"$log" || { results+=("FAIL  $target gave no results: tools/pipe ended with $rc (see $log)"); continue; }
    fi
    mapfile -t -O "${#results[@]}" results <"$work/checks/$target.results"
  done
}
