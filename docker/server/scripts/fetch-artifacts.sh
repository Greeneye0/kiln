#!/usr/bin/env bash
set -euo pipefail

# Populate /opt/kiln/bin/kilnctl and /opt/kiln/bundle/ during Docker image build.
# Uses local staging artifacts if present under ARTIFACTS_DIR, otherwise fetches
# SHA-256 verified artifacts from frostdev.io.

KILN_CHANNEL="${KILN_CHANNEL:-dev}"
KILN_VERSION="${KILN_VERSION:-latest}"
ARTIFACTS_DIR="${ARTIFACTS_DIR:-/tmp/build-artifacts}"
KILN_ROOT="${KILN_ROOT:-/opt/kiln}"
KILNCTL_DEST="${KILNCTL_DEST:-$KILN_ROOT/bin/kilnctl}"
FEED_URL="${KILN_FEED_URL:-https://frostdev.io/kiln/status/feed.json}"
DOWNLOADS_BASE="${KILN_DOWNLOADS_BASE:-https://frostdev.io/kiln/downloads}"

mkdir -p "$KILN_ROOT/bundle" "$(dirname "$KILNCTL_DEST")"

verify_local_sha() {
  local sums_file=$1 rel_name=$2 target_file=$3
  if [[ ! -f $sums_file ]]; then
    return 0
  fi
  local expected
  expected=$(awk -v f="$rel_name" '{
    p = $2
    sub(/^\*/, "", p)
    if (p == f || (length(p) > length(f) && substr(p, length(p) - length(f)) == "/" f)) {
      print $1
      exit
    }
  }' "$sums_file")
  if [[ -n $expected ]]; then
    local actual
    actual=$(sha256sum "$target_file" | awk '{print $1}')
    if [[ $actual != "$expected" ]]; then
      echo "SHA-256 mismatch for local $target_file: expected $expected, got $actual" >&2
      return 1
    fi
  fi
}

# Case 1: Local build artifacts passed via build context (e.g., build.sh --release-dir or --from-source)
local_kilnctl=""
for cand in "$ARTIFACTS_DIR/kilnctl" "$ARTIFACTS_DIR/runtime/kilnctl"; do
  if [[ -f $cand ]]; then
    local_kilnctl=$cand
    break
  fi
done

local_bundle=""
shopt -s nullglob
for cand in \
  "$ARTIFACTS_DIR"/kiln-runtime-*.zip \
  "$ARTIFACTS_DIR"/runtime/kiln-runtime-*.zip \
  "$ARTIFACTS_DIR"/kiln-server-*.zip \
  "$ARTIFACTS_DIR"/runtime/kiln-server-*.zip; do
  local_bundle=$cand
  break
done
shopt -u nullglob

if [[ -n $local_kilnctl && -n $local_bundle ]]; then
  echo "Using staged local artifacts: kilnctl=$local_kilnctl bundle=$local_bundle"
  verify_local_sha "$ARTIFACTS_DIR/SHA256SUMS" "$(basename "$local_kilnctl")" "$local_kilnctl"
  verify_local_sha "$ARTIFACTS_DIR/SHA256SUMS" "$(basename "$local_bundle")" "$local_bundle"
  install -m 0755 "$local_kilnctl" "$KILNCTL_DEST"
  cp -f "$local_bundle" "$KILN_ROOT/bundle/$(basename "$local_bundle")"
  detected_ver=$(basename "$local_bundle" .zip)
  detected_ver=${detected_ver#kiln-runtime-}
  detected_ver=${detected_ver#kiln-server-}
  req_ver="${KILN_VERSION#v}"
  if [[ -n $req_ver && $req_ver != "latest" ]]; then
    if [[ $req_ver =~ ^(.+)-beta\.([0-9]+)$ ]]; then
      detected_ver="${BASH_REMATCH[1]}+beta.${BASH_REMATCH[2]}"
    else
      detected_ver="$req_ver"
    fi
  fi
  printf '%s\n' "$detected_ver" > "$KILN_ROOT/version"
  printf '%s\n' "$KILN_CHANNEL" > "$KILN_ROOT/channel"
  exit 0
fi

# Case 2: Fetch verified artifacts from frostdev.io
resolved_ver="${KILN_VERSION#v}"
if [[ -z $resolved_ver || $resolved_ver == "latest" ]]; then
  echo "Resolving latest Kiln version for channel '$KILN_CHANNEL' from $FEED_URL..."
  feed_json=$(curl -fsSL "$FEED_URL")
  resolved_ver=$(jq -er --arg ch "$KILN_CHANNEL" '.latest[$ch].version // empty' <<<"$feed_json")
  if [[ -z $resolved_ver ]]; then
    echo "Could not resolve version for channel '$KILN_CHANNEL' from feed.json" >&2
    exit 1
  fi
fi

# Normalize -beta.N vs +beta.N between download folder names and semver metadata
base_ver="${resolved_ver%%+*}"
base_ver=$(sed -E 's/-beta\.[0-9]+$//' <<<"$base_ver")
if [[ $resolved_ver == *+beta.* ]]; then
  beta_folder="${base_ver}-beta.${resolved_ver#*+beta.}"
elif [[ $resolved_ver =~ -beta\.[0-9]+$ ]]; then
  beta_folder="$resolved_ver"
  resolved_ver="${base_ver}+beta.${resolved_ver##*-beta.}"
else
  beta_folder="$resolved_ver"
fi

sums_tmp=$(mktemp)
trap 'rm -f "$sums_tmp"' EXIT

base_url=""
for cand_folder in "$beta_folder" "${beta_folder#0.2.0-}" "$resolved_ver" "${resolved_ver#0.2.0-}"; do
  [[ -n $cand_folder ]] || continue
  cand_url="$DOWNLOADS_BASE/$cand_folder"
  if curl -fsSL "$cand_url/SHA256SUMS" -o "$sums_tmp" 2>/dev/null; then
    base_url="$cand_url"
    break
  fi
done
if [[ -z $base_url ]]; then
  echo "Could not fetch SHA256SUMS for Kiln $resolved_ver under $DOWNLOADS_BASE" >&2
  exit 1
fi

echo "Resolved Kiln $resolved_ver ($base_url)"

runtime_rel="runtime/kiln-runtime-${base_ver}.zip"
if ! awk -v f="$runtime_rel" '$2 == f || $2 == ("*" f) {found=1} END{exit !found}' "$sums_tmp"; then
  detected_runtime=$(awk '$2 ~ /^(\*)?runtime\/kiln-runtime-[^/]+\.zip$/ {sub(/^\*/, "", $2); print $2; exit}' "$sums_tmp")
  if [[ -n $detected_runtime ]]; then
    runtime_rel="$detected_runtime"
  else
    runtime_rel="runtime/kiln-server-${base_ver}.zip"
  fi
fi

kilnctl_rel="runtime/kilnctl"

fetch_and_verify() {
  local rel=$1 dst=$2 mode=$3
  local expected
  expected=$(awk -v f="$rel" '$2 == f || $2 == ("*" f) {print $1; exit}' "$sums_tmp")
  if [[ -z $expected ]]; then
    echo "Missing checksum for $rel in SHA256SUMS" >&2
    exit 1
  fi
  echo "Downloading $base_url/$rel..."
  curl -fsSL --retry 3 --retry-delay 2 "$base_url/$rel" -o "$dst"
  printf '%s  %s\n' "$expected" "$dst" | sha256sum -c -
  chmod "$mode" "$dst"
}

if [[ -n $local_kilnctl ]]; then
  install -m 0755 "$local_kilnctl" "$KILNCTL_DEST"
else
  fetch_and_verify "$kilnctl_rel" "$KILNCTL_DEST" 0755
fi

if [[ -n $local_bundle ]]; then
  cp -f "$local_bundle" "$KILN_ROOT/bundle/$(basename "$local_bundle")"
else
  fetch_and_verify "$runtime_rel" "$KILN_ROOT/bundle/$(basename "$runtime_rel")" 0644
fi

printf '%s\n' "$resolved_ver" > "$KILN_ROOT/version"
printf '%s\n' "$KILN_CHANNEL" > "$KILN_ROOT/channel"
echo "Installed kilnctl + $(basename "$runtime_rel") for $resolved_ver"
