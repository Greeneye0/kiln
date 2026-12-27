#!/usr/bin/env bash
# The hidden download folder gets its name, in one rename, and one file is read back as a player would.
. pipeline/run/publish-lib.sh
need host.name host.root host.web
from=$(hidden) to=$P_host_root/downloads/$V
look() {
  web "downloads/$V/receipt.json" >"$TMPDIR/back" || not_yet "downloads/$V is not there"
  [[ $(sha <"$TMPDIR/back") == "$RECEIPT" ]] || refuse "downloads/$V is another build: a version never gets other files. Build the next version"
  remote "test ! -e $(q "$from.ok")" || not_yet "the mark of the hidden folder is still there"   # killed right after the rename
  echo "downloads/$V is there, its receipt read back"
}
act() {
  remote "test -e $(q "$to") || mv -T $(q "$from") $(q "$to"); rm -f $(q "$from.ok")"
}
effect "$@"
