#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# tools/control-live/lab.sh: the control port beside a real Kiln server, as a lab driver (it needs the lab's
# KILN_LAB_* variables):
#   /mnt/Dongus/kiln-wave/tools/run lab <worktree> --on hz1 --build --name cp-live --out <dir> -- bash tools/control-live/lab.sh
# 1. builds kilnctl and kiln-manage's control_live test from this tree;
# 2. makes a kilnctl instance of the lab's server folder (its Wine prefix, wine on PATH, no ntsync needed) in a private
#    XDG home, and stops the server the lab started (it ran without the control port);
# 3. `kilnctl control enable` (on 127.0.0.1): the owner's password and the pin, printed once, go to a private file;
#    the units run under tools/control-live/systemctl (a lab runner has no user systemd);
# 4. runs `lab_end_to_end`: host.start through kiln@, KAP's port off the control port, Kiln.Admin's ops relayed,
#    server_restart through the port, host.stop's hold;
# 5. stops both units and copies their logs (never the password) to $KILN_LAB_OUT.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
: "${KILN_LAB_DIR:?run me as a lab driver}" "${KILN_LAB_NAME:?}" "${KILN_LAB_QUERY_PORT:?}" "${KILN_LAB_CTL:?}" "${KILN_LAB_OUT:?}"
name=cplive
q=$KILN_LAB_QUERY_PORT
T=$(mktemp -d "${TMPDIR:-/tmp}/cp-live.XXXXXX")
chmod 700 "$T"
export XDG_CONFIG_HOME=$T/config XDG_STATE_HOME=$T/state CPL_UNITS=$T/units CPL_LAB_DIR=$KILN_LAB_DIR
mkdir -p "$XDG_CONFIG_HOME/kiln/instances" "$XDG_STATE_HOME" "$CPL_UNITS" "$T/bin"
export CARGO_TARGET_DIR=${CPL_TARGET:-$HOME/kiln-runner/ct-cp-live}
rc=0

cleanup() {
  set +e
  if [ -x "$T/bin/systemctl" ]; then
    "$T/bin/systemctl" --user stop "kiln-control@$name.service"
    "$T/bin/systemctl" --user stop "kiln@$name.service"
  fi
  mkdir -p "$KILN_LAB_OUT/cp-live"
  cp "$CPL_UNITS"/*.log "$KILN_LAB_OUT/cp-live/" 2>/dev/null
  cp "$XDG_STATE_HOME/kiln/control/$name/audit.jsonl" "$KILN_LAB_OUT/cp-live/" 2>/dev/null
  cp "$XDG_CONFIG_HOME/kiln/instances/$name.toml" "$KILN_LAB_OUT/cp-live/instance.toml" 2>/dev/null
  rm -rf "$T"
}
trap cleanup EXIT

echo "== cp-live lab: build kilnctl and the control_live test ($(date -u +%T))"
cargo build -p kilnctl
cargo test -p kiln-manage --features control-client --test control_live --no-run
K=$CARGO_TARGET_DIR/debug/kilnctl
export CPL_KILNCTL=$K

echo "== cp-live lab: the kilnctl instance $name of $KILN_LAB_DIR ($(date -u +%T))"
pfx=$(dirname "$KILN_LAB_DIR")/$KILN_LAB_NAME.pfx
cat >"$XDG_CONFIG_HOME/kiln/instances/$name.toml" <<EOF
dir = "$KILN_LAB_DIR"
prefix = "$pfx"
wine = "system"
query_port = $q
backup_dir = "$T/backups"
require_ntsync = false
stop_timeout = 90

[kiln]
policy = "any"
EOF
"$KILN_LAB_CTL" stop
"$K" status "$name" || true

echo "== cp-live lab: kilnctl control enable $name --bind 127.0.0.1 ($(date -u +%T))"
cp "$here/systemctl" "$T/bin/systemctl"
chmod 755 "$T/bin/systemctl"
export PATH="$T/bin:$PATH"
"$K" control enable "$name" --bind 127.0.0.1 >"$T/enable.out"
pin=$(sed -n 's/^  certificate pin: //p' "$T/enable.out")
(umask 077 && sed -n 's/^  password: //p' "$T/enable.out" >"$T/password")
sed 's/^  password: .*/  password: <printed once; kept for the test>/' "$T/enable.out"
[ -n "$pin" ] && [ -s "$T/password" ] || { echo "kilnctl control enable printed no pin or password" >&2; exit 1; }
grep -n 'control_port' "$XDG_CONFIG_HOME/kiln/instances/$name.toml"
for _ in $(seq 1 60); do (exec 3<>"/dev/tcp/127.0.0.1/$q") 2>/dev/null && break; sleep 0.5; done

cat >"$T/live.json" <<EOF
{"mode": "lab", "host": "127.0.0.1", "port": $q, "pin": "$pin", "passwordFile": "$T/password", "labDir": "$KILN_LAB_DIR",
 "prefix": "$pfx", "queryPort": $q, "unitLog": "$CPL_UNITS/units.log"}
EOF

echo "== cp-live lab: lab_end_to_end ($(date -u +%T))"
KILN_CONTROL_LIVE=$T/live.json cargo test -p kiln-manage --features control-client --test control_live -- --nocapture --test-threads 1 lab_end_to_end 2>&1 | tee "$T/test.log" || rc=$?
# a test that skipped itself, or a name that matched none, passes with no case run: only every case passing is a pass
if [ "$rc" = 0 ] && ! grep -q '^CASES failed 0:' "$T/test.log"; then
  echo "lab.sh: lab_end_to_end ran no cases" >&2
  rc=1
fi
echo "== cp-live lab: units"
cat "$CPL_UNITS/units.log" || true
echo "== cp-live lab: done rc=$rc ($(date -u +%T))"
exit $rc
