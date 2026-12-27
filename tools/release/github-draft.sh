#!/usr/bin/env bash
# Creates a DRAFT GitHub release from a release folder (tools/release/release.sh) and uploads its files. A draft is
# visible only to the repository's maintainers; nothing is published (tools/release/publish.sh does that).
#   tools/release/github-draft.sh RELEASE_DIR [--repo OWNER/NAME] [--target COMMIT] [--dry-run]
#   tools/release/github-draft.sh RELEASE_DIR --stage-only DIR [--add FILE=NAME]... [--target COMMIT]
# --stage-only: only lays the upload set out in DIR (a new or an empty folder) and asks GitHub nothing (the pipeline's
# publish-draft makes the draft);
# --add puts one more file into the set, under that name.
# The tag is v<version>, created by GitHub on publish at --target (default: the commit the folder was built from,
# which must be pushed). GitHub release files have one flat namespace, so the upload set is staged first in
# <RELEASE_DIR>.github/ with unique names and its own SHA256SUMS:
#   the AppImage, deb, rpm, setup.exe and their .sig files, latest.json (the update manifest with GitHub URLs),
#   kiln-runtime-<v>.zip, kiln-runtime-<v>.tar.zst (the same runtime: what the launcher downloads when frostdev.io does
#   not answer; its name and the tag are baked into the launcher), kiln-server-<v>.zip (the server pack), kiln-systemd-units-<v>.tar.gz (kilnctl's systemd
#   units: GitHub would rename kiln@.service, so they go up as one tarball), kilnctl-<v>-linux-x86_64, kilnctl-<v>-windows-x86_64.exe, kiln-<v>-linux-x86_64,
#   kiln-<v>-windows-x86_64.exe, kiln-debug-inspect-<v>.zip (kiln debug's Windows helper for that kiln),
#   kiln-library-check-<v>.zip (offline metadata checker), kiln-library-examples-<v>.zip (editable source), the nupkgs,
#   the vsix, kiln-samples-<v>.zip, the source tarball, README.txt,
#   INSTALL-RUNTIME.txt, THIRD-PARTY-NOTICES.txt, SHA256SUMS.
# Never nexus/: the Nexus Mods build of the launcher (no self-update) goes only to Nexus Mods (nexus.py). GitHub gets
# the direct build, which updates itself.
# A test build (release.sh --beta N; its manifest's version is X.Y.Z-dev.N+beta.B): the draft is the pre-release
# v<version>-beta.<n>, titled as a test build, without the SDK (nupkgs, kiln, the vsix) and without the samples. A test
# build's SDK goes to frostdev.io only, under its own download folder (publish.sh --sdk-site), never to GitHub.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo_dir=$(cd "$here/../.." && pwd)
dir="" gh_repo=frostdev-ops/kiln target="" dry=0 stage_only="" add=()
while (($#)); do
  case $1 in
    --repo) gh_repo=$2; shift 2 ;;
    --target) target=$2; shift 2 ;;
    --dry-run) dry=1; shift ;;
    --stage-only) # an empty DIR would go on and make the draft
      [[ -n ${2:-} ]] || { echo "--stage-only needs a folder" >&2; exit 2; }
      stage_only=$(realpath -m -- "$2"); shift 2 ;;
    --add)
      [[ ${2:-} == ?*=?* ]] || { echo "--add takes FILE=NAME, not '${2:-}'" >&2; exit 2; }
      add+=("$2"); shift 2 ;;
    -*) echo "unknown option $1" >&2; exit 2 ;;
    *) dir=$(realpath "$1"); shift ;;
  esac
done
[[ -d $dir ]] || { echo "usage: $0 RELEASE_DIR [--repo OWNER/NAME] [--target COMMIT] [--dry-run]" >&2; exit 2; }
if [[ -n $stage_only ]]; then
  [[ $stage_only/ != "$dir"/* ]] || { echo "--stage-only: $stage_only is in the release folder" >&2; exit 2; }
  [[ ! -e $stage_only ]] || [[ -d $stage_only && -z $(ls -A -- "$stage_only") ]] \
    || { echo "--stage-only: $stage_only is there and not empty; nothing was changed" >&2; exit 2; }
fi
version=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$dir/updates/github/latest.json")
# a test build's id X.Y.Z-dev.N+beta.B: its name (tag, title) is X.Y.Z-dev.N-beta.B, the files keep X.Y.Z-dev.N
beta=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1])).get("kiln", {}).get("beta") or "")' "$dir/updates/github/latest.json")
name=$version
if [[ -n $beta ]]; then
  [[ $version == *"+beta.$beta" ]] || { echo "the manifest's version $version does not name beta $beta" >&2; exit 1; }
  version=${version%%+*} name=$version-beta.$beta
fi
built=$(sed -n 's/.*from commit \([0-9a-f]\{7,40\}\).*/\1/p' "$dir/README.txt" | head -1)
[[ -n $built ]] || { echo "$dir was not built from a commit (a test build of a working tree?): not for GitHub" >&2; exit 1; }
# a build of a commit with other build scripts (release.sh KILN_RELEASE_OVERLAY) names the commit too, then says it is a test build
if grep -qF '(a test build, not a release)' "$dir/README.txt" 2>/dev/null; then
  echo "$dir is a test build (README.txt says so): not for GitHub" >&2; exit 1
fi
target=${target:-$(git -C "$repo_dir" rev-parse --verify "$built^{commit}")}
[[ $(git -C "$repo_dir" rev-parse --short=7 "$target") == "$built" ]] || { echo "--target $target is not the commit $built the folder was built from" >&2; exit 1; }
python3 "$here/lib/release.py" sums "$dir" --check
tag=v$name
pre=(); [[ $version == *-* || -n $beta ]] && pre=(--prerelease)

stage=$dir.github
[[ -z ${stage_only:-} ]] || stage=$stage_only
rm -rf "$stage" && mkdir -p "$stage"
reserve_asset() {
  [[ ! -e $stage/$1 && ! -L $stage/$1 ]] || { echo "duplicate GitHub asset name: $1" >&2; return 1; }
}
put() {
  reserve_asset "$2" || return
  ln "$1" "$stage/$2" 2>/dev/null || cp "$1" "$stage/$2"
}
# the direct build only (linux/, windows/); nexus/ stays out
for f in "$dir"/linux/* "$dir"/windows/*; do [[ -e $f ]] || continue; put "$f" "$(basename "$f")"; done
put "$dir/updates/github/latest.json" latest.json
put "$dir/runtime/kiln-runtime-$version.zip" "kiln-runtime-$version.zip"
put "$dir/runtime/kiln-runtime-$version.tar.zst" "kiln-runtime-$version.tar.zst"
put "$dir/runtime/INSTALL-RUNTIME.txt" INSTALL-RUNTIME.txt
[[ -f $dir/runtime/kiln-server-$version.zip ]] && put "$dir/runtime/kiln-server-$version.zip" "kiln-server-$version.zip"
# GitHub replaces "@" in file names, which systemd template units need: the units go up as one tarball
units=()
for f in "$dir"/runtime/*.service "$dir"/runtime/*.timer; do [[ -f $f ]] && units+=("$(basename "$f")"); done
if ((${#units[@]})); then
  reserve_asset "kiln-systemd-units-$version.tar.gz"
  tar --sort=name --owner=0 --group=0 --numeric-owner --mode=0644 --mtime="@$(git -C "$repo_dir" log -1 --format=%ct "$target")" \
    -C "$dir/runtime" -cf - "${units[@]}" | gzip -n >"$stage/kiln-systemd-units-$version.tar.gz"
fi
put "$dir/runtime/kilnctl" "kilnctl-$name-linux-x86_64"
[[ -f $dir/runtime/kilnctl.exe ]] && put "$dir/runtime/kilnctl.exe" "kilnctl-$name-windows-x86_64.exe"
# a launcher-only quick fix (release.sh --launcher-only) has no sdk/ or samples/: the previous release's SDK stays
if [[ -z $beta && -d $dir/sdk ]]; then
  put "$dir/sdk/kiln" "kiln-$version-linux-x86_64"
  [[ -f $dir/sdk/kiln.exe ]] && put "$dir/sdk/kiln.exe" "kiln-$version-windows-x86_64.exe"
  # kiln debug's Windows helper for a kiln downloaded on its own: unpacked into the Kiln data folder (lib/debug-inspect.sh)
  [[ -f $dir/sdk/kiln-debug-inspect-$version.zip ]] && put "$dir/sdk/kiln-debug-inspect-$version.zip" "kiln-debug-inspect-$version.zip"
  # offline trusted metadata checker for a kiln downloaded on its own: unpacked beside kiln (tools/package/library-check.sh)
  [[ -f $dir/sdk/kiln-library-check-$version.zip ]] && put "$dir/sdk/kiln-library-check-$version.zip" "kiln-library-check-$version.zip"
  [[ -f $dir/sdk/kiln-library-examples-$version.zip ]] && put "$dir/sdk/kiln-library-examples-$version.zip" "kiln-library-examples-$version.zip"
  for f in "$dir"/sdk/*.nupkg "$dir"/sdk/*.vsix; do put "$f" "$(basename "$f")"; done
  # the Kiln MCP server's data (docs/kiln/modding/mcp.md), for a kiln downloaded on its own
  [[ -f $dir/sdk/kiln-mcp-data-$version.zip ]] && put "$dir/sdk/kiln-mcp-data-$version.zip" "kiln-mcp-data-$version.zip"
  reserve_asset "kiln-samples-$version.zip"
  (cd "$dir" && zip -qr -X "$stage/kiln-samples-$version.zip" samples)
fi
for f in "$dir"/source/*; do put "$f" "$(basename "$f")"; done
for f in README.txt THIRD-PARTY-NOTICES.txt; do put "$dir/$f" "$f"; done
for f in ${add[@]+"${add[@]}"}; do put "${f%%=*}" "${f#*=}"; done
reserve_asset SHA256SUMS
(cd "$stage" && sha256sum -- * >SHA256SUMS)
echo "staged $(ls "$stage" | wc -l) files in $stage"
[[ -z $stage_only ]] || exit 0

title="Kiln $version"
[[ -n $beta ]] && title="Kiln $version beta $beta (test build)"
cmd=(gh release create "$tag" --repo "$gh_repo" --draft "${pre[@]}" --target "$target" --title "$title"
  --notes-file "$dir/RELEASE-NOTES.md")
if ((dry)); then
  # a dry run asks GitHub nothing
  printf 'would run: %q ' "${cmd[@]}"; echo "$stage/*"
  exit 0
fi
if is_draft=$(gh release view "$tag" --repo "$gh_repo" --json isDraft -q .isDraft 2>/dev/null); then
  if [[ $is_draft == true ]]; then
    echo "$gh_repo already has the draft $tag. If its upload stopped before the end, or you mean to replace it, delete it and run this again: gh release delete $tag --repo $gh_repo --yes" >&2
  else
    echo "$tag is published on $gh_repo already, so there is nothing to draft: launchers may be downloading its files. If publish.sh stopped, run publish.sh again" >&2
  fi
  exit 1
fi

"${cmd[@]}" "$stage"/*
echo "draft $tag created on $gh_repo (not published): gh release view $tag --repo $gh_repo --web"
