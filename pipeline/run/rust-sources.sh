#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The sources of Kiln's Rust libraries and the files they embed, in one file: the one list for both systems is this step's src.
# rust.sh compiles them, and rust-stamped.sh gets the same file, not the repository's: cargo there compares libraries only with
# the very sources they were made of.
set -euo pipefail
cd "$PIPE_SRC"
# The files here are links into the store. Another step that gets the same file at this moment changes the link's count and time, not
# what is in it: tar calls that "file changed as we read it" and ends with 1, a real fault with 2.
find . -type f ! -path ./pipeline/run/rust-sources.sh -print0 | LC_ALL=C sort -z >"${TMPDIR:-/tmp}/names"
tar --null --no-recursion -T "${TMPDIR:-/tmp}/names" --format=gnu --warning=no-file-changed \
  --owner=0 --group=0 --numeric-owner --mtime=@0 --mode=u+w,go-w --hard-dereference -cf "$PIPE_OUT/sources.tar" || [[ $? == 1 ]]
