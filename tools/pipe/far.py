# SPDX-License-Identifier: MIT
"""What is not on this machine, as the engine sees it: the shared store, helpers that take ready steps, and the machine that
runs the effects (`needs = ["pc"]`). All of it may be missing or go away at any time; the engine then does what it can alone.

A helper is `pipe work` on another machine with the same commit (work.py). It gets a step only when there is no room for it
here, when this machine does not offer what the step needs, or when it is a lab. It works out the step's key itself and refuses a step whose key
is another one there. A helper that is silent for SILENT_S is given up: its steps run here, and what it still says is ignored.
"""
import concurrent.futures
import os
import threading
import time

import formats
import keys
from execute import OVERSELL, fits, flaw, share, unfit
from formats import PipeError
from shared import shareable

SILENT_S = float(os.environ.get("PIPE_HELPER_SILENT_S", 60))
PC_WAIT_S = float(os.environ.get("PIPE_PC_WAIT_S", 7200))   # so long an effect waits for the machine that can run it
BEAT_S = min(15.0, SILENT_S / 4)
CHECKS_AT_ONCE = 4       # so many checks are asked for in the shared store at a time: the door answers eight questions at once
LOST = {"effect": 3}     # so often a step may be lost with its helper before it is not given away any more; others: once


class Helper:
    def __init__(self, name, about):
        self.name, self.id = name, about["id"]
        self.cores, self.ram_gb = about["cores"], about["ram_gb"]
        self.offers, self.kinds = set(about["offers"]), set(about["kinds"])
        self.heard = time.monotonic()
        self.tasks = {}          # number -> (Task, cores and GB held back for it, since when)
        self.refused = 0
        self.pressure = bool(about.get("pressure"))
        self.timing = about.get("timing", True)

    def free_cores(self, empty=False):
        return int(self.cores * OVERSELL) - (0 if empty else sum(x[1] for x in self.tasks.values()))

    def room(self, t, seen, empty=False):
        """What the step would get there, as execute.share says it, or None. empty: if nothing else ran there."""
        s = t.step
        if (self.pressure and not empty) or s.kind not in self.kinds or not set(s.needs) <= self.offers:
            return None
        if s.cls == "timing" and not self.timing:
            return None
        used = [] if empty else list(self.tasks.values())
        if used and "timing" in (s.cls, *(x[0].step.cls for x in used)):
            return None   # one that measures time has nothing beside it
        ram = s.ram_gb * t.next[1]
        got = share(s, ram, seen, self.cores, self.free_cores(empty))
        free = self.ram_gb - sum(x[2] for x in used)
        growth = max((other.step.ram_gb * other.next[1] - held for other, _, held, _ in used), default=0)
        return got if got and fits(free, growth, ram, got[2]) else None


class Far:
    def __init__(self, line, shared, say=print):
        self.line, self.shared, self.say = line, shared, say
        self.engine = None
        self.helpers = {}
        self._found = set()      # (step, key) that came from the shared store
        # a thousand checks ask for their answers: a few at a time, so that the door's other questions get through
        self._asking = concurrent.futures.ThreadPoolExecutor(CHECKS_AT_ONCE, thread_name_prefix="seek")
        self._mx = threading.RLock()
        self._over = threading.Event()

    def join(self, engine):
        self.engine = engine
        threading.Thread(target=self._listen, daemon=True, name="far").start()

    def _away(self, t, where, cores=0, ram=0.0):
        t.state, t.away, t.grant = "running", where, (cores, ram)

    # ------------------------------------------------------------ the shared store

    def seek(self, t):
        """Looks for the result there, beside the engine's loop. False if there is nothing to look for."""
        if t.sought or not self.line.post.there():
            return False
        check = keys.takeable(t.step)
        if check and self.engine.store.result(t.step.name, t.key):   # this machine knows this answer, and may know it is a red one
            return False
        if not (check or shareable(t.step, self.engine.image(t.step))):
            return False
        t.sought = True
        self._away(t, "the shared store")
        if check:
            self._asking.submit(self._seek, t)
        else:
            threading.Thread(target=self._seek, args=(t,), daemon=True, name=f"seek {t.step.name}").start()
        return True

    def _seek(self, t):
        try:
            if self.shared.find(t.step.name, t.key):
                self._found.add((t.step.name, t.key))
        except Exception as e:  # noqa: BLE001 - the shared store only saves time
            self.say(f"{t.step.name} was not taken from the shared store: {type(e).__name__}: {e}")
        finally:
            self.engine.ended.put((t, None))

    def passed(self, t):
        """The engine has a PASS: others may take it, or need its outputs."""
        s, r = t.step, t.result
        if r["verdict"] != "PASS":
            return
        if keys.takeable(s):   # a clean pass that was really run: others may take it, and compare their counts with it
            if r["reused_from"] is None and r["image"].startswith("unsealed+") and not flaw(r):
                self.shared.offer(r, True)
            return
        record = shareable(s, self.engine.image(s)) and (s.name, t.key) not in self._found
        # what an effect made must outlive this machine: it is not simply done again (runs.learn_before)
        if record or ((self.helpers or s.kind == "effect") and r["outputs"] and not self.shared.has(r)):
            self.shared.offer(r, record)

    # ------------------------------------------------------------ steps for others

    def elsewhere(self, t, lacks=()):
        """For a step that this machine cannot run at all. True: given away. False: it waits for somebody who will take it.
        None: there is nobody."""
        if self.give(t):
            return True
        if t.lost >= LOST.get(t.step.kind, 1):
            return None
        with self._mx:
            if self._may_go(t) and any(h.room(t, self.engine.seen(t), empty=True) for h in self.helpers.values()):
                return False
        if "pc" not in lacks:
            return None
        if t.waits is None:
            t.waits = time.monotonic()
            self.engine.run.journal.write("wait", step=t.step.name, **{"for": "pc"})
            self.say(f"{t.step.name} waits for the machine that runs the effects")
        return False if time.monotonic() - t.waits < PC_WAIT_S else None

    def _may_go(self, t):
        s = t.step
        return not s.inputs and t.next[0] == "declared" and t.lost < LOST.get(s.kind, 1) and all(x["verdict"] in ("INFRA", "UNSURE") for x in t.tries) and \
            (s.kind not in ("build", "pack") or shareable(s, self.engine.image(s)))

    def give(self, t):
        """Hands the step to the helper with the most room. False if none has room for it now."""
        e, s = self.engine, t.step
        if not self._may_go(t) or not self.line.post.there():
            return False
        with self._mx:
            seen = e.seen(t)
            fits = [(h, got) for h in self.helpers.values() if (got := h.room(t, seen))]
            if not fits:
                return False
            h, (cores, held_cores, held_gb) = max(fits, key=lambda x: (x[1][0], x[0].free_cores()))
            deps = {d: keys.part(s, d, e.tasks[d].result) for d in s.deps}
            missing = [d for d, r in deps.items() if not self.shared.has(r)]
            for d in missing:
                self.shared.offer(e.tasks[d].result, False)
            if missing or not e.mine(t):
                return False
            if t.state == "done" or e.held(t):  # another engine of this machine had just made it, or somebody stops the run
                return True
            n, ram = os.urandom(8).hex(), s.ram_gb * t.next[1]
            h.tasks[n] = (t, held_cores, held_gb, time.monotonic())
            self._away(t, h.name)
            t.waits = None
        e.started(t, "declared", cores, ram, (held_cores, held_gb))
        e.run.journal.write("send", step=s.name, to=h.name)
        self.line.post.send(to=h.name, do={"n": n, "step": s.name, "key": t.key, "cores": cores, "ram_gb": ram, "deps": {
            d: {"digest": r["digest"], "outputs": r["outputs"]} for d, r in deps.items()}, **({"times": dict(s.times)} if s.shard else {})})
        return True

    # ------------------------------------------------------------ what the helpers say

    def _listen(self):
        told = 0.0
        while not self._over.wait(0.05):
            for m in self.line.news():
                try:
                    if m.get("from"):
                        self._heard(m)
                    elif "stop" in m:
                        self.engine.halt_now("its door said stop")
                    elif "accept" in m:
                        self.engine.run.learn(m["accept"])
                except Exception as e:  # noqa: BLE001 - a bad message must end neither the only listener nor the messages after it
                    self.say(f"a helper's message was not understood: {type(e).__name__}: {e}")
            try:
                self._look()
                if time.monotonic() - told > BEAT_S and self.line.post.there():
                    told = time.monotonic()
                    for name in list(self.helpers):
                        self.line.post.send(to=name, beat=1)
            except Exception as e:  # noqa: BLE001
                self.say(f"the helpers were not looked after: {type(e).__name__}: {e}")

    def _heard(self, m):
        name = m["from"]
        with self._mx:
            h = self.helpers.get(name)
            if "beat" in m:
                about = m["beat"]
                if type(about["cores"]) is not int or type(about["ram_gb"]) not in (int, float):
                    raise PipeError(f"{name} says that it has {about['cores']!r} cores and {about['ram_gb']!r} GB")
                if h and h.id != about["id"]:
                    self._lose(h, "it was started anew")
                    h = None
                if h is None:
                    h = self.helpers[name] = Helper(name, about)
                    self._note(h, "joined", about["class"])
                    self.say(f"{name} helps: {h.cores} cores, {h.ram_gb:g} GB")
                    if "effect" in h.kinds and "pc" in h.offers:
                        for t in self.engine.tasks.values():
                            t.waits = None
                h.heard = time.monotonic()
                h.pressure = bool(about.get("pressure"))
                for n, (t, _, _, since) in list(h.tasks.items()):   # a message may be lost with a connection, on either way
                    if n not in about["has"] and time.monotonic() - since > SILENT_S / 2:
                        del h.tasks[n]
                        t.lost += 1
                        self.say(f"{name} does not have {t.step.name}, or its answer was lost")
                        self.engine.ended.put((t, None))
                return
            if h is None:
                return  # given up long ago
            h.heard = time.monotonic()
            if "bye" in m:
                self._lose(h, m["bye"] or "it left")
                return
            task = h.tasks.pop((m.get("ended") or m.get("refused") or {}).get("n"), None)
            if task is None:
                return
            if "refused" in m:
                task[0].lost = max(LOST.values())
                task[0].note = f". {name} did not take it: {m['refused']['why']}"
                self.say(f"{name} does not take {task[0].step.name}: {m['refused']['why']}")
                self.engine.ended.put((task[0], None))
                h.refused += 1
                if h.refused == 3:
                    self._lose(h, "it refused three steps")
                return
        threading.Thread(target=self._bring, args=(name, task[0], m["ended"]["tried"]), daemon=True, name=f"bring {task[0].step.name}").start()

    def _bring(self, name, t, tried):
        """The outputs of a step that ran elsewhere come here before it counts as ended: its helper may be gone the next moment."""
        try:
            formats.check_tried(tried)
            wrong = unfit(t.step, tried["outputs"]) if tried["verdict"] == "PASS" else ""
            if wrong:
                raise PipeError(f"its answer from {name} is not one of this step: {wrong}")
            here = self.shared.fetch({o["sha256"]: o["size"] for o in tried["outputs"]})
            if tried["log"]:
                self.shared.fetch({tried["log"].removeprefix("sha256:"): None})
        except Exception as e:  # noqa: BLE001
            here = False
            self.say(f"{t.step.name}: {type(e).__name__}: {e}")
        if here:
            self.shared.kept.update(o["sha256"] for o in tried["outputs"])
            self.engine.ended.put((t, tried))
        else:
            t.lost += 1
            self.say(f"what {t.step.name} made on {name} did not get here")
            self.engine.ended.put((t, None))

    def _look(self):
        """Gives up what is silent, and ends everything when the run is cut."""
        with self._mx:
            for h in list(self.helpers.values()):
                quiet = time.monotonic() - h.heard
                # an effect may have happened although nothing is heard: it is not simply started again somewhere
                if quiet > (PC_WAIT_S if any(x[0].step.kind == "effect" for x in h.tasks.values()) else SILENT_S):
                    self._lose(h, f"silent for {quiet:.0f} s")
            if self.engine.cut.is_set():
                self.shared.enough.set()
                for h in self.helpers.values():
                    if h.tasks:
                        self.line.post.send(to=h.name, stop=1)
                    for t, *_ in h.tasks.values():
                        self.engine.ended.put((t, self.engine._no_try(t, "declared", t.step.ram_gb * t.next[1], "stopped", "STOPPED")))
                    h.tasks.clear()

    def _lose(self, h, why):
        self.helpers.pop(h.name, None)
        self._note(h, "gone", why)
        self.say(f"{h.name} no longer helps ({why})" + (f": {', '.join(x[0].step.name for x in h.tasks.values())} not finished there" if h.tasks else ""))
        for t, *_ in h.tasks.values():
            t.lost += 1
            self.engine.ended.put((t, None))
        h.tasks.clear()

    def _note(self, h, state, message):
        self.engine.run.journal.write("helper", name=h.name, state=state, cores=h.cores, ram_gb=h.ram_gb, message=message)

    def close(self, longest_s=900):
        """After the run: the helpers go, and what is still being sent is sent."""
        self._over.set()
        self._asking.shutdown(wait=False, cancel_futures=True)
        for name in self.helpers:
            self.line.post.send(to=name, stop=1)
        if not self.shared.wait(longest_s):
            self.say("not every result got into the shared store: the next run makes those again")
        self.shared.close()
        self.line.close()
