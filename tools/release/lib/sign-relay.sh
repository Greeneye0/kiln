# SPDX-License-Identifier: MIT
# Sourced by authenticode.sh and release.sh in a release that is built on a rented machine (KILN_SIGN_RELAY=DIR, set by
# lib/remote-vm.sh). No key is on that machine: this asks the PC, where lib/sign_relay.py decides what it signs.
#   relay_sign authenticode FILE...   each PE file is signed on the PC and changed here
#   relay_sign updater FILE           the PC signs the release's own AppImage or setup with the updater key: FILE.sig
# A request is DIR/req/ID/ (kind, paths, files/N; updater: sha256 of the file) and then DIR/req/ID.ready. The PC changes files/N in place (updater:
# writes sig) and then makes DIR/resp/ID.done, or DIR/resp/ID.failed with the reason.
relay_sign() {
  local kind=$1 dir=${KILN_SIGN_RELAY:?} id req i=0 f end
  shift
  (($#)) || return 0
  id=$(date +%s%N)-$BASHPID
  req=$dir/req/$id
  mkdir -p "$req/files" || return 1
  for f in "$@"; do
    f=$(realpath -e -- "$f") || return 1
    [[ $f != *$'\n'* ]] || return 1
    printf '%s\n' "$f" >>"$req/paths"
    if [[ $kind == updater ]]; then sha256sum <"$f" | cut -d' ' -f1 >"$req/sha256" || return 1
    else cp -- "$f" "$req/files/$i" || return 1; fi
    i=$((i + 1))
  done
  printf '%s\n' "$kind" >"$req/kind"
  : >"$req.ready"
  end=$((SECONDS + ${KILN_SIGN_RELAY_TIMEOUT:-3600}))
  until [[ -e $dir/resp/$id.done || -e $dir/resp/$id.failed ]]; do
    ((SECONDS < end)) || { rm -f -- "$req.ready"; echo "sign-relay: no answer from the PC ($kind $*)" >&2; return 1; }
    sleep 0.3
  done
  if [[ -e $dir/resp/$id.failed ]]; then
    echo "sign-relay: the PC did not sign: $(head -c 2000 "$dir/resp/$id.failed")" >&2
    return 1
  fi
  i=0
  for f in "$@"; do
    if [[ $kind == updater ]]; then cp -- "$req/sig" "$f.sig" || return 1
    else cat -- "$req/files/$i" >"$f" || return 1; echo "authenticode: signed $(basename -- "$f")"; fi
    i=$((i + 1))
  done
  rm -rf -- "$req"
}
