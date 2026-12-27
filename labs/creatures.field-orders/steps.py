# SPDX-License-Identifier: MIT
from lab import seen


def rollback(record, restore, keep, restored_again, kept_again):
    j = seen.Facts()
    for r, changed, after in ((restore, 0, restored_again), (keep, 1, kept_again)):
        j.same("first cell", r["a"], r["oldA"])
        j.same("second cell", r["b"], r["other"] if changed else r["oldB"])
        j.same("restored", r["restored"], 2 - changed)
        j.same("kept", r["kept"], changed)
        j.same("journal entries", r["journal"], 0)
        j.same("grouped chest removed", r["removed"], 1)
        j.same("chests after rollback", r["chests"], 0)
        j.same("chests after restart", after["chests"], 0)
        j.same("first cell after restart", after["a"], r["a"])
        j.same("second cell after restart", after["b"], r["b"])
    return j


def heard(record, noise):
    j = seen.Facts()
    for field in ("latest", "source", "self", "outside", "farReacted"):
        j.same(field, noise.get(field, seen.MISSING), field in ("latest", "source"))
    distance = noise.get("distance")
    j.fact(f"noise position error {distance}", distance is not None and distance <= 0.5)
    states = noise.get("states", [])
    j.fact(f"noise reaction {states}", any(any(word in s for word in ("NoiseHeard", "ReactToNoise", "Investigate"))
                                         for s in states))
    return j


def orbit(record):
    j = seen.Facts()
    samples = seen.of(seen.records(record.log(1), "field-lab"), "TURN")
    if len(samples) != 20 or not all(isinstance(t, dict) for t in samples):
        j.fact(f"incomplete flight series ({len(samples)} of 20)", None)
        return j
    j.same("sample order", [t["i"] for t in samples], list(range(20)))
    j.fact("took off by the second sample", any(t["flying"] for t in samples[:2]))
    j.fact("held fire for all samples", all(t["ok"] and t["mine"] and t["hold"] and t["hits"] == 0 and
                                           t["life"] is not None and t["hp"] == t["life"] for t in samples))
    settled = [t for t in samples[-10:] if t["phase"] == "Circling" and t["flying"] and
               abs(t["radius"] - 40) <= 8 and abs(t["height"] - 25) <= 8]
    j.fact(f"{len(settled)} of last 10 samples near the ordered circle", len(settled) >= 5)
    return j
