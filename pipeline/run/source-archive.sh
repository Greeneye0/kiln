#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The sources of a release, packed as everybody can check them: the commit's own files, its time on all of them, no names of a machine.
#   source-archive.sh kiln          source/kiln-VERSION-src.tar.gz: this repository, VERSION as it is committed
#   source-archive.sh shroudforge   source/shroudforge-kiln-COMMIT-src.tar.gz: ShroudForge's fork with its submodules (GPL-3: the source that
#                                   belongs to the runtime's component), as tools/release/lib/sf-source.sh packs it
set -euo pipefail
work=$TMPDIR/work
mkdir -p "$work" "$PIPE_OUT/release/source"
pack() { # folder below $work, name in the archive, time, file
  tar --sort=name --owner=0 --group=0 --numeric-owner --mode='u=rwX,go=rX' --mtime="@$3" -C "$work" --transform "s|^$1|$2|" -cf - "$1" \
    | gzip -n >"$PIPE_OUT/release/source/$4"
}
case ${1:-} in
  kiln)
    : "${KILN_RELEASE_VERSION:?the version of the release}"
    cp -a "$PIPE_SRC/." "$work/src/"
    chmod -R u+w "$work/src"
    # `git archive` leaves an empty folder where a submodule is. Here a file beside it has its commit, and no other *.commit is of that kind
    while IFS= read -r -d '' pin; do
      [[ $(<"$pin") =~ ^[0-9a-f]{40}$ && ! -e ${pin%.commit} ]] || continue
      mkdir "${pin%.commit}"
      rm "$pin"
    done < <(find "$work/src" -type f -name '*.commit' -print0)
    pack src "kiln-$KILN_RELEASE_VERSION" "$PIPE_DATE" "kiln-$KILN_RELEASE_VERSION-src.tar.gz"
    ;;
  shroudforge)
    python3 "$PIPE_SRC/pipeline/run/unpack.py" source "$work/sf" "$PIPE_DEP/fetch-shroudforge/source.tar"
    read -r _ commit <"$work/sf/KILN-SOURCE-COMMIT"
    [[ $commit =~ ^[0-9a-f]{40}$ ]] || { echo "source-archive: the step fetch-shroudforge brought no commit in KILN-SOURCE-COMMIT" >&2; exit 1; }
    pack sf "shroudforge-kiln-${commit:0:12}" "$(<"$work/sf/KILN-SOURCE-EPOCH")" "shroudforge-kiln-${commit:0:12}-src.tar.gz"
    ;;
  *) echo "source-archive: kiln or shroudforge" >&2; exit 2 ;;
esac
