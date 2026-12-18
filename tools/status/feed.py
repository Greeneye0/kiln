#!/usr/bin/env python3
"""CLI for atomically maintaining Kiln Launcher's live status feed (feed.json, format 1).

Zero third-party dependencies (standard library only). Safe for production operators and release/pack publish hooks.

Play's widget carousel (0.2.0-dev.33.17; launcher/src-tauri/src/status_feed.rs, launcher/src/shell/PlayWidgets.tsx) is the
optional `widgets` key, additive to format 1 (older launchers ignore it):

  "widgets": {"rotateSeconds": 8, "slides": [
    {"id": "news", "type": "news"},              latest.<player's channel>: version, headline, "What's new" (notesUrl)
    {"id": "lastPlayed", "type": "lastPlayed"},  the world played last and the server joined last (the player's PC)
    {"id": "jam", "type": "card", "kicker": "Event", "title": "Build jam", "body": "...", "actionLabel": "Details",
     "actionUrl": "https://frostdev.io/...", "channels": [...], "distributions": [...], "minVersion": "...",
     "maxVersion": "...", "startsAt": "...Z", "expiresAt": "...Z"},
    {"id": "host-ad", "type": "sponsored", "title": "...", "body": "...", "actionLabel": "Visit", "actionUrl": "https://...",
     "imageUrl": "https://cdn.frostdev.io/...", "reserved": true, + the same targets and dates as a card}]}

Data only: plain text, one https link per card (opened in the player's browser). Without the key the launcher shows news
then last played; `slides: []` turns the slot off. Each slide hides itself while it has nothing to say (no release on the
player's channel, no world played yet).

A sponsored slide (owner, 33.17: the slot also holds an ad spot) is a card the launcher always labels "Sponsored", with its
link's domain shown; its link may go to any https host, its picture only to https://frostdev.io or https://cdn.frostdev.io
(the launcher's CSP allows no other). At most one shows: the `reserved` one when it is for the player, else the first that
is. No tracking: the launcher never reports a view or a click and opens the link exactly as given. Operators:

  feed.py widgets set FILE [--rotate-seconds N] [--builtins [news] [lastPlayed]]   create / tune (empty --builtins: none)
  feed.py widgets add-card FILE --id ID --title T [--kicker K] [--body B] [--action-label L --action-url URL]
                               [--channels ...] [--distributions ...] [--min-version V] [--max-version V]
                               [--starts-at ISO] [--expires-at ISO] [--first]     add or replace a card by id
  feed.py widgets add-sponsored FILE --id ID --title T [--body B] [--action-label L --action-url URL]
                               [--image-url https://cdn.frostdev.io/...] [--reserved] [targets and dates as add-card]
  feed.py widgets remove FILE --id ID      feed.py widgets order FILE ID [ID ...]      (listed first, the rest after)
  feed.py widgets list FILE                feed.py widgets clear FILE   (drop the key: the launcher's defaults again)

A release's news line: `set-release --headline TEXT` (the release flow passes `feed.py headline <latest.json>`: the notes'
lead up to its colon, or the first change it lists when the lead is only "a ... release for Kiln, the modding framework
for Enshrouded"). No marker comment in the notes: the site and the launcher show the notes' lead as text.
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import os
import re
import sys
import tempfile
from pathlib import Path
from typing import Any

SUPPORTED_FORMAT = 1
CHANNELS = ("stable", "dev", "beta")
DISTRIBUTIONS = ("direct", "nexus")
SEVERITIES = ("info", "warning", "critical")
DEFAULT_POLL_SECONDS = {"min": 60, "max": 180}
SHA256_RE = re.compile(r"^[0-9a-fA-F]{64}$")
ID_RE = re.compile(r"^[a-z0-9][a-z0-9._-]{1,63}$")
MAX_FEED_BYTES = 256 * 1024

# Play widgets (must match launcher/src-tauri/src/status_feed.rs; the launcher cuts longer text, this CLI refuses it)
WIDGET_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
WIDGET_TYPES = ("news", "lastPlayed", "card", "sponsored")
BUILTIN_WIDGETS = ("news", "lastPlayed")
MAX_WIDGET_SLIDES = 8
ROTATE_SECONDS = (4, 60)
DEFAULT_ROTATE_SECONDS = 8
WIDGET_TEXT_MAX = {"kicker": 32, "title": 80, "body": 200, "actionLabel": 32}
# the feed's text each type carries (a sponsored slide's label is the launcher's own "Sponsored", never the feed's kicker)
WIDGET_TEXT_KEYS = {"card": ("kicker", "title", "body", "actionLabel"), "sponsored": ("title", "body", "actionLabel")}
# a sponsored slide's picture: these hosts only (status_feed.rs SPONSORED_IMAGE_HOSTS, the launcher's CSP img-src)
SPONSORED_IMAGE_HOSTS = ("frostdev.io", "cdn.frostdev.io")
HEADLINE_MAX = 160
CONTROL_RE = re.compile(r"[\x00-\x1f\x7f-\x9f\u200b-\u200f\u202a-\u202e\u2060-\u2069\ufeff]")
# a slide's dates: what the launcher's parser (kiln_manage::util::parse_rfc3339) and its WebView's Date.parse both read
RFC3339_RE = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$", re.ASCII)
VERSION_FIELD_MAX = 64


class FeedError(Exception):
    """Raised when input arguments or an existing feed document fail validation."""


def now_utc_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def parse_iso_timestamp(value: str, field: str) -> datetime:
    raw = value.strip()
    if not raw:
        raise FeedError(f"{field}: timestamp must not be empty")
    normalized = raw[:-1] + "+00:00" if raw.endswith("Z") else raw
    try:
        dt = datetime.fromisoformat(normalized)
    except ValueError as exc:
        raise FeedError(f"{field}: invalid ISO-8601 timestamp {value!r}") from exc
    if dt.tzinfo is None:
        raise FeedError(f"{field}: timestamp {value!r} must include a timezone (for example Z or +00:00)")
    return dt


def validate_iso_timestamp(value: str, field: str) -> str:
    parse_iso_timestamp(value, field)
    return value.strip()


def validate_https_url(value: str, field: str) -> str:
    raw = value.strip()
    if raw != value or not raw.startswith("https://"):
        raise FeedError(f"{field}: URL must start with https:// ({value!r})")
    if any(ch.isspace() or ord(ch) < 0x20 or ord(ch) == 0x7F for ch in raw):
        raise FeedError(f"{field}: URL must not contain whitespace or control characters")
    rest = raw[len("https://") :]
    authority = rest.split("/", 1)[0]
    if not authority or "@" in authority or "?" in authority or "#" in authority or authority.startswith("["):
        raise FeedError(f"{field}: URL has invalid authority ({value!r})")
    host = authority.split(":", 1)[0]
    if "." not in host or host.startswith(".") or host.endswith(".") or host.lower() == "localhost":
        raise FeedError(f"{field}: URL host must be a public domain name ({value!r})")
    return raw


def validate_sha256(value: str, field: str) -> str:
    raw = value.strip()
    if not SHA256_RE.fullmatch(raw):
        raise FeedError(f"{field}: expected 64 hex characters, got {value!r}")
    return raw.lower()


def parse_csv_enum(values: list[str] | None, allowed: tuple[str, ...], field: str, default: list[str]) -> list[str]:
    if not values:
        return list(default)
    out: list[str] = []
    for item in values:
        for part in item.split(","):
            tok = part.strip().lower()
            if not tok:
                continue
            if tok not in allowed:
                raise FeedError(f"{field}: invalid value {tok!r}; expected one of {', '.join(allowed)}")
            if tok not in out:
                out.append(tok)
    if not out:
        raise FeedError(f"{field}: must not be empty")
    return out


def empty_feed() -> dict[str, Any]:
    return {
        "format": SUPPORTED_FORMAT,
        "updatedAt": now_utc_iso(),
        "pollSeconds": dict(DEFAULT_POLL_SECONDS),
        "latest": {"stable": None, "dev": None, "beta": None},
        "packs": None,
        "announcements": [],
    }


def validate_feed_doc(doc: Any) -> list[str]:
    problems: list[str] = []
    if not isinstance(doc, dict):
        return ["root must be a JSON object"]
    if doc.get("format") != SUPPORTED_FORMAT:
        problems.append(f"format must be {SUPPORTED_FORMAT}, got {doc.get('format')!r}")

    updated_at = doc.get("updatedAt")
    if updated_at is not None:
        if not isinstance(updated_at, str):
            problems.append("updatedAt must be an ISO string or null")
        else:
            try:
                validate_iso_timestamp(updated_at, "updatedAt")
            except FeedError as exc:
                problems.append(str(exc))

    poll = doc.get("pollSeconds")
    if poll is not None:
        if not isinstance(poll, dict):
            problems.append("pollSeconds must be an object")
        else:
            pmin = poll.get("min")
            pmax = poll.get("max")
            if not isinstance(pmin, int) or isinstance(pmin, bool) or not (60 <= pmin <= 3600):
                problems.append(f"pollSeconds.min must be an integer in 60..3600, got {pmin!r}")
            if not isinstance(pmax, int) or isinstance(pmax, bool) or not (60 <= pmax <= 3600):
                problems.append(f"pollSeconds.max must be an integer in 60..3600, got {pmax!r}")
            if isinstance(pmin, int) and isinstance(pmax, int) and pmax < pmin:
                problems.append(f"pollSeconds.max ({pmax}) must be >= pollSeconds.min ({pmin})")

    latest = doc.get("latest")
    if latest is not None:
        if not isinstance(latest, dict):
            problems.append("latest must be an object")
        else:
            for ch in CHANNELS:
                entry = latest.get(ch)
                if entry is None:
                    continue
                if not isinstance(entry, dict):
                    problems.append(f"latest.{ch} must be an object or null")
                    continue
                ver = entry.get("version")
                if not isinstance(ver, str) or not ver.strip():
                    problems.append(f"latest.{ch}.version must be a non-empty string")
                if entry.get("summary") is not None and not isinstance(entry["summary"], str):
                    problems.append(f"latest.{ch}.summary must be a string or null")
                headline = entry.get("headline")
                if headline is not None:
                    if not isinstance(headline, str) or not headline.strip():
                        problems.append(f"latest.{ch}.headline must be a non-empty string or null")
                    else:
                        problems.extend(text_problems(headline, f"latest.{ch}.headline", HEADLINE_MAX))
                for key in ("publishedAt",):
                    if entry.get(key) is not None:
                        if not isinstance(entry[key], str):
                            problems.append(f"latest.{ch}.{key} must be a string or null")
                        else:
                            try:
                                validate_iso_timestamp(entry[key], f"latest.{ch}.{key}")
                            except FeedError as exc:
                                problems.append(str(exc))
                notes_url = entry.get("notesUrl")
                if notes_url is not None:
                    if not isinstance(notes_url, str):
                        problems.append(f"latest.{ch}.notesUrl must be a string or null")
                    else:
                        try:
                            validate_https_url(notes_url, f"latest.{ch}.notesUrl")
                        except FeedError as exc:
                            problems.append(str(exc))

    packs = doc.get("packs")
    if packs is not None:
        if not isinstance(packs, dict):
            problems.append("packs must be an object or null")
        else:
            if packs.get("updatedAt") is not None:
                if not isinstance(packs["updatedAt"], str):
                    problems.append("packs.updatedAt must be a string or null")
                else:
                    try:
                        validate_iso_timestamp(packs["updatedAt"], "packs.updatedAt")
                    except FeedError as exc:
                        problems.append(str(exc))
            if packs.get("indexSha256") is not None:
                if not isinstance(packs["indexSha256"], str):
                    problems.append("packs.indexSha256 must be a string or null")
                else:
                    try:
                        validate_sha256(packs["indexSha256"], "packs.indexSha256")
                    except FeedError as exc:
                        problems.append(str(exc))
            if packs.get("latestBuild") is not None and not isinstance(packs["latestBuild"], str):
                problems.append("packs.latestBuild must be a string or null")

    anns = doc.get("announcements")
    if anns is not None:
        if not isinstance(anns, list):
            problems.append("announcements must be a list")
        else:
            seen_ids: set[str] = set()
            for idx, ann in enumerate(anns):
                prefix = f"announcements[{idx}]"
                if not isinstance(ann, dict):
                    problems.append(f"{prefix} must be an object")
                    continue
                aid = ann.get("id")
                if not isinstance(aid, str) or not aid.strip():
                    problems.append(f"{prefix}.id must be a non-empty string")
                elif aid in seen_ids:
                    problems.append(f"{prefix}.id {aid!r} is duplicated")
                else:
                    seen_ids.add(aid)
                sev = ann.get("severity")
                if sev not in SEVERITIES:
                    problems.append(f"{prefix}.severity must be one of {SEVERITIES}, got {sev!r}")
                title = ann.get("title")
                if not isinstance(title, str) or not title.strip():
                    problems.append(f"{prefix}.title must be a non-empty string")
                action_url = ann.get("actionUrl")
                if action_url is not None:
                    if not isinstance(action_url, str):
                        problems.append(f"{prefix}.actionUrl must be a string or null")
                    else:
                        try:
                            validate_https_url(action_url, f"{prefix}.actionUrl")
                        except FeedError as exc:
                            problems.append(str(exc))
                for str_key in ("body", "actionLabel", "minVersion", "maxVersion"):
                    if ann.get(str_key) is not None and not isinstance(ann[str_key], str):
                        problems.append(f"{prefix}.{str_key} must be a string or null")
                for list_key, allowed in (("channels", CHANNELS), ("distributions", DISTRIBUTIONS)):
                    val = ann.get(list_key)
                    if val is not None:
                        if not isinstance(val, list) or any(v not in allowed for v in val):
                            problems.append(f"{prefix}.{list_key} must only contain {allowed}")
                parsed_ts: dict[str, datetime] = {}
                for ts_key in ("startsAt", "expiresAt"):
                    if ann.get(ts_key) is not None:
                        if not isinstance(ann[ts_key], str):
                            problems.append(f"{prefix}.{ts_key} must be a string or null")
                        else:
                            try:
                                parsed_ts[ts_key] = parse_iso_timestamp(ann[ts_key], f"{prefix}.{ts_key}")
                            except FeedError as exc:
                                problems.append(str(exc))
                if "startsAt" in parsed_ts and "expiresAt" in parsed_ts and parsed_ts["expiresAt"] <= parsed_ts["startsAt"]:
                    problems.append(f"{prefix}.expiresAt must be later than startsAt")
                for bool_key in ("dismissible", "notify"):
                    if bool_key in ann and not isinstance(ann[bool_key], bool):
                        problems.append(f"{prefix}.{bool_key} must be a boolean")

    if doc.get("widgets") is not None:
        problems.extend(widgets_problems(doc["widgets"]))
    return problems


def text_problems(value: str, field: str, limit: int) -> list[str]:
    out: list[str] = []
    if CONTROL_RE.search(value):
        out.append(f"{field}: no line breaks, control or invisible characters (plain one-line text)")
    if len(value) > limit:
        out.append(f"{field}: {len(value)} characters, at most {limit}")
    return out


def widgets_problems(widgets: Any) -> list[str]:
    """Strict operator-side checks of the `widgets` key (the launcher itself skips bad slides one by one)."""
    if not isinstance(widgets, dict):
        return ["widgets must be an object or null"]
    problems: list[str] = []
    rot = widgets.get("rotateSeconds")
    if rot is not None and (not isinstance(rot, int) or isinstance(rot, bool) or not (ROTATE_SECONDS[0] <= rot <= ROTATE_SECONDS[1])):
        problems.append(f"widgets.rotateSeconds must be an integer in {ROTATE_SECONDS[0]}..{ROTATE_SECONDS[1]}, got {rot!r}")
    slides = widgets.get("slides")
    if not isinstance(slides, list):
        return problems + ["widgets.slides must be a list ([] turns the slot off)"]
    if len(slides) > MAX_WIDGET_SLIDES:
        problems.append(f"widgets.slides: {len(slides)} slides, at most {MAX_WIDGET_SLIDES}")
    seen: set[str] = set()
    for idx, sl in enumerate(slides):
        prefix = f"widgets.slides[{idx}]"
        if not isinstance(sl, dict):
            problems.append(f"{prefix} must be an object")
            continue
        sid = sl.get("id")
        if not isinstance(sid, str) or not WIDGET_ID_RE.fullmatch(sid):
            problems.append(f"{prefix}.id must be 1..64 letters, digits, '.', '_' or '-', starting with a letter or digit")
        elif sid in seen:
            problems.append(f"{prefix}.id {sid!r} is duplicated")
        else:
            seen.add(sid)
        kind = sl.get("type")
        if kind not in WIDGET_TYPES:
            problems.append(f"{prefix}.type must be one of {WIDGET_TYPES}, got {kind!r}")
            continue
        text_keys = WIDGET_TEXT_KEYS.get(kind, ())
        for key, limit in WIDGET_TEXT_MAX.items():
            val = sl.get(key)
            if val is None:
                continue
            if key not in text_keys:
                if kind == "sponsored":
                    problems.append(f"{prefix}.{key}: a sponsored slide's label is the launcher's own (\"Sponsored\")")
                else:
                    problems.append(f"{prefix}.{key}: only a card carries text ({kind} draws its own words)")
            elif not isinstance(val, str) or not val.strip():
                problems.append(f"{prefix}.{key} must be a non-empty string or null")
            else:
                problems.extend(text_problems(val, f"{prefix}.{key}", limit))
        if text_keys and not (isinstance(sl.get("title"), str) and sl["title"].strip()):
            problems.append(f"{prefix}.title is required for a {kind}")
        url = sl.get("actionUrl")
        if url is not None:
            if not text_keys:
                problems.append(f"{prefix}.actionUrl: only a card or a sponsored slide carries a link")
            elif not isinstance(url, str):
                problems.append(f"{prefix}.actionUrl must be a string or null")
            else:
                try:
                    validate_widget_url(url, f"{prefix}.actionUrl")
                except FeedError as exc:
                    problems.append(str(exc))
        image = sl.get("imageUrl")
        if image is not None:
            if kind != "sponsored":
                problems.append(f"{prefix}.imageUrl: only a sponsored slide carries a picture")
            elif not isinstance(image, str):
                problems.append(f"{prefix}.imageUrl must be a string or null")
            else:
                try:
                    validate_sponsored_image_url(image, f"{prefix}.imageUrl")
                except FeedError as exc:
                    problems.append(str(exc))
        if "reserved" in sl:
            if kind != "sponsored":
                problems.append(f"{prefix}.reserved: only a sponsored slide can hold the slot")
            elif not isinstance(sl["reserved"], bool):
                problems.append(f"{prefix}.reserved must be a boolean")
        if (sl.get("actionUrl") is None) != (sl.get("actionLabel") is None):
            problems.append(f"{prefix}: actionLabel and actionUrl go together")
        for list_key, allowed in (("channels", CHANNELS), ("distributions", DISTRIBUTIONS)):
            val = sl.get(list_key)
            if val is not None and (not isinstance(val, list) or any(v not in allowed for v in val)):
                problems.append(f"{prefix}.{list_key} must only contain {allowed}")
        for str_key in ("minVersion", "maxVersion"):
            val = sl.get(str_key)
            if val is not None and (not isinstance(val, str) or not val.strip() or len(val.strip().encode("utf-8")) > VERSION_FIELD_MAX):
                problems.append(f"{prefix}.{str_key} must be a version string (at most {VERSION_FIELD_MAX} bytes) or null")
        parsed_ts: dict[str, datetime] = {}
        for ts_key in ("startsAt", "expiresAt"):
            val = sl.get(ts_key)
            if val is None:
                continue
            if not isinstance(val, str):
                problems.append(f"{prefix}.{ts_key} must be a string or null")
                continue
            if not RFC3339_RE.fullmatch(val):
                problems.append(f"{prefix}.{ts_key} must be RFC 3339 with seconds and a zone, like 2026-12-24T18:00:00Z (got {val!r})")
                continue
            try:
                parsed_ts[ts_key] = parse_iso_timestamp(val, f"{prefix}.{ts_key}")
            except FeedError as exc:
                problems.append(str(exc))
        if "startsAt" in parsed_ts and "expiresAt" in parsed_ts and parsed_ts["expiresAt"] <= parsed_ts["startsAt"]:
            problems.append(f"{prefix}.expiresAt must be later than startsAt")
    reserved = [sl.get("id") for sl in slides if isinstance(sl, dict) and sl.get("type") == "sponsored" and sl.get("reserved") is True]
    if len(reserved) > 1:
        problems.append(f"widgets.slides: at most one sponsored slide is reserved, got {reserved}")
    return problems


def validate_widget_url(value: str, field: str) -> str:
    """A slide's link as the launcher keeps it: the notices' https rule, and printable ASCII only (status_feed.rs
    is_safe_https_url drops anything else)."""
    raw = validate_https_url(value, field)
    if any(not (0x21 <= ord(ch) <= 0x7E) or ch == "\\" for ch in raw):
        raise FeedError(f"{field}: URL must be printable ASCII without backslashes (use punycode and %-escapes): {value!r}")
    return raw


def validate_sponsored_image_url(value: str, field: str) -> str:
    """A sponsored slide's picture: https on exactly one of SPONSORED_IMAGE_HOSTS (no port, no userinfo), so showing it
    contacts no third party."""
    raw = validate_widget_url(value, field)
    authority = re.split(r"[/?#]", raw[len("https://") :], maxsplit=1)[0]
    if authority.lower() not in SPONSORED_IMAGE_HOSTS:
        raise FeedError(f"{field}: a sponsored picture must be on {' or '.join('https://' + h for h in SPONSORED_IMAGE_HOSTS)} "
                        f"(no port), not {authority!r}")
    return raw


def load_feed(path: Path, create_if_missing: bool) -> dict[str, Any]:
    if not path.exists():
        if create_if_missing:
            return empty_feed()
        raise FeedError(f"{path}: file does not exist")
    text = path.read_text(encoding="utf-8")
    if not text.strip():
        if create_if_missing:
            return empty_feed()
        raise FeedError(f"{path}: file is empty")
    try:
        doc = json.loads(text)
    except json.JSONDecodeError as exc:
        raise FeedError(f"{path}: invalid JSON: {exc}") from exc
    problems = validate_feed_doc(doc)
    if problems:
        raise FeedError(f"{path}: validation failed: {'; '.join(problems)}")
    # Ensure canonical skeleton keys exist (even if present as null) while keeping unknown future fields untouched.
    if doc.get("pollSeconds") is None:
        doc["pollSeconds"] = dict(DEFAULT_POLL_SECONDS)
    if doc.get("latest") is None:
        doc["latest"] = {}
    latest = doc["latest"]
    for ch in CHANNELS:
        latest.setdefault(ch, None)
    doc.setdefault("packs", None)
    if doc.get("announcements") is None:
        doc["announcements"] = []
    return doc


def write_feed_atomic(path: Path, doc: dict[str, Any]) -> None:
    problems = validate_feed_doc(doc)
    if problems:
        raise FeedError(f"refusing to write invalid feed: {'; '.join(problems)}")
    payload = json.dumps(doc, indent=2, ensure_ascii=False) + "\n"
    if len(payload.encode("utf-8")) > MAX_FEED_BYTES:
        raise FeedError(f"refusing to write feed exceeding {MAX_FEED_BYTES // 1024} KiB limit")
    parent = path.parent
    parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{path.name}.", suffix=".tmp", dir=str(parent))
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            handle.write(payload)
            handle.flush()
            os.fsync(handle.fileno())
        os.chmod(tmp_path, 0o644)
        os.replace(tmp_path, path)
    except Exception:
        try:
            tmp_path.unlink(missing_ok=True)
        except OSError:
            pass
        raise


def cmd_set_release(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=True)
    published_at = validate_iso_timestamp(args.published_at, "--published-at") if args.published_at else now_utc_iso()
    notes_url = validate_https_url(args.notes_url, "--notes-url") if args.notes_url else None
    version = args.version.strip()
    if not version:
        raise FeedError("--version must not be empty")
    entry: dict[str, Any] = {
        "version": version,
        "publishedAt": published_at,
        "summary": args.summary if args.summary is not None else None,
        "notesUrl": notes_url,
    }
    if args.headline is not None and clean_line(args.headline):
        # cut like the launcher does rather than refused: the release flow passes a derived line and must not fail on it
        entry["headline"] = cut_words(clean_line(args.headline), HEADLINE_MAX)
    doc["latest"][args.channel] = entry
    doc["updatedAt"] = now_utc_iso()
    write_feed_atomic(path, doc)
    print(f"set latest.{args.channel} = {version} in {path}")
    return 0


def cmd_set_packs(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=True)
    updated_at = validate_iso_timestamp(args.updated_at, "--updated-at")
    index_sha256 = validate_sha256(args.index_sha256, "--index-sha256") if args.index_sha256 else None
    latest_build = args.latest_build.strip() if args.latest_build and args.latest_build.strip() else None
    doc["packs"] = {
        "updatedAt": updated_at,
        "indexSha256": index_sha256,
        "latestBuild": latest_build,
    }
    doc["updatedAt"] = now_utc_iso()
    write_feed_atomic(path, doc)
    print(f"set packs.updatedAt = {updated_at} in {path}")
    return 0


def cmd_announce_add(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=True)
    aid = args.id.strip()
    title = args.title.strip()
    if not ID_RE.fullmatch(aid):
        raise FeedError("--id must be 2..64 lowercase letters, digits, '.', '_', or '-', starting with a letter or digit")
    if not title:
        raise FeedError("--title must not be empty")
    action_label = args.action_label.strip() if args.action_label else None
    action_url = validate_https_url(args.action_url, "--action-url") if args.action_url else None
    if action_url and not action_label:
        raise FeedError("--action-label is required when --action-url is provided")
    if action_label and not action_url:
        raise FeedError("--action-url is required when --action-label is provided")
    starts_at = validate_iso_timestamp(args.starts_at, "--starts-at") if args.starts_at else None
    expires_at = validate_iso_timestamp(args.expires_at, "--expires-at") if args.expires_at else None
    if starts_at and expires_at and parse_iso_timestamp(expires_at, "--expires-at") <= parse_iso_timestamp(starts_at, "--starts-at"):
        raise FeedError("--expires-at must be later than --starts-at")
    channels = parse_csv_enum(args.channels, CHANNELS, "--channels", list(CHANNELS))
    distributions = parse_csv_enum(args.distributions, DISTRIBUTIONS, "--distributions", list(DISTRIBUTIONS))

    entry = {
        "id": aid,
        "severity": args.severity,
        "title": title,
        "body": args.body,
        "actionLabel": action_label,
        "actionUrl": action_url,
        "channels": channels,
        "distributions": distributions,
        "minVersion": args.min_version.strip() if args.min_version else None,
        "maxVersion": args.max_version.strip() if args.max_version else None,
        "dismissible": not args.non_dismissible,
        "notify": bool(args.notify),
        "startsAt": starts_at,
        "expiresAt": expires_at,
    }
    anns = [a for a in doc.get("announcements", []) if a.get("id") != aid]
    anns.append(entry)
    doc["announcements"] = anns
    doc["updatedAt"] = now_utc_iso()
    write_feed_atomic(path, doc)
    print(f"added announcement {aid!r} ({args.severity}) in {path}")
    return 0


def cmd_announce_remove(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=False)
    before = len(doc["announcements"])
    doc["announcements"] = [a for a in doc["announcements"] if a.get("id") != args.id]
    removed = before - len(doc["announcements"])
    doc["updatedAt"] = now_utc_iso()
    write_feed_atomic(path, doc)
    print(f"removed {removed} announcement(s) matching {args.id!r} in {path}")
    return 0


def cmd_announce_clear(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=False)
    count = len(doc["announcements"])
    doc["announcements"] = []
    doc["updatedAt"] = now_utc_iso()
    write_feed_atomic(path, doc)
    print(f"cleared {count} announcement(s) in {path}")
    return 0


def cmd_announce_list(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=False)
    anns = doc["announcements"]
    if not anns:
        print("(no announcements)")
        return 0
    for ann in anns:
        ch = ",".join(ann.get("channels") or [])
        dist = ",".join(ann.get("distributions") or [])
        print(f"{ann['id']}\t{ann['severity']}\t[{ch}]\t[{dist}]\t{ann['title']}")
    return 0


# ---------------------------------------------------------------- Play widgets

def clean_line(text: str) -> str:
    """One plain line: control and invisible characters out, whitespace runs one space."""
    return " ".join(CONTROL_RE.sub(" ", text).split())


def cut_words(text: str, limit: int) -> str:
    if len(text) <= limit:
        return text
    keep = text[: limit - 1]
    space = keep.rfind(" ")
    if space >= limit // 2:
        keep = keep[:space]
    return keep.rstrip(" ,;:.-") + "\u2026"


MD_LINK_RE = re.compile(r"\[([^\]]*)\]\([^)]*\)")
# the release notes' usual lead: "A fix release for Kiln, the modding framework for Enshrouded: <change>, <change>, ..."
FRAMEWORK_LEAD_RE = re.compile(r"\bframework for Enshrouded\b", re.IGNORECASE)


def first_item(text: str) -> str:
    """`text` up to its first ", " or "; " outside brackets (the first change of a list)."""
    depth = 0
    for i, ch in enumerate(text):
        if ch in "([":
            depth += 1
        elif ch in ")]" and depth:
            depth -= 1
        elif depth == 0 and ch in ",;" and text[i + 1 : i + 2] == " ":
            return text[:i]
    return text


def headline_from_notes(notes: str) -> str | None:
    """A release's news line from its notes, as plain text of at most HEADLINE_MAX characters: the first paragraph (not a
    heading), its first sentence, up to a colon; when that part only says "a ... release for Kiln, the modding framework
    for Enshrouded", the first change listed after the colon instead.

    Deliberately no marker comment to read a hand-written line from: frostdev.io's release pages and the launcher's
    release-notes window show the notes' lead as text, so a comment there would show to players."""
    para: list[str] = []
    for raw in notes.splitlines():
        line = raw.strip()
        if not line:
            if para:
                break
            continue
        if line.startswith(("#", "<!--", "---", "|", "```")):
            if para:
                break
            continue
        para.append(line)
    if not para:
        return None
    text = MD_LINK_RE.sub(r"\1", " ".join(para))
    text = re.sub(r"[*_`]+", "", text)
    text = clean_line(text)
    end = text.find(". ")
    sentence = text if end < 0 else text[:end]
    head, colon, rest = sentence.partition(": ")
    if colon and FRAMEWORK_LEAD_RE.search(head) and first_item(rest).strip(" .:"):
        text = first_item(rest).strip(" .:")
        text = text[:1].upper() + text[1:]
    else:
        text = head.rstrip(" .:")
    return cut_words(text, HEADLINE_MAX) if text else None


def cmd_headline(args: argparse.Namespace) -> int:
    path = Path(args.source)
    try:
        text = path.read_text(encoding="utf-8")
    except OSError as exc:
        raise FeedError(f"{path}: {exc}") from exc
    if path.suffix.lower() == ".json":
        try:
            text = json.loads(text).get("notes") or ""
        except (json.JSONDecodeError, AttributeError) as exc:
            raise FeedError(f"{path}: not an update manifest with notes: {exc}") from exc
    headline = headline_from_notes(text)
    if headline:
        print(headline)
    return 0


def default_widgets() -> dict[str, Any]:
    return {"rotateSeconds": DEFAULT_ROTATE_SECONDS, "slides": [{"id": b, "type": b} for b in BUILTIN_WIDGETS]}


def load_widgets(doc: dict[str, Any]) -> dict[str, Any]:
    if not isinstance(doc.get("widgets"), dict):
        doc["widgets"] = default_widgets()
    return doc["widgets"]


def save_widgets(path: Path, doc: dict[str, Any], message: str) -> int:
    doc["updatedAt"] = now_utc_iso()
    write_feed_atomic(path, doc)
    print(f"{message} in {path}")
    return 0


def cmd_widgets_set(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=True)
    w = load_widgets(doc)
    if args.rotate_seconds is not None:
        w["rotateSeconds"] = args.rotate_seconds
    if args.builtins is not None:
        wanted: list[str] = []
        for item in args.builtins:
            for tok in (t.strip() for t in item.split(",")):
                if not tok:
                    continue
                if tok not in BUILTIN_WIDGETS:
                    raise FeedError(f"--builtins: {tok!r} is not a built-in slide ({', '.join(BUILTIN_WIDGETS)})")
                if tok not in wanted:
                    wanted.append(tok)
        kept = [sl for sl in w["slides"] if sl.get("type") not in BUILTIN_WIDGETS or sl.get("type") in wanted]
        have = {sl.get("type") for sl in kept}
        ids = {sl.get("id") for sl in kept}
        for b in wanted:
            if b not in have:
                if b in ids:
                    raise FeedError(f"--builtins: a slide already has the id {b!r}")
                kept.append({"id": b, "type": b})
        w["slides"] = kept
    return save_widgets(path, doc, f"widgets: rotateSeconds {w.get('rotateSeconds', DEFAULT_ROTATE_SECONDS)}, slides {[sl.get('id') for sl in w['slides']]}")


def cmd_widgets_add_card(args: argparse.Namespace) -> int:
    return add_text_slide(args, "card")


def cmd_widgets_add_sponsored(args: argparse.Namespace) -> int:
    return add_text_slide(args, "sponsored")


def add_text_slide(args: argparse.Namespace, kind: str) -> int:
    """`widgets add-card` and `widgets add-sponsored`: add or replace a text slide by id (validated, atomic)."""
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=True)
    sid = args.id.strip()
    if not WIDGET_ID_RE.fullmatch(sid):
        raise FeedError("--id must be 1..64 letters, digits, '.', '_' or '-', starting with a letter or digit")
    if sid in BUILTIN_WIDGETS:
        raise FeedError(f"--id {sid!r} is a built-in slide's id")
    card: dict[str, Any] = {"id": sid, "type": kind}
    for key, val in (("kicker", getattr(args, "kicker", None)), ("title", args.title), ("body", args.body), ("actionLabel", args.action_label)):
        if val is None:
            continue
        line = clean_line(val)
        if not line:
            raise FeedError(f"--{re.sub(r'([A-Z])', lambda m: '-' + m.group(1).lower(), key)} must not be empty")
        card[key] = line
    if args.action_url:
        card["actionUrl"] = validate_widget_url(args.action_url, "--action-url")
    if ("actionUrl" in card) != ("actionLabel" in card):
        raise FeedError("--action-label and --action-url go together")
    if kind == "sponsored":
        if args.image_url:
            card["imageUrl"] = validate_sponsored_image_url(args.image_url, "--image-url")
        if args.reserved:
            card["reserved"] = True
    if args.channels:
        card["channels"] = parse_csv_enum(args.channels, CHANNELS, "--channels", list(CHANNELS))
    if args.distributions:
        card["distributions"] = parse_csv_enum(args.distributions, DISTRIBUTIONS, "--distributions", list(DISTRIBUTIONS))
    if args.min_version:
        card["minVersion"] = args.min_version.strip()
    if args.max_version:
        card["maxVersion"] = args.max_version.strip()
    if args.starts_at:
        card["startsAt"] = validate_iso_timestamp(args.starts_at, "--starts-at")
    if args.expires_at:
        card["expiresAt"] = validate_iso_timestamp(args.expires_at, "--expires-at")
    w = load_widgets(doc)
    slides = w["slides"]
    moved = []
    if card.get("reserved"):
        # one reserved sponsored slide: this one takes the slot from any other
        for sl in slides:
            if sl.get("id") != sid and sl.get("reserved") is True:
                sl.pop("reserved")
                moved.append(sl.get("id"))
    at = next((i for i, sl in enumerate(slides) if sl.get("id") == sid), None)
    if at is not None:
        slides[at] = card
        verb = "replaced"
    else:
        if args.first:
            slides.insert(0, card)
        else:
            slides.append(card)
        verb = "added"
    problems = widgets_problems(w)
    if problems:
        raise FeedError("; ".join(problems))
    note = f" (reserved; no longer reserved: {', '.join(map(repr, moved))})" if moved else (" (reserved)" if card.get("reserved") else "")
    what = "sponsored slide" if kind == "sponsored" else "card"
    return save_widgets(path, doc, f"{verb} widget {what} {sid!r}{note}")


def cmd_widgets_remove(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=False)
    w = doc.get("widgets")
    if not isinstance(w, dict):
        raise FeedError("the feed has no widgets key (the launcher shows its defaults)")
    before = len(w["slides"])
    w["slides"] = [sl for sl in w["slides"] if sl.get("id") != args.id]
    if len(w["slides"]) == before:
        raise FeedError(f"no widget slide with id {args.id!r}")
    return save_widgets(path, doc, f"removed widget slide {args.id!r}")


def cmd_widgets_order(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=False)
    w = doc.get("widgets")
    if not isinstance(w, dict):
        raise FeedError("the feed has no widgets key (widgets set creates it)")
    by_id = {sl.get("id"): sl for sl in w["slides"]}
    order: list[str] = []
    for sid in args.ids:
        if sid not in by_id:
            raise FeedError(f"no widget slide with id {sid!r} (have {', '.join(map(str, by_id))})")
        if sid not in order:
            order.append(sid)
    w["slides"] = [by_id[i] for i in order] + [sl for sl in w["slides"] if sl.get("id") not in order]
    return save_widgets(path, doc, f"widget order {[sl.get('id') for sl in w['slides']]}")


def cmd_widgets_list(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=False)
    w = doc.get("widgets")
    if not isinstance(w, dict):
        print("(no widgets key: the launcher shows news, then last played)")
        return 0
    print(f"rotateSeconds {w.get('rotateSeconds', DEFAULT_ROTATE_SECONDS)}")
    if not w["slides"]:
        print("(slides: [] - the slot is off)")
    for sl in w["slides"]:
        extra = []
        for key in ("channels", "distributions"):
            if sl.get(key):
                extra.append(f"{key}={','.join(sl[key])}")
        for key in ("minVersion", "maxVersion", "startsAt", "expiresAt", "imageUrl"):
            if sl.get(key):
                extra.append(f"{key}={sl[key]}")
        if sl.get("reserved") is True:
            extra.append("reserved")
        print("\t".join([sl.get("id", "?"), sl.get("type", "?"), sl.get("title") or "", " ".join(extra)]).rstrip())
    return 0


def cmd_widgets_clear(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=False)
    doc.pop("widgets", None)
    return save_widgets(path, doc, "removed the widgets key (the launcher shows its defaults)")


def cmd_validate(args: argparse.Namespace) -> int:
    path = Path(args.file)
    doc = load_feed(path, create_if_missing=False)
    print(f"OK: {path} (format {doc['format']}, announcements {len(doc['announcements'])})")
    return 0


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="Maintain Kiln Launcher's live status feed (feed.json)")
    sub = p.add_subparsers(dest="cmd", required=True)

    sr = sub.add_parser("set-release", help="Set latest release entry for a channel")
    sr.add_argument("file")
    sr.add_argument("--channel", required=True, choices=CHANNELS)
    sr.add_argument("--version", required=True)
    sr.add_argument("--published-at", default=None)
    sr.add_argument("--summary", default=None)
    sr.add_argument("--notes-url", default=None)
    sr.add_argument("--headline", default=None, help=f"Play's news line for this release (plain text; cut at a word to {HEADLINE_MAX} characters)")
    sr.set_defaults(func=cmd_set_release)

    hl = sub.add_parser("headline", help="Print a release's news line from its notes (Markdown) or update manifest (latest.json)")
    hl.add_argument("source")
    hl.set_defaults(func=cmd_headline)

    sp = sub.add_parser("set-packs", help="Set build pack index metadata")
    sp.add_argument("file")
    sp.add_argument("--updated-at", required=True)
    sp.add_argument("--index-sha256", default=None)
    sp.add_argument("--latest-build", default=None)
    sp.set_defaults(func=cmd_set_packs)

    ann = sub.add_parser("announce", help="Manage active announcements")
    ann_sub = ann.add_subparsers(dest="announce_cmd", required=True)

    aa = ann_sub.add_parser("add", help="Add or replace an announcement by id")
    aa.add_argument("file")
    aa.add_argument("--id", required=True)
    aa.add_argument("--severity", required=True, choices=SEVERITIES)
    aa.add_argument("--title", required=True)
    aa.add_argument("--body", default=None)
    aa.add_argument("--action-label", default=None)
    aa.add_argument("--action-url", default=None)
    aa.add_argument("--channels", nargs="+", default=None)
    aa.add_argument("--distributions", nargs="+", default=None)
    aa.add_argument("--min-version", default=None)
    aa.add_argument("--max-version", default=None)
    aa.add_argument("--starts-at", default=None)
    aa.add_argument("--expires-at", default=None)
    aa.add_argument("--non-dismissible", action="store_true")
    aa.add_argument("--notify", action="store_true")
    aa.set_defaults(func=cmd_announce_add)

    ar = ann_sub.add_parser("remove", help="Remove an announcement by id")
    ar.add_argument("file")
    ar.add_argument("--id", required=True)
    ar.set_defaults(func=cmd_announce_remove)

    ac = ann_sub.add_parser("clear", help="Remove all announcements")
    ac.add_argument("file")
    ac.set_defaults(func=cmd_announce_clear)

    al = ann_sub.add_parser("list", help="List announcements")
    al.add_argument("file")
    al.set_defaults(func=cmd_announce_list)

    wid = sub.add_parser("widgets", help="Manage Play's widget carousel (the `widgets` key)")
    wid_sub = wid.add_subparsers(dest="widgets_cmd", required=True)

    ws = wid_sub.add_parser("set", help="Create the widgets key (news, last played) or change its rotation and built-in slides")
    ws.add_argument("file")
    ws.add_argument("--rotate-seconds", type=int, default=None, help=f"seconds per slide, {ROTATE_SECONDS[0]}..{ROTATE_SECONDS[1]}")
    ws.add_argument("--builtins", nargs="*", default=None, help="built-in slides to keep (news, lastPlayed); none: only cards")
    ws.set_defaults(func=cmd_widgets_set)

    wa = wid_sub.add_parser("add-card", help="Add or replace a text card by id")
    wa.add_argument("file")
    wa.add_argument("--id", required=True)
    wa.add_argument("--title", required=True, help=f"at most {WIDGET_TEXT_MAX['title']} characters")
    wa.add_argument("--kicker", default=None, help=f"small line over the title, at most {WIDGET_TEXT_MAX['kicker']} characters")
    wa.add_argument("--body", default=None, help=f"at most {WIDGET_TEXT_MAX['body']} characters (shown on one or two lines)")
    wa.add_argument("--action-label", default=None, help=f"the link's words, at most {WIDGET_TEXT_MAX['actionLabel']} characters")
    wa.add_argument("--action-url", default=None, help="https link opened in the player's browser")
    wa.add_argument("--channels", nargs="+", default=None)
    wa.add_argument("--distributions", nargs="+", default=None)
    wa.add_argument("--min-version", default=None)
    wa.add_argument("--max-version", default=None)
    wa.add_argument("--starts-at", default=None)
    wa.add_argument("--expires-at", default=None)
    wa.add_argument("--first", action="store_true", help="put a new card first (else last)")
    wa.set_defaults(func=cmd_widgets_add_card)

    wsp = wid_sub.add_parser("add-sponsored", help="Add or replace a sponsored slide by id (labelled \"Sponsored\" by the launcher)")
    wsp.add_argument("file")
    wsp.add_argument("--id", required=True)
    wsp.add_argument("--title", required=True, help=f"at most {WIDGET_TEXT_MAX['title']} characters (name the sponsor)")
    wsp.add_argument("--body", default=None, help=f"at most {WIDGET_TEXT_MAX['body']} characters")
    wsp.add_argument("--action-label", default=None, help=f"the link's words, at most {WIDGET_TEXT_MAX['actionLabel']} characters")
    wsp.add_argument("--action-url", default=None, help="https link to any public host, opened as given in the player's browser (its domain shows on the slide)")
    wsp.add_argument("--image-url", default=None, help=f"picture on {' or '.join('https://' + h for h in SPONSORED_IMAGE_HOSTS)} only")
    wsp.add_argument("--reserved", action="store_true", help="hold the slot for this one (any other loses reserved)")
    wsp.add_argument("--channels", nargs="+", default=None)
    wsp.add_argument("--distributions", nargs="+", default=None)
    wsp.add_argument("--min-version", default=None)
    wsp.add_argument("--max-version", default=None)
    wsp.add_argument("--starts-at", default=None)
    wsp.add_argument("--expires-at", default=None)
    wsp.add_argument("--first", action="store_true", help="put a new one first (else last: news stays first)")
    wsp.set_defaults(func=cmd_widgets_add_sponsored)

    wr = wid_sub.add_parser("remove", help="Remove a slide by id")
    wr.add_argument("file")
    wr.add_argument("--id", required=True)
    wr.set_defaults(func=cmd_widgets_remove)

    wo = wid_sub.add_parser("order", help="Reorder slides: the ids given first, the others after them")
    wo.add_argument("file")
    wo.add_argument("ids", nargs="+")
    wo.set_defaults(func=cmd_widgets_order)

    wl = wid_sub.add_parser("list", help="List the slides")
    wl.add_argument("file")
    wl.set_defaults(func=cmd_widgets_list)

    wc = wid_sub.add_parser("clear", help="Remove the widgets key (the launcher's defaults again)")
    wc.add_argument("file")
    wc.set_defaults(func=cmd_widgets_clear)

    val = sub.add_parser("validate", help="Validate feed.json schema")
    val.add_argument("file")
    val.set_defaults(func=cmd_validate)

    return p


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    try:
        return args.func(args)
    except FeedError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
