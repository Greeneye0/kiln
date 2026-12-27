#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Host tests of tools/labbot/labbot.py against a fake lab server (kiln.net's lab transport framing, the labbot:control
v1 channel of mods/tests/labbot-test), no game:  python3 -I tools/labbot/test_labbot.py
LABBOT_MODULE_DIR=<dir> tests another copy of labbot.py (the red run)."""
import json
import os
import socket
import sys
import threading
import time
import unittest
import zlib
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "nettest"))
sys.path.insert(0, os.environ.get("LABBOT_MODULE_DIR") or HERE)
import labbot  # noqa: E402
import nettest as nt  # noqa: E402

CID = 7
PETS = 9  # kiln:pets v1, a player channel (test_15)


class FakeLab(threading.Thread):
    """Answers HELLO (REJECT naming `required` until a peer lists it), then the control channel's requests with a
    scripted bot: each info moves a joining bot one phase on, until `end_phase`."""

    def __init__(self, required=None, end_phase="InGame", fail_reason="the game found no spawn position", stale=False,
                 channel=True, idle=None):
        super().__init__(daemon=True)
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.s.bind(("127.0.0.1", 0))
        self.s.settimeout(0.05)
        self.port = self.s.getsockname()[1]
        self.required, self.end_phase, self.fail_reason, self.stale, self.channel = required, end_phase, fail_reason, stale, channel
        # kiln.net forgets a lab peer it heard nothing from for `idle` seconds (kLabIdleMs, 60 s): its later frames come
        # from a peer without a handshake, so no request of it reaches the channel until it says HELLO again
        self.idle, self.heard, self.peers, self.forgotten = idle, {}, set(), 0
        self.hellos, self.requests, self.bots = [], [], {}
        self.props = []  # each HELLO's handshake properties
        self.player_messages = []
        self.stop = False
        self.start()

    def close(self):
        self.stop = True
        self.join(1)
        self.s.close()

    def send(self, addr, w):
        self.s.sendto(bytes(w.b), addr)

    def run(self):
        while not self.stop:
            try:
                b, addr = self.s.recvfrom(70000)
            except (socket.timeout, OSError):
                continue
            if len(b) < 4 or b[:2] != nt.MAGIC:
                continue
            now = time.time()
            if self.idle is not None and addr in self.peers and now - self.heard.get(addr, now) > self.idle:
                self.peers.discard(addr)
                self.forgotten += 1
            self.heard[addr] = now
            r = nt.R(b, 4)
            if b[3] == nt.T_HELLO:
                self.peers.add(addr)
                r.u16(); r.string(); r.u32()
                mods = [(r.string(), r.string(), r.u8()) for _ in range(r.varu())]
                declared = [(r.u16(), r.string(), r.string(), r.boolean())[1:3] for _ in range(r.varu())]
                self.hellos.append(mods)
                self.props.append(dict((r.string(), r.string()) for _ in range(r.varu())))
                if self.required and not any(m[0] == self.required[0] for m in mods):
                    w = nt.frame(nt.T_REJECT).string("missing mods").varu(1).string(f"{self.required[0]} {self.required[1]} (missing)").varu(0)
                    self.send(addr, w)
                    continue
                table = [(CID, "labbot:control", "1", False)] if self.channel else []
                if ("kiln:pets", "1") in declared:  # a player channel the lab peer declared (a stand-in's)
                    table.append((PETS, "kiln:pets", "1", False))
                w = nt.frame(nt.T_WELCOME).u16(1).string("0.2.0-fake").u32(1).string("refuse").u32(8000).varu(0).varu(len(table))
                for i, n, v, q in table:
                    w.u16(i).string(n).string(v).boolean(q)
                w.varu(0).varu(0)
                self.send(addr, w)
            elif b[3] == nt.T_DATA:
                if addr not in self.peers:
                    continue
                cid, msg = r.u16(), r.u16()
                if cid == PETS and msg == 2:  # a stand-in's message: answered as message 3 with the same body
                    self.player_messages.append(r.rest())
                    self.send(addr, nt.frame(nt.T_DATA).u16(PETS).u16(3).raw(self.player_messages[-1]))
                    continue
                if cid != CID or msg != labbot.M_REQUEST:
                    continue
                rq = json.loads(nt.R(r.rest()).string())
                self.requests.append(rq)
                if self.stale:  # a reply to an older request first: the client must skip it
                    self.reply(addr, {"seq": rq["seq"] - 1, "ok": True, "stale": True})
                self.reply(addr, dict(self.answer(rq), seq=rq["seq"]))

    def reply(self, addr, o):
        o.setdefault("ok", True)
        self.send(addr, nt.frame(nt.T_DATA).u16(CID).u16(labbot.M_REPLY).raw(nt.W().string(json.dumps(o)).b))

    def bot(self, i):
        return {"id": i, "name": self.bots[i]["name"], "phase": self.bots[i]["phase"], "entity": 16 if self.bots[i]["phase"] == "InGame" else 0,
                "reason": self.bots[i]["reason"], "recordState": 3, "savesAcked": 0}

    def answer(self, rq):
        op = rq["op"]
        if op == "status":
            return {"available": True, "bots": len(self.bots), "groups": 4, "publishes": 9, "why": ""}
        if op == "spawn":
            if rq.get("track") and rq["template"] == "tracked":
                return {"entity": 4242, "serial": 2**63 + 1, "template": rq["template"]}
            return {"entity": 4242, "template": rq["template"]}
        if op == "near":
            return {"entities": [{"entity": 4243, "name": "FoodBait_T2_Dog", "distance": 1.5, "position": [rq["x"], rq["y"], rq["z"]]}]}
        if op == "component":
            return {"entity": rq["entity"], "name": rq["name"], "exists": True, "has": True, "size": 4, "hex": "0E000102"}
        if op == "destroy":
            return {"destroyed": True}
        if op == "move_fixture":
            return {"meters": 1}
        if op == "join":
            if rq["name"] in [b["name"] for b in self.bots.values()]:
                return {"ok": False, "error": "ArgumentException: a live bot has it"}
            i = len(self.bots) + 1
            self.bots[i] = {"name": rq["name"], "phase": "Connecting", "reason": "joining", "group": rq["group"],
                            "keep": rq.get("keep", False), "saved": rq.get("saved", False)}
            return {"id": i}
        i = rq.get("id")
        if op == "standin" and rq.get("end"):
            return {"peer": 0x80000001, "entity": 0}
        if i not in self.bots:
            return {"ok": False, "error": f"no bot {i}"}
        b = self.bots[i]
        if op == "info":
            order = ["Connecting", "LoggingIn", "Loading", "Spawning", "InGame"]
            if b["phase"] in order and b["phase"] != self.end_phase:
                if self.end_phase == "Failed" and b["phase"] == "Loading":
                    b["phase"], b["reason"] = "Failed", self.fail_reason
                else:
                    b["phase"] = order[order.index(b["phase"]) + 1]
            elif b["phase"] == "Leaving":
                b["phase"], b["reason"] = "Left", "logged out (the game removed the record)"
            return {"bot": self.bot(i)}
        if op == "leave":
            b["phase"] = "Left" if rq.get("drop") else "Leaving"
            return {"id": i}
        if op == "teleport":
            return {"id": i, "position": [rq["x"], rq["y"], rq["z"]]}
        if op == "standin":
            return {"id": i, "entity": 16, "peer": 0x80000001}
        if op in ("give", "inventory", "look", "ready", "use", "buffs", "drive", "motion", "pick", "accept"):  # dev.32/dev.33 bot controls
            if op == "inventory":
                return {"id": i, "slots": [{"slot": "1a2b0003", "item": 3047029804, "name": "Food_T2_Dog_Bait", "count": 3, "category": "Generic"},
                                            {"slot": "1a2b0004", "item": 3047029804, "name": "Food_T2_Dog_Bait", "count": 2, "category": "Generic"}]}
            if op == "buffs":
                return {"id": i, "buffs": [{"id": "0x89cb0b34", "slot": "Food", "level": 0, "seconds": None}]}
            if op == "use" and rq.get("item") == "Rock":
                return {"ok": False, "error": "use Rock: NotConsumable", "result": "NotConsumable"}
            if op == "use" and getattr(self, "use_delay", False):  # the server's wait for the game (labbot-test's use)
                time.sleep(rq.get("wait", 30))
            return dict({k: v for k, v in rq.items() if k not in ("op", "seq")}, result="Started" if op == "use" else None)
        told = getattr(self, "told", [])
        last = max([ln["n"] for ln in told], default=0)
        if op == "told":
            return {"id": i, "lines": [ln for ln in told if ln["n"] > rq.get("since", 0)], "last": last}
        if op in ("say", "command"):  # "told": the newest line number before the bot's line (labbot-test)
            return {"id": i, "echo": rq.get("text") or rq.get("line"), "told": last}
        return {"ok": False, "error": f"unknown op '{op}'"}


class LabBotTests(unittest.TestCase):
    def setUp(self):
        self.fakes = []

    def tearDown(self):
        for f in self.fakes:
            f.close()

    def fake(self, **kw):
        f = FakeLab(**kw)
        self.fakes.append(f)
        return f

    def client(self, port, **options):
        lab = labbot.Lab(port, **options)
        self.addCleanup(lab.close)
        return lab

    def test_1_handshake_retries_with_the_mods_a_reject_names(self):
        f = self.fake(required=("pets-sample", "0.1.0"))
        lab = self.client(f.port, timeout=3)
        self.assertEqual(lab.peer.channels.get("labbot:control"), CID)
        self.assertEqual(len(f.hellos), 2)
        self.assertEqual([m[0] for m in f.hellos[1]], ["pets-sample"])

    def test_15_a_lab_peer_carries_more_handshake_properties(self):
        # P3x: a lab join that carries a Kiln client's join parts (kiln.registry.boot and its fields), on every HELLO
        f = self.fake(required=("pets-sample", "0.1.0"))
        extra = {"kiln.registry.boot": "1:" + "a" * 64 + ":" + "b" * 64, "kiln.registry.boot.fields": "1:0:"}
        self.client(f.port, timeout=3, props=extra)
        self.assertEqual(len(f.props), 2)
        for props in f.props:
            self.assertEqual(props.get("labbot.client"), "labbot")
            for k, v in extra.items():
                self.assertEqual(props.get(k), v)

    def test_16_server_handshake_props_reads_playeranim_hashes(self):
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            self.assertEqual(labbot.server_handshake_props(tmp), {})
            pa = os.path.join(tmp, "kiln", "data", "playeranim")
            os.makedirs(pa)
            with open(os.path.join(pa, "status.json"), "w", encoding="utf-8") as fp:
                json.dump({"hash": "A1B2C3D4E5F60718", "villager": {"hash": "0000000000000000"}}, fp)
            self.assertEqual(labbot.server_handshake_props(tmp), {"kiln.playeranim": "a1b2c3d4e5f60718"})
            with open(os.path.join(pa, "status.json"), "w", encoding="utf-8") as fp:
                json.dump({"hash": "a1b2c3d4e5f60718", "villager": {"hash": "1807F6E5D4C3B2A1"}}, fp)
            self.assertEqual(
                labbot.server_handshake_props(tmp),
                {"kiln.playeranim": "a1b2c3d4e5f60718", "kiln.playeranim.villager": "1807f6e5d4c3b2a1"},
            )

    def test_2_no_control_channel_is_an_error(self):
        f = self.fake(channel=False)
        with self.assertRaisesRegex(labbot.LabBotError, "labbot-test"):
            labbot.Lab(f.port, timeout=3)

    def test_3_no_server_is_no_answer(self):
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
        s.close()
        with self.assertRaises(labbot.NoAnswer):
            labbot.Lab(port, timeout=0.5)

    def test_4_call_matches_its_own_seq_and_raises_on_errors(self):
        f = self.fake(stale=True)
        lab = self.client(f.port, timeout=3)
        st = lab.status()
        self.assertTrue(st["available"])
        self.assertNotIn("stale", st)
        with self.assertRaisesRegex(labbot.LabBotError, "no bot 99"):
            lab.call("info", id=99)
        self.assertEqual([r["op"] for r in f.requests], ["status", "info"])
        self.assertEqual(f.requests[1]["seq"], f.requests[0]["seq"] + 1)

    def test_5_spawn_waits_until_in_game(self):
        f = self.fake()
        lab = self.client(f.port, timeout=3)
        b = lab.spawn("Bot Alder", timeout=10)
        self.assertEqual(b.last["phase"], "InGame")
        self.assertEqual(b.entity, 16)
        self.assertEqual(f.bots[1]["group"], "admin")
        self.assertEqual(b.move_to(1.5, 2.5, 3.5), [1.5, 2.5, 3.5])
        self.assertEqual(b.say("/pet give hound")["echo"], "/pet give hound")
        self.assertEqual(f.requests[-1], {"op": "say", "seq": f.requests[-1]["seq"], "id": 1, "text": "/pet give hound"})

    def test_6_a_failed_join_raises_with_the_reason(self):
        f = self.fake(end_phase="Failed")
        lab = self.client(f.port, timeout=3)
        b = lab.join("Bot Birch", group="least")
        with self.assertRaisesRegex(labbot.LabBotError, "failed: the game found no spawn position"):
            b.wait_ready(timeout=10)
        self.assertEqual(f.bots[1]["group"], "least")

    def test_6b_keeping_and_saved_joins_ask_for_them_and_ordinary_joins_do_not(self):
        f = self.fake()
        lab = self.client(f.port, timeout=3)
        lab.spawn("Bot Alder", timeout=10)
        plain = [r for r in f.requests if r["op"] == "join"][-1]
        self.assertEqual(sorted(plain), ["group", "index", "name", "op", "seq"])  # the request ordinary joins always sent
        lab.spawn("Bot Birch", timeout=10, keep=True)
        self.assertEqual((f.bots[2]["keep"], f.bots[2]["saved"]), (True, False))
        lab.join("Bot Cedar", saved=True)
        self.assertEqual((f.bots[3]["keep"], f.bots[3]["saved"]), (False, True))  # saved implies keep (the mod's rule)
        cli = [r for r in f.requests if r["op"] == "join"]
        self.assertNotIn("keep", cli[-1])

    def test_7_wait_ready_times_out(self):
        f = self.fake(end_phase="Loading")
        lab = self.client(f.port, timeout=3)
        b = lab.join("Bot Cedar")
        with self.assertRaisesRegex(labbot.LabBotError, "still Loading"):
            b.wait_ready(timeout=0.6)

    def test_8_leave_waits_until_left(self):
        f = self.fake()
        lab = self.client(f.port, timeout=3)
        b = lab.spawn("Bot Alder", timeout=10)
        i = b.leave(timeout=5)
        self.assertEqual(i["phase"], "Left")
        self.assertIn("logged out", i["reason"])
        d = lab.spawn("Bot Drop", timeout=10)
        self.assertEqual(d.leave(drop=True, timeout=5)["phase"], "Left")
        self.assertTrue([r for r in f.requests if r["op"] == "leave" and r["drop"]])

    def test_10_told_and_wait_told(self):
        f = self.fake()
        f.told = [{"n": 3, "text": "Hound: Alive, Summoned, 100/100", "mask": 0xfffeffff}]
        lab = self.client(f.port, timeout=3)
        b = lab.spawn("Bot Alder", timeout=10)
        self.assertEqual(b.told()[0]["n"], 3)
        self.assertIn("Summoned", b.wait_told("Summoned", timeout=2)["text"])
        self.assertEqual(f.requests[-1]["since"], 0)
        with self.assertRaisesRegex(labbot.LabBotError, "was not told 'refused'"):
            b.wait_told("refused", timeout=0.5)

    def test_11_a_long_stay_and_an_idle_script_keep_the_lab_peer(self):
        # kiln.net drops a lab peer after 60 s without a frame from it (kLabIdleMs); here after 0.6 s
        f = self.fake(idle=0.6)
        saved = getattr(labbot, "KEEPALIVE", None), getattr(labbot, "IDLE_RECONNECT", None)
        labbot.KEEPALIVE, labbot.IDLE_RECONNECT = 0.2, 0.45
        try:
            lab = self.client(f.port, timeout=1)
            b = lab.spawn("Bot Alder", timeout=10)
            self.assertEqual(b.stay(2.0)["phase"], "InGame")  # a stay several times the idle limit
            self.assertEqual(f.forgotten, 0, "stay kept the lab peer")
            time.sleep(1.0)  # the script's own pause, longer than the idle limit: the next call says HELLO again
            self.assertEqual(b.info()["phase"], "InGame")
            self.assertEqual(len(f.hellos), 2)
            # a reply that came after its request gave up is dropped when the next reply is read, not kept
            f.stale = True
            lab.status()
            lab.status()
            self.assertEqual(lab.peer.messages, [])
        finally:
            labbot.KEEPALIVE, labbot.IDLE_RECONNECT = saved

    def test_12_wait_told_waits_for_a_reply_to_the_bots_last_line(self):
        f = self.fake()
        f.told = [{"n": 3, "text": "Hound: Ready, Absent", "mask": 0xfffeffff}]  # a reply to an earlier command
        lab = self.client(f.port, timeout=3)
        b = lab.spawn("Bot Alder", timeout=10)
        self.assertEqual(b.say("/pet summon 1")["told"], 3)
        with self.assertRaisesRegex(labbot.LabBotError, "was not told 'Hound'"):
            b.wait_told("Hound", timeout=0.5)  # line 3 came before the bot's line
        f.told.append({"n": 4, "text": "Hound: Summoned", "mask": 0xfffeffff})
        self.assertEqual(b.wait_told("Hound", timeout=2)["n"], 4)
        self.assertEqual(b.wait_told("Hound", since=0, timeout=2)["n"], 3)  # since= still picks the start
        b.command("pet list")
        with self.assertRaisesRegex(labbot.LabBotError, "was not told"):
            b.wait_told("Summoned", timeout=0.5)  # the cursor moved with the command

    def test_13_using_items(self):
        f = self.fake()
        lab = self.client(f.port, timeout=3)
        b = lab.spawn("Bot Alder", timeout=10)
        b.give("Food_T2_Dog_Bait", 3)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"},
                         {"op": "give", "id": 1, "item": "Food_T2_Dog_Bait", "count": 3})
        self.assertEqual(b.count("Food_T2_Dog_Bait"), 5)  # summed over the bot's slots
        self.assertEqual(b.count(3047029804), 5)
        self.assertEqual(b.count("Food_T1_raw_fruit_Red_Berries"), 0)
        self.assertEqual(b.use("Food_T2_Dog_Bait", at=(3705.0, 905.5, 1175.0))["result"], "Started")
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"},
                         {"op": "use", "id": 1, "item": "Food_T2_Dog_Bait", "at": [3705.0, 905.5, 1175.0]})
        b.use(slot="1a2b0004", yaw=90, pitch=30)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"}, {"op": "use", "id": 1, "slot": "1a2b0004", "yaw": 90, "pitch": 30})
        with self.assertRaisesRegex(labbot.LabBotError, "NotConsumable"):
            b.use("Rock")
        b.look(at=(1, 2, 3), distance=2.5)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"}, {"op": "look", "id": 1, "at": [1, 2, 3], "distance": 2.5})
        b.ready(False)
        self.assertEqual(f.requests[-1]["ready"], False)
        self.assertEqual(b.buffs()[0]["slot"], "Food")
        self.assertEqual(f.requests[-1]["op"], "buffs")
        self.assertEqual(lab.spawn_entity("Animal_Wildlife_Dog_05_white_AG2", 1, 2, 3), 4242)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"},
                         {"op": "spawn", "template": "Animal_Wildlife_Dog_05_white_AG2", "x": 1, "y": 2, "z": 3, "yaw": 0})
        self.assertEqual(lab.near(1, 2, 3, 8.5)[0]["name"], "FoodBait_T2_Dog")
        self.assertEqual(f.requests[-1]["component"], "PickupItem")
        self.assertEqual(lab.component(4243, "DynamicWildlife"), bytes([0x0e, 0, 1, 2]))
        self.assertIsNone(self.fake_component_missing(f, lab))
        self.assertTrue(lab.destroy(4242))

    def test_15_a_lab_peer_stands_in_for_a_bot_on_a_player_channel(self):
        f = self.fake()
        lab = self.client(f.port, timeout=3)
        b = lab.spawn("Bot Alder", timeout=10)
        game = self.client(f.port, name="bot-game", timeout=3, channels=[("kiln:pets", "1")])
        self.assertIn("kiln:pets", game.peer.channels)
        self.assertNotIn("kiln:pets", lab.peer.channels)
        self.assertEqual(game.stand_in(b)["entity"], 16)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"}, {"op": "standin", "id": 1})
        game.send("kiln:pets", 2, b"\x01abc")
        self.assertEqual(game.take("kiln:pets", 3, seconds=2), b"\x01abc")
        self.assertEqual(f.player_messages, [b"\x01abc"])
        self.assertIsNone(game.take("kiln:pets", 3, seconds=0.2))
        game.send("kiln:pets", 2, b"\x02")
        time.sleep(0.2)
        self.assertEqual(game.drain("kiln:pets"), [(3, b"\x02")])
        with self.assertRaisesRegex(labbot.LabBotError, "kiln:pets"):
            lab.send("kiln:pets", 2, b"x")  # that peer did not declare it
        game.stand_down()
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"}, {"op": "standin", "end": True})

    def test_14_use_waits_for_the_servers_own_wait(self):
        # labbot-test's use waits up to `wait` s (30 by default) for the game to take the use: the client must wait for
        # that answer longer than `wait`, whatever timeout says (it gave up at 45 s, so a wait of 60 s always failed)
        f = self.fake()
        f.use_delay = True
        saved = getattr(labbot, "USE_MARGIN", None)
        labbot.USE_MARGIN = 0.5
        try:
            lab = self.client(f.port, timeout=3)
            b = lab.spawn("Bot Alder", timeout=10)
            t0 = time.time()
            self.assertEqual(b.use("Food_T2_Dog_Bait", wait=1.0, timeout=0.3)["result"], "Started")
            self.assertGreaterEqual(time.time() - t0, 1.0)
            self.assertEqual(f.requests[-1]["wait"], 1.0)
        finally:
            labbot.USE_MARGIN = saved

    def fake_component_missing(self, f, lab):
        saved = f.answer
        f.answer = lambda rq: {"entity": rq["entity"], "name": rq["name"], "exists": True, "has": False}
        try:
            return lab.component(4243, "IsTame")
        finally:
            f.answer = saved

    def test_9_cli_exit_codes(self):
        f = self.fake()
        self.assertEqual(labbot.main(["--port", str(f.port), "status"]), 0)
        self.assertEqual(labbot.main(["--port", str(f.port), "info", "5"]), 1)
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
        s.close()
        self.assertEqual(labbot.main(["--port", str(port), "--timeout", "1", "status"]), 2)

    def test_cli_closes_the_peer_when_a_request_fails(self):
        with mock.patch.object(labbot, "Lab") as connect, mock.patch("sys.stderr"):
            connect.return_value.bot.return_value.motion.side_effect = labbot.LabBotError("no bot")
            self.assertEqual(labbot.main(["--port", "1", "motion", "1"]), 1)
            connect.return_value.close.assert_called_once()

    def test_cli_rejects_bad_riding_arguments_before_connecting(self):
        with mock.patch.object(labbot, "Lab") as connect, mock.patch("sys.stderr"):
            for args in ("drive", "drive 1 nan 0", "drive 1 0 inf", "drive 1 2 0", "drive x 0 1",
                         "drive 1 north 0", "motion", "motion 1 2", "accept", "accept 1 target",
                         "accept 1 -1", "accept 1 2 0x100000000", "accept 1 2 bogus"):
                with self.subTest(args=args), self.assertRaises(SystemExit) as error:
                    labbot.main(["--port", "1", *args.split()])
                self.assertEqual(error.exception.code, 2)
            connect.assert_not_called()

    def test_bot_rejects_invalid_riding_json_before_sending(self):
        lab = mock.Mock()
        bot = labbot.Bot(lab, 1, "driver")
        for kwargs in ({"x": True}, {"y": "0"}, {"x": None}, {"sprint": 1}, {"glider": "false"}):
            with self.subTest(kwargs=kwargs), self.assertRaises(ValueError):
                bot.drive(**kwargs)
        for target, offer in ((0, None), (True, 1), (2**32, None), (1, -1), (1, False), (1, 2**32)):
            with self.subTest(target=target, offer=offer), self.assertRaises(ValueError):
                bot.accept(target, offer=offer)
        lab.call.assert_not_called()

    def test_riding_setup_releases_bots_on_partial_join(self):
        import verify_ride_inputs as ride
        for failure in ("first ready", "second join", "second wait", "second ready"):
            with self.subTest(failure=failure), mock.patch.object(ride, "Lab") as connect, \
                    mock.patch.object(sys, "argv", ["verify_ride_inputs.py", "1"]):
                a, b = mock.Mock(), mock.Mock()
                lab = connect.return_value.__enter__.return_value
                error = labbot.LabBotError(failure)
                lab.join.side_effect = [a, error if failure == "second join" else b]
                if failure == "first ready":
                    a.ready.side_effect = error
                elif failure == "second wait":
                    b.wait_ready.side_effect = error
                elif failure == "second ready":
                    b.ready.side_effect = error
                with self.assertRaisesRegex(labbot.LabBotError, failure):
                    ride.main()
                a.leave.assert_called_once()
                if failure.startswith("second ") and failure != "second join":
                    b.leave.assert_called_once()
                else:
                    b.leave.assert_not_called()

    def test_flight_speed_requires_a_complete_velocity_sample(self):
        from verify_flight_seat import speed_of
        self.assertEqual(speed_of([0, 0, 0]), 0)
        self.assertEqual(speed_of([3, 4, 0]), 5)
        for sample in (None, [], [0, 0], [0, 0, float("nan")], [0, None, 0]):
            with self.subTest(sample=sample), self.assertRaises(AssertionError):
                speed_of(sample)

    def test_seat_samples_require_the_requested_body_rider_and_session(self):
        from verify_ride_inputs import check_seat_sample
        request = dict(guest=12, target=25)
        attempt = dict(id="1/25/2/1", rider=12, initial="Boarding", status="Ended")
        state = dict(body=25, attempts=[attempt], attachmentInstalled=False, slotInstalled=False, held="None")
        check_seat_sample(state, request, session=attempt["id"])
        check_seat_sample(state, request, closed=True)
        check_seat_sample(state, request, count=2, closed=True)  # still waiting for the next attempt
        for bad in (dict(state, body=26), dict(state, attempts=[dict(attempt, rider=13)]),
                    dict(state, attempts=[attempt, attempt]), dict(state, slotInstalled=True),
                    dict(state, attempts=[dict(attempt, status="Active")]),
                    dict(state, attempts=[dict(attempt, initial="Active")])):
            with self.subTest(bad=bad), self.assertRaises(AssertionError):
                check_seat_sample(bad, request, closed=True)
        with self.assertRaises(AssertionError):
            check_seat_sample(state, request, session="1/25/2/2")

    def test_offer_result_must_belong_to_the_current_request(self):
        from verify_ride_inputs import result_for
        request = dict(target=10, guest=11, offer=12, queuedStep=20)
        match = dict(guest=11, offer=12, step=20, accepted=True)
        state = dict(target=10, results=[dict(match, step=19), dict(match, guest=8), dict(match, offer=8)])
        self.assertIsNone(result_for(state, request))
        state["results"].insert(1, match)
        self.assertIs(result_for(state, request), match)
        self.assertIsNone(result_for(dict(state, target=9), request))

    def test_offer_replay_reads_the_content_v1_snapshot_message(self):
        from verify_offer_text import receive
        tag = 1454514655  # FNV-1a of "emf.verb:A"
        link = mock.Mock()
        # ContentSync reserves message 3 for missing items and sends OfferTextSync.Snapshot on 4.
        def take(channel, message, seconds):
            self.assertEqual((channel, message), ("kiln:content", 4))
            return nt.W().u64(1).u64(2).varu(1).u32(tag).string("A").b
        link.take.side_effect = take
        self.assertEqual(receive(link, ["A"]), dict(epoch=1, revision=2, texts={tag: "A"}))

    def test_offer_replay_rejects_duplicate_ids_and_bad_framing(self):
        from verify_offer_text import snapshot
        tag = 1454514655
        start = nt.W().u64(1).u64(2)
        good = bytes(start.b) + nt.W().varu(1).u32(tag).string("A").b
        self.assertEqual(snapshot(good + bytes(3))["texts"], {tag: "A"})
        duplicate = bytes(start.b) + nt.W().varu(2).u32(tag).string("A").u32(tag).string("A").b
        for frame in (duplicate, good[:-1] + b"B", bytes(17), good + bytes(4), good + b"\1", good[:-1]):
            with self.subTest(frame=frame), self.assertRaises(AssertionError):
                snapshot(frame)

    def test_offer_replay_rejects_counts_and_lengths_beyond_the_wire_limit(self):
        from verify_offer_text import snapshot
        header = bytes(nt.W().u64(1).u64(2).b)
        tag = bytes(nt.W().u32(1454514655).b)
        overlong_one = b"\x81" + b"\x80" * 9 + b"\0"
        for frame in (header + overlong_one + tag + b"\1A", header + b"\1" + tag + overlong_one + b"A"):
            with self.subTest(frame=frame), self.assertRaises(AssertionError):
                snapshot(frame)

    def test_join_offer_text_requires_the_same_ids_as_live_replay(self):
        from verify_offer_text import check_definitions
        live = dict(epoch=1, revision=2, texts={3: "A", 4: "B"})
        join = dict(live, texts=[dict(id=3, text="A"), dict(id=4, text="B")])
        check_definitions(join, live)
        for texts in ([dict(id=4, text="A"), dict(id=3, text="B")], join["texts"] * 2):
            with self.assertRaises(AssertionError):
                check_definitions(dict(join, texts=texts), live)

    def test_join_offer_text_requires_a_document_the_client_can_receive(self):
        from verify_offer_text import definitions
        snap = dict(epoch=1, revision=2, texts=[dict(id=1454514655, text="A")])
        raw = json.dumps({"@definitions": [{"offerTexts": snap}]}).encode()
        state = 2166136261
        for b in raw:
            state = ((state ^ b) * 16777619) & 0xffffffff
        compressor = zlib.compressobj(wbits=-15)
        packed = compressor.compress(raw) + compressor.flush()

        def frame(part, data, *, key=state, size=len(raw), count=2):
            return nt.W().u16(1).u32(key).u64(3).u32(size).u32(0).u16(part).u16(count).u8(1).blob(data).b

        link = mock.Mock()
        first = frame(0, packed[:8])
        link.take.side_effect = [first, first, frame(1, packed[8:])]
        self.assertEqual(definitions(link, ["A"]), snap)
        for bad in (frame(0, packed, count=1, key=state ^ 1), frame(0, packed, count=1, size=len(raw) - 1),
                    frame(0, packed, count=1, size=len(raw) + 1), frame(1, packed, count=1),
                    frame(0, packed[:8], count=1), first[:-1]):
            with self.subTest(frame=bad), self.assertRaises(AssertionError):
                link.take.side_effect = [bad]
                definitions(link, ["A"])

    def test_fixture_serial_follows_the_spawn_across_peers_and_cleanup(self):
        f = self.fake()
        lab = self.client(f.port, timeout=3)
        controller = self.client(f.port, name="controller", timeout=3)
        bot = lab.spawn("Bot Alder", timeout=10)
        target = lab.spawn_fixture("tracked", 1, 2, 3)
        bot.accept(target)
        self.assertEqual((f.requests[-1]["target"], f.requests[-1]["serial"]), (4242, 2**63 + 1))
        controller.call("move_fixture", target=target)
        self.assertEqual((f.requests[-1]["target"], f.requests[-1]["serial"]), (4242, 2**63 + 1))
        self.assertTrue(lab.destroy(target))
        self.assertEqual((f.requests[-1]["entity"], f.requests[-1]["serial"]), (4242, 2**63 + 1))
        with self.assertRaisesRegex(labbot.LabBotError, "serial"):
            lab.spawn_fixture("unstamped", 1, 2, 3)

    def test_16_drive_motion_and_accept(self):
        f = self.fake()
        lab = self.client(f.port, timeout=3)
        b = lab.spawn("Bot Alder", timeout=10)
        with self.assertRaises(ValueError):
            b.drive(x=float("nan"))
        b.drive(0.25, 1.0, jump=True, sprint=True)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"},
                         {"op": "drive", "id": 1, "x": 0.25, "y": 1.0, "jump": True, "sprint": True, "sneak": False, "glider": False})
        b.motion()
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"}, {"op": "motion", "id": 1})
        b.pick()
        self.assertEqual(f.requests[-1]["op"], "pick")
        b.accept(4242, offer=31, bypass_pick=True)
        self.assertIs(f.requests[-1]["bypassPick"], True)
        self.assertEqual(labbot.main(["--port", str(f.port), "accept", "1", "4242", "--bypass-pick"]), 0)
        self.assertIs(f.requests[-1]["bypassPick"], True)
        b.accept(4242)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"}, {"op": "accept", "id": 1, "target": 4242})
        b.accept(4242, offer=0x10)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"}, {"op": "accept", "id": 1, "target": 4242, "offer": 16})
        self.assertEqual(labbot.main(["--port", str(f.port), "drive", "1", "0.5", "0.25", "sneak", "glider"]), 0)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"},
                         {"op": "drive", "id": 1, "x": 0.5, "y": 0.25, "jump": False, "sprint": False, "sneak": True, "glider": True})
        self.assertEqual(labbot.main(["--port", str(f.port), "motion", "1"]), 0)
        self.assertEqual(labbot.main(["--port", str(f.port), "accept", "1", "4242", "0x20"]), 0)
        self.assertEqual({k: v for k, v in f.requests[-1].items() if k != "seq"}, {"op": "accept", "id": 1, "target": 4242, "offer": 32})
        with self.assertRaises(SystemExit) as bad_accept:
            labbot.main(["--port", str(f.port), "accept", "1"])
        self.assertEqual(bad_accept.exception.code, 2)
        with self.assertRaises(SystemExit) as bad_drive:
            labbot.main(["--port", str(f.port), "drive", "1", "0", "1", "bogus"])
        self.assertEqual(bad_drive.exception.code, 2)


if __name__ == "__main__":
    unittest.main(verbosity=2)
