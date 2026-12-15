#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Builds, stages, finalizes, and checks the trusted Kiln.LibraryCheck companion for `kiln library install`.
#
# Usage:
#   tools/package/library-check.sh build <dest-dir> [--version VER] [--platforms LIST] [--skip-windows] [--artifacts DIR]
#       Builds the shared RID-agnostic managed payload (Kiln.LibraryCheck, Kiln.Host, Kiln.Api, Kiln.Blocks,
#       Kiln.Libraries.json, deps/runtimeconfig) plus the portable cross-platform apphosts (linux-x64 ->
#       Kiln.LibraryCheck, win-x64 -> Kiln.LibraryCheck.exe) into <dest-dir>, without .pdb/.xml files.
#   tools/package/library-check.sh stage <sdk-dir> [--version VER] [--platforms LIST] [--skip-windows] [--artifacts DIR] [--no-zip] [--max-glibc VER]
#       Builds into <sdk-dir>/library-check/ and runs finalize (writes manifest.json and deterministic
#       <sdk-dir>/kiln-library-check-<VER>.zip).
#   tools/package/library-check.sh finalize <sdk-dir> <version> [--platforms LIST] [--zip FILE | --no-zip] [--max-glibc VER]
#       Verifies <sdk-dir>/library-check/ (after optional Authenticode signing), writes manifest.json, and writes
#       deterministic <sdk-dir>/kiln-library-check-<version>.zip.
#   tools/package/library-check.sh check <sdk-dir> <version> [--platforms LIST] [--zip FILE | --no-zip] [--max-glibc VER]
#       Verifies <sdk-dir>/library-check/ and its companion archive match manifest, hashes, binary headers and modes.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
py=$here/library_check.py
proj=$repo/managed/Kiln.LibraryCheck/Kiln.LibraryCheck.csproj

cmd=${1:-}
shift || true

default_version() {
  if [[ -x $repo/tools/release/version.sh ]]; then
    bash "$repo/tools/release/version.sh" build
  else
    tr -d '[:space:]' <"$repo/VERSION"
  fi
}

do_build() (
  local dest=${1:?usage: library-check.sh build <dest-dir> [options]}
  shift
  local version="" platforms="" skip_windows=0 artifacts=""
  while (($#)); do
    case $1 in
      --version) version=$2; shift 2 ;;
      --platforms) platforms=$2; shift 2 ;;
      --skip-windows) skip_windows=1; shift ;;
      --artifacts) artifacts=$2; shift 2 ;;
      *) echo "library-check.sh: unknown option $1" >&2; exit 2 ;;
    esac
  done
  [[ -n $version ]] || version=$(default_version)
  if [[ -z $platforms ]]; then
    if ((skip_windows)); then platforms=linux-x86_64; else platforms=linux-x86_64,windows-x86_64; fi
  fi

  # Keep cleanup local to this build. A successful move leaves no staging
  # directory to remove, and that normal case must still return success.
  if [[ -e $dest || -L $dest ]]; then
    echo "library-check.sh: choose a new output directory ($dest already exists)" >&2
    exit 2
  fi
  tmp_art="" tmp_stage=""
  cleanup() {
    if [[ -n $tmp_art ]]; then rm -rf -- "$tmp_art"; fi
    if [[ -n $tmp_stage ]]; then rm -rf -- "$tmp_stage"; fi
  }
  trap cleanup EXIT

  if [[ -z $artifacts ]]; then
    tmp_art=$(mktemp -d)
    artifacts=$tmp_art
  else
    mkdir -p "$artifacts"
  fi
  mkdir -p "$(dirname "$dest")"
  tmp_stage=$(mktemp -d "$(dirname "$dest")/.library-check-stage.XXXXXX")

  local common=(
    -c Release -m:4
    --no-self-contained
    "-p:KilnVersion=$version"
    -p:ContinuousIntegrationBuild=true
    -p:Deterministic=true
    -p:DebugType=none
    -p:DebugSymbols=false
    -p:AllowedReferenceRelatedFileExtensions=none
    --nologo
    -v quiet
  )

  # 1. Shared RID-agnostic managed payload (Kiln.LibraryCheck.dll, deps.json, runtimeconfig.json,
  #    Kiln.Host.dll, Kiln.Api.dll, Kiln.Blocks.dll, Kiln.Libraries.json and transitive runtime assemblies).
  dotnet publish "$proj" "${common[@]}" -p:UseAppHost=false \
    --artifacts-path "$artifacts/portable" -o "$tmp_stage"

  # 2. Portable native apphost per target platform (linux-x64 -> glibc <= 2.16; win-x64 -> PE32+ x86-64).
  IFS=',' read -r -a plat_list <<<"$platforms"
  local want_linux=0 want_win=0 p
  for p in "${plat_list[@]}"; do
    case $p in
      linux-x86_64) want_linux=1 ;;
      windows-x86_64) want_win=1 ;;
      *) echo "library-check.sh: unsupported platform '$p'" >&2; exit 2 ;;
    esac
  done
  if ((!want_linux && !want_win)); then
    echo "library-check.sh: at least one platform is required" >&2
    exit 2
  fi

  if ((want_linux)); then
    rm -rf -- "$artifacts/out-linux-x64"
    dotnet publish "$proj" "${common[@]}" -r linux-x64 \
      --artifacts-path "$artifacts/linux-x64" -o "$artifacts/out-linux-x64"
    install -m 755 "$artifacts/out-linux-x64/Kiln.LibraryCheck" "$tmp_stage/Kiln.LibraryCheck"
  fi
  if ((want_win)); then
    rm -rf -- "$artifacts/out-win-x64"
    dotnet publish "$proj" "${common[@]}" -r win-x64 \
      --artifacts-path "$artifacts/win-x64" -o "$artifacts/out-win-x64"
    install -m 644 "$artifacts/out-win-x64/Kiln.LibraryCheck.exe" "$tmp_stage/Kiln.LibraryCheck.exe"
  fi

  rm -f -- "$tmp_stage"/*.pdb "$tmp_stage"/*.xml
  chmod 644 "$tmp_stage"/*
  ((want_linux)) && chmod 755 "$tmp_stage/Kiln.LibraryCheck"

  mv -T -- "$tmp_stage" "$dest"
  tmp_stage=""
)

case $cmd in
  build)
    do_build "$@"
    ;;
  stage)
    sdk=${1:?usage: library-check.sh stage <sdk-dir> [options]}
    shift
    version="" platforms="" skip_windows=0 artifacts="" no_zip=0 max_glibc=2.35
    while (($#)); do
      case $1 in
        --version) version=$2; shift 2 ;;
        --platforms) platforms=$2; shift 2 ;;
        --skip-windows) skip_windows=1; shift ;;
        --artifacts) artifacts=$2; shift 2 ;;
        --no-zip) no_zip=1; shift ;;
        --max-glibc) max_glibc=$2; shift 2 ;;
        *) echo "library-check.sh: unknown option $1" >&2; exit 2 ;;
      esac
    done
    [[ -n $version ]] || version=$(default_version)
    if [[ -z $platforms ]]; then
      if ((skip_windows)); then platforms=linux-x86_64; else platforms=linux-x86_64,windows-x86_64; fi
    fi
    bargs=(--version "$version" --platforms "$platforms")
    [[ -n $artifacts ]] && bargs+=(--artifacts "$artifacts")
    do_build "$sdk/library-check" "${bargs[@]}"
    fargs=(--repo "$repo" --sdk "$sdk" --version "$version" --platforms "$platforms" --max-glibc "$max_glibc")
    ((no_zip)) && fargs+=(--no-zip)
    python3 -I "$py" finalize "${fargs[@]}"
    ;;
  finalize|check)
    sdk=${1:?usage: library-check.sh $cmd <sdk-dir> <version> [options]}
    version=${2:?usage: library-check.sh $cmd <sdk-dir> <version> [options]}
    shift 2
    python3 -I "$py" "$cmd" --repo "$repo" --sdk "$sdk" --version "$version" "$@"
    ;;
  *)
    echo "usage: $0 build|stage|finalize|check ..." >&2
    exit 2
    ;;
esac
