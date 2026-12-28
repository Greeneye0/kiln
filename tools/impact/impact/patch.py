# SPDX-License-Identifier: MIT
"""Clone a program under a new GUID and edit it. The edits work on instructions with symbolic branch targets, so
inserting or removing code relocates every jump.

Edits (a JSON list; the same in cook.json `clone` steps and `impact.py clone --edits`):
    {"set": "$NoiseRange::value", "value": "40.0"}          initial value (any .kimp value text)
    {"config": "$NoiseRange::value", "id": "0x..|Alias|\\"text\\"|0"}   rebind (0 = unbind)
    {"var": "var $tag uint32 = 7"}                           add a variable (a .kimp var line)
    {"swap": "triggerNoise", "with": "impactsample.Chain", "nth": 0|"all"}  same-argc native swap
    {"label": "after_hit", "at": {"pc": 221}}                named label at a base pc (or anchor) for snippets to branch to
    {"insert": "<code lines>" | {"file": "x.kpatch"}, "before"|"after": <anchor>}
    {"replace": <anchor>, "code": "<code lines>" | {"file": ...}}           a call statement or base pc range
    {"remove": <anchor>}                                     a call statement or base pc range
    {"streams": "OnCollision, OnHit"} / {"stack": 256}
Anchors: {"native": "getSelf", "nth": 0, "section": "code"} (a call statement: its argument pushes, the ECALL and a
following POP), {"pc": 13, "section": "code"} (an instruction of the base program), {"pc": 120, "to": 125} (or
{"from": 120, "to": 125}, an inclusive range of base instructions), or {"label": "start"|"end"|"<name>", "section": "code"}.
Snippets can branch to local labels (including a trailing label for the code after the insert), to base pcs as `@<pc>`
(e.g. `br @221`, `brt @103`), or to named labels placed by a `label` edit.
Site ids: a clone gets fresh ones, FNV-1a(new GUID ‖ old site as 4 LE bytes), so apply/revert pairs stay paired and
vanilla per-node state cannot collide; queryCallIds follow. keep_sites=True keeps them.
"""
import collections
import json
import re
import struct
from pathlib import Path

from . import asm, disasm, lint as L, ops
from .program import fnv1a32, guid_bytes, guid_text, program_id, STREAMS

_LABEL_NAME_RX = re.compile(r"^[A-Za-z_][A-Za-z0-9_.]*$")


class PatchError(Exception):
    pass


class Node:
    __slots__ = ("code", "args", "target", "base_pc", "origin", "explicit_ref")

    def __init__(self, code, args, base_pc=None, origin=None):
        self.code, self.args, self.target, self.base_pc = code, list(args), None, base_pc
        self.origin = origin or (f"base pc {base_pc}" if base_pc is not None else "patch")
        self.explicit_ref = None


class _PendingLabel:
    __slots__ = ("name", "section", "origin")

    def __init__(self, name, section, origin):
        self.name, self.section, self.origin = name, section, origin


END = Node(0, (), origin="END")  # a snippet label after its last instruction: "the code that follows the insert"


def _nodes(words, base=True, ext_targets=None, origin=None):
    insns = ops.decode(words)
    by_pc = {}
    nodes = []
    ext_nodes = []
    for i in insns:
        n = Node(i.code, i.args, i.pc if base else None,
                 origin=(f"base pc {i.pc}" if base else (origin or "patch")))
        by_pc[i.pc] = n
        nodes.append(n)
    for i, n in zip(insns, nodes):
        if n.code in ops.BRANCHES or n.code == 18:
            if ext_targets and i.pc in ext_targets:
                kind, val, ln = ext_targets[i.pc]
                ext_nodes.append((n, kind, val, ln))
                continue
            t = by_pc.get(n.args[0])
            if t is None and not base and n.args[0] == len(words):
                t = END
            if t is None:
                raise PatchError(f"branch to {n.args[0]} is not an instruction start")
            n.target = t
    return (nodes, ext_nodes) if ext_targets is not None else nodes


def _link_end(new, follower):
    for n in new:
        if n.target is END:
            if follower is None:
                raise PatchError("a label at the end of the inserted code, but nothing follows it")
            n.target = follower


def _words(nodes):
    pc = 0
    at = {}
    for n in nodes:
        at[id(n)] = pc
        pc += 1 + len(n.args)
    out = []
    for n in nodes:
        a = list(n.args)
        if n.target is not None:
            if id(n.target) not in at:
                raise PatchError(f"branch at {n.origin} targets removed code ({n.target.origin})")
            a[0] = at[id(n.target)]
        out.append(n.code)
        out.extend(a)
    return out


def _range_text(old):
    pcs = [n.base_pc for n in old if n.base_pc is not None]
    if not pcs:
        return "edited range"
    return f"range {pcs[0]}..{pcs[-1]}" if len(pcs) > 1 else f"range {pcs[0]}"


def _fmt_pc(pc, node_by_pc):
    n = node_by_pc.get(pc)
    if n is None:
        return str(pc)
    if n.base_pc is not None and n.base_pc != pc:
        return f"{pc}(base {n.base_pc})"
    if n.base_pc is None:
        return f"{pc}({n.origin})"
    return str(pc)


def _fmt_path(edges, end_pc, node_by_pc):
    if not edges:
        return f"0 -> {_fmt_pc(end_pc, node_by_pc)}" if end_pc != 0 else "0"
    # Share prefixes while checking the program. Only materialize a path for a diagnostic.
    path = []
    while edges:
        edges, edge = edges
        path.append(edge)
    parts = []
    cur = 0
    for frm, kind, to in reversed(path):
        if not parts:
            parts.append(_fmt_pc(0, node_by_pc) if frm == 0 else f"{_fmt_pc(0, node_by_pc)}..{_fmt_pc(frm, node_by_pc)}")
        elif frm != cur:
            parts[-1] += f"..{_fmt_pc(frm, node_by_pc)}"
        parts.append(f"-[{kind}]-> {_fmt_pc(to, node_by_pc)}")
        cur = to
    if end_pc != cur:
        parts[-1] += f"..{_fmt_pc(end_pc, node_by_pc)}"
    return " ".join(parts)


class Editor:
    def __init__(self, prog, cat, new_guid=None, keep_sites=False, base_dir=None):
        self.cat = cat
        self.p = prog.copy()
        self.base_dir = Path(base_dir) if base_dir else None
        self.base_len = {"code": len(self.p.code), "shutdown": len(self.p.shutdown)}
        self.base_insns = {"code": ops.decode(self.p.code), "shutdown": ops.decode(self.p.shutdown)}
        self.base_starts = {sec: {i.pc for i in insns} for sec, insns in self.base_insns.items()}
        self.sec = {"code": _nodes(self.p.code), "shutdown": _nodes(self.p.shutdown)}
        self.removed = {"code": {}, "shutdown": {}}          # base_pc -> (lo, hi, "removed"|"replaced")
        self.replaced_entry = {"code": {}, "shutdown": {}}   # base_pc -> first Node of replacement
        self.labels = {"code": {}, "shutdown": {}}           # name -> Node
        self.removed_labels = {"code": {}, "shutdown": {}}   # name -> reason string
        self.syms = {s: i for i, s in enumerate(disasm.symbols(self.p))}
        self.vs = asm.VarState(self.p.data)
        self.vs.cursor = len(self.p.data)
        self.patches = 0
        self.findings = []
        if new_guid:
            self.p.guid = guid_text(guid_bytes(new_guid))
            self.p.id = program_id(self.p.guid)
            if not keep_sites:
                gb = guid_bytes(self.p.guid)
                remap = lambda s: fnv1a32(gb + struct.pack("<I", s))
                for nodes in self.sec.values():
                    for n in nodes:
                        if n.code == ops.ECALL:
                            n.args[0] = remap(n.args[0])
                self.p.query_ids = [remap(q) for q in self.p.query_ids]

    # ---- helpers
    def _section(self, name):
        if name not in self.sec:
            raise PatchError(f"unknown section {name!r} (expected 'code' or 'shutdown')")
        return name

    def _check_base_pc(self, section, pc):
        if not isinstance(pc, int) or isinstance(pc, bool):
            raise PatchError(f"base pc must be an integer, got {pc!r}")
        n = self.base_len[section]
        if pc < 0 or pc >= n:
            raise PatchError(f"base pc {pc} is out of range for {section} (0..{n - 1})")
        if pc not in self.base_starts[section]:
            for i in self.base_insns[section]:
                if i.pc < pc < i.pc + i.size:
                    raise PatchError(
                        f"base pc {pc} is in the middle of {i.op.name} at base pc {i.pc} "
                        f"(words {i.pc}..{i.pc + i.size - 1})")
            raise PatchError(f"base pc {pc} is not an instruction start in {section}")

    def _find_base_node(self, section, pc, allow_replaced_entry=False):
        self._check_base_pc(section, pc)
        nodes = self.sec[section]
        for k, x in enumerate(nodes):
            if x.base_pc == pc:
                return k, x
        if allow_replaced_entry and pc in self.replaced_entry[section]:
            target = self.replaced_entry[section][pc]
            for k, x in enumerate(nodes):
                if x is target:
                    return k, x
        if pc in self.replaced_entry[section]:
            raise PatchError(f"base pc {pc} was replaced by an earlier edit")
        if pc in self.removed[section]:
            lo, hi, kind = self.removed[section][pc]
            rng = f"{lo}..{hi}" if lo != hi else f"{lo}"
            raise PatchError(f"base pc {pc} is inside {kind} range {rng}")
        raise PatchError(f"base pc {pc}: no instruction of the base program at that pc")

    def _var(self, tok):
        t = tok[1:] if tok.startswith("$") else tok
        if t in self.syms:
            return self.syms[t]
        for i, v in enumerate(self.p.variables):
            if v.dbg == t:
                return i
        raise PatchError(f"no variable {tok}")

    def _calls(self, section, native):
        n = self.cat.native(native)
        if n is None:
            raise PatchError(f"unknown native {native!r}")
        nodes = self.sec[section]
        return n, [k for k, x in enumerate(nodes) if x.code == ops.ECALL and x.args[1] == n.hash]

    def _statement(self, anchor):
        """(section, first index, last index inclusive) of the anchored call statement / instruction / range."""
        if not isinstance(anchor, dict):
            raise PatchError(f"bad anchor {anchor!r}")
        section = self._section(anchor.get("section", "code"))
        nodes = self.sec[section]
        if "native" in anchor:
            if "to" in anchor:
                raise PatchError("anchor: 'to' is only valid with 'pc' or 'from'")
            n, ks = self._calls(section, anchor["native"])
            nth = anchor.get("nth", 0)
            if not ks or nth >= len(ks):
                raise PatchError(f"{anchor['native']}: call #{nth} not found in {section} ({len(ks)} calls)")
            k = ks[nth]
            first = k
            for _ in range(n.argc):
                if first - 1 >= 0 and nodes[first - 1].code in (11, 12, 13):
                    first -= 1
                else:
                    break
            last = k
            if k + 1 < len(nodes) and nodes[k + 1].code == 27:
                last = k + 1
            return section, first, last
        if "pc" in anchor or "from" in anchor:
            if "pc" in anchor and "from" in anchor:
                raise PatchError("anchor: specify 'pc' or 'from', not both")
            start_pc = anchor["pc"] if "pc" in anchor else anchor["from"]
            if "to" in anchor:
                end_pc = anchor["to"]
                self._check_base_pc(section, start_pc)
                self._check_base_pc(section, end_pc)
                if end_pc < start_pc:
                    raise PatchError(f"range {start_pc}..{end_pc}: end pc {end_pc} is before start pc {start_pc}")
                first, _ = self._find_base_node(section, start_pc)
                last, _ = self._find_base_node(section, end_pc)
                if first > last:
                    raise PatchError(f"range {start_pc}..{end_pc}: start is after end")
                return section, first, last
            k, _ = self._find_base_node(section, start_pc)
            return section, k, k
        if "label" in anchor:
            name = anchor["label"]
            if name == "start":
                return section, 0, -1
            if name == "end":
                # before the trailing halt
                k = len(nodes) - 1
                return section, k, k - 1
            if name in self.removed_labels[section]:
                raise PatchError(f"label {name!r}: {self.removed_labels[section][name]}")
            if name in self.labels[section]:
                target = self.labels[section][name]
                for k, x in enumerate(nodes):
                    if x is target:
                        return section, k, k
                raise PatchError(f"label {name!r} targets removed code")
            raise PatchError(f"unknown label {name!r} in {section}")
        raise PatchError(f"bad anchor {anchor!r}")

    def _snippet(self, code, section):
        if isinstance(code, dict) and "file" in code:
            f = Path(code["file"])
            if self.base_dir and not f.is_absolute():
                f = self.base_dir / f
            code = f.read_text()
        self.patches += 1
        origin = f"patch #{self.patches}"
        ext = {}
        words = asm.assemble_snippet(code, self.syms, self.p, self.cat, f"patch{self.patches}:{section}",
                                     src=origin, ext_targets=ext)
        new, ext_nodes = _nodes(words, base=False, ext_targets=ext, origin=origin)
        local = None
        for node, kind, val, _ln in ext_nodes:
            if kind == "pc":
                # 33.41 interpreted @pc within the snippet, including its trailing label.
                # A valid base pc always wins, even if a previous edit removed its instruction.
                if val not in self.base_starts[section]:
                    if local is None:
                        local = {i.pc: n for i, n in zip(ops.decode(words), new)}
                        local[len(words)] = END
                    if val in local:
                        node.target = local[val]
                        self.findings.append(L.Finding("warning", "W_LOCAL_PC",
                            f"{origin}: @{val} is not a {section} base instruction. Using the 33.41 snippet target. "
                            "Use a local label to keep that target across game updates.", section))
                        continue
                _, target = self._find_base_node(section, val, allow_replaced_entry=True)
                node.target = target
                node.explicit_ref = ("pc", val)
            else:
                if val in self.removed_labels[section]:
                    raise PatchError(f"branch to label {val!r}: {self.removed_labels[section][val]}")
                if val in self.labels[section]:
                    node.target = self.labels[section][val]
                else:
                    node.target = _PendingLabel(val, section, node.origin)
                node.explicit_ref = ("label", val)
        return new

    def _retarget_node(self, section, old_node, new_node):
        """Retarget branches, labels and replaced-entry pointers from `old_node` to `new_node`."""
        for n in self.sec[section]:
            if n.target is old_node:
                n.target = new_node
        for name, target in list(self.labels[section].items()):
            if target is old_node:
                self.labels[section][name] = new_node
        for bpc, target in list(self.replaced_entry[section].items()):
            if target is old_node:
                self.replaced_entry[section][bpc] = new_node

    # ---- edits
    def apply(self, e):
        if "set" in e:
            i = self._var(e["set"])
            asm.set_initial(self.p, i, str(e["value"]), self.vs, self.cat)
            self.vs.written.clear()
        elif "config" in e:
            i = self._var(e["config"])
            tok = str(e.get("id", "0"))
            self.p.variables[i].config = 0 if tok in ("0", "none") else self.cat.config_id(tok)
        elif "var" in e:
            line = e["var"].strip()
            if not line.startswith("var "):
                line = "var " + line
            asm.declare_var(line, None, self.syms, self.p, self.vs, self.cat, "edit")
        elif "swap" in e:
            section = self._section(e.get("section", "code"))
            n_old, ks = self._calls(section, e["swap"])
            n_new = self.cat.native(e["with"])
            if n_new is None:
                raise PatchError(f"unknown native {e['with']!r} (declare it in the mod's impact/natives.json)")
            if n_new.argc != n_old.argc:
                raise PatchError(f"swap {n_old.name} (argc {n_old.argc}) -> {n_new.name} (argc {n_new.argc}): "
                                 "argc must match (use replace)")
            nth = e.get("nth", "all")
            pick = ks if nth == "all" else [ks[nth]] if nth < len(ks) else []
            if not pick:
                raise PatchError(f"{n_old.name}: call #{nth} not found")
            for k in pick:
                self.sec[section][k].args[1] = n_new.hash
        elif "label" in e:
            name = e["label"]
            if not isinstance(name, str) or not _LABEL_NAME_RX.match(name):
                raise PatchError(f"bad label name {name!r}")
            if name in ("start", "end"):
                raise PatchError(f"label name {name!r} is reserved")
            if "at" in e:
                anchor = dict(e["at"]) if isinstance(e["at"], dict) else e["at"]
                if isinstance(anchor, dict) and "section" not in anchor and "section" in e:
                    anchor["section"] = e["section"]
            elif "pc" in e:
                anchor = {"pc": e["pc"], "section": e.get("section", "code")}
            else:
                raise PatchError("label edit needs 'at' (an anchor) or 'pc'")
            section, first, _last = self._statement(anchor)
            nodes = self.sec[section]
            if not (0 <= first < len(nodes)):
                raise PatchError(f"label {name!r}: anchor points past the end of {section}")
            if name in self.labels[section] or name in self.removed_labels[section]:
                raise PatchError(f"label {name!r} is already defined in {section}")
            target = nodes[first]
            self.labels[section][name] = target
            for n in nodes:
                if isinstance(n.target, _PendingLabel) and n.target.name == name:
                    n.target = target
        elif "insert" in e:
            anchor = e.get("before") or e.get("after")
            if not anchor:
                raise PatchError("insert needs before/after")
            section, first, last = self._statement(anchor)
            new = self._snippet(e["insert"], section)
            nodes = self.sec[section]
            at = first if "before" in e else last + 1
            if "before" in e and new:
                # jumps (and labels) to the anchored statement now enter the inserted code first;
                # `new` is not in `nodes` yet so a branch inside `new` to `@pc` still lands on `target`
                target = nodes[first] if first < len(nodes) else None
                if target is not None:
                    self._retarget_node(section, target, new[0])
            nodes[at:at] = new
            _link_end(new, nodes[at + len(new)] if at + len(new) < len(nodes) else None)
        elif "replace" in e:
            section, first, last = self._statement(e["replace"])
            if first > last:
                raise PatchError(f"replace: anchor {e['replace']!r} does not name an instruction")
            new = self._snippet(e["code"], section)
            nodes = self.sec[section]
            old = nodes[first:last + 1]
            if not new:
                raise PatchError("replace with empty code: use remove")
            rng = _range_text(old)
            old_ids = {id(o) for o in old}
            interior_ids = {id(o) for o in old[1:]}
            for n in new:
                if n.target is not None and not isinstance(n.target, _PendingLabel) and id(n.target) in old_ids:
                    raise PatchError(f"branch in {n.origin} targets {n.target.origin}, inside {rng} being replaced")
            for n in nodes:
                if id(n) in old_ids or n.target is None or isinstance(n.target, _PendingLabel):
                    continue
                if id(n.target) in interior_ids:
                    if "native" in e["replace"] and n.explicit_ref is None:
                        n.target = new[0]  # 33.41 redirected the entire call statement
                        continue
                    raise PatchError(f"branch at {n.origin} targets {n.target.origin}, inside replaced {rng}")
            self._retarget_node(section, old[0], new[0])
            pcs = [o.base_pc for o in old if o.base_pc is not None]
            lo, hi = (pcs[0], pcs[-1]) if pcs else (None, None)
            for name, target in list(self.labels[section].items()):
                if id(target) in interior_ids:
                    del self.labels[section][name]
                    self.removed_labels[section][name] = f"{target.origin} is inside replaced {rng}"
            for bpc, target in list(self.replaced_entry[section].items()):
                if id(target) in interior_ids:
                    del self.replaced_entry[section][bpc]
                    if lo is not None:
                        self.removed[section][bpc] = (lo, hi, "replaced")
            if old[0].base_pc is not None:
                self.replaced_entry[section][old[0].base_pc] = new[0]
            for o in old[1:]:
                if o.base_pc is not None:
                    self.removed[section][o.base_pc] = (lo, hi, "replaced")
            nodes[first:last + 1] = new
            k = first + len(new)
            _link_end(new, nodes[k] if k < len(nodes) else None)
        elif "remove" in e:
            section, first, last = self._statement(e["remove"])
            if first > last:
                raise PatchError(f"remove: anchor {e['remove']!r} does not name an instruction")
            nodes = self.sec[section]
            old = nodes[first:last + 1]
            if last + 1 >= len(nodes):
                raise PatchError("remove: nothing follows the removed instruction(s) (the section must end in halt)")
            rng = _range_text(old)
            old_ids = {id(o) for o in old}
            interior_ids = {id(o) for o in old[1:]}
            for n in nodes:
                if id(n) in old_ids or n.target is None or isinstance(n.target, _PendingLabel):
                    continue
                if id(n.target) in interior_ids:
                    if "native" in e["remove"] and n.explicit_ref is None:
                        n.target = old[0]  # redirect with the rest of the call below
                        continue
                    raise PatchError(f"branch at {n.origin} targets {n.target.origin}, inside removed {rng}")
                if n.target is old[0] and n.explicit_ref is not None:
                    raise PatchError(f"branch at {n.origin} targets {n.target.origin}, inside removed {rng}")
            follower = nodes[last + 1]
            for n in nodes:
                if id(n) not in old_ids and n.target is old[0]:
                    n.target = follower
            pcs = [o.base_pc for o in old if o.base_pc is not None]
            lo, hi = (pcs[0], pcs[-1]) if pcs else (None, None)
            for name, target in list(self.labels[section].items()):
                if id(target) in old_ids:
                    del self.labels[section][name]
                    self.removed_labels[section][name] = f"{target.origin} is inside removed {rng}"
            for bpc, target in list(self.replaced_entry[section].items()):
                if id(target) in old_ids:
                    del self.replaced_entry[section][bpc]
                    self.removed[section][bpc] = (lo if lo is not None else bpc, hi if hi is not None else bpc, "removed")
            for o in old:
                if o.base_pc is not None:
                    self.removed[section][o.base_pc] = (lo, hi, "removed")
            del nodes[first:last + 1]
        elif "streams" in e:
            m = 0
            for x in [s.strip() for s in str(e["streams"]).split(",") if s.strip() and s.strip() != "none"]:
                if x not in STREAMS:
                    raise PatchError(f"stream {x!r}")
                m |= 1 << STREAMS.index(x)
            self.p.streams = m
        elif "stack" in e:
            self.p.stack_size = int(e["stack"])
        else:
            raise PatchError(f"unknown edit {e!r}")

    def _verify_stack(self, section, nodes, words):
        if not nodes:
            raise PatchError(f"{section}@0: E_FALLOFF: empty code (must end in halt)")
        insns = ops.decode(words)
        by_pc = {i.pc: k for k, i in enumerate(insns)}
        node_by_pc = {i.pc: n for i, n in zip(insns, nodes)}
        visited = {}
        q = collections.deque([(0, 0, ())])
        while q:
            pc, d, edges = q.popleft()
            if pc >= len(words):
                raise PatchError(
                    f"{section}@{pc}: E_FALLOFF: control flow runs past the end of {section} "
                    f"(path: {_fmt_path(edges, pc, node_by_pc)})")
            k = by_pc.get(pc)
            if k is None:
                raise PatchError(
                    f"{section}@{pc}: E_TARGET: pc {pc} is not an instruction start "
                    f"(path: {_fmt_path(edges, pc, node_by_pc)})")
            if pc in visited:
                prev_d, prev_edges = visited[pc]
                if prev_d != d:
                    raise PatchError(
                        f"{section}@{pc}: E_DEPTH: stack depth cannot balance at pc {_fmt_pc(pc, node_by_pc)}: "
                        f"depth {d} on path {_fmt_path(edges, pc, node_by_pc)}, "
                        f"vs depth {prev_d} on path {_fmt_path(prev_edges, pc, node_by_pc)}")
                continue
            visited[pc] = (d, edges)
            insn = insns[k]
            eff = L.stack_effect(insn, self.cat)
            if eff is None:
                continue  # unknown native or frame op: lint reports E_NATIVE / E_FRAME
            pop, push = eff
            if d < pop:
                raise PatchError(
                    f"{section}@{pc}: E_UNDERFLOW: {insn.op.name} at pc {_fmt_pc(pc, node_by_pc)} "
                    f"pops {pop}, stack holds {d} (path: {_fmt_path(edges, pc, node_by_pc)})")
            nd = d - pop + push
            if nd > ops.MAX_STACK:
                raise PatchError(
                    f"{section}@{pc}: E_OVERFLOW: stack depth {nd} > {ops.MAX_STACK} at pc {_fmt_pc(pc, node_by_pc)} "
                    f"(path: {_fmt_path(edges, pc, node_by_pc)})")
            nxt = pc + insn.size
            o = insn.op
            if o.flow == ops.STOP:
                continue
            if o.flow == ops.JUMP:
                t = insn.args[0]
                q.append((t, nd, (edges, (pc, o.name.lower(), t))))
            elif o.flow == ops.CJUMP:
                t = insn.args[0]
                q.append((nxt, nd, (edges, (pc, "fall", nxt))))
                q.append((t, nd, (edges, (pc, o.name.lower(), t))))
            else:
                q.append((nxt, nd, edges))

    def result(self, override=False):
        for sec, nodes in self.sec.items():
            for n in nodes:
                if isinstance(n.target, _PendingLabel):
                    raise PatchError(f"no label {n.target.name!r} in {sec} (referenced from {n.origin})")
        self.p.code = _words(self.sec["code"])
        self.p.shutdown = _words(self.sec["shutdown"])
        # Only new registrations pass through kiln.abilities' equal-depth verifier.
        # For a vanilla override the caller's lint pass checks all reachable depths.
        if not override:
            self._verify_stack("code", self.sec["code"], self.p.code)
            self._verify_stack("shutdown", self.sec["shutdown"], self.p.shutdown)
        self.p.data = bytes(self.vs.data)
        # queryCallIds: keep the base's (remapped) entries and add sites of new query calls
        qn = {n.hash for n in self.cat.natives.values() if n.extra.get("query")}
        for nodes in self.sec.values():
            for n in nodes:
                if n.code == ops.ECALL and n.args[1] in qn and n.args[0] not in self.p.query_ids:
                    self.p.query_ids.append(n.args[0])
        return self.p


def clone(prog, cat, new_guid, edits=(), keep_sites=False, base_dir=None, *, findings=None, override=False):
    ed = Editor(prog, cat, new_guid, keep_sites, base_dir)
    for k, e in enumerate(edits):
        try:
            ed.apply(e)
        except (PatchError, asm.AsmError) as ex:
            raise PatchError(f"edit #{k} {json.dumps(e)[:80]}: {ex}")
    if findings is not None:
        findings.extend(ed.findings)
    return ed.result(override=override)
