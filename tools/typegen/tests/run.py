#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of tools/typegen/typegen.py with no game data (made-up fixture dumps only).

    python3 tools/typegen/tests/run.py [--work DIR] [--bless]

--work: where to write (default: $KILN_OUT/typegen-tests when KILN_OUT is set, else a new temporary folder).
--bless: rewrite the expected outputs (managed/tests/Kiln.Game.Tests/Fixtures/gen/expected) from the fixture dump.
The Kiln.Game tests run this file too (GeneratorTests).
"""
import copy
import json
import os
import shutil
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(HERE, "..", "..", ".."))
TYPEGEN = os.path.join(ROOT, "tools", "typegen", "typegen.py")
FIX = os.path.join(ROOT, "managed", "tests", "Kiln.Game.Tests", "Fixtures", "gen")
DUMP = os.path.join(FIX, "lanterns.json")
EXPECTED = os.path.join(FIX, "expected")
OLD_DUMP = os.path.join(ROOT, "sigdb", "types", "server",
                        "c5c9fe50c6398d2adedd98923c2d04bf9d9b4af64c1447ac167cdf8f874ff84f.json")
GENERATED_CS = os.path.join(ROOT, "managed", "Kiln.Game", "Generated.cs")
OUTPUTS = ("Kiln.Game.Ecs.g.cs", "Kiln.Game.Arrays.g.cs", "Kiln.Game.Legacy.g.cs", "Kiln.Game.layouts",
           "Kiln.Game.types")

sys.path.insert(0, os.path.dirname(TYPEGEN))
import typegen  # noqa: E402

WORK = None
failures = []


def run(*args):
    p = subprocess.run([sys.executable, TYPEGEN] + list(args), capture_output=True, text=True)
    return p.returncode, p.stdout, p.stderr


def work(name):
    p = os.path.join(WORK, name)
    if os.path.isdir(p):
        shutil.rmtree(p)
    return p


def load_fixture():
    with open(DUMP, encoding="utf-8") as f:
        return json.load(f)


def write_dump(name, d):
    p = os.path.join(WORK, name + ".json")
    with open(p, "w", encoding="utf-8", newline="\n") as f:
        json.dump(d, f, indent=1)
    return p


def find(d, qn):
    return next(t for t in d["types"] if t["qualifiedName"] == qn)


def field(t, name):
    return next(f for f in t["fields"] if f["name"] == name)


def add_type(d, t):
    t.setdefault("hash", f"0x{typegen.fnv1a32(t['qualifiedName']):08X}")
    d["types"].append(t)
    d["types"].sort(key=lambda e: e["qualifiedName"])


def case(fn):
    try:
        fn()
        print(f"ok    {fn.__name__}")
    except AssertionError as e:
        failures.append(fn.__name__)
        print(f"FAIL  {fn.__name__}: {e}")
    return fn


def read(p):
    with open(p, "rb") as f:
        return f.read()


# --- the fixture against its expected output ------------------------------------------------------------------------

def test_fixture_matches_expected_output():
    out = work("fixture")
    rc, so, se = run("generate", "--dump", DUMP, "--out", out, "--no-legacy")
    assert rc == 0, se
    for n in OUTPUTS:
        assert read(os.path.join(out, n)) == read(os.path.join(EXPECTED, n)), \
            f"{n} differs from Fixtures/gen/expected/{n} (diff them; run.py --bless if the change is meant)"
    assert so == read(os.path.join(EXPECTED, "summary.txt")).decode(), f"summary line: {so!r}"


def test_every_generated_file_starts_with_the_marker():
    out = os.path.join(WORK, "fixture")
    for n in OUTPUTS:
        with open(os.path.join(out, n), encoding="utf-8") as f:
            assert f.readline().rstrip("\n") == typegen.MARKER, n


def test_the_output_is_the_same_twice():
    a, b = work("twice-a"), work("twice-b")
    assert run("generate", "--dump", DUMP, "--out", a, "--no-legacy")[0] == 0
    assert run("generate", "--dump", DUMP, "--out", b, "--no-legacy")[0] == 0
    for n in OUTPUTS:
        assert read(os.path.join(a, n)) == read(os.path.join(b, n)), n


def test_the_root_option_names_the_class_and_every_reference():
    out = work("root")
    rc, so, se = run("generate", "--dump", DUMP, "--out", out, "--no-legacy", "--root", "Lamps")
    assert rc == 0, se
    with open(os.path.join(out, "Kiln.Game.Ecs.g.cs"), encoding="utf-8") as f:
        text = f.read()
    assert "public static partial class Lamps" in text and "Ecs." not in text and "class Ecs" not in text
    with open(os.path.join(out, "Kiln.Game.layouts"), encoding="utf-8") as f:
        table = f.read()
    assert "\tKiln.Lamps+Lantern\t" in table and "root=Lamps" in table and "Ecs" not in table


def test_the_fixture_has_every_kind_and_rule():
    d = load_fixture()
    kinds = {t["kind"] for t in d["types"]}
    for k in list(range(1, 20)) + [22, 24, 25, 28, 29]:
        if k in (15,):
            continue  # a 32-bit mask is the same rule as 8, 16 and 64
        assert k in kinds, f"kind {k} missing from the fixture"
    with open(os.path.join(EXPECTED, "Kiln.Game.Ecs.g.cs"), encoding="utf-8") as f:
        text = f.read()
    for needle in ["public uint @params;", "Glimmer_Trail", "Glimmer_KindMask", "@event = 1 << 2", "Left = -1",
                   "public static implicit operator uint(LampId value)", "Ecs.StaticArray3<Ecs.Spark> sparks",
                   "[FieldOffset(0)] public Ecs.HashKey32 key;", "public fixed byte notes[8];",
                   "public Ecs.ObjectReference model;", "public Ecs.GameGuid guid;", "public float glow;",
                   "IGameComponent<Lantern>", "IGameEvent<LanternLit>", "IGameStruct<Spark>", "Hooded = 1 << 15"]:
        assert needle in text, needle


def test_a_big_unsigned_and_a_negative_enum_value_get_the_right_literal():
    d = load_fixture()
    add_type(d, {"name": "Wide", "qualifiedName": "keen::Wide", "kind": 12, "size": 8, "align": 8,
                 "inner": "keen::uint64", "values": [{"name": "Top", "value": (1 << 64) - 1}, {"name": "Zero", "value": 0}]})
    add_type(d, {"name": "Deep", "qualifiedName": "keen::Deep", "kind": 12, "size": 8, "align": 8,
                 "inner": "keen::sint64", "values": [{"name": "Bottom", "value": -(1 << 63)}]})
    find(d, "keen::ecs::Gauges")["fields"].append({"name": "wide", "offset": 48, "type": "keen::Wide"})
    find(d, "keen::ecs::Gauges")["fields"].remove(field(find(d, "keen::ecs::Gauges"), "modes"))
    out = work("bigenum")
    rc, so, se = run("generate", "--dump", write_dump("bigenum", d), "--out", out, "--no-legacy")
    assert rc == 0, se
    with open(os.path.join(out, "Kiln.Game.Ecs.g.cs"), encoding="utf-8") as f:
        text = f.read()
    assert "public enum Wide : ulong" in text and "Top = 18446744073709551615," in text
    assert "public enum Deep : long" in text and "Bottom = -9223372036854775808," in text


# --- refusals: each stops before anything is written ----------------------------------------------------------------

def refused(name, mutate, *needles, args=()):
    d = load_fixture()
    mutate(d)
    out = work("bad-" + name)
    rc, so, se = run("generate", "--dump", write_dump("bad-" + name, d), "--out", out, "--no-legacy", *args)
    assert rc == 1, f"exit {rc}, stderr {se!r}"
    assert se.startswith("typegen: error: "), se
    for n in needles:
        assert n in se, f"{n!r} not in {se!r}"
    assert not os.path.exists(out), "wrote output although it refused"


def test_refuses_a_key_outside_the_schema():
    refused("top-key", lambda d: d.update(defaults={}), "defaults: key outside schema 2")
    refused("type-key", lambda d: find(d, "keen::ecs::Lantern").update(rva=4096),
            "(keen::ecs::Lantern).rva: key outside schema 2")
    refused("field-key", lambda d: field(find(d, "keen::ecs::Lantern"), "glow").update(defaultValue=0),
            "fields[0].defaultValue: key outside schema 2")
    refused("value-key", lambda d: find(d, "keen::LanternMode")["values"][0].update(flags=1),
            "values[0].flags: key outside schema 2")


def test_refuses_an_unresolved_type_name():
    refused("field-type", lambda d: field(find(d, "keen::ecs::Lantern"), "glow").update(type="keen::Candle"),
            "'keen::Candle' is not a type in this dump")
    refused("inner", lambda d: find(d, "keen::Lumen").update(inner="keen::float16"),
            "'keen::float16' is not a type in this dump")
    refused("component", lambda d: d["components"].append("keen::ecs::Torch"),
            "'keen::ecs::Torch' is not a type in this dump")


def test_refuses_a_kind_it_does_not_know():
    refused("kind", lambda d: find(d, "keen::DsHandle").update(kind=30), "30 is a kind this generator does not know")


def test_refuses_a_name_collision_naming_both_types():
    def twin(d):
        add_type(d, {"name": "Spark", "qualifiedName": "keen::Spark", "kind": 18, "size": 4, "align": 4, "fields": []})
    refused("collision", twin, "name collision", "keen::Spark", "keen::ecs::Spark", "Ecs.Spark")

    def prefixed(d):
        add_type(d, {"name": "Glimmer_Trail", "qualifiedName": "keen::Glimmer_Trail", "kind": 18, "size": 4,
                     "align": 4, "fields": []})
    refused("collision-ns", prefixed, "keen::Glimmer_Trail", "keen::glimmer::Trail", "Ecs.Glimmer_Trail")

    def handwritten(d):
        add_type(d, {"name": "GameGuid", "qualifiedName": "keen::GameGuid", "kind": 18, "size": 4, "align": 4,
                     "fields": []})
    refused("collision-root", handwritten, "keen::GameGuid", "Ecs.GameGuid")


def test_refuses_a_field_with_a_reserved_member_name():
    refused("reserved", lambda d: field(find(d, "keen::ecs::Lantern"), "glow").update(name="Size"),
            "keen::ecs::Lantern.Size", "members every generated struct has")


def test_refuses_a_layout_that_does_not_add_up():
    refused("overlap", lambda d: field(find(d, "keen::ecs::Lantern"), "wick").update(offset=2),
            "keen::ecs::Lantern: fields glow and wick overlap")
    refused("past-end", lambda d: field(find(d, "keen::ecs::Lantern"), "labels").update(offset=128),
            "ends past the struct's 136 bytes")
    refused("in-base", lambda d: field(find(d, "keen::ecs::Warmth"), "dataStorage").update(offset=4),
            "keen::ecs::Warmth.dataStorage at 4 lies inside its base keen::ecs::FloatMeter")
    refused("repeat", lambda d: field(find(d, "keen::ecs::Warmth"), "dataStorage").update(name="key"),
            "field 'key' is declared by keen::ecs::AttributeComponent and by keen::ecs::Warmth")
    refused("array", lambda d: find(d, "keen::StaticArray<keen::sint16,4>").update(size=10),
            "is not 4 elements of 2 bytes")


def test_refuses_values_that_do_not_fit():
    refused("bit", lambda d: find(d, "keen::LanternTag")["values"].append({"name": "Huge", "value": 16}),
            "keen::LanternTag.Huge = 16 is not a bit of a 16-bit mask")
    refused("enum", lambda d: find(d, "keen::LanternMode")["values"].append({"name": "Huge", "value": 256}),
            "keen::LanternMode.Huge = 256 does not fit byte")
    refused("signed", lambda d: find(d, "keen::Tilt")["values"].append({"name": "Far", "value": 1 << 15}),
            "keen::Tilt.Far = 32768 does not fit short")


def test_refuses_a_wrong_hash_and_the_wrong_schema():
    refused("hash", lambda d: find(d, "keen::ecs::Lantern").update(hash="0x00000000"),
            "is not FNV-1a-32 of the qualified name")
    refused("schema", lambda d: d.update(schema=1), "this generator reads schema 2")


def test_refuses_a_type_name_that_is_not_its_qualified_names_tail():
    refused("name-literal", lambda d: find(d, "keen::ecs::Lantern").update(name='Lantern\\"; x'),
            "(keen::ecs::Lantern).name", "is not the last part of the qualified name ('Lantern')")
    refused("name-other", lambda d: find(d, "keen::ecs::Lantern").update(name="Lamp"),
            "'Lamp' is not the last part of the qualified name ('Lantern')")
    refused("name-template", lambda d: find(d, "keen::StaticArray<keen::sint16,4>").update(name="StaticArray"),
            "('StaticArray<keen::sint16,4>')")


def test_refuses_a_component_kiln_world_cannot_find_by_name():
    refused("component-ns", lambda d: d["components"].append("keen::glimmer::Trail"),
            "component keen::glimmer::Trail", "keen::ecs::Trail", "typed access by name cannot reach it")


def test_the_table_lists_the_generated_methods_of_a_struct():
    with open(os.path.join(EXPECTED, "Kiln.Game.layouts"), encoding="utf-8") as f:
        lines = {l.split("\t")[1]: l.split("\t") for l in f.read().split("\n") if l[1:2] == "\t"}
    methods = {n: [m for m in p[6:] if "@method:" in m] for n, p in lines.items()}
    # wrappers: the conversions to and from the wrapped type; the attribute component: its value view
    assert methods["Kiln.Ecs+LampId"] == ["op_Implicit@method:uint"]
    assert methods["Kiln.Ecs+HashKey32"] == ["op_Implicit@method:uint"]
    assert methods["Kiln.Ecs+Moment"] == ["op_Implicit@method:long"]
    assert methods["Kiln.Ecs+Warmth"] == ["get_Values@method:Span<float>"]
    # nothing else: not a wrapper (several fields, an empty struct, a single field smaller than its struct), no view
    for n in ("Kiln.Ecs+Lantern", "Kiln.Ecs+Spark", "Kiln.Ecs+Component", "Kiln.Ecs+Unlit", "Kiln.Ecs+FloatMeter"):
        assert methods[n] == [], (n, methods[n])
    assert sum(len(v) for v in methods.values()) == 4
    # the method members come after the fields, and their "offset" is never a number
    for p in lines.values():
        ms = p[6:]
        k = [i for i, m in enumerate(ms) if "@method:" in m]
        assert k == list(range(len(ms) - len(k), len(ms))), p[1]


def test_refuses_a_field_named_like_a_table_method():
    refused("method-name", lambda d: field(find(d, "keen::ecs::Lantern"), "glow").update(name="op_Implicit"),
            "keen::ecs::Lantern.op_Implicit", "a generated method's name")


def test_an_attribute_component_gets_its_value_view():
    with open(os.path.join(EXPECTED, "Kiln.Game.Ecs.g.cs"), encoding="utf-8") as f:
        text = f.read()
    assert "public partial struct Warmth : IGameAttribute<Warmth, float>" in text
    assert "public Span<float> Values => dataStorage;" in text
    assert "IGameAttribute<Warmth, float>.ValuesOf(ref Warmth self) => self.dataStorage;" in text
    assert text.count("IGameAttribute<") == 2  # Warmth only (its declaration and ValuesOf)


def test_the_types_resource_lists_every_type_of_the_dump():
    d = load_fixture()
    with open(os.path.join(EXPECTED, "Kiln.Game.types"), encoding="utf-8") as f:
        lines = f.read().split("\n")
    assert lines[0] == typegen.MARKER and lines[1].startswith("kiln.game.types\t1\tside=server\texe_sha256=")
    rows = [l for l in lines[2:] if l]
    assert [r.split("\t")[0] for r in rows] == sorted(t["qualifiedName"] for t in d["types"])
    assert "keen::ecs::Spark\t18\t8\t0x" in "\n".join(rows)
    assert any(r.startswith("keen::Tilt\t12\t2\t") and r.endswith("\tLeft=-1\tLevel=0\tRight=1") for r in rows)


# --- programs -------------------------------------------------------------------------------------------------------

CATALOG = os.path.join(FIX, "programs.json")


def test_programs_match_their_expected_output():
    out = work("programs")
    rc, so, se = run("programs", "--catalog", CATALOG, "--dump", DUMP, "--out", out)
    assert rc == 0, se
    assert so == ("typegen: programs.json: 3 program views (1 programs without one: other_write_unser, all_read, "
                  "all_write)\n"), so
    assert read(os.path.join(out, "Kiln.Game.Programs.g.cs")) == read(os.path.join(EXPECTED, "Kiln.Game.Programs.g.cs"))
    text = read(os.path.join(out, "Kiln.Game.Programs.g.cs")).decode()
    # the §9.7 contract (FNV-1a-32 of the text of all 21 lists, masks, flags, interval), as kiln.world hashes it live
    glow = ("tpl=Lantern\ntpl_opt=Unlit\nread=Gauges,Comet\nread_opt=\nwrite=Warmth\nwrite_opt=\nadd=\nremove=\n"
            "sys_read=light_cache\nsys_write=\nother_tpl=\nother_read=\nother_write=\nother_write_unser=\nwith=\n"
            "without=\nany_of=\nall_write=\nall_read=\nevents_in=\nevents_out=LanternLit\n"
            "sys_read_opt=0000000000000000\nsys_write_opt=0000000000000000\nsys_write_parallel=0000000000000000\n"
            "flags=00000004\ninterval=1\n")
    assert f"Contract => 0x{typegen.fnv1a32(glow):08X}u;" in text
    assert f'entity.Expect("lantern_glow", 0x{typegen.fnv1a32(glow):08X}u)' in text
    assert "public ref struct LanternGlow : global::Kiln.IGameProgram<LanternGlow>" in text
    # positions are the catalog's (list id, place in the list): what kiln.world's game_slice_slot takes
    assert 'ref _e.ReadAt<global::Kiln.Ecs.Comet>(2, 1, "Comet")' in text
    assert "public readonly bool HasUnlit => _e.HasAt(1, 0);" in text
    assert 'ref _e.WriteAt<global::Kiln.Ecs.Warmth>(4, 1, "Warmth")' in text      # torch_burn: Torch is write 0
    assert "Untyped (no layout in the dump): Torch." in text
    assert "WorldScan" not in text                                                 # all_read: no view


def test_program_slots_validate_component_layout_before_memory_access():
    out = work("program-layout-guard")
    rc, so, se = run("programs", "--catalog", CATALOG, "--dump", DUMP, "--out", out)
    assert rc == 0, se
    text = read(os.path.join(out, "Kiln.Game.Programs.g.cs")).decode()
    # Same-size field moves do not change a program descriptor or sizeof(T).
    # Every raw typed read/write must run the recursive live-layout check first.
    import re
    slots = list(re.finditer(r'return ref _e\.(?:ReadAt|WriteAt)<([^>]+)>', text))
    assert slots, "typed slots bypass the layout guard (expression-bodied accessors)"
    assert len(slots) == len(re.findall(r"_e\.(?:ReadAt|WriteAt)<", text))
    for slot in slots:
        getter = text[text.rfind("get", 0, slot.start()):slot.start()]
        assert f"global::Kiln.Ecs.WhyNot<{slot.group(1)}>()" in getter


def test_the_programs_file_declares_no_type_directly_in_namespace_kiln():
    text = read(os.path.join(EXPECTED, "Kiln.Game.Programs.g.cs")).decode()
    body = text[text.index("namespace Kiln;"):]
    top = [l for l in body.split("\n") if l and not l.startswith((" ", "{", "}", "//", "namespace "))]
    assert top == ["public static partial class Ecs"], top   # only the root class itself, as a partial
    assert "    public static class Programs" in text and "class EcsPrograms" not in text


def test_programs_auto_finds_the_committed_catalog_of_the_dumps_exe():
    out = work("programs-auto-none")
    rc, so, se = run("programs", "--catalog", "auto", "--dump", DUMP, "--out", out)
    assert rc == 0, se
    assert so == "typegen: no program catalog for server 000000000000: no program views\n", so
    text = read(os.path.join(out, "Kiln.Game.Programs.g.cs")).decode()
    assert "public static class Programs" in text and "ref struct" not in text
    server = os.path.join(ROOT, "sigdb", "types", "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2.json")
    out = work("programs-auto-server")
    rc, so, se = run("programs", "--catalog", "auto", "--dump", server, "--out", out)
    assert rc == 0, se
    # 817 programs, 15 with other_write_unser / all_read / all_write (chapter 06a 9.3)
    assert so.startswith("typegen: f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2.json: 802 program views "
                         "(15 programs without one"), so
    text = read(os.path.join(out, "Kiln.Game.Programs.g.cs")).decode()
    assert "public ref struct FuelSetup : global::Kiln.IGameProgram<FuelSetup>" in text
    assert "public static uint Contract => 0xE4713C0Bu;" in text                    # the catalog's fuel_setup
    assert 'public readonly global::Kiln.Attribute32 Fuel => _e.AttributeAt(4, 0, "Fuel");' in text
    assert 'FuelValues => _e.AttributeReadAt(4, 0, "Fuel");' in text
    assert "public readonly ref readonly global::Kiln.Ecs.FuelSetup FuelSetupComponent" in text
    assert 'return ref _e.ReadAt<global::Kiln.Ecs.FuelSetup>(0, 0, "FuelSetup");' in text
    assert "struct NpcBed " not in text                                            # other_write_unser


def programs_refused(name, catalog, *needles, dump=None):
    p = os.path.join(WORK, "cat-" + name + ".json")
    with open(p, "w", encoding="utf-8") as f:
        json.dump(catalog, f)
    out = work("cat-" + name)
    rc, so, se = run("programs", "--catalog", p, "--dump", dump or DUMP, "--out", out)
    assert rc == 1 and se.startswith("typegen: error: "), (rc, se)
    for n in needles:
        assert n in se, f"{n!r} not in {se!r}"
    assert not os.path.exists(out)


def test_programs_refuse_a_catalog_its_check_rejects_or_of_another_exe():
    with open(CATALOG, encoding="utf-8") as f:
        good = json.load(f)
    other = json.loads(json.dumps(good))
    other["exe_sha256"] = "2" * 64
    programs_refused("other-exe", other, "views need both from one exe")
    bad = json.loads(json.dumps(good))
    bad["programs"][0]["contract"] = "0x00000000"
    programs_refused("contract", bad, "lantern_glow: the contract is not FNV-1a-32")
    key = json.loads(json.dumps(good))
    key["programs"][0]["site"] = "0x1000"
    programs_refused("key", key, "the keys are")
    twice = json.loads(json.dumps(good))
    a = json.loads(json.dumps(good["programs"][2]))
    b = json.loads(json.dumps(a))
    a["name"], b["name"] = "a__b", "a_b"
    twice["programs"] = [a, b]
    programs_refused("twice", twice, "name collision", "a_b", "a__b")


# --- the legacy mode ------------------------------------------------------------------------------------------------

# ---- the program catalog (tools/typegen/catalog.py; sigdb/programs/) ----
CATALOG_PY = os.path.join(ROOT, "tools", "typegen", "catalog.py")
CATALOGS = os.path.join(ROOT, "sigdb", "programs")


def catalog_run(*args):
    p = subprocess.run([sys.executable, "-I", CATALOG_PY] + list(args), capture_output=True, text=True)
    return p.returncode, p.stdout, p.stderr


def a_catalog():
    """A made-up catalog of two programs the check accepts (the made-up exe hash is not one of the known builds)."""
    sys.path.insert(0, os.path.dirname(CATALOG_PY))
    import catalog  # noqa: E402
    progs = []
    for name, lists, flags in (("alpha_update", {"read": ["Lantern"], "write": ["Glow", "Wick"]}, 0x10),
                               ("beta_client", {"sys_read": ["g38_test::Registry"], "events_in": ["LitEvent"]}, 0x1)):
        p = {"name": name, "flags": flags, "interval": 1, "update": not flags & 1, "lists": lists,
             "sys_read_opt": "0x0000000000000001", "sys_write_opt": "0x0000000000000000",
             "sys_write_parallel": "0x0000000000000000"}
        p["contract"] = catalog.contract(p)
        progs.append(p)
    return {"comment": "made up", "format": 1, "side": "server", "exe_sha256": "ab" * 32, "programs": progs}


def catalog_refused(name, mutate, needle):
    d = a_catalog()
    mutate(d)
    path = os.path.join(work(name), "server", d["exe_sha256"] + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 1 and needle in so, f"expected a refusal naming {needle!r}, got rc {rc}: {so}{se}"


def test_catalog_the_committed_catalogs_pass_their_check():
    rc, so, se = catalog_run("check")
    assert rc == 0, so + se
    files = sorted(f for _, _, fs in os.walk(CATALOGS) for f in fs)
    assert so.count(": ok") == len(files) >= 2, so
    assert "817 programs, 197 with flag 0x1, 197 with no update" in so, so
    # server 27054986 (d6037fd6...): the lab's directory row on that build, "816 of the game's, 197 of them with no update"
    assert "server/d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605.json: 816 programs, 197 with flag 0x1, " \
           "197 with no update: ok" in so, so


def test_catalog_a_known_build_with_other_counts_than_its_lab_is_refused():
    # the lab's counts of a known build are part of its check: one program fewer than its lab counted is refused
    sha = "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605"
    with open(os.path.join(CATALOGS, "server", sha + ".json"), encoding="utf-8") as f:
        d = json.load(f)
    d["programs"] = [p for p in d["programs"] if p["name"] != "durability_loss"]
    path = os.path.join(work("catalog-27054986-counts"), "server", sha + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 1 and "815 programs, 197 with no update; the lab's directory counted 816 and 197" in so, so + se


def test_catalog_server_27094742_is_checked_against_its_lab():
    # server hotfix 27094742 (3eda8e4e...): 27054986's catalog moved, kiln.world's directory row in lab gu-27094742 read
    # "837 programs (816 of the game's, 197 of them with no update in this world)"; one fewer is refused
    sha = "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956"
    with open(os.path.join(CATALOGS, "server", sha + ".json"), encoding="utf-8") as f:
        d = json.load(f)
    d["programs"] = [p for p in d["programs"] if p["name"] != "durability_loss"]
    path = os.path.join(work("catalog-27094742-counts"), "server", sha + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 1 and "815 programs, 197 with no update; the lab's directory counted 816 and 197" in so, so + se


def test_catalog_server_27235125_is_checked_against_its_lab():
    # server 27235125 (41bef056..., game build 1321983): kiln.world's directory row in lab dev32-s27235125 read
    # "853 programs (817 of the game's, 198 of them with no update in this world)"; one fewer is refused
    sha = "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3"
    with open(os.path.join(CATALOGS, "server", sha + ".json"), encoding="utf-8") as f:
        d = json.load(f)
    d["programs"] = [p for p in d["programs"] if p["name"] != "durability_loss"]
    path = os.path.join(work("catalog-27235125-counts"), "server", sha + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 1 and "816 programs, 198 with no update; the lab's directory counted 817 and 198" in so, so + se


def test_catalog_client_27054636_holds_its_game_builds_programs():
    # client 27054636 (9dc2f50d...) is server 27054986's game build: the 816 programs that server's lab directory counted,
    # every one with an update on a client; one fewer is refused
    sha = "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c"
    rc, so, se = catalog_run("check")
    assert rc == 0 and "client/%s.json: 816 programs, 197 with flag 0x1, 0 with no update: ok" % sha in so, so + se
    with open(os.path.join(CATALOGS, "client", sha + ".json"), encoding="utf-8") as f:
        d = json.load(f)
    d["programs"] = [p for p in d["programs"] if p["name"] != "durability_loss"]
    path = os.path.join(work("catalog-27054636-counts"), "client", sha + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 1 and "815 programs, 0 with no update; the lab's directory counted 816 and 0" in so, so + se


def test_catalog_client_27063612_holds_its_game_builds_programs():
    # client hotfix 27063612 (20f1d447...) is 27054636's code moved: the same 816 programs, every one with an update on a
    # client; one fewer is refused
    sha = "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d"
    rc, so, se = catalog_run("check")
    assert rc == 0 and "client/%s.json: 816 programs, 197 with flag 0x1, 0 with no update: ok" % sha in so, so + se
    with open(os.path.join(CATALOGS, "client", sha + ".json"), encoding="utf-8") as f:
        d = json.load(f)
    d["programs"] = [p for p in d["programs"] if p["name"] != "durability_loss"]
    path = os.path.join(work("catalog-27063612-counts"), "client", sha + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 1 and "815 programs, 0 with no update; the lab's directory counted 816 and 0" in so, so + se


def test_catalog_client_27093864_holds_its_game_builds_programs():
    # client hotfix 27093864 (12360f80...) is 27063612's code moved: the same 816 programs, every one with an update on a
    # client; one fewer is refused
    sha = "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33"
    rc, so, se = catalog_run("check")
    assert rc == 0 and "client/%s.json: 816 programs, 197 with flag 0x1, 0 with no update: ok" % sha in so, so + se
    with open(os.path.join(CATALOGS, "client", sha + ".json"), encoding="utf-8") as f:
        d = json.load(f)
    d["programs"] = [p for p in d["programs"] if p["name"] != "durability_loss"]
    path = os.path.join(work("catalog-27093864-counts"), "client", sha + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 1 and "815 programs, 0 with no update; the lab's directory counted 816 and 0" in so, so + se


def test_catalog_hotfix_9_matches_server_directory_and_client_updates():
    rc, so, se = catalog_run("check")
    assert rc == 0, se
    assert "server/8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427.json: 817 programs, 198 with flag 0x1, 198 with no update: ok" in so, so
    assert "client/189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478.json: 817 programs, 198 with flag 0x1, 0 with no update: ok" in so, so


def test_catalog_client_27234833_holds_its_game_builds_programs():
    # client 27234833 (598f0973..., game build 1321983) is server 27235125's game build: the 817 programs that server's
    # lab directory counted, every one with an update on a client; one fewer is refused
    sha = "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6"
    rc, so, se = catalog_run("check")
    assert rc == 0 and "client/%s.json: 817 programs, 198 with flag 0x1, 0 with no update: ok" % sha in so, so + se
    with open(os.path.join(CATALOGS, "client", sha + ".json"), encoding="utf-8") as f:
        d = json.load(f)
    d["programs"] = [p for p in d["programs"] if p["name"] != "durability_loss"]
    path = os.path.join(work("catalog-27234833-counts"), "client", sha + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 1 and "816 programs, 0 with no update; the lab's directory counted 817 and 0" in so, so + se


def test_catalog_a_made_up_catalog_passes():
    d = a_catalog()
    path = os.path.join(work("catalog-good"), "server", d["exe_sha256"] + ".json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(d, indent=1) + "\n")
    rc, so, se = catalog_run("check", path)
    assert rc == 0, so + se


def test_catalog_refuses_an_address_or_any_other_key():
    catalog_refused("catalog-site", lambda d: d["programs"][0].update(site="0x2464c5"), "the keys are")
    catalog_refused("catalog-top", lambda d: d.update(image_base="0x140000000"), "the keys are")


def test_catalog_refuses_a_wrong_contract():
    catalog_refused("catalog-contract", lambda d: d["programs"][0]["lists"]["write"].reverse(), "contract")


def test_catalog_refuses_a_value_that_is_not_a_name():
    catalog_refused("catalog-name", lambda d: d["programs"][0]["lists"]["read"].append("0x1363970"), "a non-empty list of names")
    catalog_refused("catalog-list", lambda d: d["programs"][0]["lists"].update(defaults=["Glow"]), "21 lists")


def test_catalog_contract_text_is_the_chapter_s():
    sys.path.insert(0, os.path.dirname(CATALOG_PY))
    import catalog  # noqa: E402
    p = a_catalog()["programs"][0]
    text = catalog.contract_text(p)
    assert text.startswith("tpl=\ntpl_opt=\nread=Lantern\nread_opt=\nwrite=Glow,Wick\n"), text
    assert text.endswith("sys_read_opt=0000000000000001\nsys_write_opt=0000000000000000\n"
                         "sys_write_parallel=0000000000000000\nflags=00000010\ninterval=1\n"), text
    assert text.count("\n") == 21 + 5 and catalog.fnv1a32("a") == 0xE40C292C


def test_legacy_mode_on_the_old_dump_is_generated_cs():
    out = os.path.join(work("legacy"), "Generated.cs")
    os.makedirs(os.path.dirname(out))
    rc, so, se = run(OLD_DUMP, out)
    assert rc == 0, se
    a, b = read(out).split(b"\n"), read(GENERATED_CS).split(b"\n")
    assert a[2].startswith(b"// Source: ") and b[2].startswith(b"// Source: ")
    del a[2], b[2]
    assert a == b, "the legacy output differs from managed/Kiln.Game/Generated.cs"


def test_legacy_mode_needs_two_arguments():
    rc, so, se = run(OLD_DUMP)
    assert rc == 2 and "typegen.py" in so


# --- per-build alias tables (tools/typegen/aliases.py, sigdb/typealias; docs/kiln/typegen.md §7) ---------------------
# A made-up pair: the reference build (exe ...0a) has the component Drop {itemId, item, level, rarity, amount}, the tag
# component Gone and the enum Mode {A, B, C}; the new build (exe ...0b) moved Drop's per-entity item into
# DynamicRuntimeDrop {data: DropData}, keeps a template-only Drop of 20 bytes, removed Gone and inserted Mode.New at 1.

REF_SHA, NEW_SHA = "0" * 63 + "a", "0" * 63 + "b"


def _t(qn, kind, size, align, **kw):
    t = {"name": typegen.qname_tail(qn), "qualifiedName": qn, "hash": f"0x{typegen.fnv1a32(qn):08X}", "kind": kind,
         "size": size, "align": align}
    t.update(kw)
    return t


def _prims():
    return [_t("keen::uint8", 2, 1, 1), _t("keen::uint16", 4, 2, 2), _t("keen::uint32", 6, 4, 4),
            _t("keen::Guid", 29, 16, 4), _t("keen::HashKey32", 18, 4, 4, fields=[{"name": "value", "offset": 0, "type": "keen::uint32"}]),
            _t("keen::ItemKey", 17, 4, 4, inner="keen::HashKey32"), _t("keen::ecs::Component", 18, 1, 1, fields=[]),
            _t("keen::Rarity", 12, 1, 1, inner="keen::uint8", values=[{"name": "Common", "value": 0}, {"name": "Rare", "value": 1}])]


def alias_dumps():
    ref = {"schema": 2, "side": "server", "exe_sha256": REF_SHA, "events": [],
           "components": ["keen::ecs::Component", "keen::ecs::Drop", "keen::ecs::Gone"],
           "types": _prims() + [
               _t("keen::Mode", 12, 1, 1, inner="keen::uint8", values=[{"name": "A", "value": 0}, {"name": "B", "value": 1}, {"name": "C", "value": 2}]),
               _t("keen::ecs::Gone", 18, 1, 1, inner="keen::ecs::Component", fields=[]),
               _t("keen::ecs::Holder", 18, 4, 4, fields=[{"name": "mode", "offset": 0, "type": "keen::Mode"}]),
               _t("keen::ecs::Drop", 18, 28, 4, inner="keen::ecs::Component", fields=[
                   {"name": "itemId", "offset": 0, "type": "keen::ItemKey"}, {"name": "item", "offset": 4, "type": "keen::Guid"},
                   {"name": "level", "offset": 20, "type": "keen::uint32"}, {"name": "rarity", "offset": 24, "type": "keen::Rarity"},
                   {"name": "amount", "offset": 26, "type": "keen::uint16"}])]}
    new = {"schema": 2, "side": "server", "exe_sha256": NEW_SHA, "events": [],
           "components": ["keen::ecs::Component", "keen::ecs::Drop", "keen::ecs::RuntimeDrop"],
           "types": _prims() + [
               _t("keen::Mode", 12, 1, 1, inner="keen::uint8", values=[{"name": "A", "value": 0}, {"name": "New", "value": 1}, {"name": "B", "value": 2}, {"name": "C", "value": 3}]),
               _t("keen::ecs::Holder", 18, 4, 4, fields=[{"name": "mode", "offset": 0, "type": "keen::Mode"}]),
               _t("keen::ecs::Drop", 18, 20, 4, inner="keen::ecs::Component", fields=[
                   {"name": "item", "offset": 0, "type": "keen::Guid"}, {"name": "level", "offset": 16, "type": "keen::uint8"},
                   {"name": "rarity", "offset": 17, "type": "keen::Rarity"}, {"name": "amount", "offset": 18, "type": "keen::uint16"}]),
               _t("keen::ecs::DropData", 18, 8, 4, fields=[
                   {"name": "itemId", "offset": 0, "type": "keen::ItemKey"}, {"name": "level", "offset": 4, "type": "keen::uint8"},
                   {"name": "rarity", "offset": 5, "type": "keen::Rarity"}, {"name": "amount", "offset": 6, "type": "keen::uint16"}]),
               _t("keen::ecs::RuntimeDrop", 18, 8, 4, inner="keen::ecs::Component", fields=[{"name": "data", "offset": 0, "type": "keen::ecs::DropData"}])]}
    for d in (ref, new):
        d["types"].sort(key=lambda t: t["qualifiedName"])
    return ref, new


def alias_table():
    return {"schema": 1, "side": "server", "exe_sha256": NEW_SHA, "from": REF_SHA,
            "storage": [_t("keen::ecs::DynamicRuntimeDrop", 18, 8, 4, fields=[{"name": "data", "offset": 0, "type": "keen::ecs::DropData"}])],
            "types": {
                "keen::ecs::Drop": {"as": "keen::ecs::DynamicRuntimeDrop", "why": "the per-entity item moved to DynamicRuntimeDrop.data",
                                    "fields": {"itemId": "data.itemId", "rarity": "data.rarity", "amount": "data.amount"},
                                    "refused": {"item": "template data on this build", "level": "one byte now (data.level)"}},
                "keen::ecs::Gone": {"refused": "removed by the game; nothing replaces it"},
                "keen::Mode": {"refused": {"*": "renumbered: New was inserted at 1"}}}}


def alias_models(table=None, name="aliases"):
    """(build model, reference model, path of the table) for the made-up pair, the table written into WORK."""
    import aliases
    ref, new = alias_dumps()
    rp, np_ = write_dump(name + "-ref", ref), write_dump(name + "-new", new)
    rm, m = typegen.Model(typegen.load_dump(rp), "Ecs"), typegen.Model(typegen.load_dump(np_), "Ecs")
    p = os.path.join(WORK, name + "-table.json")
    with open(p, "w", encoding="utf-8", newline="\n") as f:
        json.dump(alias_table() if table is None else table, f, indent=1)
    return m, rm, p, aliases


def test_aliases_the_made_up_table_passes_and_covers_the_inventory():
    m, rm, p, aliases = alias_models()
    a = aliases.load(p, m, rm)
    rows = aliases.inventory(rm, m)
    kinds = sorted({r[0] for r in rows})
    assert kinds == ["member-gone", "member-retyped", "type-gone", "value-changed"], rows
    assert aliases.coverage(a) == [], aliases.coverage(a)
    assert a.entries["keen::ecs::Drop"].fields == {"itemId": ("data.itemId", 0, "keen::ItemKey"),
                                                  "rarity": ("data.rarity", 5, "keen::Rarity"),
                                                  "amount": ("data.amount", 6, "keen::uint16")}


def alias_refused(name, mutate, needle):
    import aliases
    t = alias_table()
    mutate(t)
    m, rm, p, _ = alias_models(t, "aliases-" + name)
    try:
        aliases.load(p, m, rm)
    except typegen.GenError as e:
        assert needle in str(e), f"{name}: {e}"
        return
    raise AssertionError(f"{name}: the table was accepted")


def test_aliases_refuse_a_path_a_kind_or_a_storage_that_does_not_hold():
    alias_refused("path", lambda t: t["types"]["keen::ecs::Drop"]["fields"].update(itemId="data.nope"), "has no field nope")
    def level(t):
        e = t["types"]["keen::ecs::Drop"]
        e["refused"].pop("level")
        e["fields"]["level"] = "data.level"
    alias_refused("kind", level, "not the same kind and bytes")
    alias_refused("account", lambda t: t["types"]["keen::ecs::Drop"]["refused"].pop("item"), "neither aliased nor refused")
    alias_refused("hash", lambda t: t["storage"][0].update(hash="0x00000001"), "is not FNV-1a-32")
    alias_refused("exe", lambda t: t.update(exe_sha256="0" * 63 + "c"), "is the table of server")
    alias_refused("member", lambda t: t["types"]["keen::ecs::Gone"].update(refused={"nope": "x"}), "has no field, method or value nope")
    alias_refused("tab", lambda t: t["types"]["keen::ecs::Gone"].update(refused="two\tparts"), "one non-empty line")
    alias_refused("key", lambda t: t["types"]["keen::ecs::Gone"].update(note="x"), "key outside an entry")
    alias_refused("storage-in-dump", lambda t: t["storage"][0].update(qualifiedName="keen::ecs::RuntimeDrop", name="RuntimeDrop",
                  hash=f"0x{typegen.fnv1a32('keen::ecs::RuntimeDrop'):08X}"), "is in the dump already")


def test_aliases_refuse_a_noninteger_storage_kind():
    # Python considers 18.0 == 18, but types_text would emit "18.0", which GeneratedTypes.Parse cannot read.
    alias_refused("storage-float-kind", lambda t: t["storage"][0].update(kind=18.0), "a storage type is a struct (18)")


def test_aliases_refuse_a_boolean_storage_alignment():
    alias_refused("storage-bool-align", lambda t: t["storage"][0].update(align=True), "size or align out of range")


def test_aliases_refuse_duplicate_storage_field_names():
    def duplicate(t):
        s = t["storage"][0]
        s["size"] = 16
        s["fields"].append({"name": "data", "offset": 8, "type": "keen::ecs::DropData"})
    alias_refused("storage-duplicate-field", duplicate, "field data appears twice")


def test_aliases_a_fallback_reads_the_template_where_the_game_does():
    import aliases
    t = alias_table()
    t["types"]["keen::ecs::Drop"]["fallback"] = {"template": "keen::ecs::RuntimeDrop", "when": "data.itemId"}
    m, rm, p, _ = alias_models(t, "aliases-fallback")
    a = aliases.load(p, m, rm)
    assert a.entries["keen::ecs::Drop"].fallback == ("keen::ecs::RuntimeDrop", "RuntimeDrop", "data.itemId", 0, 4)
    plain = aliases.load(alias_models(None, "aliases-fallback-plain")[2], m, rm)
    assert a.compat_layout(a.entries["keen::ecs::Drop"]) != plain.compat_layout(plain.entries["keen::ecs::Drop"])
    m.aliases = a
    types_cs = m.emit()[0]
    assert 'into[typeof(Ecs.Drop)] = new("RuntimeDrop", "keen::ecs::RuntimeDrop", 0, 4);' in types_cs, types_cs[-600:]
    assert "internal static partial class EcsAliases" in types_cs
    m.aliases = plain
    assert "EcsAliases" not in m.emit()[0], "no fallback, no EcsAliases part"
    def holder(t):
        t["types"]["keen::ecs::Drop"]["fallback"] = {"template": "keen::ecs::Holder", "when": "data.itemId"}
    alias_refused("fallback-layout", holder, "is not laid out as keen::ecs::DynamicRuntimeDrop")
    def when(t):
        t["types"]["keen::ecs::Drop"]["fallback"] = {"template": "keen::ecs::RuntimeDrop", "when": "data.nope"}
    alias_refused("fallback-when", when, "has no field nope")
    def lone(t):
        t["types"]["keen::ecs::Gone"]["fallback"] = {"template": "keen::ecs::RuntimeDrop", "when": "data.itemId"}
    alias_refused("fallback-alone", lone, "belong to an alias")


def test_aliases_coverage_names_what_the_table_leaves_out():
    import aliases
    t = alias_table()
    del t["types"]["keen::ecs::Gone"]
    m, rm, p, _ = alias_models(t, "aliases-gap")
    gaps = aliases.coverage(aliases.load(p, m, rm))
    assert [(k, q) for k, q, _, _ in gaps] == [("type-gone", "keen::ecs::Gone")], gaps


def test_aliases_draft_refuses_every_row_and_keeps_a_reviewed_entry():
    import aliases
    m, rm, p, _ = alias_models(None, "aliases-draft")
    d = aliases.draft(rm, m, keep=p)
    assert d["types"]["keen::ecs::Drop"]["fields"]["itemId"] == "data.itemId"
    assert d["types"]["keen::ecs::Gone"]["refused"] == "removed by the game; nothing replaces it"
    fresh = aliases.draft(rm, m)
    assert fresh["types"]["keen::ecs::Gone"]["refused"].startswith(aliases.DRAFT)
    assert fresh["types"]["keen::Mode"]["refused"]["B"].startswith(aliases.DRAFT)


def test_generate_with_an_alias_table_emits_the_old_struct_over_the_storage():
    import aliases
    m, rm, p, _ = alias_models(None, "aliases-gen")
    m.aliases = aliases.load(p, m, rm)
    types_cs, _, table, types = m.emit()
    rows = [l.split("\t") for l in table.split("\n")[2:] if l]
    drop = next(r for r in rows if r[0] == "S" and r[1] == "Kiln.Ecs+Drop")
    assert drop[3:] == ["keen::ecs::DynamicRuntimeDrop", "8", "component", "itemId@0:Ecs.HashKey32",
                        "rarity@5:Ecs.Rarity", "amount@6:ushort"], drop
    assert drop[2] != f"{rm.layout('keen::ecs::Drop'):016x}"
    refusals = sorted((r[1], r[2], r[3]) for r in rows if r[0] == "R")
    assert refusals == [("Kiln.Ecs+Drop", "item", "template data on this build"),
                        ("Kiln.Ecs+Drop", "level", "one byte now (data.level)"),
                        ("Kiln.Ecs+Gone", "-", "removed by the game; nothing replaces it"),
                        ("Kiln.Ecs+Mode", "*", "renumbered: New was inserted at 1")], refusals
    header = table.split("\n")[1].split("\t")
    assert f"types={sum(1 for r in rows if r[0] != 'R')}" in header and "refusals=4" in header and f"aliases={REF_SHA}" in header
    assert 'public static readonly string Name = "DynamicRuntimeDrop";' in types_cs
    assert "public partial struct Drop : IGameComponent<Drop>" in types_cs
    assert "[FieldOffset(5)] public Ecs.Rarity rarity;" in types_cs
    assert "public byte level;" not in types_cs.split("partial struct Drop ")[1].split("    }\n")[0]
    assert "keen::ecs::DynamicRuntimeDrop\t18\t8\t" in types, "the storage type is in Kiln.Game.types for the first-use check"
    # the build's own 20-byte Drop is gone from the C# (its name is the old shape's now), the rest is there
    assert types_cs.count("partial struct Drop ") == 1 and "partial struct RuntimeDrop " in types_cs


def test_generate_without_a_table_does_not_change_its_output():
    m, rm, p, _ = alias_models(None, "aliases-none")
    a = m.emit()
    m2 = typegen.Model(typegen.load_dump(os.path.join(WORK, "aliases-none-new.json")), "Ecs")
    assert m2.emit() == a and "\nR\t" not in a[2]


def test_aliases_the_committed_tables_pass_the_strict_check():
    import aliases
    tables = aliases.committed()
    names = {os.path.basename(os.path.dirname(t)) + "/" + os.path.basename(t)[:8] for t in tables}
    # every verified build whose layouts differ from the SDK's reference dump has one (server 27054986, clients
    # 27054636, 27063612 and 27093864; server 27094742)
    assert {"server/d6037fd6", "server/3eda8e4e", "client/9dc2f50d", "client/20f1d447", "client/12360f80"} <= names, names
    probs = [p for t in tables for p in aliases.check_file(t, strict=True)]
    assert probs == [], "\n".join(probs)


def test_generate_auto_applies_the_committed_table_of_27054986():
    out = work("aliases-27054986")
    dump = os.path.join(ROOT, "sigdb", "types", "server", "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605.json")
    rc, so, se = run("generate", "--dump", dump, "--out", out, "--no-legacy", "--aliases", "auto")
    assert rc == 0, se
    table = open(os.path.join(out, "Kiln.Game.layouts"), encoding="utf-8").read()
    line = next(l for l in table.split("\n") if l.startswith("S\tKiln.Ecs+PickupItem\t")).split("\t")
    assert line[3:] == ["keen::ecs::DynamicRuntimePickupItem", "8", "component", "itemId@0:Ecs.HashKey32",
                        "rarity@5:Ecs.ItemRarity", "pickupAmount@6:ushort"], line
    for member in ("item", "level"):
        assert any(l.startswith(f"R\tKiln.Ecs+PickupItem\t{member}\t") for l in table.split("\n")), member
    assert "aliases" in so, so
    # a template pickup holds item id 0 in its own DynamicRuntimePickupItem (lab dev32-tcompat-probe): the read takes the
    # template's RuntimePickupItem then, as the game's pickup helper does (docs/re/gameplay.md)
    cs = open(os.path.join(out, "Kiln.Game.Ecs.g.cs"), encoding="utf-8").read()
    assert 'into[typeof(Ecs.PickupItem)] = new("RuntimePickupItem", "keen::ecs::RuntimePickupItem", 0, 4);' in cs


# --- verified-build inventory failures must not publish a partial set of variants ------------------------------------

def build_game_case(name, corrupt=None, verified=True):
    repo = work("build-game-" + name)
    script = os.path.join(repo, "tools", "typegen", "build-game.sh")
    os.makedirs(os.path.dirname(script))
    shutil.copyfile(os.path.join(ROOT, "tools", "typegen", "build-game.sh"), script)
    for digit in "01":
        sha = digit * 64
        for kind in ("types", "builds"):
            path = os.path.join(repo, "sigdb", kind, "server", sha + ".json")
            os.makedirs(os.path.dirname(path), exist_ok=True)
            data = {"schema": 2, "side": "server", "exe_sha256": sha} if kind == "types" else {"verified": verified}
            with open(path, "w", encoding="utf-8") as f:
                f.write("{" if digit == "1" and kind == corrupt else json.dumps(data))
    host = os.path.join(repo, "host")
    previous = os.path.join(host, "game", "previous")
    os.makedirs(previous)
    with open(os.path.join(previous, "Kiln.Game.dll"), "wb") as f:
        f.write(b"previous variant")
    # No managed build: the stub records whether inventory errors reached the build/publish stage at all.
    bin_dir = os.path.join(repo, "bin")
    os.makedirs(bin_dir)
    dotnet = os.path.join(bin_dir, "dotnet")
    with open(dotnet, "w", encoding="utf-8", newline="\n") as f:
        f.write('''#!/usr/bin/env bash
set -eu
printf 'build\\n' >> "$KILN_OUT/invocations"
for a in "$@"; do
  case $a in -p:KilnGameVariant=*) variant=${a#*=} ;; esac
done
dir=$KILN_OUT/dotnet/bin/Kiln.Game/release_$variant
mkdir -p "$dir"
printf 'test assembly' > "$dir/Kiln.Game.dll"
''')
    os.chmod(dotnet, 0o755)
    out = os.path.join(repo, "build")
    env = dict(os.environ, KILN_OUT=out, PATH=bin_dir + os.pathsep + os.environ["PATH"])
    result = subprocess.run(["bash", script, host], capture_output=True, text=True, env=env)
    return result, host, out


def inventory_refused(kind):
    p, host, out = build_game_case("bad-" + kind, corrupt=kind)
    assert p.returncode != 0, f"build-game accepted an unreadable {kind} file and published a partial set: {p.stdout}"
    assert "JSONDecodeError" in p.stderr, p.stderr
    assert read(os.path.join(host, "game", "previous", "Kiln.Game.dll")) == b"previous variant"
    assert not os.path.exists(os.path.join(out, "invocations")), "started builds with an incomplete inventory"


def test_build_game_refuses_an_unreadable_dump_after_a_valid_build():
    inventory_refused("types")


def test_build_game_refuses_an_unreadable_build_record_after_a_valid_build():
    inventory_refused("builds")


def test_build_game_publishes_the_complete_verified_inventory():
    p, host, out = build_game_case("valid")
    assert p.returncode == 0, p.stdout + p.stderr
    assert sorted(os.listdir(os.path.join(host, "game"))) == ["server-" + d * 12 for d in "01"]
    for digit in "01":
        assert read(os.path.join(host, "game", "server-" + digit * 12, "Kiln.Game.dll")) == b"test assembly"
    assert read(os.path.join(out, "invocations")) == b"build\nbuild\n"


def test_build_game_refuses_an_empty_verified_inventory_without_replacing_variants():
    p, host, out = build_game_case("unverified", verified=False)
    assert p.returncode != 0 and "no verified schema-2 dump" in p.stderr, p.stdout + p.stderr
    assert read(os.path.join(host, "game", "previous", "Kiln.Game.dll")) == b"previous variant"
    assert not os.path.exists(os.path.join(out, "invocations"))


def main():
    global WORK
    args = sys.argv[1:]
    bless = "--bless" in args
    if "--work" in args:
        WORK = os.path.abspath(args[args.index("--work") + 1])
    elif os.environ.get("KILN_OUT"):
        WORK = os.path.join(os.environ["KILN_OUT"], "typegen-tests")
    else:
        WORK = tempfile.mkdtemp(prefix="typegen-tests-")
    os.makedirs(WORK, exist_ok=True)
    if bless:
        out = work("bless")
        rc, so, se = run("generate", "--dump", DUMP, "--out", out, "--no-legacy")
        if rc != 0:
            print(se, end="")
            return 1
        os.makedirs(EXPECTED, exist_ok=True)
        for n in OUTPUTS:
            shutil.copyfile(os.path.join(out, n), os.path.join(EXPECTED, n))
        with open(os.path.join(EXPECTED, "summary.txt"), "w", encoding="utf-8", newline="\n") as f:
            f.write(so)
        rc, so, se = run("programs", "--catalog", os.path.join(FIX, "programs.json"), "--dump", DUMP, "--out", out)
        if rc != 0:
            print(se, end="")
            return 1
        shutil.copyfile(os.path.join(out, "Kiln.Game.Programs.g.cs"), os.path.join(EXPECTED, "Kiln.Game.Programs.g.cs"))
        print(f"blessed {EXPECTED}")
    tests = [v for k, v in sorted(globals().items()) if k.startswith("test_")]
    tests.sort(key=lambda f: f.__code__.co_firstlineno)
    for t in tests:
        case(t)
    print(f"{len(tests) - len(failures)} passed, {len(failures)} failed (work: {WORK})")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
