#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Lab scripts that wait for what happens instead of sleeping (docs/re/labbot.md, "Blows and guards"; tools/lab/README.md).

The server runs the mod lab-agent (mods/tests/lab-agent) in place of labbot-test. It notes every event and answers a
question for one the moment it is there. Everything of labbot.py works too.

    import sys; sys.path.insert(0, "<worktree>/tools/labbot"); import labagent
    lab = labagent.Agent(port)
    alder = lab.bot_called("Alder")              # it joined by itself (bots.json); or lab.spawn("Alder")
    alder.free()                                 # its first scene is over
    alder.arm("Weapon_T1_1H_Sword_01")
    dummy = lab.spawn_entity("Enemy_Vukah_Melee", x, y, z)
    blows = alder.swing(dummy, times=3)          # three blows, over one after the other
    lab.wait("hit.done", count=3, target=dummy)  # they took health; an error says what came instead
    lab.health(dummy)

A wait looks at everything since the last thing the script did (swing, block, arm, mark), so an event that came before the
question counts, and one from before the deed does not. `since=0`: since the server started.
There is no sleep in this file, and none is needed: a script that wants time to pass says for what (`settle` for steps)."""
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import labbot  # noqa: E402
from labbot import LabBotError, NoAnswer  # noqa: E402,F401

LONGEST_WAIT = 40.0  # one question; kiln.net forgets a lab peer that says nothing for 60 s


class NotSeen(LabBotError):
    """What a script waited for did not happen in time. `events`: those that did, of the ones asked for."""

    def __init__(self, text, events):
        super().__init__(text)
        self.events = events


class Agent(labbot.Lab):
    """The lab's server, with its events."""

    seen = 0  # the last event before the script's last deed: where a wait begins

    def _connect(self):
        peer = super()._connect()
        self.peer = peer
        if self.ask("clock").get("step") is None:
            peer.s.close()
            raise LabBotError("the server has the bots' control channel but not the lab agent: load lab-agent in place of labbot-test")
        return peer

    # ---- events ----
    def wait(self, event, count=1, within=10.0, since=None, **where):
        """Waits until `count` events called `event` (a name, or a list: one of them) with these fields came. The event, or
        the list of them for count > 1. Raises NotSeen after `within` seconds."""
        since, found, end = self.seen if since is None else since, [], time.monotonic() + within
        while True:
            left = min(max(end - time.monotonic(), 0.0), LONGEST_WAIT)
            rep = self.ask("wait", timeout=left + self.timeout, event=event, where=_plain(where), count=count - len(found), since=since, within=left)
            if not rep.get("ok") and not rep.get("timeout"):
                raise LabBotError(f"wait: {rep.get('error')}")
            found += rep["events"]
            since = rep["last"]
            if rep["ok"]:
                return found[0] if count == 1 else found
            if time.monotonic() >= end:
                raise NotSeen(f"{rep['error']} ({len(found)} of {count} in the {within:g} s asked for)", found)

    def events(self, event=None, since=None, **where):
        """The events so far (called `event`, with these fields), without waiting."""
        since, found, where = self.seen if since is None else since, [], _plain(where)
        now = self.clock()["last"]  # what comes while it asks is not waited for
        while since < now:
            rep = self.call("events", since=since, **({"name": event} if event else {}))
            found += [e for e in rep["events"] if all(e.get(k) == v for k, v in where.items())]
            since = rep["last"]
        return found

    def hits(self, target=None, **where):
        """How many hits took health since the script's last deed."""
        return len(self.events("hit.done", **({"target": target} if target is not None else {}), **where))

    def mark(self, name):
        """Notes the event `mark`; waits begin here."""
        return self._deed(self.call("mark", name=name))

    def clock(self):
        """{"step", "utc", "last"}: the server's now."""
        return self.call("clock")

    def settle(self, steps=5):
        """Lets the server make `steps` further steps."""
        return self.call("settle", timeout=self.timeout + steps / 5, steps=steps)

    def until(self, look, good=bool, within=10.0, steps=2):
        """For what no event tells (another mod's own state): asks `look()` again after every few server steps until `good` of
        its answer is true, and returns that answer. Raises NotSeen with the last answer after `within` seconds."""
        end = time.monotonic() + within
        while not good(got := look()):
            if time.monotonic() >= end:
                raise NotSeen(f"not so within {within:g} s; the last answer: {str(got)[:300]}", [])
            self.settle(steps)
        return got

    def _deed(self, rep):
        self.seen = rep["last"]
        return rep

    # ---- facts ----
    def health(self, entity):
        return self.call("health", entity=entity)["health"]

    def chest(self, entity):
        """What a chest, or any inventory, holds: [{"slot", "item", "name", "count", "category"}]."""
        return self.call("chest", entity=entity)["slots"]

    def save(self, timeout=70.0):
        """Has the world written and waits for the file: its revision."""
        return self.call("save", timeout=timeout)["revision"]

    # ---- bots ----
    def join(self, name, group="admin", index=0):
        return Fighter(self, super().join(name, group, index).id, name)

    def bot(self, bot_id):
        return Fighter(self, bot_id, super().bot(bot_id).name)

    def bot_called(self, name, within=90.0):
        """The bot that joined by itself under this name (bots.json), once it is in the world."""
        return Fighter(self, self.wait("bot.spawned", within=within, since=0, name=name)["bot"], name)


class Fighter(labbot.Bot):
    """A bot that can fight."""

    def wait_ready(self, timeout=90.0):
        """Until its player is in the world."""
        came = self.lab.wait(["bot.spawned", "bot.left"], within=timeout, since=0, bot=self.id)
        if came["event"] == "bot.left":
            raise LabBotError(f"bot {self.id} '{self.name}' left: {came['reason']}")
        return self.info()

    def free(self, within=40.0):
        """Until the first scene of a new character is over: it can use items and fight."""
        return self.lab.wait("bot.intro_over", within=within, since=0, bot=self.id)

    def arm(self, item, count=None, slot=None, timeout=45.0):
        """Gives the item and puts it where the game has it: a weapon in hand, a shield, arrows or a spell in their slots;
        slot="RangedWeapon": a bow or staff in the ranged slot, for swing(weapon="RangedWeapon")."""
        args = {k: v for k, v in (("count", count), ("slot", slot)) if v is not None}
        return self.lab._deed(self.lab.call("arm", timeout=timeout, id=self.id, item=item, **args))

    def swing(self, target=None, at=None, times=1, kind="light", weapon=None, within=None):
        """`times` blows (or shots) at an entity or a place, as a player gives them; returns their `swing.done` events once
        the last is over. Raises LabBotError when the game began one of them not at all, with why. A shot can still be
        flying then: wait for its `hit.done`."""
        args = {"target": target, "at": None if at is None else list(at), "weapon": weapon}
        self.lab._deed(self.lab.call("swing", id=self.id, times=times, kind=kind, **{k: v for k, v in args.items() if v is not None}))
        blows = self.lab.wait("swing.done", count=times, within=within or 40.0 + 12.0 * times, bot=self.id)
        blows = blows if times > 1 else [blows]
        for b in blows:
            if not b["started"]:
                raise LabBotError(f"bot {self.id} '{self.name}', blow {b['blow']} of {times} with {b['weapon']}: {b['error']}")
        return blows

    def block(self, on=True, target=None, timeout=45.0):
        """The guard up, kept towards `target`, or down; returns once the game says so."""
        return self.lab._deed(self.lab.call("block", timeout=timeout, id=self.id, on=on, **({} if target is None else {"target": target})))


def _plain(where):
    # a fixture stands for its entity in an event
    return {k: v.entity if isinstance(v, labbot.Fixture) else v for k, v in where.items()}


def main(argv=None):
    """labagent.py --port P events [NAME] | wait NAME [SECONDS]: what the server noted, one JSON line each."""
    args = sys.argv[1:] if argv is None else argv
    if len(args) < 3 or args[0] != "--port" or args[2] not in ("events", "wait") or (args[2] == "wait" and len(args) < 4):
        print(main.__doc__, file=sys.stderr)
        return 2
    try:
        with Agent(int(args[1])) as lab:
            if args[2] == "events":
                out = lab.events(args[3] if len(args) > 3 else None, since=0)
            else:
                out = [lab.wait(args[3], within=float(args[4]) if len(args) > 4 else 10.0, since=lab.clock()["last"])]
        for e in out:
            print(json.dumps(e))
        return 0
    except LabBotError as e:
        print(f"labagent: {e}", file=sys.stderr)
        return 2 if isinstance(e, NoAnswer) else 1


if __name__ == "__main__":
    sys.exit(main())
