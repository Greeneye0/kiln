#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.map v5's map canvases (sigdb/symbols/client.d/map-canvas.json, Q6) and pan limits (map-pan.json,
Q7) (dev.33 lane atlas) on explicit read-only client exes; nothing is run and no file is changed.

    python3 -I native/core/tests/map_canvas_pan_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and the measured client under /mnt/Dongus/kiln-wave/sfi/out/binaries when it
exists (a missing exe is skipped). Always (no exe needed): every sigdb name ui_map_canvas.cpp / ui_map_pan.cpp reads is
gated by map.canvas / map.pan_bounds; neither file declares a name another file declares (shared names are matched as
literal bytes, never captured, so a stray match cannot vote on map.view's values); both features are qualified (static)
on clients 27234833 and 27410447, with the measured values; both have their capability rows in sigdb/capabilities/map.json.
Per exe (the whole client sigdb is resolved: a minute or two):
  1. both features resolve; each of their patterns matches exactly once (in its scope); the qualification's values are
     this exe's;
  2. canvases: the HUD close mid precedes the shared root close. Both full-screen branches bypass the mid,
     with no branch into its 7 bytes. ClipPush / ClipPop are function starts
     whose bodies are the clip stack (ClipPop: dec [ctx + ui/ctx.clip_depth], kind 4 + the draw list at + 0x6ce0, no
     underflow test); the shared names the patterns match as literal bytes equal map.view's / kiln-ui's values;
     MapCanvasDraw reads its view only at + zoom and + fit (also its sub-layer callee only at + zoom); [map/FitBase] is
     2048.0; the world size and the material block offsets are the ones MapCanvasDraw and the map menu use;
  3. pan limits: MapViewUpdate keeps the view in rsi for its whole body (one `mov rsi, rcx`, one `pop rsi`); its frame
     is 8 pushes + map/pan.frame so the return address is at rsp + map/pan.frame + 0x40 at the merge; the merge window
     (21 bytes) has no branch target and nothing rip-relative; the menu's return pin follows its call of MapViewUpdate;
     the half-frame constant the update uses next is 0.5.
"""
import copy
import hashlib
import json
import os
import re
import struct
import sys
from pathlib import Path

import capstone

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {'598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
         '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447}
CANVAS = {'map/canvas.active_command': 0x35214, 'map/canvas.layer_depth': 0x20, 'map/canvas.layer': 0x6ce8, 'ui/owner.ctx': 0x18,
          'map/canvas.commands': 0x18, 'map/canvas.command_count': 0x20, 'map/layer.terrain': 0x80,
          'map/canvas.windows': 0x4690, 'map/canvas.window_count': 0x4698, 'map/canvas.window_node': 0x50, 'map/canvas.terrain': 0x8, 'map/canvas.fog': 0x18,
          'map/canvas.scissor_depth': 0x58, 'map/canvas.scissor_count': 0x31118, 'map/canvas.hud_flags': 0xb0, 'map/canvas.hide_hud': 0x1000,
          'map/canvas.transform_depth': 0x4210, 'map/canvas.transforms': 0x21e0,
          'ui/scope.node': 8, 'ui/node.rect': 0x114, 'ui/ctx.kind': 8, 'ui/ctx.kind_draw': 4, 'ui/ctx.draw_list': 0x6ce0,
          'ui/ctx.clip_depth': 0x1b0, 'map/view.zoom': 0x10, 'map/view.size': 0x38, 'map/view.fit': 0x58,
          'map/canvas.frame_play': 0xd0, 'map/canvas.frame_draw': 0xc8, 'map/canvas.play_data': 0x38,
          'map/canvas.lod': 0xf540, 'map/canvas.lod_count': 0xf544,
          'map/canvas.world_size': 0x371fa0, 'map/canvas.material': 0x371fc0, 'ui/sys.data': 0x48,
          'ui/state.ui_state': 0xc, 'ui/state.play': 0x38, 'ui/play.hud_screen': 0x1cd8, 'ui/sys.frame_arg': 0x10,
          'ui/sys.canvas_w': 0x30, 'ui/sys.canvas_h': 0x34}
PAN = {'map/pan.frame': 0x138, 'map/view.zoom': 0x10, 'map/view.size': 0x38, 'map/view.centre': 0x20,
       'map/view.base': 0x30, 'map/view.frame': 0x1c0, 'map/view.pivot': 0x188}
md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def helpers():
    """pdata, root_of, chunks and calls_to of map_control_sigdb_test.py (its module runs on import only with exes)"""
    src = Path(__file__).with_name('map_control_sigdb_test.py').read_text()
    ns = {'struct': struct}
    for name in ('pdata', 'root_of', 'chunks', 'calls_to'):
        m = re.search(rf'^def {name}\(.*?(?=^def |^exes = )', src, re.S | re.M)
        exec(m.group(0), ns)  # noqa: S102 - the repo's own test helpers
    return ns


parts = {name: doc for name, doc, _ in compose('client')}
mine = {'map-canvas.json': ('map.canvas', CANVAS, 'native/core/src/services/ui_map_canvas.cpp'),
        'map-pan.json': ('map.pan_bounds', PAN, 'native/core/src/services/ui_map_pan.cpp')}
caps = json.loads((ROOT / 'sigdb/capabilities/map.json').read_text())['capabilities']
for fname, (fname_feature, measured, src) in mine.items():
    doc = parts[fname]
    feat = doc['features'][fname_feature]
    code = (ROOT / src).read_text()
    used = set(re.findall(r'"((?:map|ui|menu)/[A-Za-z0-9_.]+)"', code))
    gated = set(feat['symbols']) | set(feat['constants'])
    check(used and used <= gated, f'{Path(src).name} reads only names {fname_feature} gates ({sorted(used)})')
    declared = set(doc['symbols']) | set(doc.get('constants', {}))
    others = {n: d for n, d in parts.items() if n != fname}
    twice = sorted(n for n in declared for d in others.values() if n in d.get('symbols', {}) or n in d.get('constants', {}))
    check(not twice, f'no name of {fname} is declared by another file ({twice})')
    q = feat['qualification']
    check(q['level'] == 'static' and q['side'] == 'client' and [b['steam_build'] for b in q['builds']] == [27234833, 27410447] and
          all(b['exe_sha256'] in KNOWN and b['constants'] == measured for b in q['builds']),
          f'{fname_feature} is qualified (static) on clients 27234833 and 27410447, with the measured values')
    row = caps.get(fname_feature, {})
    check(row.get('kind') == 'sigdb-feature' and row.get('sides') == ['client'] and row.get('api'),
          f'{fname_feature} has its capability row (sigdb/capabilities/map.json)')
canvas_doc = parts['map-canvas.json']


def hits_of(image, pattern, lo=None, hi=None):
    rx, _, _ = parse(pattern)
    lo = image.text_va if lo is None else lo
    hi = image.text_va + len(image.text) if hi is None else hi
    out, i = [], lo
    while True:
        m = rx.search(image.img, i, hi)
        if not m:
            return out
        out.append(m.start())
        i = m.start() + 1


def call_target(img, at):
    return at + 5 + struct.unpack_from('<i', img, at + 1)[0] if img[at] == 0xE8 else None


def branch_targets(img, lo, hi):
    """every rel8 / rel32 jump and call target (a linear sweep, over-approximate) in [lo, hi)"""
    out = set()
    for ins in md.disasm(bytes(img[lo:hi]), lo):
        if (ins.mnemonic.startswith('j') or ins.mnemonic == 'call') and ins.op_str.startswith('0x'):
            out.add(int(ins.op_str, 16))
    return out


def run(exe, h):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    if not build:
        print(f'map canvas/pan sigdb: {exe} ({sha[:8]}) is not a qualified client: map.canvas and map.pan_bounds stay '
              'off there (not checked further)')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    img = image.img
    funcs = h['pdata'](raw, image)
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for _, d, _ in compose('client'):
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    for f in doc['features'].values():
        f.pop('qualification', None)
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    rva = {n: r['rva'] for n, r in found.items() if isinstance(r, dict) and r.get('ok') and isinstance(r.get('rva'), int)}
    val = {n: c['value'] for n, c in consts.items() if c.get('ok') and 'value' in c}

    # 1. resolution, each pattern once, the measured values
    for fname, (feature, measured, _) in mine.items():
        check(feats.get(feature), f'{build}: {feature} resolves')
        for name, sym in parts[fname]['symbols'].items():
            for st in sym['find']:
                lo = hi = None
                if 'scope' in st:
                    lo = rva[st['scope']['symbol']]
                    hi = lo + st['scope']['size'] + 64
                n = len(hits_of(image, st['pattern'], lo, hi))
                check(n == 1, f'{build}: {name}\'s pattern matches exactly once{" in its scope" if lo else ""} ({n})')
        for n, v in measured.items():
            check(val.get(n) == v, f'{build}: the measured {n} = {v:#x} is this exe\'s')

    # 2. canvases
    close, end, psu = rva['ui/PlayHudClose'], rva['ui/UiFrameEnd'], rva['ui/PlayStateUi']
    root = close + 26
    check(img[close:close + 7] == bytes.fromhex('48 8d 8d 28 02 00 00') and
          img[root:root + 4] == bytes.fromhex('48 8d 4d c0') and call_target(img, root + 4) == end,
          f'{build}: the HUD scope closes at {close:#x} before the shared root close at {root:#x}')
    check(h['root_of'](funcs, img, close)[0] == psu, f'{build}: it lies in ui/PlayStateUi {psu:#x}')
    split = hits_of(image, canvas_doc['symbols']['@map/canvas.hud']['find'][0]['pattern'], psu, psu + 4096)[0] - 18
    check(img[split:split + 5] == bytes.fromhex('83 e9 34 0f 84') and
          img[split + 9:split + 14] == bytes.fromhex('83 f9 01 0f 84') and
          branch_targets(img, split, split + 18) == {root - 5, root - 12} and
          img[close + 12:close + 14] == bytes.fromhex('eb 0c') and img[root - 7:root - 5] == bytes.fromhex('eb 05'),
          f'{build}: full-screen states 0x34/0x35 bypass the HUD mid and join at the shared root close')
    tg = branch_targets(img, psu, root + 0x80)
    check(not any(close < t < close + 7 for t in tg), f'{build}: no branch lands inside the seven-byte HUD mid')
    receiver = call_target(img, rva['ui/UiScopeOpen'] + 0x61)
    check(receiver and img[receiver:receiver + 3] == bytes.fromhex('c2 00 00'),
          f'{build}: the UI scope name receiver returns without retaining its caller-owned string')
    # r5: UiScopeOpen opens on the context [ui/UiGlobal] + ui/owner.ctx, and its node push reads and increments the
    # count beside the top window entry without testing the window stack's depth (ui_map_canvas.cpp window_top).
    scope_open = rva['ui/UiScopeOpen']
    scope_push = call_target(img, scope_open + 0x35)
    wc, ws = val['map/canvas.window_count'], val['map/canvas.windows']
    check(img[scope_open + 0xa:scope_open + 0xd] == bytes.fromhex('48 8b 05') and
          scope_open + 0x11 + struct.unpack_from('<i', img, scope_open + 0xd)[0] == rva['ui/UiGlobal'] and
          img[scope_open + 0x1e:scope_open + 0x25] == bytes([0x48, 0x8b, 0x48, val['ui/owner.ctx'], 0x48, 0x89,
                                                              0x0f]) and
          scope_push is not None and
          img[scope_push + 9:scope_push + 0x35] == b'\x48\x8b\x81' + struct.pack('<I', wc) + bytes.fromhex(
              '45 33 ff 48 89 6c 24 58 48 89 74 24 60 48 8b f1 4c 89 74 24 68') + b'\x4c\x8b\xb1' + struct.pack(
              '<I', ws) + bytes.fromhex('48 8d 2c 40 4d 39 7c ee f0') and
          bytes.fromhex('49 ff 44 ee f0') in img[scope_push + 0x35:scope_push + 0x100],
          f'{build}: UiScopeOpen reads and increments the count beside window entry count - 1 (+{wc:#x}, +{ws:#x}) '
          'with no test of the count: kiln.map opens no scope on an empty window stack')
    push, pop = rva['ui/ClipPush'], rva['ui/ClipPop']
    check(any(f[0] == push for f in funcs), f'{build}: ui/ClipPush {push:#x} is a function start (its unwind entry)')
    check(pop % 16 == 0 and img[pop - 1] == 0xCC and not any(f[0] < pop < f[1] for f in funcs),
          f'{build}: ui/ClipPop {pop:#x} is a leaf function start (aligned, after padding, inside no other function)')
    depth = val['ui/ctx.clip_depth']
    check(img[pop:pop + 3] == b'\x48\xff\x89' and struct.unpack_from('<I', img, pop + 3)[0] == depth and
          img[pop + 7:pop + 11] == bytes([0x83, 0x79, val['ui/ctx.kind'], val['ui/ctx.kind_draw']]) and
          struct.unpack_from('<I', img, pop + 16)[0] == val['ui/ctx.draw_list'],
          f'{build}: ClipPop decrements the clip depth (+{depth:#x}) with no test, then pops the draw list\'s scissor '
          'in a kind-4 context (the kind and the draw list are kiln-ui\'s ui/ctx.* values)')
    scissor = val['map/canvas.scissor_depth']
    check(img[pop + 20:pop + 32] == bytes.fromhex('49 ff 48 58 49 8b 50 58 49 8b 40 50') and scissor == 0x58,
          f'{build}: ClipPop also decrements the draw list scissor depth and reads its previous index')
    update = pop + 0x3a + struct.unpack_from('<i', img, pop + 0x36)[0]
    check(struct.unpack_from('<I', img, push + 0x3f)[0] == val['map/canvas.transform_depth'] - 8 and
          img[pop + 0x35] == 0xe9 and bytes.fromhex('48 8b 89 10 42 00 00') in img[update:update + 32] and
          bytes.fromhex('48 8b 82 08 42 00 00 0f b7 4c 48 fe 48 8b 82 e0 21 00 00 48 03 c9 f2 0f 10 0c c8 '
                        'f3 0f 10 74 c8 08') in img[update:update + 96],
          f'{build}: ClipPush and ClipPop read the same top transform, 16-byte stride and three floats')
    grows = bytes.fromhex('48 8b 53 08 48 ff c2 48 3b 53 10')
    check(bytes.fromhex('0f b7 af e8 21 00 00 48 8d 9f e0 21 00 00') + grows in img and
          bytes.fromhex('0f 11 04 c8 48 ff 43 08 48 8d 9f 08 42 00 00') + grows in img,
          f'{build}: both transform arrays compare the next count at +8 with capacity at +16')
    # ClipPush: rbx = the context's clip stack {data, count} at + clip_depth - 8; inc qword [rbx + 8] pushes
    end_push = next(f[1] for f in funcs if f[0] == push)
    body = bytes(img[push:end_push])
    check(b'\x48\x8d\x9f' + struct.pack('<I', depth - 8) in body and b'\x48\xff\x43\x08' in body,
          f'{build}: ClipPush pushes on the same stack (lea rbx, [rdi + {depth - 8:#x}]; inc qword [rbx + 8]: '
          f'the depth at +{depth:#x})')
    check(bytes.fromhex('f3 0f 10 44 c8 f8 f3 0f 58 44 c8 f0') in body,
          f'{build}: ClipPush with intersection reads the previous 16-byte clip')
    scissor_push = call_target(img, push + 0x191)
    check(scissor_push and bytes.fromhex('66 89 1c 48 48 ff 46 58') in img[scissor_push:scissor_push + 0x100],
          f'{build}: the draw list pushes a 16-bit index and increments the same scissor depth')
    scissor_index = hits_of(image, canvas_doc['symbols']['@map/canvas.scissors']['find'][0]['pattern'])[0]
    check(scissor_index == scissor_push + 0x73 and
          bytes.fromhex('48 ff 43 08') in img[scissor_push:scissor_index] and
          struct.unpack_from('<I', img, scissor_push + 0x12)[0] + 8 == val['map/canvas.scissor_count'],
          f'{build}: scissor push appends the rectangle before indexing its count minus one')
    # 0.2.0-dev.33.27: the canvases' frame limit rests on that rectangle list being fixed at 1,024. The renderer (its draw
    # list at + 0x20) reserves 0x400 and clears the list's grow bit unless its one builder asks for it, which it does not.
    at = ' '.join(f'{b:02X}' for b in struct.pack('<I', val['map/canvas.scissor_count'] - 8 + 0x20))
    reserve = hits_of(image, f'48 8D 9F {at} 41 0F B6 77 18 33 D2 48 8B CB E8 ?? ?? ?? ?? 49 8D 44 24 01 4C 89 73 18 '
                             '45 33 C0 48 89 43 20 BA 00 04 00 00 48 8B CB E8 ?? ?? ?? ?? 48 8B 43 20 48 85 C0 74 0C '
                             '40 84 F6 75 07 48 FF C8 48 89 43 20')
    builder = hits_of(image, '48 C7 45 C8 00 00 20 00 C6 45 D0 00 E8')
    check(len(reserve) == 1 and len(builder) == 1, f'{build}: one renderer reserve of 0x400 rectangles, one builder')
    init = h['root_of'](funcs, img, reserve[0])[0]
    wrapper = call_target(img, builder[0] + 12)
    inits = h['calls_to'](image, init)
    check(len(inits) == 1 and h['root_of'](funcs, img, inits[0])[0] == wrapper and
          h['calls_to'](image, wrapper) == [builder[0] + 12],
          f'{build}: that builder, with the grow byte 0, is the only way to it: the list holds 1,024 and does not grow')
    # r4: ClipPush appends to three slices {data, count, capacity, change function} kiln.map checks before calling it
    # (ui_map_canvas.cpp slice_appendable): within capacity a store at data + count * size with no test, past it the
    # change function, and without one the fatal error (clips, indices), whose routine never returns, or the default
    # scissor (rectangles). The common update after ClipPop reads the clip on top from the clips' current storage.
    def slice_ops(reg, base, scale):
        # mov rdx, [reg + count]; ... cmp rdx, capacity; jbe; mov rax, [reg + change]; test rax, rax; je
        return (bytes([0x48, 0x8b, 0x53 if reg == 'rbx' else 0x56, base + 8]),
                bytes([0x48, 0x8b, 0x43 if reg == 'rbx' else 0x46, base + 0x18, 0x48, 0x85, 0xc0, 0x74]))
    def fatal_never_returns(stub):
        # lea r9, [rsp + n]; xor ecx, ecx; lea rdx, [message]; call log; mov rax, [p]; mov [rax], 42; call fatal
        logger, last = call_target(img, stub + 14), call_target(img, stub + 32)
        return (img[stub:stub + 2] == bytes.fromhex('4c 8d') and logger is not None and last is not None and
                img[stub + 26:stub + 32] == bytes.fromhex('c7 00 2a 00 00 00') and
                bytes.fromhex('eb fe') in img[last:last + 24] and b'\xc3' not in img[last:last + 24])
    clip_count, clip_change = slice_ops('rbx', 0, 8)
    clip_at = body.find(clip_count + bytes.fromhex('4c 8d 43 10 48 ff c2 48 89 54 24 70 49 3b 10 76'))
    clip_fatal = push + clip_at + 0x1e + struct.unpack_from('<b', body, clip_at + 0x1d)[0] if clip_at >= 0 else 0
    check(clip_at >= 0 and body[clip_at + 0x15:clip_at + 0x1d] == clip_change and
          body[clip_at + 0x2d:clip_at + 0x44] == bytes.fromhex('48 8b 4b 08 48 8b 03 48 03 c9 0f 10 44 24 20 '
                                                               '0f 11 04 c8 48 ff 43 08') and
          fatal_never_returns(clip_fatal),
          f'{build}: ClipPush appends its clip at data + count * 16 within capacity (+16), else grows through the '
          f'change function (+24); without one it ends in the game\'s fatal error, which never returns')
    rect_at = scissor_push + 0x19
    check(img[rect_at:rect_at + 4] == bytes.fromhex('48 8b 53 08') and
          img[rect_at + 7:rect_at + 16] == bytes.fromhex('48 ff c2 48 3b 53 10 76 18') and
          img[rect_at + 16:rect_at + 24] == bytes.fromhex('48 8b 43 18 48 85 c0 74') and
          img[rect_at + 0x28:rect_at + 0x3d] == bytes.fromhex('48 8b 4b 08 48 8b 03 48 03 c9 0f 10 07 0f 11 04 c8 '
                                                              '48 ff 43 08') and
          img[rect_at + 0x19 + img[rect_at + 0x18]:][:3] == bytes.fromhex('0f b7 1d'),
          f'{build}: the scissor rectangles (+{val["map/canvas.scissor_count"] - 8:#x}) append within capacity, grow, '
          'or fall back to the default scissor without a change function')
    index_at = scissor_push + 0x7d
    sd = scissor
    check(img[index_at:index_at + 8] == bytes([0x48, 0x8b, 0x56, sd, 0x4c, 0x8d, 0x46, sd + 8]) and
          img[index_at + 0x10:index_at + 0x13] == bytes.fromhex('49 3b 10') and
          img[index_at + 0x15:index_at + 0x1d] == bytes([0x48, 0x8b, 0x46, sd + 0x10, 0x48, 0x85, 0xc0, 0x74]) and
          img[index_at + 0x2e:index_at + 0x3e] == bytes([0x48, 0x8b, 0x4e, sd, 0x48, 0x8b, 0x46, sd - 8,
                                                         0x66, 0x89, 0x1c, 0x48, 0x48, 0xff, 0x46, sd]) and
          fatal_never_returns(index_at + 0x1e + img[index_at + 0x1d]),
          f'{build}: the scissor indices (+{sd - 8:#x}) append within capacity (+{sd + 8:#x}), else grow through the '
          f'change function (+{sd + 0x10:#x}); without one the game\'s fatal error never returns')
    top = update + 0x60
    check(img[top:top + 3] == bytes.fromhex('48 83 ba') and struct.unpack_from('<I', img, top + 3)[0] == depth and
          bytes([0x48, 0x8b, 0x8a]) + struct.pack('<I', depth) + bytes([0x48, 0x8b, 0x82]) + struct.pack('<I', depth - 8) +
          bytes.fromhex('48 03 c9 0f 10 54 c8 f0') in img[top:top + 0x40],
          f'{build}: after ClipPop the common update reads the clip on top from the clips\' current storage')
    pushes, pops = h['calls_to'](image, push), h['calls_to'](image, pop)
    check(pushes and pops, f'{build}: the game calls ClipPush ({len(pushes)} sites) and ClipPop ({len(pops)}) itself')
    draw = rva['ui/MapCanvasDraw']
    # r5: MapCanvasDraw's own appends above Kiln's clip (ui_map_canvas.cpp CanvasClip::kClipAppends, kRectAppends).
    # Its first call draws up to four parts, each through a routine that starts with ClipPush(intersect) on the UI
    # context [ui/UiGlobal] + ui/owner.ctx and ends with ClipPop: one more clip and index at a time, a rectangle each.
    def jump_target(at):
        return at + 5 + struct.unpack_from('<i', img, at + 1)[0] if img[at] in (0xE8, 0xE9) else None

    def loads_ctx(at):  # mov rcx, [rip + ui/UiGlobal]; mov rcx, [rcx + ui/owner.ctx]
        return (img[at:at + 3] == bytes.fromhex('48 8b 0d') and
                at + 7 + struct.unpack_from('<i', img, at + 3)[0] == rva['ui/UiGlobal'] and
                img[at + 7:at + 11] == bytes([0x48, 0x8b, 0x49, val['ui/owner.ctx']]))

    def jumps(lo, hi):
        return {int(i.op_str, 16) for i in md.disasm(bytes(img[lo:hi]), lo)
                if i.mnemonic.startswith('j') and i.op_str.startswith('0x')}

    def straight(lo, hi):  # every jump in [lo, hi) lands in [lo, hi]; nothing in it returns or jumps indirectly
        for ins in md.disasm(bytes(img[lo:hi]), lo):
            if ins.mnemonic == 'ret' or (ins.mnemonic.startswith('j') and not (
                    ins.op_str.startswith('0x') and lo <= int(ins.op_str, 16) <= hi)):
                return False
        return True

    def body_end(fn):  # a function's chained unwind chunks are contiguous here
        return max(f[1] for f in h['chunks'](funcs, img, fn))

    def paired(fn, push_at, pop_at):
        # straight from the call at fn + push_at to the call at fn + pop_at, and no other jump in the function lands
        # in between
        lo, hi = fn + push_at + 5, fn + pop_at
        return straight(lo, hi) and not any(lo <= t <= hi
                                            for t in jumps(fn, fn + push_at) | jumps(hi + 5, body_end(fn)))
    first = call_target(img, draw + 0xa1)
    part = call_target(img, first + 0x69f) if first else None
    part_push = call_target(img, part + 0x23) if part else None
    part_pop = call_target(img, part + 0x174) if part else None
    check(first is not None and part is not None and
          [call_target(img, first + o) for o in (0x69f, 0x76f, 0x843, 0x925)] == [part] * 4 and
          straight(draw, draw + 0xa1) and img[part + 0x18:part + 0x1b] == bytes.fromhex('41 b0 01') and
          part_push is not None and loads_ctx(part_push + 9) and jump_target(part_push + 0x14) == push and
          part_pop is not None and loads_ctx(part_pop) and img[part_pop + 0xb] == 0xE9 and
          jump_target(part_pop + 0xb) == pop and paired(part, 0x23, 0x174),
          f'{build}: MapCanvasDraw first calls {first or 0:#x} on every path, whose four parts each push a clip '
          '(intersect) and pop it before returning, on the UI context: kiln.map needs room for two clip and index '
          'appends and five rectangles')
    # r5: MapCanvasDraw pushes one sub-layer above the caller's at a time (its first call's, then the terrain's and
    # the fog's), through a wrapper on the context [ui/UiGlobal] + ui/owner.ctx: the active layer (+ map/canvas.layer)
    # appended to the 16-bit slice at map/canvas.layer_depth - 8, whose full slice without a change function is the
    # game's fatal error (ui_map_canvas.cpp CanvasBindings::save).
    layer_wrap = call_target(img, draw + 0xb47)
    layer_push = call_target(img, layer_wrap + 0x3d) if layer_wrap else None
    u16 = call_target(img, layer_push + 0x2b) if layer_push else None
    ld, ly, layer_pop = val['map/canvas.layer_depth'], val['map/canvas.layer'], rva['ui/SubLayerPop']
    check(layer_wrap is not None and
          [call_target(img, at) for at in (draw + 0x1294, first + 0xd5)] == [layer_wrap] * 2 and
          [call_target(img, at) for at in (draw + 0x126e, draw + 0x1500, first + 0x931)] == [layer_pop] * 3 and
          paired(draw, 0xb47, 0x126e) and paired(draw, 0x1294, 0x1500) and paired(first, 0xd5, 0x931) and
          img[layer_wrap + 0xf:layer_wrap + 0x12] == bytes.fromhex('48 8b 1d') and
          layer_wrap + 0x16 + struct.unpack_from('<i', img, layer_wrap + 0x12)[0] == rva['ui/UiGlobal'] and
          img[layer_wrap + 0x32:layer_wrap + 0x36] == bytes([0x48, 0x8b, 0x4b, val['ui/owner.ctx']]) and
          layer_push is not None and img[layer_push + 0xf:layer_push + 0x12] == bytes.fromhex('48 8b f1') and
          img[layer_push + 0x19:layer_push + 0x1d] == bytes([0x48, 0x83, 0xc1, ld - 8]) and
          img[layer_push + 0x24:layer_push + 0x2b] == b'\x48\x8d\x96' + struct.pack('<I', ly) and
          u16 is not None and img[u16 + 0xd:u16 + 0x15] == bytes.fromhex('4c 8d 41 10 48 8b 51 08') and
          img[u16 + 0x20:u16 + 0x25] == bytes.fromhex('49 3b 10 76 22') and
          img[u16 + 0x25:u16 + 0x2d] == bytes.fromhex('48 8b 41 18 48 85 c0 74') and
          img[u16 + 0x47:u16 + 0x59] == bytes.fromhex('48 8b 53 08 48 8b 0b 0f b7 07 66 89 04 51 48 ff 43 08') and
          fatal_never_returns(u16 + 0x2e + img[u16 + 0x2d]),
          f'{build}: MapCanvasDraw pushes one sub-layer at a time on the UI context: the active layer appended to the '
          f'16-bit slice at +{ld - 8:#x} within capacity, else grown; without a change function the fatal error')
    gate = rva['ui/MapCanvasGridGate']
    cleanup = draw + 0x152b
    check(gate == draw + 0x56e and img[gate - 3:gate + 2] == bytes.fromhex('4d 85 e4 0f 84') and
          branch_targets(img, gate, gate + 6) == {cleanup} and
          not any(gate < t < gate + 6 for t in branch_targets(img, draw, cleanup)) and
          img[cleanup:cleanup + 4] == bytes.fromhex('48 8b 45 78') and
          img[cleanup + 0x34:cleanup + 0x3f] == bytes.fromhex('4d 85 e4 74 0b 8b 55 50 48 8b c8') and
          call_target(img, cleanup + 0x3f) == call_target(img, draw + 0x4fe),
          f'{build}: the tile resource JE reaches cleanup with r12 preserved for release')
    check(img[draw + 0x808:draw + 0x80c] == bytes.fromhex('49 8b 04 24') and
          img[draw + 0xa5c:draw + 0xa63] == bytes.fromhex('89 84 35 60 02 00 00') and
          img[draw + 0xa70:draw + 0xa78] == bytes.fromhex('48 8d 34 8d 00 00 00 00') and
          img[draw + 0xa83:draw + 0xa8a] == bytes.fromhex('89 84 35 f0 03 00 00') and
          img[draw + 0xa8c:draw + 0xa90] == bytes.fromhex('41 8b 0c 24') and
          img[draw + 0xa9d:draw + 0xaa2] == bytes.fromhex('45 3b 74 24 04'),
          f'{build}: the two u32 grid extents drive writes to tile arrays 400 bytes apart')
    for at, offset, tail in ((0xea2, 0x260, 0xf03), (0x1018, 0x3f0, 0x1077)):
        check(img[draw + at:draw + at + 12] == b'\x48\x8d\x8d' + struct.pack('<I', offset) + bytes.fromhex('ba 03 00 00 00')
              and bytes.fromhex('48 8d 89 80 00 00 00') in img[draw + at:draw + tail]
              and img[draw + tail:draw + tail + 3] == bytes.fromhex('0f 10 01'),
              f'{build}: tile table {offset:#x} supplies three 128-byte blocks and 16 bytes, 100 ids')
    # Only the terrain path reaches this pop. A normal return can mean streaming or shader inputs were absent.
    submit = rva['ui/MapFogLayer']
    check(h['root_of'](funcs, img, submit)[0] == draw and
          img[submit:submit + 7] == bytes.fromhex('48 8d 8d 10 17 00 00') and
          call_target(img, submit + 7) == rva['ui/SubLayerPop'] and
          call_target(img, submit - 5) == call_target(img, draw + 0x14f4) and
          img[submit - 0x15:submit - 0x12] == bytes.fromhex('48 8b cb'),
          f'{build}: terrain draw precedes the sub-layer pop with the draw list in rbx')
    check(call_target(img, draw + 0xab7) == rva['ui/GetUiDrawList'] and
          img[draw + 0xac5:draw + 0xac8] == bytes.fromhex('48 8b d8') and
          not any(submit <= t < submit + 7 for t in branch_targets(img, draw, submit + 0x40)) and
          branch_targets(img, draw + 0xb2a, draw + 0xb3e) == {submit + 12},
          f'{build}: the shader and material gates bypass the entire seven-byte terrain confirmation site')
    bind = call_target(img, submit - 0x2a)
    check(img[bind + 0xd1:bind + 0xd8] == bytes.fromhex('c6 83 2f 52 03 00 ff') and
          img[bind + 0xea:bind + 0xf1] == bytes.fromhex('66 89 83 30 52 03 00'),
          f'{build}: binding failure marks the flags and can leave the previous material index')
    pop = rva['ui/SubLayerPop']
    layers = hits_of(image, canvas_doc['symbols']['@map/canvas.layers']['find'][0]['pattern'])
    check(img[pop + 11] == 0xe9 and layers == [pop + 16 + struct.unpack_from('<i', img, pop + 12)[0]],
          f'{build}: the HUD sub-layer pop restores the caller layer on the active draw list')
    quad = call_target(img, submit - 5)
    check(img[quad + 0x9f:quad + 0xa6] == bytes.fromhex('44 89 93 1c 52 03 00') and
          img[quad + 0xb6:quad + 0xbd] == bytes.fromhex('c6 83 2e 52 03 00 00') and
          img[quad + 0x24d:quad + 0x254] == bytes.fromhex('66 ff 83 16 52 03 00'),
          f'{build}: the quad changes texture and flags and advances the command order')
    append = hits_of(image, canvas_doc['symbols']['@map/canvas.commands']['find'][0]['pattern'], quad, quad + 640)
    check(append == [quad + 0x211] and
          img[quad + 0x16a:quad + 0x170] == bytes.fromhex('0f 84 eb 00 00 00') and
          img[quad + 0x170:quad + 0x178] == bytes.fromhex('66 83 bb 28 52 03 00 00') and
          img[quad + 0x163:quad + 0x16a] == bytes.fromhex('66 39 83 2a 52 03 00') and
          img[quad + 0x20f:quad + 0x211] == bytes.fromhex('74 4a'),
          f'{build}: invalid scissor, zero shader and failed allocation skip the terrain command append')
    alloc, owner = call_target(img, draw + 0xaf8), call_target(img, draw + 0xb16)
    check(img[alloc:alloc + 5] == bytes.fromhex('48 8b 41 08 c3') and
          img[owner:owner + 4] == bytes.fromhex('48 8b 01 c3') and
          img[draw + 0xb4c:draw + 0xb4f] == bytes.fromhex('0f b7 17') and
          img[draw + 0x1299:draw + 0x129d] == bytes.fromhex('0f b7 57 10'),
          f'{build}: the map reads the draw list owner and allocator and selects the terrain and fog shaders')
    window = hits_of(image, canvas_doc['symbols']['@map/canvas.window']['find'][0]['pattern'])[0]
    check(call_target(img, draw + 0xb6) == window, f'{build}: MapCanvasDraw calls the measured window getter')
    lod = hits_of(image, canvas_doc['symbols']['@map/canvas.lod']['find'][0]['pattern'], draw, draw + 576)
    check(lod == [draw + 0x17d] and
          img[draw + 0x1d6:draw + 0x1dd] == bytes.fromhex('48 8d 81 40 f5 00 00') and
          img[draw + 0x23d:draw + 0x241] == bytes.fromhex('48 83 c2 1c'),
          f'{build}: the map detail rows are relative to their signed offset and have a 28-byte stride')
    for part in ('material', 'fog'):
        address = hits_of(image, canvas_doc['symbols']['@map/canvas.' + part]['find'][0]['pattern'])[0]
        check(h['root_of'](funcs, img, address)[0] == draw, f'{build}: the {part} test belongs to MapCanvasDraw')
    # MapCanvasDraw: rdi = the view from its prologue until it is reloaded with [menu/UiFrameCtx]; the reads in between
    view_reads, live, reload = set(), False, None
    for ins in md.disasm(bytes(img[draw:draw + 0x200]), draw):
        if ins.mnemonic == 'mov' and ins.op_str == 'rdi, rdx':
            live = True
            continue
        if live and re.match(r'(mov|lea|xor|pop|xchg|cmov\w*) (rdi|edi)\b', ins.mnemonic + ' ' + ins.op_str):
            m = re.match(r'rdi, qword ptr \[rip \+ (0x[0-9a-f]+)\]', ins.op_str)
            reload = ins.address + ins.size + int(m.group(1), 16) if m else -1
            break
        if live:
            for m in re.finditer(r'\[rdi(?: \+ (0x[0-9a-f]+))?\]', ins.op_str):
                view_reads.add(int(m.group(1) or '0', 16))
            check('rdi' not in re.sub(r'\[[^]]*\]', '', ins.op_str) or ins.op_str == 'rdx, rdi',
                  f'{build}: MapCanvasDraw {ins.address:#x} passes the view on only to its sub-layer callee')
    check(reload == rva['menu/UiFrameCtx'], f'{build}: MapCanvasDraw reloads rdi with [menu/UiFrameCtx] after its view reads')
    check(view_reads == {val['map/view.zoom'], val['map/view.fit']},
          f'{build}: MapCanvasDraw reads its view only at +zoom and +fit ({sorted(hex(x) for x in view_reads)})')
    callee = call_target(img, draw + 0xa1)
    reads = set()
    for ins in md.disasm(bytes(img[callee:callee + 0x400]), callee):
        if re.match(r'(mov|lea|xor|pop|xchg|cmov\w*) (rbx|ebx)\b', ins.mnemonic + ' ' + ins.op_str) and \
                ins.op_str != 'rbx, rdx':
            break
        for m in re.finditer(r'\[rbx \+ (0x[0-9a-f]+)\]', ins.op_str):
            reads.add(int(m.group(1), 16))
    check(img[draw + 0xa1] == 0xE8 and img[draw + 0x9b:draw + 0xa1] == b'\x48\x8b\xd7\x48\x8b\xcb' and
          reads == {val['map/view.zoom']},
          f'{build}: its sub-layer callee {callee:#x} (rcx scope, rdx view) reads the view only at +zoom')
    fit = rva['map/FitBase']
    check(struct.unpack_from('<f', img, fit)[0] == 2048.0, f'{build}: [map/FitBase] {fit:#x} is 2048.0')
    check(rva['menu/UiFrameCtx'] == struct.unpack_from('<i', img, draw + 0x21)[0] + draw + 0x25,
          f'{build}: MapCanvasDraw\'s frame context global is menu/UiFrameCtx')

    # 3. pan limits
    upd, merge, ret = rva['ui/MapViewUpdate'], rva['ui/MapViewUpdateMerge'], rva['ui/MapMenuViewUpdateReturn']
    end_upd = next(f[1] for f in funcs if f[0] == upd)
    sets, pops = [], []
    for ins in md.disasm(bytes(img[upd:end_upd]), upd):
        if re.match(r'(mov|lea|xchg|cmov\w*) rsi,', ins.mnemonic + ' ' + ins.op_str):
            sets.append((ins.address, ins.op_str))
        if ins.mnemonic == 'pop' and ins.op_str == 'rsi':
            pops.append(ins.address)
    check(sets == [(upd + 0x1e, 'rsi, rcx')] and len(pops) == 1 and pops[0] > merge,
          f'{build}: MapViewUpdate keeps the view in rsi (set once from rcx, popped once after the merge)')
    check(img[upd + 3:upd + 15] == bytes.fromhex('55535657415441554156 4157'.replace(' ', '')) and
          struct.unpack_from('<I', img, upd + 22)[0] == val['map/pan.frame'],
          f'{build}: 8 pushes then sub rsp, map/pan.frame: the return address is at rsp + {val["map/pan.frame"] + 0x40:#x}')
    tg = branch_targets(img, upd, end_upd)
    check(not any(merge < t < merge + 21 for t in tg), f'{build}: no branch lands inside the merge window (21 bytes)')
    win = list(md.disasm(bytes(img[merge:merge + 21]), merge))
    check(sum(i.size for i in win) == 21 and not any('rip' in i.op_str for i in win) and
          [i.mnemonic for i in win] == ['movss', 'movss', 'movaps', 'mulss'],
          f'{build}: the window is movss, movss, movaps, mulss (nothing rip-relative)')
    check(call_target(img, ret - 5) == upd and img[ret - 8:ret - 5] == b'\x48\x8b\xce',
          f'{build}: the menu\'s return pin {ret:#x} follows its `mov rcx, rsi; call MapViewUpdate`')
    half = None
    for ins in md.disasm(bytes(img[merge:merge + 0x50]), merge):
        m = re.match(r'xmm7, dword ptr \[rip \+ (0x[0-9a-f]+)\]', ins.op_str)
        if ins.mnemonic == 'movss' and m:
            half = struct.unpack_from('<f', img, ins.address + ins.size + int(m.group(1), 16))[0]
    check(half == 0.5, f'{build}: the visible rectangle after the merge is centred (half frame = {half})')


exes = sys.argv[1:] or [p for p in [os.environ.get('KILN_CLIENT_EXE')] +
                        [str(BIN / f'client-{b}/enshrouded.exe') for b in (27234833, 27410447)]
                        if p and Path(p).is_file()]
if not exes:
    print(f'map canvas/pan sigdb: {checks} passed; no client exe, the per-build checks skipped')
    sys.exit(0)
hs = helpers()
seen = set()
for exe in exes:
    if exe in seen:
        continue
    seen.add(exe)
    run(exe, hs)
print(f'map canvas/pan sigdb: {checks} passed, 0 failed')
