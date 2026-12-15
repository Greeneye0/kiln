#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Lists the public types and members of the API reference that have no summary in their XML docs.

  tools/docs-site/undocumented.py [--baseline <file>] [--xml <stage>] [<api folder>]     (default $KILN_OUT/docs-work/api)

Reads the metadata `docfx metadata` wrote (ManagedReference YAML, one file per type) and prints one uid per line,
sorted. DocFX lists public and protected members, so those are what is checked; namespaces have no XML docs and are
left out, as are the members the compiler writes for a record (Equals, GetHashCode, ToString, ==, !=, Deconstruct,
PrintMembers, EqualityContract, the copy constructor) and the parameterless constructor of a class that declares
none, which the compiler does not ask docs for either. A record struct looks like a plain struct in the metadata; a
struct counts as one when Equals(T), Equals(object), GetHashCode, == and != all have no summary (a hand-written
struct with exactly that gap is skipped too); its ToString then counts as the compiler's as well.
With --baseline it prints only the uids that are not in the file (one uid per line, # comments allowed) and exits 3 if
there are any. Exit 0 means no new names (or no baseline); other non-zero codes mean the check failed.
A delegate's constructor, Invoke, BeginInvoke and EndInvoke are the compiler's too (CS1591 does not ask for them); a
generic record struct is told the same way (its own type reads Kiln.Foo{`0} in the members' parameters).
The game types tools/typegen/typegen.py generates into the class Kiln.Ecs at build time are left out too, with
their members (2,578 names on dev.26, mostly enum values): a type nested in Kiln.Ecs counts as generated when its
summary has the shape the generator writes ("<c>keen::X</c>: an ECS component|an ECS event|a game struct, N bytes,
align N.", "Game enum <c>..", "Game bitmask <c>..", "A game <c>StaticArray</c> of N elements", "The game's ECS
program(s)"). The metadata carries no other marker (no [GeneratedCode]). The hand-written part of Kiln.Ecs (the
class's own members, ObjectReference, GameGuid, any new type whose summary is written by hand) stays checked, and so
does a generated-looking type outside Kiln.Ecs or one without a summary.
With --xml, a member whose XML doc is <inheritdoc/> counts as documented (DocFX cannot fill it in for a BCL override,
such as Equals or GetHashCode, without the base library's docs).
Standard library only: the YAML is read line by line, in the shape DocFX writes it.
"""
import argparse
import os
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

KEY = re.compile(r"^  ([A-Za-z][A-Za-z0-9.]*):(.*)$")
GENERATED_ROOT = "Kiln.Ecs."
GENERATED = re.compile(r"^(<code>[^<]+</code>: (an ECS component|an ECS event|a game struct), \d+ bytes, align \d+\."
                       r"|Game (enum|bitmask) <code>|A game <code>StaticArray</code> of \d+ elements"
                       r"|The game's ECS programs? )")
RECORD = re.compile(r"\brecord (struct |class )?[A-Za-z_]")
DELEGATE_MEMBERS = re.compile(r"\.(#ctor\(System\.Object,System\.IntPtr\)|Invoke\(.*\)|BeginInvoke\(.*\)|EndInvoke\(.*\))$")
RECORD_MEMBERS = re.compile(r"\.(Equals\([^,]*\)|GetHashCode|ToString|op_Equality\(.*\)|op_Inequality\(.*\)"
                            r"|Deconstruct\(.*\)|PrintMembers\(System\.Text\.StringBuilder\)|EqualityContract)$")


def scalar(text):
    """A one-line YAML scalar as DocFX writes it: plain, 'single' or "double" quoted."""
    t = text.strip()
    if len(t) >= 2 and t[0] == t[-1] == "'":
        return t[1:-1].replace("''", "'")
    if len(t) >= 2 and t[0] == t[-1] == '"':
        import json
        return json.loads(t)
    return t


def items(path):
    """The items of one ManagedReference YAML file: dicts with uid, commentId, type, name, namespace, summary (True/False/None for
    absent), head (the summary's first line), parent, overload (a member's overload group: Kiln.Build.BlockAt*), assemblies,
    attributes (attribute type names) and arguments (for each attribute, in the same order, the values of its constructor
    arguments as written under `arguments:`)."""
    out, cur, key, section = [], None, None, None
    for line in Path(path).read_text(encoding="utf-8").splitlines():
        if line and not line.startswith((" ", "-", "#")):
            section, cur = line.split(":", 1)[0], None        # items: or references:
            continue
        if line.startswith("- uid: ") and section == "items":
            cur = {"uid": scalar(line[7:]), "summary": None, "assemblies": [], "attributes": [], "arguments": []}
            out.append(cur)
            key = None
            continue
        if cur is None:
            continue
        m = KEY.match(line)
        if m:
            key, value = m.group(1), m.group(2).strip()
            if key in ("commentId", "type", "parent", "name", "namespace", "overload"):
                cur[key] = scalar(value)
            elif key == "summary":
                cur["summary"] = value not in ("", "''", '""') or None
                if value not in ("", ">-", ">", "|-", "|", ">+", "|+"):
                    cur["head"] = scalar(value)
            continue
        if line.startswith("  - "):
            if key == "assemblies":
                cur["assemblies"].append(scalar(line[4:]))
            elif key == "attributes" and line.startswith("  - type: "):
                cur["attributes"].append(scalar(line[10:]))
                cur["arguments"].append([])
                cur["in_args"] = False
        elif key == "attributes" and cur["attributes"]:
            # under one attribute:     arguments:  /    - type: System.String  /      value: name
            if re.match(r"    [A-Za-z]", line):
                cur["in_args"] = line.startswith("    arguments:")
            elif cur.get("in_args") and line.startswith("      value: "):
                cur["arguments"][-1].append(scalar(line[13:]))
        elif key == "syntax" and cur.get("type") in ("Class", "Struct"):
            if line.startswith("    ") and not line.startswith("     "):
                cur["content"] = line.startswith("    content:")      # the C# declaration, maybe on several lines
            if cur.get("content") and RECORD.search(line):
                cur["record"] = True
        elif key == "summary" and "head" not in cur and line.strip():
            cur["summary"] = True      # a block scalar (summary: >-) whose text starts on the next line
            cur["head"] = line.strip()
    return out


def generated(item, records, delegates=frozenset()):
    """A member the compiler writes: a record's equality members, a delegate's constructor, Invoke, BeginInvoke and
    EndInvoke, or the parameterless constructor of a class that declares none (the metadata cannot tell it from a
    hand-written one, so an undocumented one is skipped too)."""
    uid = item["uid"]
    if item.get("parent") in delegates and DELEGATE_MEMBERS.search(uid):
        return True
    if item.get("type") == "Constructor" and uid.endswith(".#ctor"):
        return True
    parent = item.get("parent")
    if parent not in records:
        return False
    if RECORD_MEMBERS.search(uid):
        return True
    if uid == f"{parent}.Equals({self_ref(parent)})":
        return True
    return item.get("type") == "Constructor" and uid == f"{parent}.#ctor({parent})"


def inherited(xml_dir):
    """The XML doc member names (commentIds) whose doc is <inheritdoc/>. The compiler takes that as documented; DocFX,
    reading a dll without the base library's XML, gives such a member of a BCL override no summary."""
    names = set()
    for f in sorted(Path(xml_dir).glob("Kiln.*.xml")):
        for m in ET.parse(f).iter("member"):
            if m.find("inheritdoc") is not None:
                names.add(m.get("name"))
    return names


def undocumented(api, xml_dir=None):
    every = [i for f in sorted(Path(api).glob("*.yml")) if f.name != "toc.yml" for i in items(f)]
    if xml_dir:
        inherit = inherited(xml_dir)
        every = [i for i in every if i.get("commentId") not in inherit]
    records = {i["uid"] for i in every if i.get("record")}
    delegates = {i["uid"] for i in every if i.get("type") == "Delegate"}
    # a record struct reads as a plain struct in the metadata: it is one when it has the whole undocumented set of
    # members the compiler writes for a record
    bare = {i["uid"] for i in every if not i["summary"]}
    for t in every:
        u = t["uid"]
        s = self_ref(u)
        if t.get("type") == "Struct" and {f"{u}.Equals({s})", f"{u}.Equals(System.Object)", f"{u}.GetHashCode",
                                          f"{u}.op_Equality({s},{s})", f"{u}.op_Inequality({s},{s})"} <= bare:
            records.add(u)
    gen = generated_types(every)
    return sorted({i["uid"] for i in every
                   if i.get("type") not in (None, "Namespace") and not i["summary"] and not generated(i, records, delegates)
                   and i["uid"] not in gen and i.get("parent") not in gen})


def self_ref(uid):
    """The type as a parameter of its own members: Kiln.Foo -> Kiln.Foo; Kiln.Foo`2 -> Kiln.Foo{`0,`1}."""
    m = re.match(r"^(.*)`(\d+)$", uid)
    return uid if not m else m.group(1) + "{" + ",".join(f"`{n}" for n in range(int(m.group(2)))) + "}"


def generated_types(every):
    """The uids of the types typegen.py generated into Kiln.Ecs, by the shape of the summary it writes."""
    return {i["uid"] for i in every if i["uid"].startswith(GENERATED_ROOT)
            and i.get("type") in ("Struct", "Enum", "Class") and GENERATED.match(i.get("head") or "")}


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("api", nargs="?", help="the api folder docfx metadata wrote (default $KILN_OUT/docs-work/api)")
    ap.add_argument("--baseline", help="uids already known to have no summary")
    ap.add_argument("--xml", help="the folder of the Kiln.*.xml docs: a member documented as <inheritdoc/> counts as documented")
    a = ap.parse_args()
    api = a.api or (os.environ.get("KILN_OUT") and os.path.join(os.environ["KILN_OUT"], "docs-work", "api"))
    if not api or not Path(api).is_dir():
        sys.exit("no api folder: give one or set KILN_OUT")
    found = undocumented(api, a.xml)
    if a.baseline:
        known = {ln.strip() for ln in Path(a.baseline).read_text(encoding="utf-8").splitlines()
                 if ln.strip() and not ln.startswith("#")}
        found = [u for u in found if u not in known]
    for u in found:
        print(u)
    sys.exit(3 if a.baseline and found else 0)


if __name__ == "__main__":
    main()
