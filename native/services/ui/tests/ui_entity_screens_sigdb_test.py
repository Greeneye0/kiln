#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Statically qualify the game's screens about an entity (ui.entity_screens) on explicit read-only PE copies.

    python3 -I native/services/ui/tests/ui_entity_screens_sigdb_test.py --client <client.exe> --server <server.exe>

Requires Capstone. No game code is run and no file is mutated. kiln.ui.entityscreens (ui_native_entity_screens.cpp) puts
one mid hook at the player-UI update's merge point, calls the HUD screen setter and reads/writes four fields of the play
data; every other name is a guard of what the game does around them. Checked here: every name resolves once at its
measured address, inside its function; the hook site (whole position-independent instructions under a 5- or 14-byte
jump, no branch into them, rsi the play data there); the order inside the update (merge, entity store, the target's
workshop read, the target maintenance) and that Kiln's two writes are the game's own accepted-interaction writes; the
setter is a leaf writing only the screen bytes; the workshop is ClientCraftingInteraction.workshopId (reflection
catalog); the target is kept on 25 and 27 and dropped only when the entity is gone (no distance); the HUD dispatcher
needs exactly target and workshop for both crafting screens and draws both with the same builder (why
STATION_CRAFTING is in v1); the adapter's measured SHA, names and values agree with the definitions; a changed,
missing, ambiguous or disagreeing anchor turns off ui.entity_screens only.
"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import re
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86 import X86_OP_IMM, X86_OP_MEM, X86_REG_RIP, X86_REG_RSI, X86_REG_ESI, X86_REG_SI, X86_REG_SIL  # noqa: E402
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = "ui.entity_screens"
SHA = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77"    # client 26430625
SHA2 = "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c"   # client 27054636 (0.2.0-dev.32.6)
SHA3 = "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d"   # client 27063612 (hotfix: 27054636's code moved)
SHA4 = "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33"   # client 27093864 (hotfix: 27063612's code moved)
SHA5 = "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6"   # client 27234833 (27093864's code moved)
SHA6 = "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478"   # client 27410447
SERVERS = {"f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",  # 26430253
           "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605",  # 27054986
           "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956",  # 27094742
           "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3",  # 27235125
           "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"}  # 27410843
UNSCOPED = {"ui/EntityScreenUpdate", "ui/EntityScreenSetter", "ui/EntityScreenDispatch"}
HUD_STATION, HUD_NPC, HUD_FACTORY, HUD_NO_UI = 25, 27, 28, 51


def build(update, dispatch, setter, setter_size, off, captured, constants, **facts):
    """One measured client's layout: the update, the dispatcher, the setter; each name's offset in its function."""
    names = {"ui/EntityScreenUpdate": update, "ui/EntityScreenSetter": setter, "ui/EntityScreenDispatch": dispatch}
    for n, o in off.items():
        names[n] = (dispatch if n in DISPATCH_NAMES else update) + o
    return dict(update=update, dispatch=dispatch, setter=setter, setter_size=setter_size, merge=update + off["ui/EntityScreenMerge"],
                names=names, captured=captured, constants=constants, **facts)


DISPATCH_NAMES = {"ui/EntityScreenSwitch", "ui/EntityScreenNpcCase", "ui/EntityScreenNpcCraft", "ui/EntityScreenClose",
                  "ui/EntityScreenStationCase", "ui/EntityScreenStationCraft"}
# Per measured client. Client 27054636's player-UI update, dispatcher and setter are the same logic at other offsets:
# play.entity moved +0x18 -> +0x20 (captured), the NPC case tests the workshop with a cmp, the setter first sends
# screens 29..37 and 48 through a new test (the screens Kiln asks for never), the target maintenance clears on one path.
# Client 27063612 is 27054636's code at other addresses (same offsets and values; its own strategy where a displacement
# moved). Client 27093864 likewise from 27063612 (its own strategy for the update's event and merge spans and the
# switch, whose tables moved with it).
BUILDS = {
    SHA: build(0x2B8430, 0xBE87D0, 0x1221D00, 0xA5,
               {"ui/EntityScreenAccepted": 0x4B2, "ui/EntityScreenEvent": 0x5BF, "ui/EntityScreenMerge": 0x5F2,
                "ui/EntityScreenEntity": 0x75A, "ui/EntityScreenHydrate": 0x14D7, "ui/EntityScreenKeep": 0x2651,
                "ui/EntityScreenSwitch": 0xCAB, "ui/EntityScreenNpcCase": 0xCD4, "ui/EntityScreenNpcCraft": 0xD61,
                "ui/EntityScreenClose": 0xD86, "ui/EntityScreenStationCase": 0xD9F, "ui/EntityScreenStationCraft": 0xE12},
               {"ui/EntityScreenIterEntity": 0x9BF9E0, "ui/EntityScreenComponent": 0x9BF540,
                "ui/EntityScreenClosesTarget": 0x1221C10, "ui/EntityScreenExists": 0x9A9360,
                "ui/EntityScreenUiApp": 0x283F4A8, "ui/EntityScreenCraftingMenu": 0xB80130,
                "ui/EntityScreenToggle": 0xD74850},
               {"ui/entity_screens.target": 0x2C50, "ui/entity_screens.workshop": 0x2E48, "ui/entity_screens.hud": 0x1CD8,
                "ui/entity_screens.entity": 0x18, "ui/entity_screens.workshop_id": 0xC},
               strategy=0, merge_insns=(("mov", "rdx, qword ptr [rbp + 0x1a0]"), ("lea", "rcx, [rsi + 0x1e60]")),
               merge_call="0x1222f90", merge_before="r14d, byte ptr [rbp + 0x2d5e8]", jump_table=(0x2BEE34, 0x2BDAB0),
               jumps_to_merge=0x512, rsi_load=(0x158, "rsi, qword ptr [rbp + 0x220]"), event_rcx=0x5B6,
               r9_zero=0x49E, event_movzx=0x5C5, event_call=0x5C8,
               stores=["0x4b2", "0x4b8", "0x5bf", "0x14da", "0x269d", "0x28a7"],
               iterator=(0x6F8, "rdi, qword ptr [rbp + 0x2d5e0]"), iter_calls=(0x499, 0x5A2), gate=(0x1339, 0x18DB),
               hydrate_load="r8, qword ptr [rbp + 0x2a0]", event_lea=(0x576, 0x582, 0x589),
               component_checks=((0x6, "test", "r8, r8"), (0xB, "test", "rdx, rdx"), (0xE, "je", 0x68)),
               keep=dict(cmp30=0x10, call_closes=0x19, call_exists=0x43, clears=((0x4C, "edi"), (0x256, "edi")),
                         zero=(0x2B8430 + 0x25F1, 0x2B8430 + 0x2610, 0x2B8430 + 0x261E), zero_reg="edi, edi", capture=0x26),
               closes_map=0x1221C44, exists_size=0x6E, exists_callee="0x9b4dc0",
               setter_rets=(0x7E, 0xA4),
               setter_stores=["byte ptr [r8 + 0x1cd8]", "byte ptr [r8 + 0x1cd9]", "byte ptr [rcx + 0x1cd8]", "byte ptr [rcx + 0x1cd9]"],
               setter_head=((0x0, "movzx", "r10d, byte ptr [rcx + 0x1cd8]"), (0xB, "movzx", "r9d, dl"),
                            (0xF, "cmp", "r9b, r10b"), (0x18, "cmp", "r9b, 2"), (0x77, "mov", "byte ptr [r8 + 0x1cd8], r9b")),
               setter_gate=None,
               switch_table=(0xBEA0B4, 0xBEA0D8), default=0xEEB, edi_zero=0xA4,
               npc_case=dict(target_je=0x23, workshop=("mov", "r9d, dword ptr [rax + 0x2e48]", 0x29), workshop_je=0x33,
                             play=0x19, cmp=0x1D, craft_mark="byte ptr [rbp + 0x1168], 1", craft_size=0x24),
               station_case=dict(target_je=0x23, workshop=("mov", "edx, dword ptr [rax + 0x2e48]", 0x25), workshop_je=0x2D,
                                 play=0x19, cmp=0x1D, craft_mark="byte ptr [rbp + 0x1168], 1", craft_size=0x24),
               psu=(0xC61135, 0xC612B4), play_state_ui=0xC603D0),
    SHA2: build(0x2BB1F0, 0xBF2F60, 0x1250BE0, 0xD9,
                {"ui/EntityScreenAccepted": 0x4B5, "ui/EntityScreenEvent": 0x5C2, "ui/EntityScreenMerge": 0x5F5,
                 "ui/EntityScreenEntity": 0x767, "ui/EntityScreenHydrate": 0x1535, "ui/EntityScreenKeep": 0x2680,
                 "ui/EntityScreenSwitch": 0xD02, "ui/EntityScreenNpcCase": 0xD2B, "ui/EntityScreenNpcCraft": 0xE0C,
                 "ui/EntityScreenClose": 0xE2A, "ui/EntityScreenStationCase": 0xE43, "ui/EntityScreenStationCraft": 0xEB6},
                {"ui/EntityScreenIterEntity": 0x9C6120, "ui/EntityScreenComponent": 0x9C5C80,
                 "ui/EntityScreenClosesTarget": 0x1250AF0, "ui/EntityScreenExists": 0x9AFD30,
                 "ui/EntityScreenUiApp": 0x287A4C8, "ui/EntityScreenCraftingMenu": 0xB89D70,
                 "ui/EntityScreenToggle": 0xD8DCA0},
                {"ui/entity_screens.target": 0x2C50, "ui/entity_screens.workshop": 0x2E48, "ui/entity_screens.hud": 0x1CD8,
                 "ui/entity_screens.entity": 0x20, "ui/entity_screens.workshop_id": 0xC},
                strategy=1, merge_insns=(("mov", "rdx, qword ptr [rbp + 0x1a8]"), ("lea", "rcx, [rsi + 0x1e60]")),
                merge_call="0x1251ee0", merge_before="r14d, byte ptr [rbp + 0x2d608]", jump_table=(0x2C1C54, 0x2C08F8),
                jumps_to_merge=0x515, rsi_load=(0x158, "rsi, qword ptr [rbp + 0x228]"), event_rcx=0x5B9,
                r9_zero=0x4A1, event_movzx=0x5C8, event_call=0x5CB,
                stores=["0x4b5", "0x4bb", "0x5c2", "0x1538", "0x26bb"],
                iterator=(0x705, "rdi, qword ptr [rbp + 0x2d600]"), iter_calls=(0x49C, 0x5A5), gate=(0x1355, 0x193E),
                hydrate_load="r8, qword ptr [rbp + 0x2b0]", event_lea=(0x579, 0x584, 0x58B),
                component_checks=((0x6, "test", "r8, r8"), (0xB, "test", "rdx, rdx"), (0xE, "je", 0x68)),
                keep=dict(cmp30=0xC, call_closes=0x11, call_exists=0x30, clears=((0x3B, "ebx"),),
                          zero=(0x2BD870 + 0x39,), zero_reg="ebx, ebx", capture=0x1A),
                closes_map=0x1250B24, exists_size=0x6E, exists_callee="0x9bb4e0",
                setter_rets=(0xB0, 0xD8), setter_stores=["byte ptr [r9 + 0x1cd8]", "byte ptr [r9 + 0x1cd9]"],
                setter_head=((0x38, "movzx", "r10d, byte ptr [r9 + 0x1cd8]"), (0x40, "cmp", "dl, r10b"),
                             (0x49, "cmp", "dl, 2"), (0xA9, "mov", "byte ptr [r9 + 0x1cd8], dl")),
                setter_gate=dict(table=(0xE4, 0xDC), normal=0x38, gated=0x2A, tested=set(range(29, 38)) | {48}),
                switch_table=(0xBF4AA8, 0xBF4ACC), default=0xF8F, edi_zero=0xA3,
                npc_case=dict(target_je=0x54, workshop=("cmp", "dword ptr [rax + 0x2e48], edi", 0x5A), workshop_je=0x60,
                              play=0x4A, cmp=0x4E, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x19),
                station_case=dict(target_je=0x23, workshop=("mov", "edx, dword ptr [rax + 0x2e48]", 0x25), workshop_je=0x2D,
                                  play=0x19, cmp=0x1D, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x24),
                psu=(0xC71445, 0xC715C4), play_state_ui=0xC706E0),
    SHA3: build(0x2BB1F0, 0xBF2F00, 0x12516C0, 0xD9,
                {"ui/EntityScreenAccepted": 0x4B5, "ui/EntityScreenEvent": 0x5C2, "ui/EntityScreenMerge": 0x5F5,
                 "ui/EntityScreenEntity": 0x767, "ui/EntityScreenHydrate": 0x1535, "ui/EntityScreenKeep": 0x2680,
                 "ui/EntityScreenSwitch": 0xD02, "ui/EntityScreenNpcCase": 0xD2B, "ui/EntityScreenNpcCraft": 0xE0C,
                 "ui/EntityScreenClose": 0xE2A, "ui/EntityScreenStationCase": 0xE43, "ui/EntityScreenStationCraft": 0xEB6},
                {"ui/EntityScreenIterEntity": 0x9C6090, "ui/EntityScreenComponent": 0x9C5BF0,
                 "ui/EntityScreenClosesTarget": 0x12515D0, "ui/EntityScreenExists": 0x9AFCA0,
                 "ui/EntityScreenUiApp": 0x287C4C8, "ui/EntityScreenCraftingMenu": 0xB89D20,
                 "ui/EntityScreenToggle": 0xD8DB90},
                {"ui/entity_screens.target": 0x2C50, "ui/entity_screens.workshop": 0x2E48, "ui/entity_screens.hud": 0x1CD8,
                 "ui/entity_screens.entity": 0x20, "ui/entity_screens.workshop_id": 0xC},
                strategy=2, merge_insns=(("mov", "rdx, qword ptr [rbp + 0x1a8]"), ("lea", "rcx, [rsi + 0x1e60]")),
                merge_call="0x12529c0", merge_before="r14d, byte ptr [rbp + 0x2d608]", jump_table=(0x2C1C54, 0x2C08F8),
                jumps_to_merge=0x515, rsi_load=(0x158, "rsi, qword ptr [rbp + 0x228]"), event_rcx=0x5B9,
                r9_zero=0x4A1, event_movzx=0x5C8, event_call=0x5CB,
                stores=["0x4b5", "0x4bb", "0x5c2", "0x1538", "0x26bb"],
                iterator=(0x705, "rdi, qword ptr [rbp + 0x2d600]"), iter_calls=(0x49C, 0x5A5), gate=(0x1355, 0x193E),
                hydrate_load="r8, qword ptr [rbp + 0x2b0]", event_lea=(0x579, 0x584, 0x58B),
                component_checks=((0x6, "test", "r8, r8"), (0xB, "test", "rdx, rdx"), (0xE, "je", 0x68)),
                keep=dict(cmp30=0xC, call_closes=0x11, call_exists=0x30, clears=((0x3B, "ebx"),),
                          zero=(0x2BD870 + 0x39,), zero_reg="ebx, ebx", capture=0x1A),
                closes_map=0x1251604, exists_size=0x6E, exists_callee="0x9bb450",
                setter_rets=(0xB0, 0xD8), setter_stores=["byte ptr [r9 + 0x1cd8]", "byte ptr [r9 + 0x1cd9]"],
                setter_head=((0x38, "movzx", "r10d, byte ptr [r9 + 0x1cd8]"), (0x40, "cmp", "dl, r10b"),
                             (0x49, "cmp", "dl, 2"), (0xA9, "mov", "byte ptr [r9 + 0x1cd8], dl")),
                setter_gate=dict(table=(0xE4, 0xDC), normal=0x38, gated=0x2A, tested=set(range(29, 38)) | {48}),
                switch_table=(0xBF4A48, 0xBF4A6C), default=0xF8F, edi_zero=0xA3,
                npc_case=dict(target_je=0x54, workshop=("cmp", "dword ptr [rax + 0x2e48], edi", 0x5A), workshop_je=0x60,
                              play=0x4A, cmp=0x4E, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x19),
                station_case=dict(target_je=0x23, workshop=("mov", "edx, dword ptr [rax + 0x2e48]", 0x25), workshop_je=0x2D,
                                  play=0x19, cmp=0x1D, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x24),
                psu=(0xC712D5, 0xC71454), play_state_ui=0xC70570),
    SHA4: build(0x2BB320, 0xBF3470, 0x1250C40, 0xD9,
                {"ui/EntityScreenAccepted": 0x4B5, "ui/EntityScreenEvent": 0x5C2, "ui/EntityScreenMerge": 0x5F5,
                 "ui/EntityScreenEntity": 0x767, "ui/EntityScreenHydrate": 0x1535, "ui/EntityScreenKeep": 0x2680,
                 "ui/EntityScreenSwitch": 0xD02, "ui/EntityScreenNpcCase": 0xD2B, "ui/EntityScreenNpcCraft": 0xE0C,
                 "ui/EntityScreenClose": 0xE2A, "ui/EntityScreenStationCase": 0xE43, "ui/EntityScreenStationCraft": 0xEB6},
                {"ui/EntityScreenIterEntity": 0x9C63D0, "ui/EntityScreenComponent": 0x9C5F30,
                 "ui/EntityScreenClosesTarget": 0x1250B50, "ui/EntityScreenExists": 0x9AFDF0,
                 "ui/EntityScreenUiApp": 0x287B4C8, "ui/EntityScreenCraftingMenu": 0xB8A280,
                 "ui/EntityScreenToggle": 0xD8E220},
                {"ui/entity_screens.target": 0x2C50, "ui/entity_screens.workshop": 0x2E48, "ui/entity_screens.hud": 0x1CD8,
                 "ui/entity_screens.entity": 0x20, "ui/entity_screens.workshop_id": 0xC},
                strategy=3, merge_insns=(("mov", "rdx, qword ptr [rbp + 0x1a8]"), ("lea", "rcx, [rsi + 0x1e60]")),
                merge_call="0x1251f40", merge_before="r14d, byte ptr [rbp + 0x2d608]", jump_table=(0x2C1D84, 0x2C0A28),
                jumps_to_merge=0x515, rsi_load=(0x158, "rsi, qword ptr [rbp + 0x228]"), event_rcx=0x5B9,
                r9_zero=0x4A1, event_movzx=0x5C8, event_call=0x5CB,
                stores=["0x4b5", "0x4bb", "0x5c2", "0x1538", "0x26bb"],
                iterator=(0x705, "rdi, qword ptr [rbp + 0x2d600]"), iter_calls=(0x49C, 0x5A5), gate=(0x1355, 0x193E),
                hydrate_load="r8, qword ptr [rbp + 0x2b0]", event_lea=(0x579, 0x584, 0x58B),
                component_checks=((0x6, "test", "r8, r8"), (0xB, "test", "rdx, rdx"), (0xE, "je", 0x68)),
                keep=dict(cmp30=0xC, call_closes=0x11, call_exists=0x30, clears=((0x3B, "ebx"),),
                          zero=(0x2BD9A0 + 0x39,), zero_reg="ebx, ebx", capture=0x1A),
                closes_map=0x1250B84, exists_size=0x6E, exists_callee="0x9bb790",
                setter_rets=(0xB0, 0xD8), setter_stores=["byte ptr [r9 + 0x1cd8]", "byte ptr [r9 + 0x1cd9]"],
                setter_head=((0x38, "movzx", "r10d, byte ptr [r9 + 0x1cd8]"), (0x40, "cmp", "dl, r10b"),
                             (0x49, "cmp", "dl, 2"), (0xA9, "mov", "byte ptr [r9 + 0x1cd8], dl")),
                setter_gate=dict(table=(0xE4, 0xDC), normal=0x38, gated=0x2A, tested=set(range(29, 38)) | {48}),
                switch_table=(0xBF4FB8, 0xBF4FDC), default=0xF8F, edi_zero=0xA3,
                npc_case=dict(target_je=0x54, workshop=("cmp", "dword ptr [rax + 0x2e48], edi", 0x5A), workshop_je=0x60,
                              play=0x4A, cmp=0x4E, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x19),
                station_case=dict(target_je=0x23, workshop=("mov", "edx, dword ptr [rax + 0x2e48]", 0x25), workshop_je=0x2D,
                                  play=0x19, cmp=0x1D, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x24),
                psu=(0xC718D5, 0xC71A54), play_state_ui=0xC70B70),
    SHA5: build(0x2BB410, 0xBF36F0, 0x1251170, 0xD9,
                {"ui/EntityScreenAccepted": 0x4B5, "ui/EntityScreenEvent": 0x5C2, "ui/EntityScreenMerge": 0x5F5,
                 "ui/EntityScreenEntity": 0x767, "ui/EntityScreenHydrate": 0x1535, "ui/EntityScreenKeep": 0x2680,
                 "ui/EntityScreenSwitch": 0xD02, "ui/EntityScreenNpcCase": 0xD2B, "ui/EntityScreenNpcCraft": 0xE0C,
                 "ui/EntityScreenClose": 0xE2A, "ui/EntityScreenStationCase": 0xE43, "ui/EntityScreenStationCraft": 0xEB6},
                {"ui/EntityScreenIterEntity": 0x9C6640, "ui/EntityScreenComponent": 0x9C61A0,
                 "ui/EntityScreenClosesTarget": 0x1251080, "ui/EntityScreenExists": 0x9B0150,
                 "ui/EntityScreenUiApp": 0x287C4C8, "ui/EntityScreenCraftingMenu": 0xB8A4F0,
                 "ui/EntityScreenToggle": 0xD8E4A0},
                {"ui/entity_screens.target": 0x2C50, "ui/entity_screens.workshop": 0x2E48, "ui/entity_screens.hud": 0x1CD8,
                 "ui/entity_screens.entity": 0x20, "ui/entity_screens.workshop_id": 0xC},
                strategy=4, merge_insns=(("mov", "rdx, qword ptr [rbp + 0x1a8]"), ("lea", "rcx, [rsi + 0x1e60]")),
                merge_call="0x1252470", merge_before="r14d, byte ptr [rbp + 0x2d608]", jump_table=(0x2C1E74, 0x2C0B18),
                jumps_to_merge=0x515, rsi_load=(0x158, "rsi, qword ptr [rbp + 0x228]"), event_rcx=0x5B9,
                r9_zero=0x4A1, event_movzx=0x5C8, event_call=0x5CB,
                stores=["0x4b5", "0x4bb", "0x5c2", "0x1538", "0x26bb"],
                iterator=(0x705, "rdi, qword ptr [rbp + 0x2d600]"), iter_calls=(0x49C, 0x5A5), gate=(0x1355, 0x193E),
                hydrate_load="r8, qword ptr [rbp + 0x2b0]", event_lea=(0x579, 0x584, 0x58B),
                component_checks=((0x6, "test", "r8, r8"), (0xB, "test", "rdx, rdx"), (0xE, "je", 0x68)),
                keep=dict(cmp30=0xC, call_closes=0x11, call_exists=0x30, clears=((0x3B, "ebx"),),
                          zero=(0x2BDA90 + 0x39,), zero_reg="ebx, ebx", capture=0x1A),
                closes_map=0x12510B4, exists_size=0x6E, exists_callee="0x9bbaf0",
                setter_rets=(0xB0, 0xD8), setter_stores=["byte ptr [r9 + 0x1cd8]", "byte ptr [r9 + 0x1cd9]"],
                setter_head=((0x38, "movzx", "r10d, byte ptr [r9 + 0x1cd8]"), (0x40, "cmp", "dl, r10b"),
                             (0x49, "cmp", "dl, 2"), (0xA9, "mov", "byte ptr [r9 + 0x1cd8], dl")),
                setter_gate=dict(table=(0xE4, 0xDC), normal=0x38, gated=0x2A, tested=set(range(29, 38)) | {48}),
                switch_table=(0xBF5238, 0xBF525C), default=0xF8F, edi_zero=0xA3,
                npc_case=dict(target_je=0x54, workshop=("cmp", "dword ptr [rax + 0x2e48], edi", 0x5A), workshop_je=0x60,
                              play=0x4A, cmp=0x4E, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x19),
                station_case=dict(target_je=0x23, workshop=("mov", "edx, dword ptr [rax + 0x2e48]", 0x25), workshop_je=0x2D,
                                  play=0x19, cmp=0x1D, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x24),
                psu=(0xC71B55, 0xC71CD4), play_state_ui=0xC70DF0),
    SHA6: build(0x2BB410, 0xBF37C0, 0x12513c0, 0xD9,
                {"ui/EntityScreenAccepted": 0x4B5, "ui/EntityScreenEvent": 0x5C2, "ui/EntityScreenMerge": 0x5F5,
                 "ui/EntityScreenEntity": 0x767, "ui/EntityScreenHydrate": 0x1535, "ui/EntityScreenKeep": 0x2680,
                 "ui/EntityScreenSwitch": 0xD02, "ui/EntityScreenNpcCase": 0xD2B, "ui/EntityScreenNpcCraft": 0xE0C,
                 "ui/EntityScreenClose": 0xE2A, "ui/EntityScreenStationCase": 0xE43, "ui/EntityScreenStationCraft": 0xEB6},
                {"ui/EntityScreenIterEntity": 0x9C6710, "ui/EntityScreenComponent": 0x9C6270,
                 "ui/EntityScreenClosesTarget": 0x12512d0, "ui/EntityScreenExists": 0x9B0220,
                 "ui/EntityScreenUiApp": 0x287C4D8, "ui/EntityScreenCraftingMenu": 0xB8A5C0,
                 "ui/EntityScreenToggle": 0xD8E570},
                {"ui/entity_screens.target": 0x2C50, "ui/entity_screens.workshop": 0x2E48, "ui/entity_screens.hud": 0x1CD8,
                 "ui/entity_screens.entity": 0x20, "ui/entity_screens.workshop_id": 0xC},
                strategy=5, merge_insns=(("mov", "rdx, qword ptr [rbp + 0x1a8]"), ("lea", "rcx, [rsi + 0x1e60]")),
                merge_call="0x12526c0", merge_before="r14d, byte ptr [rbp + 0x2d608]", jump_table=(0x2C1E74, 0x2C0B18),
                jumps_to_merge=0x515, rsi_load=(0x158, "rsi, qword ptr [rbp + 0x228]"), event_rcx=0x5B9,
                r9_zero=0x4A1, event_movzx=0x5C8, event_call=0x5CB,
                stores=["0x4b5", "0x4bb", "0x5c2", "0x1538", "0x26bb"],
                iterator=(0x705, "rdi, qword ptr [rbp + 0x2d600]"), iter_calls=(0x49C, 0x5A5), gate=(0x1355, 0x193E),
                hydrate_load="r8, qword ptr [rbp + 0x2b0]", event_lea=(0x579, 0x584, 0x58B),
                component_checks=((0x6, "test", "r8, r8"), (0xB, "test", "rdx, rdx"), (0xE, "je", 0x68)),
                keep=dict(cmp30=0xC, call_closes=0x11, call_exists=0x30, clears=((0x3B, "ebx"),),
                          zero=(0x2BDA90 + 0x39,), zero_reg="ebx, ebx", capture=0x1A),
                closes_map=0x1251304, exists_size=0x6E, exists_callee="0x9bbbc0",
                setter_rets=(0xB0, 0xD8), setter_stores=["byte ptr [r9 + 0x1cd8]", "byte ptr [r9 + 0x1cd9]"],
                setter_head=((0x38, "movzx", "r10d, byte ptr [r9 + 0x1cd8]"), (0x40, "cmp", "dl, r10b"),
                             (0x49, "cmp", "dl, 2"), (0xA9, "mov", "byte ptr [r9 + 0x1cd8], dl")),
                setter_gate=dict(table=(0xE4, 0xDC), normal=0x38, gated=0x2A, tested=set(range(29, 38)) | {48}),
                switch_table=(0xBF5308, 0xBF532C), default=0xF8F, edi_zero=0xA3,
                npc_case=dict(target_je=0x54, workshop=("cmp", "dword ptr [rax + 0x2e48], edi", 0x5A), workshop_je=0x60,
                              play=0x4A, cmp=0x4E, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x19),
                station_case=dict(target_je=0x23, workshop=("mov", "edx, dword ptr [rax + 0x2e48]", 0x25), workshop_je=0x2D,
                                  play=0x19, cmp=0x1D, craft_mark="byte ptr [rbp + 0x1178], 1", craft_size=0x24),
                psu=(0xC71C25, 0xC71DA4), play_state_ui=0xC70EC0),
}


def changed(image, edits):
    raw = bytearray(image.img)
    for at, data in edits:
        raw[at:at + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def qualified(image, doc, sha):
    """sigdb::qualified's rule over the data: the exe is a listed build and each of its measured values resolved so."""
    gate = doc.get("features", {}).get(FEATURE, {}).get("qualification", {})
    entry = next((b for b in gate.get("builds", []) if b.get("exe_sha256") == sha), None)
    if gate.get("side") != "client" or entry is None:
        return False
    _, constants, features = Resolver(image, doc).run()
    return bool(features.get(FEATURE)) and all(constants.get(n, {}).get("ok") and constants[n]["value"] == v
                                               for n, v in entry.get("constants", {}).items())


def cases(client, server):
    class EntityScreensSigdbTest(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image, cls.server = Image(client), Image(server)
            with client.open("rb") as stream:
                cls.sha = hashlib.file_digest(stream, "sha256").hexdigest()
            cls.L = BUILDS.get(cls.sha, BUILDS[SHA])
            global NAMES, CAPTURED, CONSTANTS, UPDATE, DISPATCH, SETTER, SETTER_SIZE, MERGE
            L = cls.L
            NAMES, CAPTURED, CONSTANTS = L["names"], L["captured"], L["constants"]
            UPDATE, DISPATCH, SETTER, SETTER_SIZE, MERGE = L["update"], L["dispatch"], L["setter"], L["setter_size"], L["merge"]
            cls.tree = Tree(ROOT / "sigdb" / "symbols" / "client.json")
            cls.server_tree = Tree(ROOT / "sigdb" / "symbols" / "server.json")
            cls.doc = {
                "symbols": {n: d for n, d in cls.tree.doc["symbols"].items() if n in NAMES},
                "constants": {n: d for n, d in cls.tree.doc["constants"].items() if n in CONSTANTS},
                "features": {n: d for n, d in cls.tree.doc["features"].items() if n == FEATURE},
            }
            # An unrelated capability must survive every refusal fixture.
            cls.doc["constants"]["fixture/unrelated"] = {"value": 1}
            cls.doc["features"]["fixture.unrelated"] = {"constants": ["fixture/unrelated"]}
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.decoder = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.decoder.detail = True
            cls.update = cls.decode_function(UPDATE)
            cls.dispatch = cls.decode_function(DISPATCH)

        @classmethod
        def decode_function(cls, entry):
            """{address: instruction} of a function and its chained unwind chunks (.pdata), decoded per chunk."""
            va, size = cls.image.sections[".pdata"]
            entries = [struct.unpack_from("<III", cls.image.img, va + 12 * k) for k in range(size // 12)]
            begin = next(e for e in entries if e[0] == entry)
            chunks, at = [begin], entries.index(begin) + 1
            while at < len(entries) and entries[at][0] == chunks[-1][1]:  # contiguous chained chunks
                chunks.append(entries[at])
                at += 1
            out = {}
            for lo, hi, _ in chunks:
                for i in cls.decoder.disasm(cls.image.img[lo:hi], lo):
                    out[i.address] = i
            return out

        def at(self, code, address, mnemonic, operands):
            self.assertIn(address, code, f"{address:#x} is not an instruction boundary")
            i = code[address]
            self.assertEqual((i.mnemonic, i.op_str), (mnemonic, operands), f"{address:#x}")

        def require_resolution(self):
            if not self.features.get(FEATURE):
                self.skipTest("signature resolution is checked separately")

        def assert_refused(self, edits, symbol=None, reason=None):
            image = changed(self.image, edits)
            symbols, _, features = Resolver(image, self.doc).run()
            self.assertFalse(features.get(FEATURE), features)
            self.assertTrue(features["fixture.unrelated"])
            self.assertFalse(qualified(image, self.doc, SHA))
            if symbol:
                self.assertFalse(symbols.get(symbol, {}).get("ok"), symbols.get(symbol))
                if reason:
                    self.assertIn(reason, symbols[symbol].get("error", ""))

        def own(self, name):
            """This client's strategy of `name`: the common one, or the one of its code shape."""
            finds = self.doc["symbols"][name]["find"]
            return finds[min(self.L["strategy"], len(finds) - 1)]

        def branch_targets(self, code):
            return {i.operands[0].imm for i in code.values() if (i.mnemonic.startswith("j") or i.mnemonic == "call")
                    and i.operands and i.operands[0].type == X86_OP_IMM}

        # ---- resolution ----

        def test_pinned_images(self):
            self.assertIn(self.sha, BUILDS, "the client exe is client 26430625, 27054636, 27063612, 27093864, 27234833 or 27410447")
            with server.open("rb") as stream:
                self.assertIn(hashlib.file_digest(stream, "sha256").hexdigest(), SERVERS)
            self.assertFalse(self.tree.problems, self.tree.problems)
            self.assertFalse(self.server_tree.problems, self.server_tree.problems)

        def test_client_resolution_is_unique_and_function_scoped(self):
            self.assertEqual(set(self.doc["symbols"]), set(NAMES))
            self.assertEqual(set(self.doc["features"][FEATURE]["symbols"]), set(NAMES) | set(CAPTURED))
            self.assertEqual(set(self.doc["features"][FEATURE]["constants"]), set(CONSTANTS))
            for name, want in {**NAMES, **CAPTURED}.items():
                with self.subTest(symbol=name):
                    result = self.symbols.get(name, {})
                    self.assertTrue(result.get("ok"), f"{name}: {result or 'definition missing'}")
                    self.assertEqual(result["rva"], want)
            for name, want in NAMES.items():
                finds = self.doc["symbols"][name]["find"]
                # one strategy common to the clients, or one per code shape (26430625, 27054636, 27063612, 27093864, 27234833, 27410447)
                self.assertIn(len(finds), (1, 2, 3, 4, 5, 6), name)
                mine = self.own(name)
                for k, spec in enumerate(finds):
                    with self.subTest(pattern=name, strategy=k):
                        lo, hi = self.image.text_va, self.image.text_va + len(self.image.text)
                        if "scope" in spec:
                            lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                            hi = min(hi, lo + spec["scope"]["size"])
                        else:
                            self.assertIn(name, UNSCOPED)
                        # this build's strategy matches once at the name; the other build's matches nothing here
                        self.assertEqual(Resolver(self.image, {}).scan(parse(spec["pattern"])[0], lo, hi),
                                         [want - spec.get("offset", 0)] if spec is mine else [])
                    with self.subTest(source=name):
                        self.assertEqual(self.symbols[name]["source"], f"{name}.find[{finds.index(mine)}]")
            for name, want in CONSTANTS.items():
                with self.subTest(constant=name):
                    self.assertTrue(self.constants[name].get("ok"), self.constants[name])
                    self.assertEqual(self.constants[name]["value"], want)
                    own = json.dumps([self.own(n) for n in self.doc["symbols"]])
                    self.assertGreaterEqual(len(re.findall(re.escape("{" + name + ":"), own)),
                                            self.doc["constants"][name]["min_votes"], "min_votes captures on this build")
            self.assertTrue(self.features.get(FEATURE), "ui.entity_screens is missing or unavailable")
            # The captured callees are the names kiln.ui and its siblings already measured on this build.
            record = json.loads((ROOT / "sigdb/builds/client" / f"{self.sha}.json").read_text())["symbols"]
            self.assertEqual(int(record["ui/CraftingMenu"], 16), CAPTURED["ui/EntityScreenCraftingMenu"])
            self.assertEqual(int(record["ui/UiApp"], 16), CAPTURED["ui/EntityScreenUiApp"])
            self.assertEqual(int(record["ui/PlayerUiUpdate"], 16), UPDATE)
            print("RESOLVED client: " + ", ".join(f"{n}={a:#x}" for n, a in {**NAMES, **CAPTURED}.items()), flush=True)

        def test_measured_build_qualification(self):
            gate = self.doc["features"][FEATURE]["qualification"]
            self.assertEqual((gate.get("side"), gate.get("level")), ("client", "static"))
            self.assertEqual([b["exe_sha256"] for b in gate["builds"]], [SHA, SHA2, SHA3, SHA4, SHA5, SHA6])
            for b in gate["builds"]:
                with self.subTest(build=b["steam_build"]):
                    self.assertEqual(b["constants"], BUILDS[b["exe_sha256"]]["constants"])
            self.assertTrue(qualified(self.image, self.doc, self.sha))
            self.assertFalse(qualified(self.image, self.doc, "0" * 64))
            for server_sha in SERVERS:
                self.assertFalse(qualified(self.image, self.doc, server_sha))
            other = SHA2 if self.sha == SHA else SHA
            self.assertFalse(qualified(self.image, self.doc, other), "another build's values never qualify this exe")
            overlay_sha = hashlib.sha256(client.read_bytes() + b"\x00").hexdigest()
            self.assertFalse(qualified(self.image, self.doc, overlay_sha), "identical code in another PE does not qualify")

        def test_no_other_capability_depends_on_these_anchors(self):
            # Another feature may list one of these names only when its own code reads it (sigport.md's S5 scope rule):
            # then losing the name holds ui.entity_screens and that reader, nothing else. map.open (kiln.map v2,
            # 0.2.0-dev.32.11, map-control.json) calls the game's toggleHudScreen that ui/EntityScreenClose captures.
            readers = {"map.open": ({"ui/EntityScreenToggle"}, ROOT / "native/core/src/services/ui_map.cpp")}
            mine = set(NAMES) | set(CAPTURED) | set(CONSTANTS)
            for name, definition in self.tree.doc["features"].items():
                if name != FEATURE:
                    with self.subTest(feature=name):
                        used = (set(definition.get("symbols", [])) | set(definition.get("constants", []))) & mine
                        shared, source = readers.get(name, (set(), None))
                        self.assertEqual(used, shared)
                        for n in shared:
                            self.assertIn(f'"{n}"', source.read_text(), f"{name} lists {n} but its code does not read it")

        def test_zero_server_resolution(self):
            self.assertNotIn(FEATURE, self.server_tree.doc["features"])
            self.assertFalse((set(NAMES) | set(CAPTURED)) & set(self.server_tree.doc["symbols"]))
            symbols, _, features = Resolver(self.server, self.doc).run()
            self.assertFalse([n for n, r in symbols.items() if r.get("ok")], symbols)
            self.assertFalse(features.get(FEATURE))
            self.assertTrue(features["fixture.unrelated"])

        # ---- the player-UI update ----

        def test_merge_hook_site(self):
            self.require_resolution()
            # A 5-byte jump covers the first 7-byte instruction, a 14-byte jump exactly the two; neither rip-relative.
            L = self.L
            first, second = self.update[MERGE], self.update[MERGE + 7]
            self.assertEqual(((first.mnemonic, first.op_str), (second.mnemonic, second.op_str)), L["merge_insns"])
            self.assertEqual((first.size, second.size), (7, 7))
            for i in (first, second):
                self.assertFalse(any(op.type == X86_OP_MEM and op.mem.base == X86_REG_RIP for op in i.operands))
            self.at(self.update, MERGE + 14, "call", L["merge_call"])
            # No direct branch and no jump-table target of the update lands inside the 14 bytes; the merge itself is the
            # loop exit's fall-through and the empty stream's je.
            targets = self.branch_targets(self.update)
            table = struct.unpack_from("<6I", self.image.img, L["jump_table"][0])  # the update's one jump table
            self.at(self.update, L["jump_table"][1], "jmp", "rcx")
            self.assertFalse({t for t in targets | set(table) if MERGE < t < MERGE + 14})
            jumps_to_merge = [a for a, i in self.update.items() if i.mnemonic.startswith("j") and i.operands and
                              i.operands[0].type == X86_OP_IMM and i.operands[0].imm == MERGE]
            self.assertEqual(jumps_to_merge, [UPDATE + L["jumps_to_merge"]])
            self.at(self.update, MERGE - 8, "movzx", L["merge_before"])
            # rsi is the play data from its load (+0x158, [rbp + 0x220]) through the merge: no write to it between.
            self.at(self.update, UPDATE + L["rsi_load"][0], "mov", L["rsi_load"][1])
            rsi = (X86_REG_RSI, X86_REG_ESI, X86_REG_SI, X86_REG_SIL)
            writes = [hex(a) for a, i in self.update.items() if UPDATE + L["rsi_load"][0] < a < MERGE and
                      any(r in i.regs_access()[1] for r in rsi)]
            self.assertEqual(writes, [])
            # play.target and the screen are the same play data the event path uses at this point (rsi).
            self.at(self.update, UPDATE + L["event_rcx"], "mov", "rcx, rsi")

        def test_kilns_writes_are_the_games_own(self):
            self.require_resolution()
            # The accepted interaction: target = its host, then workshop = r9d, zero since +0x49e.
            L = self.L
            accepted, event = NAMES["ui/EntityScreenAccepted"], NAMES["ui/EntityScreenEvent"]
            self.at(self.update, UPDATE + L["r9_zero"], "xor", "r9d, r9d")
            self.at(self.update, accepted, "mov", "dword ptr [rsi + 0x2c50], eax")
            self.at(self.update, accepted + 6, "mov", "dword ptr [rsi + 0x2e48], r9d")
            # The screen event: target = its host, then setter(play, screen byte): no workshop clear on this path.
            self.at(self.update, event, "mov", "dword ptr [rsi + 0x2c50], eax")
            self.at(self.update, UPDATE + L["event_movzx"], "movzx", "edx, byte ptr [rdx]")
            self.at(self.update, UPDATE + L["event_call"], "call", hex(SETTER))
            # Every write of play.target / play.workshop / play.hud in the update, in order: the two above, the
            # workshop read from the target, the maintenance's clears; none between the merge and the workshop read.
            fields = ("0x2c50]", "0x2e48]", "0x1cd8]")
            stores = [a for a, i in sorted(self.update.items()) if i.mnemonic == "mov" and
                      i.op_str.startswith("dword ptr [rsi + ") and i.op_str.split(",")[0].endswith(fields)]
            self.assertEqual([hex(a - UPDATE) for a in stores], L["stores"])
            hydrate = NAMES["ui/EntityScreenHydrate"] + 3
            self.assertFalse([a for a in stores if MERGE <= a < hydrate])
            hud_writes = [a for a, i in self.update.items() if i.op_str.startswith("byte ptr [rsi + 0x1cd8]") and
                          i.mnemonic == "mov"]
            self.assertEqual(hud_writes, [], "the update itself never writes the screen byte")

        def test_order_inside_the_update(self):
            self.require_resolution()
            L = self.L
            iterate = hex(CAPTURED["ui/EntityScreenIterEntity"])
            entity, gate = NAMES["ui/EntityScreenEntity"], UPDATE + L["gate"][0]
            hydrate, keep = NAMES["ui/EntityScreenHydrate"] + 3, NAMES["ui/EntityScreenKeep"]
            self.assertTrue(MERGE < entity < gate < hydrate < keep)
            self.at(self.update, entity, "mov", f"dword ptr [rsi + {CONSTANTS['ui/entity_screens.entity']:#x}], ecx")
            self.at(self.update, entity - 0x10, "call", iterate)
            self.at(self.update, UPDATE + L["iterator"][0], "mov", L["iterator"][1])  # the iterator
            # play.entity is the iterated entity: the same accessor the event paths compare the event's player with.
            for at in L["iter_calls"]:
                self.at(self.update, UPDATE + at, "call", iterate)
            # From the merge to the workshop read nothing leaves: no jump out of [merge, gate), and the gate skips the
            # read only when play.target is 0.
            out = [hex(a) for a, i in self.update.items() if MERGE <= a < gate and
                   (i.mnemonic.startswith("j") and i.operands and i.operands[0].type == X86_OP_IMM and
                    not MERGE <= i.operands[0].imm < gate or i.mnemonic in ("ret", "int3"))]
            self.assertEqual(out, [])
            self.at(self.update, gate, "cmp", "dword ptr [rsi + 0x2c50], ebx")
            self.at(self.update, gate + 6, "je", hex(UPDATE + L["gate"][1]))
            component = CAPTURED["ui/EntityScreenComponent"]
            self.at(self.update, hydrate - 0x22, "mov", L["hydrate_load"])
            self.at(self.update, hydrate - 0x1B, "call", hex(component))
            self.at(self.update, hydrate - 3, "mov", "eax, dword ptr [rcx + 0xc]")
            self.at(self.update, hydrate, "mov", "dword ptr [rsi + 0x2e48], eax")
            # The component lookup answers null for a null entity (an id the client does not have).
            lookup = {i.address: i for i in self.decoder.disasm(self.image.img[component:component + 0x70], component)}
            for off, mnemonic, operands in L["component_checks"]:
                self.at(lookup, component + off, mnemonic, hex(component + operands) if mnemonic == "je" else operands)

        def test_workshop_is_client_crafting_interaction(self):
            dump = ROOT / "sigdb/types/client" / f"{self.sha}.json"
            if not dump.is_file():
                self.skipTest(f"no sigdb/types/client/{self.sha[:8]}.json in this tree (it lands with its typedump commit)")
            catalog = json.loads(dump.read_text())
            types = {t["qualifiedName"]: t for section in ("components", "events", "types")
                     for t in catalog.get(section, []) if isinstance(t, dict) and "qualifiedName" in t}
            cci = types["keen::ecs::ClientCraftingInteraction"]
            self.assertEqual(cci["size"], 16)
            self.assertEqual({f["name"]: f["offset"] for f in cci["fields"]},
                             {"craftingPropsInRange": 0, "nextRecipeComfortRequirement": 8, "workshopId": 12})
            self.assertEqual(CONSTANTS["ui/entity_screens.workshop_id"], 12)
            event = types["keen::ecs::OpenHudScreenEvent"]
            self.assertEqual({f["name"]: f["offset"] for f in event["fields"]},
                             {"playerEntityId": 8, "interactionHostId": 12, "screen": 16})
            # The update's event loop reads them at +0x10/+0x14/+0x18 of its stream slot (an 8-byte slot header).
            a, b, c = self.L["event_lea"]
            self.at(self.update, UPDATE + a, "lea", "rcx, [rbx + 0x14]")
            self.at(self.update, UPDATE + b, "lea", "rcx, [rbx + 0x18]")
            self.at(self.update, UPDATE + c, "add", "rax, 0x10")

        def test_target_kept_on_crafting_screens_dropped_only_when_gone(self):
            self.require_resolution()
            K = self.L["keep"]
            keep = NAMES["ui/EntityScreenKeep"]
            self.at(self.update, keep, "movzx", "ecx, byte ptr [rsi + 0x1cd8]")
            self.at(self.update, keep + 7, "cmp", "cl, 1")
            self.at(self.update, keep + K["cmp30"], "cmp", "cl, 0x30")
            self.at(self.update, keep + K["call_closes"], "call", hex(CAPTURED["ui/EntityScreenClosesTarget"]))
            self.at(self.update, keep + K["call_exists"], "call", hex(CAPTURED["ui/EntityScreenExists"]))
            for off, reg in K["clears"]:
                self.at(self.update, keep + off, "mov", f"dword ptr [rsi + 0x2c50], {reg}")
            for zero in K["zero"]:
                self.at(self.update, zero, "xor", K["zero_reg"])
            # ClosesTarget(screen): a byte map over 0..0x35, 1 = drop the target.
            closes = {i for i in range(0x36) if self.image.img[self.L["closes_map"] + i] == 1}
            self.assertEqual(closes, {29, 31, 32, 33, 36, 37})
            self.assertNotIn(HUD_NPC, closes)
            self.assertNotIn(HUD_STATION, closes)
            # Exists(iterator, id): a storage-map lookup by id (0 -> false); no floating point: no position, no distance.
            e = CAPTURED["ui/EntityScreenExists"]
            exists = list(self.decoder.disasm(self.image.img[e:e + self.L["exists_size"]], e))
            self.assertEqual([i.mnemonic for i in exists][-1], "ret")
            self.assertIn(("call", self.L["exists_callee"]), [(i.mnemonic, i.op_str) for i in exists])
            self.assertFalse([i for i in exists if "xmm" in i.op_str or i.mnemonic.endswith(("ss", "sd", "ps"))])

        # ---- the setter ----

        def test_setter_is_a_leaf_writing_only_the_screen_bytes(self):
            self.require_resolution()
            L = self.L
            code = list(self.decoder.disasm(self.image.img[SETTER:SETTER + SETTER_SIZE], SETTER))
            self.assertEqual(sum(i.size for i in code), SETTER_SIZE)
            self.assertFalse([i for i in code if i.mnemonic in ("call", "push", "pop") or "rsp" in i.op_str])
            self.assertEqual([i.address for i in code if i.mnemonic == "ret"], [SETTER + r for r in L["setter_rets"]])
            stores = sorted({i.op_str.split(",")[0] for i in code if i.mnemonic == "mov" and i.op_str.startswith("byte ptr")})
            self.assertEqual(stores, L["setter_stores"])
            ins = {i.address: i for i in code}
            for off, mnemonic, operands in L["setter_head"]:  # the last: every screen >= 2 ends here as the current one
                self.at(ins, SETTER + off, mnemonic, operands)
            gate = L["setter_gate"]
            if gate:  # 27054636: screens 29..37 and 48 first pass a new test; the screens Kiln asks for never do
                img, targets = self.image.img, {}
                index, offsets = SETTER + gate["table"][0], SETTER + gate["table"][1]
                for screen in range(2, 0x36):
                    k = img[index + screen]
                    targets[screen] = struct.unpack_from("<I", img, offsets + 4 * k)[0]
                self.assertEqual({s for s, t in targets.items() if t == SETTER + gate["gated"]}, gate["tested"])
                self.assertEqual({s for s, t in targets.items() if t != SETTER + gate["gated"]},
                                 set(range(2, 0x36)) - gate["tested"])
                self.assertTrue(all(targets[s] == SETTER + gate["normal"] for s in set(range(2, 0x36)) - gate["tested"]))
                for screen in (HUD_STATION, HUD_NPC, HUD_FACTORY, 22, 12):  # Kiln's screens; 1 (back) is below 2
                    self.assertEqual(targets[screen], SETTER + gate["normal"], screen)
                self.at(ins, SETTER, "lea", "eax, [rdx - 2]")
                self.at(ins, SETTER + 6, "cmp", "al, 0x33")

        # ---- the HUD dispatcher ----

        def test_dispatcher_crafting_cases_need_target_and_workshop(self):
            self.require_resolution()
            L = self.L
            switch = NAMES["ui/EntityScreenSwitch"]
            self.at(self.dispatch, switch, "lea", "eax, [rbx - 2]")
            self.at(self.dispatch, switch + 3, "cmp", "eax, 0x2c")
            img = self.image.img

            def case(screen):
                return struct.unpack_from("<I", img, L["switch_table"][0] + 4 * img[L["switch_table"][1] + screen - 2])[0]
            default = case(HUD_FACTORY)
            self.assertEqual((case(HUD_NPC), case(HUD_STATION)), (NAMES["ui/EntityScreenNpcCase"],
                                                                   NAMES["ui/EntityScreenStationCase"]))
            self.assertEqual(default, DISPATCH + L["default"], "FactoryCrafting has no crafting case")
            close, uiapp = NAMES["ui/EntityScreenClose"], CAPTURED["ui/EntityScreenUiApp"]
            for entry, c, craft in (
                (NAMES["ui/EntityScreenNpcCase"], L["npc_case"], NAMES["ui/EntityScreenNpcCraft"]),
                (NAMES["ui/EntityScreenStationCase"], L["station_case"], NAMES["ui/EntityScreenStationCraft"]),
            ):
                with self.subTest(case=hex(entry)):
                    first = self.dispatch[entry]
                    self.assertEqual(first.address + first.size + first.operands[1].mem.disp, uiapp)
                    play = self.dispatch[entry + c["play"]]  # the GameUi state's play
                    self.assertEqual((play.mnemonic, play.op_str.split(",")[0], play.op_str.split(",")[1].strip()),
                                     ("mov", "rax", play.op_str.split(",")[1].strip()))
                    self.assertTrue(play.op_str.endswith("+ 0x38]"), play.op_str)
                    self.at(self.dispatch, entry + c["cmp"], "cmp", "dword ptr [rax + 0x2c50], edi")
                    self.assertEqual(self.dispatch[entry + c["target_je"]].operands[0].imm, close)
                    mnemonic, operands, at = c["workshop"]
                    self.at(self.dispatch, entry + at, mnemonic, operands)
                    self.assertEqual(self.dispatch[entry + c["workshop_je"]].mnemonic, "je")
                    self.assertEqual(self.dispatch[entry + c["workshop_je"]].operands[0].imm, close)
                    window = [i for a, i in self.dispatch.items() if craft <= a < craft + c["craft_size"]]
                    self.assertEqual([x.op_str for x in window if x.mnemonic == "call"],
                                     [hex(CAPTURED["ui/EntityScreenCraftingMenu"])])
                    self.assertIn(("mov", c["craft_mark"]), [(i.mnemonic, i.op_str) for i in window])
            # edi is zero in the dispatcher's body (the tests compare with it)
            self.at(self.dispatch, DISPATCH + L["edi_zero"], "xor", "edi, edi")
            self.at(self.dispatch, close, "mov", "dl, 1")
            self.at(self.dispatch, close + 5, "call", hex(CAPTURED["ui/EntityScreenToggle"]))
            # PlayStateUi sends 25 and 27 the same way (one default case) before the dispatcher; NoUi is 0x33 there.
            at, mapping = L["psu"]
            psu = {i.address: i for i in self.decoder.disasm(img[at:at + 0x2E], at)}
            self.at(psu, at, "movzx", "edx, byte ptr [rdi + 0x1cd8]")
            self.at(psu, at + 7, "lea", "eax, [rdx - 0x16]")
            m = lambda screen: img[mapping + screen - 0x16]  # noqa: E731
            self.assertEqual(m(HUD_STATION), m(HUD_NPC))
            psui = L["play_state_ui"]
            self.assertIn(bytes([0x3C, HUD_NO_UI, 0x0F, 0x84]), img[psui:psui + 0x80])
            record = json.loads((ROOT / "sigdb/builds/client" / f"{self.sha}.json").read_text())["constants"]
            self.assertEqual(int(record["ui/hud.no_ui"], 16), HUD_NO_UI)
            self.assertEqual(int(record["ui/play.target"], 16), CONSTANTS["ui/entity_screens.target"])
            self.assertEqual(int(record["ui/play.interaction"], 16), CONSTANTS["ui/entity_screens.workshop"])
            self.assertEqual(int(record["ui/play.hud_screen"], 16), CONSTANTS["ui/entity_screens.hud"])

        # ---- refusals ----

        def test_missing_or_mutated_anchor_refuses_only_entity_screens(self):
            self.require_resolution()
            for name, definition in self.doc["symbols"].items():
                spec = self.own(name)
                at = self.symbols[name]["rva"] - spec.get("offset", 0)
                with self.subTest(symbol=name):
                    self.assert_refused([(at, bytes([self.image.img[at] ^ 1]))], name, "0 matches")
            # The setter call target in the event site, the merge's own bytes, a crafting case's tests.
            for at in (UPDATE + self.L["event_call"] + 1, MERGE + 3, MERGE + 10,
                       NAMES["ui/EntityScreenNpcCase"] + self.L["npc_case"]["play"],
                       NAMES["ui/EntityScreenStationCase"] + 0x27):
                with self.subTest(byte=hex(at)):
                    self.assert_refused([(at, bytes([self.image.img[at] ^ 1]))])

        def test_capture_disagreement_refuses(self):
            self.require_resolution()
            # One of the maintenance's target captures names another field: the votes disagree.
            at = NAMES["ui/EntityScreenKeep"] + self.L["keep"]["capture"] + 2
            self.assertEqual(self.image.img[at:at + 4], struct.pack("<I", 0x2C50))
            image = changed(self.image, [(at, struct.pack("<I", 0x2C54))])
            _, constants, features = Resolver(image, self.doc).run()
            self.assertIn("captures disagree", constants["ui/entity_screens.target"].get("error", ""))
            self.assertFalse(features[FEATURE])
            self.assertTrue(features["fixture.unrelated"])
            # The event site's call names the setter Kiln calls (pinned): another callee refuses.
            call = UPDATE + self.L["event_call"]
            self.assertEqual(call + 5 + struct.unpack_from("<i", self.image.img, call + 1)[0], SETTER)
            self.assert_refused([(call + 1, struct.pack("<i", SETTER + 0x110 - (call + 5)))], "ui/EntityScreenEvent",
                                "0 matches")

        def test_ambiguous_anchors_and_out_of_function_decoys(self):
            self.require_resolution()
            for name, definition in self.doc["symbols"].items():
                spec = self.own(name)
                size = parse(spec["pattern"])[2]
                at = self.symbols[name]["rva"] - spec.get("offset", 0)
                raw = self.image.img[at:at + size]
                outside = self.image.text_va + len(self.image.text) - size
                with self.subTest(symbol=name):
                    if "scope" not in spec:
                        self.assert_refused([(outside, raw)], name, "2+ matches")
                        continue
                    symbols, _, features = Resolver(changed(self.image, [(outside, raw)]), self.doc).run()
                    self.assertTrue(features[FEATURE], "an out-of-function decoy must not compete")
                    self.assertEqual(symbols[name]["rva"], self.symbols[name]["rva"])
                    scope = self.symbols[spec["scope"]["symbol"]]["rva"]
                    inside = scope + 0x80
                    self.assertTrue(inside + size <= at or at + size <= inside)
                    self.assert_refused([(inside, raw)], name, "2+ matches")

        # ---- the adapter ----

        def test_adapter_gate_names_and_values(self):
            source = (ROOT / "native/core/src/services/ui_native_entity_screens.cpp").read_text(encoding="utf-8")
            # no build and no measured value compiled in: the qualification's data (sigdb::qualified) decides
            self.assertEqual(re.findall(r'"([0-9a-f]{64})"', source), [])
            self.assertIn("env().qualified(kRow, &q)", source)
            # v1's names (v2's chest, factory, altar and client view names are ui_entity_screens_v2_sigdb_test.py's)
            # (NPC crafting's own window names, kiln#179, are ui_entity_screens_npc_sigdb_test.py's; it also names the
            # dispatcher, one of v1's anchors, as its window call's twin)
            named = {n for n in re.findall(r'"(ui/[A-Za-z0-9_.]+)"', source)
                     if not n.startswith(("ui/entity_chest.", "ui/entity_factory.", "ui/entity_altar.", "ui/EntityChest",
                                          "ui/EntityFactory", "ui/EntityAltar", "ui/EntityView", "ui/entity_npc.",
                                          "ui/EntityNpc"))}
            self.assertEqual(named, {"ui/EntityScreenMerge", "ui/EntityScreenSetter", "ui/entity_screens.target",
                                     "ui/entity_screens.workshop", "ui/entity_screens.hud", "ui/entity_screens.entity",
                                     "ui/EntityScreenDispatch"})
            self.assertTrue(named <= set(self.doc["features"][FEATURE]["symbols"]) | set(CONSTANTS))
            self.assertIn('"ui.entity_screens/PlayerUiMerge"', source)
            self.assertIn('"ui.entity_screens"', source)
            self.assertEqual(re.findall(r'\{"(ui/entity_screens\.[a-z_]+)", (0x[0-9a-f]+)\}', source), [])
            # since 0.2.0-dev.32.16 the HUD screens are the build's by name (kiln.types keen::HudScreenType): only the
            # play data's empty byte and the setter's back (both pinned by ui/EntityScreenSetter's pattern) are numbers
            self.assertEqual(dict(re.findall(r"(kHud[A-Za-z]+) = (\d+)", source)), {"kHudNone": "0", "kHudInGame": "1"})
            self.assertIn('kHudNoUiName = "NoUi"', source)
            names = re.findall(r'"([A-Za-z]+)"', re.search(r"kHudNames\[\] = \{([^}]*)\}", source).group(1))
            # since 0.2.0-dev.32.17 the altar's pages follow (ui_entity_screens_v2_sigdb_test.py checks them)
            self.assertEqual(names[:5], ["NpcCrafting", "StationBasedCrafting", "StorageChest", "FactoryCrafting", "FlameAltar"])
            # on this build the reflection names exactly the numbers the game's code uses (decoded by the tests above)
            dump = ROOT / "sigdb/types/client" / f"{self.sha}.json"
            if dump.is_file():
                types = json.loads(dump.read_text())["types"]
                hud = next(t for t in types if isinstance(t, dict) and t.get("qualifiedName") == "keen::HudScreenType")
                values = {v["name"]: v["value"] for v in hud["values"]}
                self.assertEqual((values["NoUi"], values["StationBasedCrafting"], values["NpcCrafting"],
                                  values["FactoryCrafting"], values["InGame"]), (HUD_NO_UI, HUD_STATION, HUD_NPC, HUD_FACTORY, 1))
            header = (ROOT / "native/core/abi/services/kiln_ui_entity_screens.h").read_text(encoding="utf-8")
            self.assertFalse(re.findall(r"0x[0-9a-fA-F]{4,}", header), "the public header carries no game address")

    return EntityScreensSigdbTest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    args = parser.parse_args()
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(cases(args.client, args.server))
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
