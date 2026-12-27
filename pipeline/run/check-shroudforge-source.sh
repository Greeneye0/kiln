#!/usr/bin/env bash
# ShroudForge ships with the source it was built from: the commit that this repository pins (third_party/shroudforge) is named by the
# runtime's version.json, by the archive in source/ and by the notices, and anybody can fetch it from the public fork.
set -euo pipefail
source pipeline/run/runtime-version.sh
rel=$PIPE_IN/release fork=https://github.com/frostdev-ops/shroudforge branch=kiln bad=0
pin=$(<third_party/shroudforge.commit) # the engine's file with the commit this repository pins
[[ $pin =~ ^[0-9a-f]{40}$ ]] || { echo "third_party/shroudforge is pinned to no commit: '$pin'"; exit 1; }
wrong() { echo "$*"; bad=1; }

says=$(unzip -p "$rel/runtime/kiln-runtime-$version.zip" kiln/plugins/shroudforge/version.json) || says="(no such file)"
[[ $says == *"\"kiln.${pin:0:7}\""* ]] || wrong "the runtime's kiln/plugins/shroudforge/version.json does not say \"kiln.${pin:0:7}\", the pin: $says"

archive=source/shroudforge-kiln-${pin:0:12}-src.tar.gz
have=$(cd "$rel" && find source -name 'shroudforge-kiln-*' | sort | tr '\n' ' ')
[[ $have == "$archive " ]] || wrong "source/ must hold $archive and no other ShroudForge archive; it holds: ${have:-none}"
[[ ! -e $rel/$archive ]] || tar -tzf "$rel/$archive" >/dev/null || wrong "$archive cannot be unpacked"

for words in "ShroudForge embedded UI dependencies" 'ShroudForge runtime (component "shroudforge"' "at commit $pin" "$archive"; do
  grep -qF -- "$words" "$rel/THIRD-PARTY-NOTICES.txt" || wrong "THIRD-PARTY-NOTICES.txt lacks: $words"
done

git init -q --bare "$TMPDIR/fork"
export GIT_TERMINAL_PROMPT=0
# the branch's commits without their files
if timeout 60 git -C "$TMPDIR/fork" fetch -q --filter=tree:0 "$fork" "refs/heads/$branch:refs/heads/$branch"; then
  if git -C "$TMPDIR/fork" rev-list "$branch" | grep -cx "$pin" >/dev/null; then echo "the branch $branch of $fork holds $pin"
  else wrong "the branch $branch of $fork does not hold $pin: push it there before the release"; fi
elif ((!bad)); then
  echo '{"verdict": "INFRA", "message": "cannot read the public fork of ShroudForge"}' >"$PIPE_REPORT"
  exit 1
fi
((bad)) || echo "version.json, $archive and the notices name it"
exit "$bad"
