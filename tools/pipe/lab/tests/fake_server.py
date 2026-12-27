# SPDX-License-Identifier: MIT
"""A stand-in for the game's server with Kiln: writes the same log lines and files, and speaks the bots' control channel.

world.py puts it into a `game` part as enshrouded_server.exe, and the `wine` part's bin/wine just runs it. So the runner starts, watches
and stops it exactly as it does the real one. How it misbehaves stands in kiln/config/fake.json, which a scenario writes with
[server] config or restart's config. A Kiln (a runtime part) may have its own faults in kiln/fake-build.json, and the game (a game part) in fake-game.json:

    boot_s        how long the start takes                      rate          server steps a second (60)
    die           [when, exit code, n]: "start", or the nth (1) time of an op
    error         with die: the game's own error, the last thing in its log, without the line's end; "error_out": only in what it prints
    hang          when: it stops answering and working
    killed        when: ends by SIGKILL, as if from outside     deaf          true: a stop is not heard
    lose          so many of a swing's hits get lost            flaky         a file: hits are lost only while it does not exist
    refuses       [op]: "unknown op"                            fault         a fault line: "native" or "mod"
    without_mod   a mod that does not load                      row_off       a capability row that is off
    stamp, image  another build stamp, another game's hash      silent        true: the agent writes nothing
    writes        a file of the game that it writes into        child         true: leaves a process behind
    drops         a kind of event: counted and never written    exit          the exit code after a stop
    order         the load order that the log tells, or false: none
    port_taken    true: the lab port cannot be opened           never         true: a swing's blows never begin
    listener      what goes wrong while the mod hit-listener listens: it "loses" the hits that it heard, it hears "nothing",
                  the bot "sits" and strikes no blow, its command is "dead", or one hit is lost "once", or
                  "both" one with and one without it, or every second one of a swing's, "half"
    without_command  true: hit-listener has no command            lazy          true: the first creature that a guard waits for never strikes
    in_the_way    true: a swing's hits land on something else
    builds        {"this": {...}, "last": {...}}: what goes wrong only in that Kiln; `build` in its fake-build.json says which one it is
    idle          Kiln does nothing, for this reason              unverified    true: Kiln does not know this build of the game
    no_reload     why a mod is not loaded again (kiln/control)
    api           "0.2": it loads only mods whose manifest names this mod API, or none
    hostless      true: nobody loads mods, and the log has no line about them
    errors        [text]: error lines of a start
    chokes_on     a file: when it is there, a mod fails
    keeper        what goes wrong with the lab mod gate-keeper: fake_keeper.py
    loaders       what goes wrong with the mods of other loaders: fake_loaders.py
    villager      what a request to a busy villager comes to (gate-villager), which else waits 8 s and says why: it is "mute" as in
                  0.2.0-dev.33.33, "refused", "left" by another action, comes at "once", or there is "nowhere" for the villager to stand
    replay        [file]: one recorded kiln.log for each start, written instead of its own mods' lines
A mod's file says.txt holds lines that the mod "logs" once the world runs.
"""
import json
import os
from pathlib import Path
import signal
import socket
import sys
import time
import zipfile

REPO = "@REPO@"
sys.path[:0] = [REPO + "/tools/nettest", "@TESTS@"]
import fake_keeper  # noqa: E402
import fake_loaders  # noqa: E402
import nettest as nt  # noqa: E402

CID = 7
T0 = time.monotonic()
HERE = Path.cwd()


def load(rel, empty):
    try:
        return json.loads((HERE / rel).read_text())
    except (OSError, ValueError):
        return empty


class Server:
    def __init__(self):
        self.how = {**load("fake-game.json", {}), **load("kiln/fake-build.json", {}), **load("kiln/config/fake.json", {})}
        self.how.update(self.how.get("builds", {}).get(self.how.get("build", "this"), {}))
        self.port = load("kiln/config/network.json", {}).get("labPort")
        packed = [json.loads(zipfile.ZipFile(p).read("kiln.mod.json"))["id"] for p in (HERE / "kiln/mods").glob("*.kiln")]
        self.mods = sorted([p.parent.name for p in (HERE / "kiln/mods").glob("*/kiln.mod.json")] + packed)
        self.agent = "lab-agent" in self.mods and not self.how.get("silent")
        for d in ("logs", "kiln/logs", "kiln/state", "kiln/data/lab-agent", "savegame"):
            (HERE / d).mkdir(parents=True, exist_ok=True)
        kiln = Path("dinput8.dll").exists()  # without it this is the bare game, and nobody writes Kiln's log
        self.game, self.log = open("logs/enshrouded_server.log", "a", newline=""), open("kiln/logs/kiln.log" if kiln else os.devnull, "a")
        self.events = open("kiln/data/lab-agent/events.jsonl", "a") if self.agent else None
        keeps = "gate-keeper" in self.mods
        self.world = load("savegame/world0.ksd", dict(revision=0, note="", **({} if keeps else dict(id="00000000-1111-2222-3333-444444444444"))))
        self.keeper = fake_keeper.Keeper(self, nt) if keeps else None
        self.parts = {}
        self.bots, self.things, self.later, self.ending, self.last = {}, {}, [], False, 0
        self.moments = []
        self.listening, self.trouble = "hit-listener" in self.mods, self.how.get("listener")
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.settimeout(0.01)

    # ---- what it writes ----
    def step(self):
        return int((time.monotonic() - T0) * self.how.get("rate", 60))

    def say(self, who, text, letter="I"):
        t = time.time()
        self.log.write(f"[{letter} {time.strftime('%H:%M:%S', time.gmtime(t))}.{int(t % 1 * 1000):03d}] [{who}] {text}\n")
        self.log.flush()

    def play(self, text):
        self.game.write(f"[I 00:00:00,000] {text}\r\n")
        self.game.flush()

    def tell(self, name, /, **fields):
        if self.agent:
            self.last += 1
        if self.agent and name != self.how.get("drops"):
            now = time.time()
            utc = f"{time.strftime('%Y-%m-%dT%H:%M:%S', time.gmtime(now))}.{int(now % 1 * 1000):03d}Z"
            self.events.write(json.dumps(dict(event=name, step=self.step(), utc=utc, **fields)) + "\n")
            self.events.flush()

    def when(self, moment):
        """What goes wrong at the start or at an operation."""
        code, self.moments = self.how.get("die", ["", 0]), self.moments + [moment]
        if code[0] == moment and self.moments.count(moment) == (code[2:] or [1])[0]:
            self.log.flush()
            if text := self.how.get("error"):
                self.game.write(f"[X 00:00:00,001] {text}")
                self.game.flush()
            if text := self.how.get("error_out"):
                print(f"[X 00:00:00,001] {text}", flush=True)
            os._exit(code[1])
        if self.how.get("killed") == moment:
            os.kill(os.getpid(), signal.SIGKILL)
        if self.how.get("hang") == moment:
            while not self.ending:
                time.sleep(0.05)
            os._exit(0)

    # ---- its life ----
    def boot(self):
        signal.alarm(300)  # whatever goes wrong in a test, this is not running tomorrow
        starts = int((HERE / "kiln/data/starts").read_text()) + 1 if (HERE / "kiln/data/starts").exists() else 1
        (HERE / "kiln/data/starts").write_text(str(starts))
        self.say("kiln", f"{self.how.get('stamp') or load('kiln/stamp.json', {}).get('stamp', 'Kiln 0.2.0-fake')} starting (pid {os.getpid()})")
        self.say("kiln", f"game image: base=0 size=0x1 .text=0x1 bytes sha256={self.how.get('image', '0' * 64)} codeview=0 (hashed in 1 ms)")
        if why := self.how.get("idle"):
            self.say("kiln", f"safe idle: {why}; the game runs without mods", "W")
        else:
            self.say("kiln", f"build {self.how.get('image', '0' * 64)}: {'UNVERIFIED (policy any)' if self.how.get('unverified') else 'verified'}")
        for text in self.how.get("errors", []):
            self.say("kiln", text, "E")
        time.sleep(self.how.get("boot_s", 0.1))
        self.when("start")
        if self.how.get("child") and os.fork() == 0:
            os.setsid()
            if os.fork():
                os._exit(0)
            for f in (0, 1, 2):
                os.dup2(os.open(os.devnull, os.O_RDWR), f)
            time.sleep(100)
            os._exit(0)
        if f := self.how.get("writes"):
            os.chmod(f, 0o644)
            with open(f, "r+b") as x:
                x.write(b"X")
        def loads(m):
            return m != self.how.get("without_mod") and load(f"kiln/mods/{m}/kiln.mod.json", {}).get("apiVersion", self.how.get("api")) == self.how.get("api")
        good = [m for m in self.mods if loads(m)]
        for m in set(self.mods) - set(good):
            self.say("host", f"{m}: entry assembly could not be loaded: it asks for a member that is not there", "E")
        rows = ["kiln.labbot", "combat.hits", "labbot.join", "spawn.create", "items.equip", "saves.player_storage", "saves.request", *(f"stand.in_{n:03}" for n in range(120))]
        (HERE / "kiln/state/capabilities.json").write_text(json.dumps(dict(format=1, capabilities=[
            dict(name=r, state="unavailable" if r == self.how.get("row_off") else "available", reasonText="switched off" if r == self.how.get("row_off") else "") for r in rows])))
        order, failed = self.how.get("order", ", ".join(good) or "-"), len(self.mods) - len(good) + bool((f := self.how.get("chokes_on")) and Path(f).exists())
        if self.how.get("hostless"):
            good = []
        else:
            self.say("host", f"mods: {len(good)} loaded, {failed} failed, 0 skipped" + (f"; load order: {order}" if order else ""))
        self.tell("mods.done", loaded=len(good), failed=failed, skipped=0)
        if not self.how.get("idle"):
            self.say("kiln", "boot complete; handing control to the game")
        self.say("service:kiln-saves.dll", f"saves: world loaded: slot 0x0001 (world0.ksd), {self.world['id']}, revision {self.world['revision']}")
        self.say("kiln", "quests: world progress: 33 boss placements (13 with a kill record) from 12454 templates and 1601 chunks in 9.98 s (views)")
        if pa := self.how.get("playeranim"):
            (HERE / "kiln/data/playeranim").mkdir(parents=True, exist_ok=True)
            (HERE / "kiln/data/playeranim/status.json").write_text(json.dumps({"hash": pa.get("hash", "0" * 16), "villager": {"hash": pa.get("villager", "0" * 16)}}))
        if self.how.get("port_taken"):
            self.say("service:kiln-net.dll", "net: lab transport: the port is taken", "E")
        elif self.port and {"lab-agent", "labbot-test"} & set(good):
            try:
                self.sock.bind(("127.0.0.1", self.port))
                self.say("mod:lab", "control channel labbot:control v1 open")
                self.tell("channel.open", channel="labbot:control", version="1")
            except OSError as exc:
                self.say("service:kiln-net.dll", f"net: lab transport: {exc}", "E")
        self.play("[game_server] Switching state from LoadEcsScene to Run after 1.0s")
        self.tell("world.running")
        self.tell("registry.done")
        if self.how.get("fault") == "native":
            self.say("mod:lab", "tick handler faulted (0xC0000005) and is off now", "E")
        if self.how.get("fault") == "mod":
            self.say("host", "mod lab threw in OnTick (1/5): System.NullReferenceException: Object reference not set", "E")
        if replay := self.how.get("replay"):
            text = Path(replay[starts - 1]).read_text(errors="replace")
            self.log.write("".join(x + "\n" for x in text.splitlines() if "[mod:" in x or "] saves: " in x or x.startswith("[E ")))
            self.log.flush()
        self.visits = False
        if "loaders-probe" in good:
            fake_loaders.runs(self)
        for m in good:
            self.says(m)

    def says(self, m):
        f = HERE / "kiln/mods" / m / "says.txt"
        for line in f.read_text().splitlines() if f.exists() else ():
            self.say(f"mod:{m}", line.replace("NOTE", json.dumps(dict(note=self.world["note"], task=load("kiln/data/task.json", None)))))

    def control(self):
        """Kiln's control folder: reload <mod>."""
        for f in sorted((HERE / "kiln/control").glob("*.cmd")):
            word, mod = f.read_text().split()
            f.unlink()
            why = self.how.get("no_reload")
            if word == "reload" and not why:
                self.says(mod)
            f.with_suffix(".result.json").write_text(json.dumps(dict(command=f"{word} {mod}", ok=not why, message=why or f"reloaded {mod}")))

    def save(self, stop=False):
        self.world["revision"] += 1
        kept = {"kept": self.keeper.to_save(load("savegame/world0.ksd", {}), stop)} if self.keeper else {}
        (HERE / "savegame/world0.ksd").write_text(json.dumps({**self.world, **kept}))
        if self.keeper:
            self.keeper.saved(self.world["revision"])
        self.say("service:kiln-saves.dll", f"saves: world written: revision {self.world['revision']}")
        self.tell("world.saved", revision=self.world["revision"])
        return self.world["revision"]

    def end(self, *_):
        if not self.how.get("deaf"):
            self.ending = True

    def run(self):
        signal.signal(signal.SIGINT, self.end)
        self.boot()
        while not self.ending:
            now = time.monotonic()
            for x in [x for x in self.later if x[0] <= now]:
                self.later.remove(x)
                x[1]()
            self.control()
            try:
                data, addr = self.sock.recvfrom(70000) if self.sock.getsockname()[1] else (time.sleep(0.01), None)
            except (TimeoutError, InterruptedError):
                continue
            if data and data[:2] == nt.MAGIC:
                self.frame(data, addr)
        if self.how.get("loaders") != "unsaved":
            self.save(stop=True)
        self.play("[app] Trigger gameflow shutdown, exit: Ctrl_C")
        sys.exit(self.how.get("exit", 0))

    # ---- the channel ----
    def frame(self, data, addr):
        r = nt.R(data, 4)
        if data[3] == nt.T_HELLO:
            r.u16(); r.string(); r.u32()
            for _ in range(r.varu()):
                r.string(); r.string(); r.u8()
            for _ in range(r.varu()):
                r.u16(); r.string(); r.string(); r.boolean()
            props = dict((r.string(), r.string()) for _ in range(r.varu()))
            if pa := self.how.get("playeranim"):
                bad = []
                if pa.get("hash") and props.get("kiln.playeranim") != pa["hash"]:
                    bad.append("This server's player animations don't match your game's")
                if pa.get("villager") and props.get("kiln.playeranim.villager") != pa["villager"]:
                    bad.append("This server's villager animations don't match your game's")
                if bad:
                    w = nt.frame(nt.T_REJECT).string(" ".join(bad)).varu(len(bad))
                    for line in bad:
                        w.string(line)
                    self.sock.sendto(bytes(w.varu(0).b), addr)
                    return
            channels = [(CID, "labbot:control"), *([(fake_keeper.CID, fake_keeper.CHANNEL)] if self.keeper else [])]
            w = nt.frame(nt.T_WELCOME).u16(1).string("0.2.0-fake").u32(1).string("refuse").u32(8000).varu(0).varu(len(channels))
            for cid, name in channels:
                w.u16(cid).string(name).string("1").boolean(False)
            self.sock.sendto(bytes(w.varu(0).varu(0).b), addr)
        elif data[3] == nt.T_FRAG:
            cid, seq, i, count = r.u16(), r.u32(), r.u16(), r.u16()
            self.parts.setdefault((addr, seq), {})[i] = r.rest()
            if len(got := self.parts[addr, seq]) == count:
                r = nt.R(b"".join(got[k] for k in range(count)))
                msg, _ = r.u16(), r.u32()
                self.message(cid, msg, r.rest(), addr)
        elif data[3] == nt.T_DATA:
            self.message(r.u16(), r.u16(), r.rest(), addr)

    def message(self, cid, msg, body, addr):
        if self.keeper and cid == fake_keeper.CID:
            self.keeper.heard(addr, msg, body)
        elif cid == CID and msg == 0:
            q = dict(json.loads(nt.R(body).string()), addr=addr)
            self.when(q["op"])
            try:
                if q["op"] in self.how.get("refuses", []) or not hasattr(self, "op_" + q["op"]):
                    raise ValueError(f"unknown op '{q['op']}'")
                if q["op"] in ("clock", "settle", "mark", "swing", "block", "arm", "health", "chest", "save") and not self.agent:
                    raise ValueError(f"unknown op '{q['op']}'")
                a = dict(getattr(self, "op_" + q["op"])(q) or {})
            except (ValueError, KeyError) as exc:
                a = dict(ok=False, error=str(exc))
            a = {"ok": True, **a, "seq": q["seq"]}
            wait = a.pop("after", 0)
            self.later.append((time.monotonic() + wait, lambda: self.sock.sendto(bytes(nt.frame(nt.T_DATA).u16(CID).u16(1).raw(nt.W().string(json.dumps(a)).b).b), addr)))

    def op_status(self, q):
        return dict(available=True, bots=len(self.bots))

    def op_join(self, q):
        i = len(self.bots) + 1
        rights = [g["canKickBan"] for g in load("enshrouded_server.json", {}).get("userGroups", [])]  # as the game: without groups nobody is an admin
        self.bots[i] = dict(id=i, name=q["name"], admin=q["group"] == "admin" and any(rights), phase="Connecting", entity=0, reason="", at=[10.0, 20.0, 30.0], items=[])
        return dict(id=i)

    def bot(self, q):
        if q.get("id") not in self.bots:
            raise ValueError(f"no bot {q.get('id')}")
        return self.bots[q["id"]]

    def op_info(self, q):
        b = self.bot(q)
        if b["phase"] == "Connecting":
            b.update(phase="InGame", entity=100 + b["id"])
            self.tell("bot.spawned", bot=b["id"], entity=b["entity"], name=b["name"])
            if self.visits:
                fake_loaders.joined(b["id"])
        elif b["phase"] == "Leaving":
            b.update(phase="Left", entity=0, reason="logged out")
            self.tell("bot.left", bot=b["id"], reason="logged out")
        return dict(bot={k: b[k] for k in ("id", "name", "phase", "entity", "reason")})

    def op_ready(self, q):
        b = self.bot(q)
        self.later.append((time.monotonic() + 0.2, lambda: self.tell("bot.intro_over", bot=b["id"])))

    def op_leave(self, q):
        self.bot(q)["phase"] = "Leaving"

    def op_teleport(self, q):
        self.bot(q)["at"] = [q["x"], q["y"], q["z"]]
        return dict(position=self.bot(q)["at"])

    def op_drive(self, q):
        self.bot(q)

    def op_position(self, q):
        return dict(position=self.bot(q)["at"])

    def op_give(self, q):
        self.bot(q)["items"].append(dict(slot=len(self.bot(q)["items"]), item=1, name=q["item"], count=q["count"], category="x"))
        return dict(status="Done", done=q["count"])

    def op_inventory(self, q):
        return dict(slots=self.bot(q)["items"])

    def op_command(self, q):
        b, word = self.bot(q), q["line"].split()
        if word[0] == "listen" and "hit-listener" in self.mods and not self.how.get("without_command"):
            if self.trouble == "dead":
                return dict(found=True, done=True, output=["?"])
            self.listening = word[1] == "on"
            self.tell("hit-listener.listening", on=self.listening)
            return dict(found=True, done=True, output=[word[1]])
        if word[0] == "villagers" and "gate-villager" in self.mods:
            self.later.append((time.monotonic() + 0.2, self.villager))
            return dict(found=True, done=True, output=[])
        if word[0] == "keep" and self.keeper:
            self.keeper.command(b, q["line"])
            return dict(found=True, done=True, output=[])
        if word[0] not in ("lab", "admin"):
            return dict(found=False)
        if word[0] == "admin" and not b["admin"]:
            return dict(found=True, denied=True)
        if word[1:2] == ["note"]:
            self.world["note"] = word[2]
        self.say("mod:lab", f"lab: SAID {json.dumps(dict(by=b['name'], line=q['line']))}")
        return dict(found=True, done=True, output=["ok"])

    def villager(self):
        how = self.how.get("villager")
        if how == "nowhere":
            self.say("mod:gate-villager", "FAILED InvalidOperationException: no place holds it")
            return
        idle = dict(n=1, busy=False, refused=None, end="Completed", waited_s=0.1, silent_s=0.1, busy_with="", reason="")
        asked = dict(idle, n=2, busy=True, waited_s=8.1, busy_with="A1B2 (3)", reason="it plays another action")
        asked.update(dict(mute=dict(silent_s=8.1, reason=""), refused=dict(refused="the action is not declared"), left=dict(end="Interrupted"), once=dict(waited_s=0.2)).get(how, {}))
        for x in (idle, asked):
            self.say("mod:gate-villager", f"ASKED {json.dumps(x)}")
        self.say("mod:gate-villager", "DONE")

    def op_standin(self, q):
        if self.keeper:
            self.keeper.stands_in(q["addr"], self.bot(q))

    def op_spawn(self, q):
        if q["template"].startswith("Wrong"):
            raise ValueError(f"no template {q['template']}")
        e = 5000 + len(self.things)
        self.things[e] = dict(health=1000.0)
        return dict(entity=e, serial=e + 7, template=q["template"])

    def op_destroy(self, q):
        return dict(destroyed=self.things.pop(q["entity"], None) is not None)

    def op_clock(self, q):
        return dict(step=self.step(), last=self.last)

    def op_settle(self, q):
        return dict(step=self.step() + q["steps"], after=q["steps"] / self.how.get("rate", 60))

    def op_mark(self, q):
        self.tell("mark", name=q["name"])
        return dict(step=self.step())

    def op_arm(self, q):
        self.bot(q)["arm"] = q["item"]
        return dict(slot=0)

    def op_block(self, q):
        if q["on"] and self.how.pop("lazy", False):
            return dict(id=q["id"], on=True)
        if q["on"] and not (self.listening and self.trouble == "loses"):
            self.later.append((time.monotonic() + 0.1, lambda: self.tell("block.done", bot=q["id"], by=q["target"], damage=0, stamina=9)))
        return dict(id=q["id"], on=q["on"])

    def op_health(self, q):
        return dict(health=self.things[q["entity"]]["health"], max=1000.0)

    def op_save(self, q):
        return dict(revision=self.save())

    def op_swing(self, q):
        b, lost = self.bot(q), self.how.get("lose", 0)
        if (f := self.how.get("flaky")) and Path(f).exists():
            lost = 0
        elif f:
            Path(f).write_text("the first run was here")

        def blow(n):
            if self.how.get("never") or self.listening and self.trouble == "sits":
                self.tell("swing.done", bot=b["id"], weapon="", blow=n + 1, started=False, error="the bot sits")
                return
            gone = self.trouble == "both" or self.listening and (self.trouble in ("loses", "once") or self.trouble == "half" and n % 2 == 1)
            if gone and self.trouble in ("both", "once"):
                self.trouble = "once" if self.trouble == "both" else ""
            if self.listening and self.trouble != "nothing":
                self.tell("hit-listener.heard", by=b["entity"], target=q["target"], impact=n)
            if self.how.get("in_the_way"):
                self.tell("hit.done", by=b["entity"], target=1, damage=25.0, health=900.0)
            elif n >= lost and not gone and q["target"] in self.things:
                t = self.things[q["target"]]
                t["health"] -= 25.0
                self.tell("hit.done", by=b["entity"], target=q["target"], damage=25.0, health=t["health"])
            self.tell("swing.done", bot=b["id"], weapon=b.get("arm", ""), blow=n + 1, started=True)
        for n in range(q["times"]):
            self.later.append((time.monotonic() + 0.03 * (n + 1), lambda n=n: blow(n)))
        return dict(started=q["times"])


Server().run()
