#!/usr/bin/env bash
# The hosted MCP server: its data (a link that moves only forward) and its program.
. pipeline/run/publish-lib.sh
need host.name host.root mcp.deploy mcp.health
z=kiln-mcp-data-$V.zip dir=$P_host_root/mcp
newer() { # is this release newer than the one the link names?
  local at rc=0
  at=$(remote "readlink $(q "$dir/current.zip"); true"); at=${at##*/}; at=${at#kiln-mcp-data-}; at=${at%.zip}
  [[ $at != "$V" ]] || return 1
  python3 -I tools/docs-site/latest.py newer "$V" "$at" >/dev/null || rc=$?
  ((rc != 1))
}
look() {
  if newer; then not_yet "its data is an older release's"; fi
  python3 -I tools/release/lib/mcp_health.py --url="$P_mcp_health" --release-version="$V" --release-dir="$PIPE_IN/release" --host=the-web-server || not_yet "its program is not this release's"
}
act() {
  if newer; then
    remote "mkdir -p $(q "$dir") && cp -f $(q "$P_host_root/downloads/$V/sdk/$z") $(q "$dir/.$z.new") && mv -f $(q "$dir/.$z.new") $(q "$dir/$z") &&
      ln -sfn $(q "$z") $(q "$dir/.current.new") && mv -T $(q "$dir/.current.new") $(q "$dir/current.zip")"
  fi
  # a folder of its own: the deploy command makes its working folder beside it, and nothing can be written beside an input
  local d=$TMPDIR/mcp/release f
  for f in README.txt sdk/kiln "sdk/$z" updates/github/latest.json; do
    mkdir -p "$(dirname "$d/$f")"
    cp "$PIPE_IN/release/$f" "$d/$f"
  done
  RELEASE=$d bash -euo pipefail -c "$P_mcp_deploy" || refuse "updating the hosted MCP program failed (see the log)"
}
effect "$@"
