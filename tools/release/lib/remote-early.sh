# SPDX-License-Identifier: MIT
# Sourced by remote-build.sh when KILN_PIPE_STAGES has the word files (docs/kiln/launcher/releasing.md, "Files that come early"): while the
# release is built on the rented machine, what a stage has finished comes here (lib/early_files.py) and is checked here (the target
# pc-checks of tools/pipe, pipeline/checks/pc.toml), so that both are done soon after the build. When it does not work out, whatever the
# reason, remote-build.sh fetches and checks the finished folder as it does without the word.
# Uses remote-build.sh's variables. The checks run in scopes named kiln-build-*, which stand still while the owner plays; the files go on
# coming then, slowly, and so does the signing. That also holds when the files come the old way after all (early_old_way).
# Everything here ends when remote-build.sh does, also when it is killed (setpriv, and early_files.py by itself).
early_dir=$r/early early_pull="" early_checks="" early_since="" early_mark=$$-$(date +%s)
early_game=$tools/.run/last-game   # touched every 5 s while a game runs
early_cores=${KILN_REMOTE_CHECK_CORES:-4}
early_slice=app-kilnchecks.slice   # all checks on this PC together: never more than these cores and 8 GB, whatever they start
early_scope=()
early_ssh=()
for x in "${ssh[@]}"; do [[ $x != ControlPath=* ]] || x+=-early; early_ssh+=("$x"); done   # a connection of its own: the signing does not wait behind it

early_env() {
  export PIPE_STORE=$r/pipe/store PIPE_RUNS=$r/pipe/runs PIPE_SCOPE_NAME=kiln-build-remote-step-$early_mark-
}

# early_begin: once the build has started. Fails when it cannot: the build goes on without it.
early_begin() {
  early_slices
  rm -rf -- "$early_dir" && mkdir -p "$early_dir"/{lists,relay} "$got" || return 1
  python3 -I - "$early_dir/pull.json" "$early_dir" "$r" "$got" "$work" "$vm_work" "$full" "$host" "$early_game" \
    "${KILN_REMOTE_GAME_KBPS:-2500}" "${early_ssh[@]}" <<'PY' || return 1
import json, sys
at, early, r, got, work, vm_work, full, host, game, kbps, *ssh = sys.argv[1:]
json.dump({"ssh": ssh, "host": host, "early": f"{vm_work}/early", "commit": full, "to": got, "arriving": f"{got}.arriving", "lock": f"{r}/early.lock",
           "stages": ["export", "cli", "runtime", "launcher-linux", "launcher-linux-final", "launcher-windows", "sdk", "samples", "folder"],
           "also": {"symbols": f"{work}/symbols", "api-index-xml": f"{work}/api-index-xml"}, "lists": f"{early}/lists",
           "relay": {"signed.jsonl": f"{r}/signed.jsonl", "updater.pub": f"{r}/embedded.pub"}, "relay_to": f"{early}/relay",
           "ended": f"{early}/ended", "game": game, "game_kbps": int(kbps)}, open(at, "w"), indent=1)
PY
  nice -n 10 python3 -I "$lib/early_files.py" pull "$early_dir/pull.json" >"$r/early.log" 2>&1 &
  early_pull=$!
  early_since=$(date +%s.%N)
  early_run >"$early_dir/checks.txt" 2>&1 &
  early_checks=$!
}

# early_scope: what comes before a command so that it runs in early_slice, in a scope that a game stops. Its last word is the scope's name.
early_slices() {
  systemctl --user set-property --runtime "$early_slice" CPUQuota=$((early_cores * 100))% MemoryMax=8G CPUWeight=10 IOWeight=10 2>/dev/null || true
  if systemd-run --user --scope --quiet --collect "--slice=$early_slice" true 2>/dev/null; then
    early_scope=(systemd-run --user --scope --quiet --collect "--slice=$early_slice" -p CPUWeight=10 -p IOWeight=10)
  else
    early_scope=()
    echo "remote-build: systemd gives no scope here, so a game does not stop the checks on this PC"
  fi
}
early_playing() { [[ -e $early_game ]] && (($(date +%s) - $(stat -c %Y "$early_game") < 20)); }

# early_old_way: files and checks after the build, as without the word files, but by the same rules for a game: transfers slowly, checks after it
early_old_way() {
  pull() { python3 -I "$lib/early_files.py" rsync "$early_dir/pull.json" -a "--partial-dir=$got.arriving" "$@"; }
  early_old_checks
}
early_old_checks() {
  before_check() {
    if early_playing; then echo "(a game runs: the checks go on after it)"; while early_playing; do sleep 5; done; fi
  }
  # shellcheck disable=SC2034   # remote-build.sh's
  if ((${#early_scope[@]})); then low=(early_low "${low[@]}"); fi
}
early_low() { "${early_scope[@]}" "--unit=kiln-build-remote-check-$early_mark-$RANDOM" -- "$@"; }

# the engine on this PC: a few cores, at the lowest priority
early_run() {
  local only=() s scope=()
  ((${#early_scope[@]} == 0)) || scope=("${early_scope[@]}" "--unit=kiln-build-remote-checks-$early_mark" --)
  early_env
  early_secrets
  if [[ -n $test ]]; then   # with keys made for a test nothing verifies against the real certificate
    for s in check-sums pc-signed pc-updater pc-scan pc-scan-api pc-scan-samples pc-scan-rest; do only+=(--only "$s"); done
  fi
  cd "$repo"
  exec "${scope[@]}" setpriv --pdeathsig TERM nice -n 19 ionice -c 3 tools/pipe/pipe run pc-checks --here --input "release=$got" \
    --input "relay=$early_dir/relay" --stages "$early_dir/lists" --cores "$early_cores" --ram-gb 6 "${only[@]}"
}
# KILN_SECRET_FILES: the files with this PC's secrets that are there. KILN_SECRET_SET: a made-up name for what is in them, new when it changed.
early_secrets() {
  local f digest kept="" name=""
  KILN_SECRET_FILES=""
  for f in "${secret_files[@]}"; do [[ ! -s $f ]] || KILN_SECRET_FILES+=${KILN_SECRET_FILES:+:}$f; done
  digest=$(tr ':' '\n' <<<"$KILN_SECRET_FILES" | while read -r f; do sha256sum <"$f"; done | sha256sum | cut -d' ' -f1)
  [[ ! -f $r/secret-set ]] || read -r kept name <"$r/secret-set"
  if [[ $kept != "$digest" || -z $name ]]; then
    name=$(od -An -N8 -tx1 /dev/urandom | tr -d ' \n')
    (umask 077; printf '%s %s\n' "$digest" "$name" >"$r/secret-set")
  fi
  export KILN_SECRET_FILES KILN_SECRET_SET=$name
}

# early_end: the build has ended. Waits for the last files; fails when the folder did not get whole this way.
early_end() {
  local rc=0
  : >"$early_dir/ended"
  wait "$early_pull" || rc=$?
  early_pull=""
  tail -1 "$r/early.log"
  ((rc == 0)) || { early_stop; return 1; }
}

# early_lines: the PASS and FAIL lines of the checks beside the build. Fails when they are no answer about the files that lie in $got now.
early_lines() {
  local rc=0 why
  wait "$early_checks" || rc=$?
  early_checks=""
  sed 's/^/  | /' "$early_dir/checks.txt" >>"$r/local-checks.log"
  if ! why=$( (early_env; python3 -I "$lib/pipe_checks.py" "$repo/tools/pipe" pc-checks "$rc" "$early_since" "$early_dir" "$r/local-checks.log" \
      "$got" "$early_dir/lists/folder.json") 2>&1 >>"$r/local-checks.log"); then
    echo "(the checks beside the build gave no answer: $(tail -1 <<<"$why"). They run again now; $early_dir/checks.txt)"
    early_old_checks
    return 1
  fi
  cat "$early_dir/pc-checks.results"
}

early_stop() {
  local i
  [[ -z $early_pull ]] || kill "$early_pull" 2>/dev/null || true
  if [[ -n $early_checks ]] && kill "$early_checks" 2>/dev/null; then
    for ((i = 0; i < 100; i++)); do kill -0 "$early_checks" 2>/dev/null || break; sleep 0.1; done
    # what stands still for a game hears nothing but this
    systemctl --user kill --signal=KILL "kiln-build-remote-checks-$early_mark.scope" "kiln-build-remote-step-$early_mark-*" 2>/dev/null || true
  fi
  early_pull="" early_checks=""
  "${early_ssh[@]}" -O exit "$host" 2>/dev/null || true
}
