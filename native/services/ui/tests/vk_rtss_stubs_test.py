#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify RTSS-safe Windows x64 entry stubs for every Vulkan hook pointer in kiln.ui."""
import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

EXPECTED_HOOKS = (
    'hk_gipa',
    'hk_gdpa',
    'hk_create_instance',
    'hk_destroy_instance',
    'hk_create_device',
    'hk_destroy_device',
    'hk_get_queue',
    'hk_get_queue2',
    'hk_create_swapchain',
    'hk_destroy_swapchain',
    'hk_present',
    'hk_create_surface',
    'hk_create_shader_module',
    'hk_destroy_shader_module',
    'hk_create_compute_pipelines',
    'hk_create_graphics_pipelines',
)

EXPECTED_PROLOGUE = bytes.fromhex(
    '48894c2408'  # mov qword ptr [rsp + 0x08], rcx
    '4889542410'  # mov qword ptr [rsp + 0x10], rdx
    '4c89442418'  # mov qword ptr [rsp + 0x18], r8
)


def extract_block(text: str, start_marker: str, end_marker: str) -> str:
    start = text.index(start_marker)
    end = text.index(end_marker, start)
    return text[start:end]


def check_source(ui_dir: Path) -> None:
    vk_cpp = (ui_dir / 'vk.cpp').read_text(encoding='utf-8')
    stubs_h = (ui_dir / 'vk_rtss_stubs.h').read_text(encoding='utf-8')

    assert 'KUI_VK_RTSS_STUB' in stubs_h and 'KUI_VK_ENTRY' in stubs_h, 'vk_rtss_stubs.h missing stub macros'

    stub_decls = re.findall(
        r'KUI_VK_RTSS_STUB\(\s*([A-Za-z0-9_]+)\s*,\s*[A-Za-z0-9_:]+\s*,\s*\([^()]*\)\s*,\s*([A-Za-z0-9_]+)\s*\)',
        vk_cpp,
    )
    stub_map = {target: stub for stub, target in stub_decls}
    for hk in EXPECTED_HOOKS:
        assert hk in stub_map, f'missing KUI_VK_RTSS_STUB for {hk}'
        assert stub_map[hk] == f'rtss_{hk}', f'unexpected stub name {stub_map[hk]} for {hk}'
        assert re.search(rf'\bKUI_VK_NOINLINE\b[^;]*\b{re.escape(hk)}\s*\(', vk_cpp), (
            f'missing KUI_VK_NOINLINE forward declaration for {hk}'
        )

    swap_in_only = extract_block(vk_cpp, 'PFN_vkVoidFunction swap_in(', 'bool is_non_device_vk(')
    for inst_cmd in ('"vkGetInstanceProcAddr"', '"vkCreateInstance"', '"vkDestroyInstance"', '"vkCreateDevice"', '"vkCreateWin32SurfaceKHR"'):
        assert inst_cmd not in swap_in_only, (
            f'{inst_cmd} is not a device-level command and must not be dispatched in swap_in'
        )
    dispatch_blk = extract_block(vk_cpp, 'PFN_vkVoidFunction swap_in(', '// LoadLibraryExW can return')
    fog_blk = extract_block(vk_cpp, 'void prepare_fog_shader_hooks(', '}  // namespace')
    install_blk = extract_block(vk_cpp, 'bool vk_install(', 'KilnResult vk_subscribe_pre_overlay(')

    for label, blk in (('dispatch', dispatch_blk), ('fog_install', fog_blk), ('vk_install', install_blk)):
        raw_refs = re.findall(r'&\s*(hk_[A-Za-z0-9_]+)\b', blk)
        assert not raw_refs, f'{label} exposes raw &hk_* instead of KUI_VK_ENTRY(hk_*): {raw_refs}'

    assert '#define KUI_SWAP(' in dispatch_blk and 'KUI_VK_ENTRY(hk)' in dispatch_blk, (
        'swap_in macro KUI_SWAP does not wrap through KUI_VK_ENTRY(hk)'
    )
    entries_dispatch = set(re.findall(r'\bKUI_VK_ENTRY\(\s*(hk_[A-Za-z0-9_]+)\s*\)', dispatch_blk))
    entries_dispatch.update(re.findall(r'\bKUI_SWAP\([^,]+,[^,]+,\s*(hk_[A-Za-z0-9_]+)\s*\)', dispatch_blk))
    entries_install = set(re.findall(r'\bKUI_VK_ENTRY\(\s*(hk_[A-Za-z0-9_]+)\s*\)', fog_blk + '\n' + install_blk))

    expected_dispatch = set(EXPECTED_HOOKS)
    assert entries_dispatch == expected_dispatch, (
        f'swap_in/hk_gipa entry mismatch: missing={sorted(expected_dispatch - entries_dispatch)} '
        f'extra={sorted(entries_dispatch - expected_dispatch)}'
    )
    assert entries_install == set(EXPECTED_HOOKS), (
        f'vk_install entry mismatch: missing={sorted(set(EXPECTED_HOOKS) - entries_install)} '
        f'extra={sorted(entries_install - set(EXPECTED_HOOKS))}'
    )


def load_pdb_procs(pdb_path: Path, pe) -> dict[str, tuple[int, int]]:
    out = subprocess.check_output(['llvm-pdbutil', 'dump', '-symbols', str(pdb_path)], text=True)
    procs: dict[str, tuple[int, int]] = {}
    cur_name = None
    for line in out.splitlines():
        if 'S_LPROC32' in line or 'S_GPROC32' in line:
            idx = line.find('`')
            if idx >= 0:
                cur_name = line[idx + 1 : -1] if line.endswith('`') else line[idx + 1 :]
        elif cur_name and 'addr =' in line:
            m = re.search(r'addr = (\d+):(\d+), code size = (\d+)', line)
            if m and cur_name.startswith('kui::'):
                sec, off, sz = int(m.group(1)), int(m.group(2)), int(m.group(3))
                if 1 <= sec <= len(pe.sections):
                    short = cur_name.split('::')[-1]
                    if cur_name in (f'kui::{short}', f"kui::`anonymous namespace'::{short}"):
                        sec_va = pe.sections[sec - 1].VirtualAddress
                        procs[short] = (sec_va + off, sz)
            cur_name = None
    return procs


def verify_stub_bytes(name: str, stub_rva: int, raw: bytes, target_name: str, target_rva: int, img_base: int) -> None:
    from capstone import Cs, CS_ARCH_X86, CS_MODE_64
    from capstone.x86 import (
        X86_GRP_CALL,
        X86_GRP_INT,
        X86_GRP_IRET,
        X86_GRP_JUMP,
        X86_GRP_RET,
        X86_OP_IMM,
        X86_OP_MEM,
        X86_REG_RIP,
        X86_REG_RSP,
    )

    assert stub_rva % 16 == 0, f'{name} RVA {hex(stub_rva)} is not 16-byte aligned'
    assert len(raw) >= 20, f'{name} size {len(raw)} < 20 bytes'
    assert raw[0] != 0x55, f'{name} starts with 0x55 (push rbp), which RTSS skips'
    assert not (0x50 <= raw[0] <= 0x57), f'{name} starts with push reg ({hex(raw[0])})'
    assert not (raw[0] == 0x41 and 0x50 <= raw[1] <= 0x57), f'{name} starts with REX.B push ({raw[:2].hex()})'
    assert raw[0] not in (0xEB, 0xE9, 0xFF), f'{name} starts with branch opcode {hex(raw[0])}'
    assert raw[:2] != b'\x8b\xff', f'{name} starts with mov edi, edi hotpatch'

    md = Cs(CS_ARCH_X86, CS_MODE_64)
    md.detail = True
    insns = list(md.disasm(raw, img_base + stub_rva))
    assert insns, f'{name} failed to disassemble'

    boundaries = set()
    off = 0
    forbidden_groups = {X86_GRP_JUMP, X86_GRP_CALL, X86_GRP_RET, X86_GRP_INT, X86_GRP_IRET}
    for ins in insns:
        assert ins.address - (img_base + stub_rva) == off, f'{name} disassembly gap at {hex(off)}'
        if off < 15:
            assert not (set(ins.groups) & forbidden_groups), (
                f'{name} prefix instruction at +{off} is control-flow: {ins.mnemonic} {ins.op_str}'
            )
            _, regs_write = ins.regs_access()
            assert X86_REG_RSP not in regs_write, (
                f'{name} prefix instruction at +{off} mutates RSP: {ins.mnemonic} {ins.op_str}'
            )
            for op in ins.operands:
                if op.type == X86_OP_MEM:
                    assert op.mem.base != X86_REG_RIP, (
                        f'{name} prefix instruction at +{off} uses RIP-relative memory: {ins.mnemonic} {ins.op_str}'
                    )
        off += ins.size
        boundaries.add(off)

    assert 5 in boundaries, f'{name} does not have an instruction boundary at byte 5: boundaries={sorted(boundaries)}'
    assert 10 in boundaries, f'{name} does not have an instruction boundary at byte 10: boundaries={sorted(boundaries)}'
    assert 15 in boundaries, f'{name} does not have an instruction boundary at byte 15: boundaries={sorted(boundaries)}'
    assert raw[:15] == EXPECTED_PROLOGUE, (
        f'{name} prologue mismatch: got {raw[:15].hex()}, expected {EXPECTED_PROLOGUE.hex()}'
    )

    tail = [ins for ins in insns if ins.address == img_base + stub_rva + 15]
    assert len(tail) == 1 and tail[0].mnemonic == 'jmp' and tail[0].bytes[0] == 0xE9 and tail[0].size == 5, (
        f'{name} tail at +15 is not 5-byte E9 jmp rel32: {[f"{i.mnemonic} {i.op_str}" for i in tail]}'
    )
    assert tail[0].operands[0].type == X86_OP_IMM
    jmp_dest_rva = tail[0].operands[0].imm - img_base
    assert jmp_dest_rva == target_rva, (
        f'{name} jumps to RVA {hex(jmp_dest_rva)}, expected {target_name} at RVA {hex(target_rva)}'
    )


def scan_caller_stubs(pe, md, img_base: int, procs: dict[str, tuple[int, int]],
                      required_callers: tuple[str, ...], optional_callers: tuple[str, ...],
                      stub_rvas: dict[int, str], target_rvas: dict[int, str]) -> set[str]:
    from capstone.x86 import X86_OP_MEM, X86_REG_RIP

    seen: set[str] = set()
    for caller in required_callers:
        assert caller in procs, f'PDB missing {caller}'
    for caller in required_callers + optional_callers:
        if caller not in procs:
            continue
        crva, csz = procs[caller]
        craw = pe.get_data(crva, csz)
        for ins in md.disasm(craw, img_base + crva):
            for op in ins.operands:
                if op.type == X86_OP_MEM and op.mem.base == X86_REG_RIP:
                    ref_rva = (ins.address + ins.size + op.mem.disp) - img_base
                    assert ref_rva not in target_rvas, (
                        f'{caller} at {hex(ins.address - img_base)} directly references raw {target_rvas[ref_rva]} '
                        f'instead of rtss_{target_rvas[ref_rva]}'
                    )
                    if ref_rva in stub_rvas:
                        seen.add(stub_rvas[ref_rva])
    return seen


def verify_dll(dll_path: Path, pdb_path: Path) -> None:
    import pefile
    from capstone import Cs, CS_ARCH_X86, CS_MODE_64

    pe = pefile.PE(str(dll_path))
    img_base = pe.OPTIONAL_HEADER.ImageBase
    procs = load_pdb_procs(pdb_path, pe)

    stub_rvas = {}
    target_rvas = {}
    for hk in EXPECTED_HOOKS:
        stub = f'rtss_{hk}'
        assert stub in procs, f'PDB missing stub symbol {stub}'
        assert hk in procs, f'PDB missing target symbol {hk}'
        stub_rva, stub_sz = procs[stub]
        tgt_rva, _ = procs[hk]
        stub_rvas[stub_rva] = stub
        target_rvas[tgt_rva] = hk

        raw = pe.get_data(stub_rva, stub_sz)
        assert len(raw) == stub_sz, f'{stub} truncated PE read ({len(raw)} != {stub_sz})'
        verify_stub_bytes(stub, stub_rva, raw, hk, tgt_rva, img_base)

    assert len(stub_rvas) == len(EXPECTED_HOOKS), 'ICF folded stub addresses!'
    assert len(target_rvas) == len(EXPECTED_HOOKS), 'ICF folded target hk_* addresses!'

    # Check that both dispatch (hk_gdpa/hk_gipa/swap_in) and install (vk_install/prepare_fog_shader_hooks)
    # reference all 14 stubs and never the raw hk_* targets.
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    md.detail = True
    expected_stubs = {f'rtss_{hk}' for hk in EXPECTED_HOOKS}

    seen_dispatch = scan_caller_stubs(
        pe, md, img_base, procs, ('hk_gdpa', 'hk_gipa'), ('swap_in',), stub_rvas, target_rvas
    )
    assert seen_dispatch == expected_stubs, (
        f'not all stubs referenced in dispatch (hk_gdpa/hk_gipa/swap_in): missing={sorted(expected_stubs - seen_dispatch)}'
    )

    seen_install = scan_caller_stubs(
        pe, md, img_base, procs, ('vk_install',), ('prepare_fog_shader_hooks',), stub_rvas, target_rvas
    )
    assert seen_install == expected_stubs, (
        f'not all stubs referenced in install (vk_install/prepare_fog_shader_hooks): '
        f'missing={sorted(expected_stubs - seen_install)}'
    )
    print(f'vk_rtss_stubs: verified {len(EXPECTED_HOOKS)} unique 16-byte-aligned stubs in {dll_path.name}')


def verify_fallback_clang_cl(ui_dir: Path, out_dir: Path) -> bool:
    if not shutil.which('clang-cl') or not shutil.which('lld-link') or not shutil.which('llvm-pdbutil'):
        return False
    import pefile

    out_dir.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out_dir, prefix='probe-') as tmp_name:
        tmp_dir = Path(tmp_name)
        probe_cpp = tmp_dir / 'vk_rtss_stubs_probe.cpp'
        lines = [
            '#define VKAPI_CALL __stdcall',
            '#include "vk_rtss_stubs.h"',
            'namespace kui {',
            'namespace {',
        ]
        for i, hk in enumerate(EXPECTED_HOOKS, 1):
            lines.append(f'KUI_VK_NOINLINE int VKAPI_CALL {hk}(int x) {{ return x + {i}; }}')
        for hk in EXPECTED_HOOKS:
            lines.append(f'KUI_VK_RTSS_STUB(rtss_{hk}, int, (int x), {hk})')
        lines.append('}  // namespace')
        lines.append('}  // namespace kui')
        lines.append('extern "C" __declspec(dllexport) const void* probe_table(int i) {')
        lines.append('    static const void* const kStubs[] = {')
        for hk in EXPECTED_HOOKS:
            lines.append(f'        reinterpret_cast<const void*>(&kui::rtss_{hk}),')
        lines.append('    };')
        lines.append(f'    return kStubs[i % {len(EXPECTED_HOOKS)}];')
        lines.append('}')
        probe_cpp.write_text('\n'.join(lines) + '\n', encoding='utf-8')

        for opt in ('/O2', '/Od'):
            tag = opt.lstrip('/')
            probe_obj = tmp_dir / f'probe_{tag}.obj'
            probe_dll = tmp_dir / f'probe_{tag}.dll'
            probe_pdb = tmp_dir / f'probe_{tag}.pdb'
            subprocess.run(
                [
                    'clang-cl',
                    '--target=x86_64-pc-windows-msvc',
                    opt,
                    '/EHa',
                    '/Zi',
                    '/W4',
                    '/WX',
                    f'-I{ui_dir}',
                    '/c',
                    f'/Fo{probe_obj}',
                    str(probe_cpp),
                ],
                check=True,
            )
            subprocess.run(
                [
                    'lld-link',
                    '/DLL',
                    '/NOENTRY',
                    '/NODEFAULTLIB',
                    '/OPT:REF',
                    '/OPT:ICF',
                    '/DEBUG',
                    f'/PDB:{probe_pdb}',
                    f'/OUT:{probe_dll}',
                    str(probe_obj),
                ],
                check=True,
            )

            pe = pefile.PE(str(probe_dll))
            img_base = pe.OPTIONAL_HEADER.ImageBase
            procs = load_pdb_procs(probe_pdb, pe)
            stub_rvas = set()
            for hk in EXPECTED_HOOKS:
                stub = f'rtss_{hk}'
                stub_rva, stub_sz = procs[stub]
                tgt_rva, _ = procs[hk]
                stub_rvas.add(stub_rva)
                raw = pe.get_data(stub_rva, stub_sz)
                verify_stub_bytes(stub, stub_rva, raw, hk, tgt_rva, img_base)
            assert len(stub_rvas) == len(EXPECTED_HOOKS), f'ICF folded {tag} probe stub addresses!'
    if out_dir.exists() and not any(out_dir.iterdir()):
        out_dir.rmdir()
    print(f'vk_rtss_stubs: verified {len(EXPECTED_HOOKS)} stubs via clang-cl + lld-link probe DLL (/O2 and /Od)')
    return True


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument('--dll', type=Path)
    ap.add_argument('--pdb', type=Path)
    ap.add_argument('--require-dll', action='store_true')
    args = ap.parse_args()

    here = Path(__file__).resolve().parent
    ui_dir = here.parent
    repo = ui_dir.parents[2]
    check_source(ui_dir)
    print(f'vk_rtss_stubs: source wiring verified ({len(EXPECTED_HOOKS)} hooks)')

    kiln_out = Path(os.environ.get('KILN_OUT', repo / 'native/build'))
    dll = args.dll or (kiln_out / 'cmake/bin/services/kiln-ui.dll')
    pdb = args.pdb or (dll.with_suffix('.pdb'))

    if dll.exists() and pdb.exists():
        verify_dll(dll, pdb)
        return 0
    if args.require_dll or args.dll is not None or args.pdb is not None:
        raise SystemExit(f'missing built kiln-ui binary/PDB: {dll} / {pdb}')
    if verify_fallback_clang_cl(ui_dir, kiln_out / 'ui-rtss-stubs-test'):
        return 0
    print('SKIP vk_rtss_stubs binary check: kiln-ui.dll not built and clang-cl unavailable')
    return 0


if __name__ == '__main__':
    sys.exit(main())
