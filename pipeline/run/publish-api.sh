#!/usr/bin/env bash
# The address of the newest API reference: a link that moves only forward, so a repair of an older line leaves it.
. pipeline/run/publish-lib.sh
need host.name host.root
link=$P_host_root/api
now() { remote "readlink $(q "$link"); true"; }
newer() { python3 -I tools/docs-site/latest.py newer "$V" "$1"; }
look() {
  local at rc=0
  at=$(now)
  [[ $at != "downloads/$V/sdk/api" ]] || { echo "it is $V"; return; }
  newer "$at" || rc=$?
  ((rc == 1)) || not_yet "it names ${at:-nothing}"
}
act() { remote "ln -sfn $(q "downloads/$V/sdk/api") $(q "$link.new") && mv -T $(q "$link.new") $(q "$link")"; }
effect "$@"
