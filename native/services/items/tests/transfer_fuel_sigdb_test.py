#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""KR-3B7E (Kiln 32.38): the game's own quick stack and move all transactions carry no Fuel accessor. Read-only static
copies of the executables, never run.

kiln.items' transfer hooks read the game's transaction with access_from_tx, which up to 32.38 needed all seven accessor
words, Fuel (tx[7]) among them, on the first transaction it saw. A Quick Stack Station's deposit as the first transfer after
a world loaded turned the hooks off ("its Fuel accessor word is null"). What this pins, on every copy given:

- items/QuickStack, items/AreaDeposit (the Quick Stack Station's deposit), items/MoveAll and items/InventoryTxInit resolve
  (feature items.transfer) at the build's addresses; InventoryTxInit copies the setup's +0x70 (Fuel) to tx+0x38 (tx[7]);
- quick stack has two direct callers: the deposit and the player's transfer handler (inventory_actions);
- the deposit has one caller, the station's program, which builds its own transaction (InventoryTxInit on the setup at
  its lea rdx) and hands that transaction to the deposit; the deposit keeps it in r15 and passes it to quick stack as is;
- the station's setup +0x70 is stored from a register zeroed at the top of the function and never written again before
  the deposit: the station's transaction has no Fuel accessor;
- the player's quick stack and move all also leave +0x70 zero (a register or an earlier constructor). All three
  paths copy the six required accessors. The other direct calls to move all are inside equip and unequip, which
  receive their transaction from their caller. This test does not trace those callers.

Usage: transfer_fuel_sigdb_test.py --exe <enshrouded.exe or enshrouded_server.exe> [--exe ...]
(or KILN_SERVER_EXE / KILN_CLIENT_EXE / KILN_SERVER_NEW_EXE / KILN_CLIENT_NEW_EXE); without any exe it says so and exits 0.
Needs python3-capstone (the runners' `capstone` capability)."""
import argparse
import hashlib
import os
from pathlib import Path
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

import capstone  # noqa: E402
from capstone import x86  # noqa: E402

checks = 0

# sha256 -> the build's addresses (RVAs):
#   side, build, QuickStack, AreaDeposit, MoveAll, InventoryTxInit, its copy of setup+0x70,
#   station program (function start, its AreaDeposit call, its Fuel store),
#   transfer handler (its `test dil, 2` on the action's flags: RefillStacks falls through to quick stack, the rest jumps
#   to the branch that holds move all; function start, its QuickStack call and that path's Fuel write, its MoveAll call
#   and that path's Fuel write: a store from a zeroed register, or on the older builds a call that zeroes the setup)
BUILDS = {
    '41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3': dict(
        side='server', build=27235125, qs=0x1b6a60, ad=0x1b5ca0, ma=0x1b71e0, init=0x1bc530, copy=0x1bc59f,
        station=0x89940, station_call=0x89d90, station_fuel=0x89c10,
        branch=0x1a1c51, handler=0x1a1a70, qs_call=0x1a1e19, qs_fuel=0x1a1d53, ma_call=0x1a21e9, ma_fuel=0x1a2149),
    '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': dict(
        side='client', build=27234833, qs=0x4190d0, ad=0x418310, ma=0x419850, init=0x41e580, copy=0x41e5ef,
        station=0x279070, station_call=0x2794c0, station_fuel=0x279340,
        branch=0x402b71, handler=0x402990, qs_call=0x402d39, qs_fuel=0x402c73, ma_call=0x403109, ma_fuel=0x403069),
    '3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956': dict(
        side='server', build=27094742, qs=0x1b6a70, ad=0x1b5cb0, ma=0x1b71f0, init=0x1bc540, copy=0x1bc5af,
        station=0x89990, station_call=0x89de0, station_fuel=0x89c60,
        branch=0x1a1c61, handler=0x1a1a80, qs_call=0x1a1e29, qs_fuel=0x1a1d63, ma_call=0x1a21f9, ma_fuel=0x1a2159),
    '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': dict(
        side='client', build=27093864, qs=0x418f70, ad=0x4181b0, ma=0x4196f0, init=0x41e420, copy=0x41e48f,
        station=0x279070, station_call=0x2794c0, station_fuel=0x279340,
        branch=0x402a11, handler=0x402830, qs_call=0x402bd9, qs_fuel=0x402b13, ma_call=0x402fa9, ma_fuel=0x402f09),
    'd6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605': dict(
        side='server', build=27054986, qs=0x1b6a70, ad=0x1b5cb0, ma=0x1b71f0, init=0x1bc540, copy=0x1bc5af,
        station=0x89990, station_call=0x89de0, station_fuel=0x89c60,
        branch=0x1a1c61, handler=0x1a1a80, qs_call=0x1a1e29, qs_fuel=0x1a1d63, ma_call=0x1a21f9, ma_fuel=0x1a2159),
    '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': dict(
        side='client', build=27054636, qs=0x418e40, ad=0x418080, ma=0x4195c0, init=0x41e2f0, copy=0x41e35f,
        station=0x278f40, station_call=0x279390, station_fuel=0x279210,
        branch=0x4028e1, handler=0x402700, qs_call=0x402aa9, qs_fuel=0x4029e3, ma_call=0x402e79, ma_fuel=0x402dd9),
    '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': dict(
        side='client', build=27063612, qs=0x418e40, ad=0x418080, ma=0x4195c0, init=0x41e2f0, copy=0x41e35f,
        station=0x278f40, station_call=0x279390, station_fuel=0x279210,
        branch=0x4028e1, handler=0x402700, qs_call=0x402aa9, qs_fuel=0x4029e3, ma_call=0x402e79, ma_fuel=0x402dd9),
    'f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2': dict(
        side='server', build=26430253, qs=0x1b3830, ad=0x1b2a70, ma=0x1b3fb0, init=0x1b9300, copy=0x1b936f,
        station=0x88a50, station_call=0x88ea1, station_fuel=0x88d3d,
        branch=0x19ea41, handler=0x19e860, qs_call=0x19ec04, qs_fuel=0x19eb4c, ma_call=0x19ef76, ma_fuel=0x19ee19),
    '5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': dict(
        side='client', build=26430625, qs=0x413c90, ad=0x412ed0, ma=0x414410, init=0x419140, copy=0x4191af,
        station=0x276ba0, station_call=0x276ff1, station_fuel=0x276e8d,
        branch=0x3fd761, handler=0x3fd580, qs_call=0x3fd924, qs_fuel=0x3fd86c, ma_call=0x3fdc96, ma_fuel=0x3fdb39),
}

MD = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
MD.detail = True


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def callers(image, target):
    t, va = image.text, image.text_va
    out = []
    i = t.find(b'\xe8')
    while i != -1:
        if i + 5 <= len(t) and va + i + 5 + struct.unpack_from('<i', t, i + 1)[0] == target:
            out.append(va + i)
        i = t.find(b'\xe8', i + 1)
    return out


def code(raw, start, end):
    """The instructions from start up to and including the one at end (linear: the ranges used are one function)."""
    out = list(MD.disasm(raw[start:end + 16], start))
    while out and out[-1].address > end:
        out.pop()
    return out


def frame_delta(ins):
    """rbp - rsp after the prologue: `lea rbp, [rsp - A]` then `mov eax, B; call __chkstk; sub rsp, rax` (B - A)."""
    lea = next(i for i in ins if i.mnemonic == 'lea' and i.op_str.startswith('rbp, [rsp - '))
    size = next(i for i in ins if i.address > lea.address and i.mnemonic == 'mov' and i.op_str.startswith('eax, '))
    if not any(i.address > size.address and i.mnemonic == 'sub' and i.op_str == 'rsp, rax' for i in ins):
        raise AssertionError(f'unknown stack allocation at {lea.address:#x}')
    return size.operands[1].imm + lea.operands[1].mem.disp


def rbp_offset(op, delta):
    """A memory operand [rbp + d] or [rsp + d] as an offset from rbp."""
    if op.type != x86.X86_OP_MEM or op.mem.index:
        return None
    base = op.mem.base
    if base == x86.X86_REG_RBP:
        return op.mem.disp
    if base == x86.X86_REG_RSP:
        return op.mem.disp - delta
    return None


FAMILIES = {
    x86.X86_REG_RAX: {x86.X86_REG_RAX, x86.X86_REG_EAX, x86.X86_REG_AX, x86.X86_REG_AL, x86.X86_REG_AH},
    x86.X86_REG_R13: {x86.X86_REG_R13, x86.X86_REG_R13D, x86.X86_REG_R13W, x86.X86_REG_R13B},
    x86.X86_REG_R14: {x86.X86_REG_R14, x86.X86_REG_R14D, x86.X86_REG_R14W, x86.X86_REG_R14B},
    x86.X86_REG_R15: {x86.X86_REG_R15, x86.X86_REG_R15D, x86.X86_REG_R15W, x86.X86_REG_R15B},
}


def writes(i, reg):
    """Whether instruction i writes any part of reg (rax, r13, r14 or r15)."""
    _, w = i.regs_access()
    return any(r in FAMILIES[reg] for r in w)


def zeroing_setup_ctor(raw, at):
    """Whether the function at `at` zeroes a whole setup block it gets in rcx, +0x70 included (`xor eax, eax`, then
    `mov [rcx + d], rax` for every word): the older builds' move all branch makes its setup that way."""
    ins = list(MD.disasm(raw[at:at + 0x100], at))
    if not ins or ins[0].mnemonic != 'xor' or ins[0].op_str != 'eax, eax':
        return False
    for i in ins[1:]:
        if i.mnemonic == 'mov' and i.op_str == 'qword ptr [rcx + 0x70], rax':
            return True
        if writes(i, x86.X86_REG_RAX) or i.mnemonic in ('ret', 'call', 'jmp'):
            return False
    return False


def fuel_word_is_zero(raw, fn, start, call, init, name):
    """The transaction the call at `call` gets was set up by the last InventoryTxInit before it (scanning the path from
    `start`; `fn` is the function's start, for its frame), from a setup whose +0x70 (Fuel) was last written either from a
    register zeroed by `xor r32, r32` and not written between, or by a constructor that zeroes the whole setup. Returns
    the address of that write (the store, or the constructor's call)."""
    delta = frame_delta(code(raw, fn, fn + 0x40))
    ins = code(raw, start, call)
    inits = [k for k, i in enumerate(ins) if i.mnemonic == 'call' and i.op_str == hex(init)]
    check(bool(inits), f'{name}: InventoryTxInit is called on its path')
    k_init = inits[-1]
    # the setup (rdx) and the transaction (rcx) of that init call, and the transaction (rdx) of the call itself
    setup = next(i for i in reversed(ins[:k_init]) if i.mnemonic == 'lea' and i.op_str.startswith('rdx, '))
    tx = next(i for i in reversed(ins[:k_init]) if i.mnemonic == 'lea' and i.op_str.startswith('rcx, '))
    passed = next(i for i in reversed(ins) if i.address < call and i.op_str.startswith('rdx, ') and i.mnemonic in ('lea', 'mov'))
    check(passed.mnemonic == 'lea' and rbp_offset(passed.operands[1], delta) == rbp_offset(tx.operands[1], delta),
          f'{name}: it is handed the transaction that InventoryTxInit set up (rbp{rbp_offset(tx.operands[1], delta):+#x})')
    base = rbp_offset(setup.operands[1], delta)
    fuel = base + 0x70

    def stores(i, offset):
        if not i.operands or not (i.operands[0].access & capstone.CS_AC_WRITE):
            return False
        op = i.operands[0]
        off = rbp_offset(op, delta)
        return off is not None and off < offset + 8 and offset < off + op.size

    # A zero Fuel word alone would not explain why the transaction now passes. Check that each other
    # setup word is loaded from memory and stored whole. Its actual type is checked at run time.
    for off in (0x28, 0x30, 0x38, 0x40, 0x48, 0x58):
        last = next((k for k in reversed(range(k_init)) if stores(ins[k], base + off)), None)
        load = next((i for i in reversed(ins[:last]) if i.mnemonic == 'call' or writes(i, x86.X86_REG_RAX)), None)
        check(last is not None and ins[last].mnemonic == 'mov' and
              rbp_offset(ins[last].operands[0], delta) == base + off and ins[last].op_str.endswith(', rax') and
              load is not None and load.mnemonic == 'mov' and load.op_str.startswith('rax, qword ptr ['),
              f'{name}: setup +{off:#x} is copied from an accessor slot')

    # the writes of +0x70 on the path: a store, or a call with rcx = the setup to a constructor that zeroes it
    events = []
    for k, i in enumerate(ins[:k_init]):
        if stores(i, fuel):
            events.append((k, 'store'))
        elif i.mnemonic == 'call' and i.operands[0].type == x86.X86_OP_IMM:
            rcx = next((j for j in reversed(ins[:k]) if j.op_str.startswith('rcx, ')), None)
            if rcx is not None and rcx.mnemonic == 'lea' and rbp_offset(rcx.operands[1], delta) == base:
                events.append((k, 'ctor'))
    check(bool(events), f'{name}: the setup (rbp{base:+#x}) has its +0x70 written on the path')
    k_last, kind = events[-1]
    last = ins[k_last]
    if kind == 'ctor':
        check(zeroing_setup_ctor(raw, last.operands[0].imm),
              f'{name}: the setup is made by {last.operands[0].imm:#x} (at {last.address:#x}), which zeroes all of it: Fuel is 0')
        return last.address
    src = last.operands[1] if len(last.operands) == 2 else None
    check(last.mnemonic == 'mov' and src is not None and src.type == x86.X86_OP_REG and last.operands[0].size == 8 and
          rbp_offset(last.operands[0], delta) == fuel,
          f'{name}: +0x70 is stored from a 64-bit register (at {last.address:#x})')
    reg = {x86.X86_REG_R13: x86.X86_REG_R13, x86.X86_REG_R14: x86.X86_REG_R14}.get(src.reg)
    check(reg is not None, f'{name}: from r13 or r14')
    zero = [k for k, i in enumerate(ins[:k_last]) if i.mnemonic == 'xor' and len(i.operands) == 2 and
            i.operands[0].type == x86.X86_OP_REG and i.operands[1].type == x86.X86_OP_REG and
            i.operands[0].size >= 4 and i.operands[0].reg == i.operands[1].reg and writes(i, reg)]
    check(bool(zero), f'{name}: that register is zeroed (xor) on the path before the store')
    k_zero = zero[-1]
    check(not any(writes(i, reg) for i in ins[k_zero + 1:k_last + 1]),
          f'{name}: and not written between the xor ({ins[k_zero].address:#x}) and the store ({last.address:#x}): Fuel is 0')
    return last.address


def exe_list(args):
    out = list(args.exe)
    for env in ('KILN_SERVER_EXE', 'KILN_SERVER_NEW_EXE', 'KILN_CLIENT_EXE', 'KILN_CLIENT_NEW_EXE'):
        if os.environ.get(env) and os.environ[env] not in out:
            out.append(os.environ[env])
    return [Path(p) for p in out]


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('--exe', action='append', default=[], help='a read-only copy of enshrouded.exe or enshrouded_server.exe')
    exes = exe_list(p.parse_args())
    if not exes:
        print('SKIP transfer Fuel signatures: give --exe (or KILN_SERVER_EXE / KILN_CLIENT_EXE) read-only copies')
        return
    docs = {}
    for path in exes:
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        check(sha in BUILDS, f'{path.name}: a pinned build ({sha[:8]})')
        b = BUILDS[sha]
        side, build = b['side'], b['build']
        tag = f'{side} {build}'
        image = Image(path)
        raw = image.img
        if side not in docs:
            doc = merged(ROOT / f'sigdb/symbols/{side}.json')
            feature = doc['features']['items.transfer']
            needed = [*feature['symbols'], 'items/InventoryTxInit', 'items/EquipItem', 'items/UnequipItem']
            docs[side] = {'symbols': {s: doc['symbols'][s] for s in needed}, 'features': {'items.transfer': feature}}
        found, _, features = Resolver(image, docs[side]).run()
        check(features['items.transfer'], f'{tag}: items.transfer resolves')
        for sym, key in (('items/QuickStack', 'qs'), ('items/AreaDeposit', 'ad'), ('items/MoveAll', 'ma'),
                         ('items/InventoryTxInit', 'init')):
            check(found[sym]['ok'] and found[sym]['rva'] == b[key], f'{tag}: {sym} = {b[key]:#x}')
        check(raw[b['copy']:b['copy'] + 8] == bytes.fromhex('488B427048894138') and b['init'] < b['copy'] < b['init'] + 0x100,
              f'{tag}: InventoryTxInit copies the setup\'s +0x70 to tx+0x38, the Fuel word (tx[7])')
        qs = callers(image, b['qs'])
        in_deposit = [c for c in qs if b['ad'] < c < b['ad'] + 0x800]
        check(len(qs) == 2 and len(in_deposit) == 1 and b['qs_call'] in qs,
              f'{tag}: quick stack has two callers, the deposit and the transfer handler ({b["qs_call"]:#x})')
        check(callers(image, b['ad']) == [b['station_call']], f'{tag}: the deposit\'s one caller is the station program ({b["station_call"]:#x})')
        dep = code(raw, b['ad'], in_deposit[0])
        keep = [i for i in dep if writes(i, x86.X86_REG_R15)]
        check(len(keep) == 1 and keep[0].op_str == 'r15, rdx' and dep[-2].op_str == 'rdx, r15',
              f'{tag}: the deposit keeps its transaction (rdx) in r15 and hands it to quick stack unchanged')
        at = fuel_word_is_zero(raw, b['station'], b['station'], b['station_call'], b['init'], f'{tag}: the Quick Stack Station')
        check(at == b['station_fuel'], f'{tag}: the station\'s Fuel word is written at {b["station_fuel"]:#x}')
        # the player's transfer handler: `test dil, 2; je <the other branches>` on the action's flags (RefillStacks)
        br = b['branch']
        check(raw[br:br + 6] == bytes.fromhex('40F6C7020F84') and b['handler'] < br < b['qs_call'],
              f'{tag}: the transfer handler tests RefillStacks (0x02) at {br:#x}')
        other = br + 10 + struct.unpack_from('<i', raw, br + 6)[0]
        ma = callers(image, b['ma'])
        check(b['qs_call'] < other < b['ma_call'] and b['ma_call'] in ma,
              f'{tag}: quick stack is its fall-through, move all ({b["ma_call"]:#x}) lies in the branch it jumps to ({other:#x})')
        equip, unequip = (found[s]['rva'] for s in ('items/EquipItem', 'items/UnequipItem'))
        check(sorted(ma) == sorted([b['ma_call'], equip + 0x5e7, equip + 0x61a, unequip + 0x2a1]),
              f'{tag}: the other move all calls are two in equip and one in unequip')
        at = fuel_word_is_zero(raw, b['handler'], br + 10, b['qs_call'], b['init'], f'{tag}: the player\'s quick stack')
        check(at == b['qs_fuel'], f'{tag}: its Fuel word is written at {b["qs_fuel"]:#x}')
        at = fuel_word_is_zero(raw, b['handler'], other, b['ma_call'], b['init'], f'{tag}: the player\'s move all')
        check(at == b['ma_fuel'], f'{tag}: its Fuel word is written at {b["ma_fuel"]:#x} (found {at:#x})')
    print(f'transfer Fuel sigdb: {checks} passed, 0 failed')


if __name__ == '__main__':
    main()
