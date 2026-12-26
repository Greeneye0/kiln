# SPDX-License-Identifier: MIT
# Sourced by authenticode.sh. Other people's files that a release signs (Python's programs and DLLs, NSIS's plugins) stay the
# same bytes until their version changes: each is signed once, kept, and found again by its SHA-256.
#   once_take CMD FILE...   gives the files that were signed before their kept bytes; $files: the ones still to be signed
#   once_keep               keeps the ones of them that are signed now
# CMD sign-once: every FILE is such a file. CMD sign: only one in Python's or the plugins' folder, where Tauri signs them one
# by one; Kiln's own files are signed every time.
# $once_dir holds one file per signed file, named <SHA-256 before>.<SHA-256 after>: a damaged one is noticed and signed again.
# Where the key is, the folder lasts from release to release (only its owner can write there), and every use looks at the
# signature too: it verifies, it has a timestamp (the certificates are days old when they expire: only that keeps it good) and
# its signer is the one of the account's last good signature ($once_dir/signer). Else the file is signed again. A rented machine has
# a folder of the run, with what the PC sent it.
# Empty, or KILN_SIGN_ONCE=0: nothing is looked up or kept. The folder can be deleted at any time.
once_dir="" once_new=() once_sums=()
once_sum() { sha256sum <"$1" | cut -d' ' -f1; }
# the signer of a file whose signature verifies and has a timestamp
once_signer() {
  local out
  out=$(osslsigncode verify -in "$1" 2>&1) || return 1
  [[ $out == *"The signature is timestamped: "* ]] || return 1
  awk '/^Signer.s certificate:/ { s = 1 } s && /Subject *:/ { sub(/^[^:]*: */, ""); if ($0 != "") { print; ok = 1 }; exit } END { exit !ok }' <<<"$out"
}
once_good() {
  local s
  [[ -z ${KILN_SIGN_RELAY:-} ]] || return 0
  s=$(once_signer "$1") && [[ -s $once_dir/signer && $s == "$(<"$once_dir/signer")" ]]
}
# the numbers (from 0) of the files that are good, one a line. Eight at a time, like authenticode.sh's verify: a release has 130 of
# them, and one after another that took minutes
once_all_good() {
  local i=0 f
  for f in "$@"; do
    while (( $(jobs -rp | wc -l) >= 8 )); do wait -n || :; done
    { once_good "$f" && echo "$i"; } &
    i=$((i + 1))
  done
  wait
}
once_take() {
  local cmd=$1 f sum kept i all=()
  local -A sums=() good=()
  shift
  files=()
  # which kept signatures are good is asked for all files together, before the first is taken
  if [[ -n $once_dir && ${KILN_SIGN_ONCE:-} != 0 ]]; then
    for f in "$@"; do
      case $cmd:$f in sign-once:*|*/python-win-x64/root/*|*/nsis/x64/Plugins/x86-unicode/*) ;; *) continue ;; esac
      sums[$f]=$(once_sum "$f") || return 1
      for kept in "$once_dir/${sums[$f]}".*; do [[ ! -f $kept ]] || all+=("$kept"); done
    done
    for i in $(once_all_good ${all[@]+"${all[@]}"}); do good[${all[i]}]=1; done
  fi
  for f in "$@"; do
    case $cmd:$f in
      sign-once:*|*/python-win-x64/root/*|*/nsis/x64/Plugins/x86-unicode/*) ;;
      *) files+=("$f"); continue ;;
    esac
    [[ -n $once_dir && ${KILN_SIGN_ONCE:-} != 0 ]] || { files+=("$f"); continue; }
    sum=${sums[$f]}
    for kept in "$once_dir/$sum".*; do
      [[ -f $kept ]] || continue
      if [[ $(once_sum "$kept") != "${kept##*.}" ]]; then
        echo "authenticode: $kept is damaged: removed, $(basename -- "$f") is signed again" >&2
        rm -f -- "$kept"
        continue
      fi
      if [[ -z ${good[$kept]:-} ]]; then
        echo "authenticode: the kept signature of $(basename -- "$f") does not verify, has no timestamp or is not of today's signer: removed, it is signed again" >&2
        rm -f -- "$kept"
        continue
      fi
      cat -- "$kept" >"$f" || return 1
      echo "authenticode: $(basename -- "$f") was signed before"
      continue 2
    done
    files+=("$f") once_new+=("$f") once_sums+=("$sum")
  done
}
once_keep() {
  local i f new after signer
  local -A good=()
  [[ -n $once_dir && ${KILN_SIGN_ONCE:-} != 0 ]] || return 0
  # where the key is: whose signature the account gives today, and only what once_take would use again is kept (on a rented
  # machine the PC has looked at it)
  if [[ -z ${KILN_SIGN_RELAY:-} ]]; then
    if signer=$(once_signer "${files[0]}") && ! { (umask 077 && mkdir -p -- "$once_dir") && new=$(mktemp "$once_dir/.new.XXXXXX") \
        && printf '%s\n' "$signer" >"$new" && mv -f -- "$new" "$once_dir/signer"; }; then
      echo "authenticode: nothing is kept for the next time: cannot write to $once_dir" >&2
      return 0
    fi
  fi
  for i in $(once_all_good ${once_new[@]+"${once_new[@]}"}); do good[$i]=1; done
  for i in "${!once_new[@]}"; do
    f=${once_new[i]}
    if [[ -z ${good[$i]:-} ]]; then
      echo "authenticode: $(basename -- "$f") is signed but not kept for the next time: osslsigncode does not verify it, or finds no timestamp or another signer" >&2
      continue
    fi
    after=$(once_sum "$f")
    [[ $after != "${once_sums[i]}" ]] || continue
    if ! { mkdir -p -- "$once_dir" && new=$(mktemp "$once_dir/.new.XXXXXX") && cp -- "$f" "$new" \
        && mv -f -- "$new" "$once_dir/${once_sums[i]}.$after"; }; then
      echo "authenticode: $(basename -- "$f") is signed but not kept for the next time: cannot write to $once_dir" >&2
    fi
  done
}
