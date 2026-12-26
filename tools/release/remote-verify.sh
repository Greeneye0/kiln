#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Looks once more at a release that remote-build.sh built, before it is published. Reads only (its lists go to <work>/verify);
# exit 0 when all is well.
#   tools/release/remote-verify.sh VERSION [--beta N] --commit REV --out DIR --work DIR [--last DIR]
# --last: the release before it (default: the folder of KILN_API_BASELINE). KILN_NOTES_BANNED: words (a grep -E pattern) that
# must not be in the release notes.
set -uo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
lib=$here/lib
unset KILN_SIGN_RELAY KILN_AUTHENTICODE_CA
version="" commit="" out="" work="" last="" beta=""
while (($#)); do
  case $1 in
    --commit) commit=${2:-}; shift 2 || exit 2 ;;
    --beta) beta=${2:-}; [[ $beta =~ ^[1-9][0-9]{0,8}$ ]] || { echo "remote-verify: --beta takes the test build's number" >&2; exit 2; }; shift 2 ;;
    --out) out=$(realpath -m "${2:-}"); shift 2 || exit 2 ;;
    --work) work=$(realpath -m "${2:-}"); shift 2 || exit 2 ;;
    --last) last=$(realpath -m "${2:-}"); shift 2 || exit 2 ;;
    -h|--help) sed -n '3,/^set -uo/p' "$0" | sed '$d; s/^# \{0,1\}//'; exit 0 ;;
    *) [[ -z $version && $1 != -* ]] || { echo "remote-verify: not understood: $1" >&2; exit 2; }; version=$1; shift ;;
  esac
done
[[ -n $last || -z ${KILN_API_BASELINE:-} ]] || last=$(dirname "$(dirname "$(realpath -m "$KILN_API_BASELINE")")")
[[ -n $version && -n $commit && -d $out && -d $work/remote && -d $last ]] \
  || { echo "remote-verify: VERSION, --commit, --out, --work and --last (or KILN_API_BASELINE) are needed, and have to be there" >&2; exit 2; }
rel=$version${beta:+-beta.$beta}   # the name of the folder and the launchers' files; the runtime's files have VERSION
full=$(git -C "$repo" rev-parse --verify "$commit^{commit}") || exit 2
renice -n 19 -p $$ >/dev/null; ionice -c 3 -p $$
r=$work/remote v=$work/verify bad=0
mkdir -p "$v"
is() { local t=$1; shift; if "$@"; then echo "ok   $t"; else echo "BAD  $t"; bad=1; fi; }
not() { ! "$@"; }
one() { local f=("$@"); ((${#f[@]} == 1)) && [[ -f ${f[0]} ]]; }
stamp() { [[ $(python3 -I "$lib/resume.py" get --work "$r" --stage "$1" commit) == "$full" ]]; }
result=$(cat "$r/result" 2>/dev/null)
is "the build ended well: ${result:-no result}" test "${result% * *}" = "rc=0 $rel $full"
is "the folder and its checks are stamped for $commit" eval 'stamp folder && stamp checks'
passed=$(grep -cE '^PASS  ' "$r/release.log"); failed=$(grep -cE '^FAIL  ' "$r/release.log")
is "release.log: $passed PASS, $failed FAIL" test "${passed:-0}" -gt 0 -a "${failed:-1}" = 0
is "SHA256SUMS lists every file, and all match" eval 'python3 -I "$lib/release.py" sums "$out" --check >"$v/sums.txt" 2>&1'
is "no TEST-SIGNED beside the folder" not test -e "$out.TEST-SIGNED"
is "the relay refused nothing" eval 'test -s "$r/relay.log" && ! grep -q "sign-relay: REFUSED" "$r/relay.log"'
is "every signed file is one the relay signed" eval 'python3 -I "$lib/sign_relay.py" audit "$out" "$r/signed.jsonl" >"$v/audit.txt" 2>&1'
tail -1 "$v/audit.txt" | sed 's/^/     /'
setups=("$out/windows/kiln-launcher_${rel}_x64-setup.exe")
[[ -n $beta ]] || setups+=("$out"/nexus/windows/*-setup.exe)   # (a test build has no Nexus build)
is "the Authenticode signatures verify here" eval '"$here/authenticode.sh" verify "$out/runtime/kilnctl.exe" "$out/sdk/kiln.exe" "${setups[@]}" >"$v/authenticode.txt" 2>&1'
is "one runtime zip in each release" eval 'one "$last"/runtime/kiln-runtime-*.zip && one "$out/runtime/kiln-runtime-$version.zip"'
is "the runtime's Rust files are built with the last release's Rust" eval 'python3 -I "$lib/rust_versions.py" "$last"/runtime/kiln-runtime-*.zip "$out/runtime/kiln-runtime-$version.zip" >"$v/rust.txt" 2>&1'
sed 's/^/     /' "$v/rust.txt"
is "the runtime's download is there" test -s "$out/runtime/kiln-runtime-$version.tar.zst"
if [[ -n $beta ]]; then
  is "a test build: no Nexus build, only the beta channel's manifests" eval '[[ ! -e $out/nexus && $(ls "$out/updates/frostdev.io") == beta ]]'
  is "RELEASE-NOTES.md is not empty (a test build's notes are in no commit)" test -s "$out/RELEASE-NOTES.md"
else
  is "RELEASE-NOTES.md is the notes at $commit" eval 'cmp -s "$out/RELEASE-NOTES.md" <(git -C "$repo" show "$full:docs/kiln/release-notes/$version.md")'
fi
# (publish.sh warns too)
! grep -q '^Built without --to-publish' "$out/README.txt" || echo "NOTE built without --to-publish: not the folder for players (its launchers send no usage counts)"
[[ -z ${KILN_NOTES_BANNED:-} ]] || is "no banned word in the notes" not grep -qiE -- "$KILN_NOTES_BANNED" "$out/RELEASE-NOTES.md"
# what came and went since the last release, its version in the names aside
old=$(basename "$(ls -d "$last"/runtime/kiln-runtime-*.zip | head -1)" .zip); old=${old#kiln-runtime-}
names() { (cd "$1" && find . -type f | sed "s/${2//./\\.}\(-beta\.[0-9]*\)\{0,1\}/VERSION/g" | LC_ALL=C sort); }
diff <(names "$last" "$old") <(names "$out" "$version") >"$v/files.txt"
echo "     against $old: $(grep -c '^<' "$v/files.txt") files gone, $(grep -c '^>' "$v/files.txt") new ($v/files.txt)"
is "no file name has the version $old" eval '[[ $old == "$version" || -z $(find "$out" -name "*$old*" -not -name "*$version*" -print -quit) ]]'
if ((bad)); then echo "verify: NOT good"; else echo "verify: all well"; fi
exit "$bad"
