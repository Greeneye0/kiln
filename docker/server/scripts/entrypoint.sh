#!/usr/bin/env bash
set -euo pipefail

log() {
  printf '[%s] [INFO] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"
}

warn() {
  printf '[%s] [WARN] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*" >&2
}

die() {
  printf '[%s] [ERROR] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*" >&2
  exit 1
}

PUID="${PUID:-1000}"
PGID="${PGID:-1000}"
[[ $PUID =~ ^[0-9]+$ ]] || die "PUID must be a non-negative integer, got: $PUID"
[[ $PGID =~ ^[0-9]+$ ]] || die "PGID must be a non-negative integer, got: $PGID"
# Read as decimal (bash takes a leading 0 as octal) and keep to gosu's range: getent cuts a larger number to 32 bits,
# so PUID=4294967296 would look up root (UID 0) and the account setup below would edit root.
for id_var in PUID PGID; do
  [[ ${!id_var} =~ ^0*([0-9]{1,10})$ ]] && (( 10#${BASH_REMATCH[1]} <= 2147483647 )) ||
    die "$id_var must be at most 2147483647, got: ${!id_var}"
  printf -v "$id_var" '%d' "$((10#${BASH_REMATCH[1]}))"
done
if [[ $PUID -eq 0 || $PGID -eq 0 ]]; then
  die "Refusing to run Wine/Enshrouded as root (PUID=$PUID PGID=$PGID). Set PUID/PGID >= 1."
fi

export DATA_DIR="${DATA_DIR:-/data}"
export SERVER_DIR="${SERVER_DIR:-$DATA_DIR/server}"
export MODS_DIR="${MODS_DIR:-$DATA_DIR/mods}"
export CONFIG_DIR="${CONFIG_DIR:-$DATA_DIR/config}"
export BACKUP_DIR="${BACKUP_DIR:-$DATA_DIR/backups}"
export PREFIX_DIR="${PREFIX_DIR:-$DATA_DIR/prefix}"
export STATE_DIR="${STATE_DIR:-$DATA_DIR/state}"

export HOME="$STATE_DIR/home"
if [[ -z ${XDG_CONFIG_HOME:-} || ( ${XDG_CONFIG_HOME} == "/data/state/xdg/config" && $STATE_DIR != "/data/state" ) ]]; then
  export XDG_CONFIG_HOME="$STATE_DIR/xdg/config"
else
  export XDG_CONFIG_HOME
fi
if [[ -z ${XDG_DATA_HOME:-} || ( ${XDG_DATA_HOME} == "/data/state/xdg/data" && $STATE_DIR != "/data/state" ) ]]; then
  export XDG_DATA_HOME="$STATE_DIR/xdg/data"
else
  export XDG_DATA_HOME
fi
if [[ -z ${XDG_CACHE_HOME:-} || ( ${XDG_CACHE_HOME} == "/data/state/xdg/cache" && $STATE_DIR != "/data/state" ) ]]; then
  export XDG_CACHE_HOME="$STATE_DIR/xdg/cache"
else
  export XDG_CACHE_HOME
fi
if [[ -z ${XDG_STATE_HOME:-} || ( ${XDG_STATE_HOME} == "/data/state/xdg/state" && $STATE_DIR != "/data/state" ) ]]; then
  export XDG_STATE_HOME="$STATE_DIR/xdg/state"
else
  export XDG_STATE_HOME
fi
export PYTHONPATH="/opt/kiln/docker${PYTHONPATH:+:$PYTHONPATH}"

if [[ $(id -u) -eq 0 ]]; then
  if [[ -n ${TZ:-} ]]; then
    zone_path="/usr/share/zoneinfo/$TZ"
    if [[ -f $zone_path ]]; then
      ln -snf "$zone_path" /etc/localtime
      printf '%s\n' "$TZ" > /etc/timezone
    else
      warn "Unknown TZ=$TZ (not found under /usr/share/zoneinfo); keeping existing timezone"
    fi
  fi

  # The account the server runs as is whatever /etc/passwd says for PUID: "kiln" when the UID is free, else the
  # image's own account with that UID (games, nobody, ...), which keeps its name. Either way its home must be the
  # writable $HOME: gosu sets HOME from /etc/passwd (overriding the HOME exported above), SteamCMD writes its config
  # and logs under HOME, and a system account's home (/usr/games, /nonexistent) is not writable, so SteamCMD stopped
  # with "Failed to install app '2278520' (Missing configuration)" or "(Missing file permissions)".
  # A GID that already exists is used as it is (groups have no home). Only changes what differs, so restarts are no-ops.
  account_edit() {
    "$@" || die "Could not set up the server account for PUID=$PUID PGID=$PGID ($1 failed). The container edits /etc/passwd and /etc/group when it starts as root, so a read-only root filesystem is not supported."
  }

  if ! getent group "$PGID" >/dev/null 2>&1; then
    if getent group kiln >/dev/null 2>&1; then
      account_edit groupmod -g "$PGID" kiln
    else
      account_edit groupadd -g "$PGID" kiln
    fi
  fi

  if run_account=$(getent passwd "$PUID" 2>/dev/null); then
    IFS=: read -r run_name _ run_uid _ _ run_home _ <<<"$run_account"
    [[ $run_uid == "$PUID" ]] || die "Looking up PUID=$PUID found the account '$run_name' with UID $run_uid; not changing it."
    if [[ $run_home != "$HOME" ]]; then
      log "PUID $PUID is the account '$run_name'; setting its home to $HOME (was $run_home) so SteamCMD can write there"
      account_edit usermod -d "$HOME" "$run_name"
    fi
  elif getent passwd kiln >/dev/null 2>&1; then
    account_edit usermod -u "$PUID" -g "$PGID" -d "$HOME" kiln
  else
    account_edit useradd -u "$PUID" -g "$PGID" -M -d "$HOME" -s /bin/bash kiln
  fi

  mkdir -p \
    "$DATA_DIR" "$SERVER_DIR" "$MODS_DIR" "$CONFIG_DIR" \
    "$BACKUP_DIR" "$PREFIX_DIR" "$STATE_DIR" \
    "$HOME" "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_CACHE_HOME" "$XDG_STATE_HOME"

  owner_file="$STATE_DIR/.owner"
  desired_owner="${PUID}:${PGID}"
  prev_owner=""
  if [[ -f $owner_file ]]; then
    prev_owner=$(<"$owner_file")
  fi

  if [[ $prev_owner != "$desired_owner" ]]; then
    log "Adjusting data ownership to $desired_owner..."
    chown "$desired_owner" "$DATA_DIR" 2>/dev/null || true
    for d in "$SERVER_DIR" "$BACKUP_DIR" "$PREFIX_DIR" "$STATE_DIR"; do
      chown -R "$desired_owner" "$d"
    done
    for d in "$MODS_DIR" "$CONFIG_DIR"; do
      chown -R "$desired_owner" "$d" 2>/dev/null || warn "Could not chown $d (mounted read-only?)"
    done
    if [[ -d /opt/steamcmd ]]; then
      chown -R "$desired_owner" /opt/steamcmd
    fi
    printf '%s\n' "$desired_owner" > "$owner_file"
    chown "$desired_owner" "$owner_file"
  else
    # Ensure top-level working dirs remain owned even on new empty mounts
    for d in "$DATA_DIR" "$SERVER_DIR" "$BACKUP_DIR" "$PREFIX_DIR" "$STATE_DIR" "$HOME" "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_CACHE_HOME" "$XDG_STATE_HOME"; do
      cur_uid=$(stat -c '%u:%g' "$d" 2>/dev/null || echo "")
      if [[ $cur_uid != "$desired_owner" ]]; then
        chown "$desired_owner" "$d"
      fi
    done
    if [[ -d /opt/steamcmd ]]; then
      cur_steam=$(stat -c '%u:%g' /opt/steamcmd 2>/dev/null || echo "")
      if [[ $cur_steam != "$desired_owner" ]]; then
        chown -R "$desired_owner" /opt/steamcmd
      fi
    fi
  fi

  if [[ -c /dev/ntsync ]]; then
    if ! gosu "$desired_owner" test -r /dev/ntsync -a -w /dev/ntsync; then
      warn "/dev/ntsync exists but is not read/write for $desired_owner; consider checking host device permissions or group"
    fi
  fi

  if [[ $# -gt 0 ]]; then
    exec gosu "$desired_owner" "$@"
  fi
  exec gosu "$desired_owner" python3 -u -m kiln_docker.manager
else
  log "Container started non-root as $(id -u):$(id -g); skipping gosu privilege drop"
  mkdir -p \
    "$SERVER_DIR" "$BACKUP_DIR" "$PREFIX_DIR" "$STATE_DIR" \
    "$HOME" "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_CACHE_HOME" "$XDG_STATE_HOME"
  if [[ $# -gt 0 ]]; then
    exec "$@"
  fi
  exec python3 -u -m kiln_docker.manager
fi
