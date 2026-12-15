#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static regression check for the two pinned server water paths in docs/re/world.md.

Pass --exe <copy> once for the dedicated server and once for the hosting client.
Only the image and the corresponding sigdb record are read. No target code runs.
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


PINS = {
    27235125: Sites("server", 0x7C6710, 0x675580, 0x9075F0, 0x8E1020, 0x7C3430,
                    0x7CDA40, 0x888A40, 0x9183B0, 0x918390, 0x918020,
                    0x91AD50, 0x916350, 0x912750, 0x9142E0, 0x895980,
                    0x8F6C80, 0x880D20, 0x8E2080, 0x8A6D80, 0x8E1370, 0x913840,
                    0x906B30, 0x9071D0, 0x8DE260, 0x8AD0F0, 0x8E0940, 0x870B60),
    27234833: Sites("client", 0xE80920, 0x9DC6B0, 0x119E840, 0x1178F70, 0xE7D960,
                    0xE87AE0, 0x1121490, 0x11AF390, 0x11AF370, 0x11AF000,
                    0x11B1D30, 0x11AD330, 0x11A9730, 0x11AB2C0, 0x112DF30,
                    0x118E9B0, 0x1119990, 0x1179F30, 0x113EFA0, 0x11792C0, 0x11AA820,
                    0x119DD80, 0x119E420, 0x11761B0, 0x1145240, 0x1178890, 0x11097D0),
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


def verify(data, p):
    def window(base, length):
        code = decode(data, base, length)
        require(bool(code), f"no instructions at {base:x}")
        return code

    ordered(window(p.owner, 0x1000), f"call {p.clock:#x}", "test al, al", "mov r12b, 1",
            "mov rcx, qword ptr [r14 + 0x1a8]", f"call {p.enqueue:#x}", f"call {p.zones:#x}",
            "movzx edx, r12b", f"call {p.late:#x}")
    ordered(window(p.clock, 0x210), "lea rcx, [rbx - 0xfe502b]", "idiv qword ptr [rsi + 0x15feec0]")
    ordered(window(p.enqueue, 0xe0), "mov rdi, qword ptr [rcx]", "movzx edx, byte ptr [rdi + 0x3e5ec]",
            "cmp dl, 2", "cmp byte ptr [rdi + 0x3e5ed], 3", "cmp qword ptr [rcx + 0x118], 0",
            "cmp byte ptr [rdi + 0x3e5d2], 0", "cmp dword ptr [rdi + 0x3e5c0], 0",
            "cmp byte ptr [rdi + 0x3e5d8], 0", "inc dword ptr [rdi + 0x3e5bc]",
            f"lea rcx, @{p.callback:x}", "mov dword ptr [rsp + 0x38], 1", "mov dword ptr [rsp + 0x3c], 1")
    ordered(window(p.late, 0x4a0), "test bl, bl", f"call {p.changed:#x}", "test al, al",
            "mov dword ptr [rsp + 0x58], 0x640", f"call {p.fanout:#x}",
            f"call {p.interests:#x}", f"call {p.replication:#x}")
    # The compare skips only the optional input refresh. Both branches reach the same slot fan-out.
    late = window(p.late, 0x100)
    jump, = [op for pc, op in late if pc == p.late + 0xc3]
    require(jump == f"je {p.late + 0xe7:#x}", f"changed branch at {p.late:x}: {jump}")
    ordered(window(p.changed, 10), "cmp dword ptr [rcx + 0x124], edx", "setne al", "ret")
    ordered(window(p.fanout, 0xe8), "mov r11, qword ptr [rax + 0xd420]", "imul r10, rax, 0x84480",
            "cmp byte ptr [r10 + 8], 0", "cmp r8b, 0x10", "cmp r9d, 0x11", f"lea rax, @{p.slot:x}",
            "mov rax, qword ptr [rcx + 0x130]", "cmp r8b, 1")
    ordered(window(p.slot, 0x20), "mov eax, dword ptr [rcx + 0x10]", "imul rdx, rax, 0x84480",
            "add rdx, qword ptr [rcx + 8]", f"jmp {p.visit:#x}")
    ordered(window(p.interests, 0x3e4), "mov eax, dword ptr [rdx + 0x1c]",
            "mov dword ptr [r8 + 0x3e5c0], eax", "inc dword ptr [rcx + 0x128]", f"call {p.update:#x}")
    ordered(window(p.update, 0x260), "cmp byte ptr [rcx + 0x3e5d2], 0", "cmp dword ptr [rcx + 0x3e5c0], 0",
            f"call {p.chunks:#x}", f"call {p.work:#x}")

    ordered(window(p.callback, 11), "mov rcx, qword ptr [rcx]", "mov rcx, qword ptr [rcx]", f"jmp {p.dispatch:#x}")
    ordered(window(p.dispatch, 0x88), "mov edi, 0x74", "mov edx, dword ptr [rax + 0x1020]",
            "cmovb edi, edx", f"call {p.select:#x}", "cmp qword ptr [rbx + 0x800], 0", f"call {p.batch:#x}")
    ordered(window(p.batch, 0x4b0), "mov byte ptr [rcx + 0x3e5d8], 1", f"call {p.schedule:#x}",
            "mov byte ptr [r13 + 0x3e5d8], r14b")
    ordered(window(p.schedule, 0x118), f"lea rax, @{p.job:x}")
    ordered(window(p.job, 0x20), f"call {p.column:#x}")
    ordered(window(p.column, 0x630), f"call {p.neighbours:#x}")
    ordered(window(p.neighbours, 0x5c0), f"call {p.advance:#x}")
    ordered(window(p.advance, 0x350), f"call {p.transfer:#x}", f"call {p.alternate:#x}")

    # Four candidate directions. The zero-count path leaves before division. Both normal
    # deposit sites consume the returned remainder. An intermediate path uses different accounting.
    code = window(p.transfer, 0x2410)
    deposit = (f"call {p.deposit:#x}", "sub r15d, dword ptr [rax + 0x18]", "add r12d, r15d", "sub ebx, r15d")
    ordered(code, "inc r12d", "shl edx, cl", "shr eax, 1", "add r13d, edx", "cmp r14d, 4",
            "test r12d, r12d", f"je {p.transfer + 0x2563:#x}", "div r12d", "shr r15d, 1", "cmp r15d, ebx", "cmovb eax, r15d",
            "mov r15d, ebx", "cmovb r15d, r9d", "cmp ecx, 3", f"je {p.transfer + 0x1911:#x}",
            "mov eax, 0x1388", "cmp r15d, eax", "cmovb eax, r15d", "mov r15d, eax",
            "cmp ecx, 1", f"je {p.transfer + 0x1920:#x}", "cmp r15d, 4", f"jb {p.transfer + 0x2552:#x}",
            "cmp r15d, 0x10", *deposit,
            f"call {p.deferred:#x}", "sub ebx, r15d", "add r12d, r15d", *deposit)
    require(sum(op == deposit[0] for _, op in code) == 2, "deposit call count changed")
    loss = window(p.deposit, 0xa7)
    ordered(loss, "cmp r10d, 0xa", "movzx ecx, word ptr [rax + 2]", "shr ecx, 0xd",
            "and ecx, 3", "sub ecx, 1", "cmp ecx, 1", "cvttss2si rsi, xmm0", "cvttss2si rsi, xmm0")
    factors = []
    for pc, op in loss:
        if op.startswith("mulss xmm0, dword ptr [rip "):
            addr = pc + 8 + struct.unpack_from("<i", data, pc + 4)[0]
            factors.append(data[addr:addr + 4])
    require(factors == [struct.pack("<f", n) for n in (0.8, 0.95)], "packed-mode factors changed")


def check(path):
    key = hashlib.sha256(path.read_bytes()).hexdigest()
    records = list((ROOT / "sigdb" / "builds").glob(f"*/{key}.json"))
    require(len(records) == 1, f"no unique build record for {key}")
    record = json.loads(records[0].read_text())
    build = record["steam_build"]
    require(build in PINS, f"unqualified build {build}")
    p = PINS[build]
    require(records[0].parent.name == p.side, "unexpected game side")
    require(int(record["symbols"]["queries/WaterServerUpdate"], 0) == p.zones, "zone entry moved")
    require(int(record["constants"]["queries/water.server_sim"], 0) == 0x1a8, "simulation handle moved")
    data = Image(path).img
    if not isinstance(data, bytearray):
        data = bytearray(data)
    verify(data, p)
    # Independently break the update counter, the optional refresh branch worker stride, cap, threshold branch and packed-mode extraction.
    for pos in (p.enqueue + 0x6c, p.late + 0xc4, p.slot + 6, p.transfer + 0x1903, p.transfer + 0x1915, p.deposit + 0x56):
        data[pos] ^= 1
        try:
            verify(data, p)
        except AssertionError:
            pass
        else:
            raise AssertionError(f"mutation at {pos:x} escaped verification")
        finally:
            data[pos] ^= 1
    print(f"{p.side} {build} {key} flow dispatch verified, 6 mutations rejected")
    return build


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, action="append", required=True)
    paths = parser.parse_args().exe
    require({check(path) for path in paths} == set(PINS), "pass both pinned images")
