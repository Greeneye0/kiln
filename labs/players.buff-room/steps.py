# SPDX-License-Identifier: MIT
"""Log-line checks for players.buff-room that ignore buff-room-lab's own JSON output."""
import re
from lab import seen


def _kiln_lines(record, start):
    """Lines of kiln.log from start `start` that were written by Kiln itself, not by buff-room-lab."""
    return [line for line in record.log(start).splitlines() if "[mod:buff-room-lab]" not in line]


def refusal_logged(record, start=1):
    """Check both the direct and the consuming attempt, including holder names and the flask ID."""
    lines = _kiln_lines(record, start)
    hits = [
        ln for ln in lines
        if "buff slots full 128/128" in ln and "holders:" in ln
        and re.search(r"\[\d+\] Lab (?:Hidden|Visible|Saved) ", ln)
    ]
    j = seen.Facts()
    direct = [ln for ln in hits if "requested Lab Saved 10 " in ln and ", item " not in ln]
    flask = [ln for ln in hits if ", item " in ln and "(0x838b5002) refused" in ln]
    j.fact(f"start {start}: {len(direct)} direct, {len(flask)} flask refusals with holder names",
           len(direct) == len(flask) == 1)
    return j


def saved_overflow_logged(record, start=1):
    """True when Kiln logged the >16 saved buffs warning (once per player/session) during start `start`."""
    lines = _kiln_lines(record, start)
    hits = [
        ln for ln in lines
        if "saved buffs over 16 (" in ln and "will end on leaving" in ln
    ]
    j = seen.Facts()
    # Cara crosses 16 after reusing Ben's slot. Ada later crosses 16 before the world save.
    # An aggregate count can both reject correct logs and hide duplicate warnings for one player.
    players = [name for name in ("Ada", "Cara") for ln in hits if f"player Lab {name} (entity " in ln]
    j.fact(f"start {start}: {len(hits)} saved-overflow warnings for {players}",
           len(hits) == 2 and players == ["Ada", "Cara"])
    return j


def captured_buffs(record, prep, start=1):
    """Compare successful game captures during this save with the 16 saveable Buff IDs selected from the 40 active."""
    log = "\n".join(character_records(record, start))
    ordered = prep["live_ids"].split(",")
    live = set(ordered)
    window_list = prep["window_ids"].split(",")
    window = set(window_list)
    stock = set(prep["stock_ids"].split(","))
    # Since 0.2.0-dev.33.39, explicitly-saved clones (sav) save alongside stock saved buffs, so all 40 active buffs
    # are saveable and the 16 incumbents in the physical window are kept in place without bank eviction.
    found = re.findall(r"player=(\d+) records=(\d+) ids=([0-9a-f,]*)", log)
    rows = [(int(n), ids.split(",") if ids else []) for entity, n, ids in found if int(entity) == prep["entity"]]
    j = seen.Facts()
    j.fact(f"start {start}: native captures {len(rows)}, banked stock {len(stock - window)}, records {rows}",
           len(ordered) == len(live) == 40 and len(window) == 16 and len(stock) == 16 and window <= live and
           stock <= live and bool(stock - window) and bool(rows) and
           all(len(ids) == n <= 38 and len(set(ids)) == n and [i for i in ids if i in live] == window_list
               for n, ids in rows))
    return j


def character_records(record, start=1):
    """Show the server's actual records between PREP_SAVE and the next snapshot in a lab query."""
    log = record.log(start).partition("buff-room-lab: PREP_SAVE ")[2].partition("buff-room-lab: SNAP ")[0]
    return [line.partition("labbot: captured ")[2] for line in log.splitlines() if "labbot: captured " in line]
