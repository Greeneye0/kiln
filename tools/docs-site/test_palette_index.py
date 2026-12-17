#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""palette_index.py: frostdev.io's command palette index (types with their declarations, members, guide pages), the members'
declarations and summaries, and the Kiln AI chat's corpus.

  python3 -I tools/docs-site/test_palette_index.py
"""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

HERE = Path(__file__).resolve().parent


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


palette = load("palette_index", "palette_index.py")


def item(uid, kind, parent=None, name=None, overload=None, assembly="Kiln.Build", cid=None, syntax=None, namespace="Kiln"):
    lines = [f"- uid: {uid}", f"  commentId: {cid or ('T:' if parent is None else 'M:') + uid}", f"  name: {name or uid.rsplit('.', 1)[-1]}",
             f"  type: {kind}", "  assemblies:", f"  - {assembly}", f"  namespace: {namespace}"]
    if parent:
        lines.append(f"  parent: {parent}")
    if overload:
        lines.append(f"  overload: {overload}")
    if syntax:
        lines += ["  syntax:", *syntax]
    return "\n".join(lines) + "\n"


FOLDED = ["    content: >-", "      [ServerOnly]", "", "      public static class Build", "    content.vb: >-", "      <ServerOnly>", "",
          "      Public Module Build"]
METHOD = ["    content: >-", "      [TickThreadOnly]", "", '      [RequiresCapability("build.block_info")]', "",
          "      public static BlockQueryResult BlockAt(WorldPosition position)", "    parameters:", "    - id: position"]
FIELD = ['    content: public const string Grid = "build.grid"', "    return:", "      type: System.String"]


class Declarations(unittest.TestCase):
    def test_the_declaration_drops_attributes_and_the_access_modifier(self):
        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp) / "Kiln.Build.yml"
            f.write_text("items:\n" + item("Kiln.Build", "Class", syntax=FOLDED)
                         + item("Kiln.Build.BlockAt(Kiln.WorldPosition)", "Method", "Kiln.Build", syntax=METHOD)
                         + item("Kiln.Build.Grid", "Field", "Kiln.Build", syntax=FIELD)
                         + item("Kiln.Build.Quoted", "Property", "Kiln.Build", syntax=["    content: 'public string Quoted { get; }'"]))
            d = palette.declarations(f)
        self.assertEqual(d["Kiln.Build"], "static class Build")
        self.assertEqual(d["Kiln.Build.BlockAt(Kiln.WorldPosition)"], "static BlockQueryResult BlockAt(WorldPosition position)")
        self.assertEqual(d["Kiln.Build.Grid"], 'const string Grid = "build.grid"')
        self.assertEqual(d["Kiln.Build.Quoted"], "string Quoted { get; }")

    def test_a_long_declaration_is_cut(self):
        decl = palette.clean_decl("public record struct Status(" + ", ".join(f"int Field{i}" for i in range(40)) + ")")
        self.assertLessEqual(len(decl), palette.DECL)
        self.assertTrue(decl.endswith("…") and decl.startswith("record struct Status("))

    def test_a_block_at_end_of_file_keeps_its_declaration(self):
        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp) / "Kiln.Build.yml"
            for style, separator in ((">-", "\n\n"), ("|-", "\n")):
                with self.subTest(style=style):
                    f.write_text(f"items:\n- uid: Kiln.Build\n  syntax:\n    content: {style}\n"
                                 f"      [ServerOnly]{separator}      public static class Build")
                    self.assertEqual(palette.declarations(f), {"Kiln.Build": "static class Build"})

    def test_chunk_limit_includes_the_ellipsis_even_for_long_identifiers(self):
        self.assertLessEqual(len(palette.cut("x" * 2000, palette.CHUNK)), palette.CHUNK)
        self.assertEqual(palette.cut("First line\nSecond line", 14), "First line …")

    def test_html_text_keeps_code_in_fences_and_tables_as_rows(self):
        text = palette.html_text('<p>Run  it:\n now</p><pre><code class="lang-sh">kiln build &amp;&amp; kiln deploy\n</code></pre>'
                                 "<table><tr><th>Call</th><th>What</th></tr><tr><td>A</td><td>b</td></tr></table>")
        self.assertIn("Run it: now", text)
        self.assertIn("```sh\nkiln build && kiln deploy\n```", text)
        self.assertIn("Call | What\nA | b", text)


class Build(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        root = Path(self.tmp.name)
        self.api, self.stage, self.site = root / "api", root / "stage", root / "site"
        for p in (self.api / "toc", self.stage, self.site / "api/services", self.site / "modding"):
            p.mkdir(parents=True)
        (self.api / "Kiln.Build.yml").write_text("items:\n" + "".join([
            item("Kiln.Build", "Class", syntax=FOLDED),
            item("Kiln.Build.BlockAt(Kiln.WorldPosition)", "Method", "Kiln.Build", "BlockAt(WorldPosition)", "Kiln.Build.BlockAt*", syntax=METHOD),
            item("Kiln.Build.BlockAt(Kiln.CellPos)", "Method", "Kiln.Build", "BlockAt(CellPos)", "Kiln.Build.BlockAt*",
                 syntax=["    content: public static BlockQueryResult BlockAt(CellPos cell)"]),
            item("Kiln.Build.Grid", "Field", "Kiln.Build", cid="F:Kiln.Build.Grid", syntax=FIELD),
        ]) + "references:\n- uid: System.Object\n")
        (self.stage / "Kiln.Build.xml").write_text(
            "<doc><members>"
            "<member name='T:Kiln.Build'><summary>Changes the world. Side: server only</summary><remarks>Everything runs on the tick.</remarks></member>"
            "<member name='M:Kiln.Build.BlockAt(Kiln.WorldPosition)'><summary>The block at a position.</summary></member>"
            "<member name='F:Kiln.Build.Grid'><summary>The grid capability.</summary></member>"
            "</members></doc>")
        (self.api / "toc/index.json").write_text(json.dumps({"groups": [{"name": "Kiln.Build", "href": "services/Kiln.Build.html", "service": "Build", "summary": "Blocks"}]}))
        page = '<html><head><meta name="kiln:release" content="0.2.0-dev.32.35"></head><body><article class="kiln-prose">'
        (self.site / "index.html").write_text(page + "<h1>Home</h1></article></body></html>")
        (self.site / "api/index.html").write_text(page + '<h1 id="api">API</h1><p>Every assembly.</p></article></body></html>')
        (self.site / "api/services/Kiln.Build.html").write_text(page + '<h1 id="kiln-build">Kiln.Build</h1><p>Blocks and props.</p></article>')
        (self.site / "api/Kiln.Build.html").write_text(page + '<h1 id="Kiln_Build">Class Build</h1></article>')
        (self.site / "api/Kiln.html").write_text(page + '<h1 id="Kiln">Namespace Kiln</h1></article>')
        (self.site / "modding/blocks.html").write_text(
            page + '<h1 id="blocks">Building blocks</h1><p>Say what you mean.</p>'
            '<h2 id="spells">Spells</h2><p>A spell is a block.</p><pre><code class="lang-csharp">Blocks.Define("frostbolt", new SpellBlock());\n</code></pre>'
            '<h2 id="statuses">Statuses</h2><p>A status lasts.</p></article></body></html>')

    def test_the_consumer_combines_namespace_and_type_name_once(self):
        ns = "Kiln.Sigs.Core"
        uid = ns + ".GetComponent.Call"
        (self.site / f"api/{ns}.html").touch()
        (self.api / f"{uid}.yml").write_text("items:\n" + item(
            uid, "Struct", name="GetComponent.Call", assembly="Kiln.Sigs", namespace=ns,
            syntax=["    content: public readonly ref struct GetComponent.Call"]))
        index, _, chunks = palette.build(self.site, self.api, self.stage)
        t = next(t for t in index["t"] if t[1] == uid + ".html")
        self.assertEqual(index["ns"][t[4]], [ns, ns + ".html"])
        self.assertEqual(index["asm"][t[3]], "Kiln.Sigs")
        self.assertEqual(index["ns"][t[4]][0] + "." + t[0], uid)
        self.assertIn([t[0], "api/" + t[1], "type"], [row[:3] for row in chunks])

    def test_generated_program_views_rank_lower_but_retain_their_properties(self):
        uid = "Kiln.Ecs.Programs.ActorAnimation"
        (self.api / f"{uid}.yml").write_text("items:\n" + item(
            uid, "Struct", name="Ecs.Programs.ActorAnimation", assembly="Kiln.Game") + item(
            uid + ".Entity", "Property", uid, "Entity", uid + ".Entity*", assembly="Kiln.Game",
            cid="P:" + uid + ".Entity", syntax=["    content: public readonly EntityId Entity { get; }"]))
        (self.api / "Kiln.Ecs.GameGuid.yml").write_text("items:\n" + item(
            "Kiln.Ecs.GameGuid", "Struct", name="Ecs.GameGuid", assembly="Kiln.Game"))
        (self.stage / "Kiln.Game.xml").write_text(
            f'<doc><members><member name="T:{uid}"><summary>Program <c>actor_animation</c>.</summary></member>'
            f'<member name="P:{uid}.Entity"><summary>The entity.</summary></member>'
            '<member name="T:Kiln.Ecs.GameGuid"><summary>A game guid.</summary></member></members></doc>')
        index, details, chunks = palette.build(self.site, self.api, self.stage)
        ti = next(i for i, t in enumerate(index["t"]) if t[1] == uid + ".html")
        self.assertEqual(index["t"][ti][7], 1)
        self.assertEqual(next(t[7] for t in index["t"] if t[0] == "Ecs.GameGuid"), 0)
        mi = index["m"].index([ti, "Entity", "p", "", 1])
        self.assertEqual(details[mi], ["readonly EntityId Entity { get; }", "The entity."])
        self.assertIn(details[mi][0], chunks[ti][4])

    def test_the_index_the_members_and_the_corpus(self):
        index, details, chunks = palette.build(self.site, self.api, self.stage)
        on_disk = json.loads((self.site / "palette-index.json").read_text())
        self.assertEqual(on_disk, json.loads(json.dumps(index)))
        self.assertEqual(index["release"], "0.2.0-dev.32.35")
        self.assertEqual(index["ns"], [["Kiln", "Kiln.html"]])
        self.assertEqual(index["t"], [["Build", "Kiln.Build.html", "c", 0, 0, "static class Build", "Changes the world.", 0]])
        # the members as search_index.py has them (overloads merged), without their declaration and summary...
        self.assertEqual(index["m"], [[0, "BlockAt", "m", "", 2], [0, "Grid", "f", "=", 1]])
        # ...which come in palette-members.json, in the same order
        members = json.loads((self.site / "palette-members.json").read_text())
        self.assertEqual(members, {"v": 1, "n": 2, "m": [["static BlockQueryResult BlockAt(WorldPosition position)", "The block at a position."],
                                                       ['const string Grid = "build.grid"', "The grid capability."]]})
        self.assertEqual(details, members["m"])
        self.assertIn(["Spells", "modding/blocks.html#spells", "h", "Building blocks", "A spell is a block."], index["g"])
        corpus = json.loads((self.site / "palette-corpus.json").read_text())
        self.assertEqual(corpus["chunks"], json.loads(json.dumps(chunks)))
        by_href = {c[1]: c for c in chunks}
        build = by_href["api/Kiln.Build.html"]
        self.assertEqual(build[:4], ["Build", "api/Kiln.Build.html", "type", "Kiln.Build"])
        self.assertIn("static class Build", build[4])
        self.assertIn("Everything runs on the tick.", build[4])
        self.assertIn("static BlockQueryResult BlockAt(WorldPosition position) (2 overloads) — The block at a position.", build[4])
        spells = by_href["modding/blocks.html#spells"]
        self.assertEqual(spells[2:4], ["guide", "Building blocks"])
        self.assertIn('```csharp\nBlocks.Define("frostbolt", new SpellBlock());\n```', spells[4])
        self.assertNotIn("A status lasts", spells[4])
        self.assertEqual(by_href["modding/blocks.html"][4], "Say what you mean.")
        self.assertEqual(by_href["api/services/Kiln.Build.html"][2], "service")


if __name__ == "__main__":
    unittest.main()
