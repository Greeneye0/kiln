# SPDX-License-Identifier: MIT
"""What a person sees: the plan, the state of a run on one screen, a check's PASS/FAIL line, why a step has the key it has."""
import datetime
import json
import re

import formats
import keys
from execute import LEFT_OUT, NO_TEST, RED_BEFORE
from formats import PipeError

WIDTH = 118
SHOWN = 6    # red steps on the screen; the rest is counted


def span(seconds):
    seconds = max(0, round(seconds))
    if seconds < 90:
        return f"{seconds}s"
    m, s = divmod(seconds, 60)
    return f"{m}m{s:02d}s" if m < 90 else f"{m // 60}h{m % 60:02d}m"


def cut(text, width=WIDTH):
    text = " ".join(str(text).splitlines())
    return text if len(text) <= width else text[:width - 1] + "…"


# ---------------------------------------------------------------- pipe plan

def plan(p, machine, tree):
    run = [r for r in p.rows if r.action == "run"]
    lines = [f"{p.target} @{tree.commit[:7]}{' with changes' if tree.dirty else ''}: {len(run)} to run, {len(p.rows) - len(run)} from the store, "
             f"about {span(p.seconds)} on {machine.name} ({machine.cores} cores, {machine.ram_gb:g} GB)"]
    width = min(44, max((len(r.step.name) for r in p.rows), default=0))
    for r in p.rows:
        est = "" if r.action == "take" else span(r.est_s) + ("" if r.measured else "?")
        lines.append(cut(f"  {r.action:<4}  {r.step.name:<{width}}  {est:>6}  {r.because}"))
    if any(not r.measured for r in run):
        lines.append("  ? = never measured, from est_s")
    if p.unnamed_rule == "off":
        lines.append(f"the rule \"every path belongs to a step\" is off ([settings] unnamed_paths): {len(p.unnamed)} paths belong to none")
    lines += [f"MISSING  {text}" for _, text in p.missing]
    return "\n".join(lines)


def checks(p, asked, graph, machine, tree):
    """pipe check --plan: what would run, and every other check there is."""
    all_ = {n: e for n, (_, e) in graph.tables.items() if e["kind"] == "check"}
    rows = {r.step.name: r for r in p.rows if r.step.entry in all_}
    by_entry = {}
    for r in rows.values():
        by_entry.setdefault(r.step.entry, []).append(r)
    total = sum(len(graph.entries.get(n, (n,))) for n in all_)
    lines = [f"{p.target} @{tree.commit[:7]}{' with changes' if tree.dirty else ''}: {len(rows)} of {total} checks, {len(by_entry)} of {len(all_)} entries, "
             f"about {span(p.seconds)} on {machine.name} ({machine.cores} cores, {machine.ram_gb:g} GB)"]
    width = min(30, max((len(n) for n in all_), default=0))

    def line(name, count, est, text):
        return cut(f"  {name:<{width}}  {all_[name].get('tier', '?'):<7}  {count:>4}  {est:>6}  {text}", WIDTH + 20)

    def why(name):
        return re.sub(r"[:,]?\s*\{[^{}]*\}", "", all_[name]["why"])

    if by_entry:
        lines.append("runs")
    for name, found in by_entry.items():
        est = max(r.est_s for r in found)
        said = next((asked.because[r.step.name] for r in found if r.step.name in asked.because), "")
        lines.append(line(name, len(found), span(est) + ("" if all(r.measured for r in found) else "?"), f"because of {said}" if said else why(name)))
    needs = [r for r in p.rows if r.step.name not in rows]
    if needs:
        lines.append(cut("  and what they read: " + ", ".join(f"{r.step.name} ({'stored' if r.action == 'take' else span(r.est_s)})" for r in needs)))
    rest = {}
    for name, e in all_.items():
        if name not in by_entry:
            tier = e.get("tier")
            rest.setdefault("only nightly" if tier == "nightly" else "only when a change touches them, and nightly" if tier == "touched" else "only on a finished release: pipe check --release --input release=DIR" if tier == "release"
                            else "no tier: only by name" if tier is None else "of the full check, not run now", []).append(name)
    for title, names in rest.items():
        lines.append(title)
        lines += [line(n, len(graph.entries[n]) if n in graph.entries else "", "", ("TOUCHED by " + asked.aside[n] + ": " if n in asked.aside else "") + why(n)) for n in names]
    if any(not r.measured for r in rows.values()):
        lines.append("? = never measured, from est_s")
    lines += asked.notes
    lines += [f"MISSING  {text}" for _, text in p.missing]
    return "\n".join(lines)


# ---------------------------------------------------------------- pipe status

def state(run):
    """Everything about a run, as --json gives it."""
    p, events, done = run.plan(), run.events(), run.done()
    alive = done is None and run.alive()
    began = next((i for i in reversed(range(len(events))) if events[i]["ev"] == "begin"), 0)
    steps = {s["step"]: {**s, "state": "waiting"} for s in p["steps"]}
    helpers, differ = {}, []
    for i, e in enumerate(events):
        if e["ev"] == "helper" and i > began:
            helpers[e["name"]] = {k: e[k] for k in ("name", "state", "cores", "ram_gb", "message")}
        if e["ev"] == "cold" and i > began and e["answer"] != "same":
            differ.append({k: e[k] for k in ("step", "answer", "message")})
        s = steps.get(e.get("step"))
        if s is None:
            continue
        if e["ev"] == "take":
            s["from"] = e["from"]   # the run that really made it: its commit, machine and time
        if e["ev"] == "start":
            s.pop("from", None)
            s.update(state="running" if alive and i > began else "waiting", since=e["t"], try_=e["try"], on=None)
        elif e["ev"] == "send":
            s["on"] = e["to"]
        elif e["ev"] == "wait" and alive and i > began:
            s.update(state="waiting", since=e["t"], waits_for=e["for"])
        elif e["ev"] == "again":
            s.update(state="again", verdict=e["verdict"], message=e["message"], again=[*s.get("again", []), e["message"]])
        elif e["ev"] == "end":
            s.update(state="ended", verdict=e["verdict"], wall_s=e["wall_s"], message=e["message"], key=e["key"])
        elif e["ev"] == "skip" and i > began:
            s.update(state="skipped", because=e["because"])
    for name, s in steps.items():
        if s["state"] == "ended" and s["verdict"] != "PASS" and run.accepted(name, s["key"]):
            s["accepted"] = run.accepted(name, s["key"])
        s.pop("try_", None)
        if s["state"] != "waiting":
            s.pop("waits_for", None)
    ended = [s for s in steps.values() if s["state"] == "ended"]
    verdicts = ["PASS" if "accepted" in s else s["verdict"] for s in ended]
    if alive:
        answer = formats.worst(verdicts) if formats.worst(verdicts) != "PASS" else "RUNNING"
    elif done:
        answer = done["verdict"]
        if answer == "UNSURE" and formats.worst(verdicts) == "PASS":
            answer = "ACCEPTED"
    else:
        answer = "DIED"
    first = events[began] if events else {"t": p["began"], "machine": "?"}
    spent = done["wall_s"] if done else (_seconds(formats.now(), first["t"]) if alive else _seconds(events[-1]["t"], first["t"]) if events else 0)
    return {"schema": formats.PLAN_SCHEMA, "run": run.name, "target": p["target"], "only": p["only"], "commit": p["commit"], "tree": p["tree"], "dirty": p["dirty"],
            "version": p.get("version"),
            "machine": first.get("machine", "?"), "answer": answer, "alive": alive, "exit": done["exit"] if done else None, "wall_s": round(spent, 1),
            "forecast_s": p["forecast_s"], "stages": p.get("stages", []), "helpers": list(helpers.values()), "cold": differ, "steps": list(steps.values()),
            **({"same_bytes": True} if p.get("same_bytes") else {})}


def _seconds(a, b):
    return (datetime.datetime.fromisoformat(a) - datetime.datetime.fromisoformat(b)).total_seconds()


def status(run):
    d = state(run)
    steps = d["steps"]
    ended = [s for s in steps if s["state"] == "ended"]
    count = {v: sum(s["verdict"] == v and "accepted" not in s for s in ended) for v in formats.VERDICTS}
    accepted = [s for s in ended if "accepted" in s]
    word = {"PASS": "GREEN", "FAIL": "RED", "RUNNING": "RUNNING", "DIED": "ENDED EARLY"}.get(d["answer"], d["answer"])
    red = [s for s in ended if s["verdict"] != "PASS" and "accepted" not in s]
    red.sort(key=lambda s: formats.WORST_FIRST.index(s["verdict"]))
    open_ = len(steps) - len(ended)
    how = {"GREEN": f"{len(ended)} of {len(steps)}"}.get(word, f"{len(red)} of {len(steps)}" if red else f"{len(ended)} of {len(steps)} ended")
    counts = ", ".join([f"{count['PASS']} passed"] + [f"{n} {w}" for v, w in (("FAIL", "red"), ("UNSURE", "unsure"), ("INFRA", "machine trouble"), ("BROKEN", "broken"))
                                                       for n in [count[v]] if n] + ([f"{len(accepted)} accepted"] if accepted else []) + ([f"{open_} open"] if open_ else []))
    when = f"{span(d['wall_s'])} on {d['machine']}"
    if d["alive"]:
        when += f", about {span(max(0, d['forecast_s'] - d['wall_s']))} left"
    target = d["target"] + (f" (only {', '.join(d['only'][:3])}{' …' if d['only'][3:] else ''})" if d["only"] else "")
    lines = [f"{word}  {how}   {target} @{d['commit'][:7]}{'+' if d['dirty'] else ''}   {when}   ({counts})"]
    if d["answer"] == "DIED":
        lines.append("  the engine ended without an answer: start the same command again, it goes on where it was")
    elif d["answer"] in ("STOPPED", "INFRA") and not d["alive"]:
        lines.append("  the same command again goes on where it was")
    for i, s in enumerate(red[:SHOWN], 1):
        first = _finding(run, s)
        lines.append(cut(f"{i} {s['verdict']}  {s['step']}  {first}"))
        lines.append(f"    {_next(run, s)}")  # never cut: it is there to be copied
    if red[SHOWN:]:
        lines.append(f"  and {len(red) - SHOWN} more: pipe status --json")
    for s in accepted[:3]:
        lines.append(cut(f"accepted  {s['step']}: {s['accepted']['reason']} ({s['accepted']['by']})"))
    running = [s for s in steps if s["state"] == "running"]
    if running:
        lines.append(cut("runs: " + ", ".join(f"{s['step']} {span(_seconds(formats.now(), s['since']))}" + (f" on {s['on']}" if s.get("on") else "") for s in running[:5]) +
                         (f" and {len(running) - 5} more" if running[5:] else "")))
    for s in [s for s in steps if s.get("waits_for") and d["alive"]][:3]:
        lines.append(cut(f"waits for the {s['waits_for']}: {s['step']}, since {span(_seconds(formats.now(), s['since']))}"))
    if d["stages"] and d["alive"]:
        lines.append(cut("the build beside it still makes: " + ", ".join(d["stages"])))
    here = [h["name"] for h in d["helpers"] if h["state"] == "joined"]
    if here and d["alive"]:
        lines.append(cut("helpers: " + ", ".join(here)))
    for c in [c for c in d["cold"] if c["answer"] == "different" or d.get("same_bytes")][:SHOWN]:
        lines.append(cut(f"not {'as' if c['answer'] == 'different' else 'the same bytes as'} in the release: {c['step']}  {c['message']}"))
    others = {a: sum(c["answer"] == a for c in d["cold"]) for a in ("different", "alike", "unknown")}
    if any(others.values()):
        lines.append("against the release: " + ", ".join(f"{n} {a}" for a, n in others.items() if n))
    twice = [s for s in steps if s["state"] == "again"]
    if twice:
        lines.append(cut("no good answer yet, runs once more: " + ", ".join(f"{s['step']} ({s['message']})" for s in twice[:3])))
    before = [s for s in ended if s["verdict"] == "PASS" and s["message"].startswith(RED_BEFORE)]
    if before:
        lines.append(cut(f"green now, but {RED_BEFORE}: " + ", ".join(f"{s['step']} ({s['message'].removeprefix(RED_BEFORE + ': ')})" for s in before[:3]) +
                         (f" and {len(before) - 3} more" if before[3:] else "")))
    empty = [s for s in ended if s["verdict"] == "PASS" and s["message"].startswith(NO_TEST)]
    if empty:
        lines.append(cut(f"{NO_TEST}: " + ", ".join(f"{s['step']} {s['message'].removeprefix(NO_TEST + ' ')}" for s in empty[:3]) +
                         (f" and {len(empty) - 3} more" if empty[3:] else "")))
    checks = [s for s in ended if s.get("from") and s["kind"] == "check"]
    if checks:   # not run again: the same inputs and programs were green before. By the run that each answer comes from
        runs = {}
        for s in checks:
            runs.setdefault((s["from"]["commit"][:7], s["from"]["machine"]), []).append(s["from"]["began"])
        most = sorted(runs.items(), key=lambda x: -len(x[1]))
        lines.append(cut(f"{len(checks)} check{'s' if checks[1:] else ''} not run again, green before: " +
                         "; ".join(f"{len(t)} from {commit} on {machine}, {min(t)}" for (commit, machine), t in most[:3]) +
                         (f" and {len(most) - 3} runs more (pipe status --json)" if most[3:] else "")))
    part = [s for s in ended if s["verdict"] == "PASS" and s["message"].startswith(LEFT_OUT)]
    if part:
        lines.append(cut(f"{len(part)} left something out: " + "; ".join(f"{s['step']} ({s['message'].removeprefix(LEFT_OUT + ': ')})" for s in part[:3]) +
                         (f" and {len(part) - 3} more" if part[3:] else "")))
    second = [s for s in ended if s["verdict"] == "PASS" and s.get("again") and s not in before]
    if second:
        lines.append(cut("needed another try: " + ", ".join(f"{s['step']} ({s['again'][-1]})" for s in second[:3]) +
                         (f" and {len(second) - 3} more" if second[3:] else "")))
    skipped = [s for s in steps if s["state"] == "skipped"]
    if skipped:
        lines.append(cut("not run: " + ", ".join(f"{s['step']} (because of {', '.join(s['because'][:2])})" for s in skipped[:3]) +
                         (f" and {len(skipped) - 3} more" if skipped[3:] else "")))
    waiting = [s for s in steps if s["state"] == "waiting"]
    slow = max(ended, key=lambda s: s["wall_s"], default=None)
    lines.append(cut((f"slowest: {slow['step']} {slow['wall_s']:.1f} s    " if slow else "") +
                     "waits: " + (f"{len(waiting)} steps, next {waiting[0]['step']}" if waiting else "nothing")))
    return "\n".join(lines)


def _finding(run, s):
    r = run.result(s["step"])
    for f in (r or {}).get("findings", []):
        place = f.get("file", "") + (f":{f['line']}" if f.get("line") else "")
        return "  ".join(x for x in (f.get("test", ""), place, f["message"]) if x)
    return s.get("message", "")


def _next(run, s):
    if s["verdict"] == "UNSURE":
        return f"decide: pipe accept {s['step']} --reason \"…\"    log: pipe log {s['step']}"
    r = run.result(s["step"])
    fix = f"fix: pipe fix {s['step']}    " if s.get("fix") else ""
    return f"{fix}log: pipe log {s['step']}    again: {(r or {}).get('again', '')}"


# ---------------------------------------------------------------- after a run

def check_lines(run):
    """PASS  <why> or FAIL  <why>, one line for all checks of the same text, in the order they are declared. A PASS that somebody's
    `pipe accept` made says so."""
    groups = {}
    for s in state(run)["steps"]:
        if s["kind"] in ("check", "lab"):
            groups.setdefault(s["why"], []).append(s)
    out = []
    for why, steps in groups.items():
        bad = [s for s in steps if s["state"] != "ended" or (s["verdict"] != "PASS" and "accepted" not in s)]
        if not bad:
            said = [f"{s['step']}: {s['accepted']['reason']}, {s['accepted']['by']}" for s in steps if "accepted" in s]
            warns = next((s for s in steps if s.get("message") and "accepted" not in s and not s.get("from")), None)  # a check that passed and has a warning
            line = f"PASS  {why}{' (accepted: ' + '; '.join(said) + ')' if said else ''}"
            out.append(" ".join((line + (f" ({cut(warns['message'])}: pipe log {warns['step']})" if warns else "")).splitlines()))
            continue
        worst = formats.worst(s["verdict"] for s in bad if s["state"] == "ended")
        word = worst if worst != "PASS" else "NOT RUN"
        out.append(f"{word:<4}  {why} (see pipe log {bad[0]['step']}" + (f" and {len(bad) - 1} more" if bad[1:] else "") + ")")
    return out


# ---------------------------------------------------------------- pipe why

def why(step, material, store, before=None):
    """before: only results that began before this time count as "the last one"."""
    now = json.loads(material)
    key = keys.key_of(material)
    files = sum(len(v) for v in now["inputs"].values())
    lines = [f"{step.name}: {step.why}", f"key {key}",
             f"  made from {' '.join(now['run'])}, {len(now['src'])} files of the repository" +
             "".join(f", {len(v)} files of {k}" for k, v in now["inputs"].items() if files) +
             "".join(f", output of {d} {h[:12]}" for d, h in now["deps"].items()) + f", image {now['image']}" +
             "".join(f", {k}={v}" for k, v in now["env"].items())]
    results = store.last(step.name, 50)
    same = next((r for r in results if r["key"] == key), None)
    if same:
        lines.append(f"last result for this key: {same['verdict']}, {same['began']} on {same['machine']}, {same['wall_s']:.1f} s")
    else:
        lines.append("no result for this key yet")
    other = next((r for r in results if r["key"] != key and (before is None or r["began"] <= before)), None)
    if other is None:
        return "\n".join(lines + ["no earlier result with other inputs"])
    lines.append(f"against {other['key'][:12]} ({other['verdict']}, {other['began']}, {other['commit'][:7]}{'+' if other['dirty'] else ''}):")
    old = store.read(other["key"])
    if old is None:
        return "\n".join(lines + ["  its inputs are no longer in the store"])
    changed = keys.differences(json.loads(old), now)
    lines += [f"  {c}" for c in changed[:40]]
    if changed[40:]:
        lines.append(f"  and {len(changed) - 40} more")
    return "\n".join(lines)


def log(run, name, store):
    r = run.result(name)
    try:
        with open(f"{run.folder(name)}/log.txt", "rb") as f:
            newest = f.read()
    except FileNotFoundError:
        newest = None
    if r is None or next((s["state"] for s in state(run)["steps"] if s["step"] == name), "ended") != "ended":
        if newest is None:
            raise PipeError(f"{name} printed nothing in run {run.name}, it did not start yet: pipe status shows its steps")
        return newest.decode(errors="replace").rstrip("\n") + "\npipe: it has not ended; this is what it printed so far"
    out = [tries(r, store, newest)]
    out += ["pipe: " + ": ".join(filter(None, (f.get("file"), f["message"]))) for f in r["findings"][:20]]
    return "\n".join(out)


def tries(r, store, newest=None, room=None):
    """What each try of a result printed, the first one first. newest: the last try's, when the store has none of it.
    room: so many bytes for all of them together, the end of each."""
    out, all_ = [], sorted([*r["tries"], r], key=lambda t: t["began"])
    for i, t in enumerate(all_, 1):
        text = store.read(t["log"].removeprefix("sha256:")) if t["log"] else newest if t is all_[-1] else None
        if all_[1:]:
            out.append(f"--- try {i} of {len(all_)}: {t['verdict']}" + (f", {t['message']}" if t.get("message") else ""))
        out.append("(it was never started)" if t["log"] is None and text is None else "(its log is no longer in the store)" if text is None else
                   text[-(room // len(all_)) if room else 0:].decode(errors="replace").rstrip("\n"))
    return "\n".join(out)
