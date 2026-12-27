#!/usr/bin/env bash
# The download folder on the web server under a name nobody links to, every file checked there. publish-folder renames it after "go".
# Out of it stay nexus/ (only Nexus gets it), updates/ (the manifests go last) and a beta's sdk/ unless offered; its SHA256SUMS lists what is there.
# A "go" that ended before the release was public may have given an earlier receipt's folder its name already: it is hidden again.
. pipeline/run/publish-lib.sh
need host.name host.root
to=$(hidden) final=$P_host_root/downloads/$V
out='nexus|updates' sdk=()
[[ -z $BETA || -n $SDK_SITE ]] || { out+='|sdk'; sdk=(--exclude /sdk/); }
{
  grep -Ev '^[0-9a-f]+  ('"$out"')/' "$PIPE_IN/release/SHA256SUMS"
  printf '%s  receipt.json\n' "$(sha <"$PIPE_IN/receipt/receipt.json")"
} >"$TMPDIR/SHA256SUMS"
want=$(sha <"$TMPDIR/SHA256SUMS")
look() {
  local have cmd
  if [[ -n $SDK_SITE ]]; then
    printf -v cmd 'd=%q; if [ -e "$d" ] || [ -L "$d" ]; then cd "$d" && find -L . -type f -exec sha256sum {} + || exit 1; fi; echo END-OF-LIST' "$final/sdk"
    remote "$cmd" >"$TMPDIR/sdk.list" || no_answer "cannot read the SDK at downloads/$V"
    python3 -I tools/release/lib/beta_sdk.py same "$PIPE_IN/release/sdk" --name "$V" --listing "$TMPDIR/sdk.list" ||
      refuse "cannot offer another SDK as $V"
  fi
  have=$(remote "sha256sum $(q "$final/SHA256SUMS") 2>/dev/null | cut -d' ' -f1")
  [[ -z $have || $have == "$want" || -z $EVER ]] || refuse "the web server has another build of $V out already: a version never gets other files. Build the next version"
  [[ $have != "$want" ]] || { echo "it is out: downloads/$V"; return; }
  have=$(remote "if test -d $(q "$to"); then cat $(q "$to.ok") 2>/dev/null; fi; true")
  [[ $have == "$want" ]] || not_yet "not all of it is there and checked"
  echo "it is there, hidden, every file checked"
}
act() {
  local old
  # hidden folders of this version's earlier receipts: nothing will ever publish them. First of all, since a look at the end sees only this one
  for old in "$SHARED"/*/; do
    old=$(basename "$old")
    [[ $old =~ ^[0-9a-f]{12}$ && $old != "$ID" ]] || continue
    remote "rm -rf -- $(q "$(hidden "$old")") $(q "$(hidden "$old").ok")"
  done
  [[ -n $EVER ]] || remote "if test -d $(q "$final"); then rm -rf -- $(q "$to") && mv -T $(q "$final") $(q "$to"); fi"
  remote "mkdir -p $(q "$to") && rm -f $(q "$to.ok")"
  upload --delete --exclude /updates/ --exclude /nexus/ ${sdk[@]+"${sdk[@]}"} --exclude /SHA256SUMS --exclude /receipt.json "$PIPE_IN/release/" "$P_host_name:$to/"
  upload "$PIPE_IN/receipt/receipt.json" "$TMPDIR/SHA256SUMS" "$P_host_name:$to/"
  remote "cd $(q "$to") && sha256sum --quiet -c SHA256SUMS && test \$(find . -type f | wc -l) = \$((\$(wc -l <SHA256SUMS) + 1)) && printf %s $want >$(q "$to.ok")" ||
    refuse "what arrived on the web server is not the release (the log names the files): start the same command again"
}
prepare "$@"
