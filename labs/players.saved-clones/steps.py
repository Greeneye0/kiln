# SPDX-License-Identifier: MIT
"""Verification helpers for players.saved-clones."""
import re
from lab import seen


def _visit(record, start, marker, name, entity):
    """Player entity numbers can be reused. Count native captures from setup until this bot rejoins."""
    rows = []
    ready = kept = False
    for ln in record.log(start).splitlines():
        if "[mod:saved-clones-lab]" in ln:
            if f"saved-clones-lab: {marker} " in ln:
                ready = True
            continue
        if not ready:
            continue
        if "labbot: bot " in ln and f"'Lab {name}' is its kept character (save version " in ln:
            return rows, kept, True
        if rows and "labbot: bot " in ln and f"'Lab {name}' kept its final save for a saved rejoin: version " in ln:
            kept = True
        m = re.search(r"labbot: captured definitions=(\d+) player=(\d+) records=(\d+) ids=([0-9a-f,]*)", ln)
        if m and int(m.group(2)) == entity:
            ids = [x for x in m.group(4).split(",") if x]
            rows.append((int(m.group(1)), int(m.group(3)), ids))
    return rows, kept, False


def captured_clones(record, before, start=1):
    """Verify Capture wrote both explicit clones, skipped inherited/false/unsaved clones, and labbot kept Ada's character."""
    rows, kept, rejoined = _visit(record, start, "CLONES_BEFORE", "Ada", before["entity"])
    want = {before["debuff_exp_id"], before["buff_exp_id"]}
    forbid = {before["buff_inh_id"], before["buff_false_id"], before["debuff_unsaved_id"]}
    j = seen.Facts()
    j.fact(f"start {start}: Ada captures={len(rows)}, kept={kept}, rejoined={rejoined}, rows={rows}",
           bool(rows) and kept and rejoined and
           all(want <= set(ids) and not (forbid & set(ids)) and len(set(ids)) == len(ids) == n <= 38 for _, n, ids in rows))
    return j


def clones_rejoined(record, before, after):
    """Compare explicit clone presence, slot, and remaining time before leave vs after kept-character rejoin."""
    j = seen.Facts()
    d_ok = (before["debuff_exp_present"] and after["debuff_exp_present"]
            and after["debuff_exp_slot"] == "Debuff"
            and 0 < after["debuff_exp_rem"] <= before["debuff_exp_rem"] + 2.0
            and after["debuff_exp_rem"] >= before["debuff_exp_rem"] - 90.0)
    b_ok = (before["buff_exp_present"] and after["buff_exp_present"]
            and after["buff_exp_slot"] == "Buff"
            and 0 < after["buff_exp_rem"] <= before["buff_exp_rem"] + 2.0
            and after["buff_exp_rem"] >= before["buff_exp_rem"] - 90.0)
    skipped_ok = (not after["buff_inh_present"]
                  and not after["buff_false_present"]
                  and not after["debuff_unsaved_present"])
    j.fact(f"debuff_exp {before['debuff_exp_rem']}s->{after['debuff_exp_rem']}s ({after['debuff_exp_slot']}), "
           f"buff_exp {before['buff_exp_rem']}s->{after['buff_exp_rem']}s ({after['buff_exp_slot']}), "
           f"unsaved_absent={skipped_ok}",
           d_ok and b_ok and skipped_ok)
    return j


def bank_rejoined(record, before, after, start=1):
    """Check six stock effects while the bank is in use. The window can hold all six."""
    rows, kept, rejoined = _visit(record, start, "BANK_BEFORE", "Ben", before["entity"])
    b_stock = before["stock"]
    a_stock = after["stock"]
    diffs = {}
    all_ok = True
    for bid, binfo in b_stock.items():
        ainfo = a_stock.get(bid, {})
        brem = binfo.get("rem", -1.0)
        arem = ainfo.get("rem", -1.0)
        ok = (binfo.get("present") and ainfo.get("present")
              and brem > 60.0 and 0 < arem <= brem + 2.0 and arem >= brem - 90.0)
        diffs[bid] = f"{brem}s->{arem}s"
        if not ok:
            all_ok = False
    j = seen.Facts()
    j.fact(f"bank_used={before['bank_used']}/{before['capacity']}, fill_after={after['fill_present']}, "
           f"kept={kept}, rejoined={rejoined}, stock={diffs}",
           before["expanded"] and before["capacity"] == 128 and before["used"] >= 26
           and before["bank_used"] >= 10 and before["fill_present"] == 20
           and after["fill_present"] == 0 and kept and rejoined
           and bool(rows) and all(set(b_stock) <= set(ids) and len(set(ids)) == len(ids) == n <= 38 for _, n, ids in rows)
           and len(b_stock) == 6 and all_ok)
    return j
