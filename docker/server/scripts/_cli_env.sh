# SPDX-License-Identifier: MIT
# Shared shell environment + privilege-drop helper for CLI wrappers (docker exec).

PUID="${PUID:-1000}"
PGID="${PGID:-1000}"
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

exec_as_kiln() {
  if [[ $(id -u) -eq 0 ]]; then
    local puid="${PUID:-}" pgid="${PGID:-}" id_var
    for id_var in puid pgid; do
      if ! [[ ${!id_var} =~ ^0*([0-9]{1,10})$ ]] || (( 10#${BASH_REMATCH[1]} < 1 || 10#${BASH_REMATCH[1]} > 2147483647 )); then
        echo "Refusing to run as root or invalid ID (PUID=$PUID PGID=$PGID)" >&2
        exit 1
      fi
      printf -v "$id_var" '%d' "$((10#${BASH_REMATCH[1]}))"
    done
    exec gosu "${puid}:${pgid}" "$@"
  fi
  exec "$@"
}
