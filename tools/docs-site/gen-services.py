#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Writes tools/docs-site/services.json, the facts behind the API reference's service pages, from the repository.

  python3 -I tools/docs-site/gen-services.py [--check] [<repository>]      (default: the repository this file is in)

One entry per assembly of the reference (Kiln.Api, Kiln.Game, Kiln.Testing, Kiln.TestKit and every managed/services/*):
  assembly      Kiln.Build
  name          its KilnServices name (`<KilnServices>Build</KilnServices>` in a mod's project), null for Kiln.Api and Kiln.TestKit
  summary       one sentence, from the first comment of the assembly's .csproj; kept as it stands in services.json, so it can be
                reworded by hand (a new assembly gets the one from its project file)
  start         optional, written by hand and kept: the type names a modder starts with (services.py lists them first on the
                service page, "Start with"); not written for an assembly without one
  guides        repository paths of its guide pages: docs/kiln/services/<name>.md and docs/kiln/modding/<name>.md when they exist,
                and the ones GUIDES below names
  capabilities  [{name, members}]: the capabilities its members need ([RequiresCapability] in its sources, a constant resolved
                to its string), with how many members name each
  samples       the folders of mods/samples whose project uses the service (<KilnServices>, or a <ProjectReference> to it)
tools/docs-site/services.py reads the file when it builds the site's service pages. --check prints what differs from the checked-in
file and exits 1 (test_services.py runs it, so a new service or sample cannot go in without regenerating).
Only git-tracked files count (stage-guide.py's list; KILN_DOCS_TRACKED names the files of an export). Standard library only.
"""
import argparse
import importlib.util
import json
from pathlib import Path
import re
import sys

HERE = Path(__file__).resolve().parent
CORE = [("Kiln.Api", None, "managed/Kiln.Api"), ("Kiln.Game", "Game", "managed/Kiln.Game"),
        ("Kiln.Testing", "Testing", "managed/Kiln.Testing"), ("Kiln.TestKit", None, "managed/Kiln.TestKit")]
# guide pages that are not named like the service: assembly -> repository paths
GUIDES = {
    "Kiln.Abilities": ["docs/kiln/services/special-ability.md", "docs/kiln/services/gems.md",
        "docs/kiln/modding/spell-events.md", "docs/kiln/modding/impact.md"],
    "Kiln.Api": ["docs/kiln/modding/contract.md", "docs/kiln/modding/lifecycle.md", "docs/kiln/modding/README.md",
        "docs/kiln/modding/tasks.md", "docs/kiln/services/caps.md", "docs/kiln/modding/community-libraries.md"],
    "Kiln.Blocks": ["docs/kiln/modding/blocks.md", "docs/kiln/modding/npc-dialogue.md",
        "docs/kiln/services/npc-speech.md", "docs/kiln/modding/item-blocks.md", "docs/kiln/modding/world-blocks.md",
        "docs/kiln/modding/npc-blocks.md", "docs/kiln/modding/spells.md", "docs/kiln/modding/affixes.md",
        "docs/kiln/modding/ui-blocks.md", "docs/kiln/services/stations.md", "docs/kiln/services/loot-chests.md",
        "docs/kiln/services/places.md", "docs/kiln/services/routines.md", "docs/kiln/services/notices.md",
        "docs/kiln/services/server-ui.md"],
    "Kiln.Client": ["docs/kiln/modding/client-hooks.md", "docs/kiln/services/client-building-input.md",
        "docs/kiln/services/client-crosshair.md", "docs/kiln/services/client-game-input.md",
        "docs/kiln/modding/game-input.md"],
    "Kiln.Combat": ["docs/kiln/services/attributes.md", "docs/kiln/services/creature-attack-speed.md"],
    "Kiln.Content": ["docs/kiln/modding/gear-rules.md", "docs/kiln/modding/data-packs.md"],
    "Kiln.CreatureControl": ["docs/kiln/services/creature-control.md", "docs/kiln/modding/controlled-creatures.md"],
    "Kiln.Creatures": ["docs/kiln/services/animals.md", "docs/kiln/services/villager-combat.md",
        "docs/kiln/services/villager-bodies.md", "docs/kiln/modding/ranged-villagers.md",
        "docs/kiln/modding/villager-walk-and-travel.md", "docs/kiln/modding/creature-attachments.md"],
    "Kiln.Eml": ["docs/kiln/services/eml-archive.md", "docs/kiln/services/eml-startup.md",
        "docs/kiln/services/eml-values.md"],
    "Kiln.Game": ["docs/kiln/typegen.md"],
    "Kiln.Gameplay": ["docs/kiln/services/gameplay-hammer.md", "docs/kiln/services/ride-seats.md",
        "docs/kiln/modding/offers.md"],
    "Kiln.Items": ["docs/kiln/modding/item-costs.md", "docs/kiln/services/item-costs.md",
        "docs/kiln/modding/inventory.md", "docs/kiln/services/player-storage.md"],
    "Kiln.Map": ["docs/kiln/services/map-views-and-pan.md"],
    "Kiln.Markers": ["docs/kiln/services/pins.md"],
    "Kiln.ModValues": ["docs/kiln/services/mod-values.md"],
    "Kiln.Network": ["docs/kiln/services/net-steam-messages.md"],
    "Kiln.PlayerAnim": ["docs/kiln/services/playeranim.md", "docs/kiln/modding/player-states.md",
        "docs/kiln/modding/animations.md"],
    "Kiln.Players": ["docs/kiln/services/player-state.md", "docs/kiln/services/progression.md"],
    "Kiln.Quests": ["docs/kiln/services/knowledge.md", "docs/kiln/services/world-progress.md",
        "docs/kiln/services/survivors.md"],
    "Kiln.Rules": ["docs/kiln/services/rule-zones.md", "docs/kiln/services/air-currents.md"],
    "Kiln.Saves": ["docs/kiln/services/character-data.md", "docs/kiln/services/server-characters.md"],
    "Kiln.Sigs": ["docs/kiln/services/hooks.md"],
    "Kiln.Terrain": ["docs/kiln/modding/terrain-tiles.md"],
    "Kiln.TestKit": ["docs/kiln/modding/unit-tests.md"],
    "Kiln.Testing": ["docs/kiln/modding/testing.md"],
    "Kiln.Ui": ["docs/kiln/services/client-build-cursor.md", "docs/kiln/services/game-hud.md",
        "docs/kiln/services/player-bars.md", "docs/kiln/services/enemy-bars.md",
        "docs/kiln/services/damage-numbers.md", "docs/kiln/services/game-screen-rows.md",
        "docs/kiln/services/render-textures.md", "docs/kiln/services/world-faces.md",
        "docs/kiln/modding/game-look-ui.md", "docs/kiln/modding/ui-kit.md"],
    "Kiln.Vfx": ["docs/kiln/services/nightlight.md", "docs/kiln/services/screen.md"],
    "Kiln.Visuals": ["docs/kiln/services/appearance.md", "docs/kiln/services/character-editor.md",
        "docs/kiln/modding/cosmetics.md", "docs/kiln/modding/player-body.md", "docs/kiln/modding/character-bones.md"],
    "Kiln.World": ["docs/kiln/services/attachments.md"],
}
ATTRIBUTE = re.compile(r"\bRequiresCapability\s*\(\s*([^()]*?)\s*\)")
CONSTANT_VALUE = r'(?:"(?:\\.|[^"\\])*"|(?:global::)?\w+(?:\.\w+)*)'
CONSTANT_ITEM = rf'\w+\s*=\s*{CONSTANT_VALUE}'
CONSTANT = re.compile(rf'\bconst\s+string\s+({CONSTANT_ITEM}(?:\s*,\s*{CONSTANT_ITEM})*)\s*;')
CONSTANT_ASSIGNMENT = re.compile(rf'(\w+)\s*=\s*({CONSTANT_VALUE})')
COMMENT = re.compile(r"<!--(.*?)-->", re.S)


def stage_guide():
    spec = importlib.util.spec_from_file_location("stage_guide", HERE / "stage-guide.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def sentence(text):
    """The first sentence of a project file comment, the way a service page opens: no repository paths up front."""
    text = " ".join(text.split())
    m = re.match(r"^(.*?[.!?])(?:\s|$)", text)
    s = (m.group(1) if m else text).strip()
    if s.endswith("."):
        s = s[:-1]
    return s


# the ways a project file's comment starts: "Managed face of native/services/build (kiln.build): voxels ...", "kiln.items: the
# managed face of native/services/items (give / take ...).", "Kiln.Queries: read-only questions ..."
OPENINGS = (
    re.compile(r"^(?:the\s+)?managed\s+face\s+of\s+(?:the\s+)?(?:in-core\s+)?(?:service\s+)?\S+(?:\s+\([^)]*\))?:\s*", re.I),
    re.compile(r"^kiln\.\w+(?:'s managed face)?:\s+(?:the\s+managed\s+face\s+of\s+\S+\s+\(([^)]*)\)\.?$)?", re.I),
    re.compile(r"^kiln\.\w+,\s+managed\s+face:\s*", re.I),
)


def summary_of(project_text):
    m = COMMENT.search(project_text)
    if not m:
        return ""
    s = sentence(m.group(1))
    for rx in OPENINGS:
        r = rx.match(s)
        if r:
            s = (r.group(1) if r.groups() and r.group(1) else s[r.end():]).strip() or s
            break
    return s[:1].upper() + s[1:]


def by_folder(repo, tracked):
    """{folder: every tracked file at any depth below it, sorted}."""
    out = {}
    for p in sorted(tracked):
        for folder in p.relative_to(repo).parents:
            out.setdefault(folder.as_posix(), []).append(p)
    return out


def assemblies(repo, tracked, below):
    """[(assembly, KilnServices name, source folder)] of the reference."""
    out = list(CORE)
    for p in sorted(tracked):
        rel = p.relative_to(repo).parts
        if len(rel) == 4 and rel[:2] == ("managed", "services") and rel[3].endswith(".csproj") and rel[3][:-7] == rel[2]:
            out.append((rel[2], rel[2][len("Kiln."):], "/".join(rel[:3])))
    return [a for a in out if a[2] in below]


# Mask comments and literals before following braces: neither XML docs nor a string's braces open a C# scope.
LITERAL = re.compile(r'//[^\n]*|/\*.*?\*/|""".*?"""|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|'
                     r"'(?:\\(?:u[0-9a-fA-F]{4}|x[0-9a-fA-F]{1,4}|[^\r\n])|[^'\\\r\n])'", re.S)
SCOPE = re.compile(r'\bnamespace\s+([\w.]+)|\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+(\w+)|[{};]')


def scoped_matches(text, pattern):
    """Matches with their namespace and nested declaring types (including partial and file-scoped types)."""
    masked = LITERAL.sub(lambda m: " " * len(m.group()), text)
    tokens = iter(SCOPE.finditer(masked))
    token = next(tokens, None)
    stack, file_namespace, pending, pending_namespace = [], "", "", False
    for match in pattern.finditer(text):
        while token is not None and token.start() < match.start():
            word = token.group()
            if token.group(1) or token.group(2):
                pending = token.group(1) or token.group(2)
                pending_namespace = token.group(1) is not None
            elif word == "{":
                stack.append(pending)
                pending = ""
            elif word == "}":
                if stack:
                    stack.pop()
            elif word == ";":
                if pending and pending_namespace:
                    file_namespace = pending
                pending = ""
            token = next(tokens, None)
        if masked[match.start():match.start() + 1].strip():
            yield match, ".".join(s for s in [file_namespace, *stack] if s)


def capability_name(arg, scope, constants):
    """Resolve the whole name, nearest declaring scope first; never fall back to a qualified name's last word."""
    if arg.startswith("global::"):
        return constants.get(arg[len("global::"):])
    parts = scope.split(".") if scope else []
    for n in range(len(parts), -1, -1):
        key = ".".join([*parts[:n], arg])
        if key in constants:
            return constants[key]
    # An imported namespace can omit its prefix, but an ambiguous suffix must not pick an unrelated constant.
    matches = [value for key, value in constants.items() if key.endswith("." + arg)]
    return matches[0] if len(matches) == 1 else None


def capabilities(files, constants):
    rows = {}
    for p in files:
        if p.suffix == ".cs" and not {"obj", "bin", "tests"} & set(p.parts):
            text = p.read_text(encoding="utf-8", errors="replace")
            for m, scope in scoped_matches(text, ATTRIBUTE):
                arg = m.group(1).strip()
                if arg.startswith('"') and arg.endswith('"'):
                    name = json.loads(arg)
                else:
                    name = capability_name(arg, scope, constants)
                if name:
                    rows[name] = rows.get(name, 0) + 1
    return [{"name": n, "members": c} for n, c in sorted(rows.items())]


def generate(repo, previous=None):
    repo = Path(repo).resolve()
    sg = stage_guide()
    tracked = sorted(sg.tracked_files(repo))
    names = {str(p.relative_to(repo)) for p in tracked}
    from_samples = load_samples().sample_services(repo)
    constants, aliases = {}, {}
    for p in tracked:
        if p.suffix == ".cs" and p.is_relative_to(repo / "managed") and not {"obj", "bin", "tests"} & set(p.parts):
            for declaration, scope in scoped_matches(p.read_text(encoding="utf-8", errors="replace"), CONSTANT):
                for m in CONSTANT_ASSIGNMENT.finditer(declaration.group(1)):
                    key = ".".join(s for s in (scope, m.group(1)) if s)
                    value = m.group(2)
                    constants[key] = json.loads(value) if value.startswith('"') else None
                    if constants[key] is None:
                        aliases[key] = (value, scope)
    # Capability declarations can forward to another constant (e.g. Assets.Caps.Service = AssetsNative.Service).
    while aliases:
        resolved = {key: capability_name(value, scope, constants) for key, (value, scope) in aliases.items()}
        resolved = {key: value for key, value in resolved.items() if value is not None}
        if not resolved:
            break
        constants.update(resolved)
        for key in resolved:
            del aliases[key]
    known = {s["assembly"]: s for s in (previous or {}).get("services", [])}
    services = []
    below = by_folder(repo, tracked)
    for assembly, name, folder in assemblies(repo, tracked, below):
        project = next((p for p in below[folder] if p.parent == repo / folder and p.suffix == ".csproj"), None)
        text = project.read_text(encoding="utf-8", errors="replace") if project else ""
        guides = [g for g in ([f"docs/kiln/services/{name.lower()}.md", f"docs/kiln/modding/{name.lower()}.md"] if name else [])
                  + GUIDES.get(assembly, []) if g in names]
        samples = sorted(s for s, used in from_samples.items() if name and name in used)
        services.append({
            "assembly": assembly,
            "name": name,
            "summary": known.get(assembly, {}).get("summary") or summary_of(text),
            **({"start": known[assembly]["start"]} if known.get(assembly, {}).get("start") else {}),
            "guides": list(dict.fromkeys(guides)),
            "capabilities": capabilities(below[folder], constants),
            "samples": samples,
        })
    return {"format": 1, "services": services}


def load_samples():
    spec = importlib.util.spec_from_file_location("samples", HERE / "samples.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def render(doc):
    return json.dumps(doc, indent=2, ensure_ascii=False) + "\n"


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("repo", nargs="?", default=str(HERE.parent.parent))
    ap.add_argument("--check", action="store_true", help="exit 1 if services.json is not what the repository gives")
    a = ap.parse_args()
    target = Path(a.repo).resolve() / "tools/docs-site/services.json"
    previous = json.loads(target.read_text(encoding="utf-8")) if target.is_file() else None
    text = render(generate(a.repo, previous))
    if a.check:
        if not target.is_file() or target.read_text(encoding="utf-8") != text:
            sys.exit(f"{target} is out of date: run python3 -I tools/docs-site/gen-services.py")
        return
    target.write_text(text, encoding="utf-8")
    print(f"{target}: {len(json.loads(text)['services'])} services")


if __name__ == "__main__":
    main()
