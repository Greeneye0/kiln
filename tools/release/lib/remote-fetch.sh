# SPDX-License-Identifier: MIT
# Sourced by tools/release/remote-build.sh (tests: tools/release/test_remote_release.py): waiting for the build and its
# signing relay, and fetching the folder. Needs $lib (tools/release/lib), $host and $rsh (rsync's -e).

# watch_build JOB RELAY: waits for both, which this shell started, and sets rc and rrc. JOB leads a process group. A relay that
# broke ends the build, which would wait an hour for each signature; one that ends well has seen the job end.
watch_build() {
  local first=0 ended=""
  rc=0 rrc=0
  wait -n -p ended "$1" "$2" || first=$?
  if [[ $ended == "$2" ]]; then
    rrc=$first
    ((rrc == 0)) || kill -TERM -- "-$1" 2>/dev/null || true
    wait "$1" || rc=$?
  else
    rc=$first
    wait "$2" || rrc=$?
  fi
}

pull() { rsync -a -e "$rsh" "$@"; }

# fetch_folder VM_OUT VM_WORK COMMIT TO DIR: the release folder of COMMIT into TO, the build's stamps into DIR/stamps. Fails when the
# build has no finished folder of COMMIT there, or when TO is not, byte for byte, the folder the build stamped.
fetch_folder() {
  local vm_out=$1 vm_work=$2 commit=$3 to=$4 dir=$5 want
  mkdir -p -- "$dir" && rm -rf -- "$dir/stamps"   # an earlier run's would tell of an earlier folder
  pull "$host:$vm_work/stamps/" "$dir/stamps/" || { echo "remote-build: no stamps from the machine" >&2; return 1; }
  [[ $(python3 -I "$lib/resume.py" get --work "$dir" --stage folder commit) == "$commit" ]] \
    || { echo "remote-build: the machine has no finished release folder of $commit" >&2; return 1; }
  want=$(python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1]))["outputs"][sys.argv[2]])' "$dir/stamps/folder.json" "$vm_out") || return 1
  mkdir -p -- "$to" && pull --delete "$host:$vm_out/" "$to/" || { echo "remote-build: the folder did not come over whole" >&2; return 1; }
  [[ $(nice -n 19 python3 -I "$lib/resume.py" digest "$to") == "$want" ]] \
    || { echo "remote-build: $to is not the folder the build stamped" >&2; return 1; }
}
