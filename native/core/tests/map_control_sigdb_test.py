#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.map v2's control (sigdb/symbols/client.d/map-control.json, GitHub issue 178) on explicit
read-only client exes; nothing is run and no file is changed.

    python3 -I native/core/tests/map_control_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and the measured clients under /mnt/Dongus/kiln-wave/sfi/out/binaries
(26430625, 27054636, 27063612, 27093864, 27234833, 27410447) when they exist; a missing exe is skipped, and with none the test is (Capstone is
needed only when there is an exe). Per exe:
  1. the composed client set resolves map.close, map.tabs and map.open; each of their patterns matches exactly once;
     the build is in each feature's qualification and its measured constants are this exe's;
  2. ui/HudMenuCloseTest is `test bl, bl` right after `or bl, al` and a call of the tab-key function the
     @ui/HudMenuTabKeys.tabs probe sits in; its je skips, its fallthrough writes the menu state's {shown 0, closing 1}
     (`mov word [r14|r15 + 8], 0x100`) and loads ui/ConfirmUiApp (the UiApp toggleHudScreen takes);
  3. ui/HudMenuTabRead reads the tab through rcx = GameUiData + map/menu.tab, switches on it over 0..map/menu.tab_last
     through a jump table, and the case map/tab.map calls the map menu, the only caller of MapCanvas, the only caller of
     ui/MapCanvasDraw (kiln.map v1's link); the tab-key function writes the same field;
  4. ui/EntityScreenToggle is toggleHudScreen: it appends the command {1, type} ("[GameUi] toggleHudScreen to %k");
  5. both mids' windows (5- and 14-byte jumps) are whole instructions and nothing in the HUD menu branches into them;
  6. keen::HudScreenType names InGame, InGameMenu and Map in the build's reflection dump (sigdb/types/client);
  7. centre and zoom (map.center, map.zoom; map-178-center): the map menu calls its input handler and right after it the
     view update with the same view block; the input handler calls ui/MapViewFocus with a point it builds as the game's
     map metres (x / size.x * size.x, (1 - z / size.z) * size.z) and r8 = 0; ui/MapViewFocus folds the zoom pivot (the
     game's recentre leaf), sets the view's base point from *rdx and stamps map/view.focus_time with the UI time; the
     view update reads that time and every zoom field Kiln writes (map/view.zoom_mode, zoom_index, zoom_from, zoom_time,
     step_count); the four @ui/MapZoomStep.fields matches lie in one function, the zoom buttons, which the canvas input
     the input handler calls calls, and which writes the same fields (the step index through zoom_index, mode 1, the
     time, the zoom it starts from).
"""
import copy
import hashlib
import json
import os
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {'5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': 26430625,
         '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': 27054636,
         '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': 27063612,
         '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': 27093864,
         '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
         '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447}
FEATURES = ('map.close', 'map.tabs', 'map.open', 'map.center', 'map.zoom')
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def cs_imm(n):
    """a displacement as Capstone prints it (decimal up to 9)"""
    return str(n) if 0 <= n <= 9 else f'{n:#x}'


def pdata(img_bytes, image):
    """the exception directory's functions (begin, end, unwind), sorted"""
    pe = struct.unpack_from('<I', img_bytes, 0x3C)[0]
    rva, size = struct.unpack_from('<II', img_bytes, pe + 24 + 112 + 3 * 8)
    out = []
    for i in range(0, size, 12):
        b, e, u = struct.unpack_from('<III', image.img, rva + i)
        if b and e > b:
            out.append((b, e, u))
    return sorted(out)


def root_of(funcs, img, rva):
    f = next((f for f in funcs if f[0] <= rva < f[1]), None)
    for _ in range(20):
        if not f or not (img[f[2]] >> 3) & 4:
            return f
        cnt = img[f[2] + 2]
        beg = struct.unpack_from('<I', img, f[2] + 4 + ((cnt + 1) & ~1) * 2)[0]
        f = next((g for g in funcs if g[0] <= beg < g[1]), None)
    return f


def chunks(funcs, img, root):
    return [f for f in funcs if abs(f[0] - root) < 0x8000 and (root_of(funcs, img, f[0]) or (0,))[0] == root]


def calls_to(image, target):
    img, out = image.img, []
    i, hi = image.text_va, image.text_va + len(image.text)
    while True:
        i = img.find(b'\xe8', i, hi)
        if i < 0:
            return out
        if i + 5 + struct.unpack_from('<i', img, i + 1)[0] == target:
            out.append(i)
        i += 1


def run(exe):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    if not build:
        print(f'map control sigdb: {exe} is not a measured client ({sha[:8]}): skipped')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    img = image.img
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    md.detail = True
    funcs = pdata(raw, image)
    parts = {name: doc for name, doc, _ in compose('client')}
    ctl = parts['map-control.json']
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    check(all(feats.get(f) for f in FEATURES), f'{build}: map.close, map.tabs, map.open, map.center, map.zoom resolve')
    for name, sym in ctl['symbols'].items():
        for st in sym['find']:
            rx, _, _ = parse(st['pattern'])
            hits, i = 0, image.text_va
            while True:
                m = rx.search(img, i, image.text_va + len(image.text))
                if not m:
                    break
                hits += 1
                i = m.start() + 1
            check(hits == 1, f'{build}: {name}\'s pattern matches exactly once ({hits})')
    c = {n: consts[n]['value'] for n in ctl['constants']}
    for f in FEATURES:
        q = ctl['features'][f]['qualification']
        b = next((b for b in q['builds'] if b['exe_sha256'] == sha), None)
        check(b is not None and b['steam_build'] == build, f'{build}: {f} is qualified for this build')
        for n, v in b.get('constants', {}).items():
            check(consts[n]['value'] == v, f'{build}: {f}\'s measured {n} = {v} is this exe\'s')
    sym = {n: found[n]['rva'] for n in ('ui/HudMenuCloseTest', 'ui/HudMenuTabRead', 'ui/ConfirmUiApp',
                                        'ui/EntityScreenToggle', 'ui/MapCanvasDraw', 'ui/ConfirmFrameInsert')}
    # a probe (@) keeps no address in the resolver's results: its one match is found again
    rx, _, _ = parse(ctl['symbols']['@ui/HudMenuTabKeys.tabs']['find'][0]['pattern'])
    keys_at = rx.search(img, image.text_va, image.text_va + len(image.text)).start()
    keys_fn = root_of(funcs, img, keys_at)[0]

    # 2. the close decision
    close = sym['ui/HudMenuCloseTest']
    ins = list(md.disasm(img[close - 7:close + 32], close - 7))
    text = [f'{i.mnemonic} {i.op_str}' for i in ins]
    check(text[0].startswith('call ') and ins[0].operands[0].imm == keys_fn and text[1] == 'or bl, al' and
          text[2] == 'test bl, bl' and ins[3].mnemonic == 'je',
          f'{build}: call tabKeys {keys_fn:#x}; or bl, al; test bl, bl; je (the close decision)')
    mov_app = ins[4]
    check(mov_app.mnemonic == 'mov' and mov_app.op_str.startswith('rcx, qword ptr [rip') and
          mov_app.address + mov_app.size + mov_app.operands[1].mem.disp == sym['ui/ConfirmUiApp'],
          f'{build}: its set branch loads UiApp (ui/ConfirmUiApp {sym["ui/ConfirmUiApp"]:#x})')
    state_write = [i for i in ins[5:8] if i.mnemonic == 'mov' and i.op_str in ('word ptr [r14 + 8], 0x100',
                                                                                'word ptr [r15 + 8], 0x100')]
    check(len(state_write) == 1, f'{build}: and writes the menu state {{shown 0, closing 1}} ({state_write[0].op_str})')
    menu = root_of(funcs, img, close)[0]
    menu_chunks = chunks(funcs, img, menu)

    # 3. the tab read and its jump table
    tab = sym['ui/HudMenuTabRead']
    ins = list(md.disasm(img[tab - 16:tab + 40], tab - 16))
    text = [f'{i.mnemonic} {i.op_str}' for i in ins]
    i0 = next(k for k, i in enumerate(ins) if i.address == tab)
    check(ins[i0 - 3].mnemonic == 'lea' and ins[i0 - 3].operands[1].mem.disp == c['map/menu.tab'] and
          text[i0 - 1] == 'cmovne rcx, rax' and text[i0] == 'movzx eax, byte ptr [rcx]' and
          text[i0 + 1] == f'cmp eax, {c["map/menu.tab_last"]}' and ins[i0 + 2].mnemonic == 'ja',
          f'{build}: rcx = GameUiData + {c["map/menu.tab"]:#x}; movzx eax, byte [rcx]; cmp eax, '
          f'{c["map/menu.tab_last"]}; ja')
    lea_base, load, add, jmp = ins[i0 + 3:i0 + 7]
    base = lea_base.address + lea_base.size + lea_base.operands[1].mem.disp
    table = load.operands[1].mem.disp
    check(base == 0 and load.mnemonic == 'mov' and add.mnemonic == 'add' and jmp.mnemonic == 'jmp',
          f'{build}: a jump table at {table:#x} (image-relative)')
    case = struct.unpack_from('<I', img, table + 4 * c['map/tab.map'])[0]
    draw_callers = calls_to(image, sym['ui/MapCanvasDraw'])
    canvas = root_of(funcs, img, draw_callers[0])[0]
    canvas_callers = calls_to(image, canvas)
    map_menu = root_of(funcs, img, canvas_callers[0])[0]
    case_calls = [i.operands[0].imm for i in md.disasm(img[case:case + 24], case)
                  if i.mnemonic == 'call' and i.operands[0].type == X86_OP_IMM]
    check(len(draw_callers) == 1 and len(canvas_callers) == 1 and case_calls[:1] == [map_menu] and
          calls_to(image, map_menu) and all(root_of(funcs, img, x)[0] == menu for x in calls_to(image, map_menu)),
          f'{build}: case {c["map/tab.map"]} calls the map menu {map_menu:#x}, the only caller of MapCanvas '
          f'{canvas:#x}, the only caller of MapCanvasDraw; the HUD menu {menu:#x} is its only caller')
    tab_names = ('map', 'journal', 'crafting', 'inventory', 'character', 'skills')
    tab_vals = [c[f'map/tab.{n}'] for n in tab_names]
    all_cases = [struct.unpack_from('<I', img, table + 4 * k)[0] for k in range(c['map/menu.tab_last'] + 1)]
    tab_targets = [all_cases[v] for v in tab_vals if 0 <= v <= c['map/menu.tab_last']]
    other_map_callers = [k for k, target in enumerate(all_cases) if k != c['map/tab.map'] and
                         any(i.mnemonic == 'call' and i.operands and i.operands[0].type == X86_OP_IMM and
                             i.operands[0].imm == map_menu for i in md.disasm(img[target:target + 32], target))]
    check(len(tab_targets) == len(tab_names) and len(set(tab_targets)) == len(tab_names) and not other_map_callers,
          f'{build}: all {len(tab_names)} switchable tabs have distinct jump-table targets and only case '
          f'{c["map/tab.map"]} calls the map menu')
    tab_lea_addr = ins[i0 - 3].address
    early_tab_reads = []
    early_tab_writes = 0
    for b, e, _ in menu_chunks:
        chunk_ins = list(md.disasm(img[b:e], b))
        for idx, i in enumerate(chunk_ins):
            if i.address >= tab or i.address == tab_lea_addr:
                continue
            if not any(op.type == X86_OP_MEM and op.mem.disp == c['map/menu.tab'] for op in i.operands):
                continue
            tail = [f'{j.mnemonic} {j.op_str}' for j in chunk_ins[idx + 1:idx + 4]]
            if i.mnemonic == 'lea' and any(s.startswith('mov qword ptr [rcx], ') for s in tail):
                early_tab_writes += 1
            else:
                early_tab_reads.append(f'{i.address:#x}: {i.mnemonic} {i.op_str}')
    check(early_tab_writes > 0 and not early_tab_reads,
          f'{build}: HUD menu has {early_tab_writes} write-only initialisations of GameUiData+{c["map/menu.tab"]:#x} '
          f'and no reads before HudMenuTabRead ({early_tab_reads})')
    keys_text = img[keys_fn:keys_fn + 0x400]
    off = struct.pack('<I', c['map/menu.tab'])
    off_less = struct.pack('<I', c['map/menu.tab'] - 0x10)
    check(off in keys_text and off_less in keys_text,
          f'{build}: the tab-key function {keys_fn:#x} writes the same GameUiData field ({c["map/menu.tab"]:#x})')

    # 4. toggleHudScreen
    tog = sym['ui/EntityScreenToggle']
    ti = [f'{i.mnemonic} {i.op_str}' for i in md.disasm(img[tog:tog + 0x160], tog)]
    s_at = img.find(b'[GameUi] toggleHudScreen to %k\0')
    refs = [i for i in md.disasm(img[tog:tog + 0x160], tog) if i.mnemonic == 'lea' and '[rip' in i.op_str and
            i.address + i.size + i.operands[1].mem.disp == s_at]
    check('mov word ptr [rdi], 1' in ti and 'mov byte ptr [rdi + 1], sil' in ti and len(refs) == 1,
          f'{build}: ui/EntityScreenToggle {tog:#x} appends {{1, type}} and logs "toggleHudScreen to %k"')

    # 5. the mids' windows
    for name, at in (('ui/HudMenuCloseTest', close), ('ui/HudMenuTabRead', tab)):
        n, whole = 0, []
        for i in md.disasm(img[at:at + 32], at):
            whole.append(i.address)
            n += i.size
            if n >= 14:
                break
        into = []
        for b, e, _ in menu_chunks:
            for i in md.disasm(img[b:e], b):
                if (i.mnemonic.startswith('j') or i.mnemonic == 'call') and i.operands and i.operands[0].type == X86_OP_IMM:
                    if at < i.operands[0].imm < at + n:
                        into.append(i.address)
        check(n >= 14 and not into,
              f'{build}: {name}\'s window ({n} bytes of whole instructions) has no branch into it')
    check(sym['ui/ConfirmFrameInsert'] > 0, f'{build}: GameUiFrame\'s insertion point resolves (ui.confirm\'s, qualified)')

    # 6. the HUD screen names
    types = json.loads((ROOT / f'sigdb/types/client/{sha}.json').read_text())['types']
    hud = next(t for t in types if t.get('qualifiedName') == 'keen::HudScreenType')
    names = {v['name']: v['value'] for v in hud['values']}
    check({'InGame', 'InGameMenu', 'Map'} <= set(names), f'{build}: keen::HudScreenType names InGame, InGameMenu, Map')

    # 7. centre and zoom
    focus = found['ui/MapViewFocus']['rva']
    vc = {n: consts[n]['value'] for n in ('map/view.size', 'map/view.zoom', 'map/view.focus_time', 'map/view.step_count',
                                          'map/view.steps', 'map/view.zoom_index', 'map/view.zoom_mode',
                                          'map/view.zoom_from', 'map/view.zoom_time')}

    def calls_in(root):
        out = []
        for b, e, _ in chunks(funcs, img, root):
            out += [i for i in md.disasm(img[b:e], b)]
        return sorted(out, key=lambda i: i.address)

    menu_ins = calls_in(map_menu)
    focus_callers = {root_of(funcs, img, x)[0] for x in calls_to(image, focus)}
    pair = None
    for k, i in enumerate(menu_ins[:-2]):
        if i.mnemonic == 'call' and i.operands[0].type == X86_OP_IMM and i.operands[0].imm in focus_callers:
            mov, nxt = menu_ins[k + 1], menu_ins[k + 2]
            if mov.mnemonic == 'mov' and mov.op_str.startswith('rcx, r') and nxt.mnemonic == 'call':
                pair = (i.operands[0].imm, nxt.operands[0].imm, mov.op_str.split(', ')[1])
    check(pair is not None, f'{build}: the map menu calls its input handler, then the view update with the view block '
                            f'({pair and hex(pair[0])}, {pair and hex(pair[1])}, rcx = {pair and pair[2]})')
    handler, update, _ = pair
    size_x, size_z = vc['map/view.size'], vc['map/view.size'] + 4
    built = []
    for x in calls_to(image, focus):
        if root_of(funcs, img, x)[0] != handler:
            continue
        pre = [f'{i.mnemonic} {i.op_str}' for i in md.disasm(img[x - 0x50:x], x - 0x50)]
        if ('xor r8d, r8d' in pre and any(s.startswith('divss') and s.endswith(f'+ {size_x:#x}]') for s in pre) and
                any(s.startswith('divss') and s.endswith(f'+ {size_z:#x}]') for s in pre)):
            built.append(x)
    check(built, f'{build}: the input handler calls ui/MapViewFocus {focus:#x} with (x / size.x * size.x, (1 - z / '
                 f'size.z) * size.z) and r8 = 0 (at {[hex(x) for x in built]})')
    fi = list(md.disasm(img[focus:focus + 0x100], focus))
    ft = [f'{i.mnemonic} {i.op_str}'.strip() for i in fi]
    end = next(k for k, s in enumerate(ft) if s == 'ret')
    fcalls = [i.operands[0].imm for i in fi[:end] if i.mnemonic == 'call']  # the pad test, the fold, the UI time
    fold = fcalls[1]
    fold_text = [f'{i.mnemonic} {i.op_str}'.strip() for i in md.disasm(img[fold:fold + 0x80], fold)]
    check('movss xmm1, dword ptr [rcx + 0x20]' in fold_text and 'ret' in fold_text and
          any(s.startswith('mov qword ptr [rcx + 0x18') and s.endswith('], rax') for s in fold_text),
          f'{build}: ui/MapViewFocus folds the zoom pivot first (the recentre leaf {fold:#x}: centre from +0x20, pivot 0)')
    check('movsd xmm0, qword ptr [rdi]' in ft[:end] and 'movsd qword ptr [rbx + 0x30], xmm0' in ft[:end] and
          f'mov qword ptr [rbx + {vc["map/view.focus_time"]:#x}], rcx' in ft[end - 5:end],
          f'{build}: and sets the base point from *rdx and map/view.focus_time ({vc["map/view.focus_time"]:#x}) to the UI time')
    ut = [f'{i.mnemonic} {i.op_str}' for i in calls_in(update)]
    need = {'focus_time': f'+ {vc["map/view.focus_time"]:#x}]', 'zoom_mode': f'+ {vc["map/view.zoom_mode"]:#x}]',
            'zoom_index': f'+ {vc["map/view.zoom_index"]:#x}]', 'zoom_from': f'+ {vc["map/view.zoom_from"]:#x}]',
            'zoom_time': ' + 8]', 'step_count': f'+ {vc["map/view.step_count"]:#x}]'}
    missing = [k for k, v in need.items() if not any(v in s for s in ut)]
    check(not missing, f'{build}: the view update {update:#x} reads the glide time and every zoom field Kiln writes '
                       f'(missing: {missing})')
    rx_parts = ctl['symbols']['@ui/MapZoomStep.fields']['find']
    at = []
    for st in rx_parts:
        rx, _, _ = parse(st['pattern'])
        at.append(rx.search(img, image.text_va, image.text_va + len(image.text)).start())
    zoom_fn = {root_of(funcs, img, a)[0] for a in at}
    canvas_input = {root_of(funcs, img, x)[0] for x in calls_to(image, next(iter(zoom_fn)))}
    handler_calls = {i.operands[0].imm for i in calls_in(handler) if i.mnemonic == 'call' and
                     i.operands[0].type == X86_OP_IMM}
    check(len(zoom_fn) == 1 and canvas_input & handler_calls,
          f'{build}: the zoom fields come from one function {next(iter(zoom_fn)):#x} (the zoom buttons), called by the '
          f'canvas input {[hex(x) for x in canvas_input & handler_calls]} the input handler calls')
    zt = [f'{i.mnemonic} {i.op_str}' for i in calls_in(next(iter(zoom_fn)))]
    check(f'mov byte ptr [rdi + {vc["map/view.zoom_mode"]:#x}], 1' in zt and
          f'mov rcx, qword ptr [rdi + {vc["map/view.zoom_index"]:#x}]' in zt and
          f'mov qword ptr [rdi + {cs_imm(vc["map/view.zoom_time"])}], rcx' in zt and
          f'mov dword ptr [rdi + {vc["map/view.zoom_from"]:#x}], eax' in zt and
          f'movzx eax, byte ptr [rdi + {vc["map/view.step_count"]:#x}]' in zt,
          f'{build}: and it writes them on a step: mode {vc["map/view.zoom_mode"]:#x} = 1, the index through '
          f'{vc["map/view.zoom_index"]:#x}, the time +{vc["map/view.zoom_time"]:#x}, the zoom it starts from '
          f'{vc["map/view.zoom_from"]:#x}')
    check(8 <= vc['map/view.step_count'] - vc['map/view.steps'] <= 32 and vc['map/view.zoom'] < vc['map/view.steps'],
          f'{build}: the zoom steps (floats at {vc["map/view.steps"]:#x}) end before their count byte '
          f'{vc["map/view.step_count"]:#x}')


exes = sys.argv[1:] or [p for p in [os.environ.get('KILN_CLIENT_EXE')] +
                        [str(BIN / f'client-{b}/enshrouded.exe') for b in (26430625, 27054636, 27063612, 27093864, 27234833, 27410447)]
                        if p and Path(p).is_file()]
if not exes:  # a runner without the read-only exes (and maybe without Capstone): nothing to read
    print('map control sigdb: no client exe, skipped')
    sys.exit(0)
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86 import X86_OP_IMM, X86_OP_MEM  # noqa: E402
seen = set()
for exe in exes:
    if exe in seen:
        continue
    seen.add(exe)
    run(exe)
print(f'map control sigdb: {checks} passed, 0 failed' if checks else 'map control sigdb: no client exe, skipped')
