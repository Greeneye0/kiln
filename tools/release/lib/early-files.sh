# SPDX-License-Identifier: MIT
# Sourced by release.sh when KILN_PIPE_STAGES has the word files (docs/kiln/launcher/releasing.md, "Files that come early"): what a stage has
# finished is copied to $work/early/release under its final name and then listed (lib/early_files.py). A PC that
# started the build on a rented machine fetches it then, and with the word checks the checks begin on it (pipe_checks_early).
# Nothing here ends a release: after any trouble $work/early/failed says what it was, and files and checks wait for the finished folder,
# as they do without the word.
early_dir=$work/early early_why=""
early_stages=(export cli runtime launcher-linux launcher-linux-final launcher-windows sdk samples folder)   # [stage.*] in pipeline/steps.toml

early_failed() { [[ -n $early_why || -e $early_dir/failed ]]; }
early_begin() {
  local why
  why=$({ rm -rf -- "$early_dir" && mkdir -p "$early_dir"/{release,lists,files,tmp}; } 2>&1) || early_give_up "$why"
}
# early_give_up WHY: also on a full disk, on which not even the reason can be written down before the copies are gone
early_give_up() {
  early_why=${1:-it did not work}
  local pid
  for pid in ${early_pid:-} ${early_gate_pid:-}; do   # the checks on those copies
    end_tree "$pid"
    wait "$pid" 2>/dev/null || true
  done
  early_pid="" early_gate_pid=""
  rm -rf -- "$early_dir/release" "$early_dir/tmp" 2>/dev/null || true
  { printf '%s\n' "$early_why" >"$early_dir/failed"; } 2>/dev/null || true
  note "early files: $early_why. Files and checks wait for the finished folder now" || true
}

# early_stage STAGE: it is finished, or taken from the run before. `preflight`: the API's XML files are there.
early_stage() {
  local why
  early_failed && return
  why=$(early_give "$1" 2>&1) || early_give_up "$1: ${why:-it did not work}"
}
early_give() (   # (set -e does not hold in here: the caller looks at how it ended)
  shopt -s nullglob
  py=(python3 -I "$lib/early_files.py")
  launcher=kiln-launcher_$name commit=${full:-working-tree} f=()
  one() { (($# == 0)) || ls -t -- "$@" | head -1; }   # the newest, as release.sh takes it; without one, early_files.py says so
  case $1 in
    preflight)
      [[ ! -d $work/api-index/artifacts/bin ]] || "${py[@]}" also "$early_dir" api-index-xml "$commit" "$work/api-index/artifacts/bin" .xml
      exit ;;
    folder) "${py[@]}" folder "$early_dir" "$commit" "$out" "${early_stages[@]}"; exit ;;
    export) for x in "$work"/source/*.tar.gz; do f+=("source/=$x"); done ;;
    cli)
      f=("runtime/=$linux_bin/kilnctl")
      ((launcher_only)) || f+=("sdk/=$linux_bin/kiln")
      ((skip_windows)) || f+=("runtime/=$win_bin/kilnctl.exe")
      ((skip_windows || launcher_only)) || f+=("sdk/=$win_bin/kiln.exe") ;;
    runtime)
      "${py[@]}" also "$early_dir" symbols "$commit" "$work/symbols" "" || exit
      f=("runtime/kiln-runtime-$version.zip=$(one "$work"/dist/kiln-runtime-*.zip)" "runtime/=$work/dist/kiln-runtime-$version.tar.zst") ;;
    launcher-linux)
      f=("linux/${launcher}_amd64.deb=$(one "$lin"/*.deb)" "=$notices")
      for x in "$lin"/*.rpm; do f+=("linux/kiln-launcher-$name.x86_64.rpm=$x"); done ;;
    launcher-linux-final)
      f=("linux/${launcher}_amd64.AppImage=$(one "$lin"/*.AppImage)")
      ((!nexus_build)) || f+=("nexus/linux/${launcher}_amd64.AppImage=$(one "$KILN_OUT"/bundles/linux-nexus/*.AppImage)"
                              "nexus/linux/${launcher}_amd64.deb=$(one "$KILN_OUT"/bundles/linux-nexus/*.deb)") ;;
    launcher-windows)
      f=("windows/${launcher}_x64-setup.exe=$KILN_OUT/bundles/windows/kiln-launcher-setup.exe")
      ((!nexus_build)) || f+=("nexus/windows/${launcher}_x64-setup.exe=$KILN_OUT/bundles/windows-nexus/kiln-launcher-setup.exe") ;;
    sdk)
      for x in "$KILN_OUT"/nuget/*."$KILN_SDK_VERSION".nupkg; do f+=("sdk/=$x"); done
      f+=("sdk/=$(one "$KILN_OUT"/vscode/kiln-vscode-*.vsix)") ;;
    samples) for x in "$work"/samples/*.zip; do f+=("samples/=$x"); done ;;
    *) exit 0 ;;   # its files are in no release (cook-tools, eml-inspect), or are looked at only (checks)
  esac
  "${py[@]}" put "$early_dir" "$1" "$commit" "${f[@]}"
)
