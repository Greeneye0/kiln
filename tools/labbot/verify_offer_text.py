#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check offer text publication and replay using Kiln protocol stand-ins on a disposable lab."""
import argparse
import json
import time
import zlib

from labbot import Lab, LabBotError, nt
from verify_ride_inputs import fixture_bot, near, report, result_for, wait_for

CHANNEL = "kiln:content"
MSG_PART = 0
MSG_TEXT = 4  # ContentSync.MsgOfferTexts (3 is the client missing-items report)
PROPERTY = "kiln.content.offer_texts"
MAX_CONTENT = 65536 * 1024  # upper bound on ContentSync's configurable limit


def peer(port, name):
    return Lab(port, name=name, channels=[(CHANNEL, "1")], props={PROPERTY: "1"})


class _ContentReader(nt.R):
    def varu(self):
        # NetReader.VarUInt accepts at most ten bytes for counts and blob lengths.
        value = 0
        for shift in range(0, 64, 7):
            b = self.u8()
            value |= (b & 0x7f) << shift
            if b < 0x80:
                return value
        raise ValueError("varint too long")


def fnv(data):
    value = 2166136261
    for byte in data:
        value = ((value ^ byte) * 16777619) & 0xffffffff
    return value


def snapshot(body):
    r = _ContentReader(body)
    # Mirror OfferTextSync.Snapshot.Decode. A dict comprehension would hide duplicate IDs.
    try:
        epoch, revision, count = r.u64(), r.u64(), r.varu()
        if not epoch or count > 128:
            raise AssertionError("invalid offer snapshot header")
        texts = {}
        for _ in range(count):
            key, encoded = r.u32(), r.blob()
            if not key or key in texts or not 1 <= len(encoded) <= 63 or b"\0" in encoded:
                raise AssertionError(f"invalid or duplicate offer text ID {key}")
            if key != fnv(b"emf.verb:" + encoded):
                raise AssertionError(f"offer text does not match ID {key}")
            texts[key] = encoded.decode()
        padding = r.rest()
        if len(padding) > 3 or any(padding):
            raise AssertionError("invalid offer snapshot padding")
    except ValueError as exc:
        raise AssertionError(f"malformed offer snapshot: {exc}") from exc
    return {"epoch": epoch, "revision": revision, "texts": texts}


def receive(link, expected, seconds=15):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        body = link.take(CHANNEL, MSG_TEXT, seconds=1)
        if body is not None:
            message = snapshot(body)
            if set(message["texts"].values()) == set(expected):
                return message
    raise AssertionError(f"{link.name}: no offer snapshot for {expected!r}")


def definitions(link, expected, seconds=28):
    end = time.monotonic() + seconds
    incoming = None
    while time.monotonic() < end:
        body = link.take(CHANNEL, MSG_PART, seconds=1)
        if body is None:
            continue
        try:
            r = _ContentReader(body)
            format_id, state = r.u16(), r.u32()
            r.u64()  # generation
            size = r.u32()
            r.u32()  # field count
            part, count, codec, content = r.u16(), r.u16(), r.u8(), r.blob()
            if (format_id != 1 or codec != 1 or not part < count <= 4096 or
                    size > MAX_CONTENT or len(content) > 97 * 1024):
                raise AssertionError("invalid join content part")
            # ContentSync.OnPart keeps one incoming document and the first copy of each part.
            if incoming != (state, count):
                incoming, pieces, received = (state, count), {}, 0
            if part not in pieces:
                received += len(content)
                if received > MAX_CONTENT + MAX_CONTENT // 8 + 1024:
                    raise AssertionError("join content exceeds the client limit")
                pieces[part] = content
            if len(pieces) != count:
                continue
            incoming = None
            stream = zlib.decompressobj(-15)
            raw = stream.decompress(b"".join(pieces[i] for i in range(count)), size + 1)
            if not stream.eof or len(raw) != size or (fnv(raw) or 1) != state:
                raise AssertionError("join content length or state ID mismatch")
            doc = json.loads(raw.decode())
            for row in doc.get("@definitions", []):
                if isinstance(row, dict) and "offerTexts" in row:
                    snap = row["offerTexts"]
                    if {text["text"] for text in snap["texts"]} == set(expected):
                        return snap
                    break  # Only the first offerTexts section is read by OfferTextSync.
        except (ValueError, zlib.error, KeyError, TypeError, AttributeError) as exc:
            raise AssertionError(f"malformed join content: {exc}") from exc
    raise AssertionError(f"{link.name}: no join definition with current offer text")


def check_definitions(initial, live):
    assert initial["epoch"] == live["epoch"] and initial["revision"] == live["revision"], initial
    assert len(initial["texts"]) == len(live["texts"]), initial
    assert {row["id"]: row["text"] for row in initial["texts"]} == live["texts"], (initial, live)


def open_offer(lab, body, text):
    assert lab.call("offer_fixture", target=body, text=text, range=12)["added"]
    return wait_for(lambda: lab.call("offer_state", target=body), lambda s: s.get("offered") and s.get("accepts") == 0,
                    f"offer did not activate on {body}")


def withdraw(lab, body):
    assert lab.call("offer_fixture", target=body, remove=True)["removed"]
    wait_for(lambda: lab.call("offer_state", target=body), lambda s: s["status"] == "None" and "offer" not in s,
             f"offer did not clear on {body}")


def main():
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("port", type=int)
    with Lab(args.parse_args().port, name="offer-text-driver") as lab, peer(lab.port, "offer-text-existing") as existing:
        bot = fixture_bot(lab, "Text Visitor")
        bodies = []
        try:
            p = bot.position()
            for x in (-2, 2):
                bodies.append(lab.spawn_fixture("Prop_Deco_Steppeprops_Barrel_01", *near(p, x=x)))
            a, b = bodies
            left, right, replacement = "Inspect the saddle", "Trade travel supplies", "Inspect the new saddle"
            a_old = open_offer(lab, a, left)
            b_offer = open_offer(lab, b, right)
            old = receive(existing, [left, right])
            assert old["texts"] == {a_old["verb"]: left, b_offer["verb"]: right}, (old, a_old, b_offer)
            report("distinct prompt texts", snapshot=old, targets=bodies)

            withdraw(lab, a)
            removed = receive(existing, [right])
            assert removed["epoch"] == old["epoch"] and removed["revision"] > old["revision"], removed
            a_new = open_offer(lab, a, replacement)
            live = receive(existing, [replacement, right])
            assert live["revision"] > removed["revision"] and a_old["verb"] not in live["texts"], live
            assert live["texts"] == {a_new["verb"]: replacement, b_offer["verb"]: right}, live
            report("in-range replacement", removed=removed, replacement=live)

            with peer(lab.port, "offer-text-late") as late:
                replay = receive(late, [replacement, right])
                assert replay == live, replay
                initial = definitions(late, [replacement, right])
                check_definitions(initial, live)
                report("late peer join export and live replay", definition=initial, replay=replay)

            accept = bot.accept(a)
            accepted = wait_for(lambda: lab.call("offer_state", target=a),
                                lambda s: s.get("accepts") == 1 and result_for(s, accept),
                                "replacement target acceptance did not run")
            assert accept["target"] == a.entity and result_for(accepted, accept)["accepted"], (accept, accepted)
            assert lab.call("offer_state", target=b)["accepts"] == 0
            report("current offer reached only its target", acceptance=accepted)

            withdraw(lab, a)
            withdraw(lab, b)
            empty = receive(existing, [])
            assert empty["revision"] > live["revision"], empty
            report("cleared last prompt texts", snapshot=empty)
        finally:
            try:
                for body in bodies:
                    try:
                        lab.destroy(body)
                    except LabBotError:
                        pass
            finally:
                bot.leave()


if __name__ == "__main__":
    try:
        main()
    except (AssertionError, LabBotError) as exc:
        raise SystemExit(str(exc)) from exc
