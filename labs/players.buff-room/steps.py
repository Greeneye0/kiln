# SPDX-License-Identifier: MIT
"""Log-line checks for players.buff-room that ignore buff-room-lab's own JSON output."""
import re
from lab import seen


def _kiln_lines(record, start):
    """Lines of kiln.log from start `start` that were written by Kiln itself, not by buff-room-lab."""
    return [line for line in record.log(start).splitlines() if "[mod:buff-room-lab]" not in line]


def refusal_logged(record, start=1):
    """True when Kiln logged a 128/128 buff-slot refusal naming at least one holder from buff-room-lab."""
    lines = _kiln_lines(record, start)
    hits = [
        ln for ln in lines
        if "buff slots full 128/128" in ln and "holders:" in ln
        and re.search(r"\[\d+\] Lab (?:Hidden|Visible|Saved) ", ln)
    ]
    j = seen.Facts()
    j.fact(f"start {start}: {len(hits)} refusal line(s) with holder names", len(hits) >= 1)
    return j


def saved_overflow_logged(record, start=1):
    """True when Kiln logged the >16 saved buffs warning (once per player/session) during start `start`."""
    lines = _kiln_lines(record, start)
    hits = [
        ln for ln in lines
        if "saved buffs over 16 (" in ln and "will end on leaving" in ln
    ]
    j = seen.Facts()
    j.fact(f"start {start}: {len(hits)} saved-overflow warning line(s)", len(hits) == 1)
    return j


def captured_buffs(record, prep, start=1):
    """Compare successful game captures during this save with the exact 16 resolvable IDs, including banked ones."""
    log = "\n".join(character_records(record, start))
    ordered = prep["live_ids"].split(",")
    live = set(ordered)
    window = set(prep["window_ids"].split(","))
    expected = set(prep["stock_ids"].split(","))
    banked = expected - window
    extras = iter(i for i in ordered if i in banked)
    selected = [i if i in expected else next(extras, None) for i in prep["window_ids"].split(",")]
    found = re.findall(r"player=(\d+) records=(\d+) ids=([0-9a-f,]*)", log)
    rows = [(int(n), ids.split(",") if ids else []) for entity, n, ids in found if int(entity) == prep["entity"]]
    j = seen.Facts()
    j.fact(f"start {start}: native captures {len(rows)}, banked stock {len(banked)}, records {rows}",
           len(ordered) == len(live) == 40 and len(window) == len(expected) == 16 and window <= live and
           expected <= live and bool(banked) and bool(rows) and
           all(len(ids) == n <= 38 and len(set(ids)) == n and [i for i in ids if i in live] == selected
               for n, ids in rows))
    return j


def character_records(record, start=1):
    """Show the server's actual records between PREP_SAVE and the next snapshot in a lab query."""
    log = record.log(start).partition("buff-room-lab: PREP_SAVE ")[2].partition("buff-room-lab: SNAP ")[0]
    return [line.partition("labbot: captured ")[2] for line in log.splitlines() if "labbot: captured " in line]
