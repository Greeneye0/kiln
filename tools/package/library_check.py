#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Stage, finalize, zip, and audit the trusted Kiln.LibraryCheck companion.

  python3 -I tools/package/library_check.py finalize --repo <repo> --sdk <sdk dir> --version <ver>
      [--platforms linux-x86_64,windows-x86_64] [--zip <path> | --no-zip] [--epoch <unix>] [--max-glibc 2.35]
  python3 -I tools/package/library_check.py check --repo <repo> --sdk <sdk dir> --version <ver>
      [--platforms linux-x86_64,windows-x86_64] [--zip <path> | --no-zip] [--max-glibc 2.35]

Produces a version-qualified cross-platform `library-check/` folder next to `kiln` / `kiln.exe`
and the matching deterministic offline companion archive `kiln-library-check-<version>.zip`
holding `library-check/...`. No mod, lock, profile or runtime path ever configures the checker.
"""
import argparse
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
import sys
import zipfile

FORMAT = 1
TOOL_NAME = "Kiln.LibraryCheck"
DIR_NAME = "library-check"
MANIFEST_NAME = "manifest.json"
LOCAL_API_FLOOR = "0.2.63"
EXPECTED_BINDING_PIN = "csharp/1/1/0.2.63"
BARE_ZERO_SEMVER = re.compile(r"^0\.(0|[1-9]\d*)\.(0|[1-9]\d*)$")
# The pin, not the API, names the binding. A stable 1.x API keeps binding 1 with the same pin, as the
# host (LibraryManifest.QualifiedRuntimeApi) and launcher (qualified_runtime_api) read it. Never 2.x.
LAST_BINDING_MAJOR = 1
BARE_BINDING_MAJOR_SEMVER = re.compile(rf"^{LAST_BINDING_MAJOR}\.(0|[1-9]\d*)\.(0|[1-9]\d*)$")

PLATFORMS = {
    "linux-x86_64": "Kiln.LibraryCheck",
    "windows-x86_64": "Kiln.LibraryCheck.exe",
}
REQUIRED_PAYLOAD = (
    "Kiln.LibraryCheck.dll",
    "Kiln.LibraryCheck.deps.json",
    "Kiln.LibraryCheck.runtimeconfig.json",
    "Kiln.Host.dll",
    "Kiln.Api.dll",
    "Kiln.Blocks.dll",
    "Kiln.Libraries.json",
)
GLIBC_ABI = {"ABI_DT_RELR": "2.36"}
ARCHIVE_MAGIC = (
    (b"PK\x03\x04", "zip"),
    (b"PK\x05\x06", "zip"),
    (b"7z\xbc\xaf\x27\x1c", "7z"),
    (b"Rar!\x1a\x07", "rar"),
    (b"\x1f\x8b\x08", "gzip"),
    (b"\xfd7zXZ\x00", "xz"),
    (b"\x28\xb5\x2f\xfd", "zstd"),
    (b"MSCF\x00\x00\x00\x00", "cab"),
    (b"\x04\x22\x4d\x18", "lz4"),
)
NESTED_EXT = re.compile(r"\.(zip|7z|rar|gz|tgz|tar|tar\.(bz2|xz|zst|lz|lzma|lz4|z))$", re.IGNORECASE)
FORBIDDEN_EXT = (".pdb", ".xml")
ZIP_MIN_EPOCH = 315532800  # 1980-01-01T00:00:00Z


class Fail(Exception):
    pass


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def is_safe_flat_name(name: str) -> bool:
    if not name or name in (".", "..", MANIFEST_NAME):
        return False
    if "/" in name or "\\" in name or ":" in name:
        return False
    if any(ord(c) < 32 or ord(c) == 127 for c in name):
        return False
    return not name.endswith((".", " "))


def archive_kind(name: str, head: bytes):
    if NESTED_EXT.search(name):
        return "archive"
    for magic, kind in ARCHIVE_MAGIC:
        if head.startswith(magic):
            return kind
    if head[:3] == b"BZh" and head[3:4].isdigit() and head[4:10] == b"\x31\x41\x59\x26\x53\x59":
        return "bzip2"
    if len(head) >= 262 and head[257:262] == b"ustar":
        return "tar"
    return None


def _ver_tuple(s: str):
    return tuple(int(p) for p in s.split("."))


def check_elf_x64(path: Path, max_glibc: str) -> None:
    data = path.read_bytes()
    if len(data) < 64 or data[:4] != b"\x7fELF":
        raise Fail(f"{path}: expected an ELF executable")
    if data[4] != 2 or data[5] != 1:
        raise Fail(f"{path}: expected a 64-bit little-endian ELF executable")
    e_machine = struct.unpack_from("<H", data, 18)[0]
    if e_machine != 62:
        raise Fail(f"{path}: expected x86_64 ELF machine 62, got {e_machine}")
    if shutil.which("objdump"):
        r = subprocess.run(
            ["objdump", "-p", str(path.resolve())],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env={**os.environ, "LC_ALL": "C"},
        )
        if r.returncode != 0:
            err = r.stderr.decode(errors="replace").strip()
            raise Fail(f"{path}: objdump -p failed: {err or r.returncode}")
        refs = r.stdout.partition(b"Version References:\n")[2]
        vers = {
            m.decode()
            for m in re.findall(rb"^\s+0x[0-9a-f]+\s+0x[0-9a-f]+\s+\S+\s+GLIBC_(\S+)\s*$", refs, re.M)
        }
        if "PRIVATE" in vers:
            raise Fail(f"{path}: requires GLIBC_PRIVATE")
        limit = _ver_tuple(max_glibc)
        for v in sorted(vers):
            if v in GLIBC_ABI:
                num = _ver_tuple(GLIBC_ABI[v])
                label = v
            elif re.fullmatch(r"[0-9]+(?:\.[0-9]+)+", v):
                num = _ver_tuple(v)
                label = v
            else:
                raise Fail(f"{path}: requires unknown GLIBC_{v}")
            if num > limit:
                raise Fail(f"{path}: requires GLIBC_{label}, exceeding limit GLIBC_{max_glibc}")


def check_pe64_exe(path: Path) -> None:
    data = path.read_bytes()
    if len(data) < 0x100 or data[:2] != b"MZ":
        raise Fail(f"{path}: expected a Windows PE executable (missing MZ header)")
    e_lfanew = struct.unpack_from("<I", data, 0x3C)[0]
    if e_lfanew + 26 > len(data) or data[e_lfanew : e_lfanew + 4] != b"PE\0\0":
        raise Fail(f"{path}: invalid PE signature")
    machine, _, _, _, _, opt_size, chars = struct.unpack_from("<HHIIIHH", data, e_lfanew + 4)
    if machine != 0x8664:
        raise Fail(f"{path}: expected AMD64 PE machine 0x8664, got 0x{machine:04x}")
    if (chars & 0x0002) == 0:
        raise Fail(f"{path}: PE image is not marked executable")
    if (chars & 0x2000) != 0:
        raise Fail(f"{path}: expected Windows .exe apphost, got a DLL")
    if opt_size < 2 or e_lfanew + 24 + opt_size > len(data):
        raise Fail(f"{path}: truncated PE optional header")
    opt_magic = struct.unpack_from("<H", data, e_lfanew + 24)[0]
    if opt_magic != 0x20B:
        raise Fail(f"{path}: expected PE32+ optional header (0x20b), got 0x{opt_magic:04x}")


def validate_runtime_api(api: str, source: str) -> str:
    if isinstance(api, str) and BARE_BINDING_MAJOR_SEMVER.fullmatch(api):
        return api
    if not isinstance(api, str) or not BARE_ZERO_SEMVER.fullmatch(api):
        raise Fail(f"{source}: expected bare 0.x.y ApiVersion (>={LOCAL_API_FLOOR}) or bare {LAST_BINDING_MAJOR}.x.y, found {api!r}")
    if _ver_tuple(api) < _ver_tuple(LOCAL_API_FLOOR):
        raise Fail(f"{source}: ApiVersion {api!r} is below the local library floor {LOCAL_API_FLOOR}")
    return api


def read_repo_contract(repo: Path):
    mods_cs = repo / "managed" / "Kiln.Api" / "Mods.cs"
    if not mods_cs.is_file():
        raise Fail(f"missing {mods_cs}")
    m = re.search(r'ApiVersion\s*=\s*"([^"]+)"', mods_cs.read_text(encoding="utf-8"))
    if not m:
        raise Fail(f"{mods_cs}: cannot find ApiVersion")
    api = validate_runtime_api(m.group(1), str(mods_cs))

    marker_path = repo / "managed" / "Kiln.Host" / "Kiln.Libraries.json"
    if not marker_path.is_file():
        raise Fail(f"missing {marker_path}")
    marker = json.loads(marker_path.read_text(encoding="utf-8"))
    pin = marker.get("binding") if isinstance(marker, dict) else None
    if pin != EXPECTED_BINDING_PIN or set(marker.keys()) != {"binding"}:
        raise Fail(f"{marker_path}: expected binding {EXPECTED_BINDING_PIN}, got {marker!r}")
    return api, pin


def parse_platforms(raw: str | None, checker_dir: Path) -> list[str]:
    if raw:
        items = [p.strip() for p in raw.split(",") if p.strip()]
        if not items:
            raise Fail("--platforms must name at least one platform")
        unknown = [p for p in items if p not in PLATFORMS]
        if unknown:
            raise Fail(f"unsupported platforms: {', '.join(unknown)}")
        return sorted(set(items))
    found = [p for p, exe in sorted(PLATFORMS.items()) if (checker_dir / exe).exists()]
    if not found:
        raise Fail(f"{checker_dir}: no Kiln.LibraryCheck executable found for any supported platform")
    return found


def validate_directory_files(checker_dir: Path, platforms: list[str], expected_pin: str, max_glibc: str, *, api: str, fix_modes: bool) -> dict[str, str]:
    try:
        st = os.lstat(checker_dir)
    except FileNotFoundError:
        raise Fail(f"missing {checker_dir}") from None
    if stat.S_ISLNK(st.st_mode) or not stat.S_ISDIR(st.st_mode):
        raise Fail(f"{checker_dir}: must be a regular directory, never a symlink")

    entries = sorted(os.listdir(checker_dir))
    files: dict[str, str] = {}
    for name in entries:
        if name == MANIFEST_NAME:
            continue
        if not is_safe_flat_name(name):
            raise Fail(f"{checker_dir}: unsafe filename {name!r}")
        lower = name.lower()
        if lower.endswith(FORBIDDEN_EXT):
            raise Fail(f"{checker_dir}: non-shipping file {name} must not be packaged")
        p = checker_dir / name
        pst = os.lstat(p)
        if stat.S_ISLNK(pst.st_mode):
            raise Fail(f"{p}: symlinks are not allowed in {DIR_NAME}/")
        if not stat.S_ISREG(pst.st_mode):
            raise Fail(f"{p}: only regular files are allowed in {DIR_NAME}/ (no subdirectories)")
        if pst.st_size == 0:
            raise Fail(f"{p}: empty file")
        with open(p, "rb") as f:
            head = f.read(262)
        kind = archive_kind(name, head)
        if kind:
            raise Fail(f"{p}: nested {kind} archive is not allowed in {DIR_NAME}/")
        if name == PLATFORMS["linux-x86_64"]:
            if "linux-x86_64" not in platforms:
                raise Fail(f"{p}: unexpected Linux executable when platforms={','.join(platforms)}")
            if fix_modes:
                os.chmod(p, 0o755)
            elif (pst.st_mode & 0o111) == 0:
                raise Fail(f"{p}: Linux executable is not marked executable (0755)")
            check_elf_x64(p, max_glibc)
        elif name == PLATFORMS["windows-x86_64"]:
            if "windows-x86_64" not in platforms:
                raise Fail(f"{p}: unexpected Windows executable when platforms={','.join(platforms)}")
            if fix_modes:
                os.chmod(p, 0o644)
            check_pe64_exe(p)
        else:
            if fix_modes:
                os.chmod(p, 0o644)
        files[name] = sha256_file(p)

    required = list(REQUIRED_PAYLOAD) + [PLATFORMS[p] for p in platforms]
    # The library binding stays at 1. API 0.2.64 adds providers using the host Hooks service; 1.x keeps them.
    if _ver_tuple(api) >= (0, 2, 64):
        required.append("Kiln.Hooks.dll")
    missing = [n for n in required if n not in files]
    if missing:
        raise Fail(f"{checker_dir}: missing required files: {', '.join(missing)}")

    # Verify Kiln.Libraries.json matches the expected binding pin.
    marker = json.loads((checker_dir / "Kiln.Libraries.json").read_text(encoding="utf-8"))
    if not isinstance(marker, dict) or set(marker.keys()) != {"binding"} or marker.get("binding") != expected_pin:
        raise Fail(f"{checker_dir / 'Kiln.Libraries.json'}: expected binding {expected_pin}, got {marker!r}")

    # Verify Kiln.LibraryCheck.deps.json is RID-agnostic and every runtime DLL it names is present.
    deps = json.loads((checker_dir / "Kiln.LibraryCheck.deps.json").read_text(encoding="utf-8"))
    target_name = deps.get("runtimeTarget", {}).get("name")
    if target_name != ".NETCoreApp,Version=v10.0":
        raise Fail(f"{checker_dir / 'Kiln.LibraryCheck.deps.json'}: expected RID-agnostic runtimeTarget '.NETCoreApp,Version=v10.0', got {target_name!r}")
    target_entries = deps.get("targets", {}).get(target_name)
    if not isinstance(target_entries, dict):
        raise Fail(f"{checker_dir / 'Kiln.LibraryCheck.deps.json'}: missing target table for {target_name}")
    missing_deps = []
    for pkg in target_entries.values():
        if not isinstance(pkg, dict):
            continue
        for dll in (pkg.get("runtime") or {}):
            if dll not in files:
                missing_deps.append(dll)
    if missing_deps:
        raise Fail(f"{checker_dir}: files listed in deps.json are missing: {', '.join(sorted(set(missing_deps)))}")

    return files


def zip_date_time(epoch: int):
    clamped = max(epoch, ZIP_MIN_EPOCH)
    dt = datetime.datetime.fromtimestamp(clamped, tz=datetime.timezone.utc)
    return (dt.year, dt.month, dt.day, dt.hour, dt.minute, dt.second)


def write_deterministic_zip(checker_dir: Path, zip_path: Path, epoch: int) -> None:
    dt = zip_date_time(epoch)
    names = sorted(os.listdir(checker_dir))
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    tmp = zip_path.with_name(f".{zip_path.name}.tmp-{os.getpid()}")
    try:
        with zipfile.ZipFile(tmp, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as z:
            for name in names:
                src = checker_dir / name
                rel = f"{DIR_NAME}/{name}"
                info = zipfile.ZipInfo(rel, date_time=dt)
                info.compress_type = zipfile.ZIP_DEFLATED
                info.create_system = 3  # Unix
                mode = 0o100755 if name == PLATFORMS["linux-x86_64"] else 0o100644
                info.external_attr = mode << 16
                z.writestr(info, src.read_bytes())
        os.chmod(tmp, 0o644)
        os.replace(tmp, zip_path)
    finally:
        if tmp.exists():
            tmp.unlink()


def default_zip_path(sdk_dir: Path, version: str) -> Path:
    return sdk_dir / f"kiln-library-check-{version}.zip"


def cmd_finalize(a) -> int:
    repo = Path(a.repo).resolve()
    sdk_dir = Path(a.sdk).resolve()
    checker_dir = sdk_dir / DIR_NAME
    if not a.version or any(c.isspace() for c in a.version) or "/" in a.version or "\\" in a.version:
        raise Fail(f"invalid version {a.version!r}")
    api, pin = read_repo_contract(repo)
    manifest_path = checker_dir / MANIFEST_NAME
    if manifest_path.is_symlink():
        raise Fail(f"{manifest_path}: must not be a symlink")
    if manifest_path.exists():
        manifest_path.unlink()

    platforms = parse_platforms(a.platforms, checker_dir)
    files = validate_directory_files(checker_dir, platforms, pin, a.max_glibc, api=api, fix_modes=True)
    manifest = {
        "format": FORMAT,
        "tool": TOOL_NAME,
        "kiln": a.version,
        "api": api,
        "bindingPin": pin,
        "platforms": {p: PLATFORMS[p] for p in platforms},
        "files": {k: files[k] for k in sorted(files)},
    }
    tmp_manifest = manifest_path.with_name(f".{MANIFEST_NAME}.tmp-{os.getpid()}")
    tmp_manifest.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    os.chmod(tmp_manifest, 0o644)
    os.replace(tmp_manifest, manifest_path)

    zip_note = "no zip"
    if not a.no_zip:
        epoch = a.epoch if a.epoch is not None else int(os.environ.get("SOURCE_DATE_EPOCH") or ZIP_MIN_EPOCH)
        zip_path = Path(a.zip).resolve() if a.zip else default_zip_path(sdk_dir, a.version)
        write_deterministic_zip(checker_dir, zip_path, epoch)
        zip_note = f"{zip_path} ({sha256_file(zip_path)[:12]})"
    print(f"library-check: {checker_dir} ({len(files)} files, platforms={','.join(platforms)}, kiln={a.version}, api={api}), {zip_note}")
    return 0


def cmd_check(a) -> int:
    repo = Path(a.repo).resolve()
    sdk_dir = Path(a.sdk).resolve()
    checker_dir = sdk_dir / DIR_NAME
    api, pin = read_repo_contract(repo)
    manifest_path = checker_dir / MANIFEST_NAME
    try:
        mst = os.lstat(manifest_path)
    except FileNotFoundError:
        raise Fail(f"missing {manifest_path}") from None
    if stat.S_ISLNK(mst.st_mode) or not stat.S_ISREG(mst.st_mode):
        raise Fail(f"{manifest_path}: must be a regular file, not a symlink")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    expected_keys = {"format", "tool", "kiln", "api", "bindingPin", "platforms", "files"}
    if not isinstance(manifest, dict) or set(manifest.keys()) != expected_keys:
        raise Fail(f"{manifest_path}: unexpected keys {sorted(manifest.keys()) if isinstance(manifest, dict) else type(manifest).__name__}")
    if manifest["format"] != FORMAT or manifest["tool"] != TOOL_NAME:
        raise Fail(f"{manifest_path}: invalid format/tool")
    if manifest["kiln"] != a.version:
        raise Fail(f"{manifest_path}: kiln version {manifest['kiln']!r}, expected {a.version!r}")
    if manifest["api"] != api or manifest["bindingPin"] != pin:
        raise Fail(f"{manifest_path}: api/bindingPin {manifest['api']!r}/{manifest['bindingPin']!r}, expected {api!r}/{pin!r}")

    platforms = parse_platforms(a.platforms, checker_dir)
    want_platforms = {p: PLATFORMS[p] for p in platforms}
    if manifest["platforms"] != want_platforms:
        raise Fail(f"{manifest_path}: platforms {manifest['platforms']!r}, expected {want_platforms!r}")

    actual_files = validate_directory_files(checker_dir, platforms, pin, a.max_glibc, api=api, fix_modes=False)
    if manifest["files"] != actual_files:
        want_names = set(manifest["files"].keys())
        got_names = set(actual_files.keys())
        missing = sorted(want_names - got_names)
        extra = sorted(got_names - want_names)
        diff = sorted(k for k in want_names & got_names if manifest["files"][k] != actual_files[k])
        raise Fail(f"{manifest_path}: file table mismatch (missing={missing}, extra={extra}, sha256_diff={diff})")

    if not a.no_zip:
        zip_path = Path(a.zip).resolve() if a.zip else default_zip_path(sdk_dir, a.version)
        if not zip_path.is_file() or zip_path.is_symlink():
            raise Fail(f"missing companion archive {zip_path}")
        expected_entries = {f"{DIR_NAME}/{MANIFEST_NAME}": manifest_path.read_bytes()}
        for name in actual_files:
            expected_entries[f"{DIR_NAME}/{name}"] = (checker_dir / name).read_bytes()
        seen = {}
        with zipfile.ZipFile(zip_path) as z:
            for info in z.infolist():
                if info.is_dir():
                    raise Fail(f"{zip_path}: unexpected directory entry {info.filename!r}")
                mode = info.external_attr >> 16
                if stat.S_ISLNK(mode):
                    raise Fail(f"{zip_path}: symlink entry {info.filename!r} refused")
                if info.filename in seen:
                    raise Fail(f"{zip_path}: duplicate entry {info.filename!r}")
                if not info.filename.startswith(f"{DIR_NAME}/"):
                    raise Fail(f"{zip_path}: entry outside {DIR_NAME}/: {info.filename!r}")
                leaf = info.filename[len(DIR_NAME) + 1 :]
                if leaf != MANIFEST_NAME and not is_safe_flat_name(leaf):
                    raise Fail(f"{zip_path}: unsafe entry name {info.filename!r}")
                if leaf == PLATFORMS["linux-x86_64"]:
                    if (mode & 0o111) == 0:
                        raise Fail(f"{zip_path}: {info.filename} lacks executable mode bit (got {oct(mode)})")
                elif mode and (mode & 0o111) != 0:
                    raise Fail(f"{zip_path}: {info.filename} should not be executable (got {oct(mode)})")
                seen[info.filename] = z.read(info)
        if set(seen.keys()) != set(expected_entries.keys()):
            raise Fail(
                f"{zip_path}: entries differ from {checker_dir} "
                f"(missing={sorted(set(expected_entries) - set(seen))}, extra={sorted(set(seen) - set(expected_entries))})"
            )
        for rel, want_bytes in expected_entries.items():
            if seen[rel] != want_bytes:
                raise Fail(f"{zip_path}: {rel} bytes differ from {checker_dir}")

    print(f"library-check: OK ({len(actual_files)} files, platforms={','.join(platforms)}, kiln={a.version}, api={api})")
    return 0


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name, fn in (("finalize", cmd_finalize), ("check", cmd_check)):
        p = sub.add_parser(name)
        p.add_argument("--repo", required=True)
        p.add_argument("--sdk", required=True)
        p.add_argument("--version", required=True)
        p.add_argument("--platforms", default=None, help="comma-separated list of linux-x86_64,windows-x86_64")
        p.add_argument("--zip", default=None, help="explicit path for kiln-library-check-<version>.zip")
        p.add_argument("--no-zip", action="store_true")
        p.add_argument("--max-glibc", default="2.35")
        if name == "finalize":
            p.add_argument("--epoch", type=int, default=None)
        p.set_defaults(fn=fn)
    args = ap.parse_args(argv)
    try:
        return args.fn(args)
    except Fail as err:
        print(f"library-check: {err}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
