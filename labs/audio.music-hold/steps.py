# SPDX-License-Identifier: MIT
"""Scenario verbs for audio.music-hold: open kiln:audio stand-ins for Ada and Bea and decode MusicMsg (msg 7)."""
import struct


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


def _decode_music(body):
    # MusicMsg: UInt32 Token, Single Volume, Int64 Down, Int64 Up, Int64 Timeout, String Owner, String Reason
    if len(body) < 32:
        raise ValueError(f"MusicMsg too short: {len(body)} bytes")
    token, volume, down_ns, up_ns, timeout_ns = struct.unpack_from("<Ifqqq", body, 0)
    owner, pos = _string(body, 32)
    reason, pos = _string(body, pos)
    return {
        "token": token,
        "volume": round(volume, 4),
        "down_ns": down_ns,
        "up_ns": up_ns,
        "timeout_ns": timeout_ns,
        "owner": owner,
        "reason": reason,
    }


def hold_and_check(lab, ada, bea):
    """Run targeted HoldGameMusicFor, dispose, and player-leave checks with kiln:audio stand-ins."""
    ada_p = lab.player(ada)
    bea_p = lab.player(bea)
    ada_msgs = []
    bea_msgs = []
    decode_errors = 0

    def on_ada(_game, msg, body):
        nonlocal decode_errors
        if msg != 7:
            return
        try:
            ada_msgs.append(_decode_music(body))
        except ValueError:
            decode_errors += 1

    def on_bea(_game, msg, body):
        nonlocal decode_errors
        if msg != 7:
            return
        try:
            bea_msgs.append(_decode_music(body))
        except ValueError:
            decode_errors += 1

    lab.game_of(ada_p, "kiln:audio", "1", on_ada)
    lab.game_of(bea_p, "kiln:audio", "1", on_bea)
    lab.settle(4)

    # 1. Acquire targeted hold on Ada + check validation & server-side client-only guards.
    lab.command(ada_p, "musicprobe hold", "music-hold-lab", 20)
    lab.until("kiln:audio hold frame for Ada", lambda: len(ada_msgs) >= 1, 15)
    lab.settle(4)
    hold_count = len(ada_msgs)
    hold = ada_msgs[0] if ada_msgs else {"token": 0, "volume": -1.0, "down_ns": 0, "up_ns": 0, "timeout_ns": 0, "owner": "", "reason": ""}

    # 2. Dispose (twice) -> exactly one release frame (timeout_ns == -1) with the same token.
    lab.command(ada_p, "musicprobe release", "music-hold-lab", 20)
    lab.until("kiln:audio release frame for Ada", lambda: len(ada_msgs) >= 2, 15)
    lab.settle(6)
    after_release_count = len(ada_msgs)
    release = ada_msgs[1] if len(ada_msgs) >= 2 else {"token": 0, "timeout_ns": 0, "owner": ""}

    # 3. Second hold on Ada, then Ada leaves, then Bea triggers disposal after leave.
    lab.command(ada_p, "musicprobe hold-for-leave", "music-hold-lab", 20)
    lab.until("second kiln:audio hold frame for Ada", lambda: len(ada_msgs) >= 3, 15)
    leave_hold = ada_msgs[2] if len(ada_msgs) >= 3 else {"token": 0, "reason": ""}

    lab.leave(ada_p)
    lab.settle(6)
    lab.command(bea_p, "musicprobe dispose-after-leave", "music-hold-lab", 20)
    lab.settle(4)

    return {
        "hold_count": hold_count,
        "after_release_count": after_release_count,
        "total_ada_msgs": len(ada_msgs),
        "bea_connected": True,
        "bea_count": len(bea_msgs),
        "decode_errors": decode_errors,
        "hold": hold,
        "release": release,
        "leave_hold_seen": len(ada_msgs) >= 3,
        "leave_hold": leave_hold,
    }


VERBS = {
    "hold_and_check": (hold_and_check, None, {"ada": "text", "bea": "text"}),
}
