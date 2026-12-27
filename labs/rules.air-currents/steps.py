# SPDX-License-Identifier: MIT
"""Scenario verbs for rules.air-currents: kiln:rules v4 stand-ins for 33.37 (Ada) and 33.36 (Bea)."""
import struct

CHANNEL = "kiln:rules"
VERSION = "4"
MSG_CLIENT_HOOKS = 2
MSG_AIR = 6
MSG_AIR_REPORT = 7
FEATURE_AIR_CURRENTS = 0x80


def _varuint(data, pos):
    v = 0
    shift = 0
    while pos < len(data):
        b = data[pos]
        pos += 1
        v |= (b & 0x7F) << shift
        if (b & 0x80) == 0:
            return v, pos
        shift += 7
    raise ValueError("truncated varuint")


def _string(data, pos):
    n, pos = _varuint(data, pos)
    if pos + n > len(data):
        raise ValueError("truncated string")
    return data[pos:pos + n].decode("utf-8"), pos + n


def _decode_air(body):
    # AirWire.Write: UInt64 Session, Int64 From, UInt64 Id, Int64 At, Bool HasCol
    # [if HasCol: 3*Double Foot, 11*Double column params, String Owner, Bool Named]
    if len(body) < 33:
        raise ValueError(f"AirMessage too short: {len(body)}")
    session, from_clock, cid, at, has_col = struct.unpack_from("<QqQqB", body, 0)
    out = {
        "session": session,
        "from_clock": from_clock,
        "id": cid,
        "at": at,
        "has_col": has_col != 0,
        "speed": 0.0,
        "radius": 0.0,
        "owner": "",
    }
    if has_col:
        if len(body) < 33 + 14 * 8:
            raise ValueError(f"AirMessage column too short: {len(body)}")
        vals = struct.unpack_from("<14d", body, 33)
        # vals: fx, fy, fz, ceiling, radius, speed, duration, half_depth, soft_edge, soft_top, soft_bottom, ramp_in, ramp_out, delay
        out["ceiling"] = round(vals[3], 3)
        out["radius"] = round(vals[4], 3)
        out["speed"] = round(vals[5], 3)
        out["duration"] = round(vals[6], 3)
        owner, pos = _string(body, 33 + 14 * 8)
        out["owner"] = owner
        out["named"] = (body[pos] != 0) if pos < len(body) else False
    return out


def air_and_check(lab, ada, bea):
    """Drive kiln:rules v4 stand-ins for Ada (33.37) and Bea (33.36) through Create, Confirm, Update, Dispose."""
    ada_p = lab.player(ada)
    bea_p = lab.player(bea)
    ada_msgs = []
    bea_msgs = []
    decode_errors = 0

    def on_ada(_game, msg, body):
        nonlocal decode_errors
        if msg != MSG_AIR:
            return
        try:
            ada_msgs.append(_decode_air(body))
        except ValueError:
            decode_errors += 1

    def on_bea(_game, msg, body):
        nonlocal decode_errors
        if msg != MSG_AIR:
            return
        try:
            bea_msgs.append(_decode_air(body))
        except ValueError:
            decode_errors += 1

    ada_game = lab.game_of(ada_p, CHANNEL, VERSION, on_ada)
    bea_game = lab.game_of(bea_p, CHANNEL, VERSION, on_bea)
    lab.settle(4)

    # Ada announces FeatureAirCurrents (33.37 client); Bea announces 0 (33.36 client).
    ada_game.send(CHANNEL, MSG_CLIENT_HOOKS, struct.pack("<II", 0, FEATURE_AIR_CURRENTS))
    bea_game.send(CHANNEL, MSG_CLIENT_HOOKS, struct.pack("<II", 0, 0))
    lab.settle(6)

    lab.command(ada_p, f"airprobe baseline {ada_p.name} {bea_p.name}", "air-currents-lab", 20)
    lab.command(ada_p, "airprobe create", "air-currents-lab", 20)
    lab.until("initial AirMessage for Ada", lambda: len(ada_msgs) >= 1, 15)
    lab.settle(4)

    lab.command(ada_p, f"airprobe before-confirm {ada_p.name} {bea_p.name}", "air-currents-lab", 20)

    # Ada confirms active prediction stage for this session.
    session = ada_msgs[0]["session"]
    ada_game.send(CHANNEL, MSG_AIR_REPORT, struct.pack("<QBB", session, 1, 0))
    lab.settle(6)

    lab.command(ada_p, f"airprobe after-confirm {ada_p.name}", "air-currents-lab", 20)

    # Update column -> second AirMessage with same id.
    lab.command(ada_p, "airprobe update", "air-currents-lab", 20)
    lab.until("updated AirMessage for Ada", lambda: len(ada_msgs) >= 2, 15)
    lab.settle(4)

    # Dispose column + create/dispose a Bea-only column (must not reach Ada or 33.36 Bea).
    lab.command(ada_p, f"airprobe dispose {bea_p.name}", "air-currents-lab", 20)
    lab.until("withdrawal AirMessage for Ada", lambda: len(ada_msgs) >= 3, 15)
    lab.settle(8)

    empty = {"session": 0, "id": 0, "has_col": False, "speed": 0.0, "radius": 0.0, "owner": ""}
    return {
        "total_ada_msgs": len(ada_msgs),
        "bea_connected": True,
        "bea_count": len(bea_msgs),
        "decode_errors": decode_errors,
        "create_msg": ada_msgs[0] if len(ada_msgs) >= 1 else empty,
        "update_msg": ada_msgs[1] if len(ada_msgs) >= 2 else empty,
        "withdraw_msg": ada_msgs[2] if len(ada_msgs) >= 3 else empty,
    }


VERBS = {
    "air_and_check": (air_and_check, None, {"ada": "text", "bea": "text"}),
}
