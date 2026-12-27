# SPDX-License-Identifier: MIT
"""The formats every part of the pipeline shares: verdicts, exit codes, a result, the journal. README.md describes them."""
import datetime
import json
import os
import re

STEPS_SCHEMA = 1    # pipeline/steps.toml, pipeline/checks/*.toml
KEY_SCHEMA = 1      # what a key is made from
RESULT_SCHEMA = 1   # rec/<step>/<key>.json
JOURNAL_SCHEMA = 1  # journal.jsonl
STORE_SCHEMA = 1    # the store's folder
PLAN_SCHEMA = 1     # plan.json, accept.jsonl
STAGE_SCHEMA = 1    # the list of a stage of a build beside the engine (stages.py)
POST_SCHEMA = 1     # what an engine, its helpers and the door say to each other (post.py)

EXIT = {"PASS": 0, "FAIL": 1, "UNSURE": 2, "INFRA": 3, "BROKEN": 4, "STOPPED": 5}
VERDICTS = tuple(EXIT)
WORST_FIRST = ("STOPPED", "FAIL", "BROKEN", "INFRA", "UNSURE", "PASS")
KINDS = ("build", "pack", "check", "lab", "effect", "fetch")
REUSED = ("build", "pack", "fetch")  # only these are taken from the store

RESULT_FIELDS = ("schema", "step", "key", "verdict", "exit", "commit", "tree", "dirty", "machine", "class", "image", "seal",
                 "began", "wall_s", "cpu_s", "peak_mb", "outputs", "digest", "tests", "findings", "log", "again",
                 "reused_from", "tries")
LAB_FIELDS = ("facts", "controls", "parts", "health", "evidence")
REPORT_FIELDS = ("verdict", "message", "tests", "findings") + LAB_FIELDS
JOURNAL_EVENTS = {
    "begin": ("run", "target", "commit", "tree", "dirty", "machine", "class", "pid", "cores", "ram_gb"),
    "start": ("step", "key", "try", "cores", "ram_gb", "view", "held"),
    "end": ("step", "key", "verdict", "wall_s", "message"),
    "again": ("step", "verdict", "message"),
    "take": ("step", "key", "from"),
    "skip": ("step", "because"),
    "accept": ("step", "key", "reason", "by"),
    "done": ("verdict", "exit", "wall_s", "message"),
    "stage": ("stage", "files"),   # only with --stages
    # only in a run that was started from another machine, or with --cold
    "helper": ("name", "state", "cores", "ram_gb", "message"),
    "send": ("step", "to"),
    "wait": ("step", "for"),
    "cold": ("step", "answer", "message"),
}

# The home folder inside a sealed step. In two parts: the sources of a release are searched for this path, and this file is one of them.
SEALED_HOME = "/k/" + "home"

STEP_NAME = re.compile(r"[A-Za-z0-9_][A-Za-z0-9_.@+-]*(/[A-Za-z0-9_][A-Za-z0-9_.@+-]*)*")
SHA256 = re.compile(r"[0-9a-f]{64}")
LOG = re.compile(r"sha256:[0-9a-f]{64}")


class PipeError(Exception):
    """Ends the command. The text says what is wrong, where, and what to do next."""
    verdict = "BROKEN"

    def __init__(self, text, verdict=None):
        super().__init__(text)
        if verdict:
            self.verdict = verdict


def infra(text):
    return PipeError(text, "INFRA")


def worst(verdicts):
    found = set(verdicts)
    return next((v for v in WORST_FIRST if v in found), "PASS")


def canonical(value):
    """The one way a JSON value becomes bytes where a hash is made of it."""
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode()


def now(ms=False):
    t = datetime.datetime.now(datetime.timezone.utc)
    return t.isoformat(timespec="milliseconds" if ms else "seconds").replace("+00:00", "Z")


def write_atomic(path, data, mode=0o644):
    """Under a temporary name, synced, renamed: a reader sees the old file or the new one, never half of one."""
    tmp = f"{path}.{os.getpid()}.{os.urandom(4).hex()}.tmp"
    try:
        fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL, mode)
        with os.fdopen(fd, "wb") as f:
            f.write(data)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, path)
    except BaseException:
        try:
            os.unlink(tmp)
        except FileNotFoundError:
            pass
        raise


# ---------------------------------------------------------------- a result

def new_result(*, step, key, verdict, **fields):
    """A complete result record. Everything not given gets its empty value; an unknown field is an error."""
    r = {"schema": RESULT_SCHEMA, "step": step, "key": key, "verdict": verdict, "exit": None, "commit": "", "tree": "",
         "dirty": False, "machine": "", "class": "", "image": "unsealed", "seal": "none", "began": now(), "wall_s": 0.0,
         "cpu_s": 0.0, "peak_mb": 0, "outputs": [], "digest": outputs_digest([]), "tests": None, "findings": [], "log": None,
         "again": f"pipe run {step}", "reused_from": None, "tries": []}
    r.update(fields)
    if "outputs" in fields and "digest" not in fields:
        r["digest"] = outputs_digest(r["outputs"])
    return check_result(r)


def outputs_digest(outputs):
    import hashlib
    return hashlib.sha256(canonical(sorted([o["path"], o["mode"], o["sha256"]] for o in outputs))).hexdigest()


def inside(path):
    """Is this the plain relative path of something in a folder?"""
    return isinstance(path, str) and bool(path) and not path.startswith("/") and not {"", ".", ".."} & set(path.split("/"))


def link_leaves(path, target):
    """Does a link at this path, with this target, point out of the folder that the path is relative to?"""
    return target.startswith("/") or os.path.normpath(os.path.join(os.path.dirname(path), target)).split("/")[0] == ".."


def bad_outputs(outputs):
    """What is wrong with a list of outputs, or "". Another machine may have written it, and it is laid out in folders: no path may lead out
    of them, and none may go through another output, which could be a link."""
    if not isinstance(outputs, list):
        return "outputs is not a list"
    paths = set()
    for o in outputs:
        if not isinstance(o, dict) or set(o) != {"path", "mode", "sha256", "size"} or not SHA256.fullmatch(str(o["sha256"])) or not inside(o["path"]) or \
                "\0" in o["path"] or o["mode"] not in ("644", "755", "link") or type(o["size"]) is not int or o["size"] < 0:
            return f"output {o!r}"
        if o["path"] in paths:
            return f"output {o['path']!r} twice"
        paths.add(o["path"])
    for p in paths:
        while p := p.rpartition("/")[0]:
            if p in paths:
                return f"output {p!r} is a file and a folder"
    return ""


def bad_tests(tests):
    """What is wrong with a count of tests, or "". None is no count."""
    if tests is None:
        return ""
    if not isinstance(tests, dict) or any(type(tests.get(k, 0)) is not int or tests.get(k, 0) < 0 for k in ("run", "skipped")) or "run" not in tests:
        return f"tests must be {{\"run\": N, \"skipped\": N, …}}, is {tests!r}"
    count, second = lambda x: type(x) is int and x >= 0, lambda x: type(x) in (int, float) and 0 <= x < 1e9
    units, whole = tests.get("units", {}), tests.get("whole", {})   # of a shard (shards.py)
    if not isinstance(units, dict) or not all(isinstance(u, list) and len(u) == 2 and count(u[0]) and second(u[1]) for u in units.values()):
        return "tests.units must be {unit: [cases, seconds]}"
    if not isinstance(whole, dict) or not all(map(count, whole.values())):
        return "tests.whole must be {unit: cases}"
    return ""


def check_result(r, where="result"):
    """Returns r, or raises PipeError with every fault in it."""
    if not isinstance(r, dict):
        raise PipeError(f"{where}: not a JSON object")
    if r.get("schema") != RESULT_SCHEMA:
        raise PipeError(f"{where}: format {r.get('schema')!r}, this pipe knows {RESULT_SCHEMA}")
    bad = [f"unknown field {k}" for k in r if k not in RESULT_FIELDS + LAB_FIELDS]
    bad += [f"no {k}" for k in RESULT_FIELDS if k not in r]
    if not bad:
        if r["verdict"] not in EXIT:
            bad.append(f"verdict {r['verdict']!r}")
        if not STEP_NAME.fullmatch(str(r["step"])):
            bad.append(f"step {r['step']!r}")
        if not SHA256.fullmatch(str(r["key"])):
            bad.append(f"key {r['key']!r}")
        if r["exit"] is not None and type(r["exit"]) is not int:
            bad.append(f"exit {r['exit']!r}")
        if r["verdict"] == "PASS" and r["exit"] not in (0, None):
            bad.append(f"PASS with exit {r['exit']}")
        for k in ("outputs", "findings", "tries"):
            if not isinstance(r[k], list):
                raise PipeError(f"{where}: {k} is not a list")
        if bad_outputs(r["outputs"]):
            bad.append(bad_outputs(r["outputs"]))
        elif r["digest"] != outputs_digest(r["outputs"]):
            bad.append("digest is not the outputs' digest")
        if r["log"] is not None and not LOG.fullmatch(str(r["log"])):
            bad.append(f"log {r['log']!r}")
        bad += [f"finding without a message: {f!r}" for f in r["findings"] if not (isinstance(f, dict) and f.get("message"))]
        bad += [bad_tests(r["tests"])] if bad_tests(r["tests"]) else []
    if bad:
        raise PipeError(f"{where}: " + "; ".join(bad))
    return r


def read_report(path):
    """What a step wrote into $PIPE_REPORT, or {} if it wrote nothing. A bad report raises PipeError (the step is BROKEN)."""
    try:
        with open(path, "rb") as f:
            data = f.read()
    except FileNotFoundError:
        return {}
    if not data.strip():
        return {}
    try:
        r = json.loads(data)
    except ValueError as e:
        raise PipeError(f"the step's report ($PIPE_REPORT) is not JSON: {e}") from None
    return check_report(r)


def check_report(r):
    if not isinstance(r, dict):
        raise PipeError("the step's report ($PIPE_REPORT) is not a JSON object")
    unknown = [k for k in r if k not in REPORT_FIELDS]
    if unknown:
        raise PipeError(f"the step's report ($PIPE_REPORT) has unknown fields: {', '.join(unknown)}; known: {', '.join(REPORT_FIELDS)}")
    if "verdict" in r and r["verdict"] not in ("PASS", "FAIL", "UNSURE", "INFRA", "BROKEN"):
        raise PipeError(f"the step's report ($PIPE_REPORT) has the verdict {r['verdict']!r}")
    if not isinstance(r.get("message", ""), str):
        raise PipeError(f"the step's report ($PIPE_REPORT) has a message that is no text: {r['message']!r}")
    if not isinstance(r.get("findings", []), list):
        raise PipeError("the step's report ($PIPE_REPORT) has findings that are no list")
    for f in r.get("findings", []):
        if not (isinstance(f, dict) and f.get("message") and isinstance(f["message"], str)):
            raise PipeError(f"the step's report ($PIPE_REPORT) has a finding without a message: {f!r}")
    if bad_tests(r.get("tests")):
        raise PipeError(f"the step's report ($PIPE_REPORT): {bad_tests(r['tests'])}")
    return r


def check_tried(t):
    """Returns one try as execute.Engine._try gives it, or raises PipeError: it came from another machine."""
    number = lambda x: type(x) in (int, float) and 0 <= x < 1e12
    if not isinstance(t, dict):
        raise PipeError("a try that is not a JSON object")
    bad = [k for k, good in {
        "verdict": lambda x: x in VERDICTS, "exit": lambda x: x is None or type(x) is int, "began": lambda x: isinstance(x, str), "wall_s": number,
        "cpu_s": number, "peak_mb": number, "ram_gb": number, "view": lambda x: x in ("declared", "whole"), "message": lambda x: isinstance(x, str),
        "log": lambda x: x is None or bool(LOG.fullmatch(str(x))), "outputs": lambda x: not bad_outputs(x), "why": lambda x: isinstance(x, str),
        "machine": lambda x: isinstance(x, str), "class": lambda x: isinstance(x, str)}.items() if k not in t or not good(t[k])]
    if bad:
        raise PipeError(f"a try whose {', '.join(bad)} cannot be right" + (f": {bad_outputs(t['outputs'])}" if "outputs" in bad and "outputs" in t else ""))
    if t["verdict"] == "PASS" and t["exit"] not in (0, None):
        raise PipeError(f"a try that is PASS with exit {t['exit']}")
    check_report(t.get("report"))
    return t


# ---------------------------------------------------------------- the journal

class Journal:
    """Appends whole lines to journal.jsonl. A line torn by a killed engine is closed off and skipped by read()."""

    def __init__(self, path, events=None):
        self.path = path
        self.known = events or JOURNAL_EVENTS
        self.fd = os.open(path, os.O_RDWR | os.O_CREAT | os.O_APPEND, 0o644)
        size = os.fstat(self.fd).st_size
        self.torn = bool(size) and os.pread(self.fd, 1, size - 1) != b"\n"

    def write(self, ev, **fields):
        known = self.known.get(ev)
        if known is None or set(fields) != set(known):
            raise ValueError(f"journal line {ev!r}: fields {sorted(fields)}, expected {known}")
        line = json.dumps({"schema": JOURNAL_SCHEMA, "t": now(ms=True), "ev": ev, **fields}, ensure_ascii=False) + "\n"
        data = (b"\n" if self.torn else b"") + line.encode(errors="backslashreplace")
        self.torn = True  # until all of it is written: a full disk may take only the first part
        while data:
            data = data[os.write(self.fd, data):]
        self.torn = False
        if ev in ("end", "accept", "done") or self.known is not JOURNAL_EVENTS:
            os.fsync(self.fd)

    def close(self):
        os.close(self.fd)

    @staticmethod
    def read(path):
        out = []
        try:
            with open(path, "rb") as f:
                data = f.read()
        except FileNotFoundError:
            return out
        for line in data.split(b"\n"):
            try:
                e = json.loads(line)
            except ValueError:
                continue  # empty, or torn by a killed engine
            if not isinstance(e, dict):
                continue
            if e.get("schema") != JOURNAL_SCHEMA:
                raise PipeError(f"{path}: journal format {e.get('schema')!r}, this pipe knows {JOURNAL_SCHEMA}; use the pipe that wrote it")
            out.append(e)
        return out
