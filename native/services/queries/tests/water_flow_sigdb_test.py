#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static regression check for the water paths in docs/re/world.md.

Pass --exe <copy> for each dedicated server and hosting client in PINS.
Only image copies and their sigdb records are read. No target code runs.
"""
import argparse
from dataclasses import dataclass
import hashlib
import json
from pathlib import Path
import struct
import sys

import capstone

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from peimg import Image  # noqa: E402


@dataclass(frozen=True)
class Sites:
    side: str
    owner: int
    clock: int
    enqueue: int
    callback: int
    zones: int
    late: int
    changed: int
    fanout: int
    slot: int
    visit: int
    interests: int
    update: int
    chunks: int
    work: int
    replication: int
    dispatch: int
    select: int
    batch: int
    schedule: int
    job: int
    column: int
    neighbours: int
    advance: int
    transfer: int
    deposit: int
    alternate: int
    deferred: int
    consume: int
    create: int
    init: int
    pack: int


PINS = {
    27235125: Sites("server", 0x7C6710, 0x675580, 0x9075F0, 0x8E1020, 0x7C3430,
                    0x7CDA40, 0x888A40, 0x9183B0, 0x918390, 0x918020,
                    0x91AD50, 0x916350, 0x912750, 0x9142E0, 0x895980,
                    0x8F6C80, 0x880D20, 0x8E2080, 0x8A6D80, 0x8E1370, 0x913840,
                    0x906B30, 0x9071D0, 0x8DE260, 0x8AD0F0, 0x8E0940, 0x870B60,
                    0x8A0380, 0x89F3D0, 0x8D12D0, 0x8CDFD0),
    27234833: Sites("client", 0xE80920, 0x9DC6B0, 0x119E840, 0x1178F70, 0xE7D960,
                    0xE87AE0, 0x1121490, 0x11AF390, 0x11AF370, 0x11AF000,
                    0x11B1D30, 0x11AD330, 0x11A9730, 0x11AB2C0, 0x112DF30,
                    0x118E9B0, 0x1119990, 0x1179F30, 0x113EFA0, 0x11792C0, 0x11AA820,
                    0x119DD80, 0x119E420, 0x11761B0, 0x1145240, 0x1178890, 0x11097D0,
                    0x1138750, 0x11377A0, 0x1169220, 0x1165F20),
    27410843: Sites("server", 0x7C6770, 0x6755E0, 0x9077D0, 0x8E1200, 0x7C3490,
                    0x7CDAA0, 0x888C20, 0x918590, 0x918570, 0x918200,
                    0x91AF30, 0x916530, 0x912930, 0x9144C0, 0x895B60,
                    0x8F6E60, 0x880F00, 0x8E2260, 0x8A6F60, 0x8E1550, 0x913A20,
                    0x906D10, 0x9073B0, 0x8DE440, 0x8AD2D0, 0x8E0B20, 0x870D40,
                    0x8A0560, 0x89F5B0, 0x8D14B0, 0x8CE1B0),
    27410447: Sites("client", 0xE809F0, 0x9DC780, 0x119EA90, 0x11791C0, 0xE7DA30,
                    0xE87BB0, 0x11216E0, 0x11AF5E0, 0x11AF5C0, 0x11AF250,
                    0x11B1F80, 0x11AD580, 0x11A9980, 0x11AB510, 0x112E180,
                    0x118EC00, 0x1119BE0, 0x117A180, 0x113F1F0, 0x1179510, 0x11AAA70,
                    0x119DFD0, 0x119E670, 0x1176400, 0x1145490, 0x1178AE0, 0x1109A20,
                    0x11389A0, 0x11379F0, 0x1169470, 0x1166170),
}


def require(ok, detail):
    if not ok:
        raise AssertionError(detail)


def decode(data, base, length):
    decoder = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    result = []
    for pc, size, mnemonic, operands in decoder.disasm_lite(data[base:base + length], base):
        # Resolve the two RIP-relative scheduler callbacks instead of trusting a textual displacement.
        if mnemonic == "lea" and "[rip " in operands and size == 7:
            target = pc + size + struct.unpack_from("<i", data, pc + size - 4)[0]
            operands = operands.split(",")[0] + f", @{target:x}"
        result.append((pc, f"{mnemonic} {operands}".rstrip()))
    return result


def ordered(code, *wanted):
    it = iter(code)
    for text in wanted:
        require(any(op == text for _, op in it), f"at {code[0][0]:x}, missing or reordered {text}")


def block(code, start, *wanted):
    """Require contiguous instructions at a decoded boundary, including exact branch targets."""
    for i, (pc, _) in enumerate(code):
        if pc == start:
            actual = [op for _, op in code[i:i + len(wanted)]]
            require(actual == list(wanted), f"at {start:x}, expected {wanted}, got {actual}")
            return
    raise AssertionError(f"missing instruction boundary at {start:x}")


def callee(code, offset):
    pc = code[0][0] + offset
    op = dict(code).get(pc, "")
    require(op.startswith("call 0x"), f"no direct call at {pc:x}")
    return int(op.split()[1], 16)


def verify_scheduler(window, p):
    ordered(window(p.owner, 0x1000), f"call {p.clock:#x}", "test al, al", "mov r12b, 1",
            "mov rcx, qword ptr [r14 + 0x1a8]", f"call {p.enqueue:#x}", f"call {p.zones:#x}",
            "movzx edx, r12b", f"call {p.late:#x}")
    ordered(window(p.clock, 0x210), "lea rcx, [rbx - 0xfe502b]", "idiv qword ptr [rsi + 0x15feec0]")
    enqueue = window(p.enqueue, 0xe0)
    stop = p.enqueue + 0xd7
    block(enqueue, p.enqueue + 6, "mov rdi, qword ptr [rcx]", "movzx edx, byte ptr [rdi + 0x3e5ec]",
          "cmp dl, 2", f"jne {p.enqueue + 0x1e:#x}", "cmp byte ptr [rdi + 0x3e5ed], 3",
          f"je {p.enqueue + 0x2b:#x}", "cmp byte ptr [rdi + 0x3e5d5], 0", f"je {stop:#x}",
          "cmp dl, 2", f"jne {stop:#x}", "cmp byte ptr [rdi + 0x3e5ed], 3", f"jne {stop:#x}",
          "cmp qword ptr [rcx + 0x118], 0", f"je {stop:#x}", "cmp byte ptr [rdi + 0x3e5d2], 0",
          f"jne {stop:#x}", "cmp dword ptr [rdi + 0x3e5c0], 0", f"je {stop:#x}",
          "cmp byte ptr [rdi + 0x3e5d8], 0", f"jne {stop:#x}", "inc dword ptr [rdi + 0x3e5bc]")
    ordered(enqueue, "inc dword ptr [rdi + 0x3e5bc]",
            f"lea rcx, @{p.callback:x}", "mov dword ptr [rsp + 0x38], 1", "mov dword ptr [rsp + 0x3c], 1")
    ordered(window(p.late, 0x4a0), "test bl, bl", f"call {p.changed:#x}", "test al, al",
            "mov dword ptr [rsp + 0x58], 0x640", f"call {p.fanout:#x}",
            f"call {p.interests:#x}", f"call {p.replication:#x}")
    # The compare skips only the optional input refresh. Both branches reach the same slot fan-out.
    late = window(p.late, 0x100)
    block(late, p.late + 0xbc, f"call {p.changed:#x}", "test al, al", f"je {p.late + 0xe7:#x}")
    block(late, p.late + 0xe7, "mov rcx, qword ptr [rdi + 0x1a8]", "xor r13d, r13d", f"call {p.fanout:#x}")
    ordered(window(p.changed, 10), "cmp dword ptr [rcx + 0x124], edx", "setne al", "ret")
    ordered(window(p.fanout, 0xe8), "mov r11, qword ptr [rax + 0xd420]", "imul r10, rax, 0x84480",
            "cmp byte ptr [r10 + 8], 0", "cmp r8b, 0x10", "cmp r9d, 0x11", f"lea rax, @{p.slot:x}",
            "mov rax, qword ptr [rcx + 0x130]", "cmp r8b, 1")
    ordered(window(p.slot, 0x20), "mov eax, dword ptr [rcx + 0x10]", "imul rdx, rax, 0x84480",
            "add rdx, qword ptr [rcx + 8]", f"jmp {p.visit:#x}")
    ordered(window(p.interests, 0x3e4), "mov eax, dword ptr [rdx + 0x1c]",
            "mov dword ptr [r8 + 0x3e5c0], eax", "inc dword ptr [rcx + 0x128]", f"call {p.update:#x}")
    ordered(window(p.update, 0x260), "cmp byte ptr [rcx + 0x3e5d2], 0", "cmp dword ptr [rcx + 0x3e5c0], 0",
            f"call {p.consume:#x}", f"call {p.chunks:#x}", f"call {p.work:#x}")

    ordered(window(p.callback, 11), "mov rcx, qword ptr [rcx]", "mov rcx, qword ptr [rcx]", f"jmp {p.dispatch:#x}")
    ordered(window(p.dispatch, 0x88), "mov edi, 0x74", "mov edx, dword ptr [rax + 0x1020]",
            "cmovb edi, edx", f"call {p.select:#x}", "cmp qword ptr [rbx + 0x800], 0", f"call {p.batch:#x}")
    ordered(window(p.batch, 0x4b0), "mov byte ptr [rcx + 0x3e5d8], 1", f"call {p.schedule:#x}",
            "mov byte ptr [r13 + 0x3e5d8], r14b")
    ordered(window(p.schedule, 0x118), f"lea rax, @{p.job:x}")
    ordered(window(p.job, 0x20), f"call {p.column:#x}")
    ordered(window(p.column, 0x630), f"call {p.neighbours:#x}")
    ordered(window(p.neighbours, 0x5c0), f"call {p.advance:#x}")


def verify_span_modes(window, p):
    # Follow the simulation's resource copy into the second word of a four-byte span.
    type_id = 0x811c9dc5
    for byte in b"keen::WaterWorldResource":
        type_id = ((type_id ^ byte) * 0x1000193) & 0xffffffff
    ordered(window(p.init, 0x206), f"mov qword ptr [rbp - 0x39], {type_id:#x}",
            "lea rcx, [r12 + 0x14]", "mov edx, 2", "mov rax, qword ptr [r15 + 0x40]",
            "add rax, 0x1698", "lea rax, [rax + 0x80]", "movups xmm0, xmmword ptr [rcx]",
            "lea rcx, [rcx + 0x80]", "movups xmmword ptr [rax - 0x80], xmm0",
            "movups xmmword ptr [rax - 0x10], xmm1", "sub rdx, 1", f"jne {p.init + 0x1b3:#x}")
    work = window(p.work, 0x3af)
    chunk = window(callee(work, 0x3aa), 0x226)
    load = window(callee(chunk, 0x221), 0xfd)
    prepare = window(callee(load, 0xf8), 0x38a)
    ordered(prepare, "mov rax, qword ptr [r15 + 0x40]", "lea rcx, [rbp - 0x60]", "add rax, 0x1698",
            "mov edx, 2", "lea rcx, [rcx + 0x80]", "movups xmmword ptr [rcx - 0x80], xmm0",
            "movups xmmword ptr [rcx - 0x10], xmm1", "sub rdx, 1", f"jne {prepare[0][0] + 0x302:#x}",
            "cmp byte ptr [rdi + 2], 4", f"jne {prepare[0][0] + 0x38c:#x}", "lea rax, [rbp - 0x60]",
            "mov qword ptr [rsp + 0x20], rax", f"call {p.pack:#x}")
    pack = window(p.pack, 0x3a0)
    ordered(pack, "movzx r8d, byte ptr [r12 + rcx*2]", "mov r10d, 0x9fff", "and cx, r10w",
            "mov rdx, qword ptr [rbp + 0x7f]", "movzx edx, byte ptr [r8 + rdx]", "and dl, 3",
            "movzx r8d, dl", "shl r8w, 0xd", "or bx, cx", "mov word ptr [rbp + 0x79], bx",
            "mov r8d, dword ptr [rbp + 0x77]", "mov dword ptr [rdx + rcx*4], r8d", "lea rdx, [rsi + 0x40]")
    store = window(callee(pack, 0x39b), 0x176)
    ordered(store, "mov r14, rdx", "mov rcx, qword ptr [r14 + 8]", "mov rdx, qword ptr [r15]",
            "mov rcx, qword ptr [r14 + 0x28]", f"call {callee(store, 0x15a):#x}")


def verify_advance(window, p):
    a = p.advance
    step = window(a, 0x373)
    # Probe the level below the source. A packed span and a fluid layer are distinct lookups.
    ordered(step, "movzx ebp, word ptr [rbx + 6]", "cmp ebp, 1", f"ja {a + 0x132:#x}",
            "lea edx, [rbp - 1]", f"call {callee(step, 0x176):#x}")
    ordered(window(callee(step, 0x176), 0xa0), "cmp edx, 0x2000", "mov rax, qword ptr [rbx + 0x68]",
            "mov r11d, 0x1fff", "and r8w, word ptr [rbx + rcx*4 + 2]", "add cx, r8w",
            "cmp r9d, ecx", "movzx ecx, r8w", "cmp r9d, ecx", "mov rax, r10")
    skip = a + 0x23d
    block(step, a + 0x17b, "test rax, rax", f"je {a + 0x2bf:#x}", "xor esi, esi",
          "cmp byte ptr [r14 + 2], 4", f"jne {a + 0x249:#x}", "movzx ecx, word ptr [rax + 2]",
          "shr ecx, 0xd", "and ecx, 3", f"je {skip:#x}", "sub ecx, 1", f"je {skip:#x}",
          "sub ecx, 1", f"je {skip:#x}", "cmp ecx, 1", f"jne {skip:#x}",
          "mov eax, dword ptr [rbx]", "cmp eax, 0x10", f"jbe {a + 0x1de:#x}", "mov ecx, eax", "shr ecx, 2")
    ordered(step, "sub eax, ecx", "mov dword ptr [rbx], eax", "or dil, 4",
            "test byte ptr [rbx + 0xf], 4", f"jne {a + 0x34e:#x}", f"call {p.transfer:#x}",
            "lea edx, [rbp - 1]", f"call {callee(step, 0x2f0):#x}")
    ordered(window(callee(step, 0x2f0), 0xb6), "test byte ptr [rax + 0xf], 4",
            "movzx r10d, word ptr [rax + 6]", "mov r8d, dword ptr [rax]", "shr ecx, 8", "add rax, 0x10")
    block(step, a + 0x2f5, "test rax, rax", f"je {a + 0x315:#x}", "cmp rbx, rax", f"je {a + 0x34c:#x}",
          "mov ecx, dword ptr [rbx]", "test ecx, ecx", f"je {a + 0x30f:#x}", "or byte ptr [rax + 0xf], 0x20",
          "add dword ptr [rax], ecx", "mov byte ptr [rax + 0xc], 0", "or byte ptr [rbx + 0xf], 4")
    block(step, a + 0x347, f"call {p.alternate:#x}")
    alt = window(p.alternate, 0x6b2)
    ordered(alt, "cmp byte ptr [rdi + 2], 4", f"je {p.alternate + 0x88:#x}",
            "mov eax, 0xffff", "add word ptr [r13 + 6], ax", "ret",
            "test byte ptr [rdx + 0x3c], 0x80", "mov eax, 0x400", "cmovb ebx, eax",
            "mov eax, 0x100", "cmova ebx, eax", "add dword ptr [rdx + 0x18], ebx",
            "mov dword ptr [rsp + 0x20], ebx", f"call {p.deferred:#x}", "sub dword ptr [r13], ebx",
            "dec word ptr [r13 + 6]", "add dword ptr [rdx + 0x18], r8d", "sub dword ptr [r13], r8d")


def verify_transfer(window, p):
    t = p.transfer
    code = window(t, 0x263d)
    # For a live layer and a span, compare their bases. A gap on the first pass
    # can choose 3. Otherwise the span end determines whether 1 or 2 is tried.
    ordered(code, "mov byte ptr [rsp + 0x68], 1", "movzx r15d, word ptr [r8 + 6]",
            "movzx r8d, word ptr [rdx]", "movzx r12d, word ptr [rdx + 2]",
            "and r8d, eax", "and r12d, eax", "lea r11d, [r8 + r12]")
    block(code, t + 0xf93, "cmp r15d, r12d", f"jbe {t + 0x108a:#x}",
          "cmp byte ptr [rsp + 0x68], al", f"je {t + 0xfb9:#x}", "movzx eax, word ptr [rbp + rsi + 0xbc]",
          "cmp eax, r12d", f"jae {t + 0xfb9:#x}", "mov ecx, 3", f"jmp {t + 0x116a:#x}",
          "cmp r11d, r15d", f"jne {t + 0x1080:#x}", "mov rax, qword ptr [rbp - 0x20]", "mov ecx, 1")
    block(code, t + 0x1080, "mov ecx, 2", f"jmp {t + 0x116a:#x}")
    block(code, t + 0x116a, "mov rax, qword ptr [rbp + 0x4a0]", "cmp byte ptr [rax + 2], 4",
          f"je {t + 0xffc:#x}")
    ordered(code, "mov dword ptr [rdx], ecx", "mov dword ptr [rdx], 1", "mov byte ptr [rsp + 0x68], 0",
            "mov r14, qword ptr [rbp + 0x4b8]", "mov eax, dword ptr [r14]", "mov dword ptr [rbp - 0x68], eax",
            "mov ebx, dword ptr [rbp - 0x68]", "cmp dword ptr [rbp + r13 + 0xe8], 0", f"je {t + 0x1979:#x}")
    # Four candidates per pass. Zero count skips division, then the mask can cause another pass.
    ordered(code, "inc r12d", "shl edx, cl", "shr eax, 1", "add r13d, edx", "cmp r14d, 4",
            "test r12d, r12d", f"je {t + 0x2563:#x}", "div r12d", "shr r15d, 1",
            "cmp r15d, ebx", "cmovb eax, r15d")
    block(code, t + 0x18eb, "mov ecx, dword ptr [rbp + r13 + 0xe8]", "cmp r9d, ebx",
          "mov r15d, ebx", "cmovb r15d, r9d", "cmp ecx, 3", f"je {t + 0x1911:#x}",
          "mov eax, 0x1388", "cmp r15d, eax", "cmovb eax, r15d", "mov r15d, eax",
          "cmp ecx, 1", f"je {t + 0x1920:#x}", "cmp r15d, 4", f"jb {t + 0x2552:#x}",
          "mov r11, qword ptr [rbp + 0x4a0]", "cmp byte ptr [r11 + 2], 4", f"je {t + 0x1c5b:#x}",
          "cmp byte ptr [r11 + 0xeb], 0", f"je {t + 0x1c5b:#x}", "cmp r15d, 0x10", f"jb {t + 0x2548:#x}",
          "mov edx, dword ptr [r11 + 0x34]", "mov r8b, 4", "mov rcx, qword ptr [rbp + 0x490]",
          f"call {callee(code, 0x118b):#x}")
    block(code, t + 0x257d, "mov r11d, dword ptr [rsp + 0x64]", "cmp r11d, 0xf",
          f"jae {t + 0x2594:#x}", "mov r14, qword ptr [rbp + 0x4c8]", f"jmp {t + 0x980:#x}")
    block(code, t + 0x1c41, "test r12d, r12d", f"je {t + 0x256f:#x}", "or byte ptr [r14 + 0xf], 0x20",
          "sub dword ptr [r14], r12d", "mov byte ptr [r14 + 0xc], al", f"jmp {t + 0x256f:#x}")
    # The state selects a destination. State 1 indexes a layer, 2 can allocate one, 3 can defer.
    block(code, t + 0x1c5b, "sub ecx, 1", f"je {t + 0x2421:#x}", "sub ecx, 1", f"je {t + 0x21d3:#x}",
          "cmp ecx, 1", f"jne {t + 0x2503:#x}", "mov rax, qword ptr [rbp + r13 + 0xe0]")
    block(code, t + 0x2421, "movups xmm1, xmmword ptr [rbp + r13 + 0xc8]")
    block(code, t + 0x24f0, "mov dword ptr [rsp + 0x28], r15d", "mov qword ptr [rsp + 0x20], r8",
          "movaps xmmword ptr [rbp - 0x20], xmm6", f"jmp {t + 0x1ef7:#x}")
    block(code, t + 0x21d3, "mov rcx, qword ptr [rbp + r13 + 0xe0]")
    block(code, t + 0x2323, f"call {callee(code, 0x214e):#x}", "mov rsi, rax", "test rax, rax", f"je {t + 0x2511:#x}")
    require(sum(op == f"call {p.deposit:#x}" for _, op in code) == 2, "deposit call count changed")
    for offset, index in ((0x1f0d, "esi"), (0x23f4, "r14d")):
        block(code, t + offset, f"call {p.deposit:#x}", "mov r12d, dword ptr [rsp + 0x78]",
              "sub r15d, dword ptr [rax + 0x18]", "movups xmm0, xmmword ptr [rax]", "add r12d, r15d",
              f"mov eax, {index}", "sub ebx, r15d", "mov dword ptr [rsp + 0x78], r12d",
              "movups xmmword ptr [rbp - 0x20], xmm0", "add dword ptr [rbp + rax*4 - 0x30], r15d")
    # State 3 can charge the budget via a separate accumulator, with no deposit result.
    find = callee(code, 0x2033)
    block(code, t + 0x2038, "test rax, rax", f"je {t + 0x20b5:#x}", "mov rdx, qword ptr [rax + 0x18]",
          "test rdx, rdx", f"je {t + 0x20b5:#x}", "movzx ecx, word ptr [rdx + 0x3c]",
          "test cl, 2", f"jne {t + 0x20b5:#x}", "test cl, cl", f"js {t + 0x2511:#x}")
    block(code, t + 0x2074, "add dword ptr [rdx + 0x18], r15d", "mov rax, qword ptr [rdx + 0x10]",
          "mov rcx, qword ptr [rax + 0x148]", "mov eax, dword ptr [rcx + 0x3e5bc]")
    block(code, t + 0x20a1, "mov ecx, dword ptr [rdx + 0x44]", "add ecx, r15d",
          "cmp dword ptr [rdx + 0x48], 0", "mov dword ptr [rdx + 0x44], ecx", f"jne {t + 0x2118:#x}",
          "mov dword ptr [rdx + 0x48], ecx", f"jmp {t + 0x2118:#x}")
    # A non-null secondary lookup jumps straight to the debit, bypassing the queue.
    block(code, t + 0x20d9, "cmp rax, qword ptr [rsi + 0x10]", f"jae {t + 0x20f2:#x}",
          "mov rcx, qword ptr [rsi + 0x40]", "lea rax, [rcx + rax*8]", "test rax, rax",
          f"je {t + 0x20f2:#x}", "cmp qword ptr [rax], 0", f"jne {t + 0x2118:#x}")
    block(code, t + 0x210e, "mov dword ptr [rsp + 0x20], r15d", f"call {p.deferred:#x}",
          "mov r12d, dword ptr [rsp + 0x78]", "sub ebx, r15d", "mov eax, dword ptr [rbp - 0x68]",
          "add r12d, r15d", "mov dword ptr [rsp + 0x78], r12d", "add dword ptr [rbp + rax*4 - 0x30], r15d")
    alt = window(p.alternate, 0x4cb)
    require(callee(alt, 0x334) == find and callee(alt, 0x4c6) == callee(code, 0x20d4),
            "vertical and lateral destination lookups diverged")
    return find


def verify_deferred(window, p, find):
    queue = window(p.deferred, 0x18f)
    ordered(queue, "mov rbp, qword ptr [rbx + 0x48]", "lea rcx, [rbp + 0xf0]",
            "cmp rax, qword ptr [rbp + 0x100]", f"jae {p.deferred + 0x16c:#x}",
            "mov rcx, qword ptr [rbp + 0x130]", "lea rdx, [rax + rax*4]", "lea r8, [rcx + rdx*4]",
            "inc dword ptr [rbp + 0x144]", "mov eax, dword ptr [rsp + 0x90]", "mov dword ptr [r8 + 8], eax",
            "mov eax, dword ptr [rsp + 0x90]", "add dword ptr [r8 + 8], eax", "mov r8, r9", "mov rax, r8")
    c = p.consume
    consumer = window(c, 0x34a)
    # Only the hit path loads the queued amount directly. Revisit the accounting
    # if a new build carries the amount through the create path.
    block(consumer, c + 0x113, f"call {find:#x}", "mov rdx, rax", "test rax, rax", f"je {c + 0x18d:#x}",
          "mov rcx, qword ptr [rax + 0x18]", "test rcx, rcx", f"je {c + 0x18d:#x}")
    require([pc - c for pc, op in consumer if "[rdi + 8]" in op] == [0x139, 0x143],
            "queued amount accesses changed")
    ordered(consumer, "mov r14, qword ptr [rcx + 0x48]", "mov rax, qword ptr [r14 + 0x130]",
            "lea rcx, [rbx + rbx*4]", "lea rdi, [rax + rcx*4]", f"call {find:#x}",
            "mov rcx, qword ptr [rax + 0x18]", "test rcx, rcx", f"je {c + 0x18d:#x}",
            "mov r8d, dword ptr [rdi + 8]", "add dword ptr [rcx + 0x18], r8d",
            "mov eax, dword ptr [rdx + 0x3e5bc]", "add edx, r8d", "mov dword ptr [rcx + 0x44], edx",
            "mov esi, dword ptr [rdi + 0xc]", f"call {p.create:#x}", "cmp dword ptr [r14 + 0x144], 0",
            "mov rcx, qword ptr [r14 + 0xf8]", "mov dword ptr [r14 + 0x144], esi")
    ordered(window(p.create, 0x442), "mov r8d, 0xa0", "mov qword ptr [rdi + 0x10], r15",
            "mov rcx, qword ptr [r15 + 0x40]", "mov qword ptr [r11], rdi", "mov rdx, rdi", "mov rax, rdi")
    # The later pass can introduce a separate input. Only the remaining balance
    # is stored after distribution, so neither the peak nor the step count is volume.
    chunks = window(p.chunks, 0xeb8)
    ordered(chunks, "add dword ptr [r8 + 0x2c], edx", "add dword ptr [rbx + 0x18], edx",
            "mov eax, dword ptr [rcx + 0x3e5bc]", "mov dword ptr [rbx + 0x44], ecx",
            "cmp qword ptr [rbx + 0x80], r14", "mov r9d, dword ptr [rbx + 0x48]",
            "lea rdx, [rbx + 0x78]", "mov r8d, dword ptr [rbx + 0x18]")
    distribute = callee(chunks, 0xd7b)
    block(chunks, p.chunks + 0xd7b, f"call {distribute:#x}", "mov dword ptr [rbx + 0x18], eax")
    block(chunks, p.chunks + 0xeae, "mov r8d, dword ptr [rbx]", f"call {distribute:#x}", "mov dword ptr [rbx], eax")
    ordered(window(distribute, 0x17a8), "mov r10d, r8d", "cmp r10d, edi", "cmovb edi, r10d",
            "sub r10d, edi", "mov eax, r10d", "ret")


def verify_deposit(data, window, p):
    d = p.deposit
    loss = window(d, 0x494)
    ordered(loss, "xor ebp, ebp", "mov r10d, dword ptr [rdi]", "mov dword ptr [rcx + 0x18], ebp", "cmp r10d, 0xa")
    block(loss, d + 0x41, f"ja {d + 0xa0:#x}", "mov rax, qword ptr [rsp + 0xd8]", "test rax, rax",
          f"je {d + 0xa0:#x}", "movzx ecx, word ptr [rax + 2]", "shr ecx, 0xd", "and ecx, 3",
          "sub ecx, 1", f"je {d + 0x82:#x}", "cmp ecx, 1", f"jne {d + 0xa0:#x}")
    for offset in (0x64, 0x82):
        block(loss, d + offset, "mov eax, dword ptr [rsp + 0xa8]", "xorps xmm0, xmm0", "cvtsi2ss xmm0, rax")
        block(loss, d + offset + 0x17, "cvttss2si rsi, xmm0", f"jmp {d + 0xa7:#x}")
    block(loss, d + 0xa0, "mov esi, dword ptr [rsp + 0xa8]")
    ordered(loss, "test esi, esi", f"je {d + 0x46c:#x}", "lea eax, [r10 + rsi]", "mov dword ptr [rdi], eax",
            "lea r15d, [r10 + rsi]", "shl ebp, 8", "shl ebp, cl", "cmp ebp, r10d", f"jae {d + 0x2dc:#x}",
            "mov dword ptr [rdi], ebp", "cmp ebp, r15d", f"jb {d + 0x3a8:#x}", "mov dword ptr [rdi], r15d")
    block(loss, d + 0x3a8, "sub r15d, ebp", "mov dword ptr [r12 + 0x18], r15d", "sub esi, r15d",
          f"je {d + 0x3c3:#x}", "or byte ptr [rdi + 0xf], 0x20", "lea eax, [r10 + rsi]", "mov dword ptr [rdi], eax")
    factors = []
    for pc, op in loss:
        if op.startswith("mulss xmm0, dword ptr [rip "):
            addr = pc + 8 + struct.unpack_from("<i", data, pc + 4)[0]
            factors.append(data[addr:addr + 4])
    require(factors == [struct.pack("<f", n) for n in (0.8, 0.95)], "packed-mode factors changed")
    return [struct.unpack("<f", value)[0] for value in factors]


def check_deposit_examples(factors):
    """Model the ordinary 32-bit, non-overfull deposit only. No world or scheduler simulation."""
    mode_two, mode_one = factors
    # Initial volume, capacity (None = no ceiling), mode, proposal, expected destination, debit, loss.
    examples = (
        (11, None, 2, 20, 31, 20, 0),     # above the ten-unit threshold
        (10, None, 1, 20, 29, 20, 1),     # round to binary32 before truncating
        (10, None, 2, 20, 26, 20, 4),
        (10, None, 3, 20, 30, 20, 0),     # separate source-side rule in advance
        (0, 256, 2, 1, 0, 1, 1),          # rounded to zero with zero remainder
        (256, 256, 0, 20, 256, 0, 0),     # full
        (240, 256, 0, 20, 256, 16, 0),    # partial
        (10, 256, 1, 300, 256, 261, 15),  # partial after attenuation
        (10, 256, 2, 400, 256, 326, 80),
    )
    for initial, capacity, mode, proposal, final, debit, loss in examples:
        factor = {1: mode_one, 2: mode_two}.get(mode, 1.0) if initial <= 10 else 1.0
        effective = int(struct.unpack("<f", struct.pack("<f", proposal * factor))[0])
        remainder = 0 if capacity is None else max(0, initial + effective - capacity)
        received = effective - remainder
        charged = proposal - remainder
        require((initial + received, charged, charged - received) == (final, debit, loss),
                f"deposit mismatch for {initial=} {capacity=} {mode=} {proposal=}")


def verify(data, p):
    def window(base, length):
        code = decode(data, base, length)
        require(bool(code), f"no instructions at {base:x}")
        return code

    verify_scheduler(window, p)
    verify_span_modes(window, p)
    verify_advance(window, p)
    find = verify_transfer(window, p)
    verify_deferred(window, p, find)
    return verify_deposit(data, window, p)


def check(path):
    key = hashlib.sha256(path.read_bytes()).hexdigest()
    records = list((ROOT / "sigdb" / "builds").glob(f"*/{key}.json"))
    require(len(records) == 1, f"no unique build record for {key}")
    record = json.loads(records[0].read_text())
    build = record["steam_build"]
    require(build in PINS, f"unqualified build {build}")
    p = PINS[build]
    require(record["sha256"] == key, "build record hash mismatch")
    require(records[0].parent.name == record["side"] == p.side, "unexpected game side")
    require(int(record["symbols"]["queries/WaterServerUpdate"], 0) == p.zones, "zone entry moved")
    require(int(record["constants"]["queries/water.server_sim"], 0) == 0x1a8, "simulation handle moved")
    data = Image(path).img
    if not isinstance(data, bytearray):
        data = bytearray(data)
    check_deposit_examples(verify(data, p))
    # Include changed control flow with the original calls and arithmetic still in order.
    mutations = (
        p.enqueue + 0x68, p.enqueue + 0x6c, p.late + 0xc4, p.slot + 6,
        p.init + 0x194, p.pack + 0x206,
        p.advance + 0x197, p.advance + 0x1c7, p.alternate + 0x59e,
        p.transfer + 0xf96, p.transfer + 0x1081, p.chunks + 0xd82,
        p.transfer + 0x1903, p.transfer + 0x1915, p.transfer + 0x1c50, p.transfer + 0x1c60,
        p.transfer + 0x2077, p.transfer + 0x20f0, p.transfer + 0x210f, p.transfer + 0x2590,
        p.deposit + 0x56, p.deposit + 0x5e, p.deposit + 0x3af, p.deferred + 0x165, p.consume + 0x14a,
    )
    for pos in mutations:
        data[pos] ^= 1
        try:
            verify(data, p)
        except AssertionError:
            pass
        else:
            raise AssertionError(f"mutation at {pos:x} escaped verification")
        finally:
            data[pos] ^= 1
    print(f"{p.side} {build} {key} flow paths and deposit examples verified, {len(mutations)} mutations rejected")
    return build


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, action="append", required=True)
    paths = parser.parse_args().exe
    require({check(path) for path in paths} == set(PINS), f"pass all pinned images: {sorted(PINS)}")
