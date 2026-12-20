#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""items.storage.carried: the game code the carried pairs rest on, read from static copies of the game; never run.

    python3 -I native/services/items/tests/carried_sigdb_test.py [--require-all]

Needs capstone and pefile. Without an archived executable that build is skipped with a message (exit 0);
--require-all fails instead, and also when the current client 27410447 or server 27410843 was not checked.

Kiln pairs a saved record with a live item entity only where the game's own converter wrote or read that record
(native/services/items/carried_map.h, docs/re/player-storage.md "Carried pairs"). This test pins, on every build whose
sigdb record names the converters and qualifies the character layout, and whose executable is archived
(sfi/out/binaries or the exe cache), what that rests on:

  characters/Capture  calls one helper exactly 16 times, the k-th with r9 = character + equip0 + k * stride of the owned
                      optionals; that helper marks the optional present and hands that same pointer to
                      items/RecordFromStack as the record (rdx), its only call of it.
                      It calls one page walker exactly twice, with rdx = the character, r8 = its main / backpack page
                      range and r9 = its record list; the walker grows the list by one element, then hands
                      items/RecordFromStack that new last element (its only call), or no record at all when growing
                      failed.
  characters/JoinApply calls items/PageBuilder exactly three times: the worn records' temporary list, then the main and
                      the backpack ranges of the read character with a view {ptr, len} copied from that character's
                      own record list (frame + list, frame + list + 8).
  items/PageBuilder   hands items/PideFromRecord (its only call of it) the element list.ptr + (range.first + j) * 0x38
                      and keeps the item entity it returns.

What it cannot prove: the order of these calls at run time and that nothing else converts inside the two scopes
(storage.cpp refuses a map for any conversion it cannot place); a real capture and join need the server lab. The
symbols themselves are qualified by storage_sigdb_test.py; this test reads their addresses from the build records.
"""
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
REQUIRED = {('server', 27410843), ('client', 27410447)}
SYMBOLS = ('characters/Capture', 'characters/JoinApply', 'items/RecordFromStack', 'items/PideFromRecord',
           'items/PageBuilder')
STRUCT = ('characters/struct.equip0', 'characters/struct.equip1', 'characters/struct.main_pages',
          'characters/struct.extra_pages', 'characters/struct.list', 'items/record.stride')
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)


def exe_for(side, build, sha):
    cache = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache')) / (sha + '.exe')
    if cache.is_file():
        return cache
    name = 'enshrouded_server.exe' if side == 'server' else 'enshrouded.exe'
    path = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries') / f'{side}-{build}' / name
    return path if path.is_file() else None


class Code:
    def __init__(self, path):
        import capstone
        import pefile
        pe = pefile.PE(str(path), fast_load=True)
        self.img = pe.get_memory_mapped_image()
        d = pe.OPTIONAL_HEADER.DATA_DIRECTORY[3]
        self.pdata = sorted(struct.iter_unpack('<III', self.img[d.VirtualAddress:d.VirtualAddress + d.Size]))
        self.md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)

    def owner(self, unwind):
        """The function an unwind entry belongs to: chained entries (UNW_FLAG_CHAININFO) name their parent."""
        for _ in range(8):
            info = self.img[unwind]
            if not (info >> 3) & 4:
                return None
            codes = self.img[unwind + 2]
            at = unwind + 4 + 2 * (codes + (codes & 1))
            begin, _, unwind = struct.unpack_from('<III', self.img, at)
            if not (self.img[unwind] >> 3) & 4:
                return begin
        return None

    def extent(self, rva):
        """The end of the function at rva: its unwind entry and the contiguous entries chained to it."""
        for i, (a, b, _) in enumerate(self.pdata):
            if a == rva:
                end = b
                for c, e, u in self.pdata[i + 1:]:
                    if c != end or self.owner(u) != rva:
                        break
                    end = e
                return end
        raise AssertionError(f'no unwind entry at {rva:#x}')

    def body(self, rva):
        """The function's primary chunk as (address, mnemonic, operands)."""
        end = self.extent(rva)
        return [(a, op, args) for a, _, op, args in self.md.disasm_lite(self.img[rva:end], rva)]

    def calls(self, ins, target):
        return [k for k, (_, op, args) in enumerate(ins) if op == 'call' and args == hex(target)]


def last_write(ins, k, reg, window=16):
    for a, op, args in reversed(ins[max(0, k - window):k]):
        if args.startswith(reg + ','):
            return op, args.split(',', 1)[1].strip()
    return None


def disp(text):
    """'[rsi + 0x1a68]' -> ('rsi', 0x1a68); '[rbx]' -> ('rbx', 0); 'rbx' -> ('rbx', 0)."""
    m = re.fullmatch(r'(?:qword ptr )?\[(\w+)(?: ([+-]) (0x[0-9a-f]+|\d+))?\]|(\w+)', text)
    check(m is not None, f'operand {text!r}')
    if m.group(4):
        return m.group(4), 0
    value = int(m.group(3), 0) if m.group(3) else 0
    return m.group(1), -value if m.group(2) == '-' else value


def verify(side, build, record, path):
    s, c = record['symbols'], record['constants']
    capture, join, from_stack, from_record, builder = (int(s[n], 16) for n in SYMBOLS)
    equip0, equip1 = int(c['characters/struct.equip0'], 16), int(c['characters/struct.equip1'], 16)
    main, extra = int(c['characters/struct.main_pages'], 16), int(c['characters/struct.extra_pages'], 16)
    lst, stride = int(c['characters/struct.list'], 16), int(c['items/record.stride'], 16)
    check(stride == 0x38, f'{side} {build}: record stride')
    code = Code(path)
    tag = f'{side} {build}'

    # Capture: the worn helper, 16 calls, the k-th with r9 = base + k * optional stride, base = character + equip0
    ins = code.body(capture)
    targets = {}
    for _, op, args in ins:
        if op == 'call' and args.startswith('0x'):
            targets[int(args, 16)] = targets.get(int(args, 16), 0) + 1
    worn = [t for t, n in targets.items() if n == 16]
    check(len(worn) == 1, f'{tag}: Capture calls exactly one function 16 times ({[hex(t) for t in worn]})')
    worn = worn[0]
    sites = code.calls(ins, worn)
    base = None
    for k, at in enumerate(sites):
        w = last_write(ins, at, 'r9')
        check(w is not None, f'{tag}: worn call {k} sets r9')
        op, src = w
        reg, off = (src, 0) if op == 'mov' else disp(src)
        check(op in ('mov', 'lea') and off == k * (equip1 - equip0), f'{tag}: worn call {k}: r9 = {src}')
        check(base in (None, reg), f'{tag}: worn calls share one base register')
        base = reg
    character = None
    for _, op, args in ins[:sites[0]]:
        if op == 'lea' and args.startswith(base + ','):
            character, off = disp(args.split(',', 1)[1].strip())
            check(off == equip0, f'{tag}: worn base = character + equip0 ({args})')
    check(character is not None, f'{tag}: the worn base comes from the character')

    # the worn helper: r9 kept in a register, marked present, handed to RecordFromStack as the record
    helper = code.body(worn)
    keep = next((args.split(',')[0] for _, op, args in helper[:16] if op == 'mov' and args.endswith(', r9')), None)
    check(keep is not None, f'{tag}: the worn helper keeps r9')
    at = code.calls(helper, from_stack)
    check(len(at) == 1, f'{tag}: the worn helper calls RecordFromStack once')
    w = last_write(helper, at[0], 'rdx')
    check(w == ('mov', keep), f'{tag}: the worn helper passes the optional as the record ({w})')
    check(any(op == 'mov' and args == f'byte ptr [{keep} + 0x38], 1' for _, op, args in helper[:at[0]]),
          f'{tag}: the worn helper marks the optional present')

    # Capture: the page walker, twice, rdx = character, r8 = main / backpack range, r9 = the list
    walker = [t for t, n in targets.items() if n == 2 and t != worn and
              all(last_write(ins, k, 'r9') == ('lea', f'[{character} + {lst:#x}]') for k in code.calls(ins, t))]
    check(len(walker) == 1, f'{tag}: one page walker ({[hex(t) for t in walker]})')
    walker = walker[0]
    ranges = [last_write(ins, k, 'r8') for k in code.calls(ins, walker)]
    check(ranges == [('lea', f'[{character} + {main:#x}]'), ('lea', f'[{character} + {extra:#x}]')],
          f'{tag}: walker ranges {ranges}')
    check(all(last_write(ins, k, 'rdx') == ('mov', character) for k in code.calls(ins, walker)),
          f'{tag}: walker gets the character')

    # the walker: grow by one, then the new last element is the record; a failed growth passes none
    body = code.body(walker)
    vec = next((args.split(',')[0] for _, op, args in body[:24] if op == 'mov' and args.endswith(', r9')), None)
    check(vec is not None, f'{tag}: the walker keeps the list')
    at = code.calls(body, from_stack)
    check(len(at) == 1, f'{tag}: the walker calls RecordFromStack once')
    tail = body[max(0, at[0] - 48):at[0]]
    text = [f'{op} {args}' for _, op, args in tail]
    i_mul = next((i for i, t in enumerate(text) if re.fullmatch(r'imul rdx, (\w+), 0x38', t)), None)
    check(i_mul is not None and text[i_mul + 1] == f'add rdx, qword ptr [{vec}]', f'{tag}: record = list.ptr + len * 0x38')
    count = re.fullmatch(r'imul rdx, (\w+), 0x38', text[i_mul]).group(1)
    check(any(t == f'mov {count}, qword ptr [{vec} + 8]' for t in text[:i_mul]), f'{tag}: len = the list length before growing')
    check(f'inc qword ptr [{vec} + 8]' in text[i_mul:], f'{tag}: the length grows before the conversion')
    check('xor edx, edx' in text[:i_mul], f'{tag}: a failed growth converts into no record')
    check(not any(re.match(r'(mov|lea|add|sub|xor|imul) (rdx|edx),', t) for t in text[text.index(f'inc qword ptr [{vec} + 8]'):]),
          f'{tag}: rdx unchanged up to the call')

    # JoinApply: three page builds; main and backpack from the read character's own list
    ins = code.body(join)
    sites = code.calls(ins, builder)
    check(len(sites) == 3, f'{tag}: JoinApply builds three pages ({len(sites)})')
    frame = None
    for n, at in enumerate(sites):
        window = ins[max(0, at - 40):at]
        args = {}
        for addr, op, a in window:
            m = re.fullmatch(r'qword ptr \[rsp \+ (0x2[08])\], rax', a) if op == 'mov' else None
            if m:
                # the lea rax just before this store
                prev = [x for x in window if x[0] < addr and x[1] == 'lea' and x[2].startswith('rax,')]
                args[m.group(1)] = disp(prev[-1][2].split(',', 1)[1].strip()) if prev else None
        rng, view = args.get('0x20'), args.get('0x28')
        check(rng and view and rng[0] == 'rbp' and view[0] == 'rbp', f'{tag}: page build {n} args {args}')
        copies = [(op, a) for _, op, a in window if op == 'mov' and a.startswith(f'qword ptr [rbp - {-view[1]:#x}]') or
                  op == 'mov' and a.startswith(f'qword ptr [rbp - {-view[1] - 8:#x}]')]
        loads = {re.match(r'rax, qword ptr \[rbp \+ (0x[0-9a-f]+)\]', a).group(1) for _, op, a in window
                 if op == 'mov' and re.match(r'rax, qword ptr \[rbp \+ 0x[0-9a-f]+\]', a)}
        if n == 0:
            continue  # the worn records' temporary list: matched by content in carried_map.h, never by address
        here = rng[1] - (main if n == 1 else extra)
        check(frame in (None, here), f'{tag}: one read character for both ranges')
        frame = here
        check(f'{frame + lst:#x}' in loads and f'{frame + lst + 8:#x}' in loads and len(copies) >= 2,
              f'{tag}: page build {n} walks the read character\'s list (frame {frame:#x})')

    # PageBuilder: PideFromRecord gets list.ptr + (range.first + j) * 0x38
    body = code.body(builder)
    at = code.calls(body, from_record)
    check(len(at) == 1, f'{tag}: PageBuilder calls PideFromRecord once')
    w = last_write(body, at[0], 'rcx', 40)
    check(w is not None and w[0] == 'mov', f'{tag}: PideFromRecord record register ({w})')
    rec = w[1]
    text = [f'{op} {args}' for _, op, args in body[:at[0]]]
    i_mul = max(i for i, t in enumerate(text) if re.fullmatch(rf'imul {rec}, (\w+), 0x38', t))
    check(re.fullmatch(rf'add {rec}, \w+', text[i_mul + 1]) is not None, f'{tag}: record = list.ptr + index * 0x38')
    check(re.fullmatch(r'add eax, \w+', text[i_mul - 1]) and text[i_mul - 2] == 'mov eax, dword ptr [rax + 4]',
          f'{tag}: index = range.first + j')
    after = body[at[0] + 1]
    check(after[1] == 'mov' and after[2].endswith(', eax'), f'{tag}: PageBuilder keeps the built item entity')
    print(f'PASS {tag}: Capture worn x16 + walker x2, JoinApply pages x3 from frame {frame:#x}', flush=True)


def main():
    require_all = '--require-all' in sys.argv
    seen = set()
    for f in sorted((ROOT / 'sigdb/builds').glob('*/*.json')):
        record = json.loads(f.read_text())
        side, build = record.get('side'), record.get('steam_build')
        if not all(n in record.get('symbols', {}) for n in SYMBOLS):
            continue
        if not all(n in record.get('constants', {}) for n in STRUCT):
            check((side, build) not in REQUIRED, f'{side} {build}: characters/struct.* missing')
            print(f'SKIP {side} {build}: no characters/struct.* (player storage is not qualified there)')
            continue
        path = exe_for(side, build, record['sha256'])
        if path is None:
            check(not require_all, f'{side} {build}: archived executable absent')
            print(f'SKIP {side} {build}, archived executable absent')
            continue
        check(hashlib.sha256(path.read_bytes()).hexdigest() == record['sha256'], f'{side} {build}: exe sha256')
        verify(side, build, record, path)
        seen.add((side, build))
    check(not require_all or REQUIRED <= seen, f'current builds checked: {sorted(seen)}')
    print(f'carried_sigdb_test: {checks} checks, {len(seen)} builds', flush=True)


if __name__ == '__main__':
    main()
