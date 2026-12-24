# SPDX-License-Identifier: MIT
"""Coordinated Kiln + Enshrouded updater with build-support gating."""

from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import tempfile
import zipfile
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from .backup import create_backup, read_installed_kiln_version, read_steam_build_id
from .common import (
    compare_semver,
    data_dirs,
    env_bool,
    env_int,
    env_str,
    http_download_file,
    http_get_json,
    http_get_bytes,
    log_error,
    log_info,
    log_warn,
    now_utc_iso,
    parse_semver,
    read_json_optional,
    safe_rel_path,
    sha256_file,
    version_in_range,
    write_json_atomic,
)
from .config_sync import (
    get_instance_name,
    instance_toml_path,
    sync_enshrouded_server_json,
    write_kilnctl_instance,
)
from .mods_sync import inspect_zip_entries

FEED_URL = "https://frostdev.io/kiln/status/feed.json"
UPDATES_MANIFEST_TMPL = "https://frostdev.io/kiln/updates/{channel}/latest.json"
DOWNLOADS_BASE_URL = "https://frostdev.io/kiln/downloads"
PACKS_INDEX_URL = "https://frostdev.io/kiln/downloads/packs/index.json"

BAKED_BUNDLE_DIR = Path("/opt/kiln/bundle")
BAKED_KILNCTL = Path("/opt/kiln/bin/kilnctl")
BAKED_VERSION_FILE = Path("/opt/kiln/version")

_OUTDATED_IMAGE_WARNED: set[str] = set()
_BETA_BUILD_RE = re.compile(r"\+beta\.(\d+)$")

ANSI_RE = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")
STEAM_SUCCESS_RE = re.compile(r"Success!\s+App\s+'2278520'")


@dataclass
class UpdatePlan:
    has_game: bool
    local_game_build: str | None
    remote_game_build: str | None
    installed_kiln_version: str | None
    target_kiln_version: str | None
    target_kiln_folder: str | None
    kiln_needs_update: bool
    game_needs_update: bool
    game_build_supported: bool
    game_update_action: str  # "none" | "fresh_install" | "update" | "held" | "forced" | "offline_skip"
    hold_enabled: bool
    allow_unverified: bool
    supported_builds: set[str] = field(default_factory=set)
    notes: list[str] = field(default_factory=list)


def _is_nonempty_exec(path: Path) -> bool:
    try:
        return path.is_file() and path.stat().st_size > 0 and os.access(path, os.X_OK)
    except OSError:
        return False


def resolve_kilnctl_bin(state_dir: Path) -> str:
    staged = state_dir / "kiln" / "bin" / "kilnctl"
    if _is_nonempty_exec(staged):
        return str(staged)
    return str(BAKED_KILNCTL)


def read_baked_kiln_version(version_file: Path | None = None) -> str | None:
    path = BAKED_VERSION_FILE if version_file is None else version_file
    if not path.is_file():
        return None
    try:
        raw = path.read_text(encoding="utf-8", errors="replace").strip()
    except OSError:
        return None
    return _normalize_release_version(raw) if raw else None


def _is_newer_kiln_release(candidate: str, baked: str) -> bool:
    norm_cand = _normalize_release_version(candidate)
    norm_baked = _normalize_release_version(baked)
    if parse_semver(norm_cand) is None or parse_semver(norm_baked) is None:
        return False
    cmp_core = compare_semver(norm_cand, norm_baked)
    if cmp_core != 0:
        return cmp_core > 0
    m_cand = _BETA_BUILD_RE.search(norm_cand)
    m_baked = _BETA_BUILD_RE.search(norm_baked)
    if m_cand and m_baked:
        return int(m_cand.group(1)) > int(m_baked.group(1))
    return False


def retire_stale_staged_kilnctl(
    state_dir: Path,
    environ: dict[str, str] | None = None,
) -> bool:
    """Retire an auto-updated staged kilnctl that is equal to or older than the image's baked Kiln version.

    Leaves hand-placed binaries/stubs (no staged-release.json), explicitly pinned KILN_VERSION installs,
    and newer staged binaries (when rolling back to an older image) untouched.
    """
    env = os.environ if environ is None else environ
    requested_ver = env_str("KILN_VERSION", "latest", env).strip() or "latest"
    if requested_ver.lower() != "latest":
        return False
    baked = read_baked_kiln_version()
    if not baked or parse_semver(baked) is None or not _is_nonempty_exec(BAKED_KILNCTL):
        return False
    staged_meta_path = state_dir / "kiln" / "staged-release.json"
    staged_meta = read_json_optional(staged_meta_path)
    if not isinstance(staged_meta, dict) or not staged_meta.get("folder"):
        return False
    staged_ver = _normalize_release_version(str(staged_meta["folder"]))
    if parse_semver(staged_ver) is None or _is_newer_kiln_release(staged_ver, baked):
        return False
    (state_dir / "kiln" / "bin" / "kilnctl").unlink(missing_ok=True)
    staged_meta_path.unlink(missing_ok=True)
    return True


def reset_outdated_image_warning() -> None:
    _OUTDATED_IMAGE_WARNED.clear()


def warn_if_image_outdated(
    installed_version: str | None = None,
    target_version: str | None = None,
    version_file: Path | None = None,
) -> bool:
    """Warn once per process when the baked Docker image is older than the installed or target Kiln release."""
    baked = read_baked_kiln_version(version_file)
    if not baked or baked in _OUTDATED_IMAGE_WARNED:
        return False

    newer: str | None = None
    source = "installed"
    if installed_version and _is_newer_kiln_release(installed_version, baked):
        newer = installed_version.split("+", 1)[0] if not _BETA_BUILD_RE.search(_normalize_release_version(installed_version)) else _normalize_release_version(installed_version)
    if target_version and _is_newer_kiln_release(target_version, baked):
        norm_target = _normalize_release_version(target_version)
        if newer is None or _is_newer_kiln_release(norm_target, newer):
            newer = norm_target
            source = "latest"

    if newer is None:
        return False

    _OUTDATED_IMAGE_WARNED.add(baked)
    if source == "installed":
        detail = f"server is on Kiln {newer}"
    else:
        detail = f"latest Kiln is {newer}"
    log_warn(
        f"Docker image is outdated (built with Kiln {baked}, {detail}). "
        "Auto-updates update Kiln and kilnctl, not the image's Wine or container scripts; "
        "pull the latest image and recreate the container when convenient."
    )
    return True


def _strip_ansi(text: str) -> str:
    return ANSI_RE.sub("", text).replace("\r", "")


def _tokenize_vdf(text: str) -> list[str]:
    tokens: list[str] = []
    i = 0
    n = len(text)
    while i < n:
        ch = text[i]
        if ch in " \t\r\n":
            i += 1
        elif ch in "{}":
            tokens.append(ch)
            i += 1
        elif ch == "/" and i + 1 < n and text[i + 1] == "/":
            nl = text.find("\n", i)
            i = n if nl < 0 else nl + 1
        elif ch == '"':
            i += 1
            buf: list[str] = []
            while i < n:
                c = text[i]
                if c == "\\" and i + 1 < n:
                    buf.append(text[i + 1])
                    i += 2
                elif c == '"':
                    i += 1
                    break
                else:
                    buf.append(c)
                    i += 1
            tokens.append("".join(buf))
        else:
            start = i
            while i < n and text[i] not in ' \t\r\n{}"':
                i += 1
            tokens.append(text[start:i])
    return tokens


def _parse_vdf_block(tokens: list[str], idx: int) -> tuple[dict[str, Any], int]:
    obj: dict[str, Any] = {}
    n = len(tokens)
    while idx < n:
        tok = tokens[idx]
        if tok == "}":
            return obj, idx + 1
        if idx + 1 >= n:
            break
        key = tok
        nxt = tokens[idx + 1]
        if nxt == "{":
            child, idx = _parse_vdf_block(tokens, idx + 2)
            obj[key] = child
        elif nxt == "}":
            idx += 1
            break
        else:
            obj[key] = nxt
            idx += 2
    return obj, idx


def parse_steam_appinfo_public_buildid(output: str) -> str | None:
    """Extract branches.public.buildid from `steamcmd +app_info_print 2278520` output."""
    cleaned = _strip_ansi(output)
    marker = re.search(r'"2278520"\s*\{', cleaned)
    if not marker:
        return None
    tokens = _tokenize_vdf(cleaned[marker.start():])
    parsed, _ = _parse_vdf_block(tokens, 0)
    app = parsed.get("2278520")
    if not isinstance(app, dict):
        return None
    depots = app.get("depots")
    if not isinstance(depots, dict):
        return None
    branches = depots.get("branches")
    if not isinstance(branches, dict):
        return None
    public = branches.get("public")
    if not isinstance(public, dict):
        return None
    bid = public.get("buildid")
    if bid is None:
        return None
    bid_str = str(bid).strip()
    return bid_str if bid_str.isdigit() else None


def query_remote_steam_buildid(steamcmd_bin: str = "/opt/steamcmd/steamcmd.sh", timeout: float = 120.0) -> str | None:
    cmd = [
        steamcmd_bin,
        "+@sSteamCmdForcePlatformType", "windows",
        "+login", "anonymous",
        "+app_info_update", "1",
        "+app_info_print", "2278520",
        "+quit",
    ]
    try:
        res = subprocess.run(cmd, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired) as exc:
        log_warn(f"SteamCMD app_info_print failed: {exc}")
        return None
    bid = parse_steam_appinfo_public_buildid(res.stdout + "\n" + res.stderr)
    if not bid:
        log_warn("Could not parse public branch buildid from SteamCMD app_info_print output")
    return bid


def _normalize_release_version(version: str) -> str:
    ver = version.strip().lstrip("v")
    m = re.fullmatch(r"(.+?)-beta\.(\d+)", ver)
    if m:
        return f"{m.group(1)}+beta.{m.group(2)}"
    return ver


def _download_folder_for_version(version: str, manifest: dict[str, Any] | None = None) -> str:
    if manifest and isinstance(manifest.get("platforms"), dict):
        for pdata in manifest["platforms"].values():
            url = pdata.get("url") if isinstance(pdata, dict) else None
            if isinstance(url, str):
                m = re.search(r"/kiln/downloads/([^/]+)/", url)
                if m:
                    return m.group(1)
    if "+beta." in version:
        base, beta = version.split("+beta.", 1)
        return f"{base}-beta.{beta}"
    return version


def resolve_target_kiln_release(
    channel: str,
    requested_version: str,
    fetch_json: Any = None,
) -> tuple[str | None, str | None]:
    """Return (semver_version, download_folder) for target Kiln release, or (None, None) if offline/unavailable."""
    fetcher = fetch_json or http_get_json
    req = (requested_version or "latest").strip()
    if req.lower() != "latest":
        ver = _normalize_release_version(req)
        return ver, _download_folder_for_version(ver)

    manifest: dict[str, Any] | None = None
    feed: dict[str, Any] | None = None
    try:
        feed = fetcher(FEED_URL)
    except Exception as exc:
        log_warn(f"Could not fetch Kiln status feed ({FEED_URL}): {exc}")

    try:
        manifest = fetcher(UPDATES_MANIFEST_TMPL.format(channel=channel))
    except Exception as exc:
        log_warn(f"Could not fetch Kiln channel manifest ({channel}): {exc}")

    if isinstance(manifest, dict) and isinstance(manifest.get("version"), str) and manifest["version"].strip():
        ver = _normalize_release_version(manifest["version"].strip())
        return ver, _download_folder_for_version(ver, manifest)

    if isinstance(feed, dict) and isinstance(feed.get("latest"), dict):
        entry = feed["latest"].get(channel)
        if isinstance(entry, dict) and isinstance(entry.get("version"), str) and entry["version"].strip():
            ver = _normalize_release_version(entry["version"].strip())
            return ver, _download_folder_for_version(ver)

    return None, None


def fetch_packs_index(fetch_json: Any = None) -> dict[str, Any] | None:
    fetcher = fetch_json or http_get_json
    try:
        doc = fetcher(PACKS_INDEX_URL)
        if isinstance(doc, dict) and doc.get("format") == 1 and isinstance(doc.get("packs"), list):
            return doc
    except Exception as exc:
        log_warn(f"Could not fetch build packs index ({PACKS_INDEX_URL}): {exc}")
    return None


def parse_sha256sums(text: str) -> dict[str, str]:
    out: dict[str, str] = {}
    for line in text.splitlines():
        line = line.strip()
        if not line:
            continue
        parts = line.split(None, 1)
        if len(parts) == 2 and re.fullmatch(r"[0-9a-fA-F]{64}", parts[0]):
            out[parts[1].lstrip("*")] = parts[0].lower()
    return out


def fetch_and_stage_kiln_release(
    folder: str,
    state_dir: Path,
    kilnctl_verify_bin: str | None = None,
    fetch_bytes: Any = None,
    download_file: Any = None,
    runner: Any = None,
) -> tuple[Path, Path]:
    """Download SHA256SUMS, runtime/kilnctl, and runtime/kiln-runtime-*.zip into staging and verify."""
    get_bytes = fetch_bytes or http_get_bytes
    dl_file = download_file or http_download_file
    run_cmd = runner or subprocess.run

    sums_url = f"{DOWNLOADS_BASE_URL}/{folder}/SHA256SUMS"
    sums_text = get_bytes(sums_url, max_bytes=2 * 1024 * 1024).decode("utf-8")
    sums = parse_sha256sums(sums_text)

    kilnctl_key = "runtime/kilnctl"
    bundle_keys = [k for k in sums if re.fullmatch(r"runtime/kiln-runtime-[^/]+\.zip", k)]
    if kilnctl_key not in sums or not bundle_keys:
        raise ValueError(f"{sums_url} missing runtime/kilnctl or runtime/kiln-runtime-*.zip")
    bundle_key = sorted(bundle_keys)[0]

    stage_root = state_dir / "kiln"
    bin_dir = stage_root / "bin"
    bundles_dir = stage_root / "bundles"
    bin_dir.mkdir(parents=True, exist_ok=True)
    bundles_dir.mkdir(parents=True, exist_ok=True)

    dest_bundle = bundles_dir / Path(bundle_key).name
    if not dest_bundle.is_file() or sha256_file(dest_bundle) != sums[bundle_key]:
        log_info(f"Downloading Kiln runtime bundle ({Path(bundle_key).name})...")
        dl_file(
            f"{DOWNLOADS_BASE_URL}/{folder}/{bundle_key}",
            dest_bundle,
            max_bytes=512 * 1024 * 1024,
            expected_sha256=sums[bundle_key],
        )

    dest_kilnctl = bin_dir / "kilnctl"
    if not dest_kilnctl.is_file() or sha256_file(dest_kilnctl) != sums[kilnctl_key]:
        log_info(f"Downloading kilnctl for {folder}...")
        dl_kwargs: dict[str, Any] = {
            "max_bytes": 128 * 1024 * 1024,
            "expected_sha256": sums[kilnctl_key],
        }
        if download_file is None:
            dl_kwargs["mode"] = 0o755
        dl_file(
            f"{DOWNLOADS_BASE_URL}/{folder}/{kilnctl_key}",
            dest_kilnctl,
            **dl_kwargs,
        )
    os.chmod(dest_kilnctl, 0o755)

    verifier = kilnctl_verify_bin or str(dest_kilnctl)
    vres = run_cmd([verifier, "bundle", "verify", str(dest_bundle)], capture_output=True, text=True)
    if vres.returncode != 0:
        dest_bundle.unlink(missing_ok=True)
        raise RuntimeError(f"kilnctl bundle verify failed: {(vres.stderr or vres.stdout).strip()}")

    write_json_atomic(
        stage_root / "staged-release.json",
        {
            "format": 1,
            "folder": folder,
            "bundleName": dest_bundle.name,
            "bundleSha256": sha256_file(dest_bundle),
        },
    )
    return dest_kilnctl, dest_bundle


def _version_core(version: str) -> str:
    """A release version without its +build and -beta.N, as staged bundles are named."""
    return re.sub(r"-beta\.\d+$", "", version.strip().lstrip("v").split("+", 1)[0])


def bundle_version(path: Path) -> str | None:
    """The Kiln version of a runtime bundle: from its name (kiln-runtime-<version>.zip, kiln-server-<version>.zip), else from
    the kiln-runtime.json inside it (the image's kiln-runtime.zip). None when neither says."""
    m = re.fullmatch(r"kiln-(?:runtime|server)-(.+)\.zip", path.name)
    if m:
        return m.group(1)
    try:
        with zipfile.ZipFile(path, "r") as zf:
            manifest = json.loads(zf.read("kiln-runtime.json").decode("utf-8"))
        raw = manifest.get("version") or manifest.get("kiln")
        return str(raw) if raw else None
    except Exception:
        return None


def find_local_bundle(
    target_version: str | None,
    state_dir: Path,
    baked_dir: Path | None = None,
    allow_fallback: bool = True,
) -> Path | None:
    """Locate an already cached or baked runtime bundle of target_version (its whole version: 0.2.0-dev.33.2 is not
    33.22), else (allow_fallback, or no target_version) the one of the newest version; staged before baked on a tie."""
    resolved_baked_dir = BAKED_BUNDLE_DIR if baked_dir is None else baked_dir
    candidates: list[Path] = []
    staged_dir = state_dir / "kiln" / "bundles"
    if staged_dir.is_dir():
        candidates.extend(sorted(staged_dir.glob("kiln-runtime-*.zip"), reverse=True))
    if resolved_baked_dir.is_dir():
        for name in ("kiln-runtime.zip", "kiln-server.zip"):
            p = resolved_baked_dir / name
            if p.is_file():
                candidates.append(p)
        candidates.extend(sorted(resolved_baked_dir.glob("kiln-runtime-*.zip"), reverse=True))
        candidates.extend(sorted(resolved_baked_dir.glob("kiln-server-*.zip"), reverse=True))

    if not candidates:
        return None
    versions = [(c, _version_core(v) if (v := bundle_version(c)) else None) for c in candidates]
    if target_version:
        core = _version_core(target_version)
        for c, v in versions:
            if v == core:
                return c
        if not allow_fallback:
            return None
    # the newest version, not the first name: 0.2.0-dev.33.9 sorts after 33.22 by name
    best, best_v = versions[0]
    for c, v in versions[1:]:
        if v is not None and (best_v is None or compare_semver(v, best_v) > 0):
            best, best_v = c, v
    return best


def local_bundle_for_folder(server_dir: Path, state_dir: Path) -> Path | None:
    """The bundle at hand for `server_dir` when no release names one (the feed cannot be reached, or a repair alone): the
    version its receipt names (what the launcher's Repair installs), else the newest version at hand when it is newer.
    Never an older Kiln than the folder had: a world a newer Kiln ran can lose what it added. No receipt: the newest."""
    had = read_installed_kiln_version(server_dir)
    if not had:
        return find_local_bundle(None, state_dir)
    same = find_local_bundle(had, state_dir, allow_fallback=False)
    if same is not None:
        return same
    newest = find_local_bundle(None, state_dir)
    version = bundle_version(newest) if newest is not None else None
    if version is not None and compare_semver(_version_core(version), _version_core(had)) > 0:
        return newest
    if newest is not None:
        log_warn(f"No Kiln bundle of version {had} or newer is at hand for the server folder; not installing an older one")
    return None


def supported_builds_from_runtime_zip(zip_path: Path) -> set[str]:
    builds: set[str] = set()
    if not zip_path.is_file():
        return builds
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            names = zf.namelist()
            if "kiln-runtime.json" in names:
                doc = json.loads(zf.read("kiln-runtime.json").decode("utf-8"))
                for item in (doc.get("builds") or {}).get("server") or []:
                    if not isinstance(item, dict) or item.get("verified", True) is not True:
                        continue
                    sb = item.get("steamBuild") if item.get("steamBuild") is not None else item.get("steam_build")
                    if sb is not None:
                        builds.add(str(sb))
                return builds
            for name in names:
                if name.startswith("kiln/sigdb/builds/server/") and name.endswith(".json"):
                    rec = json.loads(zf.read(name).decode("utf-8"))
                    if isinstance(rec, dict) and rec.get("verified") is True:
                        sb = rec.get("steam_build") if rec.get("steam_build") is not None else rec.get("steamBuild")
                        if sb is not None:
                            builds.add(str(sb))
    except Exception:
        return builds
    return builds


def supported_builds_from_deployed_sigdb(server_dir: Path) -> set[str]:
    builds: set[str] = set()
    sig_dir = server_dir / "kiln" / "sigdb" / "builds" / "server"
    if not sig_dir.is_dir():
        return builds
    for entry in sig_dir.glob("*.json"):
        doc = read_json_optional(entry)
        if isinstance(doc, dict) and doc.get("verified") is True:
            sb = doc.get("steam_build") if doc.get("steam_build") is not None else doc.get("steamBuild")
            if sb is not None:
                builds.add(str(sb))
    return builds


def supported_builds_from_packs_index(packs_index: dict[str, Any] | None, kiln_version: str | None) -> set[str]:
    builds: set[str] = set()
    if not packs_index or not kiln_version:
        return builds
    # Strip +metadata and -beta.N suffix when checking Kiln pack semver ranges
    norm_kiln = kiln_version.split("+", 1)[0]
    norm_kiln = re.sub(r"-beta\.\d+$", "", norm_kiln)
    for entry in packs_index.get("packs") or []:
        if not isinstance(entry, dict) or entry.get("withdrawn") is True:
            continue
        kr = entry.get("kiln")
        if not isinstance(kr, dict):
            continue
        kmin = str(kr.get("min") or "")
        kmax = str(kr.get("max") or "")
        if not kmin or not kmax:
            continue
        if not version_in_range(norm_kiln, kmin, kmax):
            continue
        for b in entry.get("builds") or []:
            if isinstance(b, dict) and b.get("side") == "server" and b.get("verified", True) is True:
                sb = b.get("steam_build") if b.get("steam_build") is not None else b.get("steamBuild")
                if sb is not None:
                    builds.add(str(sb))
    return builds


def is_server_exe_verified(server_dir: Path, kiln_version: str | None = None) -> tuple[bool, str | None]:
    """Return (verified, exe_sha256) considering both release sigdb and active build packs."""
    exe = server_dir / "enshrouded_server.exe"
    if not exe.is_file():
        return False, None
    sha = sha256_file(exe).lower()
    rec = read_json_optional(server_dir / "kiln" / "sigdb" / "builds" / "server" / f"{sha}.json")
    if isinstance(rec, dict) and rec.get("verified") is True:
        return True, sha

    packs_dir = server_dir / "kiln" / "packs"
    if packs_dir.is_dir():
        for pdir in packs_dir.iterdir():
            if not pdir.is_dir() or pdir.name.startswith("."):
                continue
            inst = read_json_optional(pdir / "installed.json") or {}
            entry = inst.get("entry") or {}
            if entry.get("withdrawn") is True:
                continue
            if kiln_version:
                kr = entry.get("kiln") or {}
                norm = re.sub(r"-beta\.\d+$", "", kiln_version.split("+", 1)[0])
                if kr.get("min") and kr.get("max") and not version_in_range(norm, kr["min"], kr["max"]):
                    continue
            prec = read_json_optional(pdir / "sigdb" / "builds" / "server" / f"{sha}.json")
            if isinstance(prec, dict) and prec.get("verified") is True:
                return True, sha
    return False, sha


def kiln_half_installed(server_dir: Path) -> bool:
    """kiln_manage::install::half_refusal: an install stopped in `server_dir` and could not put every file back, or the
    program installing was closed meanwhile (the container stopped). The install writes `kiln/.install.changing`, with the
    SHA-256 of `kiln/.install.json` as it began (null: there was none), before its first change and removes it when it ends
    whole. While the mark stands and the receipt is still the one it names, `kilnctl run` refuses to start the folder. A
    mark or receipt that cannot be read counts as half installed; a receipt written since is an install that went through."""
    mark = server_dir / "kiln" / ".install.changing"
    if not os.path.lexists(mark):
        return False
    try:
        doc = json.loads(mark.read_bytes().removeprefix(b"\xef\xbb\xbf"))
    except (OSError, ValueError):
        return True
    said = doc.get("receipt") if isinstance(doc, dict) else 0
    if said is not None and not isinstance(said, str):
        return True
    try:
        now: str | None = sha256_file(server_dir / "kiln" / ".install.json")
    except FileNotFoundError:
        now = None
    except OSError:
        return True
    return said == now


def evaluate_update_plan(
    server_dir: Path,
    state_dir: Path,
    remote_game_build: str | None,
    target_kiln_version: str | None,
    target_kiln_folder: str | None,
    target_runtime_zip: Path | None,
    packs_index: dict[str, Any] | None,
    environ: dict[str, str] | None = None,
) -> UpdatePlan:
    """Compute coordinated Kiln + Steam game update decisions without mutating disk. A Kiln an install left half installed
    (kiln_half_installed) is installed again, also when it is the target's version: `kilnctl run` does not start it."""
    plan = _evaluate_update_plan(server_dir, state_dir, remote_game_build, target_kiln_version, target_kiln_folder,
                                 target_runtime_zip, packs_index, environ)
    if plan.has_game and kiln_half_installed(server_dir):
        plan.kiln_needs_update = True
        plan.notes.insert(0, "Kiln is only partly installed in the server folder (an install stopped before it finished, or "
                             "the container stopped while it ran): installing it again")
    return plan


def _evaluate_update_plan(
    server_dir: Path,
    state_dir: Path,
    remote_game_build: str | None,
    target_kiln_version: str | None,
    target_kiln_folder: str | None,
    target_runtime_zip: Path | None,
    packs_index: dict[str, Any] | None,
    environ: dict[str, str] | None = None,
) -> UpdatePlan:
    """Compute coordinated Kiln + Steam game update decisions without mutating disk."""
    env = os.environ if environ is None else environ
    hold_enabled = env_bool("KILN_HOLD_UNSUPPORTED_GAME_UPDATE", True, env)
    allow_unverified = env_bool("ALLOW_UNVERIFIED_GAME_BUILD", False, env)
    pinned_ver = env_str("KILN_VERSION", "latest", env).strip()

    has_game = (server_dir / "enshrouded_server.exe").is_file()
    local_build = read_steam_build_id(server_dir) if has_game else None
    installed_kiln = read_installed_kiln_version(server_dir)
    installed_core = re.sub(r"-beta\.\d+$", "", installed_kiln.split("+", 1)[0]) if installed_kiln else None

    receipt = read_json_optional(server_dir / "kiln" / ".install.json")
    receipt_sha = None
    if isinstance(receipt, dict) and isinstance(receipt.get("runtime"), dict):
        raw_sha = receipt["runtime"].get("sha256")
        if isinstance(raw_sha, str) and raw_sha.strip():
            receipt_sha = raw_sha.strip().lower()

    effective_kiln = target_kiln_version or installed_core
    kiln_needs_update = False
    if target_kiln_version:
        target_core = re.sub(r"-beta\.\d+$", "", target_kiln_version.split("+", 1)[0])
        if installed_core is None:
            kiln_needs_update = True
        elif pinned_ver.lower() != "latest":
            kiln_needs_update = (installed_core != target_core) or (
                receipt_sha is not None
                and target_runtime_zip is not None
                and target_runtime_zip.is_file()
                and sha256_file(target_runtime_zip) != receipt_sha
            )
        else:
            cmp_ver = compare_semver(target_core, installed_core)
            if cmp_ver > 0:
                kiln_needs_update = True
            elif cmp_ver == 0 and receipt_sha is not None and target_runtime_zip is not None and target_runtime_zip.is_file():
                kiln_needs_update = sha256_file(target_runtime_zip) != receipt_sha
    elif not (server_dir / "dinput8.dll").is_file() or not (server_dir / "kiln" / ".install.json").is_file():
        kiln_needs_update = True

    supported: set[str] = set()
    if target_runtime_zip and target_runtime_zip.is_file():
        supported.update(supported_builds_from_runtime_zip(target_runtime_zip))
    elif installed_core and effective_kiln and installed_core == effective_kiln.split("+", 1)[0]:
        supported.update(supported_builds_from_deployed_sigdb(server_dir))
    supported.update(supported_builds_from_packs_index(packs_index, effective_kiln))

    notes: list[str] = []
    if not has_game:
        return UpdatePlan(
            has_game=False,
            local_game_build=None,
            remote_game_build=remote_game_build,
            installed_kiln_version=installed_kiln,
            target_kiln_version=target_kiln_version,
            target_kiln_folder=target_kiln_folder,
            kiln_needs_update=True,
            game_needs_update=True,
            game_build_supported=(remote_game_build in supported) if remote_game_build else False,
            game_update_action="fresh_install",
            hold_enabled=hold_enabled,
            allow_unverified=allow_unverified,
            supported_builds=supported,
            notes=["Fresh /data/server install: downloading Enshrouded dedicated server + deploying Kiln"],
        )

    if remote_game_build is None:
        return UpdatePlan(
            has_game=True,
            local_game_build=local_build,
            remote_game_build=None,
            installed_kiln_version=installed_kiln,
            target_kiln_version=target_kiln_version,
            target_kiln_folder=target_kiln_folder,
            kiln_needs_update=kiln_needs_update,
            game_needs_update=False,
            game_build_supported=False,
            game_update_action="offline_skip",
            hold_enabled=hold_enabled,
            allow_unverified=allow_unverified,
            supported_builds=supported,
            notes=["Remote Steam buildid unavailable; skipping game update check safely"],
        )

    game_changed = (local_build != remote_game_build)
    if not game_changed:
        return UpdatePlan(
            has_game=True,
            local_game_build=local_build,
            remote_game_build=remote_game_build,
            installed_kiln_version=installed_kiln,
            target_kiln_version=target_kiln_version,
            target_kiln_folder=target_kiln_folder,
            kiln_needs_update=kiln_needs_update,
            game_needs_update=False,
            game_build_supported=(remote_game_build in supported),
            game_update_action="none",
            hold_enabled=hold_enabled,
            allow_unverified=allow_unverified,
            supported_builds=supported,
            notes=[f"Enshrouded build {local_build} is up to date"],
        )

    is_supported = remote_game_build in supported
    if is_supported:
        action = "update"
        notes.append(
            f"Enshrouded build {remote_game_build} is supported by Kiln {effective_kiln or 'installed'}; "
            "proceeding with coordinated update"
        )
    elif not hold_enabled or allow_unverified:
        action = "forced"
        notes.append(
            f"WARNING: Enshrouded build {remote_game_build} is NOT verified by Kiln {effective_kiln or 'installed'} yet, "
            "but hold is disabled/overridden; proceeding with update"
        )
    else:
        action = "held"
        notes.append(
            f"HOLDING Enshrouded update: local build={local_build}, remote Steam build={remote_game_build}, "
            f"Kiln={effective_kiln or 'unknown'}. Kiln has not published build support (sigdb/build-pack) for "
            f"build {remote_game_build} yet. Keeping current modded server on build {local_build}; update will "
            "auto-apply once Kiln publishes support (or set ALLOW_UNVERIFIED_GAME_BUILD=true to force)."
        )

    return UpdatePlan(
        has_game=True,
        local_game_build=local_build,
        remote_game_build=remote_game_build,
        installed_kiln_version=installed_kiln,
        target_kiln_version=target_kiln_version,
        target_kiln_folder=target_kiln_folder,
        kiln_needs_update=kiln_needs_update,
        game_needs_update=True,
        game_build_supported=is_supported,
        game_update_action=action,
        hold_enabled=hold_enabled,
        allow_unverified=allow_unverified,
        supported_builds=supported,
        notes=notes,
    )


def deploy_server_pack_fallback(server_dir: Path, zip_path: Path, policy: str = "ask") -> None:
    """Fallback deploy when only a flat kiln-server-<v>.zip is available offline."""
    entries = inspect_zip_entries(zip_path)
    with zipfile.ZipFile(zip_path, "r") as zf:
        for info, rel in entries:
            safe_rel_path(rel)
            if rel == "KILN-SERVER-README.txt":
                continue
            if rel == "kiln/kiln.json" and (server_dir / "kiln" / "kiln.json").exists():
                continue
            dst = server_dir / rel
            dst.parent.mkdir(parents=True, exist_ok=True)
            dst.write_bytes(zf.read(info))

    kj = server_dir / "kiln" / "kiln.json"
    if kj.is_file():
        doc = json.loads(kj.read_text(encoding="utf-8-sig"))
        if policy == "verified-only":
            doc.setdefault("server", {})["policy"] = "verified-only"
        else:
            doc["policy"] = policy
        write_json_atomic(kj, doc)


def _run_steamcmd_app_update_once(
    server_dir: Path, steamcmd_bin: str = "/opt/steamcmd/steamcmd.sh", refresh_app_info: bool = False
) -> tuple[bool, int, str | None]:
    cmd = [
        steamcmd_bin,
        "+@sSteamCmdForcePlatformType", "windows",
        "+force_install_dir", str(server_dir),
        "+login", "anonymous",
        *(["+app_info_update", "1"] if refresh_app_info else []),
        "+app_update", "2278520", "validate",
        "+quit",
    ]
    log_info("Running SteamCMD app_update 2278520 validate...")
    saw_success = False
    last_err: str | None = None
    with subprocess.Popen(
        cmd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
    ) as proc:
        assert proc.stdout is not None
        for raw in proc.stdout:
            line = _strip_ansi(raw).rstrip("\n")
            if line.strip():
                print(f"  [steamcmd] {line}", flush=True)
            if STEAM_SUCCESS_RE.search(line):
                saw_success = True
            if "ERROR!" in line or "Error!" in line:
                last_err = line.strip()
        rc = proc.wait()
    return saw_success, rc, last_err


def run_steamcmd_app_update(server_dir: Path, steamcmd_bin: str = "/opt/steamcmd/steamcmd.sh") -> None:
    saw_success, rc, last_err = _run_steamcmd_app_update_once(server_dir, steamcmd_bin)
    if not saw_success and last_err and "Missing configuration" in last_err:
        # A cold SteamCMD (its first run in a new container, which updates SteamCMD itself) sometimes stops with
        # "Failed to install app '2278520' (Missing configuration)", even with app_info_update before app_update in
        # the same session. The next run gets past it; it loads the app info first too.
        log_warn("SteamCMD stopped with 'Missing configuration' (usually its first run); retrying once...")
        saw_success, rc, last_err = _run_steamcmd_app_update_once(server_dir, steamcmd_bin, refresh_app_info=True)
    if not saw_success and last_err and "0x6" in last_err:
        steamapps = server_dir / "steamapps"
        acf = steamapps / "appmanifest_2278520.acf"
        if acf.is_file():
            log_warn(
                "SteamCMD failed with state 0x6 (stale/retired appmanifest_2278520.acf); "
                "clearing steamapps manifest/staging and retrying validate once..."
            )
            acf.unlink(missing_ok=True)
            for sub in ("downloading", "temp"):
                shutil.rmtree(steamapps / sub, ignore_errors=True)
            saw_success, rc, last_err = _run_steamcmd_app_update_once(server_dir, steamcmd_bin)
    if not saw_success:
        detail = f" ({last_err})" if last_err else ""
        raise RuntimeError(f"SteamCMD did not report success (exit {rc}){detail}")
    if not (server_dir / "enshrouded_server.exe").is_file():
        raise RuntimeError("SteamCMD reported success but enshrouded_server.exe is missing")


def deploy_kiln_bundle(
    instance_name: str,
    server_dir: Path,
    bundle_path: Path,
    kilnctl_bin: str,
    policy: str = "ask",
    samples: bool = False,
    switch_from_shroudforge: bool = False,
) -> None:
    with zipfile.ZipFile(bundle_path, "r") as zf:
        is_runtime_bundle = "kiln-runtime.json" in zf.namelist()

    if not is_runtime_bundle:
        log_info(f"Deploying fallback server pack {bundle_path.name} into {server_dir}...")
        deploy_server_pack_fallback(server_dir, bundle_path, policy=policy)
        return

    if switch_from_shroudforge:
        cmd = [kilnctl_bin, "bundle", "install", str(bundle_path), "--dir", str(server_dir), "--switch-from-shroudforge"]
        res = subprocess.run(cmd, capture_output=True, text=True)
        if res.returncode != 0:
            raise RuntimeError(f"kilnctl bundle install failed: {(res.stderr or res.stdout).strip()}")

    cmd = [kilnctl_bin, "deploy", instance_name, "--bundle", str(bundle_path)]
    if samples:
        cmd.append("--samples")
    log_info(f"Deploying Kiln runtime {bundle_path.name} via kilnctl deploy...")
    res = subprocess.run(cmd, capture_output=True, text=True)
    if res.returncode != 0:
        raise RuntimeError(f"kilnctl deploy failed: {(res.stderr or res.stdout).strip()}")


def sync_build_packs(instance_name: str, kilnctl_bin: str) -> None:
    res = subprocess.run([kilnctl_bin, "build-packs", instance_name], capture_output=True, text=True)
    for line in (res.stdout or "").splitlines():
        if line.strip():
            log_info(line.strip())
    if res.returncode != 0:
        log_warn(f"kilnctl build-packs returned {res.returncode}: {(res.stderr or '').strip()}")


def apply_coordinated_update(
    environ: dict[str, str] | None = None,
    stop_server_cb: Any = None,
    is_running_cb: Any = None,
    start_server_cb: Any = None,
    dry_run: bool = False,
    stage_cb: Any = None,
    repair_only: bool = False,
) -> UpdatePlan:
    """Execute full coordinated update: Kiln feed/packs first -> Steam check -> hold/update -> backup -> deploy.
    `stage_cb(stage, message)` follows it (check, stop, backup, steamcmd, kiln, packs, start) for manager-state.json.
    `repair_only` (a start with UPDATE_ON_START=false over a half-installed Kiln): the versions stay. The feed, the packs
    index and Steam are not asked; Kiln is installed again from the bundles at hand (local_bundle_for_folder)."""
    env = os.environ if environ is None else environ

    def stage(name: str, message: str | None = None) -> None:
        if stage_cb is not None:
            stage_cb(name, message)

    stage("check", "checking Kiln and the game for updates")
    dirs = data_dirs(env)
    server_dir = dirs["server"]
    state_dir = dirs["state"]
    prefix_dir = dirs["prefix"]
    backup_dir = dirs["backups"]
    instance_name = get_instance_name(env)

    channel = env_str("KILN_CHANNEL", "dev", env).strip().lower()
    if channel not in ("dev", "beta", "stable"):
        raise ValueError(f"KILN_CHANNEL must be dev, beta, or stable, got {channel!r}")
    requested_ver = env_str("KILN_VERSION", "latest", env).strip() or "latest"
    steamcmd_bin = env_str("STEAMCMD_PATH", "/opt/steamcmd/steamcmd.sh", env).strip() or "/opt/steamcmd/steamcmd.sh"

    if not dry_run:
        retire_stale_staged_kilnctl(state_dir, env)
    kilnctl_bin = resolve_kilnctl_bin(state_dir)
    target_ver: str | None = None
    target_folder: str | None = None
    packs_index: dict[str, Any] | None = None
    if not repair_only:
        target_ver, target_folder = resolve_target_kiln_release(channel, requested_ver)
        packs_index = fetch_packs_index()
    # a half-installed Kiln is installed again whatever the versions (evaluate_update_plan): one newer than the channel's
    # release (installed from elsewhere, or another channel) goes back to its own version, as without a release, not to
    # the older one over a world it ran. A pinned KILN_VERSION stays the user's choice.
    had = read_installed_kiln_version(server_dir)
    if (target_ver and had and requested_ver.lower() == "latest" and kiln_half_installed(server_dir)
            and compare_semver(_version_core(target_ver), _version_core(had)) < 0):
        log_warn(f"Kiln {had} is only partly installed and the {channel} release {target_ver} is older: installing {had} again")
        target_ver, target_folder = None, None

    staged_bundle: Path | None = None
    if target_folder:
        installed_kiln = read_installed_kiln_version(server_dir)
        installed_core = re.sub(r"-beta\.\d+$", "", installed_kiln.split("+", 1)[0]) if installed_kiln else None
        target_core = re.sub(r"-beta\.\d+$", "", target_ver.split("+", 1)[0]) if target_ver else None
        existing_staged = find_local_bundle(target_ver, state_dir, allow_fallback=False)
        baked_bundle = find_local_bundle(target_ver, state_dir / ".no-staged", allow_fallback=False)
        staged_meta = read_json_optional(state_dir / "kiln" / "staged-release.json")
        baked_matches = (
            BAKED_VERSION_FILE.is_file()
            and _normalize_release_version(BAKED_VERSION_FILE.read_text(encoding="utf-8", errors="replace")) == target_ver
            and baked_bundle is not None
            and baked_bundle.parent == BAKED_BUNDLE_DIR
            and _is_nonempty_exec(BAKED_KILNCTL)
        )
        folder_changed = (
            isinstance(staged_meta, dict)
            and bool(staged_meta.get("folder"))
            and staged_meta.get("folder") != target_folder
        )
        has_state_kctl = _is_nonempty_exec(state_dir / "kiln" / "bin" / "kilnctl")
        has_state_bundle = (state_dir / "kiln" / "bundles" / f"kiln-runtime-{target_core}.zip").is_file()
        need_fetch = (
            existing_staged is None
            or (
                not baked_matches
                and (
                    folder_changed
                    or not has_state_kctl
                    or (installed_core != target_core and not has_state_bundle)
                )
            )
        )
        if baked_matches and not dry_run and isinstance(staged_meta, dict):
            # The image matches target_ver (including a pinned KILN_VERSION): retire any older auto-updated kilnctl so
            # both resolve_kilnctl_bin and the container `kilnctl` wrapper use the image's baked binary.
            (state_dir / "kiln" / "bin" / "kilnctl").unlink(missing_ok=True)
            (state_dir / "kiln" / "staged-release.json").unlink(missing_ok=True)
            kilnctl_bin = str(BAKED_KILNCTL)
        if need_fetch and not dry_run:
            try:
                new_kilnctl, staged_bundle = fetch_and_stage_kiln_release(
                    target_folder, state_dir, kilnctl_verify_bin=kilnctl_bin
                )
                kilnctl_bin = str(new_kilnctl)
            except Exception as exc:
                log_warn(f"Failed to download Kiln release {target_ver} ({exc}); checking local bundle cache")
                staged_bundle = existing_staged
        else:
            staged_bundle = baked_bundle if baked_matches else existing_staged
    else:
        # no release to go by: what the folder had (or newer), never an older Kiln
        staged_bundle = local_bundle_for_folder(server_dir, state_dir)

    remote_build = None if repair_only else query_remote_steam_buildid(steamcmd_bin)
    plan = evaluate_update_plan(
        server_dir=server_dir,
        state_dir=state_dir,
        remote_game_build=remote_build,
        target_kiln_version=target_ver,
        target_kiln_folder=target_folder,
        target_runtime_zip=staged_bundle,
        packs_index=packs_index,
        environ=env,
    )

    for note in plan.notes:
        if plan.game_update_action in ("held", "forced", "offline_skip"):
            log_warn(note)
        else:
            log_info(note)

    if dry_run:
        warn_if_image_outdated(installed_version=plan.installed_kiln_version, target_version=plan.target_kiln_version)
        return plan

    do_game_update = plan.game_update_action in ("fresh_install", "update", "forced")
    do_kiln_deploy = plan.kiln_needs_update and staged_bundle is not None

    if not do_game_update and not do_kiln_deploy:
        # Still refresh build packs if game exists & Kiln installed (e.g. new pack published for current exe)
        if plan.has_game and (server_dir / "kiln" / ".install.json").is_file():
            if not instance_toml_path(env).is_file():
                cfg = sync_enshrouded_server_json(server_dir, dirs["config"], state_dir, env)
                write_kilnctl_instance(query_port=int(cfg["queryPort"]), environ=env)
            sync_build_packs(instance_name, kilnctl_bin)
        _save_update_state(state_dir, plan)
        warn_if_image_outdated(installed_version=plan.installed_kiln_version, target_version=plan.target_kiln_version)
        return plan

    was_running = bool(is_running_cb()) if is_running_cb else False
    # whatever fails from here on (the stop too), a server this update stopped runs again on what it had (the failure
    # still stands: the caller's task fails with it)
    try:
        if was_running and stop_server_cb:
            stage("stop", "stopping the server for the update")
            log_info("Stopping server cleanly before applying update...")
            stop_server_cb()

        if not instance_toml_path(env).is_file():
            cfg = sync_enshrouded_server_json(server_dir, dirs["config"], state_dir, env)
            write_kilnctl_instance(query_port=int(cfg["queryPort"]), environ=env)

        if plan.has_game and env_bool("BACKUP_BEFORE_UPDATE", True, env):
            stage("backup", "backup before the update")
            keep = env_int("BACKUP_KEEP", env_int("BACKUP_MAX_COUNT", 20, env), env, minimum=0)
            comp = env_str("BACKUP_COMPRESSION", "zstd", env)
            create_backup(server_dir, prefix_dir, backup_dir, reason="pre-update", compression=comp, keep=keep)

        if do_game_update:
            stage("steamcmd", f"updating the game (build {plan.remote_game_build or '?'})")
            run_steamcmd_app_update(server_dir, steamcmd_bin)

        if staged_bundle is None and do_game_update and not (server_dir / "dinput8.dll").is_file():
            staged_bundle = local_bundle_for_folder(server_dir, state_dir)

        if staged_bundle is not None and (do_kiln_deploy or do_game_update or not (server_dir / "dinput8.dll").is_file()):
            raw_policy = env_str("KILN_POLICY", "", env).strip().lower()
            policy = raw_policy or ("any" if env_bool("ALLOW_UNVERIFIED_GAME_BUILD", False, env) else "ask")
            samples = env_bool("KILN_SAMPLES", False, env)
            switch_sf = env_bool("KILN_SWITCH_FROM_SHROUDFORGE", False, env)
            stage("kiln", f"installing Kiln {plan.target_kiln_version or ''}".strip())
            deploy_kiln_bundle(
                instance_name=instance_name,
                server_dir=server_dir,
                bundle_path=staged_bundle,
                kilnctl_bin=kilnctl_bin,
                policy=policy,
                samples=samples,
                switch_from_shroudforge=switch_sf,
            )

        if (server_dir / "kiln" / ".install.json").is_file() and (server_dir / "enshrouded_server.exe").is_file():
            stage("packs", "build packs")
            sync_build_packs(instance_name, kilnctl_bin)
            verified, sha = is_server_exe_verified(server_dir, read_installed_kiln_version(server_dir))
            if verified:
                log_info(f"Game build {read_steam_build_id(server_dir)} (exe {sha[:12]}...) is verified for Kiln")
            else:
                log_warn(
                    f"Game build {read_steam_build_id(server_dir)} (exe {sha[:12] if sha else '?'}...) "
                    "has no verified Kiln build record yet"
                )

        _save_update_state(state_dir, plan)
        warn_if_image_outdated(
            installed_version=read_installed_kiln_version(server_dir) or plan.installed_kiln_version,
            target_version=plan.target_kiln_version,
        )
    except Exception as exc:
        if was_running and start_server_cb:
            log_error(f"The update failed: {exc}. Starting the server again")
            stage("start", "starting the server again after a failed update")
            try:
                start_server_cb()
            except Exception as start_exc:
                log_error(f"Starting the server after the failed update failed too: {start_exc}")
        raise

    if was_running and start_server_cb:
        stage("start", "starting the server after the update")
        log_info("Restarting server after update...")
        start_server_cb()

    return plan


def _save_update_state(state_dir: Path, plan: UpdatePlan) -> None:
    write_json_atomic(
        state_dir / "update-state.json",
        {
            "format": 1,
            "checkedAt": now_utc_iso(),
            "localGameBuild": plan.local_game_build,
            "remoteGameBuild": plan.remote_game_build,
            "installedKilnVersion": plan.installed_kiln_version,
            "targetKilnVersion": plan.target_kiln_version,
            "gameUpdateAction": plan.game_update_action,
            "gameBuildSupported": plan.game_build_supported,
            "notes": plan.notes,
        },
    )
