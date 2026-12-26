# SPDX-License-Identifier: MIT
"""Input folders that still grow (--stages DIR): a build beside the engine makes them stage by stage, and lists the files of each stage once
they are finished. A step starts when the stages are listed whose files it reads.

DIR/<stage>.json, written under another name and renamed when its files lie in the input folders under their final names:
{"schema": 1, "stage": "runtime", "commit": "…", "inputs": {"release": [["runtime/x.zip", "644", "<sha256>"], …]}}
A listed file never changes again: one that does, or that a later list names with other content, ends the run (INFRA)."""
import json
import os
import re

import formats
import keys
from formats import PipeError, infra


def reads(step, every):
    """The stages that must be listed before this step can start. every: all there are."""
    if step.stages:
        return step.stages
    if step.problem or sum(len(paths) for _, paths in step.inputs) > step.found:
        return every
    return ()   # nothing of the build, or only the one file that discover found, and that is listed


def startable(steps, stages):
    """Those of these steps (dependencies first) that can start by now, as far as the build beside the engine goes."""
    names, out = set(), []
    for s in steps:
        there = all(p in stages.folders[k].files for k, paths in s.inputs for p in paths)   # not only expected (Made)
        if there and not set(reads(s, stages.names)) & set(stages.open) and set(s.deps) <= names:
            names.add(s.name)
            out.append(s)
    return out


class Stages:
    beside = True   # something else makes the files, and its machine may be busy with that
    planned = None  # the names of all steps, where they must not change any more (Made)

    def __init__(self, folder, names, folders):
        """names: every stage of pipeline/steps.toml; folders: {input: keys.Folder}, which get the files as they are listed."""
        if not os.path.isdir(folder):
            raise PipeError(f"--stages {folder}: no such folder")
        if not names:
            raise PipeError("--stages: pipeline/steps.toml has no [stage.NAME]")
        self.folder, self.names, self.folders = os.path.realpath(folder), tuple(names), folders
        self.open = list(self.names)
        self.listed = {k: {} for k in folders}   # input -> path -> [mode, sha256]
        self.commit = None

    def news(self):
        """Takes the lists that are new. Returns their stages."""
        there = {n.removesuffix(".json") for n in os.listdir(self.folder) if n.endswith(".json")}
        if there - set(self.names):
            raise PipeError(f"{self.folder} lists the stage {min(there - set(self.names))!r}, which pipeline/steps.toml does not have")
        new = [n for n in self.open if n in there]
        for n in new:
            self._take(n)
            self.open.remove(n)
        if new:
            self.unchanged()
        return new

    def _take(self, stage):
        at = f"{self.folder}/{stage}.json"
        with open(at, "rb") as f:
            try:
                d = json.loads(f.read())
            except ValueError as e:
                raise infra(f"{at} is not JSON ({e}): it must be written under another name and renamed") from None
        if not isinstance(d, dict) or d.get("schema") != formats.STAGE_SCHEMA:
            raise PipeError(f"{at}: format {d.get('schema') if isinstance(d, dict) else d!r}, this pipe knows {formats.STAGE_SCHEMA}")
        try:
            rows = [(k, *row) for k, files in d["inputs"].items() for row in files] if set(d) == {"schema", "stage", "commit", "inputs"} else [()]
        except (AttributeError, TypeError):
            rows = [()]
        if d.get("stage") != stage or any(len(r) != 4 or r[0] not in self.folders or not formats.inside(r[1]) or r[2] not in ("644", "755") or
                                          not re.fullmatch("[0-9a-f]{64}", str(r[3])) for r in rows):
            raise PipeError(f"{at} must hold schema, stage ({stage}), commit and inputs: {{NAME: [[path, 644 or 755, sha256], …]}}, NAME one of "
                            f"{', '.join(self.folders)}")
        if self.commit not in (None, d["commit"]):
            raise infra(f"{at} is of the commit {d['commit']}, the stages before it of {self.commit}: let the build make its lists anew")
        self.commit = d["commit"]
        for name, path, mode, sha in rows:
            if self.listed[name].setdefault(path, [mode, sha]) != [mode, sha]:
                raise infra(f"{name}:{path} is another file in the list of {stage} than in an earlier one, and steps may have read it: start again "
                            "when the build is done, without --stages")
            self.folders[name].add(path)
            if self.folders[name].files[path][0] != mode:
                raise infra(f"{name}:{path} has the mode {self.folders[name].files[path][0]}, its list says {mode}")

    def hash(self, steps, threads):
        """Reads the files that these steps name. Each must be what its list says."""
        for name in self.folders:
            paths = sorted({p for s in steps for k, found in s.inputs if k == name for p in found})
            self.folders[name].hash(paths, threads)
            wrong = next((p for p in paths if self.folders[name].sums[p] != self.listed[name][p][1]), None)
            if wrong:
                raise infra(f"{os.path.join(self.folders[name].path, wrong)} is not the file that its stage listed")

    def unchanged(self):
        """Every listed file is as it was; and once all stages are listed, nothing else is in the folders."""
        for name, folder in self.folders.items():
            changed = folder.changed(folder.files)
            if changed:
                raise infra(f"{os.path.join(folder.path, changed[0])} changed after its stage had listed it, and steps may have read it: start again "
                            "when the build is done, without --stages")
            more = [] if self.open else sorted(set(folder.walk()) - set(folder.files))
            if more:
                raise infra(f"{os.path.join(folder.path, more[0])}: no stage listed this file, so no step would look at it")


class Made(Stages):
    """The same when this run's own steps make the folders. [stage.NAME] steps = […] names them: their outputs below an input folder's name
    (release/linux/x.deb) are its files. `files` names those that are known beforehand, so that the steps which discover finds in them are
    in the plan from the start: whoever follows the run holds it against the plan that it began with."""
    beside = False

    def __init__(self, makers, named, inputs):
        """makers: graph.makes(); named(path): `files` with its {…} filled in (graph.named); inputs: the names of the input folders."""
        self.names, self.makers = tuple(makers), makers
        self.open, self.commit, self.folder = list(self.names), None, None
        self.expected = {n: [named(p) for p in m["files"]] for n, m in makers.items()}
        self.inputs = tuple(inputs)
        self.folders = {k: keys.Folder.made(k, [p[len(k) + 1:] for paths in self.expected.values() for p in paths if p.startswith(f"{k}/")]) for k in inputs}
        self.listed = {k: {} for k in inputs}
        self.passed, self.store, self.planned = lambda step: None, None, None

    def at(self, folder, store, passed):
        """Where the folders are to lie. passed(step): the result of a step of this run that has passed, else None."""
        self.folder, self.store, self.passed = folder, store, passed
        for k, f in self.folders.items():
            f.path = os.path.realpath(f"{folder}/{k}")
            os.makedirs(f.path)

    def news(self):
        new = []
        for n in list(self.open):
            results = {x: self.passed(x) for x in self.makers[n]["steps"]}
            if all(results.values()):
                self._lay(n, results)
                self.open.remove(n)
                new.append(n)
        if new:
            self.unchanged()
        return new

    def _lay(self, stage, results):
        rows = [(x, o) for x, r in results.items() for o in r["outputs"] if o["path"].split("/")[0] in self.folders]
        lacks = sorted(set(self.expected[stage]) - {o["path"] for _, o in rows})
        if lacks:
            raise PipeError(f"[stage.{stage}] files names {lacks[0]}, and {' and '.join(results)} did not make it")
        for step, o in rows:
            name, _, path = o["path"].partition("/")
            if path in self.listed[name]:
                raise PipeError(f"{o['path']} is made by {step} and by another step of a stage before it")
            self.listed[name][path] = [o["mode"], o["sha256"]]
        if not self.store.lay_out({"outputs": [o for _, o in rows]}, self.folder):
            raise infra(f"an output of {' or '.join(results)} is gone from the store or damaged: start the same command again and it is made anew")
        for _, o in rows:
            name, _, path = o["path"].partition("/")
            self.folders[name].add(path)
            self.folders[name].sums[path] = o["sha256"]   # the store has just laid it out under this name

    def hash(self, steps, threads):
        """Nothing to do: what is laid out has its hash from the step that made it."""


class Growing:
    """What the engine asks: which steps can start by now."""

    def __init__(self, stages, load, threads, tell):
        """load(): the target's steps with the files that are listed now, dependencies first. tell(steps, new): writes down what is known now."""
        self.stages, self.load, self.threads, self.tell = stages, load, threads, tell

    @property
    def open(self):
        return self.stages.open

    @property
    def beside(self):
        """Is a build at work that the engine cannot see? Then it has to wait for it, and a step may be red because of it."""
        return bool(self.stages.open) and self.stages.beside

    def look(self):
        """(stages listed since the last look, the steps that can start by now), or None if there is nothing new."""
        new = self.stages.news()
        if not new:
            return None
        steps = self.load()
        planned, names = self.stages.planned, {s.name for s in steps}
        if planned and planned != names:
            raise PipeError(f"with the files of {', '.join(new)} there is " + (f"a step {min(names - planned)}, which was not in the plan" if names - planned else
                            f"no step {min(planned - names)} any more, which was in the plan") +
                            " that this run began with: files of [stage.NAME] must name every file that a discover finds")
        can = startable(steps, self.stages)
        self.stages.hash(can, self.threads)
        self.tell(steps, new)
        return new, can

    def later(self, old, new):
        """The first file that a step names now and did not name when it could start; else what else is not the same."""
        was = {(k, p) for k, paths in old.inputs for p in paths}
        more = sorted(f"{k}:{p}" for k, paths in new.inputs for p in paths if (k, p) not in was)
        return more[0] if more else "another command"
