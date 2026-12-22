#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Kiln's public roadmap (https://frostdev.io/kiln/roadmap) as part of the release flow.

The roadmap's one source is tools/release/roadmap/roadmap.json (its README says how to write it), in the format of the
site's src/data/kilnRoadmap.json, which this script writes byte for byte. Stdlib only; run it with python3 -I.

    roadmap.py [--source FILE] check VERSION [--notes-dir DIR]
        VERSION has an entry: the first of "upcoming" (the next minor patch, or the next major once nothing is listed
        before it), and the whole file is well-formed. Warns (never fails) when docs/kiln/release-notes/VERSION.md
        has items the entry does not seem to mention. A version already released passes with a notice.
        release.sh runs it before a final build (a missing entry stops the build; a test build only warns).
    roadmap.py [--source FILE] ship VERSION [--date YYYY-MM-DD]
        Moves the entry to "released" with its date (default: the GitHub release's publish time as a New York date),
        drops its status and note, and makes the following upcoming entry "next" (a 0.2.0-dev.N.1 slot only when the
        source lists one: nothing is invented). Shipping a released version again changes nothing. publish.sh runs it
        after the GitHub release and the frostdev.io downloads are published.
    roadmap.py [--source FILE] site CHECKOUT
        Writes CHECKOUT/src/data/kilnRoadmap.json from the source (nothing else).
    roadmap.py [--source FILE] deploy CHECKOUT [--version VERSION] [--yes] [--dry-run]
        In a site checkout (publish.sh: KILN_SITE_DIR, default ~/Work/frostdev.io): refuses a dirty tree or
        another branch than main; git pull --ff-only origin main; stops unless the live revision on loothing-vps
        (readlink /opt/frostdev-public/current) is origin/main (deploying over a newer or different live site would
        drop someone's deploy; undeployed commits that only change the roadmap file, a failed earlier run of this
        command, are the one exception); writes the data, stops when nothing changed; npm ci, npm run check, npm run
        build; commits "Kiln roadmap: VERSION released" (Frostdev identity); pushes; ops/deploy.sh; checks that
        https://frostdev.io/kiln/roadmap shows VERSION as released. --dry-run does everything up to the commit, then
        puts the data file back. Without --yes it asks before the commit.
        The site's place comes from the environment, and only from there (publish.sh also reads
        ~/.config/kiln-release/site.env, lib/site-env.sh): KILN_SITE_LIVE_HOST and KILN_SITE_LIVE_LINK (the server and
        its `current` link; a link naming releases/<commit>-<stage> is read as that commit), KILN_SITE_ORIGIN (the pages:
        ORIGIN/roadmap and ORIGIN/announcements/<id>; default https://frostdev.io/kiln). All three or none, and CHECKOUT
        must be that site's (`where` below). CHECKOUT may be a folder inside a larger repository: then the clean-tree,
        live-revision and build checks look only at that folder and at the repository's design/ folder, and paths are
        read relative to it, so other folders' commits never stop a roadmap deploy.
    roadmap.py where CHECKOUT [--live]
        Checks the site settings and changes nothing (release.sh and publish.sh, before they do anything): the
        KILN_SITE_* values are well-formed, and CHECKOUT is a checkout of the site KILN_SITE_ORIGIN names (the host is
        `site` in its astro.config, and the roadmap page is at ORIGIN's path). --live, for another site than the default
        one: its live revision can be read, is a release and not a preview build, and is a commit CHECKOUT knows.
Exit status: 0 done (or nothing to do), 1 refused or failed (the message says why and what to run), 2 usage.
"""
import argparse
import json
import os
import re
import shlex
import subprocess
import sys
import time
from collections import Counter
from datetime import date as Date, datetime
from pathlib import Path
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
SOURCE = HERE / "roadmap" / "roadmap.json"
NOTES = REPO / "docs" / "kiln" / "release-notes"
README = "tools/release/roadmap/README.md"
SITE_FILE = "src/data/kilnRoadmap.json"
SITE_MARK = "src/lib/kilnRoadmap.ts"
NOTES_SCRIPT = "scripts/kiln-release-notes.mjs"
NOTES_INDEX_FILE = "src/data/kilnReleaseNotes.json"
NOTES_SERIES_DIR = "src/data/kiln-release-notes"
GH_REPO = "frostdev-ops/kiln"
LIVE_HOST = "loothing-vps"
LIVE_LINK = "/opt/frostdev-public/current"
SITE_ORIGIN = "https://frostdev.io/kiln"
PAGE_URL = f"{SITE_ORIGIN}/roadmap"
NOTES_PAGE_BASE = f"{SITE_ORIGIN}/announcements"
NEW_YORK = ZoneInfo("America/New_York")
# what a live link names: releases/<commit>, or releases/<commit>-<stage> (a site deploy that builds a preview and a
# release of one commit)
LIVE_NAME = re.compile(r"([0-9a-f]{40})(?:-(preview|release))?")
SITE_VARS = ("KILN_SITE_ORIGIN", "KILN_SITE_LIVE_HOST", "KILN_SITE_LIVE_LINK")


def is_allowed_site_path(rel):
    return rel in (SITE_FILE, NOTES_INDEX_FILE) or (
        rel.startswith(f"{NOTES_SERIES_DIR}/") and rel.endswith(".json")
    )

# What src/lib/kilnRoadmap.ts accepts.
AREAS = ("launcher", "api", "content", "servers", "compat", "tools", "core")
KINDS = ("new", "improved", "fix")
HELDS = ("all", "hosted", "opt-in")
RELEASED_KEYS = ("version", "date", "title", "summary", "patch", "note", "features")
UPCOMING_KEYS = ("version", "status", "title", "summary", "patch", "note", "features")
FEATURE_KEYS = ("title", "text", "area", "kind", "gamePending", "held", "groundwork", "switchesOn")
SWITCH_KEYS = ("version", "title")  # an item of an upcoming feature's "switchesOn": a released feature that is held
PLANNED_KEYS = ("title", "text", "area", "note")  # a "later" item, and an item of a milestone
MILESTONE_KEYS = ("title", "after", "text", "items")
VERSION = re.compile(r"^(\d+)\.(\d+)\.(\d+)(?:-dev\.(\d+)(?:\.(\d+))?)?$")


class RoadmapError(Exception):
    pass


# ------------------------------------------------------------------------------------------------------- the format
def parse_version(version):
    """0.2.0-dev.29 < 0.2.0-dev.29.1 < 0.2.0-dev.30 < 0.2.0."""
    m = VERSION.fullmatch(version) if isinstance(version, str) else None
    if not m:
        raise RoadmapError(f'"{version}" is not a Kiln version (0.2.0-dev.N, a minor patch 0.2.0-dev.N.M, or N.N.N)')
    a, b, c, dev, patch = m.groups()
    return (int(a), int(b), int(c), int(dev) if dev is not None else 10 ** 9, int(patch or 0))


def is_patch(version):
    m = VERSION.match(version)
    return bool(m and m.group(5) is not None)


def anchor(version):
    """The page's id of a release: dev-29-18."""
    m = re.match(r"^\d+\.\d+\.\d+-(dev\.\d+(?:\.\d+)?)$", version) or re.match(r"^(\d+\.\d+\.\d+)$", version)
    return m.group(1).replace(".", "-")


def real_date(value):
    if not isinstance(value, str) or not re.fullmatch(r"\d{4}-\d{2}-\d{2}", value):
        return False
    try:
        Date.fromisoformat(value)
    except ValueError:
        return False
    return True


def dump(data):
    """The bytes of the source and of the site's file."""
    return json.dumps(data, indent=2, ensure_ascii=False) + "\n"


def load(path):
    try:
        return json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError) as e:
        raise RoadmapError(f"cannot read {path}: {e}")


def site_view(data):
    return {key: data[key] for key in ("released", "upcoming", "later", "milestones")}


def validate(data):
    """Everything the page checks (an unknown area, kind or status, a release listed twice, released ones out of
    order or without a date), plus what the release flow needs: one "next", first, and upcoming in version order."""
    errors = []

    def text(value, where):
        if not isinstance(value, str) or not value.strip():
            errors.append(f"{where} needs a text")

    def feature(f, where):
        if not isinstance(f, dict):
            errors.append(f"{where} is not an object")
            return
        for key in f:
            if key not in FEATURE_KEYS:
                errors.append(f'{where}: unknown field "{key}"')
        text(f.get("title"), f"{where} title")
        text(f.get("text"), f"{where} text")
        if f.get("area") not in AREAS:
            errors.append(f'{where}: unknown area "{f.get("area")}" (one of {", ".join(AREAS)})')
        if f.get("kind", "new") not in KINDS:
            errors.append(f'{where}: unknown kind "{f.get("kind")}" (new, improved or fix)')
        for flag in ("gamePending", "groundwork"):
            if flag in f and not isinstance(f[flag], bool):
                errors.append(f"{where}: {flag} is true or false")
        if "held" in f and f["held"] not in HELDS:
            errors.append(f'{where}: held "{f["held"]}" (all, hosted or opt-in)')

    def release(r, where, keys):
        if not isinstance(r, dict):
            errors.append(f"{where} is not an object")
            return None
        version = r.get("version")
        try:
            parse_version(version)
        except RoadmapError as e:
            errors.append(f"{where}: {e}")
            return None
        for key in r:
            if key not in keys:
                errors.append(f'{version}: unknown field "{key}"')
        text(r.get("title"), f"{version} title")
        text(r.get("summary"), f"{version} summary")
        if "note" in r:
            text(r["note"], f"{version} note")
        if is_patch(version) != (r.get("patch") is True):
            errors.append(f'{version}: "patch": true goes with a minor patch version (0.2.0-dev.N.M) and only there')
        features = r.get("features")
        if not isinstance(features, list) or not features:
            errors.append(f"{version} lists no features")
        else:
            for i, f in enumerate(features):
                feature(f, f"{version} feature {i + 1}")
        return version

    if not isinstance(data, dict) or sorted(data) != ["later", "milestones", "released", "upcoming"]:
        raise RoadmapError('the roadmap is an object with exactly "released", "upcoming", "later" and "milestones"')
    for key, entries in data.items():
        if not isinstance(entries, list):
            raise RoadmapError(f'"{key}" must be a list')
    seen = set()
    released = data["released"]
    upcoming = data["upcoming"]
    for r in released:
        v = release(r, "released", RELEASED_KEYS)
        if v and not real_date(r.get("date")):
            errors.append(f'{v} needs a real date (YYYY-MM-DD), not "{r.get("date")}"')
    for i in range(1, len(released)):
        if not isinstance(released[i - 1], dict) or not isinstance(released[i], dict):
            continue
        a, b = released[i - 1].get("date"), released[i].get("date")
        if real_date(a) and real_date(b) and a < b:
            errors.append(f"released: {released[i - 1].get('version')} is older than {released[i].get('version')}; newest first")
    for i, r in enumerate(upcoming):
        v = release(r, "upcoming", UPCOMING_KEYS)
        if not v:
            continue
        status = r.get("status")
        if status not in ("next", "planned"):
            errors.append(f'{v}: status "{status}" (next or planned)')
        if i == 0 and status != "next":
            errors.append(f'{v}: the first upcoming entry is "next"')
        if i and status == "next":
            errors.append(f'{v}: only the first upcoming entry is "next"')
        if "date" in r:
            errors.append(f"{v}: an upcoming entry has no date")
    # Only use versions and titles as keys once their shape is known.
    if errors:
        raise RoadmapError("the roadmap is not well-formed:\n  " + "\n  ".join(errors))
    for r in released + upcoming:
        v = r["version"]
        if v in seen:
            errors.append(f"{v} is listed twice")
        seen.add(v)
    # "switchesOn": an upcoming feature that switches on released features which are held; ship drops their "held".
    held = Counter((r["version"], f["title"]) for r in released for f in r["features"] if "held" in f)
    scheduled = set()
    for r in released + upcoming:
        for n, f in enumerate(r["features"], 1):
            if "switchesOn" not in f:
                continue
            at = f'{r["version"]} feature {n}'
            items = f["switchesOn"]
            if "date" in r:
                errors.append(f'{at}: "switchesOn" is only on an upcoming feature (ship drops it)')
                continue
            if not isinstance(items, list) or not items:
                errors.append(f'{at}: "switchesOn" needs at least one held feature')
                continue
            for item in items:
                if (not isinstance(item, dict) or sorted(item) != sorted(SWITCH_KEYS)
                        or not all(isinstance(value, str) for value in item.values())):
                    errors.append(f'{at}: a "switchesOn" item needs a version and title as text, not {item!r}')
                    continue
                target = item["version"], item["title"]
                if held[target] != 1:
                    errors.append(f'{at}: "switchesOn" must name exactly one released feature with held, got {target}')
                if target in scheduled:
                    errors.append(f'{at}: "switchesOn" lists {target} more than once')
                scheduled.add(target)
    order = [parse_version(r["version"]) for r in upcoming]
    if order != sorted(order):
        errors.append("upcoming: in version order, the next one first")
    if order and released and order[0] <= parse_version(released[0]["version"]):
        errors.append(f"upcoming: {upcoming[0]['version']} is not newer than the newest released {released[0]['version']}")

    def planned(item, where):
        """A feature with no release: a "later" item, or an item a milestone needs."""
        if not isinstance(item, dict):
            errors.append(f"{where} is not an object")
            return
        for key in item:
            if key not in PLANNED_KEYS:
                errors.append(f'{where}: unknown field "{key}"')
        text(item.get("title"), f"{where} title")
        text(item.get("text"), f"{where} text")
        if item.get("area") not in AREAS:
            errors.append(f'{where}: unknown area "{item.get("area")}"')
        if "note" in item:
            text(item["note"], f"{where} note")

    for i, item in enumerate(data["later"]):
        planned(item, f"later {i + 1}")
    for i, m in enumerate(data["milestones"]):
        if not isinstance(m, dict):
            errors.append(f"milestone {i + 1} is not an object")
            continue
        for key in m:
            if key not in MILESTONE_KEYS:
                errors.append(f'milestone {i + 1}: unknown field "{key}"')
        text(m.get("title"), f"milestone {i + 1} title")
        text(m.get("text"), f"milestone {i + 1} text")
        if "after" not in m or (m["after"] is not None and (not isinstance(m["after"], str) or m["after"] not in seen)):
            errors.append(f'milestone {i + 1}: "after" must be null or a version on the roadmap')
        if "items" in m:
            if not isinstance(m["items"], list) or not m["items"]:
                errors.append(f'milestone {i + 1}: "items" is a list of at least one item (leave it out when it has none)')
            else:
                for j, item in enumerate(m["items"]):
                    planned(item, f"milestone {i + 1} item {j + 1}")
    if errors:
        raise RoadmapError("the roadmap is not well-formed:\n  " + "\n  ".join(errors))


def find(data, version):
    for where in ("released", "upcoming"):
        for i, r in enumerate(data[where]):
            if r["version"] == version:
                return where, i
    return None, None


def missing(version):
    kind = "a minor patch" if is_patch(version) else "a release"
    return (f'{version} has no entry in tools/release/roadmap/roadmap.json: add it to "upcoming" as the first entry '
            f'(status "next", title, summary{", \"patch\": true" if is_patch(version) else ""} and its features, '
            f'player-facing; {kind}, see {README}), commit it, then run this again')


def first_upcoming(data, version):
    """The entry of VERSION, which must be the first upcoming one."""
    where, i = find(data, version)
    if where is None:
        raise RoadmapError(missing(version))
    if i:
        before = ", ".join(r["version"] for r in data["upcoming"][:i])
        raise RoadmapError(
            f"{version} is not the next entry: {before} {'is' if i == 1 else 'are'} listed before it and not released. "
            f"Ship {'it' if i == 1 else 'them'} first, or move {'its' if i == 1 else 'their'} items into {version}'s "
            f"entry and remove {'it' if i == 1 else 'them'} ({README})")
    return data["upcoming"][0]


# ------------------------------------------------------------------------------------------------------------ check
STOP = set("""about after again also before being between both does each every from have here into just like more most
much only other over same some such than that their them then there these they this those through under until very what
when where which while will with without would your kiln kiln's game games mods your now more""".split())


def words(s):
    return {w for w in re.findall(r"[a-z0-9]+", s.lower()) if len(w) >= 4 and w not in STOP}


def note_titles(markdown):
    """The bold titles of the release notes' bullets: "- **Repair for Kiln files your antivirus removed.** ..."."""
    return [t.strip().rstrip(".:!").strip() for t in re.findall(r"^\s*[-*]\s+\*\*(.+?)\*\*", markdown, re.M)]


def unmentioned(entry, markdown):
    feats = [words(f["title"] + " " + f["text"]) for f in entry["features"]]
    out = []
    for title in note_titles(markdown):
        w = words(title)
        if w and not any(len(w & f) >= max(1, (len(w) + 1) // 2) for f in feats):
            out.append(title)
    return out


def check(data, version, notes_dir=NOTES):
    """Raises RoadmapError when VERSION cannot ship as it stands; returns warnings."""
    parse_version(version)
    validate(data)
    where, i = find(data, version)
    if where == "released":
        return [f"{version} is already released on {data['released'][i]['date']}: nothing to ship"]
    entry = first_upcoming(data, version)
    warnings = []
    notes = Path(notes_dir) / f"{version}.md"
    if notes.is_file():
        for title in unmentioned(entry, notes.read_text(encoding="utf-8")):
            warnings.append(f'release notes item not on the roadmap entry of {version}: "{title}" ({notes.name}); '
                            f"add it if players should see it on the roadmap (a warning only)")
    return warnings


# ------------------------------------------------------------------------------------------------------------- ship
def ny_date(iso):
    """GitHub's publish time (UTC) as the date in New York, the date the site's release data uses."""
    return datetime.fromisoformat(iso.replace("Z", "+00:00")).astimezone(NEW_YORK).date().isoformat()


def github_date(version, runner):
    code, out = runner.run(["gh", "release", "view", f"v{version}", "--repo", GH_REPO, "--json", "isDraft,publishedAt"],
                           check=False)
    info = {}
    if code == 0:
        try:
            info = json.loads(out)
        except ValueError:
            info = {}
    if code != 0 or info.get("isDraft") or not info.get("publishedAt"):
        raise RoadmapError(f"v{version} is not published on GitHub ({GH_REPO}) yet, so it has no release date: publish "
                           f"it first, or pass --date YYYY-MM-DD (the New York date it went out)")
    return ny_date(info["publishedAt"])


def ship(data, version, day):
    """Moves VERSION's entry to the released ones on DAY. False when it is released already (nothing changes)."""
    parse_version(version)
    validate(data)
    if find(data, version)[0] == "released":
        return False
    entry = first_upcoming(data, version)
    if not real_date(day):
        raise RoadmapError(f'{version}: the release date is a real YYYY-MM-DD, not "{day}"')
    if data["released"] and day < data["released"][0]["date"]:
        raise RoadmapError(f"{version}: {day} is older than the newest released entry ({data['released'][0]['version']}, "
                           f"{data['released'][0]['date']}); check --date")
    data["upcoming"].pop(0)
    shipped = {"version": version, "date": day, "title": entry["title"], "summary": entry["summary"]}
    if entry.get("patch"):
        shipped["patch"] = True
    # The held features this release switches on stop being held; "switchesOn" itself ends with the release.
    on = {(s["version"], s["title"]) for f in entry["features"] for s in f.get("switchesOn", [])}
    for r in data["released"]:
        for f in r["features"]:
            if (r["version"], f["title"]) in on:
                f.pop("held", None)
    # an upcoming note is about its state, so it ends with the release
    shipped["features"] = [{k: v for k, v in f.items() if k != "switchesOn"} for f in entry["features"]]
    data["released"].insert(0, shipped)
    if data["upcoming"]:
        data["upcoming"][0]["status"] = "next"
    validate(data)
    return True


# ------------------------------------------------------------------------------------------------------------- site
def site_target(env=None):
    """Where the site lives (module docstring): origin, live_host, live_link, page_url, notes_base, label, custom (not the
    default site), env_prefix (the settings in front of a command to run by hand). A refusal never shows a value: it could
    be a secret pasted into the wrong place."""
    env = os.environ if env is None else env
    given = [k for k in SITE_VARS if k in env]
    if given and not all(env.get(k) for k in SITE_VARS):
        raise RoadmapError(f"{', '.join(SITE_VARS)} name the site together: set all three, or none for the default site "
                           f"(missing or empty: {', '.join(k for k in SITE_VARS if not env.get(k))})")
    origin, host, link = (env[k] for k in SITE_VARS) if given else (SITE_ORIGIN, LIVE_HOST, LIVE_LINK)
    origin = origin.rstrip("/")
    if not re.fullmatch(r"(?:[A-Za-z0-9._-]+@)?[A-Za-z0-9][A-Za-z0-9._-]*", host) or host.startswith("-"):
        raise RoadmapError("KILN_SITE_LIVE_HOST is not an ssh host name")
    if not re.fullmatch(r"(?:/[A-Za-z0-9._-]+)+", link):
        raise RoadmapError("KILN_SITE_LIVE_LINK is not an absolute path without a trailing slash")
    if not re.fullmatch(r"https://[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?(?::[0-9]+)?(?:/[A-Za-z0-9_~-][A-Za-z0-9._~-]*)*", origin):
        raise RoadmapError("KILN_SITE_ORIGIN is not an https address (https://HOST or https://HOST/PATH)")
    label = re.sub(r"^https://", "", origin).split("/", 1)[0]
    prefix = "".join(f"{k}={shlex.quote(env[k])} " for k in SITE_VARS) if given else ""
    return {"origin": origin, "live_host": host, "live_link": link, "page_url": f"{origin}/roadmap",
            "notes_base": f"{origin}/announcements", "label": label, "env_prefix": prefix,
            "custom": (origin, host, link) != (SITE_ORIGIN, LIVE_HOST, LIVE_LINK)}


def check_checkout(checkout, target):
    """CHECKOUT is a checkout of the site TARGET names: never one site's data with the other's links."""
    if not (checkout / SITE_MARK).is_file():
        raise RoadmapError(f"{checkout} is not a site checkout (no {SITE_MARK})")
    config = next((p for p in sorted(checkout.glob("astro.config.*")) if p.is_file()), None)
    text = config.read_text(encoding="utf-8") if config else ""
    m = re.search(r"^\s*site:\s*(['\"])https://([^'\"/]+)/?\1", text, re.M)
    if not m:
        raise RoadmapError(f"cannot tell which site {checkout} is a checkout of (no site: 'https://...' in its astro.config)")
    settings = "KILN_SITE_ORIGIN" if target["custom"] else "the default site: KILN_SITE_ORIGIN is not set"
    if m.group(2).lower() != target["label"].lower():
        raise RoadmapError(f"{checkout} is a checkout of {m.group(2)}, but the links would go to {target['label']} "
                           f"({settings}). Set KILN_SITE_DIR and the other KILN_SITE_* for one site")
    page = Path("src/pages", *target["origin"].split("/")[3:], "roadmap.astro")
    if not (checkout / page).is_file():
        raise RoadmapError(f"{target['page_url']} is not a page of {checkout} (no {page}): is the path in "
                           f"KILN_SITE_ORIGIN right?")


def read_live(target, runner):
    """(commit, stage) of the release the live link names; stage is None for releases/<commit>."""
    host, link = target["live_host"], target["live_link"]
    code, out = runner.run(["ssh", "-o", "BatchMode=yes", host, "readlink", link], check=False)
    name = LIVE_NAME.fullmatch(out.strip().rsplit("/", 1)[-1])
    if code != 0 or not name:
        raise RoadmapError(f"cannot read the live revision (ssh {host} readlink {link}): {out.strip()}")
    return name.groups()


def where(checkout, runner, live=False, env=None):
    """The settings name one site, and CHECKOUT is its; changes nothing but CHECKOUT's origin/* refs (a fetch, when the
    live commit is not there yet)."""
    checkout = Path(checkout).resolve()
    target = site_target(env)
    check_checkout(checkout, target)
    if not target["custom"]:
        return target
    print(f"site: {target['origin']} (checkout {checkout}, live {target['live_host']}:{target['live_link']})")
    if live:
        commit, stage = read_live(target, runner)
        if stage == "preview":
            raise RoadmapError(f"{target['label']} serves a preview build ({commit[:8]}), not a release: the links would "
                               f"go to a site that is not open. Open it first")
        known = ["git", "cat-file", "-e", f"{commit}^{{commit}}"]
        if runner.run(known, cwd=checkout, check=False)[0] != 0:
            runner.run(["git", "fetch", "origin"], cwd=checkout)
            if runner.run(known, cwd=checkout, check=False)[0] != 0:
                raise RoadmapError(f"the live site is {commit[:8]}, a revision {checkout} does not have: another site's "
                                   f"live link, or a deploy from an unpushed tree")
    return target


def write_site(data, checkout):
    """Writes CHECKOUT/src/data/kilnRoadmap.json; False when it already holds exactly that."""
    checkout = Path(checkout)
    if not (checkout / SITE_MARK).is_file():
        raise RoadmapError(f"{checkout} is not a site checkout (no {SITE_MARK})")
    validate(data)
    path = checkout / SITE_FILE
    new = dump(site_view(data)).encode("utf-8")
    if path.is_file() and path.read_bytes() == new:
        return False
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(new)
    return True


# ----------------------------------------------------------------------------------------------------------- deploy
class Runner:
    """Runs a command, printing it first. stream: the output goes straight to the terminal (npm, ops/deploy.sh)."""

    def run(self, cmd, cwd=None, check=True, stream=False):
        print("$ " + " ".join(shlex.quote(str(c)) for c in cmd), flush=True)
        try:
            if stream:
                p = subprocess.run(cmd, cwd=cwd)
                out = ""
            else:
                p = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True)
                out = p.stdout if p.returncode == 0 else p.stdout + p.stderr
        except FileNotFoundError:
            p, out = subprocess.CompletedProcess(cmd, 127), f"{cmd[0]}: not found"
        if check and p.returncode != 0:
            raise RoadmapError(f"failed ({p.returncode}): {' '.join(map(str, cmd))}\n{out.strip()}".rstrip())
        return p.returncode, out


def tty_ask(question):
    if not sys.stdin.isatty():
        print(f"{question} -> no (not a terminal; pass --yes)")
        return False
    return input(f"{question} [y/N] ").strip().lower() in ("y", "yes")


def step(text):
    print(f"\n== roadmap deploy: {text}", flush=True)


def deploy(data, checkout, version, runner, yes=False, dry_run=False, ask=tty_ask, sleep=time.sleep, notes_dir=NOTES,
           env=None):
    checkout = Path(checkout).resolve()
    target = site_target(env)
    check_checkout(checkout, target)
    live_host, live_link, page_url, notes_base = (target[k] for k in ("live_host", "live_link", "page_url", "notes_base"))
    validate(data)
    version = version or data["released"][0]["version"]
    where, release_idx = find(data, version)
    if where != "released":
        raise RoadmapError(f"{version} is not released in the roadmap source: run roadmap.py ship {version} first")
    release_date = data["released"][release_idx]["date"]

    def git(*args, check=True):
        return runner.run(["git", *args], cwd=checkout, check=check)

    step(f"site checkout {checkout} (dry run)" if dry_run else f"site checkout {checkout}")
    # A checkout inside a larger repository (prefix "site/"): only its own folder and the repository's design/ build the
    # site, so only they are checked (a pathspec that matches nothing is fine); git prints paths from the repository's
    # top, read here relative to the checkout (None: outside it).
    prefix = git("rev-parse", "--show-prefix")[1].strip()
    scope = ["--", f":(top){prefix.rstrip('/')}", ":(top)design"] if prefix else []

    def local(path):
        path = path.strip().strip('"')
        return path[len(prefix):] if path.startswith(prefix) else None

    dirty = git("status", "--porcelain", "--untracked-files=all", *scope)[1].strip()
    if dirty:
        raise RoadmapError(f"{checkout} is not clean (commit or stash first; the deploy ships a clean, committed "
                           f"tree):\n{dirty}")
    branch = git("rev-parse", "--abbrev-ref", "HEAD")[1].strip()
    if branch != "main":
        raise RoadmapError(f"{checkout} is on {branch}, not main: switch to main first")

    step("git pull --ff-only origin main")
    git("pull", "--ff-only", "origin", "main")
    head = git("rev-parse", "HEAD")[1].strip()
    origin = git("rev-parse", "origin/main")[1].strip()
    if head != origin:
        raise RoadmapError(f"{checkout} has commits origin/main does not ({head[:8]} vs origin/main {origin[:8]}): "
                           f"push or drop them first")

    step(f"live revision ({live_host}:{live_link}) against origin/main")
    live, _ = read_live(target, runner)
    pending = False  # undeployed roadmap-only commits (an earlier run that failed after its commit)
    if live != origin:
        if git("cat-file", "-e", f"{live}^{{commit}}", check=False)[0] != 0:
            raise RoadmapError(f"the live site is {live[:8]}, a revision origin/main does not have (deployed from an "
                               f"unpushed tree?). Deploying now would drop that deploy: find who deployed it and get "
                               f"it pushed, then run this again")
        if git("merge-base", "--is-ancestor", origin, live, check=False)[0] == 0:
            raise RoadmapError(f"the live site {live[:8]} is ahead of origin/main {origin[:8]}: someone deployed "
                               f"commits that are not pushed. Get them pushed, then run this again")
        if git("merge-base", "--is-ancestor", live, origin, check=False)[0] != 0:
            raise RoadmapError(f"the live site {live[:8]} and origin/main {origin[:8]} have gone different ways: "
                               f"sort that out by hand (docs/public-pages.md), then run this again")
        changed = [local(p) for p in git("diff", "--name-only", live, origin, *scope)[1].splitlines() if p.strip()]
        count = git("rev-list", "--count", f"{live}..{origin}")[1].strip()
        if prefix and not changed:
            # the commits since the live one change other folders of the repository, nothing this site builds from
            print(f"origin/main has {count} commit(s) since the live {live[:8]}, none in {prefix} or design/: the live "
                  f"site is origin/main's")
        elif not changed or any(p is None or not is_allowed_site_path(p) for p in changed):
            raise RoadmapError(f"origin/main has {count} commit(s) the live site {live[:8]} does not have yet, beyond "
                               f"the roadmap: they would go live with it. Deploy them on purpose first (ops/deploy.sh "
                               f"after a review) or ask who pushed them, then run this again")
        else:
            pending = True
            print(f"origin/main has {count} undeployed commit(s) that change only roadmap/release-notes data: they go live now")
    else:
        print(f"live = origin/main = {origin[:8]}")

    step(f"write {SITE_FILE}")
    path = checkout / SITE_FILE
    before_files = {SITE_FILE: path.read_bytes() if path.is_file() else None}
    changed = write_site(data, checkout)
    notes_synced = False
    notes_script = checkout / NOTES_SCRIPT
    notes_md = Path(notes_dir) / f"{version}.md"
    if notes_script.is_file() and notes_md.is_file():
        step(f"sync release notes for {version}")
        notes_index_path = checkout / NOTES_INDEX_FILE
        before_files[NOTES_INDEX_FILE] = notes_index_path.read_bytes() if notes_index_path.is_file() else None
        series_root = checkout / NOTES_SERIES_DIR
        if series_root.is_dir():
            for existing_series in series_root.glob("*.json"):
                rel_series = f"{NOTES_SERIES_DIR}/{existing_series.name}"
                before_files[rel_series] = existing_series.read_bytes()
        runner.run(
            ["node", NOTES_SCRIPT, "--file", str(notes_md), "--version", version, "--date", release_date],
            cwd=checkout,
        )
        notes_synced = True
        if series_root.is_dir():
            for now_series in series_root.glob("*.json"):
                rel_series = f"{NOTES_SERIES_DIR}/{now_series.name}"
                before_files.setdefault(rel_series, None)

    changed_paths = [
        rel for rel, prev in before_files.items()
        if ((checkout / rel).read_bytes() if (checkout / rel).is_file() else None) != prev
    ]
    if not changed_paths and not pending:
        print(f"{SITE_FILE} already holds the roadmap: nothing to deploy")
        return 0
    print("changed" if changed_paths else "unchanged (the undeployed commit holds it)")

    def restore():
        for rel, prev in before_files.items():
            target = checkout / rel
            if prev is None:
                target.unlink(missing_ok=True)
            else:
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(prev)

    try:
        if changed_paths:
            print(git("diff", "--stat", "--", *changed_paths)[1].rstrip())
        step("npm ci && npm run check && npm run build")
        runner.run(["npm", "ci"], cwd=checkout, stream=True)
        runner.run(["npm", "run", "check"], cwd=checkout, stream=True)
        runner.run(["npm", "run", "build"], cwd=checkout, stream=True)
        others = [line[3:].strip() for line in git("status", "--porcelain", "--untracked-files=all", *scope)[1].splitlines()
                  if line.strip()]
        others = [p for p in others if local(p) is None or not is_allowed_site_path(local(p))]
        if others:
            raise RoadmapError("the build changed other files than the roadmap: " + ", ".join(others))
        only_roadmap = changed_paths == [SITE_FILE]
        message = f"Kiln roadmap: {version} released" if only_roadmap else f"Kiln roadmap and release notes: {version} released"
        # the site checkout's own git identity (its history is the owner's), no override
        commit = ["git", "commit", "-q", "-m", message, "--", *changed_paths]
        if dry_run:
            step("dry run: stops before the commit")
            if changed_paths:
                print("would run: " + " ".join(shlex.quote(c) for c in commit))
            print("would run: git push origin HEAD:main")
            print("would run: bash ops/deploy.sh")
            print(f"would check: {page_url} shows {version} (#{anchor(version)}) as released")
            if notes_synced:
                print(f"would check: {notes_base}/{anchor(version)} is live")
            restore()
            print(f"{SITE_FILE} put back as it was")
            return 0
        if not yes and not ask(f"Commit {message!r}, push to origin main and deploy {target['label']}?"):
            restore()
            print(f"not deployed; {SITE_FILE} put back as it was")
            return 1
    except BaseException:
        restore()
        raise

    if changed_paths:
        step(f"commit: {message}")
        runner.run(["git", "add", "--", *changed_paths], cwd=checkout)
        runner.run(commit, cwd=checkout)
    step("git push origin HEAD:main")
    code, out = runner.run(["git", "push", "origin", "HEAD:main"], cwd=checkout, check=False)
    if code != 0:
        raise RoadmapError(f"the push failed (the commit is in {checkout}, not pushed): {out.strip()}\n"
                           f"Fix it, then: git -C {checkout} push origin HEAD:main && (cd {checkout} && ops/deploy.sh)")
    step("ops/deploy.sh")
    code, _ = runner.run(["bash", "ops/deploy.sh"], cwd=checkout, check=False, stream=True)
    if code != 0:
        raise RoadmapError(f"ops/deploy.sh failed (the roadmap commit is pushed). Retry: {target['env_prefix']}python3 -I "
                           f"{Path(__file__)} "
                           f"deploy {checkout} --version {version} (it deploys pushed roadmap-only commits), or "
                           f"(cd {checkout} && ops/deploy.sh)")
    step(f"check {page_url}")
    shows = re.compile(r'<details\b[^>]*\bid="' + re.escape(anchor(version)) + r'"[^>]*\bdata-status="released"')
    for attempt in range(4):
        code, page = runner.run(["curl", "-fsSL", "--max-time", "60", f"{page_url}?v={version}"], check=False)
        if code == 0 and shows.search(page):
            print(f"{page_url} shows {version} as released")
            if notes_synced:
                notes_url = f"{notes_base}/{anchor(version)}"
                ncode, _ = runner.run(["curl", "-fsSI", "--max-time", "30", notes_url], check=False)
                if ncode == 0:
                    print(f"{notes_url} is live")
                else:
                    print(f"WARNING: {notes_url} did not answer yet (a cache?); roadmap deploy succeeded", file=sys.stderr)
            return 0
        if attempt < 3:
            sleep(15)
    raise RoadmapError(f"deployed, but {page_url} does not show {version} (#{anchor(version)}) as released yet "
                       f"(a cache?). Look at the page; the deploy itself went through")


# -------------------------------------------------------------------------------------------------------------- cli
def main(argv=None):
    p = argparse.ArgumentParser(prog="roadmap.py", description="Kiln's roadmap on its site in the release flow")
    p.add_argument("--source", type=Path, default=SOURCE, help="the roadmap source (default %(default)s)")
    sub = p.add_subparsers(dest="cmd", required=True)
    c = sub.add_parser("check", help="VERSION has its entry and the file is well-formed")
    c.add_argument("version")
    c.add_argument("--notes-dir", type=Path, default=NOTES)
    s = sub.add_parser("ship", help="move VERSION to the released ones")
    s.add_argument("version")
    s.add_argument("--date", help="YYYY-MM-DD (default: the GitHub publish time as a New York date)")
    w = sub.add_parser("site", help="write CHECKOUT/src/data/kilnRoadmap.json")
    w.add_argument("checkout", type=Path)
    d = sub.add_parser("deploy", help="update, build, commit, push and deploy the site checkout")
    d.add_argument("checkout", type=Path)
    d.add_argument("--version", help="for the commit message and the page check (default: the newest released)")
    d.add_argument("--yes", action="store_true", help="do not ask before the commit")
    d.add_argument("--dry-run", action="store_true", help="everything up to the commit, then put the file back")
    h = sub.add_parser("where", help="check the site settings (KILN_SITE_*) against CHECKOUT; changes nothing")
    h.add_argument("checkout", type=Path)
    h.add_argument("--live", action="store_true", help="also read the live revision, when it is not the default site")
    args = p.parse_args(argv)
    try:
        if args.cmd == "where":
            where(args.checkout, Runner(), live=args.live)
            return 0
        data = load(args.source)
        if args.cmd == "check":
            for warning in check(data, args.version, args.notes_dir):
                print(f"WARNING: {warning}", file=sys.stderr)
            print(f"roadmap: {args.version} ok")
        elif args.cmd == "ship":
            validate(data)
            if find(data, args.version)[0] == "released":
                print(f"roadmap: {args.version} is already released on "
                      f"{data['released'][find(data, args.version)[1]]['date']}: nothing changed")
                return 0
            first_upcoming(data, args.version)  # before asking GitHub
            day = args.date or github_date(args.version, Runner())
            ship(data, args.version, day)
            args.source.write_text(dump(data), encoding="utf-8")
            nxt = data["upcoming"][0]["version"] if data["upcoming"] else "nothing"
            print(f"roadmap: {args.version} released on {day} in {args.source}; next is {nxt}")
        elif args.cmd == "site":
            changed = write_site(data, args.checkout)
            print(f"roadmap: {args.checkout / SITE_FILE} {'written' if changed else 'unchanged'}")
        elif args.cmd == "deploy":
            return deploy(data, args.checkout, args.version, Runner(), yes=args.yes, dry_run=args.dry_run)
    except RoadmapError as e:
        print(f"roadmap: {e}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
