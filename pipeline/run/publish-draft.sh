#!/usr/bin/env bash
# One draft on GitHub with every file, each digest compared. The files are laid out once per receipt (github-draft.sh knows their names)
# and kept, since packing the samples again would give other bytes.
. pipeline/run/publish-lib.sh
need kiln.repo kiln.github
files=$STATE/github title="Kiln $V"
[[ $V != *-beta.* ]] || title="Kiln ${V%-beta.*} beta ${V##*-beta.} (test build)"
draft() { gh_ draft "$P_kiln_github" "v$V" "$BUILD" "$title" "$PIPE_IN/receipt/notes.md" "$files" "$@"; }
look() {
  [[ -d $files ]] || not_yet "the files are not laid out yet"
  draft --look
}
act() {
  if [[ ! -d $files ]]; then
    rm -rf -- "$files.new"
    GIT_DIR=$(git -C "$P_kiln_repo" rev-parse --absolute-git-dir) \
      tools/release/github-draft.sh "$PIPE_IN/release" --target "$BUILD" --stage-only "$files.new" --add "$PIPE_IN/receipt/receipt.json=kiln-receipt-$V.json"
    mv -T "$files.new" "$files"
  fi
  draft
}
prepare "$@"
