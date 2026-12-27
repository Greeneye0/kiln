# SPDX-License-Identifier: MIT
"""Slot-reuse identity and probe-completion checks for players.slot-reuse."""
from lab import seen


def slot_reuse_identities(record, setup, check_b, back_a):
    """Verify Ben reused Ada's player slot (and entity) with a distinct account, and Ada returned in a new slot."""
    _ = record
    j = seen.Facts()
    j.fact(
        f"distinct accounts: Ada={setup['account']!r} ({setup['name']!r}), Ben={check_b['account']!r} ({check_b['name']!r})",
        setup["account"] != "0" and check_b["account"] != "0"
        and setup["account"] != check_b["account"]
        and setup["name"] != check_b["name"],
    )
    j.fact(
        f"Ben reused Ada's slot: Ada slot={setup['slot']} entity={setup['entity']}, "
        f"Ben slot={check_b['slot']} entity={check_b['entity']}",
        check_b["slot"] == setup["slot"] and check_b["entity"] == setup["entity"],
    )
    j.fact(
        f"Ada rejoined another slot with the same account: first slot={setup['slot']} entity={setup['entity']}, "
        f"rejoin slot={back_a['slot']} entity={back_a['entity']} account={back_a['account']!r}",
        back_a["account"] == setup["account"]
        and back_a["slot"] != setup["slot"]
        and back_a["entity"] != setup["entity"],
    )
    return j


def no_probe_failure(record, start=1):
    """Verify slot-reuse-lab logged no FAILED line and completed all three commands in start `start`."""
    log = record.log(start)
    failed = [ln for ln in log.splitlines() if "[mod:slot-reuse-lab]" in ln and "FAILED" in ln]
    done = [ln for ln in log.splitlines() if "[mod:slot-reuse-lab]" in ln and "DONE" in ln]
    j = seen.Facts()
    j.fact(f"start {start}: {len(done)} DONE lines, {len(failed)} FAILED lines", len(failed) == 0 and len(done) == 3)
    return j
