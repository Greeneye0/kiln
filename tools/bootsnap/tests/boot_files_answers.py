# SPDX-License-Identifier: MIT
"""What a boot: true mod is told from a boot snapshot, question by question: the answers kiln-eml's reader of the
game's own files (gpl/kiln-eml/kiln-eml/src/boot_files.rs) has to give for the same archive.

    python3 boot_files_answers.py fixture                     write data/boot_files.json again (synthetic game)
    python3 boot_files_answers.py snapshot <dir> <out.jsonl>  the answers of a made snapshot, one per line
        [--per-type N]                                        resource: values of at most N resources per type

The reader's cargo test compares its own answers with either. test_boot_files_answers.py holds data/boot_files.json to
what this file and the snapshot tool make today: a rule that changes here changes the file, and then the reader's test.
"""
import argparse
import json
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import test_bootsnap as synthetic  # noqa: E402  (its type graph and resources; it puts the tools on the path)
from bootdata import kinds, snapshot  # noqa: E402

FIXTURE = HERE / "data" / "boot_files.json"
NO_GUID = "00000000-0000-0000-0000-000000000000"
KINDS = ("items", "templates", "skills", "materials")


def answer(query, value, guid=NO_GUID, type_hash="00000000", part=0):
    return {"q": query, "expect": "ok", "resourceId": guid, "typeHash": type_hash, "part": part, "value": value}


def refused(query, why):
    return {"q": query, "expect": why}


def type_name_ok(name):
    return 0 < len(name) <= 160 and "::" in name and all(c.isascii() and (c.isalnum() or c in "_:") for c in name)


def answers(directory, per_type=None):
    """The snapshot in `directory` as kiln.boot's reader answers it (native/core/src/services/boot_gamedata.h)."""
    d = Path(directory)
    stored, components = {}, {}
    for kind in KINDS:
        entries = json.loads((d / f"{kind}.index.json").read_bytes())["entries"]
        with open(d / f"{kind}.data", "rb") as data:
            for name, (at, length, guid, type_hash, part) in entries.items():
                data.seek(at)
                value = json.loads(data.read(length))
                yield answer(f"{kind[:-1]}:{name}", value, guid, type_hash, part)
                if kind in ("items", "templates"):
                    stored[(guid, type_hash, part)] = (kind, at, length)
                if kind == "templates":
                    for component in value.get("components") or []:
                        if isinstance(component, dict) and "$type" in component:
                            components.setdefault(component["$type"], set()).add(name)
        yield answer(f"names:{kind}", {"names": sorted(entries)})
        yield refused(f"{kind[:-1]}:NoSuchThing", "not_found")
    for component, names in sorted(components.items()):
        yield answer(f"names:templates/{component}", {"names": sorted(names)})
    yield answer("names:templates/NoSuchComponent", {"names": []})

    types = json.loads((d / "resources.index.json").read_bytes())["types"]
    files = {kind: open(d / f"{kind}.data", "rb") for kind in ("items", "templates", "resources")}
    try:
        for type_name, listed in sorted(types.items()):
            entries = sorted(listed["entries"], key=lambda e: (e[2], e[0], e[1]))
            if type_name_ok(type_name):
                yield answer(f"names:resources/{type_name}", {
                    "names": sorted({e[2] or e[0] for e in entries}),
                    "resources": [{"resourceId": g, "part": p, "name": n} for g, p, n, _, _ in entries],
                }, type_hash=listed["hash"])
            chosen = entries
            if per_type and len(entries) > per_type:
                step = len(entries) / per_type
                chosen = [entries[int(i * step)] for i in range(per_type)]
            for guid, part, _name, at, length in chosen:
                query = f"resource:{guid}/{listed['hash']}/{part}"
                held = stored.get((guid, listed["hash"], part))
                if held:
                    kind, at, length = held
                elif length:
                    kind = "resources"
                else:
                    yield refused(query, "unavailable")
                    continue
                files[kind].seek(at)
                yield answer(query, json.loads(files[kind].read(length)), guid, listed["hash"], part)
    finally:
        for f in files.values():
            f.close()
    yield refused("names:resources/keen::NoSuchType", "not_found")
    yield refused(f"resource:{NO_GUID}/keen::ItemInfo/0", "not_found")


# ---- the synthetic game ----------------------------------------------------------------------------------------------
# test_bootsnap's items, templates, skill tree, terraforming registry and impact programs, and what else the list of
# resources has a rule for: parts, equal names, a type whose values are not stored, a type the reflection lacks, a
# resource that is no object, a second template of a taken name, and numbers whose text depends on who writes it (1e-08
# here, 1e-8 from serde_json), which the reader's test compares byte for byte.
SINGLES = (1e-8, 3e-5, -2.5e-7)
DOUBLES = (1e-8, 1e-5, 1e-4, -0.0, 1e15, 1e16, 1.5e300)


def extra_types():
    named = [("debugName", "keen::BlobString", 0), ("tag", synthetic.U32, 8)]
    return [
        synthetic.T("keen::SceneResource", synthetic.K.K_STRUCT, 12, fields=named),
        synthetic.T("keen::JointAnimation", synthetic.K.K_STRUCT, 12, fields=named),
        synthetic.T("keen::float64", synthetic.K.K_F64, 8),
        synthetic.T("keen::StaticArray<keen::float64,7>", synthetic.K.K_ARRAY, 56, inner="keen::float64", count=7),
        synthetic.T("keen::NumberSample", synthetic.K.K_STRUCT, 68, fields=[
            ("singles", "keen::StaticArray<keen::float32,3>", 0), ("doubles", "keen::StaticArray<keen::float64,7>", 12)]),
    ]


def scene(name, tag):
    b = synthetic.Blob(12)
    if name:
        b.string(0, name.encode())
    b.put("<I", 8, tag)
    return b.bytes()


def numbers():
    b = synthetic.Blob(68)
    b.put("<3f", 0, *SINGLES)
    b.put("<7d", 12, *DOUBLES)
    return b.bytes()


def extra_resources():
    g = lambda i: f"{i:08x}-1111-4000-8000-000000000000"  # noqa: E731
    fnv = kinds.fnv1a32
    return [
        (g(2), fnv("keen::SceneResource"), 3, scene("Cave", 1)),
        (g(1), fnv("keen::SceneResource"), 0, scene("Cave", 2)),
        (g(1), fnv("keen::SceneResource"), 1, scene("Alpha", 3)),
        (g(3), fnv("keen::SceneResource"), 0, scene(None, 4)),
        (g(4), fnv("keen::JointAnimation"), 0, scene("Walk", 5)),
        (g(5), fnv("keen::NotInTheReflection"), 0, b"\x01\x02\x03\x04"),
        (g(6), fnv(synthetic.U32), 0, b"\x07\0\0\0"),
        (g(7), synthetic.TPL_T, 0, synthetic.template_blob("NPC_Workshop_Fisher_Trader", [])),
        (g(8), fnv("keen::NumberSample"), 0, numbers()),
    ]


def make_fixture(directory):
    """The synthetic game in `directory`, its snapshot, and the whole fixture as a dict."""
    d = Path(directory)
    types = synthetic.TYPES + extra_types()
    dump = dict(synthetic.DUMP, types=types, count=len(types))
    work = d / "work"
    work.mkdir(parents=True)
    # chunks small enough that resources cross them
    synthetic.build_kfc(work, synthetic.resources() + extra_resources(), [b"content"], chunk_size=2048)
    exe = d / "enshrouded_server.exe"
    exe.write_bytes(b"MZ synthetic server exe")
    for name in ("kfc", "kfc_resources"):
        (work / f"test.{name}").rename(d / f"enshrouded_server.{name}")
    made = snapshot.make(d, lambda e: synthetic.cli.open_source(e, extract=lambda _exe: dump))
    extra = [
        {"q": "skill:0X8EFCC472", "as": "skill:0x8efcc472"},
        {"q": "resource:00000001-0000-4000-8000-000000000000/keen::ItemInfo/0",
         "as": f"resource:00000001-0000-4000-8000-000000000000/{synthetic.ITEM_T:08x}/0"},
        {"q": "resource:00000001-0000-4000-8000-000000000000/%08X/0" % synthetic.ITEM_T,
         "as": f"resource:00000001-0000-4000-8000-000000000000/{synthetic.ITEM_T:08x}/0"},
    ]
    lines = list(answers(made["path"]))
    by_query = {line["q"]: line for line in lines}
    lines += [dict(by_query[e["as"]], q=e["q"]) for e in extra]
    lines += [refused(q, "invalid") for q in ("items:x", "names:nothing", "names:items/Health", "names:resources/Plain",
                                             "names:resources/keen::Bad<T>", "item")]
    lines += [refused(q, "not_found") for q in ("resource:nothing", f"resource:{NO_GUID}/00000000/00",
                                                "resource:00000001-0000-4000-8000-000000000000/keen::ItemInfo/00")]
    return {
        "types": types,
        "kfc": (d / "enshrouded_server.kfc").read_bytes().hex(),
        "kfc_resources": (d / "enshrouded_server.kfc_resources").read_bytes().hex(),
        "answers": lines,
    }


def fixture_text():
    with tempfile.TemporaryDirectory() as d:
        made = make_fixture(d)
    # one type and one answer per line: a change of a rule shows as the lines it changes
    block = lambda rows: "[\n" + ",\n".join(json.dumps(r, ensure_ascii=True, separators=(",", ":")) for r in rows) + "\n]"  # noqa: E731
    return ('{"types":' + block(made["types"]) + ',\n"kfc":"' + made["kfc"] + '",\n"kfc_resources":"' + made["kfc_resources"]
            + '",\n"answers":' + block(made["answers"]) + "}\n")


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = p.add_subparsers(dest="command", required=True)
    sub.add_parser("fixture")
    s = sub.add_parser("snapshot")
    s.add_argument("dir")
    s.add_argument("out")
    s.add_argument("--per-type", type=int)
    a = p.parse_args(argv)
    if a.command == "fixture":
        FIXTURE.parent.mkdir(exist_ok=True)
        FIXTURE.write_text(fixture_text(), encoding="ascii", newline="\n")
        print(FIXTURE)
        return 0
    n = 0
    with open(a.out, "w", encoding="utf-8", newline="\n") as out:
        for line in answers(a.dir, a.per_type):
            out.write(json.dumps(line, ensure_ascii=False, separators=(",", ":")) + "\n")
            n += 1
    print(f"{n} answers")
    return 0


if __name__ == "__main__":
    sys.exit(main())
