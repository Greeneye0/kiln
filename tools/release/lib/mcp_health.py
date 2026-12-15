#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only post-publication check for the hosted Kiln MCP server health endpoint.

Reads https://frostdev.io/kiln/mcp/health (or --url) with a bounded timeout, compares the
deployed program version (`kiln`) and the active data bundle version (`bundle`) with the
project's SemVer parser (beta_guard.valid_version and release.build_order), and warns when
the program is older than the active or expected data bundle, the request fails or times
out, or the response is malformed.

Exit status:
  0  healthy (program >= active/expected data bundle) or --dry-run
  1  warning (older program, request failure/timeout, or malformed response)
  2  invalid CLI arguments
"""
import argparse
import http.client
import json
import math
from pathlib import Path
import shlex
import socket
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

_LIB_DIR = str(Path(__file__).resolve().parent)
if _LIB_DIR not in sys.path:
    sys.path.insert(0, _LIB_DIR)
from beta_guard import valid_version  # noqa: E402
from release import build_order  # noqa: E402

DEFAULT_HEALTH_URL = "https://frostdev.io/kiln/mcp/health"
DEFAULT_TIMEOUT = 10.0
MAX_TIMEOUT = 60.0
MAX_BODY_BYTES = 65536
MAX_REDIRECTS = 3
DEPLOY_SCRIPT = "tools/mcp-host/deploy.sh"


class HealthRequestError(Exception):
    """The read-only HTTP request failed or timed out."""


class MalformedHealthError(Exception):
    """The health endpoint returned an unusable or invalid payload."""


def _preview(value, limit=80):
    text = repr(value)
    if len(text) <= limit:
        return text
    return text[: limit - 3] + "..."


def _validate_url(url):
    if not isinstance(url, str) or not url or any(ord(ch) < 32 or ord(ch) == 127 for ch in url):
        raise HealthRequestError(f"unsupported health URL {_preview(url)}")
    try:
        parsed = urllib.parse.urlsplit(url)
        _ = parsed.port
    except ValueError as exc:
        raise HealthRequestError(f"unsupported health URL {_preview(url)}: {exc}") from exc
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        raise HealthRequestError(f"unsupported health URL {_preview(url)}")
    return parsed


class _HttpOnlyRedirectHandler(urllib.request.HTTPRedirectHandler):
    max_redirections = MAX_REDIRECTS
    max_repeats = 1

    def __init__(self, deadline, timeout):
        super().__init__()
        self._deadline = deadline
        self._timeout = timeout

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        remaining = self._deadline - time.monotonic()
        if remaining <= 0:
            raise HealthRequestError(f"request timed out after {self._timeout:g}s")
        target = urllib.parse.urljoin(req.full_url, newurl)
        try:
            parsed = _validate_url(target)
        except HealthRequestError as exc:
            raise HealthRequestError(f"redirected to unsupported URL {_preview(target)}") from exc
        orig = urllib.parse.urlsplit(req.full_url)
        if orig.scheme == "https" and parsed.scheme != "https":
            raise HealthRequestError(f"redirected from HTTPS to unsupported URL {_preview(target)}")
        bounded = max(remaining, 0.001)
        _set_response_timeout(fp, bounded)
        # urllib's http_error_302 passes timeout=req.timeout (not new_req.timeout) to parent.open().
        req.timeout = bounded
        new_req = super().redirect_request(req, fp, code, msg, headers, target)
        if new_req is not None:
            new_req.timeout = bounded
        return new_req


def validate_timeout(timeout):
    if isinstance(timeout, bool):
        raise ValueError(f"timeout must be a positive number <= {MAX_TIMEOUT:g}s, got {timeout!r}")
    try:
        value = float(timeout)
    except (TypeError, ValueError) as exc:
        raise ValueError(f"timeout must be a positive number <= {MAX_TIMEOUT:g}s, got {timeout!r}") from exc
    if not math.isfinite(value) or value <= 0 or value > MAX_TIMEOUT:
        raise ValueError(f"timeout must be a positive number <= {MAX_TIMEOUT:g}s, got {timeout!r}")
    return value


def compare_versions(program, bundle):
    """Compare two Kiln versions with the project's SemVer validator and build_order (-1, 0, 1)."""
    if not valid_version(program):
        raise ValueError(f"invalid Kiln version: {program!r}")
    if not valid_version(bundle):
        raise ValueError(f"invalid Kiln version: {bundle!r}")
    return build_order(program, bundle)


def _reject_json_constant(token):
    raise ValueError(f"unexpected JSON constant {token!r}")


def parse_health_payload(raw_bytes):
    """Validate and extract (program_version, bundle_version) from /kiln/mcp/health JSON bytes."""
    if not isinstance(raw_bytes, (bytes, bytearray)):
        raise MalformedHealthError("health response body is not bytes")
    if len(raw_bytes) > MAX_BODY_BYTES:
        raise MalformedHealthError(f"health response exceeded {MAX_BODY_BYTES} bytes")
    try:
        text = raw_bytes.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise MalformedHealthError(f"health response is not valid UTF-8 ({exc})") from exc
    try:
        data = json.loads(text, parse_constant=_reject_json_constant)
    except ValueError as exc:
        raise MalformedHealthError(f"health response is not valid JSON ({exc})") from exc
    if not isinstance(data, dict):
        raise MalformedHealthError("health response JSON must be an object")
    if "ok" not in data:
        raise MalformedHealthError("health response is missing 'ok'")
    if data["ok"] is not True:
        if data["ok"] is False:
            raise MalformedHealthError("health response reported ok=false")
        raise MalformedHealthError(f"health response field 'ok' must be true, got {_preview(data['ok'])}")
    program = data.get("kiln")
    if not isinstance(program, str) or not program:
        raise MalformedHealthError("health response is missing a string 'kiln' version")
    if not valid_version(program):
        raise MalformedHealthError(f"health response has invalid 'kiln' version {_preview(program)}")
    bundle = data.get("bundle")
    if not isinstance(bundle, str) or not bundle:
        raise MalformedHealthError("health response is missing a string 'bundle' version")
    if not valid_version(bundle):
        raise MalformedHealthError(f"health response has invalid 'bundle' version {_preview(bundle)}")
    return program, bundle


def _set_response_timeout(resp, remaining):
    fp = getattr(resp, "fp", None)
    raw = getattr(fp, "raw", None)
    sock = getattr(raw, "_sock", None) or getattr(fp, "_sock", None)
    if sock is not None and hasattr(sock, "settimeout"):
        try:
            sock.settimeout(max(remaining, 0.001))
        except OSError:
            pass


def fetch_health(url, timeout=DEFAULT_TIMEOUT):
    """Read-only HTTP(S) GET with a bounded wall-clock timeout and response-size cap."""
    timeout = validate_timeout(timeout)
    parsed = _validate_url(url)
    deadline = time.monotonic() + timeout
    handlers = [_HttpOnlyRedirectHandler(deadline, timeout)]
    if parsed.hostname in ("127.0.0.1", "localhost", "::1"):
        handlers.insert(0, urllib.request.ProxyHandler({}))
    opener = urllib.request.build_opener(*handlers)
    req = urllib.request.Request(
        url,
        method="GET",
        headers={"Accept": "application/json", "User-Agent": "kiln-release-publish"},
    )
    try:
        with opener.open(req, timeout=timeout) as resp:
            status = getattr(resp, "status", None)
            if status is None:
                status = resp.getcode()
            if status != 200:
                raise HealthRequestError(f"HTTP {status}")
            chunks = []
            total = 0
            reader = getattr(resp, "read1", resp.read)
            while True:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise HealthRequestError(f"request timed out after {timeout:g}s")
                _set_response_timeout(resp, remaining)
                chunk = reader(min(4096, MAX_BODY_BYTES + 1 - total))
                if not chunk:
                    break
                total += len(chunk)
                if total > MAX_BODY_BYTES:
                    raise MalformedHealthError(f"health response exceeded {MAX_BODY_BYTES} bytes")
                chunks.append(chunk)
            if getattr(resp, "length", None):
                raise HealthRequestError("incomplete HTTP response")
            return b"".join(chunks)
    except (HealthRequestError, MalformedHealthError):
        raise
    except urllib.error.HTTPError as exc:
        reason = f" {exc.reason}" if exc.reason else ""
        try:
            exc.close()
        except Exception:  # noqa: BLE001
            pass
        raise HealthRequestError(f"HTTP {exc.code}{reason}") from exc
    except urllib.error.URLError as exc:
        if isinstance(exc.reason, (TimeoutError, socket.timeout)) or "timed out" in str(exc.reason).lower():
            raise HealthRequestError(f"request timed out after {timeout:g}s") from exc
        raise HealthRequestError(f"request failed: {exc.reason}") from exc
    except (TimeoutError, socket.timeout) as exc:
        raise HealthRequestError(f"request timed out after {timeout:g}s") from exc
    except (http.client.HTTPException, OSError) as exc:
        if "timed out" in str(exc).lower():
            raise HealthRequestError(f"request timed out after {timeout:g}s") from exc
        raise HealthRequestError(f"request failed: {exc}") from exc


def has_mcp_sdk(folder, version):
    """True when folder holds the files tools/mcp-host/deploy.sh requires for version."""
    if not folder or not version:
        return False
    base_version = version.split("+", 1)[0]
    root = Path(folder)
    try:
        return (root / "sdk" / "kiln").is_file() and (root / "sdk" / f"kiln-mcp-data-{base_version}.zip").is_file()
    except OSError:
        return False


def _format_deploy_command(target_dir, host=None, *, quote_dir=True):
    if not quote_dir:
        dir_arg = target_dir
    elif target_dir.startswith("~/"):
        dir_arg = "~/" + shlex.quote(target_dir[2:])
    else:
        dir_arg = shlex.quote(target_dir)
    host_arg = f" --host {shlex.quote(host)}" if host else ""
    return f"{DEPLOY_SCRIPT} {dir_arg}{host_arg}"


def deploy_guidance(
    target_version,
    *,
    release_version=None,
    release_dir=None,
    host=None,
    url=DEFAULT_HEALTH_URL,
    confirmed_behind=True,
):
    """Point the operator at tools/mcp-host/deploy.sh for the release that actually carries that SDK."""
    release_base = release_version.split("+", 1)[0] if release_version else None
    if target_version:
        base_version = target_version.split("+", 1)[0]
        if release_dir and (not release_base or release_base == base_version) and has_mcp_sdk(release_dir, base_version):
            cmd = _format_deploy_command(str(release_dir), host)
            if confirmed_behind:
                return f"Redeploy the hosted MCP program from {base_version}: {cmd}"
            return f"Inspect {url}; if the hosted MCP program is behind {base_version}, redeploy from {base_version}: {cmd}"
        if release_dir:
            sibling = Path(release_dir).parent / f"kiln-{base_version}"
            if has_mcp_sdk(sibling, base_version):
                cmd = _format_deploy_command(str(sibling), host)
                extra = f" (not {release_base})" if release_base and release_base != base_version else ""
                if confirmed_behind:
                    return f"Redeploy the hosted MCP program from the {base_version} release folder that carries that SDK{extra}: {cmd}"
                return (
                    f"Inspect {url}; if the hosted MCP program is behind {base_version}, "
                    f"redeploy from the {base_version} release folder that carries that SDK{extra}: {cmd}"
                )
        cmd = _format_deploy_command(f"~/Kiln-release/kiln-{base_version}", host)
        if release_base and release_base != base_version:
            extra = f" (not {release_base})"
        elif release_dir and release_base == base_version:
            extra = f" ({release_dir} lacks sdk/kiln or sdk/kiln-mcp-data-{base_version}.zip)"
        else:
            extra = ""
        if confirmed_behind:
            return f"Redeploy the hosted MCP program from the {base_version} release folder that carries that SDK{extra}: {cmd}"
        return (
            f"Inspect {url}; if the hosted MCP program is behind {base_version}, "
            f"redeploy from the {base_version} release folder that carries that SDK{extra}: {cmd}"
        )

    if release_dir and release_base and has_mcp_sdk(release_dir, release_base):
        cmd = _format_deploy_command(str(release_dir), host)
        return f"Inspect {url}; if the hosted MCP program needs updating for {release_base}, run: {cmd}"
    cmd = _format_deploy_command("~/Kiln-release/kiln-<sdk-release>", host, quote_dir=False)
    if release_dir and release_base:
        return (
            f"Inspect {url}; {release_base} does not carry an SDK, so if the hosted MCP program is behind, "
            f"redeploy from the release folder that carries the active SDK: {cmd}"
        )
    return f"Inspect {url}; if the hosted MCP program is behind, redeploy from the release folder that carries the active SDK: {cmd}"


def evaluate_health(
    program,
    bundle,
    *,
    url=DEFAULT_HEALTH_URL,
    expected_bundle=None,
    release_version=None,
    release_dir=None,
    host=None,
):
    """Compare program and active/expected bundle versions and return (ok, message)."""
    if expected_bundle == "":
        expected_bundle = None
    if expected_bundle is not None and not valid_version(expected_bundle):
        raise ValueError(f"invalid expected bundle version: {expected_bundle!r}")

    target_bundle = bundle
    if expected_bundle is not None and compare_versions(expected_bundle, bundle) > 0:
        target_bundle = expected_bundle

    cmp_active = compare_versions(program, bundle)
    cmp_target = compare_versions(program, target_bundle)

    if cmp_target < 0:
        guidance = deploy_guidance(
            target_bundle,
            release_version=release_version,
            release_dir=release_dir,
            host=host,
            url=url,
            confirmed_behind=True,
        )
        if cmp_active < 0:
            if target_bundle != bundle:
                detail = f"program {program} is older than active data bundle {bundle} and hosted data bundle {target_bundle}"
            else:
                detail = f"program {program} is older than active data bundle {bundle}"
        else:
            detail = (
                f"program {program} is older than hosted data bundle {target_bundle} "
                f"(active bundle is currently {bundle}; reloads within a minute)"
            )
        return (
            False,
            f"WARNING: HOSTED MCP PROGRAM IS OLDER THAN DATA BUNDLE ({url}): {detail}. "
            f"The player release itself is unaffected. {guidance}",
        )

    if target_bundle != bundle:
        if cmp_target == 0:
            return (
                True,
                f"hosted MCP health OK ({url}): program {program} matches hosted data bundle {target_bundle} "
                f"(active bundle is currently {bundle}; reloads within a minute)",
            )
        return (
            True,
            f"hosted MCP health OK ({url}): program {program} is newer than hosted data bundle {target_bundle} "
            f"(active bundle is currently {bundle}; reloads within a minute)",
        )
    if cmp_active == 0:
        return True, f"hosted MCP health OK ({url}): program {program} matches active data bundle {bundle}"
    return True, f"hosted MCP health OK ({url}): program {program} is newer than active data bundle {bundle}"


def check_health(
    url=DEFAULT_HEALTH_URL,
    *,
    timeout=DEFAULT_TIMEOUT,
    expected_bundle=None,
    release_version=None,
    release_dir=None,
    host=None,
    dry_run=False,
):
    """Run the read-only hosted MCP health check and return (ok, message)."""
    timeout = validate_timeout(timeout)
    if expected_bundle == "":
        expected_bundle = None
    if expected_bundle is not None and not valid_version(expected_bundle):
        raise ValueError(f"invalid expected bundle version: {expected_bundle!r}")

    try:
        _validate_url(url)
    except HealthRequestError as exc:
        guidance = deploy_guidance(
            expected_bundle,
            release_version=release_version,
            release_dir=release_dir,
            host=host,
            url=url,
            confirmed_behind=False,
        )
        return (
            False,
            f"WARNING: HOSTED MCP HEALTH CHECK FAILED ({url}): {exc}. "
            f"The player release itself is unaffected. {guidance}",
        )

    if dry_run:
        return (
            True,
            f"would check {url} (read-only, timeout {timeout:g}s) that the hosted MCP program is not older than its active data bundle",
        )

    try:
        raw = fetch_health(url, timeout=timeout)
        program, bundle = parse_health_payload(raw)
    except HealthRequestError as exc:
        guidance = deploy_guidance(
            expected_bundle,
            release_version=release_version,
            release_dir=release_dir,
            host=host,
            url=url,
            confirmed_behind=False,
        )
        return (
            False,
            f"WARNING: HOSTED MCP HEALTH CHECK FAILED ({url}): {exc}. "
            f"The player release itself is unaffected. {guidance}",
        )
    except MalformedHealthError as exc:
        guidance = deploy_guidance(
            expected_bundle,
            release_version=release_version,
            release_dir=release_dir,
            host=host,
            url=url,
            confirmed_behind=False,
        )
        return (
            False,
            f"WARNING: HOSTED MCP HEALTH RESPONSE MALFORMED ({url}): {exc}. "
            f"The player release itself is unaffected. {guidance}",
        )

    return evaluate_health(
        program,
        bundle,
        url=url,
        expected_bundle=expected_bundle,
        release_version=release_version,
        release_dir=release_dir,
        host=host,
    )


def main(argv=None):
    parser = argparse.ArgumentParser(description="Read-only post-publication hosted MCP health check.")
    parser.add_argument("--url", default=DEFAULT_HEALTH_URL, help=f"Health endpoint URL (default: {DEFAULT_HEALTH_URL})")
    parser.add_argument("--timeout", default=str(DEFAULT_TIMEOUT), help=f"Bounded request timeout in seconds (default: {DEFAULT_TIMEOUT:g}, max {MAX_TIMEOUT:g})")
    parser.add_argument("--expected-bundle", default="", help="Optional bundle version moved or kept during this publication")
    parser.add_argument("--release-version", default="", help="Release version currently being published")
    parser.add_argument("--release-dir", default="", help="Release folder currently being published")
    parser.add_argument("--host", default="", help="SSH host for tools/mcp-host/deploy.sh guidance")
    parser.add_argument("--dry-run", action="store_true", help="Print what would be checked without making any network request")
    args = parser.parse_args(argv)
    try:
        ok, message = check_health(
            args.url,
            timeout=args.timeout,
            expected_bundle=args.expected_bundle or None,
            release_version=args.release_version or None,
            release_dir=args.release_dir or None,
            host=args.host or None,
            dry_run=args.dry_run,
        )
    except ValueError as exc:
        print(f"mcp_health: {exc}", file=sys.stderr)
        return 2
    stream = sys.stdout if ok else sys.stderr
    print(message, file=stream)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
