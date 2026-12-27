#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The launcher's packages for Linux, and the notices for the system libraries that an AppImage brings along.
#   launcher-packages.sh links                 links.txt: the libraries that the two launchers ask for, one a line
#   launcher-packages.sh libraries             from links.txt alone: which libraries an AppImage of such a program holds (files.txt) and
#                                              their notices (libraries.txt). So they are known before this release's programs are, and stay
#                                              as they are until a library or the build image changes
#   launcher-packages.sh notices               release/THIRD-PARTY-NOTICES.txt: the runtime's notices and those
#   launcher-packages.sh direct|nexus KIND     the package of one kind: appimage, deb or rpm
# The deb and the rpm of the direct launcher have the runtime's notices: they bring no libraries. Every other package has the whole text.
# An AppImage that holds other libraries than files.txt says is an error: its notices would not be true.
set -euo pipefail

if [[ $1 == links ]]; then
  for p in "$PIPE_DEP"/rust-{direct-linux-pinned/direct,stamped-linux/nexus}/kiln-launcher; do objdump -p "$p" | awk '$1 == "NEEDED" {print $2}'; done | sort -u >"$PIPE_OUT/links.txt"
  grep -q '^libwebkit2gtk' "$PIPE_OUT/links.txt" || { echo "launcher-packages: the launchers ask for no WebKitGTK: is that a launcher?" >&2; exit 1; }
  exit
elif [[ $1 == notices ]]; then
  mkdir "$PIPE_OUT/release"
  cat "$PIPE_DEP/release-stage/THIRD-PARTY-NOTICES.txt" "$PIPE_DEP/appimage-libraries/libraries.txt" >"$PIPE_OUT/release/THIRD-PARTY-NOTICES.txt"
  exit
fi

. pipeline/run/pack-env.sh
cd "$src"
build() { # KIND PROGRAM NOTICES ARG...: build-linux.sh, then its package: $made
  local kind=$1 program=$2 notices=$3 found
  shift 3
  tools/launcher/build-linux.sh --bundles "$kind" --version "$version" --config "$(beside "$notices")" --bundle-only "$program" "$@"
  found=("$KILN_OUT"/bundles/linux*/*."${kind/appimage/AppImage}")
  made=$(one "the $kind that Tauri made" "${found[@]}")
}
unpacked() { # APPIMAGE: its files, in $work/appimage/squashfs-root. (Its own runtime unpacks it: nothing else here reads its compression)
  mkdir "$work/appimage"
  cp "$1" "$work/appimage/it" && chmod 755 "$work/appimage/it"
  (cd "$work/appimage" && env -u APPIMAGE_EXTRACT_AND_RUN ./it --appimage-extract >/dev/null)
}
libraries() { (cd "$work/appimage/squashfs-root" && find . -name '*.so*' ! -type d -printf '%P\n' | LC_ALL=C sort); }

if [[ $1 == libraries ]]; then
  # a program that does nothing, but asks for the same libraries
  mapfile -t links < <(sed 's/^/-l:/' "$PIPE_DEP/launcher-links/links.txt")
  printf 'const char kind[] __attribute__((used)) = "__TAURI_BUNDLE_TYPE_VAR_UNK";\nint main(void) { return 0; }\n' >"$work/stub.c"
  gcc -o "$work/kiln-launcher" "$work/stub.c" -Wl,--no-as-needed "${links[@]}"
  : >"$work/none.txt"
  build appimage "$work/kiln-launcher" "$work/none.txt" --runtime none
  unpacked "$made"
  libraries >"$PIPE_OUT/files.txt"
  python3 tools/release/lib/notices.py --src "$src" --out "$work/none.txt" --append-appimage --appimage-root "$work/appimage/squashfs-root"
  grep -q '^libwebkit2gtk\|libwebkit2gtk-4' "$work/none.txt" || { echo "launcher-packages: the notices do not name WebKitGTK, which every launcher brings along" >&2; exit 1; }
  mv "$work/none.txt" "$PIPE_OUT/libraries.txt"
  exit
fi

variant=$1 kind=$2 to=$PIPE_OUT/release/linux args=()
notices=$PIPE_DEP/notices-final/release/THIRD-PARTY-NOTICES.txt
case $variant in
  direct) from=rust-direct-linux-pinned bundle=none
          [[ $kind == appimage ]] || notices=$PIPE_DEP/release-stage/THIRD-PARTY-NOTICES.txt ;;
  nexus) from=rust-stamped-linux to=$PIPE_OUT/release/nexus/linux args=(--nexus)
         runtime "$(one "the runtime zip" "$PIPE_DEP"/runtime-zip/release/runtime/kiln-runtime-*.zip)"
         bundle=$pack/kiln-runtime.zip ;;
  *) echo "launcher-packages: direct or nexus, not $variant" >&2; exit 2 ;;
esac
program=$(one "the launcher" "$PIPE_DEP/$from/$variant/kiln-launcher")
build "$kind" "$program" "$notices" --runtime "$bundle" "${args[@]}"
mkdir -p "$to"
case $kind in   # a test build's files carry its number, so a tester sees which one it is
  appimage)
    unpacked "$made"
    diff "$PIPE_DEP/appimage-libraries/files.txt" <(libraries) || {
      echo "launcher-packages: this AppImage holds other libraries than its notices name (< named, > in it): the step appimage-libraries looked at a program with the same links; what else brings a library in?" >&2; exit 1; }
    install -m 755 "$made" "$to/kiln-launcher_${name}_amd64.AppImage" ;;
  deb)
    python3 pipeline/run/steady-deb.py "$made"
    install -m 644 "$made" "$to/kiln-launcher_${name}_amd64.deb" ;;
  rpm) install -m 644 "$made" "$to/kiln-launcher-${name}.x86_64.rpm" ;;
esac
