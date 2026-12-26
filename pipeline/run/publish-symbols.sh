#!/usr/bin/env bash
# The debug symbols are kept: without them a player's crash of this version can never be read.
. pipeline/run/publish-lib.sh
need symbols.to
from=$PIPE_IN/symbols to=$P_symbols_to/$V-$ID
look() {
  [[ -d $to ]] || not_yet "they are not kept yet"
  (cd "$to" && sha256sum --quiet -c .sha256) || not_yet "what is kept is damaged"
  [[ $(find "$to" -type f ! -name .sha256 | wc -l) == "$(find "$from" -type f | wc -l)" ]] || not_yet "not all are kept"
  echo "$(wc -l <"$to/.sha256") files are kept"
}
act() {
  [[ -n $(find "$from" -type f -print -quit) ]] || refuse "the symbols folder is empty"
  rm -rf -- "$to.new"; mkdir -p "$to.new"
  cp -a "$from/." "$to.new/"
  chmod -R u+w "$to.new"
  (cd "$to.new" && find . -type f ! -name .sha256 -print0 | LC_ALL=C sort -z | xargs -0 sha256sum >.sha256)
  rm -rf -- "$to"; mv -T "$to.new" "$to"
}
effect "$@"
