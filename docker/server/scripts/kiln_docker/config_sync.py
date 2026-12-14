# SPDX-License-Identifier: MIT
"""Configuration synchronization: enshrouded_server.json, /data/config, and kilnctl instance config."""

from __future__ import annotations

import copy
import json
import os
import re
import secrets
import shutil
import stat
from pathlib import Path
from typing import Any

from .common import (
    copy_tree_no_links,
    data_dirs,
    env_bool,
    env_int,
    env_str,
    log_info,
    log_warn,
    read_json_optional,
    refuse_symlinks_tree,
    safe_rel_path,
    sha256_file,
    write_json_atomic,
    write_text_atomic,
)

INSTANCE_NAME_RE = re.compile(r"^[a-z0-9][a-z0-9_-]{0,47}$")
PASSWORD_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
DEFAULT_INSTANCE_NAME = "enshrouded"
DEFAULT_WINE_SPEC_FILE = Path("/opt/kiln/wine-spec")
DEFAULT_STEAMCMD_PATH = "/opt/steamcmd/steamcmd.sh"

MINUTE_SETTINGS = {"dayTimeDuration", "nightTimeDuration", "fromHungerToStarving"}
DEFAULT_GROUPS = [
    ("Admin", True, True, True, True, True),
    ("Friend", False, True, True, True, False),
    ("Guest", False, False, True, False, False),
    ("Visitor", False, False, False, False, False),
]


def random_password(length: int = 16) -> str:
    return "".join(secrets.choice(PASSWORD_ALPHABET) for _ in range(length))


def default_user_groups() -> list[dict[str, Any]]:
    groups = []
    for name, kick, inv, world, base, extend in DEFAULT_GROUPS:
        groups.append(
            {
                "name": name,
                "password": random_password(16),
                "canKickBan": kick,
                "canAccessInventories": inv,
                "canEditWorld": world,
                "canEditBase": base,
                "canExtendBase": extend,
                "reservedSlots": 0,
            }
        )
    return groups


def default_server_config(name: str = "Kiln Enshrouded Server", query_port: int = 15637) -> dict[str, Any]:
    return {
        "name": name,
        "saveDirectory": "./savegame",
        "logDirectory": "./logs",
        "ip": "0.0.0.0",
        "queryPort": query_port,
        "slotCount": 16,
        "tags": [],
        "voiceChatMode": "Proximity",
        "enableVoiceChat": False,
        "enableTextChat": False,
        "gameSettingsPreset": "Default",
        "userGroups": default_user_groups(),
        "bannedAccounts": [],
    }


def _snake_to_camel(key: str) -> str:
    parts = [p for p in key.lower().split("_") if p]
    if not parts:
        return ""
    return parts[0] + "".join(p.capitalize() for p in parts[1:])


def _parse_scalar(raw: str) -> Any:
    val = raw.strip()
    low = val.lower()
    if low == "true":
        return True
    if low == "false":
        return False
    if re.fullmatch(r"-?\d+", val):
        return int(val)
    if re.fullmatch(r"-?\d+\.\d+", val):
        return float(val)
    return val


def _parse_list_or_json(raw: str) -> list[str]:
    stripped = raw.strip()
    if stripped.startswith("["):
        parsed = json.loads(stripped)
        if not isinstance(parsed, list):
            raise ValueError("expected JSON list")
        return [str(x) for x in parsed]
    if not stripped:
        return []
    return [item.strip() for item in stripped.split(",") if item.strip()]


def _collect_game_settings_overrides(environ: dict[str, str]) -> dict[str, Any]:
    overrides: dict[str, Any] = {}
    json_raw = environ.get("GAME_SETTINGS_JSON")
    if json_raw and json_raw.strip():
        parsed = json.loads(json_raw)
        if not isinstance(parsed, dict):
            raise ValueError("GAME_SETTINGS_JSON must be a JSON object")
        overrides.update(parsed)

    for key, raw_val in sorted(environ.items()):
        if not key.startswith("GAME_SETTINGS_"):
            continue
        if key in ("GAME_SETTINGS_PRESET", "GAME_SETTINGS_JSON"):
            continue
        if not raw_val.strip():
            continue
        suffix = key[len("GAME_SETTINGS_"):]
        if suffix.endswith("_MINUTES"):
            base_camel = _snake_to_camel(suffix[:-len("_MINUTES")])
            minutes = float(raw_val.strip())
            overrides[base_camel] = int(round(minutes * 60_000_000_000))
        else:
            camel = _snake_to_camel(suffix)
            overrides[camel] = _parse_scalar(raw_val)
    return overrides


def _apply_group_passwords(groups: list[dict[str, Any]], environ: dict[str, str]) -> list[dict[str, Any]]:
    result = copy.deepcopy(groups) if groups else default_user_groups()
    by_lower = {str(g.get("name", "")).strip().lower(): g for g in result if isinstance(g, dict)}

    if "SERVER_PASSWORD" in environ:
        target_names = [
            x.strip().lower()
            for x in environ.get("SERVER_PASSWORD_GROUPS", "Friend").split(",")
            if x.strip()
        ]
        for gname in target_names:
            if gname in by_lower:
                by_lower[gname]["password"] = environ["SERVER_PASSWORD"]

    per_group_vars = {
        "admin": "SERVER_ADMIN_PASSWORD",
        "friend": "SERVER_FRIEND_PASSWORD",
        "guest": "SERVER_GUEST_PASSWORD",
        "visitor": "SERVER_VISITOR_PASSWORD",
    }
    for gname, var in per_group_vars.items():
        if var in environ and gname in by_lower:
            by_lower[gname]["password"] = environ[var]
    return result


def apply_env_to_server_config(
    base: dict[str, Any],
    environ: dict[str, str] | None = None,
    apply_defaults: bool = False,
) -> dict[str, Any]:
    """Apply server config environment variables onto base config."""
    env = os.environ if environ is None else environ
    cfg = copy.deepcopy(base)

    def has(k: str) -> bool:
        return k in env and env[k].strip() != ""

    if has("SERVER_NAME"):
        cfg["name"] = env["SERVER_NAME"].strip()
    elif apply_defaults and not cfg.get("name"):
        cfg["name"] = "Kiln Enshrouded Server"

    if has("SERVER_IP"):
        cfg["ip"] = env["SERVER_IP"].strip()
    elif apply_defaults:
        cfg["ip"] = cfg.get("ip") or "0.0.0.0"

    if has("QUERY_PORT"):
        cfg["queryPort"] = env_int("QUERY_PORT", 15637, env, minimum=1024, maximum=65535)
    elif apply_defaults:
        cfg["queryPort"] = int(cfg.get("queryPort") or 15637)

    slot_var = "SERVER_SLOT_COUNT" if has("SERVER_SLOT_COUNT") else ("MAX_PLAYERS" if has("MAX_PLAYERS") else ("SERVER_SLOTS" if has("SERVER_SLOTS") else ""))
    if slot_var:
        cfg["slotCount"] = env_int(slot_var, 16, env, minimum=1, maximum=128)
    elif apply_defaults:
        cfg["slotCount"] = int(cfg.get("slotCount") or 16)

    if has("SAVE_DIRECTORY"):
        cfg["saveDirectory"] = env["SAVE_DIRECTORY"].strip()
    elif apply_defaults:
        cfg["saveDirectory"] = cfg.get("saveDirectory") or "./savegame"

    if has("LOG_DIRECTORY"):
        cfg["logDirectory"] = env["LOG_DIRECTORY"].strip()
    elif apply_defaults:
        cfg["logDirectory"] = cfg.get("logDirectory") or "./logs"

    if "SERVER_TAGS" in env:
        cfg["tags"] = _parse_list_or_json(env["SERVER_TAGS"])
    elif apply_defaults and "tags" not in cfg:
        cfg["tags"] = []

    if has("VOICE_CHAT_MODE"):
        cfg["voiceChatMode"] = env["VOICE_CHAT_MODE"].strip()
    elif apply_defaults and "voiceChatMode" not in cfg:
        cfg["voiceChatMode"] = "Proximity"

    if has("ENABLE_VOICE_CHAT"):
        cfg["enableVoiceChat"] = env_bool("ENABLE_VOICE_CHAT", False, env)
    elif apply_defaults and "enableVoiceChat" not in cfg:
        cfg["enableVoiceChat"] = False

    if has("ENABLE_TEXT_CHAT"):
        cfg["enableTextChat"] = env_bool("ENABLE_TEXT_CHAT", False, env)
    elif apply_defaults and "enableTextChat" not in cfg:
        cfg["enableTextChat"] = False

    if "BANNED_ACCOUNTS" in env:
        cfg["bannedAccounts"] = _parse_list_or_json(env["BANNED_ACCOUNTS"])
    elif apply_defaults and "bannedAccounts" not in cfg:
        cfg["bannedAccounts"] = []

    if has("USER_GROUPS"):
        parsed_groups = json.loads(env["USER_GROUPS"])
        if not isinstance(parsed_groups, list):
            raise ValueError("USER_GROUPS must be a JSON array")
        cfg["userGroups"] = parsed_groups
    else:
        existing_groups = cfg.get("userGroups") if isinstance(cfg.get("userGroups"), list) else default_user_groups()
        cfg["userGroups"] = _apply_group_passwords(existing_groups, env)

    gs_overrides = _collect_game_settings_overrides(env)
    if gs_overrides:
        cur_gs = cfg.get("gameSettings") if isinstance(cfg.get("gameSettings"), dict) else {}
        cur_gs.update(gs_overrides)
        cfg["gameSettings"] = cur_gs
        if has("GAME_SETTINGS_PRESET"):
            cfg["gameSettingsPreset"] = env["GAME_SETTINGS_PRESET"].strip()
        else:
            cfg["gameSettingsPreset"] = "Custom"
    elif has("GAME_SETTINGS_PRESET"):
        cfg["gameSettingsPreset"] = env["GAME_SETTINGS_PRESET"].strip()
    elif apply_defaults and "gameSettingsPreset" not in cfg:
        cfg["gameSettingsPreset"] = "Default"

    return cfg


def deep_merge(base: dict[str, Any], overlay: dict[str, Any]) -> dict[str, Any]:
    out = copy.deepcopy(base)
    for k, v in overlay.items():
        if isinstance(v, dict) and isinstance(out.get(k), dict):
            out[k] = deep_merge(out[k], v)
        else:
            out[k] = copy.deepcopy(v)
    return out


def _validate_server_config_obj(cfg: Any, path_desc: str) -> dict[str, Any]:
    if not isinstance(cfg, dict):
        raise ValueError(f"{path_desc}: enshrouded_server.json must be a JSON object")
    port = cfg.get("queryPort")
    if not isinstance(port, int) or isinstance(port, bool) or not (1024 <= port <= 65535):
        raise ValueError(f"{path_desc}: queryPort must be an integer between 1024 and 65535, got {port!r}")
    return cfg


def sync_enshrouded_server_json(
    server_dir: Path,
    config_dir: Path,
    state_dir: Path,
    environ: dict[str, str] | None = None,
) -> dict[str, Any]:
    """Reconcile enshrouded_server.json according to SERVER_CONFIG_MODE (merge|env|file)."""
    env = os.environ if environ is None else environ
    mode = env_str("SERVER_CONFIG_MODE", "merge", env).strip().lower()
    if mode not in ("merge", "env", "file"):
        raise ValueError(f"SERVER_CONFIG_MODE must be 'merge', 'env', or 'file', got {mode!r}")

    server_json_path = server_dir / "enshrouded_server.json"
    user_json_path = config_dir / "enshrouded_server.json"
    state_file = state_dir / "server-config-state.json"

    existing_server = read_json_optional(server_json_path)
    if existing_server is not None:
        _validate_server_config_obj(existing_server, str(server_json_path))

    existing_user = read_json_optional(user_json_path)
    if existing_user is not None:
        _validate_server_config_obj(existing_user, str(user_json_path))

    state = read_json_optional(state_file) or {}
    query_port_default = env_int("QUERY_PORT", 15637, env, minimum=1024, maximum=65535)
    server_name_default = env_str("SERVER_NAME", "Kiln Enshrouded Server", env).strip() or "Kiln Enshrouded Server"

    if mode == "file":
        if existing_user is not None:
            result = copy.deepcopy(existing_user)
            if existing_server != result:
                write_json_atomic(server_json_path, result)
                log_info(f"Synced {user_json_path} -> {server_json_path} (mode=file)")
        elif existing_server is not None:
            result = copy.deepcopy(existing_server)
            log_info(f"Using existing {server_json_path} (mode=file, {user_json_path} not present)")
        else:
            result = default_server_config(server_name_default, query_port_default)
            write_json_atomic(server_json_path, result)
            try:
                write_json_atomic(user_json_path, result)
            except OSError as exc:
                log_warn(f"Could not write initial {user_json_path}: {exc}")
            log_info(f"Generated initial {server_json_path} (mode=file)")
        return result

    if mode == "env":
        if existing_server is not None:
            base = copy.deepcopy(existing_server)
        else:
            base = default_server_config(server_name_default, query_port_default)
        result = apply_env_to_server_config(base, env, apply_defaults=True)
        _validate_server_config_obj(result, "enshrouded_server.json")
        if existing_server != result:
            write_json_atomic(server_json_path, result)
            log_info(f"Updated {server_json_path} (mode=env)")
        return result

    # mode == "merge":
    # Base starts from existing server json (preserves game-generated gameSettings & Kilnwarden edits),
    # or defaults. If /data/config/enshrouded_server.json exists and changed since last applied (or no
    # server json exists yet), merge it onto base, then apply explicit environment overrides.
    base = copy.deepcopy(existing_server) if existing_server is not None else default_server_config(server_name_default, query_port_default)
    user_sha = sha256_file(user_json_path) if user_json_path.is_file() else None
    if existing_user is not None:
        if existing_server is None or user_sha != state.get("lastUserConfigSha256"):
            base = deep_merge(base, existing_user)
            log_info(f"Applied {user_json_path} into {server_json_path} (mode=merge)")
    result = apply_env_to_server_config(base, env, apply_defaults=(existing_server is None and existing_user is None))
    _validate_server_config_obj(result, "enshrouded_server.json")
    if existing_server != result:
        write_json_atomic(server_json_path, result)
        log_info(f"Updated {server_json_path} (mode=merge)")
    if user_sha is not None or state.get("lastUserConfigSha256") is not None:
        write_json_atomic(state_file, {"lastUserConfigSha256": user_sha})
    return result


def config_dest(rel_src: str) -> str:
    """Where a /data/config file goes in the server folder (`sync_config_directory`'s mapping)."""
    if rel_src in ("kiln.json", "kiln/kiln.json"):
        rel_dst = "kiln/kiln.json"
    elif rel_src.startswith("kiln/"):
        rel_dst = rel_src
    elif rel_src.startswith("kilnwarden/"):
        rel_dst = f"kiln/data/{rel_src}"
    else:
        rel_dst = f"kiln/config/{rel_src}"
    return safe_rel_path(rel_dst)


def config_sources(rel_dst: str) -> list[str]:
    """The /data/config files that `config_dest` maps onto `rel_dst` (the sync's later one wins: sorted walk order)."""
    cands: list[str] = []
    if rel_dst == "kiln/kiln.json":
        cands = ["kiln.json", "kiln/kiln.json"]
    elif rel_dst.startswith("kiln/config/"):
        cands = [rel_dst[len("kiln/config/"):], rel_dst]
    elif rel_dst.startswith("kiln/data/kilnwarden/"):
        cands = [rel_dst[len("kiln/data/"):], rel_dst]
    elif rel_dst.startswith("kiln/"):
        cands = [rel_dst]
    out = []
    for c in cands:
        try:
            if c != "enshrouded_server.json" and config_dest(safe_rel_path(c)) == rel_dst:
                out.append(c)
        except ValueError:
            continue
    return out


def sync_config_directory(server_dir: Path, config_dir: Path, state_dir: Path) -> list[str]:
    """Sync custom config files from /data/config/ into /data/server/kiln/ safely."""
    manifest_path = state_dir / "config-sync-manifest.json"
    prev_manifest = read_json_optional(manifest_path) or {}
    prev_files: dict[str, str] = prev_manifest.get("files", {}) if isinstance(prev_manifest, dict) else {}

    if not config_dir.exists():
        # Remove previously managed files if /data/config disappeared, except kiln.json
        for rel_dst in sorted(prev_files.values(), reverse=True):
            if rel_dst == "kiln/kiln.json":
                continue
            dst = server_dir / rel_dst
            if dst.is_file():
                dst.unlink()
        if prev_files:
            write_json_atomic(manifest_path, {"format": 1, "files": {}})
        return []

    refuse_symlinks_tree(config_dir)
    new_files: dict[str, str] = {}
    synced: list[str] = []

    for dirpath, dirnames, filenames in os.walk(config_dir, followlinks=False):
        dirnames[:] = sorted(d for d in dirnames if not d.startswith("."))
        rel_dir = Path(dirpath).relative_to(config_dir)
        for fname in sorted(filenames):
            if fname.startswith(".") or fname in ("Thumbs.db", "desktop.ini"):
                continue
            rel_src = (rel_dir / fname).as_posix()
            safe_rel_path(rel_src)
            if rel_src == "enshrouded_server.json":
                continue

            rel_dst = config_dest(rel_src)
            src_file = Path(dirpath) / fname
            dst_file = server_dir / rel_dst
            dst_file.parent.mkdir(parents=True, exist_ok=True)
            src_bytes = src_file.read_bytes()
            if not dst_file.is_file() or dst_file.read_bytes() != src_bytes:
                shutil.copy2(src_file, dst_file)
                synced.append(rel_dst)
            new_files[rel_src] = rel_dst

    # Clean up files removed from /data/config/ (never delete kiln/kiln.json or kiln/data/ saves)
    kept_dsts = set(new_files.values())
    for old_src, old_dst in prev_files.items():
        if old_dst in kept_dsts:
            continue
        if old_dst == "kiln/kiln.json" or old_dst.startswith("kiln/data/worlds"):
            continue
        target = server_dir / old_dst
        if target.is_file():
            target.unlink()
            log_info(f"Removed config {old_dst} (deleted from {config_dir / old_src})")

    write_json_atomic(manifest_path, {"format": 1, "files": new_files})
    return synced


def check_ntsync_available(dev_path: Path = Path("/dev/ntsync")) -> bool:
    try:
        st = dev_path.stat()
    except OSError:
        return False
    if not stat.S_ISCHR(st.st_mode):
        return False
    try:
        fd = os.open(str(dev_path), os.O_RDWR)
    except OSError:
        return False
    os.close(fd)
    return True


def resolve_wine_spec(environ: dict[str, str] | None = None, spec_file: Path = DEFAULT_WINE_SPEC_FILE) -> str:
    env = os.environ if environ is None else environ
    explicit = env_str("WINE_SPEC", "", env).strip()
    if explicit:
        return explicit
    if spec_file.is_file():
        val = spec_file.read_text(encoding="utf-8").strip()
        if val:
            return val
    return "ge"


def get_instance_name(environ: dict[str, str] | None = None) -> str:
    env = os.environ if environ is None else environ
    name = env_str("KILN_INSTANCE_NAME", DEFAULT_INSTANCE_NAME, env).strip()
    if not INSTANCE_NAME_RE.fullmatch(name):
        raise ValueError(f"KILN_INSTANCE_NAME {name!r} must match [a-z0-9][a-z0-9_-]{{0,47}}")
    return name


def instance_toml_path(environ: dict[str, str] | None = None) -> Path:
    env = os.environ if environ is None else environ
    xdg_cfg = Path(env.get("XDG_CONFIG_HOME") or (data_dirs(env)["state"] / "xdg" / "config"))
    return xdg_cfg / "kiln" / "instances" / f"{get_instance_name(env)}.toml"


def _toml_str(val: str) -> str:
    return json.dumps(val)


def write_kilnctl_instance(
    query_port: int,
    environ: dict[str, str] | None = None,
    ntsync_dev: Path = Path("/dev/ntsync"),
    wine_spec_file: Path = DEFAULT_WINE_SPEC_FILE,
) -> Path:
    """Write ~/.config/kiln/instances/<name>.toml cleanly for kilnctl."""
    env = os.environ if environ is None else environ
    dirs = data_dirs(env)
    path = instance_toml_path(env)

    wine = resolve_wine_spec(env, wine_spec_file)
    stop_timeout = env_int("STOP_TIMEOUT", 90, env, minimum=10, maximum=900)
    ntsync_mode = env_str("REQUIRE_NTSYNC", "auto", env).strip().lower()
    if ntsync_mode == "auto":
        require_ntsync = check_ntsync_available(ntsync_dev)
        if require_ntsync:
            log_info("ntsync detected and writable (/dev/ntsync); enabling require_ntsync = true")
        else:
            log_warn("ntsync unavailable (/dev/ntsync not present or not RW); setting require_ntsync = false")
    elif ntsync_mode in ("true", "1", "yes", "on"):
        require_ntsync = True
    elif ntsync_mode in ("false", "0", "no", "off"):
        require_ntsync = False
    else:
        raise ValueError(f"REQUIRE_NTSYNC must be auto, true, or false, got {ntsync_mode!r}")

    raw_policy = env_str("KILN_POLICY", "", env).strip().lower()
    if raw_policy:
        policy = raw_policy
    elif env_bool("ALLOW_UNVERIFIED_GAME_BUILD", False, env):
        policy = "any"
    else:
        policy = "ask"
    if policy not in ("ask", "verified-only", "any"):
        raise ValueError(f"KILN_POLICY must be ask, verified-only, or any, got {policy!r}")
    samples = env_bool("KILN_SAMPLES", False, env)
    kiln_enable = env_bool("KILN_ENABLE", True, env)
    steamcmd_path = env_str("STEAMCMD_PATH", DEFAULT_STEAMCMD_PATH, env).strip() or DEFAULT_STEAMCMD_PATH
    wine_debug = env_str("WINEDEBUG", "-all", env).strip() or "-all"

    lines = [
        f"dir = {_toml_str(str(dirs['server']))}",
        f"prefix = {_toml_str(str(dirs['prefix']))}",
        f"wine = {_toml_str(wine)}",
        f"query_port = {query_port}",
        f"backup_dir = {_toml_str(str(dirs['backups']))}",
        f"require_ntsync = {'true' if require_ntsync else 'false'}",
        f"stop_timeout = {stop_timeout}",
    ]
    if Path(steamcmd_path).is_absolute():
        lines.append(f"steamcmd = {_toml_str(steamcmd_path)}")

    lines.extend([
        "",
        "[kiln]",
        f"policy = {_toml_str(policy)}",
        "policy_explicit = true",
        f"samples = {'true' if samples else 'false'}",
        "",
        "[env]",
        f"WINEDEBUG = {_toml_str(wine_debug)}",
        'PROTON_DISABLE_LSTEAMCLIENT = "1"',
    ])
    if not kiln_enable:
        lines.append('KILN_DISABLE = "1"')

    write_text_atomic(path, "\n".join(lines) + "\n")
    return path


# ---------------------------------------------------------------------------------------------------------------
# The control port's settings and config files (control-port.md section 8)

ORIGIN_CONFIG = "config"
ORIGIN_SERVER = "server"
WHY_READ_ONLY = "host-folder-read-only"


def _config_writable(config_dir: Path) -> bool:
    from .mods_sync import probe_writable

    return probe_writable(config_dir)


def _walk_order(rel_src: str) -> tuple[tuple[int, str], ...]:
    """`sync_config_directory`'s order: a sorted top-down walk, a folder's own files before its subfolders."""
    parts = rel_src.split("/")
    return tuple((1, d) for d in parts[:-1]) + ((0, parts[-1]),)


def config_owner(
    server_dir: Path,
    config_dir: Path,
    state_dir: Path,
    file: str,
    environ: dict[str, str] | None = None,
) -> dict[str, Any]:
    """`config_owner {file}` (`file` relative to the server folder: `kiln/config/x.json`, `kiln/kiln.json`,
    `enshrouded_server.json`) -> `{origin, src, srcRel, writable, why, exists}`.

    `config`: /data/config holds the file the sync copies over it at every start, so a write must go to `src` as well
    (the same bytes), or the next start brings the old one back; `writable` is false while /data/config is read-only.
    `server`: only the server's copy exists; a write there sticks. `enshrouded_server.json` is `config` in `file` mode
    (/data/config/enshrouded_server.json is authoritative), else `server` (its environment keys: `settings_locks`)."""
    env = os.environ if environ is None else environ
    rel = safe_rel_path(file)
    out: dict[str, Any] = {"file": rel, "exists": (server_dir / rel).is_file(), "src": None, "srcRel": None}
    src_rel: str | None = None
    if rel == "enshrouded_server.json":
        if env_str("SERVER_CONFIG_MODE", "merge", env).strip().lower() == "file":
            src_rel = "enshrouded_server.json"
    else:
        doc = read_json_optional(state_dir / "config-sync-manifest.json") or {}
        files = doc.get("files", {}) if isinstance(doc, dict) else {}
        mapped = sorted(s for s, d in files.items() if d == rel) if isinstance(files, dict) else []
        present = [s for s in config_sources(rel) if (config_dir / s).is_file()]
        # the sync walks /data/config (files before subfolders) and the last copy wins: name that one
        cands = sorted(set(mapped) | set(present), key=_walk_order)
        src_rel = next((s for s in reversed(cands) if (config_dir / s).is_file()), cands[-1] if cands else None)
    if src_rel is None:
        return {**out, "origin": ORIGIN_SERVER, "writable": True, "why": None}
    writable = _config_writable(config_dir)
    return {
        **out,
        "origin": ORIGIN_CONFIG,
        "src": str(config_dir / src_rel),
        "srcRel": src_rel,
        "writable": writable,
        "why": None if writable else WHY_READ_ONLY,
    }


_SETTINGS_ENV_KEYS = (
    ("SERVER_NAME", "name"),
    ("SERVER_IP", "ip"),
    ("QUERY_PORT", "queryPort"),
    ("SAVE_DIRECTORY", "saveDirectory"),
    ("LOG_DIRECTORY", "logDirectory"),
    ("VOICE_CHAT_MODE", "voiceChatMode"),
    ("ENABLE_VOICE_CHAT", "enableVoiceChat"),
    ("ENABLE_TEXT_CHAT", "enableTextChat"),
)


def settings_locks(server_dir: Path, environ: dict[str, str] | None = None) -> dict[str, Any]:
    """`settings_locks` -> `{mode, locked}`: the keys of enshrouded_server.json the environment sets, which win at every
    start (`merge` and `env` mode), as dotted paths (`gameSettings.playerHealthFactor`, `userGroups.1.password`).
    `file` mode locks nothing: /data/config/enshrouded_server.json is the file (`config_owner`)."""
    env = os.environ if environ is None else environ
    mode = env_str("SERVER_CONFIG_MODE", "merge", env).strip().lower()
    if mode == "file":
        return {"mode": mode, "locked": []}

    def has(k: str) -> bool:
        return k in env and env[k].strip() != ""

    locked: list[str] = []

    def lock(path: str) -> None:
        if path not in locked:
            locked.append(path)

    for var, path in _SETTINGS_ENV_KEYS:
        if has(var):
            lock(path)
    if has("SERVER_SLOT_COUNT") or has("MAX_PLAYERS") or has("SERVER_SLOTS"):
        lock("slotCount")
    if "SERVER_TAGS" in env:
        lock("tags")
    if "BANNED_ACCOUNTS" in env:
        lock("bannedAccounts")
    if has("USER_GROUPS"):
        lock("userGroups")
    else:
        current = read_json_optional(server_dir / "enshrouded_server.json") if (server_dir / "enshrouded_server.json").is_file() else None
        groups = current.get("userGroups") if isinstance(current, dict) else None
        if not isinstance(groups, list):
            groups = default_user_groups()
        index = {}
        for i, g in enumerate(groups):
            if isinstance(g, dict):
                index.setdefault(str(g.get("name", "")).strip().lower(), i)
        targets: list[str] = []
        if "SERVER_PASSWORD" in env:
            targets += [x.strip().lower() for x in env.get("SERVER_PASSWORD_GROUPS", "Friend").split(",") if x.strip()]
        for gname, var in (("admin", "SERVER_ADMIN_PASSWORD"), ("friend", "SERVER_FRIEND_PASSWORD"),
                           ("guest", "SERVER_GUEST_PASSWORD"), ("visitor", "SERVER_VISITOR_PASSWORD")):
            if var in env:
                targets.append(gname)
        for gname in targets:
            if gname in index:
                lock(f"userGroups.{index[gname]}.password")
    try:
        overrides = _collect_game_settings_overrides(env)
    except ValueError:
        overrides = {}
    for key in overrides:
        lock(f"gameSettings.{key}")
    if overrides or has("GAME_SETTINGS_PRESET"):
        lock("gameSettingsPreset")
    return {"mode": mode, "locked": locked}
