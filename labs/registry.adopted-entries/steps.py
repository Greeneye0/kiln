# SPDX-License-Identifier: MIT
"""Judges for registry.adopted-entries: adoption log line + timing, edited adopted entries, late bot items/buffs,
live edit/revert, mod unload/reload, and start-1 vs start-2 dump identity."""
import json
import re

from lab import seen

ADOPT_LINE_NEW = re.compile(
    r"registry: (\d+) entr(?:y|ies) made by older front-ends \([^)]+\) are registry entries of their mods "
    r"\((\d+) definitions looked at, ([0-9.]+) ms (incremental|full compose: [^,]+), (\d+) full-compose fallback\(s\)\)"
)
ADOPT_LINE_OLD = re.compile(
    r"registry: (\d+) entr(?:y|ies) made by older front-ends \([^)]+\) are registry entries of their mods "
    r"\((\d+) definitions looked at, ([0-9.]+) ms with the composition\)"
)

EXPECTED_MIX = 23
EXPECTED_BULK = 1000
EXPECTED_TOTAL = EXPECTED_MIX + EXPECTED_BULK
EXPECTED_REFUSALS = 3
CODE_ITEM_NAME = "adopt-mix.code_item_01"
PACK_ITEM_NAME = "adopt-mix.pack_item_01"


def _adopt_matches(log):
    found = []
    for m in ADOPT_LINE_NEW.finditer(log):
        found.append({
            "entries": int(m[1]),
            "defs": int(m[2]),
            "ms": float(m[3]),
            "mode": m[4],
            "fallbacks": int(m[5]),
            "format": "new",
        })
    for m in ADOPT_LINE_OLD.finditer(log):
        found.append({
            "entries": int(m[1]),
            "defs": int(m[2]),
            "ms": float(m[3]),
            "mode": "with the composition",
            "fallbacks": None,
            "format": "old",
        })
    return found


def adopt_incremental(record, start=1):
    """Whether start logged incremental adoption with 0 full-compose fallbacks."""
    j = seen.Facts()
    found = _adopt_matches(record.log(start))
    if not found:
        j.fact(f"start {start}: adoption log line not seen", None)
        return j
    first = found[0]
    j.same(f"start {start}: adopted entries", first["entries"], EXPECTED_TOTAL)
    j.same(f"start {start}: definitions looked at", first["defs"], EXPECTED_TOTAL)
    j.same(f"start {start}: adoption mode", first["mode"], "incremental")
    j.same(f"start {start}: full-compose fallbacks", first["fallbacks"], 0)
    return j


def adopt_ms(record, start=1):
    """Adoption time in ms from the first adoption line of start, or None if not seen."""
    found = _adopt_matches(record.log(start))
    if not found:
        return None
    return found[0]["ms"]


def _probe_records(record, start=1):
    return seen.records(record.log(start), "adopt-probe")


def _dump_lines(record, start):
    recs = _probe_records(record, start)
    entries = [json.dumps(x, sort_keys=False, separators=(",", ":")) for x in seen.of(recs, "ADOPT_ENTRY") if isinstance(x, dict)]
    refusals = [json.dumps(x, sort_keys=False, separators=(",", ":")) for x in seen.of(recs, "ADOPT_REFUSAL") if isinstance(x, dict)]
    return entries, refusals


def summary_ok(record, start=1):
    """Whether ADOPT_SUMMARY confirms all adopted entries, exact/glob/list edits, and refusals."""
    j = seen.Facts()
    s = seen.one(j, _probe_records(record, start), "ADOPT_SUMMARY", f"start {start} ADOPT_SUMMARY")
    if s is None:
        return j
    j.same("adopted count", s.get("adopted", seen.MISSING), EXPECTED_TOTAL)
    j.same("refused count", s.get("refused", seen.MISSING), EXPECTED_REFUSALS)
    j.same("missing_guids", s.get("missing_guids", seen.MISSING), 0)
    j.same("truncated_added", s.get("truncated_added", seen.MISSING), 0)
    j.same("truncated_fields", s.get("truncated_fields", seen.MISSING), 0)
    j.same("truncated_refused", s.get("truncated_refused", seen.MISSING), 0)
    j.same("exact item maxStack", s.get("code_item_01_stack", seen.MISSING), 77)
    j.same("block item maxStack", s.get("block_shard_stack", seen.MISSING), 88)
    j.same("glob item maxStack", s.get("pack_item_02_stack", seen.MISSING), 66)
    j.same("exact pack buff duration", s.get("pack_buff_01_dur", seen.MISSING), 95.0)
    j.same("exact bulk buff duration", s.get("bulk_buff_0500_dur", seen.MISSING), 180.0)
    j.same("glob bulk buff duration", s.get("bulk_buff_0042_dur", seen.MISSING), 150.0)
    j.same("exact creature level", s.get("creature_01_level", seen.MISSING), 17)
    j.same("exact impact lifetime", s.get("impact_01_life", seen.MISSING), 9.0)
    j.same("recipe inputs list append", s.get("recipe_has_twigs", seen.MISSING), True)
    j.same("sword perks list replace count", s.get("sword_perks_count", seen.MISSING), 1)
    j.same("sword perks list replace value", s.get("sword_first_perk", seen.MISSING), "game:perk_max_adder_health_t7")
    return j


def bot_items_and_buffs(record, slots):
    """Whether the late-joining bot holds the defined items in inventory and received the defined buffs."""
    j = seen.Facts()
    b = seen.one(j, _probe_records(record, 1), "BOT_CHECK", "BOT_CHECK")
    if b is None:
        return j
    j.same("give code item ok", b.get("give_code_ok", seen.MISSING), True)
    j.same("give pack item ok", b.get("give_pack_ok", seen.MISSING), True)
    j.same("server inventory code item count", b.get("code_item_count", seen.MISSING), 5)
    j.same("server inventory pack item count", b.get("pack_item_count", seen.MISSING), 3)
    j.same("apply pack buff ok", b.get("apply_pack_buff_ok", seen.MISSING), True)
    j.same("apply bulk buff ok", b.get("apply_bulk_buff_ok", seen.MISSING), True)
    j.same("bot has pack buff", b.get("has_pack_buff", seen.MISSING), True)
    j.same("bot has bulk buff", b.get("has_bulk_buff", seen.MISSING), True)
    j.fact(f"pack buff remaining {b.get('pack_buff_rem')} > 50", (b.get("pack_buff_rem") or 0) > 50)
    j.fact(f"bulk buff remaining {b.get('bulk_buff_rem')} > 100", (b.get("bulk_buff_rem") or 0) > 100)
    if not isinstance(slots, list):
        j.fact("bot inventory snapshot not seen", None)
        return j
    code_id = int(b["code_item_id"], 16) if isinstance(b.get("code_item_id"), str) else -1
    pack_id = int(b["pack_item_id"], 16) if isinstance(b.get("pack_item_id"), str) else -1
    bot_code = sum(s.get("count", 0) for s in slots if s.get("name") == CODE_ITEM_NAME or s.get("item") == code_id)
    bot_pack = sum(s.get("count", 0) for s in slots if s.get("name") == PACK_ITEM_NAME or s.get("item") == pack_id)
    j.same("bot inventory code item count", bot_code, 5)
    j.same("bot inventory pack item count", bot_pack, 3)
    return j


def live_edit_ok(record):
    """Whether a live edit changed an adopted buff and item and revert restored both."""
    j = seen.Facts()
    e = seen.one(j, _probe_records(record, 1), "LIVE_EDIT", "LIVE_EDIT")
    if e is None:
        return j
    j.same("change_ok", e.get("change_ok", seen.MISSING), True)
    j.same("change_outcome", e.get("change_outcome", seen.MISSING), "Applied")
    j.same("revert_ok", e.get("revert_ok", seen.MISSING), True)
    j.same("revert_outcome", e.get("revert_outcome", seen.MISSING), "Reverted")
    j.same("reg_before_dur", e.get("reg_before_dur", seen.MISSING), 180.0)
    j.same("reg_after_dur", e.get("reg_after_dur", seen.MISSING), 321.0)
    j.same("reg_reverted_dur", e.get("reg_reverted_dur", seen.MISSING), 180.0)
    j.same("game_before_dur", e.get("game_before_dur", seen.MISSING), 180.0)
    j.same("game_after_dur", e.get("game_after_dur", seen.MISSING), 321.0)
    j.same("game_reverted_dur", e.get("game_reverted_dur", seen.MISSING), 180.0)
    j.same("reg_before_rarity", e.get("reg_before_rarity", seen.MISSING), "Common")
    j.same("reg_after_rarity", e.get("reg_after_rarity", seen.MISSING), "Epic")
    j.same("reg_reverted_rarity", e.get("reg_reverted_rarity", seen.MISSING), "Common")
    return j


def unload_reload_ok(record):
    """Whether unloading adopt-mix orphaned all of its entries and reloading restored them while adopt-bulk stayed."""
    j = seen.Facts()
    u = seen.one(j, _probe_records(record, 1), "UNLOAD_RELOAD", "UNLOAD_RELOAD")
    if u is None:
        return j
    j.same("unload_ok", u.get("unload_ok", seen.MISSING), True)
    j.same("load_ok", u.get("load_ok", seen.MISSING), True)
    j.same("mix before registered", u.get("mix_before_reg", seen.MISSING), EXPECTED_MIX)
    j.same("mix unloaded registered", u.get("mix_unloaded_reg", seen.MISSING), 0)
    j.same("mix unloaded orphaned", u.get("mix_unloaded_orph", seen.MISSING), EXPECTED_MIX)
    j.same("mix back registered", u.get("mix_back_reg", seen.MISSING), EXPECTED_MIX)
    j.same("mix back orphaned", u.get("mix_back_orph", seen.MISSING), 0)
    j.same("mix same guids after reload", u.get("mix_same_guids", seen.MISSING), True)
    j.same("bulk before registered", u.get("bulk_before_reg", seen.MISSING), EXPECTED_BULK)
    j.same("bulk unloaded registered", u.get("bulk_unloaded_reg", seen.MISSING), EXPECTED_BULK)
    j.same("bulk back registered", u.get("bulk_back_reg", seen.MISSING), EXPECTED_BULK)
    j.same("bulk same guids throughout", u.get("bulk_same_guids", seen.MISSING), True)
    j.same("bulk duration while mix unloaded", u.get("bulk_dur_while_unloaded", seen.MISSING), 180.0)
    j.same("mix stack after reload", u.get("mix_stack_after", seen.MISSING), 77)
    j.same("bulk duration after reload", u.get("bulk_dur_after", seen.MISSING), 180.0)
    return j


def same_across_restart(record):
    """Whether start 1 and start 2 produce identical adopted entry and refusal dumps."""
    j = seen.Facts()
    e1, r1 = _dump_lines(record, 1)
    e2, r2 = _dump_lines(record, 2)
    if not e1 or not e2:
        j.fact(f"dumps missing (start 1: {len(e1)}, start 2: {len(e2)})", None)
        return j
    for start, entries in ((1, e1), (2, e2)):
        rows = [json.loads(line) for line in entries]
        keys = {(row.get("registry"), row.get("id")) for row in rows if row.get("registry") and row.get("id")}
        j.same(f"start {start} distinct registry and id pairs", len(keys), EXPECTED_TOTAL)
        j.same(f"start {start} rows without a GUID", sum(not row.get("guid") for row in rows), 0)
    j.same("refusal dump count", len(r2), len(r1))
    first_entry_diff = next(((i, a, b) for i, (a, b) in enumerate(zip(e1, e2)) if a != b), None)
    j.fact(f"entry dump identical across restart (first diff: {first_entry_diff})", e1 == e2)
    first_ref_diff = next(((i, a, b) for i, (a, b) in enumerate(zip(r1, r2)) if a != b), None)
    j.fact(f"refusal dump identical across restart (first diff: {first_ref_diff})", r1 == r2)
    return j


def refused_edits(record):
    """1.0 warns above tested settings. items.maxStack still has a schema maximum of 65535."""
    j = seen.Facts()
    for start in (1, 2):
        rows = seen.of(_probe_records(record, start), "ADOPT_REFUSAL")
        j.same(f"start {start} refusal lines", len(rows), EXPECTED_REFUSALS)
        for key, reason in (
            ("adopt-mix:missing_item", "no entry adopt-mix:missing_item in items"),
            ("adopt-bulk:missing_buff", "no entry adopt-bulk:missing_buff in buffs"),
            ("adopt-mix:code_item_02", "outside the field's range"),
        ):
            reasons = [r.get("reason") for r in rows if isinstance(r, dict) and r.get("id") == key
                       and r.get("mod") == "adopt-edits"]
            j.fact(f"start {start} {key}: {reasons}", len(reasons) == 1 and reason in str(reasons[0]))
    return j


def dumps_present(record):
    """A wrong result in a complete record is a failed fact, not a missing control."""
    j = seen.Facts()
    for start in (1, 2):
        entries, refusals = _dump_lines(record, start)
        summary = seen.one(j, _probe_records(record, start), "ADOPT_SUMMARY")
        if isinstance(summary, dict):
            # Missing log lines are not the same as a wrong number in a complete report.
            j.same(f"start {start} entry lines", len(entries), summary.get("adopted", seen.MISSING))
            j.same(f"start {start} refusal lines", len(refusals), summary.get("refused", seen.MISSING))
    return j
