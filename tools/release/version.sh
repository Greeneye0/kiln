#!/usr/bin/env bash
# The launcher's release version, from VERSION (docs/kiln/launcher/releasing.md, "Versions"):
#   tools/release/version.sh dev [N]     X.Y.Z-dev.N   N: the given number, else the commit count of HEAD
#   tools/release/version.sh stable      X.Y.Z         (VERSION without its pre-release part)
#   tools/release/version.sh check V     exits 1 unless V is a release version for this VERSION (X.Y.Z or X.Y.Z-dev.N)
#   tools/release/version.sh build       the version a build of this tree stamps (see below)
# VERSION holds the version being worked on (e.g. 0.2.0-dev). Dev releases number their builds; semver orders the
# number as a number (0.2.0-dev.9 < 0.2.0-dev.10 < 0.2.0). Build metadata (+...) is never used: the updater would
# ignore it.
#
# build: what a build of this tree calls itself (native/CMakeLists.txt -> kiln_version.h and the KilnCore/1 marker, the
# kiln-sfi stamp, tools/package/stage.sh's kiln-runtime.json; managed/KilnVersion.props and the Rust programs' stamp
# (crates/kiln-stamp) do the same by this rule, tools/release/test_version.py keeps the three equal). A release export's
# VERSION is the release's own (release.sh writes it before anything is built: 0.2.0-dev.32.37, 0.2.0): printed as it is. A tree's
# committed VERSION is the working version (0.2.0-dev), which sorts below every release, so a mod's
# "kiln": ">=0.2.0-dev.32.36" read as too new for a local build of 32.37's code. There the build is the tree's current
# release (agent/skills/kiln-modding/references/versions.md, "**Current:** Kiln 0.2.0-dev.32.37, ...") with ".local":
# 0.2.0-dev.32.37.local. Semver puts it above 0.2.0-dev.32.37 (one identifier more) and below 0.2.0-dev.32.38, so it
# satisfies ">=0.2.0-dev.32.36" and ">=0.2.0-dev.32.37", not a later release's. The commit and day come after it, as
# for every build ("+<yyyymmdd>.<git>", native/cmake/kiln_build_stamp.sh). A line that names the stable release itself
# (Kiln 1.0.0, VERSION still 1.0.0-dev) makes a local build the next patch's working version, 1.0.1-dev: above 1.0.0, so
# ">=1.0.0" takes it, and what the tree says anyway once VERSION is raised. A line that is missing, or names another X.Y.Z
# than VERSION (after a stable release and the raise), leaves VERSION as it is; a missing or unreadable one also prints a
# warning on stderr (stdout is always the version alone, never a broken one).
set -euo pipefail
repo=$(cd "$(dirname "$0")/../.." && pwd)
base=$(sed 's/[-+].*//' "$repo/VERSION" | tr -d '[:space:]')
[[ $base =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "VERSION: cannot read X.Y.Z from '$(cat "$repo/VERSION")'" >&2; exit 2; }
case ${1:-} in
  dev)
    n=${2:-$(git -C "$repo" rev-list --count HEAD 2>/dev/null || true)}
    [[ $n =~ ^[1-9][0-9]*$ ]] || { echo "dev number: a positive integer, got '${n}'" >&2; exit 2; }
    echo "$base-dev.$n" ;;
  stable) echo "$base" ;;
  check)
    v=${2:?usage: $0 check VERSION}
    [[ $v == "$base" || $v =~ ^${base//./\\.}-dev\.[1-9][0-9]*(\.[1-9][0-9]*)?$ ]] || {
      echo "version '$v' is not $base, $base-dev.<n> or a quick fix $base-dev.<n>.<m> (VERSION is $(cat "$repo/VERSION"))" >&2; exit 1; } ;;
  build)
    v=$(head -1 "$repo/VERSION" | tr -d '[:space:]')
    working() {  # a pre-release whose last identifier is not a number (0.2.0-dev), and no build metadata
      [[ $1 =~ ^[0-9]+\.[0-9]+\.[0-9]+-([0-9A-Za-z-]+\.)*[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*$ ]]
    }
    if working "$v"; then
      cur=$(sed -n 's/^\*\*Current:\*\* Kiln \([0-9A-Za-z.+-]*\).*$/\1/p' "$repo/agent/skills/kiln-modding/references/versions.md" 2>/dev/null | head -1 || true)
      if [[ $cur =~ ^[0-9]+\.[0-9]+\.[0-9]+-([0-9A-Za-z-]+\.)*[0-9]+$ && ${cur%%-*} == "$base" ]]; then
        v=$cur.local
      elif [[ $cur == "$base" ]]; then  # the stable release is out (or this very commit is it): on the way to the next patch
        v=${base%.*}.$((10#${base##*.} + 1))-dev
      elif [[ ! ( $cur =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ && ${cur%%-*} != "$base" ) ]]; then
        # (another X.Y.Z than VERSION's is the state after a stable release until the line is updated: no warning)
        echo "version.sh: WARNING: agent/skills/kiln-modding/references/versions.md has no usable \"**Current:** Kiln <release>\" line (found '${cur:-nothing}'): this build says $v, which sorts below every numbered $base pre-release (docs/kiln/launcher/releasing.md)" >&2
      fi
    fi
    echo "$v" ;;
  *) echo "usage: $0 dev [N] | stable | check VERSION | build" >&2; exit 2 ;;
esac
