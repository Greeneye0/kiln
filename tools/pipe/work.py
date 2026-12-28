# SPDX-License-Identifier: MIT
"""`pipe work`: this machine takes steps of a run whose engine is somewhere else, and may vanish at any time (far.py)."""
import dataclasses
import os
import threading
import time

import formats
import keys
import release
import shards
from execute import Task, unfit
from post import Away

HOME_SILENT_S = float(os.environ.get("PIPE_HOME_SILENT_S", 300))   # without a word from the run for so long, it ends itself
BEAT_S = 2.0


class Worker:
    def __init__(self, engine, line, shared, steps, kinds, say=print, timing=True):
        """engine: an execute.Engine of its own folder that runs single tries and never its loop. timing: may this machine measure time?"""
        self.engine, self.line, self.shared, self.say = engine, line, shared, say
        self.steps, self.kinds = {s.name: s for s in steps}, kinds
        self.running = {}        # number -> step name
        self.once = {s.name: threading.Lock() for s in steps}   # a run that was moved asks for a step again that is still at work here
        self.happened = {}       # (step, key) -> the green try of an effect: it is not done a second time, whoever asks
        self.over = threading.Event()
        needs = {n for s in steps for n in s.needs}
        m = engine.machine
        self.about = {"id": os.urandom(8).hex(), "class": m.cls, "cores": engine.cores, "ram_gb": engine.ram_gb, "kinds": sorted(kinds),
                      "offers": sorted(n for n in needs if m.offers(n))}
        if not timing:
            self.about["timing"] = False

    def go(self):
        """Until the run says stop, or nothing is heard of it any more. Returns why it ended."""
        e = self.engine
        e.lay_sources([s for s in self.steps.values() if s.kind in self.kinds])
        heard, told, why = time.monotonic(), 0.0, ""
        while not why:
            if time.monotonic() - told > BEAT_S:
                told = time.monotonic()
                if self.line.post.there() or not self.line.post.waiting():
                    self.line.post.send(beat={**self.about, "has": list(self.running), "pressure": e.machine.memory()[1]})
            for m in self.line.news():
                heard = time.monotonic()
                if "do" in m:
                    if not (isinstance(m["do"], dict) and isinstance(m["do"].get("n"), str) and isinstance(m["do"].get("step"), str)):
                        continue   # nobody to answer to
                    self.running[m["do"]["n"]] = m["do"]["step"]
                    threading.Thread(target=self._one, args=(m["do"],), daemon=True, name=m["do"]["step"]).start()
                elif "stop" in m:
                    why = "the run has ended"
            if e.stop.is_set():
                why = "stopped"
            elif e.halt and not self.running:
                why = e.halt[1]
            elif time.monotonic() - heard > HOME_SILENT_S:
                why = f"nothing was heard of the run for {HOME_SILENT_S:g} s"
            time.sleep(0.05)
        self.over.set()
        e.halt_now()
        while self.running:   # what they started is ended before this process ends
            time.sleep(0.05)
        self.line.post.send(bye=why)
        return why

    def _one(self, do):
        n, name = do["n"], do["step"]
        try:
            step = self.steps.get(name)
            if step and step.shard:   # split by the seconds that the run knows, not by those of this machine
                step = dataclasses.replace(step, times=shards.known_times(do["times"]))
            t = Task(step) if step else None
            why = self._refuse(t, do) if step else f"no step {name} here"
            if why:
                self.line.post.send(refused={"n": n, "why": release.hide(why)})
                return
            e = self.engine
            t.key = do["key"]
            with self.once[name]:
                # The last heartbeat may predate a spike. Keep answering the door while this step waits its turn.
                while e.machine.memory()[1]:
                    if e.stop.wait(0.5):
                        return
                self.say(f"runs    {name}  ({do['cores']} cores)")
                held = e.asks(step)   # `pipe hold` is written where the private file is, and that may be here alone
                tried = self.happened.get((name, t.key)) or (e._no_try(t, "declared", do["ram_gb"], held, "STOPPED") if held else
                                                             e.tried(t, "declared", do["cores"], do["ram_gb"]))
                if step.kind == "effect" and tried["verdict"] == "PASS":
                    self.happened[name, t.key] = tried
            self.say(f"{tried['verdict']:<7} {name}  {tried['wall_s']:.1f} s" + (f"  {tried['message']}" if tried["message"] and tried["verdict"] != "PASS" else ""))
            tried = self._told({**tried, "machine": e.machine.name, "class": e.machine.cls})
            if not e.stop.is_set() and self._sent(tried):
                self.line.post.send(ended={"n": n, "tried": tried})
        except Exception as x:  # noqa: BLE001 - the step runs at home then
            self.line.post.send(refused={"n": n, "why": release.hide(f"{type(x).__name__}: {x}")})
        finally:
            self.running.pop(n, None)

    def _refuse(self, t, do):
        """Everything the step needs comes here. Returns why it cannot run here, or "". What is asked for comes from another machine, and
        this one may be the one that signs: it is held against this machine's own files before any of it is written."""
        e, step = self.engine, t.step
        if step.kind not in self.kinds or step.problem or step.inputs:
            return step.problem or "not a step for this machine"
        if type(do["cores"]) is not int or not 0 < do["cores"] <= e.cores or not 0 < do["ram_gb"] <= e.ram_gb:
            return f"it was offered {e.cores} cores and {e.ram_gb:g} GB, and is asked for {do['cores']} and {do['ram_gb']}"
        if set(do["deps"]) != set(step.deps):
            return f"it needs {', '.join(step.deps) or 'nothing'} here, and gets {', '.join(sorted(do['deps'])) or 'nothing'}"
        t.given = {}
        for d, r in do["deps"].items():
            wrong = formats.bad_outputs(r["outputs"])
            if wrong or r["digest"] != formats.outputs_digest(r["outputs"]):
                return f"the outputs of {d} cannot be right: {wrong or 'their digest is another one'}"
            # a download is held by the SHA-256 in this machine's own steps.toml, not by the other's word; what the step names must be there (keys.taken)
            wrong = unfit(self.steps[d], r["outputs"], d in dict(step.takes))
            if wrong:
                return f"the outputs of {d} cannot be right: {wrong}"
            if not self.shared.fetch({o["sha256"]: o["size"] for o in keys.taken(step, d, r)}):
                return f"the outputs of {d} did not get here"
            t.given[d] = {"digest": r["digest"], "outputs": r["outputs"]}
        material = keys.material(step, e.tree, e.folders, keys.digests_for(step, do["deps"]), image=e.image(step))
        if keys.key_of(material) != do["key"]:
            return f"its key is {keys.key_of(material)[:12]} here and {do['key'][:12]} there: other files, another image ({e.image(step)}), or other values of " \
                   f"{', '.join(step.env) or 'the commit'}"
        e.store.put_bytes(material)
        return ""

    def _told(self, tried):
        """The answer as another machine may have it: what this machine's private file says (release.places) is in no log and no message. The log as
        it was written stays here, and the journal of this machine names it."""
        tried = {**tried, "message": release.hide(tried["message"]), "report": release.hide(tried.get("report", {}))}
        if tried["log"]:
            sha = tried["log"].removeprefix("sha256:")
            with open(self.engine.store.get(sha), "rb") as f:
                told = release.hide(whole := f.read())
            if told != whole:
                tried["log"] = f"sha256:{self.engine.store.put_bytes(told)}"
                self.say(f"the log of this try, as it was written: {self.engine.store.get(sha)}")
        return tried

    def _sent(self, tried):
        """The outputs and the log are in the shared store. Tries as long as the run may still want them."""
        blobs = {o["sha256"]: o["size"] for o in tried["outputs"]}
        if tried["log"]:
            sha = tried["log"].removeprefix("sha256:")
            blobs[sha] = os.path.getsize(self.engine.store.get(sha))
        until = time.monotonic() + HOME_SILENT_S
        while time.monotonic() < until and not self.over.is_set():
            try:
                if not self.shared.give(blobs):
                    return True
            except Away:
                pass
            time.sleep(1)
        return False
