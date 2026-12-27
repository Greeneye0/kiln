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
        if ("128/128" in ln or re.search(r"buff slots? full", ln, re.I))
        and ("Lab Hidden " in ln or "Lab Visible " in ln or "Lab Saved " in ln)
    ]
    j = seen.Facts()
    j.fact(f"start {start}: {len(hits)} refusal line(s) with holder names", len(hits) >= 1)
    return j


def saved_overflow_logged(record, start=1):
    """True when Kiln logged the >16 saved buffs warning (once per player/session) during start `start`."""
    lines = _kiln_lines(record, start)
    hits = [
        ln for ln in lines
        if re.search(r"saved", ln, re.I)
        and re.search(r"\b16\b", ln)
        and re.search(r"buff|omit|carry|end on leav|more than 16|saved_over|over 16", ln, re.I)
    ]
    j = seen.Facts()
    j.fact(f"start {start}: {len(hits)} saved-overflow warning line(s)", len(hits) >= 1)
    return j
