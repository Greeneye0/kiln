#!/usr/bin/env bash
# What the release stands on outside, written down for the receipt: Kiln's main, the private site's main and what is live of it, the
# public site's main, the build each channel names. "go" compares it again before it changes anything.
. pipeline/run/release-version.sh
version=$name
. pipeline/run/publish-lib.sh
if [[ -n $SDK_SITE ]]; then
  need words.beta_sdk kiln.repo
  python3 -I tools/release/lib/beta_sdk.py versions "$PIPE_IN/release" --name "$V" || refuse "the SDK is not $V's"
  python3 -I tools/release/lib/beta_sdk.py words "$PIPE_IN/release" --repo "$P_kiln_repo" --words "$P_words_beta_sdk" ||
    refuse "the check for private words in the test build's SDK failed"
fi
ground "$PIPE_OUT/ground.json"
cat "$PIPE_OUT/ground.json"
g() { rel get "$PIPE_OUT/ground.json" "$1"; }

# the site: somebody else's work that is not live yet would go live with this release
if [[ -z $BETA ]]; then
  bring "$P_site_repo" "$P_site_remote" "$P_site_main" "$(g site)"
  holds "$P_site_repo" "$(g live)" "$(g site)" || refuse "what is live on the site is not in the private site's main: somebody deployed something else"
  need site.may_differ
  patterns=$(IFS='|'; echo "${P_site_may_differ[*]}")
  other=$(git -C "$P_site_repo" diff --name-only "$(g live)" "$(g site)" | grep -vE "${patterns:-^$}" || true)
  [[ -z $other ]] || refuse "the private site's main has changes that are not live yet, beyond site.may_differ: $(head -3 <<<"$other" | paste -sd' '). Deploy them first"
fi

# no channel goes back to an older build
for ch in "${CHANNELS[@]}"; do
  for host in web github; do   # a host that has no such channel yet cannot name a newer build
    if [[ $ch == beta && -z $BETA && ! -s $TMPDIR/ground/$host-$ch.json ]]; then
      refuse "cannot compare both beta pointers: no beta manifest on $host"
    fi
    [[ -s $TMPDIR/ground/$host-$ch.json ]] || printf '{"version": "%s"}' "$SIGNED_AS" >"$TMPDIR/ground/$host-$ch.json"
  done
  said=$(python3 -I tools/release/lib/beta_guard.py "$SIGNED_AS" "$TMPDIR/ground/web-$ch.json" "$TMPDIR/ground/github-$ch.json") ||
    refuse "the channel $ch names a newer build already ($(g "channels.web-$ch"), $(g "channels.github-$ch")): take $ch out of channels in the release's file"
done
echo "$said"
