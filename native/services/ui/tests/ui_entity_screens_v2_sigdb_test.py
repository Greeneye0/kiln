#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Statically qualify what proves a chest, factory or Flame Altar screen opened (ui.entity_screens.chest, .factory,
.altar) on explicit read-only PE copies.

    python3 -I native/services/ui/tests/ui_entity_screens_v2_sigdb_test.py --client <client.exe> --server <server.exe>

Requires Capstone. No game code is run and no file is mutated. kiln.ui.entityscreens v2 opens these screens through
the v1 seam after the server's yes (ui.entity_check) and looks at what the game shows; these anchors are what it reads.
Checked here: every name resolves once at its measured address, inside its function; PlayStateUi draws 22 with
ChestWindow(0) and 28 with ChestWindow(2) (the jump table decoded); ChestWindow needs the target's and the player's
models (stride, count, ids) and closes itself without them, and in mode 2 also the factory row, without which it returns
leaving HUD 28 up; player_ui sets the row only with the player's base byte and after the v1 merge point; the altar UI
needs HUD 11..17, the level byte and the base byte, hydrated by player_ui after the merge point, and closes itself
without them; the client's own view of the press rules (ui.entity_screens.view, review-es2): PlayerPermissions, the
function player_ui calls for its local player, and the layouts and hashes of what the adapter reads (reflection and
program catalogs); each feature is independent (a changed, missing or ambiguous anchor turns off only its own feature); the
adapter's names and values agree.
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
from capstone.x86 import X86_OP_IMM  # noqa: E402
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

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


def features(chest_window, altar_ui, o):
    """Each v2 feature's (names, captured, constants) on one measured client; o: its addresses and values."""
    return {
        "ui.entity_screens.chest": (
            {"ui/EntityChestWindow": chest_window, "ui/EntityChestModels": o["models"], "ui/EntityChestRefusal": o["refusal"],
             "ui/EntityChestCases": o["cases"]},
            {"ui/EntityChestToggle": o["toggle"], "ui/EntityChestCasesCallee": chest_window,
             "ui/EntityChestModelsExit": o["refusal"]},
            {"ui/entity_chest.target": 0x2C50, "ui/entity_chest.models": 0x3060, "ui/entity_chest.count": 0x3068,
             "ui/entity_chest.stride": 0x8F70, "ui/entity_chest.entity": o["entity"]}),
        "ui.entity_screens.factory": (
            {"ui/EntityFactoryRow": o["row"], "ui/EntityFactorySilent": o["silent"], "ui/EntityFactoryBase": o["base"]},
            {"ui/EntityFactoryFind": o["find"], "ui/EntityFactoryRowExit": o["silent"]},
            {"ui/entity_factory.row": 0x2CC0, "ui/entity_factory.base_valid": o["base_valid"]}),
        "ui.entity_screens.altar": (
            {"ui/EntityAltarUi": altar_ui, "ui/EntityAltarGate": o["gate"], "ui/EntityAltarRefusal": o["altar_refusal"]},
            {"ui/EntityAltarToggle": o["toggle"], "ui/EntityAltarGateExit": o["altar_refusal"]},
            {"ui/entity_altar.hud": 0x1CD8, "ui/entity_altar.level": o["level"], "ui/entity_altar.base": 0x2C68}),
        "ui.entity_screens.view": (
            {"ui/EntityViewPermissions": o["perms"], "ui/EntityViewCall": o["view_call"]},
            {"ui/EntityViewPermissionsCall": o["perms"]},
            {}),
        # since 0.2.0-dev.32.17: the altar UI's own range of its subpage screens (lea eax,[rcx-0xd]; cmp al,4)
        "ui.entity_screens.altar_pages": (
            {"ui/EntityAltarUi": altar_ui, "ui/EntityAltarPages": o["pages"]},
            {},
            {"ui/entity_altar.pages_from": 0xF3, "ui/entity_altar.pages_span": 4}),
    }


# Per measured client. Client 27054636: the same code at other addresses; play.entity +0x20, the player's base byte
# +0x844, the altar level +0x2cb0; ChestWindow restores r15 on its missing-row exit (the silent exit moved before the
# epilogue); no ClientInteractionLock (ui.entity_screens.view_item names only 26430625). Client 27063612: 27054636's
# code at other addresses (same offsets and values). Client 27093864: 27063612's code at other addresses (AltarUi's
# player-text call passes the escape flag, 3 bytes before the refusal).
BUILDS = {
    SHA: dict(chest_window=0xB9D0F0, altar_ui=0xBC3F70, player_ui=0x2B8430, merge=0x2B8A22, strategy=0,
              f=features(0xB9D0F0, 0xBC3F70, dict(models=0xB9D13E, refusal=0xB9EEBF, cases=0xC61163, toggle=0xD74850,
                                                     entity=0x18, row=0xB9D1FB, silent=0xB9EEAD, base=0x2BD402,
                                                     find=0x3BF700, base_valid=0x83C, gate=0xBC3FA6, altar_refusal=0xBC6E33, pages=0xBC3FB3,
                                                     level=0x2CAC, perms=0x3B8410, view_call=0x2BAA56)),
              psu=dict(at=0xC61135, table=(0xC6129C, 0xC612B4), jmp=0xC61161, chest=0xC61163, factory=0xC61175,
                       cmp=0xC61181, mov=0xC61186, call=0xC61188),
              cw=dict(target=(0xB9D145, "ebx, dword ptr [r15 + 0x2c50]"), target_cmp=(0xB9D167, "dword ptr [r13], ebx"),
                      entity=(0xB9D199, "eax, dword ptr [r12 + 0x18]"), entity_cmp=0xB9D1B6, mode1=0xB9D1D5,
                      je=(0xB9D1EC, 0xB9D1F5), refusal_rcx="rcx, r10", uiapp=(0xB9D113, "r10, qword ptr [rip + 0x1ca238e]"),
                      row=(0xB9D207, "rax, qword ptr [rax + 0x2cc0]"), mode2=0xB9D212, row_je=0xB9D21B,
                      silent=((0xB9EEAD, "add", "rsp, 0x6950"), (0xB9EEBE, "ret", ""))),
              fb=dict(cmp=0x2BD2FB, clear=0x2BD304, set=0x2BD415, zero=(0x2BD46A, "rbx"), test=(0x2BD478, "bl"),
                      je=(0x2BD47E, 0x2BD4A9), target=0x2BD480, call=0x2BD498, store=0x2BD4A2),
              altar=dict(base="r14", reg="sil", hud=0xBC3FA6, cmp=0xBC3FAE, level=0xBC3FC3, level_je=0xBC3FCA,
                         base_cmp=0xBC3FD0, base_je=0xBC3FD7, zero=(0xBC3F8C, "esi, esi"), toggle_rcx=None,
                         psu_call=0xC60EF7, hydrate=(0x2B9690, 0x2B969C, 0x2B97F9, 0x2B9BD4, 0x2B9C6E)),
              view=dict(code=0x3B8410, call_site=0x2BAA56, slot=(0x2BAA64, "rbx, qword ptr [rbp + 0x158]"),
                        iter_call=(0x2BAA6B, 0x9BF9E0), r8=0x2BAA70, out=(0x2BAA73, "rcx, [rbp + 0x2d5f0]"), edx=0x2BAA7A,
                        call=0x2BAA7C, keep=0x2BAA81, build=(0x2BABB4, "ecx, byte ptr [rbp + 0x2d5f0]"), item_lock=True),
              setter=dict(at=0x1221D00, size=0xA5, cmp=(0x1221D18, "r9b, 2"), jb=(0x1221D1C, 0x1221D7F),
                          back=(0x1221D7F, "eax, byte ptr [rcx + 0x1cd9]"), store=(0x1221D97, "byte ptr [rcx + 0x1cd8], al"))),
    SHA2: dict(chest_window=0xBA7CA0, altar_ui=0xBCEF20, player_ui=0x2BB1F0, merge=0x2BB7E5, strategy=1,
               f=features(0xBA7CA0, 0xBCEF20, dict(models=0xBA7CEE, refusal=0xBA9987, cases=0xC71473, toggle=0xD8DCA0,
                                                      entity=0x20, row=0xBA7DAB, silent=0xBA996D, base=0x2C0246,
                                                      find=0x3C4960, base_valid=0x844, gate=0xBCEF54, altar_refusal=0xBD1D7A, pages=0xBCEF60,
                                                      level=0x2CB0, perms=0x3BD4E0, view_call=0x2BD842)),
               psu=dict(at=0xC71445, table=(0xC715AC, 0xC715C4), jmp=0xC71471, chest=0xC71473, factory=0xC71485,
                        cmp=0xC71491, mov=0xC71496, call=0xC71498),
               cw=dict(target=(0xBA7CF5, "edi, dword ptr [r10 + 0x2c50]"), target_cmp=(0xBA7D17, "dword ptr [r13], edi"),
                       entity=(0xBA7D49, "eax, dword ptr [r12 + 0x20]"), entity_cmp=0xBA7D66, mode1=0xBA7D85,
                       je=(0xBA7D9C, 0xBA7DA5), refusal_rcx="rcx, r11", uiapp=(0xBA7CC3, "r11, qword ptr [rip + 0x1cd27fe]"),
                       row=(0xBA7DBF, "r15, qword ptr [r15 + 0x2cc0]"), mode2=0xBA7DCA, row_je=0xBA7DD3,
                       silent=((0xBA996D, "mov", "r15, qword ptr [rsp + 0x6938]"), (0xBA9975, "add", "rsp, 0x6940"),
                               (0xBA9986, "ret", ""))),
               fb=dict(cmp=0x2C013E, clear=0x2C0147, set=0x2C0259, zero=(0x2C02AE, "rbx"), test=(0x2C02BC, "bl"),
                       je=(0x2C02C2, 0x2C02ED), target=0x2C02C4, call=0x2C02DC, store=0x2C02E6),
               altar=dict(base="rsi", reg="dil", hud=0xBCEF54, cmp=0xBCEF5B, level=0xBCEF70, level_je=0xBCEF77,
                          base_cmp=0xBCEF7D, base_je=0xBCEF84, zero=(0xBCEF3B, "edi, edi"), toggle_rcx="rcx, rbx",
                          psu_call=0xC71207, hydrate=(0x2BC461, 0x2BC461, 0x2BC5D5, 0x2BC9EE, 0x2BCA91)),
               view=dict(code=0x3BD4E0, call_site=0x2BD842, slot=(0x2BD850, "rbx, qword ptr [rbp + 0x160]"),
                         iter_call=(0x2BD85A, 0x9C6120), r8=0x2BD85F, out=(0x2BD862, "rcx, [rbp + 0x2d610]"), edx=0x2BD869,
                         call=0x2BD86B, keep=0x2BD870, build=(0x2BD992, "ecx, byte ptr [rbp + 0x2d610]"), item_lock=False),
               setter=dict(at=0x1250BE0, size=0xD9, cmp=(0x1250C29, "dl, 2"), jb=(0x1250C2C, 0x1250C91),
                           back=(0x1250C91, "eax, byte ptr [r9 + 0x1cd9]"), store=(0x1250CA9, "byte ptr [r9 + 0x1cd8], al"))),
    SHA3: dict(chest_window=0xBA7C50, altar_ui=0xBCEEC0, player_ui=0x2BB1F0, merge=0x2BB7E5, strategy=2,
               f=features(0xBA7C50, 0xBCEEC0, dict(models=0xBA7C9E, refusal=0xBA9937, cases=0xC71303, toggle=0xD8DB90,
                                                      entity=0x20, row=0xBA7D5B, silent=0xBA991D, base=0x2C0246,
                                                      find=0x3C4960, base_valid=0x844, gate=0xBCEEF4, altar_refusal=0xBD1D1A, pages=0xBCEF00,
                                                      level=0x2CB0, perms=0x3BD4E0, view_call=0x2BD842)),
               psu=dict(at=0xC712D5, table=(0xC7143C, 0xC71454), jmp=0xC71301, chest=0xC71303, factory=0xC71315,
                        cmp=0xC71321, mov=0xC71326, call=0xC71328),
               cw=dict(target=(0xBA7CA5, "edi, dword ptr [r10 + 0x2c50]"), target_cmp=(0xBA7CC7, "dword ptr [r13], edi"),
                       entity=(0xBA7CF9, "eax, dword ptr [r12 + 0x20]"), entity_cmp=0xBA7D16, mode1=0xBA7D35,
                       je=(0xBA7D4C, 0xBA7D55), refusal_rcx="rcx, r11", uiapp=(0xBA7C73, "r11, qword ptr [rip + 0x1cd484e]"),
                       row=(0xBA7D6F, "r15, qword ptr [r15 + 0x2cc0]"), mode2=0xBA7D7A, row_je=0xBA7D83,
                       silent=((0xBA991D, "mov", "r15, qword ptr [rsp + 0x6938]"), (0xBA9925, "add", "rsp, 0x6940"),
                               (0xBA9936, "ret", ""))),
               fb=dict(cmp=0x2C013E, clear=0x2C0147, set=0x2C0259, zero=(0x2C02AE, "rbx"), test=(0x2C02BC, "bl"),
                       je=(0x2C02C2, 0x2C02ED), target=0x2C02C4, call=0x2C02DC, store=0x2C02E6),
               altar=dict(base="rsi", reg="dil", hud=0xBCEEF4, cmp=0xBCEEFB, level=0xBCEF10, level_je=0xBCEF17,
                          base_cmp=0xBCEF1D, base_je=0xBCEF24, zero=(0xBCEEDB, "edi, edi"), toggle_rcx="rcx, rbx",
                          psu_call=0xC71097, hydrate=(0x2BC461, 0x2BC461, 0x2BC5D5, 0x2BC9EE, 0x2BCA91)),
               view=dict(code=0x3BD4E0, call_site=0x2BD842, slot=(0x2BD850, "rbx, qword ptr [rbp + 0x160]"),
                         iter_call=(0x2BD85A, 0x9C6090), r8=0x2BD85F, out=(0x2BD862, "rcx, [rbp + 0x2d610]"), edx=0x2BD869,
                         call=0x2BD86B, keep=0x2BD870, build=(0x2BD992, "ecx, byte ptr [rbp + 0x2d610]"), item_lock=False),
               setter=dict(at=0x12516C0, size=0xD9, cmp=(0x1251709, "dl, 2"), jb=(0x125170C, 0x1251771),
                           back=(0x1251771, "eax, byte ptr [r9 + 0x1cd9]"), store=(0x1251789, "byte ptr [r9 + 0x1cd8], al"))),
    SHA4: dict(chest_window=0xBA81B0, altar_ui=0xBCF420, player_ui=0x2BB320, merge=0x2BB915, strategy=3,
               f=features(0xBA81B0, 0xBCF420, dict(models=0xBA81FE, refusal=0xBA9E97, cases=0xC71903, toggle=0xD8E220,
                                                      entity=0x20, row=0xBA82BB, silent=0xBA9E7D, base=0x2C0376,
                                                      find=0x3C4A90, base_valid=0x844, gate=0xBCF454, altar_refusal=0xBD227A, pages=0xBCF460,
                                                      level=0x2CB0, perms=0x3BD610, view_call=0x2BD972)),
               psu=dict(at=0xC718D5, table=(0xC71A3C, 0xC71A54), jmp=0xC71901, chest=0xC71903, factory=0xC71915,
                        cmp=0xC71921, mov=0xC71926, call=0xC71928),
               cw=dict(target=(0xBA8205, "edi, dword ptr [r10 + 0x2c50]"), target_cmp=(0xBA8227, "dword ptr [r13], edi"),
                       entity=(0xBA8259, "eax, dword ptr [r12 + 0x20]"), entity_cmp=0xBA8276, mode1=0xBA8295,
                       je=(0xBA82AC, 0xBA82B5), refusal_rcx="rcx, r11", uiapp=(0xBA81D3, "r11, qword ptr [rip + 0x1cd32ee]"),
                       row=(0xBA82CF, "r15, qword ptr [r15 + 0x2cc0]"), mode2=0xBA82DA, row_je=0xBA82E3,
                       silent=((0xBA9E7D, "mov", "r15, qword ptr [rsp + 0x6938]"), (0xBA9E85, "add", "rsp, 0x6940"),
                               (0xBA9E96, "ret", ""))),
               fb=dict(cmp=0x2C026E, clear=0x2C0277, set=0x2C0389, zero=(0x2C03DE, "rbx"), test=(0x2C03EC, "bl"),
                       je=(0x2C03F2, 0x2C041D), target=0x2C03F4, call=0x2C040C, store=0x2C0416),
               altar=dict(base="rsi", reg="dil", hud=0xBCF454, cmp=0xBCF45B, level=0xBCF470, level_je=0xBCF477,
                          base_cmp=0xBCF47D, base_je=0xBCF484, zero=(0xBCF43B, "edi, edi"), toggle_rcx="rcx, rbx",
                          psu_call=0xC71697, hydrate=(0x2BC591, 0x2BC591, 0x2BC705, 0x2BCB1E, 0x2BCBC1)),
               view=dict(code=0x3BD610, call_site=0x2BD972, slot=(0x2BD980, "rbx, qword ptr [rbp + 0x160]"),
                         iter_call=(0x2BD98A, 0x9C63D0), r8=0x2BD98F, out=(0x2BD992, "rcx, [rbp + 0x2d610]"), edx=0x2BD999,
                         call=0x2BD99B, keep=0x2BD9A0, build=(0x2BDAC2, "ecx, byte ptr [rbp + 0x2d610]"), item_lock=False),
               setter=dict(at=0x1250C40, size=0xD9, cmp=(0x1250C89, "dl, 2"), jb=(0x1250C8C, 0x1250CF1),
                           back=(0x1250CF1, "eax, byte ptr [r9 + 0x1cd9]"), store=(0x1250D09, "byte ptr [r9 + 0x1cd8], al"))),
    SHA5: dict(chest_window=0xBA8430, altar_ui=0xBCF6A0, player_ui=0x2BB410, merge=0x2BBA05, strategy=4,
               f=features(0xBA8430, 0xBCF6A0, dict(models=0xBA847E, refusal=0xBAA117, cases=0xC71B83, toggle=0xD8E4A0,
                                                      entity=0x20, row=0xBA853B, silent=0xBAA0FD, base=0x2C0466,
                                                      find=0x3C4BF0, base_valid=0x844, gate=0xBCF6D4, altar_refusal=0xBD24FA, pages=0xBCF6E0,
                                                      level=0x2CB0, perms=0x3BD770, view_call=0x2BDA62)),
               psu=dict(at=0xC71B55, table=(0xC71CBC, 0xC71CD4), jmp=0xC71B81, chest=0xC71B83, factory=0xC71B95,
                        cmp=0xC71BA1, mov=0xC71BA6, call=0xC71BA8),
               cw=dict(target=(0xBA8485, "edi, dword ptr [r10 + 0x2c50]"), target_cmp=(0xBA84A7, "dword ptr [r13], edi"),
                       entity=(0xBA84D9, "eax, dword ptr [r12 + 0x20]"), entity_cmp=0xBA84F6, mode1=0xBA8515,
                       je=(0xBA852C, 0xBA8535), refusal_rcx="rcx, r11", uiapp=(0xBA8453, "r11, qword ptr [rip + 0x1cd406e]"),
                       row=(0xBA854F, "r15, qword ptr [r15 + 0x2cc0]"), mode2=0xBA855A, row_je=0xBA8563,
                       silent=((0xBAA0FD, "mov", "r15, qword ptr [rsp + 0x6938]"), (0xBAA105, "add", "rsp, 0x6940"),
                               (0xBAA116, "ret", ""))),
               fb=dict(cmp=0x2C035E, clear=0x2C0367, set=0x2C0479, zero=(0x2C04CE, "rbx"), test=(0x2C04DC, "bl"),
                       je=(0x2C04E2, 0x2C050D), target=0x2C04E4, call=0x2C04FC, store=0x2C0506),
               altar=dict(base="rsi", reg="dil", hud=0xBCF6D4, cmp=0xBCF6DB, level=0xBCF6F0, level_je=0xBCF6F7,
                          base_cmp=0xBCF6FD, base_je=0xBCF704, zero=(0xBCF6BB, "edi, edi"), toggle_rcx="rcx, rbx",
                          psu_call=0xC71917, hydrate=(0x2BC681, 0x2BC681, 0x2BC7F5, 0x2BCC0E, 0x2BCCB1)),
               view=dict(code=0x3BD770, call_site=0x2BDA62, slot=(0x2BDA70, "rbx, qword ptr [rbp + 0x160]"),
                         iter_call=(0x2BDA7A, 0x9C6640), r8=0x2BDA7F, out=(0x2BDA82, "rcx, [rbp + 0x2d610]"), edx=0x2BDA89,
                         call=0x2BDA8B, keep=0x2BDA90, build=(0x2BDBB2, "ecx, byte ptr [rbp + 0x2d610]"), item_lock=False),
               setter=dict(at=0x1251170, size=0xD9, cmp=(0x12511B9, "dl, 2"), jb=(0x12511BC, 0x1251221),
                           back=(0x1251221, "eax, byte ptr [r9 + 0x1cd9]"), store=(0x1251239, "byte ptr [r9 + 0x1cd8], al"))),
    SHA6: dict(chest_window=0xBA8500, altar_ui=0xBCF770, player_ui=0x2BB410, merge=0x2BBA05, strategy=5,
               f=features(0xBA8500, 0xBCF770, dict(models=0xBA854E, refusal=0xBAA1E7, cases=0xC71C53, toggle=0xD8E570,
                                                      entity=0x20, row=0xBA860B, silent=0xBAA1CD, base=0x2C0466,
                                                      find=0x3C4BF0, base_valid=0x844, gate=0xBCF7A4, altar_refusal=0xBD25CA, pages=0xBCF7B0,
                                                      level=0x2CB0, perms=0x3BD770, view_call=0x2BDA62)),
               psu=dict(at=0xC71C25, table=(0xC71D8C, 0xC71DA4), jmp=0xC71C51, chest=0xC71C53, factory=0xC71C65,
                        cmp=0xC71C71, mov=0xC71C76, call=0xC71C78),
               cw=dict(target=(0xBA8555, "edi, dword ptr [r10 + 0x2c50]"), target_cmp=(0xBA8577, "dword ptr [r13], edi"),
                       entity=(0xBA85A9, "eax, dword ptr [r12 + 0x20]"), entity_cmp=0xBA85C6, mode1=0xBA85E5,
                       je=(0xBA85FC, 0xBA8605), refusal_rcx="rcx, r11", uiapp=(0xBA8523, "r11, qword ptr [rip + 0x1cd3fae]"),
                       row=(0xBA861F, "r15, qword ptr [r15 + 0x2cc0]"), mode2=0xBA862A, row_je=0xBA8633,
                       silent=((0xBAA1CD, "mov", "r15, qword ptr [rsp + 0x6938]"), (0xBAA1D5, "add", "rsp, 0x6940"),
                               (0xBAA1E6, "ret", ""))),
               fb=dict(cmp=0x2C035E, clear=0x2C0367, set=0x2C0479, zero=(0x2C04CE, "rbx"), test=(0x2C04DC, "bl"),
                       je=(0x2C04E2, 0x2C050D), target=0x2C04E4, call=0x2C04FC, store=0x2C0506),
               altar=dict(base="rsi", reg="dil", hud=0xBCF7A4, cmp=0xBCF7AB, level=0xBCF7C0, level_je=0xBCF7C7,
                          base_cmp=0xBCF7CD, base_je=0xBCF7D4, zero=(0xBCF78B, "edi, edi"), toggle_rcx="rcx, rbx",
                          psu_call=0xC719E7, hydrate=(0x2BC681, 0x2BC681, 0x2BC7F5, 0x2BCC0E, 0x2BCCB1)),
               view=dict(code=0x3BD770, call_site=0x2BDA62, slot=(0x2BDA70, "rbx, qword ptr [rbp + 0x160]"),
                         iter_call=(0x2BDA7A, 0x9C6710), r8=0x2BDA7F, out=(0x2BDA82, "rcx, [rbp + 0x2d610]"), edx=0x2BDA89,
                         call=0x2BDA8B, keep=0x2BDA90, build=(0x2BDBB2, "ecx, byte ptr [rbp + 0x2d610]"), item_lock=False),
               setter=dict(at=0x12513C0, size=0xD9, cmp=(0x1251409, "dl, 2"), jb=(0x125140C, 0x1251471),
                           back=(0x1251471, "eax, byte ptr [r9 + 0x1cd9]"), store=(0x1251489, "byte ptr [r9 + 0x1cd8], al"))),
}
FEATURES = BUILDS[SHA]["f"]  # the feature set (the same names on every build); addresses: self.F
# Each captured twin (<Name>Callee, <Name>Exit) must equal its body-pinned name: the adapter refuses otherwise.
UNSCOPED = {"ui/EntityChestWindow", "ui/EntityChestCases", "ui/EntityFactoryBase", "ui/EntityAltarUi",
            "ui/EntityViewPermissions", "ui/EntityViewCall"}
# the client view's reads (ui_native_entity_screens.cpp): component -> (hash, {field: offset}) from the reflection catalog
VIEW = {"ClientInteractionOffer": (0x8598AD86, {"isOffered": 0x8}), "ClientInteractionLock": (0xF4158D17, {"itemUsed": 0}),
        "InteractionLock": (0xFBA1F222, {"requiredItem": 0x10, "requiredPermission": 0x14})}
HUD_CHEST, HUD_FACTORY, HUD_ALTAR, HUD_INGAME = 22, 28, 12, 1
PAGES = "ui.entity_screens.altar_pages"
# the altar's subpage kinds (6..10, since 0.2.0-dev.32.17) by their keen::HudScreenType names, in kind order
PAGE_NAMES = ["AltarUpgrade", "FlameUpgrade", "AltarDeactivate", "AltarReskill", "AltarItemPickup"]


def fnv(text):
    h = 0x811C9DC5
    for b in text.encode():
        h = ((h ^ b) * 0x1000193) & 0xFFFFFFFF
    return h


def changed(image, edits):
    raw = bytearray(image.img)
    for at, data in edits:
        raw[at:at + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def cases(client, server):
    class EntityScreensV2SigdbTest(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(client)
            with client.open("rb") as stream:
                cls.sha = hashlib.file_digest(stream, "sha256").hexdigest()
            cls.B = BUILDS.get(cls.sha, BUILDS[SHA])
            cls.F = cls.B["f"]
            cls.tree = Tree(ROOT / "sigdb" / "symbols" / "client.json")
            names = {n for f in FEATURES.values() for n in f[0]}
            consts = {c for f in FEATURES.values() for c in f[2]}
            cls.doc = {"symbols": {n: d for n, d in cls.tree.doc["symbols"].items() if n in names},
                       "constants": {n: d for n, d in cls.tree.doc["constants"].items() if n in consts},
                       "features": {n: d for n, d in cls.tree.doc["features"].items() if n in FEATURES}}
            cls.doc["constants"]["fixture/unrelated"] = {"value": 1}
            cls.doc["features"]["fixture.unrelated"] = {"constants": ["fixture/unrelated"]}
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.md = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.md.detail = True

        def code(self, lo, size):
            return {i.address: i for i in self.md.disasm(self.image.img[lo:lo + size], lo)}

        def at(self, code, address, mnemonic, operands):
            self.assertIn(address, code, f"{address:#x} is not an instruction boundary")
            self.assertEqual((code[address].mnemonic, code[address].op_str), (mnemonic, operands), f"{address:#x}")

        def require(self, feature):
            if not self.features.get(feature):
                self.skipTest("signature resolution is checked separately")

        def feature_of(self, symbol):
            return next(f for f, v in FEATURES.items() if symbol in v[0])

        def own(self, name):
            """This client's strategy of `name`: the common one, or the one of its code shape."""
            finds = self.doc["symbols"][name]["find"]
            return finds[min(self.B["strategy"], len(finds) - 1)]

        # ---- resolution ----

        def test_pinned_image(self):
            self.assertIn(self.sha, BUILDS, "the client exe is client 26430625, 27054636, 27063612, 27093864, 27234833 or 27410447")
            with server.open("rb") as stream:
                self.assertIn(hashlib.file_digest(stream, "sha256").hexdigest(), SERVERS)
            self.assertFalse(self.tree.problems, self.tree.problems)

        def test_resolution_is_unique_and_function_scoped(self):
            for feature, (names, captured, consts) in self.F.items():
                definition = self.doc["features"][feature]
                self.assertEqual(set(definition["symbols"]), set(names) | set(captured))
                self.assertEqual(set(definition["constants"]), set(consts))
                for name, want in {**names, **captured}.items():
                    with self.subTest(symbol=name):
                        self.assertTrue(self.symbols.get(name, {}).get("ok"), self.symbols.get(name))
                        self.assertEqual(self.symbols[name]["rva"], want)
                for name, want in names.items():
                    mine = self.own(name)
                    for k, spec in enumerate(self.doc["symbols"][name]["find"]):
                        lo, hi = self.image.text_va, self.image.text_va + len(self.image.text)
                        if "scope" in spec:
                            lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                            hi = min(hi, lo + spec["scope"]["size"])
                        else:
                            self.assertIn(name, UNSCOPED)
                        with self.subTest(pattern=name, strategy=k):  # another build's strategy matches nothing here
                            self.assertEqual(Resolver(self.image, {}).scan(parse(spec["pattern"])[0], lo, hi),
                                             [want - spec.get("offset", 0)] if spec is mine else [])
                text = json.dumps([self.own(n) for n in self.doc["symbols"]])
                for name, want in consts.items():
                    with self.subTest(constant=name):
                        self.assertTrue(self.constants[name].get("ok"), self.constants[name])
                        self.assertEqual(self.constants[name]["value"], want)
                        self.assertEqual(len(re.findall(re.escape("{" + name + ":"), text)),
                                         self.doc["constants"][name]["min_votes"])
                self.assertTrue(self.features[feature], feature)
                # the measured builds are data (sigdb::qualified): each entry its exe and the values measured there
                gate = definition["qualification"]
                self.assertEqual((gate["side"], gate["level"]), ("client", "static"))
                self.assertEqual([b["exe_sha256"] for b in gate["builds"]], [SHA, SHA2, SHA3, SHA4, SHA5, SHA6])
                for b in gate["builds"]:
                    with self.subTest(feature=feature, build=b["steam_build"]):
                        self.assertEqual(b.get("constants", {}), BUILDS[b["exe_sha256"]]["f"][feature][2])
            item = self.tree.doc["features"]["ui.entity_screens.view_item"]
            self.assertEqual([b["exe_sha256"] for b in item["qualification"]["builds"]], [SHA],
                             "ClientInteractionLock exists on 26430625 only")

        def test_features_are_independent(self):
            mine = {f: set(v[0]) | set(v[1]) | set(v[2]) for f, v in FEATURES.items()}
            for name, definition in self.tree.doc["features"].items():
                used = set(definition.get("symbols", [])) | set(definition.get("constants", []))
                # the game screen rows (0.2.0-dev.32.15) find their altar stat-list sites inside ui/EntityAltarUi: that
                # function is their scope, they patch none of the altar feature's bytes; the altar's subpages (32.17)
                # read their range from the same function
                for feature, names in mine.items():
                    shared = {"ui/EntityAltarUi"} if name.startswith("ui.screen_rows.") or PAGES in (name, feature) else set()
                    # view_item adds only a qualification to the client view's call anchor
                    if name != feature and not (name == "ui.entity_screens.view_item" and feature == "ui.entity_screens.view"):
                        with self.subTest(feature=name, of=feature):
                            self.assertFalse((used & names) - shared)
            server = Tree(ROOT / "sigdb" / "symbols" / "server.json")
            for feature in FEATURES:
                self.assertNotIn(feature, server.doc["features"])

        # ---- the chest and the factory ----

        def test_play_state_ui_draws_22_and_28_with_chest_window(self):
            self.require("ui.entity_screens.chest")
            img, P, cw = self.image.img, self.B["psu"], self.B["chest_window"]
            psu = self.code(P["at"], 0x80)
            self.at(psu, P["at"], "movzx", "edx, byte ptr [rdi + 0x1cd8]")
            self.at(psu, P["at"] + 7, "lea", "eax, [rdx - 0x16]")
            self.at(psu, P["at"] + 0xA, "cmp", "eax, 0x17")
            self.at(psu, P["jmp"], "jmp", "rcx")

            def case(screen):
                return struct.unpack_from("<I", img, P["table"][0] + 4 * img[P["table"][1] + screen - 0x16])[0]
            self.assertEqual(case(HUD_CHEST), P["chest"])
            self.at(psu, P["chest"], "xor", "ecx, ecx")
            self.at(psu, P["chest"] + 2, "call", hex(cw))
            # 28 lands on the dl compares: 0x2a is another screen, 0x1c (28) is ChestWindow(2)
            self.assertEqual(case(HUD_FACTORY), P["factory"])
            self.at(psu, P["cmp"], "cmp", "dl, 0x1c")
            self.at(psu, P["mov"], "mov", "cl, 2")
            self.at(psu, P["call"], "call", hex(cw))

        def test_chest_window_needs_both_models_and_the_factory_row(self):
            self.require("ui.entity_screens.chest")
            C, names = self.B["cw"], self.F["ui.entity_screens.chest"][0]
            code = self.code(self.B["chest_window"], 0x140)
            refusal_at, silent_at = names["ui/EntityChestRefusal"], self.F["ui.entity_screens.factory"][0]["ui/EntityFactorySilent"]
            self.at(code, C["target"][0], "mov", C["target"][1])
            self.at(code, C["target_cmp"][0], "cmp", C["target_cmp"][1])  # the target's model: first u32 == target
            self.at(code, C["entity"][0], "mov", C["entity"][1])
            self.at(code, C["entity_cmp"], "cmp", "dword ptr [r12], eax")  # the player's model
            self.at(code, C["mode1"], "cmp", "sil, 1")  # mode 1 (commerce) tests something else
            for je in C["je"]:
                self.at(code, je, "je", hex(refusal_at))
            refusal = self.code(silent_at, 0x30)
            self.at(refusal, refusal_at, "mov", "dl, 1")
            self.at(refusal, refusal_at + 2, "mov", C["refusal_rcx"])  # UiApp (loaded at +0x23)
            self.at(refusal, refusal_at + 5, "call", hex(self.F["ui.entity_screens.chest"][1]["ui/EntityChestToggle"]))
            self.at(code, C["uiapp"][0], "mov", C["uiapp"][1])
            if self.features.get("ui.entity_screens.factory"):
                self.at(code, C["row"][0], "mov", C["row"][1])
                self.at(code, C["mode2"], "cmp", "sil, 2")
                self.at(code, C["row_je"], "je", hex(silent_at))
                for at, mnemonic, operands in C["silent"]:  # no toggleHudScreen on the missing-row path
                    self.at(refusal, at, mnemonic, operands)
                self.assertFalse([i for a, i in refusal.items() if silent_at <= a < refusal_at and i.mnemonic == "call"])

        def test_factory_row_needs_the_players_base_after_the_merge(self):
            self.require("ui.entity_screens.factory")
            G, base = self.B["fb"], self.F["ui.entity_screens.factory"][2]["ui/entity_factory.base_valid"]
            code = self.code(G["cmp"], 0x1C0)
            self.at(code, G["cmp"], "cmp", f"byte ptr [rsi + {base:#x}], 0")
            self.at(code, G["clear"], "mov", f"byte ptr [rsi + {base:#x}], 0")  # cleared every update
            self.at(code, G["set"], "mov", f"byte ptr [rsi + {base:#x}], 1")  # set with the base record of the position
            self.at(code, G["zero"][0], "mov", f"qword ptr [rsi + 0x2cc0], {G['zero'][1]}")  # row = 0
            self.at(code, G["test"][0], "cmp", f"byte ptr [rsi + {base:#x}], {G['test'][1]}")
            self.at(code, G["je"][0], "je", hex(G["je"][1]))
            self.at(code, G["target"], "mov", "r8d, dword ptr [rsi + 0x2c50]")  # FactoryInfoFind(info, &guid, target)
            self.at(code, G["call"], "call", hex(self.F["ui.entity_screens.factory"][1]["ui/EntityFactoryFind"]))
            self.at(code, G["store"], "mov", "qword ptr [rsi + 0x2cc0], rax")
            self.assertTrue(self.B["merge"] < G["cmp"] < G["store"] < self.B["player_ui"] + 0x6A1C)

        # ---- the altar ----

        def test_altar_ui_needs_hud_level_and_base(self):
            self.require("ui.entity_screens.altar")
            A, b, r = self.B["altar"], self.B["altar"]["base"], self.B["altar"]["reg"]
            level = self.F["ui.entity_screens.altar"][2]["ui/entity_altar.level"]
            refusal_at = self.F["ui.entity_screens.altar"][0]["ui/EntityAltarRefusal"]
            code = self.code(self.B["altar_ui"], 0x80)
            self.at(code, A["hud"], "movzx", f"ecx, byte ptr [{b} + 0x1cd8]")
            self.at(code, A["cmp"], "cmp", "cl, 0xc")
            self.at(code, A["level"], "cmp", f"byte ptr [{b} + {level:#x}], {r}")
            self.at(code, A["level_je"], "je", hex(refusal_at))
            self.at(code, A["base_cmp"], "cmp", f"byte ptr [{b} + 0x2c68], {r}")
            self.at(code, A["base_je"], "je", hex(refusal_at))
            self.at(code, A["zero"][0], "xor", A["zero"][1])
            ref = self.code(refusal_at, 0x10)
            self.at(ref, refusal_at, "mov", "dl, 1")
            self.at(ref, refusal_at + 5, "call", hex(self.F["ui.entity_screens.altar"][1]["ui/EntityAltarToggle"]))
            # called every UI frame from PlayStateUi; its data hydrated by player_ui after the merge point
            self.at(self.code(A["psu_call"], 5), A["psu_call"], "call", hex(self.B["altar_ui"]))
            lo, b1, b2, l1, l2 = A["hydrate"]
            pui = self.code(lo, 0x700)
            self.assertIn("byte ptr [rsi + 0x2c68]", pui[b1].op_str)
            self.assertIn("byte ptr [rsi + 0x2c68]", pui[b2].op_str)
            self.assertIn(f"[rsi + {level:#x}]", pui[l1].op_str)
            self.assertIn(f"[rsi + {level:#x}]", pui[l2].op_str)
            self.assertTrue(self.B["merge"] < b1 < l2)

        def test_altar_ui_draws_its_subpages_13_to_17(self):
            # since 0.2.0-dev.32.17: the altar UI's gate takes HUD 12, then 13..17 (its subpages: lea eax,[rcx-0xd];
            # cmp al,4; jbe), then 11; Kiln opens a subpage kind only when kiln.types' value of its name lies in the range
            self.require("ui.entity_screens.altar_pages")
            A = self.B["altar"]
            pages = self.F["ui.entity_screens.altar_pages"][0]["ui/EntityAltarPages"]
            code = self.code(A["cmp"], 0x20)
            self.at(code, A["cmp"], "cmp", "cl, 0xc")
            self.assertEqual(pages, A["cmp"] + 5)
            self.at(code, pages, "lea", "eax, [rcx - 0xd]")
            self.at(code, pages + 3, "cmp", "al, 4")
            self.assertEqual(code[pages + 5].mnemonic, "jbe")
            self.at(code, pages + 7, "cmp", "cl, 0xb")
            consts = self.F["ui.entity_screens.altar_pages"][2]
            first = -struct.unpack("b", bytes([consts["ui/entity_altar.pages_from"]]))[0]
            self.assertEqual((first, first + consts["ui/entity_altar.pages_span"]), (13, 17))
            dump = ROOT / "sigdb/types/client" / f"{self.sha}.json"
            if dump.is_file():  # the reflection's names of 13..17 are the kinds' names in the adapter
                types = json.loads(dump.read_text())["types"]
                hud = next(t for t in types if isinstance(t, dict) and t.get("qualifiedName") == "keen::HudScreenType")
                values = {v["name"]: v["value"] for v in hud["values"]}
                self.assertEqual([values[n] for n in PAGE_NAMES], list(range(13, 18)))

        # ---- the client's own view of the press rules (review-es2) ----

        def test_client_view(self):
            self.require("ui.entity_screens.view")
            # PlayerPermissions: out = infos[(id-1)*0xa0 + 0x9d] for id 1..1023 whose record starts with id, else 0
            V = self.B["view"]
            p = V["code"]
            code = self.code(p, 0x2E)
            self.at(code, p + 3, "cmp", "eax, 0x3fe")
            self.at(code, p + 0xA, "lea", "r9, [rax + rax*4]")
            self.at(code, p + 0xE, "shl", "r9, 5")
            self.at(code, p + 0x12, "cmp", "dword ptr [r9 + r8], edx")
            self.at(code, p + 0x18, "movzx", "eax, byte ptr [r9 + r8 + 0x9d]")
            self.at(code, p + 0x21, "mov", "byte ptr [rcx], al")
            self.at(code, p + 0x27, "mov", "byte ptr [rcx], 0")
            # player_ui calls it for its iterated (local) player with its BasicPlayerInfos slot, into the byte it hands to
            # its inventory model builds, before its target maintenance
            pui = self.code(V["call_site"], 0x40)
            self.at(pui, V["slot"][0], "mov", V["slot"][1])
            self.at(pui, V["iter_call"][0], "call", hex(V["iter_call"][1]))
            self.at(pui, V["r8"], "mov", "r8, rbx")
            self.at(pui, V["out"][0], "lea", V["out"][1])
            self.at(pui, V["edx"], "mov", "edx, dword ptr [rax]")
            self.at(pui, V["call"], "call", hex(p))
            self.at(pui, V["keep"], "movzx", "ecx, byte ptr [rsi + 0x1cd8]")
            build = self.code(V["build"][0], 0x10)
            self.at(build, V["build"][0], "movzx", V["build"][1])
            self.assertTrue(self.B["merge"] < V["call_site"] < self.B["player_ui"] + 0x6A1C)
            # the program catalog: player_ui (a client program) reads what the adapter reads, in the update it opens from
            programs = ROOT / "sigdb/programs/client" / f"{self.sha}.json"
            types_file = ROOT / "sigdb/types/client" / f"{self.sha}.json"
            if not programs.is_file() or not types_file.is_file():
                self.skipTest(f"no program catalog or layout dump of {self.sha[:8]} in this tree (they land with its typedump commit)")
            catalog = json.loads(programs.read_text())
            pui_lists = next(p for p in catalog["programs"] if p["name"] == "player_ui")["lists"]
            self.assertIn("ClientInteractionOffer", pui_lists["other_read"])
            # ClientInteractionLock: player_ui's on 26430625 only (27054636 has none: view_item, the adapter refuses a
            # lock that needs an item there without a lookup)
            self.assertEqual("ClientInteractionLock" in pui_lists["other_read"], V["item_lock"])
            self.assertIn("InteractionLock", pui_lists["other_tpl"])
            self.assertIn("BasicPlayerInfos", pui_lists["sys_read"])
            # the reflection catalog: layouts and hashes; the names are the exe's own
            types = json.loads(types_file.read_text())
            by = {t["qualifiedName"]: t for t in types["types"] if isinstance(t, dict) and "qualifiedName" in t}
            for name, (h, fields) in VIEW.items():
                if name == "ClientInteractionLock" and not V["item_lock"]:
                    self.assertNotIn("keen::ecs::" + name, by)
                    continue
                with self.subTest(component=name):
                    t = by["keen::ecs::" + name]
                    self.assertEqual(int(t["hash"], 16), h)
                    self.assertEqual(fnv("keen::ecs::" + name), h)
                    offsets = {f["name"]: f["offset"] for f in t["fields"]}
                    for field, at in fields.items():
                        self.assertEqual(offsets[field], at, field)
                    self.assertIn(b"keen::ecs::" + name.encode() + b"\x00", self.image.img)
            self.assertEqual(by["keen::ecs::ClientInteractionOffer"]["size"], 12)
            if V["item_lock"]:
                self.assertEqual(by["keen::ecs::ClientInteractionLock"]["size"], 1)
            # the adapter reads exactly these
            source = (ROOT / "native/core/src/services/ui_native_entity_screens.cpp").read_text(encoding="utf-8")
            got = dict(re.findall(r"constexpr uint32_t (kView[A-Za-z]+) = (0x[0-9a-f]+)u;", source))
            self.assertEqual({k: int(v, 16) for k, v in got.items()},
                             {"kViewOffer": VIEW["ClientInteractionOffer"][0],
                              "kViewLockState": VIEW["ClientInteractionLock"][0],
                              "kViewLock": VIEW["InteractionLock"][0]})
            # since 0.2.0-dev.32.16 the fields are the build's by name (kiln.types), each of the width Kiln reads: the
            # names are VIEW's (whose offsets the reflection check above compares on this build), the widths the dump's
            named = re.findall(r'ViewField kView[A-Za-z]+\{"keen::ecs::([A-Za-z]+)", "([A-Za-z]+)", (\d+)\}', source)
            self.assertEqual({(c, f) for c, f, _ in named}, {(c, f) for c, (_, fs) in VIEW.items() for f in fs})
            for comp, field, width in named:
                if comp == "ClientInteractionLock" and not V["item_lock"]:
                    continue
                f = next(x for x in by["keen::ecs::" + comp]["fields"] if x["name"] == field)
                self.assertEqual(by[f["type"]]["size"], int(width), f"{comp}.{field}")
            self.assertIn('"BasicPlayerInfos"', source)
            self.assertIn('"ui/EntityViewPermissions", "ui/EntityViewPermissionsCall"', source)

        # ---- the setter's back ----

        def test_setter_one_is_the_games_back(self):
            # screen < 2 restores the return screen (+0x1cd9) or InGame: what Kiln calls for a factory without a row
            S = self.B["setter"]
            code = self.code(S["at"], S["size"])
            self.at(code, S["cmp"][0], "cmp", S["cmp"][1])
            self.at(code, S["jb"][0], "jb", hex(S["jb"][1]))
            self.at(code, S["back"][0], "movzx", S["back"][1])
            self.at(code, S["store"][0], "mov", S["store"][1])

        # ---- refusals ----

        def test_missing_or_mutated_anchor_refuses_only_its_feature(self):
            for name, definition in self.doc["symbols"].items():
                feature = self.feature_of(name)
                self.require(feature)
                spec = self.own(name)
                at = self.symbols[name]["rva"] - spec.get("offset", 0)
                with self.subTest(symbol=name):
                    symbols, _, features = Resolver(changed(self.image, [(at, bytes([self.image.img[at] ^ 1]))]),
                                                    self.doc).run()
                    self.assertFalse(features[feature], features)
                    self.assertTrue(features["fixture.unrelated"])
                    for other in FEATURES:
                        # the altar's subpages are read inside the altar UI's gate (their pattern overlaps it): either
                        # anchor changed, both are off (a page needs the altar kind anyway)
                        if other != feature and not (feature == "ui.entity_screens.chest" and
                                                     other == "ui.entity_screens.factory") and \
                                {feature, other} != {"ui.entity_screens.altar", PAGES}:
                            self.assertEqual(features[other], self.features[other], (name, other))

        def test_ambiguous_anchors(self):
            for name, definition in self.doc["symbols"].items():
                spec = self.own(name)
                if "scope" in spec:
                    continue
                size = parse(spec["pattern"])[2]
                at = self.symbols[name]["rva"] - spec.get("offset", 0)
                outside = self.image.text_va + len(self.image.text) - size
                with self.subTest(symbol=name):
                    symbols, _, features = Resolver(changed(self.image, [(outside, self.image.img[at:at + size])]),
                                                    self.doc).run()
                    self.assertFalse(features[self.feature_of(name)])
                    self.assertIn("2+ matches", symbols[name].get("error", ""))

        # ---- the adapter ----

        def test_adapter_names_and_values(self):
            source = (ROOT / "native/core/src/services/ui_native_entity_screens.cpp").read_text(encoding="utf-8")
            if "ui/entity_chest" not in source:
                self.skipTest("kiln.ui.entityscreens v2 is not in this tree yet (step 1: anchors only)")
            # no measured value compiled in: each kind's qualification (data) holds them
            self.assertEqual(re.findall(r'\{"(ui/entity_(?:chest|factory|altar)\.[a-z_]+)", (0x[0-9a-f]+)\}', source), [])
            self.assertIn("env().qualified(row, &q)", source)
            self.assertEqual(set(re.findall(r'"(ui\.entity_screens\.[a-z_]+)"', source)),
                             set(FEATURES) | {"ui.entity_screens.view_item", "ui.entity_screens.npc"})
            # the screens by name (kiln.types keen::HudScreenType, since 0.2.0-dev.32.16); 1 (InGame) the setter's back
            self.assertEqual(dict(re.findall(r"(kHud[A-Za-z]+) = (\d+)", source)).get("kHudInGame"), str(HUD_INGAME))
            names = re.findall(r'"([A-Za-z]+)"', re.search(r"kHudNames\[\] = \{([^}]*)\}", source).group(1))
            self.assertTrue({"StorageChest", "FactoryCrafting", "FlameAltar"} <= set(names))
            if "AltarUpgrade" in names:  # since 0.2.0-dev.32.17: the subpage kinds 6..10, after the altar
                self.assertEqual(names[names.index("FlameAltar") + 1:], PAGE_NAMES)
            dump = ROOT / "sigdb/types/client" / f"{self.sha}.json"
            if dump.is_file():  # the reflection names exactly the numbers the game's code uses (decoded above)
                types = json.loads(dump.read_text())["types"]
                hud = next(t for t in types if isinstance(t, dict) and t.get("qualifiedName") == "keen::HudScreenType")
                values = {v["name"]: v["value"] for v in hud["values"]}
                self.assertEqual((values["StorageChest"], values["FactoryCrafting"], values["FlameAltar"], values["InGame"]),
                                 (HUD_CHEST, HUD_FACTORY, HUD_ALTAR, HUD_INGAME))

    return EntityScreensV2SigdbTest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    args = parser.parse_args()
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(cases(args.client, args.server))
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
