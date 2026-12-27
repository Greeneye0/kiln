#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Extract shipped container/prop skeleton rig groups from game archives so Visual.Model = "item:<name>"
keeps a matching starter's animation graph while mismatched or rigid models strip it.

python3 tools/kfc/furniture_rigs.py CLIENT_FOLDER CLIENT_EXE SERVER_FOLDER SERVER_EXE [--check]
Reads both game archives as data. The output names no model or template to install.
"""
import argparse
from pathlib import Path
import sys
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
from kfc.archive import Kfc, ResourceKey
from kfc.blob import Decoder
from kfc.refl import TypeDb
from kfc.util import fnv1a32

OUTPUT = Path(__file__).resolve().parents[2] / "managed/services/Kiln.Blocks/World/FurnitureRigs.gen.cs"
ZERO = "00000000-0000-0000-0000-000000000000"
FAMILIES = {"Container", "Prop"}


def starter_graphs(folder, exe):
    db = TypeDb.from_exe(exe)
    dec = Decoder(db)
    archive = Kfc(folder)
    build = int(archive.summary()["version"].split("|")[0])
    item_t = db.get("keen::ItemInfo")["hash"]
    tmpl_t = db.get("keen::ecs::TemplateResource")["hash"]
    graph_t = db.get("keen::anim_graph::runtime_graph::AnimationGraphResource2_0")["hash"]

    starters = {}
    for key in archive.resources_of_type(item_t):
        if key[2]:
            continue
        item = dec.decode(item_t, archive.read(key))
        placed = item["equipment"]["placedEntity"]
        if not placed or placed == ZERO:
            continue
        try:
            tmpl = dec.decode(tmpl_t, archive.read(ResourceKey(placed, tmpl_t)))
        except KeyError:
            continue
        if tmpl.get("family") not in FAMILIES:
            continue
        ag = None
        model = None
        for comp in tmpl.get("components") or []:
            if not comp:
                continue
            ctype = comp.get("$type")
            if ctype == "keen::ecs::AnimationGraphResourceComponent2":
                ag = comp["value"]["animationGraph"]
            elif ctype == "keen::ecs::ModelResource":
                model = comp["value"]["model"]
        if not ag or ag == ZERO:
            continue
        try:
            graph = dec.decode(graph_t, archive.read(ResourceKey(ag, graph_t)))
        except KeyError:
            continue
        ghier = graph.get("hierarchy")
        if not ghier or ghier == ZERO:
            continue
        starters[fnv1a32(key[0])] = (ag, ghier, model)
    return build, starters


def extract(client_dir, client_exe, server_dir, server_exe):
    c_build, c_starters = starter_graphs(client_dir, client_exe)
    s_build, s_starters = starter_graphs(server_dir, server_exe)
    if c_build != s_build or c_starters != s_starters:
        raise SystemExit("the game build or the animated container/prop starters disagree between client and server")

    db = TypeDb.from_exe(client_exe)
    dec = Decoder(db)
    archive = Kfc(client_dir)
    item_t = db.get("keen::ItemInfo")["hash"]
    rmodel_t = db.get("keen::RenderModel")["hash"]
    hier_t = db.get("keen::ModelHierarchyResource")["hash"]

    hier_cache = {}

    def model_sig(mguid):
        if not mguid or mguid == ZERO:
            return None
        try:
            m = dec.decode(rmodel_t, archive.read(ResourceKey(mguid, rmodel_t)))
        except KeyError:
            return None
        jc = int(m.get("jointCount") or 0)
        hjc = int(m.get("hierarchyJointCount") or 0)
        hg = m.get("hierarchy")
        if jc <= 0 or not hg or hg == ZERO:
            return None
        if hg not in hier_cache:
            h = dec.decode(hier_t, archive.read(ResourceKey(hg, hier_t)))
            hier_cache[hg] = (
                tuple(int(x) for x in (h.get("jointNames") or [])),
                tuple(int(x) for x in (h.get("jointParentIndices") or [])),
            )
        names, parents = hier_cache[hg]
        return (hg, jc, hjc, names, parents)

    sig_to_rig = {}
    starter_rigs = []
    graph_rigs_map = {}
    for iid, (ag, ghier, mguid) in sorted(c_starters.items()):
        sig = model_sig(mguid)
        if sig is None or sig[0] != ghier:
            continue
        if sig not in sig_to_rig:
            sig_to_rig[sig] = 0  # assigned in sorted order below
        starter_rigs.append((iid, sig))
        graph_rigs_map[fnv1a32(uuid.UUID(ag).bytes_le)] = sig

    for idx, sig in enumerate(sorted(sig_to_rig), start=1):
        sig_to_rig[sig] = idx

    starter_pairs = sorted((iid, sig_to_rig[sig]) for iid, sig in starter_rigs)
    graph_pairs = sorted((gid, sig_to_rig[sig]) for gid, sig in graph_rigs_map.items())

    skinned_icons = set()
    icon_pairs = []
    for key in archive.resources_of_type(item_t):
        if key[2]:
            continue
        item = dec.decode(item_t, archive.read(key))
        sig = model_sig(item.get("iconModel"))
        if sig is None:
            continue
        iid = fnv1a32(key[0])
        skinned_icons.add(iid)
        if sig in sig_to_rig:
            icon_pairs.append((iid, sig_to_rig[sig]))
    icon_pairs.sort()

    print(
        f"{c_build}: {len(sig_to_rig)} rig(s), {len(starter_pairs)} starter(s), "
        f"{len(icon_pairs)} matching icon(s), {len(graph_pairs)} graph(s), {len(skinned_icons)} skinned icon(s)"
    )
    if not starter_pairs or not icon_pairs:
        raise ValueError("no container/prop rigs found")
    return c_build, starter_pairs, icon_pairs, graph_pairs, sorted(skinned_icons)


def fmt_u32(vals):
    return "\n".join("        " + ", ".join(f"{n}u" for n in vals[i:i + 8]) + "," for i in range(0, len(vals), 8))


def fmt_u16(vals):
    return "\n".join("        " + ", ".join(f"{n}" for n in vals[i:i + 16]) + "," for i in range(0, len(vals), 16))


def generate(build, starter_pairs, icon_pairs, graph_pairs, skinned_icons):
    return """// SPDX-License-Identifier: MIT
// Generated by tools/kfc/furniture_rigs.py. Rig compatibility only (exact hierarchy, joint count,
// joint name hashes, and parent indices). No model or template GUID is baked in.
namespace Kiln;

internal static partial class FurnitureRigs
{
    private const int DataBuild = %d;

    private static ReadOnlySpan<uint> StarterIds =>
    [
%s
    ];

    private static ReadOnlySpan<ushort> StarterRigIds =>
    [
%s
    ];

    private static ReadOnlySpan<uint> IconIds =>
    [
%s
    ];

    private static ReadOnlySpan<ushort> IconRigIds =>
    [
%s
    ];

    private static ReadOnlySpan<uint> GraphIds =>
    [
%s
    ];

    private static ReadOnlySpan<ushort> GraphRigIds =>
    [
%s
    ];

    private static ReadOnlySpan<uint> SkinnedIconIds =>
    [
%s
    ];
}
""" % (
        build,
        fmt_u32([k for k, _ in starter_pairs]),
        fmt_u16([v for _, v in starter_pairs]),
        fmt_u32([k for k, _ in icon_pairs]),
        fmt_u16([v for _, v in icon_pairs]),
        fmt_u32([k for k, _ in graph_pairs]),
        fmt_u16([v for _, v in graph_pairs]),
        fmt_u32(skinned_icons),
    )


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for arg in ("client", "client_exe", "server", "server_exe"):
        p.add_argument(arg, type=Path)
    p.add_argument("--check", action="store_true")
    a = p.parse_args()
    text = generate(*extract(a.client, a.client_exe, a.server, a.server_exe))
    if a.check:
        if OUTPUT.read_text(encoding="utf-8") != text:
            raise SystemExit(f"{OUTPUT} needs regeneration")
    else:
        OUTPUT.write_text(text, encoding="utf-8")
