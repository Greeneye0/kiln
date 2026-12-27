# SPDX-License-Identifier: MIT
"""What a start says about itself: its log's own words, its capability rows and its error lines, beside those of the last release."""
import json
import re
import time

from lab import seen

# capability rows that a release took away on purpose: { "row": "why, and since which version" }. Anything else that is gone is a fault
GONE = {}
QUIET_S = 3  # rows come one after another while the server's first steps run


def rows_at_rest(lab):
    """The capability rows, once their list has been the same for some seconds: how many are available, and the state of each."""
    file, was, since = lab.bench.folder / "kiln/state/capabilities.json", None, time.monotonic()

    def rests():
        nonlocal was, since
        now = file.read_bytes() if file.is_file() else None
        if now != was:
            was, since = now, time.monotonic()
        return was is not None and time.monotonic() - since >= QUIET_S
    lab.until("the capability rows did not come to rest", rests, 60)
    rows = {r["name"]: r["state"] if r["state"] == "available" else f"{r['state']}: {r.get('reasonText', '')}" for r in json.loads(was)["capabilities"]}
    return dict(available=sum(state == "available" for state in rows.values()), rows=rows)


def booted(record, start):
    """The lines that Kiln's guide for server owners tells them to look for, and no mod that failed."""
    log, j = record.log(start), seen.Facts()
    if not log.strip():
        j.fact("an empty kiln.log", None)
        return j
    said = re.findall(r"build [0-9a-f]{64}: (.*)|(safe idle: .*)", log)
    j.fact("no line \"build <hash>: verified\"" + "".join(f"; it says \"{a or b}\"" for a, b in said[:1]), any(a.startswith("verified") for a, _ in said))
    j.fact("no line \"boot complete\"", "boot complete; handing control to the game" in log)
    mods = re.search(r"mods: (\d+) loaded, (\d+) failed, (\d+) skipped", log)
    j.fact("no line about its mods" if not mods else f"{mods[2]} mods failed and {mods[3]} were skipped", bool(mods) and mods[2] == mods[3] == "0")
    return j


def rows_kept(record, this, last):
    """Every row that works in the last release works in this one, as `rows_at_rest` kept them."""
    j = seen.Facts()
    for name, state in last["rows"].items():
        if state == "available" and name not in GONE:
            now = this["rows"].get(name, "absent")
            j.fact(f"{name} is {now}", now == "available")
    return j


def no_new_errors(record, this, last):
    """Error lines, without the numbers in them: those of the last release are known."""
    def kinds(start):
        return {re.sub(r"0x[0-9a-f]+|\d+", "N", x): x for x in seen.errors(record.log(start))}
    known, j = kinds(last), seen.Facts()
    j.fact("an empty kiln.log", True if record.log(this).strip() else None)
    for kind, line in kinds(this).items():
        j.fact(line, kind in known)
    return j
