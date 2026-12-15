#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Statically qualify the game's confirmation dialog on explicit read-only PE copies.

    python3 -I native/services/ui/tests/ui_confirm_sigdb_test.py --client <client.exe> --server <server.exe>

Requires Capstone. No game code is run and no file is mutated. Step 2 (kiln.ui.confirm, ui_native_confirm.cpp) hooks
two of these sites: the renderer's entry (a raw hook that counts the game's own calls) and the insertion point inside
GameUiFrame (a mid hook that draws a mod's question); both are checked below as hook sites (whole, position-independent
instructions under a 5- or 14-byte jump, no branch into the bytes a jump overwrites). The adapter's runtime gate is the
qualification's measured SHA, checked against the adapter's source.
"""
import argparse
import copy
import hashlib
from pathlib import Path
import re
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86 import X86_OP_IMM, X86_OP_MEM, X86_REG_RIP  # noqa: E402
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = "ui.confirm"
SERVER_SHA = "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2"
# Per client build (the --client exe's sha256 picks one; select() sets the names below). Client 27054636 calls the
# renderer twice from caller 4 (the sigdb name ui/ConfirmCall4 is the first; every direct call is listed in CALLERS);
# its renderer reads the same five arguments and answers the same way (its back/close test consumes the press through
# 0xdbff50); its GameUiFrame is the same code but for the UI data's field offsets (the insertion point and the UiApp
# bracket at the same offsets). Client 27063612 (hotfix, 0.2.0-dev.32.6) is 27054636's code moved: every offset, text,
# answer and literal guard decodes the same; only addresses and rip/call displacements differ.
BUILDS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": dict(  # client 26430625
        renderer=0xB8E960, frame=0xBD0F90, renderer_size=0x741, ui_app=0x283F4A8, window_name=0x1D8CA38,
        callers=[(0xB39970, 0xB39B5D), (0xB541A0, 0xB55F3D), (0xC1E320, 0xC1F255),
                 (0xC5EF50, 0xC600FE), (0xC7D730, 0xC7EBFC), (0xC7ECE0, 0xC7FB6F)],
        offsets={"Renderer": 0, "Window": 0x30, "Zero": 0x136, "Title": 0x205, "Body": 0x28B,
                 "YesText": 0x416, "Yes": 0x509, "NoText": 0x519, "No": 0x5FD,
                 "Answer": 0x60C, "SelectedReturn": 0x640, "Return": 0x6D0},
        frame_rbp=-0x778, fifth=(0x519, 0x7A0),
        texts=((0x205, "movups", "xmm0, xmmword ptr [r14]"), (0x213, "movsd", "xmm1, qword ptr [r14 + 0x10]"),
               (0x28B, "movsd", "xmm1, qword ptr [rsi + 0x10]"), (0x2BF, "movups", "xmm0, xmmword ptr [rsi]"),
               (0x416, "movsd", "xmm1, qword ptr [rdi + 0x10]"), (0x44A, "movups", "xmm0, xmmword ptr [rdi]"),
               (0x541, "movsd", "xmm1, qword ptr [rax + 0x10]"), (0x546, "movups", "xmm0, xmmword ptr [rax]")),
        text_calls=((0x232, 0xB1DA10), (0x2D5, 0xB1DA10), (0x509, 0xB6CE60), (0x5FD, 0xB6CE60)),
        window_lea="rax, [rip + 0x11fe0a1]", window_len=(0x49, "qword ptr [rbp - 0x28], 0xb"), window_call="0xa3f530",
        answers=((0x136, "xor", "r15d, r15d"), (0x50E, "test", "al, al"),
                 (0x510, "je", 0x519), (0x512, "mov", "al, 1"),
                 (0x514, "jmp", 0x608), (0x602, "test", "al, al"),
                 (0x604, "je", 0x647), (0x606, "xor", "al, al"),
                 (0x60C, "mov", "byte ptr [rbx], al"),
                 (0x640, "xor", "bl, bl"), (0x642, "jmp", 0x6FF),
                 (0x6D0, "call", "0xda6830"), (0x6EA, "mov", "byte ptr [rbx], r15b"),
                 (0x6ED, "xor", "bl, bl"), (0x6EF, "jmp", 0x6FF),
                 (0x6F6, "mov", "byte ptr [rbx], r15b"), (0x6F9, "xor", "bl, bl"),
                 (0x6FB, "jmp", 0x6FF), (0x6FD, "mov", "bl, 1"),
                 (0x71F, "movzx", "eax, bl"), (0x740, "ret", "")),
        still_open=0x6FD,
        literal_guards=(0x28, 0x2F, 0x41, 0x48, 0x53, 0x513, 0x607, 0x60D, 0x641, 0x6EC, 0x6EE, 0x6F8, 0x6FA, 0x6FE, 0x721),
        publish="qword ptr [rip + 0x1c6e38b], rax", clear="qword ptr [rip + 0x1c6de68], r12", scope_end="0xa40070"),
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": dict(  # client 27054636
        renderer=0xB98B90, frame=0xBDBED0, renderer_size=0x789, ui_app=0x287A4C8, window_name=0x1DC8230,
        callers=[(0xB402F0, 0xB404DD), (0xB5BFA0, 0xB5DE5F), (0xC2A0B0, 0xC2B08C), (0xC6E620, 0xC70212),
                 (0xC6E620, 0xC7046A), (0xC8F540, 0xC90AC1), (0xC90BA0, 0xC91A2F)],
        offsets={"Renderer": 0, "Window": 0x30, "Zero": 0x142, "Title": 0x216, "Body": 0x29C,
                 "YesText": 0x42D, "Yes": 0x51F, "NoText": 0x52F, "No": 0x612,
                 "Answer": 0x621, "SelectedReturn": 0x658, "Return": 0x724},
        frame_rbp=-0x788, fifth=(0x52F, 0x7B0),
        texts=((0x216, "movups", "xmm0, xmmword ptr [r14]"), (0x224, "movsd", "xmm1, qword ptr [r14 + 0x10]"),
               (0x29C, "movsd", "xmm1, qword ptr [rsi + 0x10]"), (0x2D0, "movups", "xmm0, xmmword ptr [rsi]"),
               (0x42D, "movsd", "xmm1, qword ptr [rdi + 0x10]"), (0x461, "movups", "xmm0, xmmword ptr [rdi]"),
               (0x557, "movsd", "xmm1, qword ptr [rax + 0x10]"), (0x55C, "movups", "xmm0, xmmword ptr [rax]")),
        text_calls=((0x243, 0xB23C90), (0x2E6, 0xB23C90), (0x51F, 0xB75420), (0x612, 0xB75420)),
        window_lea="rax, [rip + 0x122f669]", window_len=(0x49, "qword ptr [rbp - 0x18], 0xb"), window_call="0xa45b80",
        answers=((0x142, "xor", "r15d, r15d"), (0x524, "test", "al, al"),
                 (0x526, "je", 0x52F), (0x528, "mov", "al, 1"),
                 (0x52A, "jmp", 0x61D), (0x617, "test", "al, al"),
                 (0x619, "je", 0x65F), (0x61B, "xor", "al, al"),
                 (0x621, "mov", "byte ptr [rbx], al"),
                 (0x658, "xor", "bl, bl"), (0x65A, "jmp", 0x747),
                 (0x724, "call", "0xdbff50"), (0x734, "je", 0x73E), (0x73E, "mov", "byte ptr [rbx], r15b"),
                 (0x741, "xor", "bl, bl"), (0x743, "jmp", 0x747), (0x745, "mov", "bl, 1"),
                 (0x767, "movzx", "eax, bl"), (0x788, "ret", "")),
        still_open=0x745,
        literal_guards=(0x28, 0x2F, 0x41, 0x48, 0x53, 0x529, 0x61C, 0x622, 0x659, 0x740, 0x742, 0x746, 0x769),
        publish="qword ptr [rip + 0x1c9e46b], rax", clear="qword ptr [rip + 0x1c9df48], r12", scope_end="0xa466c0"),
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": dict(  # client 27063612 (27054636's code)
        renderer=0xB98B40, frame=0xBDBE70, renderer_size=0x789, ui_app=0x287C4C8, window_name=0x1DC9980,
        callers=[(0xB40290, 0xB4047D), (0xB5BF40, 0xB5DDFF), (0xC2A040, 0xC2B01C), (0xC6E4B0, 0xC700A2),
                 (0xC6E4B0, 0xC702FA), (0xC8F3D0, 0xC90951), (0xC90A30, 0xC918BF)],
        offsets={"Renderer": 0, "Window": 0x30, "Zero": 0x142, "Title": 0x216, "Body": 0x29C,
                 "YesText": 0x42D, "Yes": 0x51F, "NoText": 0x52F, "No": 0x612,
                 "Answer": 0x621, "SelectedReturn": 0x658, "Return": 0x724},
        frame_rbp=-0x788, fifth=(0x52F, 0x7B0),
        texts=((0x216, "movups", "xmm0, xmmword ptr [r14]"), (0x224, "movsd", "xmm1, qword ptr [r14 + 0x10]"),
               (0x29C, "movsd", "xmm1, qword ptr [rsi + 0x10]"), (0x2D0, "movups", "xmm0, xmmword ptr [rsi]"),
               (0x42D, "movsd", "xmm1, qword ptr [rdi + 0x10]"), (0x461, "movups", "xmm0, xmmword ptr [rdi]"),
               (0x557, "movsd", "xmm1, qword ptr [rax + 0x10]"), (0x55C, "movups", "xmm0, xmmword ptr [rax]")),
        text_calls=((0x243, 0xB23C60), (0x2E6, 0xB23C60), (0x51F, 0xB753C0), (0x612, 0xB753C0)),
        window_lea="rax, [rip + 0x1230e09]", window_len=(0x49, "qword ptr [rbp - 0x18], 0xb"), window_call="0xa45af0",
        answers=((0x142, "xor", "r15d, r15d"), (0x524, "test", "al, al"),
                 (0x526, "je", 0x52F), (0x528, "mov", "al, 1"),
                 (0x52A, "jmp", 0x61D), (0x617, "test", "al, al"),
                 (0x619, "je", 0x65F), (0x61B, "xor", "al, al"),
                 (0x621, "mov", "byte ptr [rbx], al"),
                 (0x658, "xor", "bl, bl"), (0x65A, "jmp", 0x747),
                 (0x724, "call", "0xdbfe40"), (0x734, "je", 0x73E), (0x73E, "mov", "byte ptr [rbx], r15b"),
                 (0x741, "xor", "bl, bl"), (0x743, "jmp", 0x747), (0x745, "mov", "bl, 1"),
                 (0x767, "movzx", "eax, bl"), (0x788, "ret", "")),
        still_open=0x745,
        literal_guards=(0x28, 0x2F, 0x41, 0x48, 0x53, 0x529, 0x61C, 0x622, 0x659, 0x740, 0x742, 0x746, 0x769),
        publish="qword ptr [rip + 0x1ca04cb], rax", clear="qword ptr [rip + 0x1c9ffa8], r12", scope_end="0xa46630"),
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": dict(  # client 27093864 (27063612's code; ConfirmCaller1 passes the player-text escape flag)
        renderer=0xB990A0, frame=0xBDC3D0, renderer_size=0x789, ui_app=0x287B4C8, window_name=0x1DC8980,
        callers=[(0xB407E0, 0xB409D0), (0xB5C490, 0xB5E34F), (0xC2A640, 0xC2B61C), (0xC6EAB0, 0xC706A2),
                 (0xC6EAB0, 0xC708FA), (0xC8F9E0, 0xC90F61), (0xC91040, 0xC91ECF)],
        offsets={"Renderer": 0, "Window": 0x30, "Zero": 0x142, "Title": 0x216, "Body": 0x29C,
                 "YesText": 0x42D, "Yes": 0x51F, "NoText": 0x52F, "No": 0x612,
                 "Answer": 0x621, "SelectedReturn": 0x658, "Return": 0x724},
        frame_rbp=-0x788, fifth=(0x52F, 0x7B0),
        texts=((0x216, "movups", "xmm0, xmmword ptr [r14]"), (0x224, "movsd", "xmm1, qword ptr [r14 + 0x10]"),
               (0x29C, "movsd", "xmm1, qword ptr [rsi + 0x10]"), (0x2D0, "movups", "xmm0, xmmword ptr [rsi]"),
               (0x42D, "movsd", "xmm1, qword ptr [rdi + 0x10]"), (0x461, "movups", "xmm0, xmmword ptr [rdi]"),
               (0x557, "movsd", "xmm1, qword ptr [rax + 0x10]"), (0x55C, "movups", "xmm0, xmmword ptr [rax]")),
        text_calls=((0x243, 0xB241B0), (0x2E6, 0xB241B0), (0x51F, 0xB75910), (0x612, 0xB75910)),
        window_lea="rax, [rip + 0x122f8a9]", window_len=(0x49, "qword ptr [rbp - 0x18], 0xb"), window_call="0xa46040",
        answers=((0x142, "xor", "r15d, r15d"), (0x524, "test", "al, al"),
                 (0x526, "je", 0x52F), (0x528, "mov", "al, 1"),
                 (0x52A, "jmp", 0x61D), (0x617, "test", "al, al"),
                 (0x619, "je", 0x65F), (0x61B, "xor", "al, al"),
                 (0x621, "mov", "byte ptr [rbx], al"),
                 (0x658, "xor", "bl, bl"), (0x65A, "jmp", 0x747),
                 (0x724, "call", "0xdc04d0"), (0x734, "je", 0x73E), (0x73E, "mov", "byte ptr [rbx], r15b"),
                 (0x741, "xor", "bl, bl"), (0x743, "jmp", 0x747), (0x745, "mov", "bl, 1"),
                 (0x767, "movzx", "eax, bl"), (0x788, "ret", "")),
        still_open=0x745,
        literal_guards=(0x28, 0x2F, 0x41, 0x48, 0x53, 0x529, 0x61C, 0x622, 0x659, 0x740, 0x742, 0x746, 0x769),
        publish="qword ptr [rip + 0x1c9ef6b], rax", clear="qword ptr [rip + 0x1c9ea48], r12", scope_end="0xa46b80"),
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": dict(  # client 27234833 (27093864's code moved)
        renderer=0xB99310, frame=0xBDC650, renderer_size=0x789, ui_app=0x287C4C8, window_name=0x1DC9DB0,
        callers=[(0xB40A50, 0xB40C40), (0xB5C700, 0xB5E5BF), (0xC2A8C0, 0xC2B89C), (0xC6ED30, 0xC70922),
                 (0xC6ED30, 0xC70B7A), (0xC8FC60, 0xC911E1), (0xC912C0, 0xC9214F)],
        offsets={"Renderer": 0, "Window": 0x30, "Zero": 0x142, "Title": 0x216, "Body": 0x29C,
                 "YesText": 0x42D, "Yes": 0x51F, "NoText": 0x52F, "No": 0x612,
                 "Answer": 0x621, "SelectedReturn": 0x658, "Return": 0x724},
        frame_rbp=-0x788, fifth=(0x52F, 0x7B0),
        texts=((0x216, "movups", "xmm0, xmmword ptr [r14]"), (0x224, "movsd", "xmm1, qword ptr [r14 + 0x10]"),
               (0x29C, "movsd", "xmm1, qword ptr [rsi + 0x10]"), (0x2D0, "movups", "xmm0, xmmword ptr [rsi]"),
               (0x42D, "movsd", "xmm1, qword ptr [rdi + 0x10]"), (0x461, "movups", "xmm0, xmmword ptr [rdi]"),
               (0x557, "movsd", "xmm1, qword ptr [rax + 0x10]"), (0x55C, "movups", "xmm0, xmmword ptr [rax]")),
        text_calls=((0x243, 0xB24420), (0x2E6, 0xB24420), (0x51F, 0xB75B80), (0x612, 0xB75B80)),
        window_lea="rax, [rip + 0x1230a69]", window_len=(0x49, "qword ptr [rbp - 0x18], 0xb"), window_call="0xa462b0",
        answers=((0x142, "xor", "r15d, r15d"), (0x524, "test", "al, al"),
                 (0x526, "je", 0x52F), (0x528, "mov", "al, 1"),
                 (0x52A, "jmp", 0x61D), (0x617, "test", "al, al"),
                 (0x619, "je", 0x65F), (0x61B, "xor", "al, al"),
                 (0x621, "mov", "byte ptr [rbx], al"),
                 (0x658, "xor", "bl, bl"), (0x65A, "jmp", 0x747),
                 (0x724, "call", "0xdc0750"), (0x734, "je", 0x73E), (0x73E, "mov", "byte ptr [rbx], r15b"),
                 (0x741, "xor", "bl, bl"), (0x743, "jmp", 0x747), (0x745, "mov", "bl, 1"),
                 (0x767, "movzx", "eax, bl"), (0x788, "ret", "")),
        still_open=0x745,
        literal_guards=(0x28, 0x2F, 0x41, 0x48, 0x53, 0x529, 0x61C, 0x622, 0x659, 0x740, 0x742, 0x746, 0x769),
        publish="qword ptr [rip + 0x1c9fceb], rax", clear="qword ptr [rip + 0x1c9f7c8], r12", scope_end="0xa46df0"),
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": dict(  # client 27410447 (27234833's code moved)
        renderer=0xB993E0, frame=0xBDC720, renderer_size=0x789, ui_app=0x287C4D8, window_name=0x1DC9E30,
        callers=[(0xB40B20, 0xB40D10), (0xB5C7D0, 0xB5E68F), (0xC2A990, 0xC2B96C), (0xC6EE00, 0xC709F2),
                 (0xC6EE00, 0xC70C4A), (0xC8FD30, 0xC912B1), (0xC91390, 0xC9221F)],
        offsets={"Renderer": 0, "Window": 0x30, "Zero": 0x142, "Title": 0x216, "Body": 0x29C,
                 "YesText": 0x42D, "Yes": 0x51F, "NoText": 0x52F, "No": 0x612,
                 "Answer": 0x621, "SelectedReturn": 0x658, "Return": 0x724},
        frame_rbp=-0x788, fifth=(0x52F, 0x7B0),
        texts=((0x216, "movups", "xmm0, xmmword ptr [r14]"), (0x224, "movsd", "xmm1, qword ptr [r14 + 0x10]"),
               (0x29C, "movsd", "xmm1, qword ptr [rsi + 0x10]"), (0x2D0, "movups", "xmm0, xmmword ptr [rsi]"),
               (0x42D, "movsd", "xmm1, qword ptr [rdi + 0x10]"), (0x461, "movups", "xmm0, xmmword ptr [rdi]"),
               (0x557, "movsd", "xmm1, qword ptr [rax + 0x10]"), (0x55C, "movups", "xmm0, xmmword ptr [rax]")),
        text_calls=((0x243, 0xB244F0), (0x2E6, 0xB244F0), (0x51F, 0xB75C50), (0x612, 0xB75C50)),
        window_lea="rax, [rip + 0x1230a19]", window_len=(0x49, "qword ptr [rbp - 0x18], 0xb"), window_call="0xa46380",
        answers=((0x142, "xor", "r15d, r15d"), (0x524, "test", "al, al"),
                 (0x526, "je", 0x52F), (0x528, "mov", "al, 1"),
                 (0x52A, "jmp", 0x61D), (0x617, "test", "al, al"),
                 (0x619, "je", 0x65F), (0x61B, "xor", "al, al"),
                 (0x621, "mov", "byte ptr [rbx], al"),
                 (0x658, "xor", "bl, bl"), (0x65A, "jmp", 0x747),
                 (0x724, "call", "0xdc0820"), (0x734, "je", 0x73E), (0x73E, "mov", "byte ptr [rbx], r15b"),
                 (0x741, "xor", "bl, bl"), (0x743, "jmp", 0x747), (0x745, "mov", "bl, 1"),
                 (0x767, "movzx", "eax, bl"), (0x788, "ret", "")),
        still_open=0x745,
        literal_guards=(0x28, 0x2F, 0x41, 0x48, 0x53, 0x529, 0x61C, 0x622, 0x659, 0x740, 0x742, 0x746, 0x769),
        publish="qword ptr [rip + 0x1c9fc2b], rax", clear="qword ptr [rip + 0x1c9f708], r12", scope_end="0xa46ec0"),
}
SHA = RENDERER = FRAME = None
CALLERS, OFFSETS, NAMES, X = [], {}, {}, {}


def select(sha):
    """The client build's places: module globals for the checks below."""
    global SHA, RENDERER, FRAME, CALLERS, OFFSETS, NAMES, X
    X = BUILDS[sha]
    SHA, RENDERER, FRAME = sha, X["renderer"], X["frame"]
    CALLERS, OFFSETS = X["callers"], X["offsets"]
    NAMES = {"ui/Confirm" + name: RENDERER + offset for name, offset in OFFSETS.items()}
    NAMES.update({"ui/ConfirmFrame": FRAME, "ui/ConfirmFrameZero": FRAME + 0x6F,
                  "ui/ConfirmFramePublish": FRAME + 0x186,
                  "ui/ConfirmFrameInsert": FRAME + 0x69B, "ui/ConfirmFrameClear": FRAME + 0x6A9,
                  "ui/ConfirmUiApp": X["ui_app"], "ui/ConfirmWindowName": X["window_name"]})
    seen = set()
    for entry, site in CALLERS:  # caller n's first call is ui/ConfirmCall<n>
        number = len(seen | {entry}) if entry not in seen else None
        seen.add(entry)
        if number:
            NAMES[f"ui/ConfirmCaller{number}"] = entry
            NAMES[f"ui/ConfirmCall{number}"] = site


def changed(image, edits):
    # Resolver.scan reads img, not text. Keep the PE layout and all changes in memory.
    raw = bytearray(image.img)
    for at, data in edits:
        raw[at:at + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def qualified(image, doc, sha):
    # The builds the dialog's contract was checked on (the qualification's list; at run time a build qualifies by its
    # verified build record, which is written only for a checked build): a pattern match alone never qualifies.
    gate = doc.get("features", {}).get(FEATURE, {}).get("qualification", {})
    return gate.get("side") == "client" and sha in {b.get("exe_sha256") for b in gate.get("builds", [])} and bool(
        Resolver(image, doc).run()[2].get(FEATURE))


def cases(client, server):
    class ConfirmSigdbTest(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image, cls.server = Image(client), Image(server)
            cls.tree = Tree(ROOT / "sigdb" / "symbols" / "client.json")
            cls.server_tree = Tree(ROOT / "sigdb" / "symbols" / "server.json")
            cls.doc = {
                "symbols": {n: d for n, d in cls.tree.doc["symbols"].items() if n in NAMES},
                "features": {n: d for n, d in cls.tree.doc["features"].items() if n == FEATURE},
                # An unrelated capability must survive every refusal fixture.
                "constants": {"fixture/unrelated": {"value": 1}},
            }
            cls.doc["features"]["fixture.unrelated"] = {"constants": ["fixture/unrelated"]}
            cls.symbols, _, cls.features = Resolver(cls.image, cls.doc).run()
            cls.decoder = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.decoder.detail = True
            cls.ins = {i.address - RENDERER: i for i in cls.decoder.disasm(
                cls.image.img[RENDERER:RENDERER + X["renderer_size"]], RENDERER)}

        def strategy(self, name):
            """The strategy that resolves `name` on this build (one strategy per build shape)."""
            for spec in self.doc["symbols"][name]["find"]:
                lo, hi = self.image.text_va, self.image.text_va + len(self.image.text)
                if "scope" in spec:
                    lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                    hi = min(hi, lo + spec["scope"]["size"])
                if Resolver(self.image, {}).scan(parse(spec["pattern"])[0], lo, hi) == \
                        [self.symbols[name]["rva"] - spec.get("offset", 0)]:
                    return spec
            self.fail(f"no strategy of {name} resolves here")

        def require_resolution(self):
            if not self.features.get(FEATURE):
                self.skipTest("confirmation signature resolution is checked separately")

        def instruction(self, offset, mnemonic, operands):
            self.assertIn(offset, self.ins)
            i = self.ins[offset]
            self.assertEqual((i.mnemonic, i.op_str), (mnemonic, operands))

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

        def test_pinned_images(self):
            for path, sha in ((client, SHA), (server, SERVER_SHA)):
                with path.open("rb") as stream:
                    self.assertEqual(hashlib.file_digest(stream, "sha256").hexdigest(), sha)
            self.assertFalse(self.tree.problems, self.tree.problems)
            self.assertFalse(self.server_tree.problems, self.server_tree.problems)

        def test_client_resolution_is_unique_and_function_scoped(self):
            self.assertEqual(set(self.doc["symbols"]), set(NAMES) - {"ui/ConfirmUiApp", "ui/ConfirmWindowName"})
            self.assertEqual(set(self.doc["features"].get(FEATURE, {}).get("symbols", [])), set(NAMES))
            for name, want in NAMES.items():
                with self.subTest(symbol=name):
                    result = self.symbols.get(name, {})
                    self.assertTrue(result.get("ok"), f"{name}: {result or 'definition missing'}")
                    self.assertEqual(result["rva"], want)
                    for spec in self.doc["symbols"].get(name, {}).get("find", []):
                        lo, hi = self.image.text_va, self.image.text_va + len(self.image.text)
                        if "scope" in spec:
                            lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                            hi = min(hi, lo + spec["scope"]["size"])
                        else:
                            self.assertIn(name, ["ui/ConfirmRenderer", "ui/ConfirmFrame"] +
                                          [f"ui/ConfirmCaller{n}" for n in range(1, 7)])
                        # one strategy per build shape: the other build's strategies match nothing here
                        if Resolver(self.image, {}).scan(parse(spec["pattern"])[0], lo, hi) == []:
                            continue
                        self.assertEqual(Resolver(self.image, {}).scan(parse(spec["pattern"])[0], lo, hi),
                                         [want - spec.get("offset", 0)])
            self.assertTrue(self.features.get(FEATURE), "ui.confirm is missing or unavailable")
            print("RESOLVED client: " + ", ".join(f"{n}={a:#x}" for n, a in NAMES.items()), flush=True)

        def test_measured_build_qualification(self):
            gate = self.doc["features"].get(FEATURE, {}).get("qualification", {})
            self.assertEqual(gate.get("side"), "client")
            build = {b.get("exe_sha256"): b for b in gate.get("builds", [])}.get(SHA, {})
            self.assertEqual(build.get("level"), "static")
            self.assertTrue(qualified(self.image, self.doc, SHA))
            # Identical code patterns do not qualify an unmeasured PE (even a non-code change).
            self.assertFalse(qualified(self.image, self.doc, "0" * 64))
            self.assertFalse(qualified(self.image, self.doc, SERVER_SHA))
            # A PE overlay change leaves the mapped code/signatures intact, but must lose qualification.
            raw = client.read_bytes()
            overlay_sha = hashlib.sha256(raw + b"\x00").hexdigest()
            self.assertFalse(qualified(self.image, self.doc, overlay_sha))
            # The name is data, not .text: signatures alone cannot reject a changed window string.
            renamed = changed(self.image, [(NAMES["ui/ConfirmWindowName"], b"destructivx\x00")])
            renamed_raw = raw.replace(b"destructive\x00", b"destructivx\x00")
            self.assertNotEqual(renamed_raw, raw)
            self.assertTrue(Resolver(renamed, self.doc).run()[2].get(FEATURE))
            self.assertFalse(qualified(renamed, self.doc, hashlib.sha256(renamed_raw).hexdigest()))

        def test_only_map_open_shares_the_confirm_frame_and_ui_app(self):
            self.assertIn(FEATURE, self.tree.doc["features"])
            for name, definition in self.tree.doc["features"].items():
                if name != FEATURE:
                    with self.subTest(feature=name):
                        shared = set(definition.get("symbols", [])) & set(NAMES)
                        # map.open shares the frame insertion point and UI app, never a confirmation-window anchor.
                        self.assertEqual(shared, {"ui/ConfirmFrameInsert", "ui/ConfirmUiApp"} if name == "map.open" else set())

        def test_zero_server_resolution(self):
            self.assertNotIn(FEATURE, self.server_tree.doc["features"])
            self.assertFalse(set(NAMES) & set(self.server_tree.doc["symbols"]))
            symbols, _, features = Resolver(self.server, self.doc).run()
            self.assertFalse([n for n, r in symbols.items() if r.get("ok")], symbols)
            self.assertFalse(features.get(FEATURE))
            self.assertFalse(qualified(self.server, self.doc, SERVER_SHA))
            self.assertTrue(features["fixture.unrelated"])

        def test_five_borrowed_text_argument_contract(self):
            for offset, dest, source in ((0x26, "rdi", "r9"), (0x2D, "rsi", "r8"),
                                         (0x3F, "r14", "rdx"), (0x46, "rbx", "rcx")):
                self.instruction(offset, "mov", f"{dest}, {source}")
            self.instruction(0x14, "lea", f"rbp, [rax - {-X['frame_rbp']:#x}]")
            at, disp = X["fifth"]
            self.instruction(at, "mov", f"rax, qword ptr [rbp + {disp:#x}]")
            self.assertEqual(X["frame_rbp"] + disp, 0x28, "fifth Win64 argument is entry rsp+0x28")
            for offset, mnemonic, operands in X["texts"]:
                self.instruction(offset, mnemonic, operands)
            for offset, target in X["text_calls"]:
                self.instruction(offset, "call", hex(target))

        def test_destructive_window_and_layer(self):
            self.instruction(0x30, "lea", X["window_lea"])
            name = self.ins[0x30].address + self.ins[0x30].size + self.ins[0x30].operands[1].mem.disp
            self.assertEqual(name, NAMES["ui/ConfirmWindowName"])
            self.assertEqual(self.image.img[name:name + 12], b"destructive\0")
            self.instruction(X["window_len"][0], "mov", X["window_len"][1])
            self.instruction(0x51, "mov", "r9d, 0x1c")
            self.instruction(0x6D, "call", X["window_call"])

        def test_answer_and_finished_pending_returns(self):
            for offset, mnemonic, operands in X["answers"]:
                if mnemonic in ("je", "jmp"):
                    operands = hex(RENDERER + operands)
                self.instruction(offset, mnemonic, operands)
            self.assertEqual(sum(i.size for i in self.ins.values()), X["renderer_size"])
            # r15 remains zero through the cancellation stores (calls preserve it on Win64).
            writes = [i for off, i in self.ins.items() if off < X["still_open"] and
                      any(i.reg_name(r).startswith("r15") for r in i.regs_access()[1])]
            self.assertEqual([(i.mnemonic, i.op_str) for i in writes], [("xor", "r15d, r15d")])

        def test_in_frame_candidate_bracketed_by_uiapp(self):
            ins = {i.address - FRAME: i for i in self.decoder.disasm(self.image.img[FRAME:FRAME + 0x6D0], FRAME)}
            for offset, mnemonic, operands in (
                (0x181, "lea", "rax, [rsp + 0x60]"),
                (0x186, "mov", X["publish"]),
                (0x69B, "lea", "rcx, [rbp + 0xb0]"), (0x6A2, "call", X["scope_end"]),
                (0x6A9, "mov", X["clear"]),
            ):
                self.assertIn(offset, ins)
                self.assertEqual((ins[offset].mnemonic, ins[offset].op_str), (mnemonic, operands))
            for offset in (0x186, 0x6A9):
                i = ins[offset]
                self.assertEqual(i.address + i.size + i.operands[0].mem.disp, NAMES["ui/ConfirmUiApp"])
            zeros = [i for i in ins.values() if i.mnemonic == "xor" and i.op_str == "r12d, r12d"]
            self.assertEqual(len(zeros), 1)
            self.assertLess(zeros[0].address, FRAME + 0x186)

        def test_every_direct_vanilla_call(self):
            raw, lo = self.image.img, self.image.text_va
            hi = lo + len(self.image.text)
            hits = [at for at in range(lo, hi - 4) if raw[at] == 0xE8 and
                    at + 5 + struct.unpack_from("<i", raw, at + 1)[0] == RENDERER]
            self.assertEqual(hits, [site for _, site in CALLERS])
            # Decode from each real parent function, not from arbitrary E8 bytes or chained unwind chunks.
            for root, site in CALLERS:
                code = {i.address: i for i in self.decoder.disasm(raw[root:site + 5], root)}
                self.assertIn(site, code)
                self.assertEqual((code[site].mnemonic, code[site].op_str), ("call", hex(RENDERER)))
            self.assertEqual(CALLERS[-1][1] - CALLERS[-1][0], 0xE8F)

        def test_missing_or_mutated_anchor_refuses_only_confirmation(self):
            self.require_resolution()
            for name, definition in self.doc["symbols"].items():
                spec = self.strategy(name)
                at = self.symbols[name]["rva"] - spec.get("offset", 0)
                with self.subTest(symbol=name):
                    self.assert_refused([(at, bytes([self.image.img[at] ^ 1]))], name, "0 matches")
            # Answer values, layer, argument registers, common store and return values are literal guards.
            for offset in X["literal_guards"]:
                with self.subTest(renderer_offset=hex(offset)):
                    at = RENDERER + offset
                    self.assert_refused([(at, bytes([self.image.img[at] ^ 1]))])
            for _, at in CALLERS:
                if at not in NAMES.values():
                    continue  # a second call of a caller: listed, not anchored (counted at the renderer's entry)
                with self.subTest(call_target=hex(at)):
                    self.assert_refused([(at + 1, bytes([self.image.img[at + 1] ^ 1]))])

        def test_publish_clear_capture_disagreement_refuses_confirmation(self):
            self.require_resolution()
            # Publish and clear must refer to the same UiApp global, not merely each match once.
            at = FRAME + 0x6AC
            self.assert_refused([(at, bytes([self.image.img[at] ^ 1]))],
                                "ui/ConfirmUiApp", "captures disagree")

        def test_ambiguous_anchors_and_out_of_function_decoys(self):
            self.require_resolution()
            for name, definition in self.doc["symbols"].items():
                spec = self.strategy(name)
                size = parse(spec["pattern"])[2]
                at = self.symbols[name]["rva"] - spec.get("offset", 0)
                raw = self.image.img[at:at + size]
                outside = self.image.text_va + len(self.image.text) - size
                with self.subTest(symbol=name):
                    if "scope" not in spec:
                        self.assert_refused([(outside, raw)], name, "2+ matches")
                        continue
                    symbols, _, features = Resolver(changed(self.image, [(outside, raw)]), self.doc).run()
                    self.assertTrue(features[FEATURE], "out-of-function decoy must not compete")
                    self.assertEqual(symbols[name]["rva"], self.symbols[name]["rva"])
                    scope = self.symbols[spec["scope"]["symbol"]]["rva"]
                    inside = scope + 0x80
                    self.assertLess(inside + size, scope + spec["scope"]["size"])
                    self.assertTrue(inside + size <= at or at + size <= inside)
                    self.assert_refused([(inside, raw)], name, "2+ matches")
                    self.assert_refused([(outside, raw), (at, b"\x90")], name, "0 matches")

        def branch_targets(self, lo, hi):
            """Direct jump/call targets of the instructions decoded linearly from lo to hi."""
            out = set()
            for i in self.decoder.disasm(self.image.img[lo:hi], lo):
                if (i.mnemonic.startswith("j") or i.mnemonic == "call") and i.operands and \
                        i.operands[0].type == X86_OP_IMM:
                    out.add(i.operands[0].imm)
            return out

        def assert_relocatable(self, at, length):
            """Whole instructions cover [at, at + length) exactly at a boundary, none rip-relative or a branch/call
            except a direct call (relocated by kiln.hooks); returns the covered instructions."""
            covered, end = [], at
            for i in self.decoder.disasm(self.image.img[at:at + 32], at):
                if end >= at + length:
                    break
                covered.append(i)
                end = i.address + i.size
                rip = any(op.type == X86_OP_MEM and op.mem.base == X86_REG_RIP for op in i.operands)
                self.assertFalse(rip, f"{i.address:#x} {i.mnemonic} {i.op_str} is rip-relative")
                self.assertFalse(i.mnemonic.startswith("j") or i.mnemonic in ("ret", "loop", "int3"),
                                 f"{i.address:#x} {i.mnemonic} under the jump")
            return covered, end

        def test_step2_hook_sites(self):
            self.require_resolution()
            # The renderer's entry: a raw hook. Its 5- and 14-byte jumps cover whole stack-saving instructions only.
            five, end5 = self.assert_relocatable(RENDERER, 5)
            fourteen, end14 = self.assert_relocatable(RENDERER, 14)
            self.assertEqual([i.mnemonic for i in fourteen], ["mov"] * 4)
            self.assertEqual((end5 - RENDERER, end14 - RENDERER), (7, 15))
            self.assertFalse(any(i.mnemonic == "call" for i in fourteen))
            inside = {t for t in self.branch_targets(RENDERER, RENDERER + X["renderer_size"]) if RENDERER < t < RENDERER + 15}
            self.assertFalse(inside, "a branch of the renderer lands inside its entry's jump")
            # The insertion point: a mid hook at GameUiFrame+0x69b. A 5-byte jump covers the lea alone; a 14-byte jump
            # ends exactly at +0x6a9 (lea, the outer scope's end call, xor ecx, ecx) and the UiApp clear is untouched.
            insert = NAMES["ui/ConfirmFrameInsert"]
            five, end5 = self.assert_relocatable(insert, 5)
            fourteen, end14 = self.assert_relocatable(insert, 14)
            self.assertEqual([(i.mnemonic, i.op_str) for i in five], [("lea", "rcx, [rbp + 0xb0]")])
            self.assertEqual([(i.mnemonic, i.op_str) for i in fourteen],
                             [("lea", "rcx, [rbp + 0xb0]"), ("call", X["scope_end"]), ("xor", "ecx, ecx")])
            self.assertEqual((end5 - insert, end14 - insert), (7, 14))
            self.assertEqual(end14, NAMES["ui/ConfirmFrameClear"])
            # No direct branch of GameUiFrame, and none of its one jump table's seven targets, lands inside the jump.
            body = self.branch_targets(FRAME, FRAME + 0x720)
            table = FRAME + 0x724
            self.assertEqual(self.image.img[FRAME + 0x4D2:FRAME + 0x4D5], bytes.fromhex("83f806"))  # cmp eax, 6; ja
            body |= {struct.unpack_from("<I", self.image.img, table + 4 * k)[0] for k in range(7)}
            self.assertFalse({t for t in body if insert < t < insert + 14}, "a branch lands inside the insertion jump")
            # Every path that published UiApp and returns reaches the insertion point: the one jump past it from
            # after the publish goes to the game's fatal assertion (+0x6f9: a call, then int3; it never comes back).
            past = {i.operands[0].imm for i in self.decoder.disasm(self.image.img[FRAME + 0x186:insert], FRAME + 0x186)
                    if (i.mnemonic.startswith("j") and i.operands and i.operands[0].type == X86_OP_IMM and
                        i.operands[0].imm > insert)}
            self.assertEqual(past, {FRAME + 0x6F9})
            fatal = list(self.decoder.disasm(self.image.img[FRAME + 0x6F9:FRAME + 0x721], FRAME + 0x6F9))
            self.assertEqual([i.mnemonic for i in fatal][-2:], ["call", "int3"])
            self.assertFalse([i for i in fatal[:-1] if i.mnemonic.startswith("j") or i.mnemonic == "ret"])

        def test_step2_adapter_gate_and_sites(self):
            source = (ROOT / "native/core/src/services/ui_native_confirm.cpp").read_text(encoding="utf-8")
            # No build list in the adapter: it asks the build's verified record (env().build_verified); the
            # builds checked here are the qualification's list.
            self.assertFalse(re.findall(r'"[0-9a-f]{64}"', source))
            self.assertIn("env().build_verified()", source)
            gate = {b["exe_sha256"] for b in self.doc["features"][FEATURE]["qualification"]["builds"]}
            self.assertEqual(gate, set(BUILDS))
            named = set(re.findall(r'"(ui/[A-Za-z0-9]+)"', source))
            self.assertEqual(named, {"ui/ConfirmRenderer", "ui/ConfirmFrameInsert", "ui/ConfirmUiApp"})
            self.assertTrue(named <= set(self.doc["features"][FEATURE]["symbols"]))
            self.assertIn('"ui.confirm/ConfirmRenderer"', source)
            self.assertIn('"ui.confirm/GameUiFrameInsert"', source)
            # The public header carries no game address or offset.
            header = (ROOT / "native/core/abi/services/kiln_ui_confirm.h").read_text(encoding="utf-8")
            self.assertFalse(re.findall(r"0x[0-9a-fA-F]{4,}", header))

    return ConfirmSigdbTest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    args = parser.parse_args()
    with args.client.open("rb") as stream:
        sha = hashlib.file_digest(stream, "sha256").hexdigest()
    if sha not in BUILDS:
        print(f"{args.client}: not a client build these checks were made for", file=sys.stderr)
        return 2
    select(sha)
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(cases(args.client, args.server))
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
