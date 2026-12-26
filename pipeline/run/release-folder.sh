#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The rest of a release's folder: what is made out of finished programs and packages. Every step puts its files where the folder has them,
# at release/…; nothing copies the folder together afterwards.
#   release-folder.sh programs           kilnctl and kiln for Linux, kilnctl's systemd units (those for Windows: the step sign-programs)
#   release-folder.sh server-pack        runtime/kiln-server-VERSION.zip
#   release-folder.sh mcp-data           sdk/kiln-mcp-data-NAME.zip, with the pages that the step site-pages brought
#   release-folder.sh debug-inspect      sdk/tools/debug-inspect/ and its zip
#   release-folder.sh library-examples   sdk/kiln-library-examples-VERSION.zip
#   release-folder.sh feed               sdk/feed/: the packages as a NuGet feed
#   release-folder.sh texts              README.txt and the other texts, the update manifests; last, over everything that the steps before made, SHA256SUMS
# (Moved from tools/release/release.sh, "7. the folder" to "9. README, sums". VERSION is the runtime's; NAME has the number of a test build too.)
set -euo pipefail
: "${KILN_RELEASE_VERSION:?the version of the release}" "${KILN_RELEASE_NAME:?its name}" "${KILN_RELEASE_BUILD_ID:?its build id}"
version=$KILN_RELEASE_VERSION name=$KILN_RELEASE_NAME lib=$PIPE_SRC/tools/release/lib
sdk_version=${KILN_SDK_VERSION:-$version}
out=$PIPE_OUT/release work=$TMPDIR/work
export SOURCE_DATE_EPOCH=$PIPE_DATE
mkdir -p "$out" "$work"
downloads=https://frostdev.io/kiln/downloads/$name
one() { # what it is, file...: the one file
  [[ $# == 2 && -f $2 ]] || { echo "release-folder: the steps before should have made exactly one $1; there is: ${*:2}" >&2; exit 1; }
  echo "$2"
}

case ${1:-} in
  programs)
    install -D -m 755 "$PIPE_DEP/rust-stamped-linux/cli/kilnctl" "$out/runtime/kilnctl"
    install -D -m 755 "$PIPE_DEP/rust-stamped-linux/cli/kiln" "$out/sdk/kiln"
    install -m 644 runner/systemd/*.service runner/systemd/*.timer "$out/runtime/" ;;
  server-pack)
    mkdir -p "$out/runtime"
    python3 "$lib/serverpack.py" build "$PIPE_DEP/runtime-zip/release/runtime/kiln-runtime-$version.zip" --out "$out/runtime/kiln-server-$version.zip" \
      --readme tools/release/templates/KILN-SERVER-README.txt --version "$version" --epoch "$SOURCE_DATE_EPOCH" ;;
  mcp-data)
    env -u KILN_REPO KILN_GIT="$PIPE_COMMIT" "$PIPE_DEP/rust-stamped-linux/cli/kiln" mcp bundle --repo "$PIPE_SRC" --version "$name" \
      --site "$PIPE_DEP/site-pages/site" --out "$out/sdk/kiln-mcp-data-$name.zip" ;;
  debug-inspect)
    mkdir -p "$out/sdk"
    "$lib/debug-inspect.sh" "$PIPE_DEP/sign-programs/release/sdk/kiln.exe" "$out/sdk" "$version"
    # its zip once more, sorted: `zip -r` takes the files as the file system lists them, which is another order on another machine
    cd "$out/sdk"
    rm "kiln-debug-inspect-$version.zip"
    find tools/debug-inspect | LC_ALL=C sort | zip -q -X "kiln-debug-inspect-$version.zip" -@ ;;
  library-examples)
    mkdir -p "$out/sdk"
    python3 -I mods/samples/Community/Local/export.py "$PIPE_DEP/sdk-packages/release/sdk/Kiln.Sdk.$sdk_version.nupkg" "$out/sdk/kiln-library-examples-$version.zip" ;;
  feed)
    python3 -I "$lib/feed.py" build --out "$out/sdk/feed" --base-url "$downloads/sdk/feed/" "$PIPE_DEP/sdk-packages/release/sdk" ;;
  texts)
    templates=tools/release/templates
    # the folder as it will be: links to what the steps before made
    all=$work/folder
    python3 -I pipeline/run/folder-view.py "$all" "$PIPE_DEP"/*/release
    A=kiln-launcher_${name}_amd64.AppImage D=kiln-launcher_${name}_amd64.deb R=kiln-launcher-${name}.x86_64.rpm S=kiln-launcher_${name}_x64-setup.exe
    vsix=$(basename "$(one "VS Code extension" "$all"/sdk/*.vsix)")
    runtime_version=$(python3 -I -c 'import json, sys, zipfile; print(json.loads(zipfile.ZipFile(sys.argv[1]).read("kiln-runtime.json"))["version"])' \
      "$(one "runtime zip" "$all/runtime/kiln-runtime-$version.zip")")
    case $KILN_RELEASE_NAME,$KILN_RELEASE_CHANNELS in *-beta.*) channel=beta ;; *stable*) channel=stable ;; *) channel=dev ;; esac

    mkdir -p "$out"/{runtime,updates}
    cp LICENSE CREDITS.md "$out/"
    cp "docs/kiln/release-notes/$name.md" "$out/RELEASE-NOTES.md"
    # the manifest's notes: the first lines of RELEASE-NOTES.md after its title
    short=$work/notes-short.txt
    sed '1{/^# /d}' "$out/RELEASE-NOTES.md" | sed '/./,$!d' | awk 'NR <= 12' >"$short"

    api=$(sed -n 's/.*public const string ApiVersion = "\([^"]*\)";.*/\1/p' managed/Kiln.Api/Mods.cs)
    [[ $api =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "no single ApiVersion in Mods.cs"; exit 1; }
    manifest() { # base-url layout(folders|flat) out channel
      local base=$1 dest=$3 b=() la="linux/$A" ws="windows/$S"
      [[ $channel != beta ]] || b=(--beta "$KILN_LAUNCHER_BETA" --base-release "$KILN_LAUNCHER_BASE_RELEASE")
      [[ $2 != flat ]] || la=$A ws=$S
      python3 "$lib/release.py" manifest --version "$KILN_RELEASE_BUILD_ID" --channel "$4" "${b[@]}" --notes "$short" --runtime "$runtime_version" --api "$api" \
        --date "$(date -u -d "@$SOURCE_DATE_EPOCH" +%Y-%m-%dT%H:%M:%SZ)" --out "$dest" \
        --entry "linux-x86_64-appimage,linux-x86_64=$base/$la|$all/linux/$A.sig|$all/linux/$A" \
        --entry "windows-x86_64-nsis,windows-x86_64=$base/$ws|$all/windows/$S.sig|$all/windows/$S"
    }
    # a test build writes the beta channel's manifests only. A release is also the newest build of the beta channel (a tester is offered the
    # final build), and a stable one of the dev channel
    case $channel in beta) channels=(beta) ;; stable) channels=(stable dev beta) ;; dev) channels=(dev beta) ;; esac
    for c in "${channels[@]}"; do manifest "$downloads" folders "$out/updates/frostdev.io/$c/latest.json" "$c"; done
    manifest "https://github.com/frostdev-ops/kiln/releases/download/v$name" flat "$out/updates/github/latest.json" "$channel"

    R_TESTBUILD="" R_RPM_LINE="" R_NEXUS_SUMS=""
    [[ $channel != beta ]] || R_TESTBUILD="
This is test build $KILN_LAUNCHER_BETA of $version, for the beta channel: for testers, not a release. In the launcher, Settings >
Updates > Channel switches back to the release (also Beta $KILN_LAUNCHER_BETA in the header). A world played with a test build may
not load the same way on the release; servers and players must run the same build to play together.
"
    [[ $sdk_version == "$version" ]] || R_TESTBUILD+="
Mod authors: this test build's SDK is $sdk_version. Rebuild your mods with the release SDK before using them on the release.
"
    [[ ${KILN_LAUNCHER_RELEASED:-} == 1 ]] || R_TESTBUILD+=$'\nBuilt without --to-publish: the launchers of this folder send no usage counts.\n'
    [[ ! -f $all/linux/$R ]] || R_RPM_LINE=$'\n'"           or linux/$R (Fedora, openSUSE)"
    [[ ! -d $all/nexus ]] || R_NEXUS_SUMS=$(cd "$all/nexus" && for f in linux/* windows/*; do printf '  %s  %s\n' "$(sha256sum <"$f" | cut -d' ' -f1)" "${f#*/}"; done)
    export R_TESTBUILD R_RPM_LINE R_NEXUS_SUMS R_RUNTIME_FILE_VERSION=$version R_VERSION=$name R_CHANNEL=$channel R_SOURCE="commit ${PIPE_COMMIT:0:7}" R_RUNTIME_VERSION=$runtime_version \
      R_SDK_VERSION=$sdk_version R_APPIMAGE=$A R_DEB=$D R_SETUP=$S R_VSIX=$vsix R_SMARTSCREEN="           The setup program is code-signed (Authenticode)."
    R_DATE=$(date -u -d "@$SOURCE_DATE_EPOCH" +%Y-%m-%d) R_RULE=$(printf '=%.0s' $(seq 1 $((5 + ${#name}))))
    export R_DATE R_RULE
    fill() { python3 -I pipeline/run/folder-view.py --fill "$1" "$2" "${@:3}"; } # template, out[, the folder that @FILES@ lists]: @KEY@ from the R_KEY variables
    fill "$templates/INSTALL-RUNTIME.txt" "$out/runtime/INSTALL-RUNTIME.txt"
    # the Nexus build's README (in its Nexus zips): no self-update; the files' SHA256 in it (the zips carry no SHA256SUMS)
    [[ ! -d $all/nexus ]] || { mkdir -p "$out/nexus" && fill "$templates/README-nexus.txt" "$out/nexus/README.txt"; }
    python3 -I pipeline/run/folder-view.py "$all" "$out"   # what this step made so far belongs to the list too
    fill "$templates/README.txt" "$out/README.txt" "$all"
    ln -s "$out/README.txt" "$all/README.txt"
    python3 "$lib/release.py" sums "$all"
    cp "$all/SHA256SUMS" "$out/" ;;
  *) sed -n '3,12p' "$0" >&2; exit 2 ;;
esac
