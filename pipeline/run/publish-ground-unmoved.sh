#!/usr/bin/env bash
# The first step after "go": nothing the release stands on moved since it was prepared. This release's own commits do not count as moved.
# Once it is public it goes on in any case, since nobody could prepare it again: then this only says what moved.
. pipeline/run/publish-lib.sh
ground "$TMPDIR/now.json"
now() { rel get "$TMPDIR/now.json" "$1"; }
own=()
main=$(now main) public=$(now public) site_main=$(now site)
[[ $main == "$MAIN0" ]] || bring "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_main" "$main"
[[ $public == "$PUB0" ]] || bring "$P_public_repo" "$P_public_remote" "$P_public_main" "$public"
[[ $site_main == "$SITE0" ]] || bring "$P_site_repo" "$P_site_remote" "$P_site_main" "$site_main"
if holds "$P_kiln_repo" "$(closing commit)" "$main"; then own+=(main); fi
if [[ $(site public) != "$PUB0" ]] && holds "$P_public_repo" "$(site public)" "$public"; then own+=(public); fi
if [[ $(site private) != "$SITE0" ]] && holds "$P_site_repo" "$(site private)" "$site_main"; then own+=(site); fi
if [[ $(now live) == "$(site private)" ]]; then own+=(live); fi
[[ -z $BETA ]] || own=(main site live public)   # a beta leaves them as they are, whatever they are
rel moved "$TMPDIR/now.json" ${own[@]+"${own[@]}"}
