# SPDX-License-Identifier: MIT
"""VFX wire stand-in and facts for creatures.clips."""
import uuid

from lab import seen

VFX_CHANNEL = "kiln:vfx"
MSG_PLAY = 1


def listen_vfx(lab, who):
    """Stand in for Ona's game on kiln:vfx so Vfx.PlayAt relays the copied effect's GUID on the wire."""
    heard_list = lab.kept.setdefault("vfx_heard", [])
    heard_list.clear()

    def heard(_game, msg, body):
        if msg == MSG_PLAY and len(body) >= 17:
            heard_list.append(dict(kind=body[0], guid=str(uuid.UUID(bytes_le=body[1:17]))))

    lab.game_of(who, VFX_CHANNEL, "1", heard)


def collect_vfx(lab):
    """Wait briefly for any in-flight kiln:vfx PlayMsg to arrive and snapshot what was received."""
    lab.settle(15)
    return list(lab.kept.get("vfx_heard", []))


def _recs(record):
    return seen.records(record.log(1), "clips-lab")


def parts_defined_and_played(record):
    """Both the player pose part and the creature timed sequence part read back cleanly and play."""
    j, recs = seen.Facts(), _recs(record)
    rb = seen.one(j, recs, "BOOT_READBACK", "BOOT_READBACK")
    if isinstance(rb, dict):
        j.same("pose status", rb.get("pose_status", seen.MISSING), "Live")
        j.same("pose villager status", rb.get("pose_villager_status", seen.MISSING), "Live")
        j.same("pose from", rb.get("pose_from", seen.MISSING), 0.15)
        j.same("pose speed", rb.get("pose_speed", seen.MISSING), 0.5)
        j.same("pose loop", rb.get("pose_loop", seen.MISSING), False)
        j.same("pose timed", rb.get("pose_timed", seen.MISSING), True)
        j.same("seq found", rb.get("seq_found", seen.MISSING), True)
        j.same("seq timed", rb.get("seq_timed", seen.MISSING), True)
        j.same("seq served", rb.get("seq_served", seen.MISSING), True)
        j.same("seq part from", rb.get("seq_part_from", seen.MISSING), 0.1)
        j.same("seq part to", rb.get("seq_part_to", seen.MISSING), 0.5)
        j.same("seq part speed", rb.get("seq_part_speed", seen.MISSING), 0.5)
        j.same("seq part loop", rb.get("seq_part_loop", seen.MISSING), False)

    pp = seen.one(j, recs, "POSE_PART", "POSE_PART")
    if isinstance(pp, dict):
        j.same("pose request ok", pp.get("ok", seen.MISSING), True)
        j.same("pose reached playing", pp.get("reached_playing", seen.MISSING), True)
        j.fact(f"pose graph state matched {pp.get('matched_steps')} step(s)",
               isinstance(pp.get("matched_steps"), int) and pp["matched_steps"] > 0)
        p_min, p_max = pp.get("min_seconds"), pp.get("max_seconds")
        j.fact(f"pose part seconds [{p_min}, {p_max}] bounded to [0.15, 0.55]",
               isinstance(p_min, (int, float)) and isinstance(p_max, (int, float))
               and 0.1 <= p_min <= 0.3 and 0.45 <= p_max <= 0.65)

    cp = seen.one(j, recs, "CREATURE_PART", "CREATURE_PART")
    if isinstance(cp, dict):
        j.same("creature part request ok", cp.get("ok", seen.MISSING), True)
        j.same("creature part reached playing", cp.get("reached_playing", seen.MISSING), True)
        j.same("creature part final status", cp.get("final_status", seen.MISSING), "Completed")
        j.fact(f"creature part graph asked {cp.get('asked_steps')} step(s)",
               isinstance(cp.get("asked_steps"), int) and cp["asked_steps"] > 0)
        j.fact(f"creature part known time samples={cp.get('known_samples')}",
               isinstance(cp.get("known_samples"), int) and cp["known_samples"] > 0)
        max_sec = cp.get("max_seconds")
        j.fact(f"creature part max_seconds={max_sec} bounded near To=0.5",
               isinstance(max_sec, (int, float)) and 0.1 <= max_sec <= 0.65)
    return j


def clip_time_tracks_clock(record):
    """TimeOf returns Known with positive length and advances with the server clock; ScreenTimeOf is Unavailable; destroyed entity is NoCreature."""
    j, recs = seen.Facts(), _recs(record)
    ct = seen.one(j, recs, "CLIP_TIME", "CLIP_TIME")
    if isinstance(ct, dict):
        j.fact(f"known samples {ct.get('known')}/{ct.get('samples')}",
               isinstance(ct.get("known"), int) and ct["known"] >= 20)
        j.fact(f"clip length {ct.get('length')}",
               isinstance(ct.get("length"), (int, float)) and ct["length"] > 0.05)
        j.fact(f"distinct shares {ct.get('distinct_shares')}",
               isinstance(ct.get("distinct_shares"), int) and ct["distinct_shares"] >= 5)
        j.fact(f"clock-aligned steps {ct.get('aligned_steps')}, median ratio {ct.get('median_ratio')}",
               isinstance(ct.get("aligned_steps"), int) and ct["aligned_steps"] >= 5
               and isinstance(ct.get("median_ratio"), (int, float)) and 0.3 <= ct["median_ratio"] <= 3.0)
        j.same("ScreenTimeOf on dedicated server", ct.get("screen_status", seen.MISSING), "Unavailable")

    ad = seen.one(j, recs, "AFTER_DESTROY", "AFTER_DESTROY")
    if isinstance(ad, dict):
        j.same("TimeOf destroyed entity", ad.get("status", seen.MISSING), "NoCreature")
    return j


def forestalled_plays_after(record):
    """An animation forestalled by a game action waits rather than failing Interrupted, then plays and completes."""
    j, recs = seen.Facts(), _recs(record)
    f = seen.one(j, recs, "FORESTALLED", "FORESTALLED")
    if isinstance(f, dict):
        j.same("request ok", f.get("ok", seen.MISSING), True)
        j.same("saw waiting", f.get("saw_waiting", seen.MISSING), True)
        j.same("saw playing after wait", f.get("saw_playing", seen.MISSING), True)
        j.same("final status", f.get("final_status", seen.MISSING), "Completed")
        j.fact(f"waited {f.get('waited_ticks')} ticks then played {f.get('played_ticks')} ticks",
               isinstance(f.get("waited_ticks"), int) and f["waited_ticks"] > 0
               and isinstance(f.get("played_ticks"), int) and f["played_ticks"] > 0)
    return j


def effect_copy_relayed(record, wire):
    """The boot VFX copy is recorded with its derived GUID and relayed on kiln:vfx when Vfx.PlayAt asks for it."""
    j, recs = seen.Facts(), _recs(record)
    ec = seen.one(j, recs, "EFFECT_COPY", "EFFECT_COPY")
    if isinstance(ec, dict):
        j.same("ResourceCopies.Available", ec.get("available", seen.MISSING), True)
        j.same("copy found", ec.get("found", seen.MISSING), True)
        j.same("copy in All()", ec.get("in_all", seen.MISSING), True)
        j.same("copy error", ec.get("error", seen.MISSING), None)
        j.same("copy guid matches DeriveGuid", ec.get("guid", seen.MISSING), ec.get("derived"))
        j.same("VfxIdOf matches copy guid", ec.get("vfx_id_guid", seen.MISSING), ec.get("guid"))
        j.fact("copy guid differs from base resource", ec.get("guid") != ec.get("base_guid"))
        j.same("Vfx.PlayAt returned valid handle", ec.get("handle_valid", seen.MISSING), True)
        want = ec.get("guid")
        if not isinstance(wire, list):
            j.fact("kiln:vfx wire messages not seen", None)
        else:
            matched = [m for m in wire if isinstance(m, dict) and m.get("guid") == want]
            j.fact(f"kiln:vfx PlayMsg received {len(matched)} match(es) for {want} (total {len(wire)})", len(matched) >= 1)
    return j


def controls_held(record):
    """The villager stood stably and the forestalling game action actually ran before the queued mod animation."""
    j, recs = seen.Facts(), _recs(record)
    f = seen.one(j, recs, "FORESTALLED", "FORESTALLED")
    if isinstance(f, dict):
        j.same("villager stood", f.get("villager_stood", seen.MISSING), True)
        j.same("game action started", f.get("busy_started", seen.MISSING), True)
        j.fact(f"saw busy actor action during wait: {f.get('busy_action')!r}",
               isinstance(f.get("busy_action"), str) and bool(f["busy_action"]))
    return j
