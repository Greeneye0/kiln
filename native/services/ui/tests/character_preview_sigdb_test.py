#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static qualification of kiln.preview's engine sites, per client build; never launch or modify either executable.

python3 -I native/services/ui/tests/character_preview_sigdb_test.py --client <client.exe> --server <server.exe>
The client is one of the measured builds (BUILDS: 26430625, 27054636, 27063612, 27093864, 27234833, 27410447), the server any dedicated server copy (SERVERS).
Every address, offset and instruction below was measured on that client build; the feature's sigdb qualification names
exactly these builds and the values measured on each (test_measured_build_qualification), which is what kiln.preview
installs on (KilnApi.feature("qualified/ui.character_preview_backend")).
Requires Capstone. Mutations replace an in-memory PE image only. GUID-data mutations are checked by the static data
assertions, not by pretending that sigdb's .text scanner reads .rdata. Calls are decoded, never executed.
"""
import argparse
import copy
import hashlib
import json
import re
from pathlib import Path
import struct
import sys
import unittest
import uuid

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from capstone import CS_ARCH_X86, CS_MODE_64, CS_AC_WRITE, Cs  # noqa: E402
from capstone.x86_const import X86_OP_IMM, X86_OP_MEM  # noqa: E402
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402
sys.path.insert(0, str(ROOT / "native/services/world/tests"))
import entity_lifetime_sigdb_test as lifetime  # noqa: E402

FEATURE = "ui.character_preview_backend"
# Layout offsets client 27054636 moved (fields of G38UiPlayData +8, the client +0x3610, the UI bundle +0x5a0, the
# application +0x640, the backend +0x18, its Vulkan state +0x68) that the guards capture at one instruction only: no
# longer one fixed number (it would refuse the other build), so a changed byte there is followed, not refused. Every
# other captured layout value is fixed or captured at two places, and a changed byte turns the feature off.
FOLLOWED = {"preview/client.time", "preview/client.time_prev", "preview/bundle.full", "preview/play.hair_color",
            "preview/play.beard_color", "preview/app.options", "preview/backend.vulkan", "preview/vulkan.dispatch",
            "preview/vulkan.device"}
# kiln#430: the renderer scene's view (+0xa0 on 26430625, +0xa8 since), read by the one call of SceneRender
FOLLOWED |= {"preview/scene.view"}
# since 0.2.0-dev.32.16: the stock factory call's and target description's frame slots (Kiln lays its copies out from
# them; character_preview_backend.h refuses one that does not fit, ui_layouts_sigdb_test.py checks the values). Each is
# read from one store, so the resolver follows its byte; preview/target.desc has two captures that must agree.
FOLLOWED |= {f"preview/factory.{n}" for n in ("config", "resources", "renderer", "shared", "color_helper", "size", "flag",
                                              "result", "status", "made")}
FOLLOWED |= {f"preview/target.{n}" for n in ("width", "height", "depth", "flags_at", "kind", "format", "usage_at",
                                             "zero_q0", "zero_q1", "zero_d", "zero_b0", "zero_b1")}
PREFIX = "preview/"
CLIENT_26430625 = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77"
CLIENT_27054636 = "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c"
CLIENT_27063612 = "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d"
CLIENT_27093864 = "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33"
CLIENT_27234833 = "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6"
CLIENT_27410447 = "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478"
# Only used to show that no client definition resolves on a server: any of these dedicated server copies.
SERVERS = {"f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2": 26430253,
           "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": 27054986,
           "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956": 27094742,
           "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": 27235125,
           "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": 27410843}
# ---- client 26430625 (5d9ef2f1): the tables below; another build's differences are in BUILDS (after the tables). ----
ENTRIES = {
    "Factory": 0x241CC0, "Destroy": 0x242440, "Update": 0x243ED0, "Render": 0x243100,
    "EquipmentSelection": 0x384420, "AppearancePrefix": 0x12210C0,
    "ImageAllocate": 0x102CC50, "ImageRelease": 0x102ED30,
    "RenderGraphOwner": 0x907C20, "ImageFormat": 0x904920,
    "RecordFrame": 0x861990, "RecordHook": 0x861F7F, "FrameFinalize": 0x10A310, "LocalProducer": 0x388E60,
    "StockTarget": 0x858710, "Description": 0xBACD80, "ViewConfig": 0xB70E60, "PredicateResult": 0x388EF7,
    # step 2c: the stock factory config's source, the client teardown guard, the RecordFrame hooks' sites
    "ClientCreate": 0x84BD50, "ClientTeardown": 0x84E300, "TeardownHook": 0x84E7E6,
    # step 3: the Vulkan backend's texture creation (pinned through the vtable thunk right before it) and the backend's
    # constructor (its vtable)
    "VulkanCreateTexture": 0xFE4520, "VulkanBackendInit": 0xFC3730,
    # kiln#167: GameUiFrame persists GameUiData* ([slot+0]=owner -> directory, [slot+8]=FbUiBundle*) outside UI frames
    "UiFrame": 0xBD0F90, "UiSlotHook": 0xBD0F90 + 0x47,
    # RendererInit sizes renderScenePool, maxRenderScenes and VfxCreateSystem from config+0x64 (stock 2, clamped to +0x68 = 32)
    "RendererInit": 0x101EA0,
}
CAPTURED = {
    "SelectionTarget": 0x384420, "DegreesToRadians": 0x13D6498, "UiContext": 0x283F4A8,
    "AnimationGuidText": 0x1D8BB98, "HashGuidText": 0x1D8BBC0,
    "Gender0Guid": 0x1D8AB20, "Gender1Guid": 0x1D8AB10,
    # step 2c: the .rdata qword the stock factory config's +0x20 loads, the stock publication's two image accessors,
    # Render's inner render and its engine-format accessor
    "FactorySize": 0x1D68788, "ImagePending": 0x1031520, "ImageSize": 0x1030C60, "InnerRender": 0xF6870,
    "ImageFormatOf": 0x1030B00,
    # kiln#430: InnerRender's one draw call, on the scene's view
    "SceneRender": 0x12C3B0,
    # step 3: the engine image's backing texture (graphics::createTextureWithMemory), the backend's createTexture
    # dispatch, the engine-to-Vulkan format converter, the Vulkan backend's vtable (.rdata)
    "TextureCreate": 0xFE50E0, "BackendCreateTexture": 0xFE4B50, "VkFormatOf": 0xFF7E50, "VulkanBackendVtable": 0x1DC6CF0,
}
# Read by the static assertions only, never by sigdb: the reference resolver, the backend's factory, the device
# function loader, createTexture's vtable thunk and the graphics device's texture destroy.
STATIC_ONLY = {"TextureOf": 0x10308E0, "VulkanBackendCreate": 0xFE5F50, "DeviceFunctions": 0xFFA2D0,
               "CreateTextureThunk": 0xFE4510, "TextureDestroy": 0xFEBE20}
GUIDS = {
    "AnimationGuidText": "d86c7efa-d930-40d3-b1df-348406c20af4",
    "HashGuidText": "001b080f-0069-419c-b981-5ca01ffcb1d1",
    "Gender0Guid": "853bc4c5-c554-4416-b5b9-122aed6659c6",
    "Gender1Guid": "67954a2b-7377-4add-b367-46ea8a4f17ce",
}
# Offset -> exact decoded instruction. These are independent of patterns generated from the executable.
INSTRUCTIONS = {
    "Factory": {0x2A: ("mov", "r15, rdx"), 0x2D: ("mov", "rdi, r8"), 0x35: ("mov", "r12, rcx"),
                0x3B: ("mov", "edx, 0x510"), 0x40: ("mov", "r8d, 8"), 0x49: ("call", "qword ptr [rax + 8]"),
                0x15A: ("mov", "rax, qword ptr [rdi]"), 0x161: ("mov", "rax, qword ptr [rdi + 0x10]"),
                0x169: ("mov", "rax, qword ptr [rdi + 0x18]"), 0x2F3: ("cmp", "byte ptr [rdi + 0x28], 0"),
                0x329: ("mov", "rax, qword ptr [rdi + 0x20]"), 0x332: ("mov", "rdx, qword ptr [rdi + 8]"),
                0x4C7: ("mov", "qword ptr [r12 + 8], r14"), 0x4D3: ("mov", "byte ptr [r12], 0"),
                0x4E0: ("mov", "dword ptr [r12 + 4], ebx"), 0x4E9: ("mov", "rax, r12")},
    "Destroy": {0x1F: ("mov", "rdi, rdx"), 0x22: ("mov", "r14, rcx"),
                0x36: ("mov", "byte ptr [rsp + 0x8f0], bl"), 0x10D: ("call", "qword ptr [rax + 0x10]")},
    "Update": {0xCB: ("cmp", "byte ptr [rbx + 0x8d0], r13b")},
    "ImageAllocate": {0xD: ("mov", "r14, r8"), 0x17: ("mov", "rbp, rdx"), 0x1A: ("mov", "rsi, rcx")},
    "FrameFinalize": {0x24A: ("mov", "qword ptr [r14], 0"), 0x259: ("mov", "qword ptr [r14 + 8], 0"),
                      0x261: ("mov", "qword ptr [r14 + 0x10], 0")},
    "Render": {0x10C: ("cmp", "byte ptr [rbx + 0x8d0], r13b"),
               0x6D7: ("mov", "byte ptr [rbp - 0x4c], 7"), 0x6DB: ("mov", "qword ptr [rbp - 0x48], 0x400")},
    "EquipmentSelection": {0x110: ("lea", "r13, [r12 + r12*2]"), 0x118: ("shl", "r13, 4"),
                           0x16F: ("cmp", "ebx, 0x17")},
    "AppearancePrefix": {0x643: ("add", "qword ptr [rsp + 0x30], 0x30"),
                         0x651: ("add", "rsi, 0x58"), 0x65D: ("cmp", "r13, 0x18")},
    "RenderGraphOwner": {0: ("mov", "rax, qword ptr [rcx + 0xe30]"), 7: ("ret", "")},
    "ImageRelease": {0x22F: ("movups", "xmmword ptr [rbp], xmm0")},
    "RecordFrame": {0x8E: ("mov", "qword ptr [rbp - 0x38], rax"),
                    0x39B: ("mov", "r8d, 0x8d4"), 0x3E8: ("mov", "r8, qword ptr [rbx + 0x47d4c8]"),
                    0x3F9: ("mov", "rdx, qword ptr [rbx + 0x47d4d0]"), 0x467: ("xor", "r8d, r8d"),
                    0x5EF: ("mov", "rcx, qword ptr [rbp - 0x38]")},
    "LocalProducer": {0x8B: ("movzx", "ecx, byte ptr [rcx + 0x1cd8]"), 0x97: ("test", "al, al")},
    "StockTarget": {0xEA: ("mov", "dword ptr [rbp - 0x28], 0x1010001"),
                    0x101: ("mov", "byte ptr [rbp - 0x23], al"),
                    0x117: ("mov", "word ptr [rbp - 0x22], 0x4c")},
    "Description": {0xC4E: ("movups", "xmm0, xmmword ptr [rax + 0x8d0]"),
                    0xC72: ("movups", "xmm0, xmmword ptr [rax + 0x910]")},
    "ViewConfig": {0x21F: ("movsd", "xmm2, qword ptr [rcx + 0xd168]")},
}
CALLS = {
    "Destroy": {0x2E: 0x242570, 0x48: 0x243ED0, 0x51: 0xF5760},
    "Render": {0x6E3: 0xF6870}, "AppearancePrefix": {0x7C: 0x45ACF0},
    "RecordFrame": {0x7C: 0xFDE00, 0x44A: 0x243ED0, 0x474: 0x243100, 0x5F3: 0x10A310},
    "LocalProducer": {0x79: 0x3BB740, 0x92: 0x12219F0, 0x2C9: 0x384420, 0x2FE: 0x12210C0},
    "StockTarget": {0xF5: 0x904920, 0x11D: 0x907C20, 0x12D: 0x102CC50, 0x1D5: 0x907C20, 0x1E4: 0x102ED30},
}

# ---- step 2c (kiln#167): the instance, its two targets and the render hook. Offset -> exact decoded instruction. ----
INSTRUCTIONS_2C = {
    # The application arrives in RCX (moved to RBX at +0x20); R14 = application + 0x34428 from +0xd4 on every path to
    # RecordHook; RBX is re-pointed at +0x345/+0x3aa (branch-dependent at the exit). The client C = [[app+0x352a0]+0x1b8]
    # is ready when [C+0x188] and [C+0x47d4e0] are set; the stock preview lives at C+0x466b00; the engine clock is
    # C+0x47d4c8 (now) / +0x47d4d0 (previous). The frame context is [rbp-0x38], copied to [rbp+0x10] for Render's R9;
    # Render gets a COPY of the target reference (rsp+0x40), R8 = 0 and the options as its fifth argument.
    "RecordFrame": {0x20: ("mov", "rbx, rcx"), 0x23: ("mov", "rdi, rdx"), 0x8E: ("mov", "qword ptr [rbp - 0x38], rax"),
                    0x92: ("test", "rax, rax"), 0xD4: ("lea", "r14, [rbx + 0x34428]"),
                    0x198: ("mov", "rax, qword ptr [rbx + 0x352a0]"), 0x1A8: ("mov", "rax, qword ptr [rax + 0x1b8]"),
                    0x1B8: ("cmp", "qword ptr [rax + 0x188], 0"), 0x1C2: ("cmp", "qword ptr [rax + 0x47d4e0], 0"),
                    0x345: ("mov", "rbx, qword ptr [rbx + 0x352a0]"), 0x34C: ("mov", "rcx, qword ptr [rbx + 0x1b8]"),
                    0x38C: ("mov", "rax, qword ptr [rbp - 0x38]"), 0x397: ("mov", "qword ptr [rbp + 0x10], rax"),
                    0x3AA: ("mov", "rbx, qword ptr [rbx + 0x1b8]"), 0x3D8: ("mov", "r10, qword ptr [rbx + 0x466b00]"),
                    0x3E8: ("mov", "r8, qword ptr [rbx + 0x47d4c8]"), 0x3F9: ("mov", "rdx, qword ptr [rbx + 0x47d4d0]"),
                    0x443: ("lea", "rdx, [rbp + 0x28]"), 0x447: ("mov", "rcx, r10"),
                    0x44F: ("movups", "xmm0, xmmword ptr [rbp + 0x18]"), 0x453: ("mov", "r9, qword ptr [rbp + 0x10]"),
                    0x457: ("lea", "rax, [rbp + 0x28]"), 0x45B: ("mov", "rcx, qword ptr [rbx + 0x466b00]"),
                    0x462: ("lea", "rdx, [rsp + 0x40]"), 0x46A: ("movaps", "xmmword ptr [rsp + 0x40], xmm0"),
                    0x46F: ("mov", "qword ptr [rsp + 0x20], rax"), 0x479: ("lea", "rcx, [rbp + 0x18]"),
                    0x482: ("test", "al, al"), 0x484: ("jne", "0x140861f7f"), 0x48E: ("lea", "rcx, [rbp + 0x18]"),
                    0x49E: ("mov", "qword ptr [rbx + 0x1338], rax"),
                    # Saturating engine-time subtraction (kpreview::elapsed_time mirrors it): r8 = now, rdx = previous.
                    0x400: ("cmp", "r8, rcx"), 0x405: ("xor", "r9d, r9d"), 0x408: ("cmp", "rdx, rcx"),
                    0x40B: ("cmovne", "r9, rcx"), 0x41B: ("cmp", "r8, rax"), 0x420: ("xor", "r9d, r9d"),
                    0x423: ("cmp", "rdx, rax"), 0x426: ("cmovne", "r9, rax"), 0x42C: ("cmp", "rdx, rcx"),
                    0x431: ("mov", "r9, rax"), 0x436: ("mov", "r9, r8"), 0x439: ("sub", "r9, rdx"),
                    0x43C: ("cmp", "rdx, rax"), 0x43F: ("cmove", "r9, rcx")},
    # Update(preview RCX, options RDX, now R8, elapsed R9): the payload is copied to L = rbp+0x160; its consumers.
    "Update": {0x5: ("mov", "qword ptr [rsp + 0x20], r9"), 0x32: ("mov", "rdi, r8"), 0x35: ("mov", "rbx, rdx"),
               0x40: ("mov", "r14, rcx"), 0x9D: ("lea", "rcx, [rbp + 0x160]"), 0xA7: ("mov", "r8d, 0x8d0"),
               0xD8: ("mov", "rdx, rbx"), 0xE0: ("mov", "rbx, qword ptr [rbp + 0x9cc]"),
               0x167: ("mov", "rbx, qword ptr [rbp + 0x9dc]"), 0x235: ("mov", "rcx, qword ptr [rbp + 0x9fc]"),
               0x3C9: ("mov", "rax, qword ptr [rbp + 0x9ec]"), 0x3F1: ("cmp", "byte ptr [rbp + 0xa0c], r13b"),
               0x791: ("movzx", "r8d, byte ptr [rbp + 0xa0d]"), 0xA29: ("movss", "xmm6, dword ptr [rbp + 0xa1c]"),
               0xE23: ("mov", "edx, dword ptr [rbp + 0xa10]"), 0xE31: ("mov", "edx, dword ptr [rbp + 0xa14]"),
               0xE3B: ("mov", "rcx, qword ptr [r14 + 0x18]"), 0xE53: ("mov", "edx, dword ptr [rbp + 0xa28]"),
               0xE60: ("mov", "r9d, dword ptr [rbp + 0xa2c]"), 0x10F5: ("movss", "xmm1, dword ptr [rbp + 0x9b0]"),
               0x1169: ("movss", "xmm1, dword ptr [rbp + 0x9b4]"), 0x118B: ("movss", "xmm3, dword ptr [rbp + 0x9ac]"),
               0x11DD: ("addss", "xmm1, dword ptr [rbp + 0x9a0]"), 0x11E5: ("addss", "xmm3, dword ptr [rbp + 0x9a8]"),
               0x11ED: ("addss", "xmm0, dword ptr [rbp + 0x9a4]"), 0x127E: ("movss", "xmm0, dword ptr [rbp + 0x9b8]")},
    # Render(preview RCX, &target RDX, R8, context R9, options [rsp+0x28]) spills its arguments, the options come back
    # from [rbp+0x6a0]; after the inner render, preview+0x508 = (status == 0x7ff).
    "Render": {0x3: ("mov", "qword ptr [rax + 0x20], r9"), 0x7: ("mov", "qword ptr [rax + 0x18], r8"),
               0xB: ("mov", "qword ptr [rax + 0x10], rdx"), 0x105: ("mov", "rbx, qword ptr [rbp + 0x6a0]"),
               0x6F0: ("cmp", "dword ptr [rax], 0x7ff"), 0x6F9: ("mov", "byte ptr [rsi + 0x508], al")},
    # Stock factory call: RCX = result rsp+0x20, RDX = allocator [C+0], R8 = config rsp+0x40.
    "ClientCreate": {0x2E: ("mov", "rdi, rcx"), 0x58: ("xor", "esi, esi"), 0x186: ("mov", "rcx, qword ptr [rip + 0x151c8ab]"),
                     0x18D: ("lea", "r8, [rsp + 0x40]"), 0x192: ("mov", "rdx, qword ptr [rdi]"),
                     0x195: ("mov", "qword ptr [rsp + 0x60], rcx"), 0x19A: ("mov", "rcx, qword ptr [rdi + 0x58]"),
                     0x19E: ("mov", "qword ptr [rsp + 0x40], rcx"), 0x1A3: ("mov", "rcx, qword ptr [rdi + 0x50]"),
                     0x1A7: ("mov", "qword ptr [rsp + 0x48], rcx"), 0x1AC: ("mov", "rcx, qword ptr [rdi + 0x10]"),
                     0x1B0: ("mov", "qword ptr [rsp + 0x50], rcx"), 0x1B5: ("lea", "rcx, [rsp + 0x20]"),
                     0x1BA: ("mov", "qword ptr [rdi + 0x466af8], rax"), 0x1C1: ("mov", "byte ptr [rsp + 0x68], sil"),
                     0x1C6: ("mov", "qword ptr [rsp + 0x58], rax"), 0x1D0: ("movzx", "eax, byte ptr [rsp + 0x20]"),
                     0x1FC: ("mov", "rax, qword ptr [rsp + 0x28]"), 0x20B: ("mov", "qword ptr [rdi + 0x466b00], rax")},
    # The client shutdown's preview state: destroy(allocator [C], stock preview), then the color helper, R14 = C.
    "ClientTeardown": {0x18: ("mov", "r14, rcx"), 0x4E6: ("mov", "rdx, qword ptr [r14 + 0x466b00]"),
                       0x4F4: ("mov", "rcx, qword ptr [r14]"), 0x4FC: ("mov", "qword ptr [r14 + 0x466b00], rbx"),
                       0x503: ("mov", "rcx, qword ptr [r14 + 0x466af8]"), 0x51B: ("mov", "rcx, qword ptr [r14 + 0x466af0]")},
    # The 0x30 target description: +0 byte 0, +4 width, +8 height, +0xc depth 1, +0x10 0x1010001, +0x14 byte 1, +0x15
    # format from ImageFormat([app+0x5a0]), +0x16 word 0x4c, the rest zero; owner = RenderGraphOwner([app+0x5a0]);
    # success = first qword of the returned reference nonzero; release(owner, &ref).
    "StockTarget": {0x19: ("mov", "rdi, rcx"), 0x41: ("mov", "r12d, 1"), 0xD5: ("mov", "rcx, qword ptr [rdi + 0x5a0]"),
                    0xDC: ("mov", "byte ptr [rbp - 0x38], 0"), 0xE0: ("mov", "dword ptr [rbp - 0x34], ebx"),
                    0xE3: ("mov", "dword ptr [rbp - 0x30], eax"), 0xE6: ("mov", "dword ptr [rbp - 0x2c], r12d"),
                    0xF1: ("mov", "byte ptr [rbp - 0x24], r12b"), 0xFA: ("mov", "rcx, qword ptr [rdi + 0x5a0]"),
                    0x106: ("mov", "qword ptr [rbp - 0x20], rax"), 0x10A: ("mov", "qword ptr [rbp - 0x18], rax"),
                    0x10E: ("mov", "dword ptr [rbp - 0x10], eax"), 0x111: ("mov", "byte ptr [rbp - 0xc], al"),
                    0x114: ("mov", "byte ptr [rbp - 0xa], al"), 0x122: ("mov", "rdx, rax"),
                    0x125: ("lea", "r8, [rbp - 0x38]"), 0x129: ("lea", "rcx, [rbp - 0x50]"),
                    0x132: ("movups", "xmm0, xmmword ptr [rax]"), 0x13C: ("cmp", "qword ptr [rdi + 0x6f8], 0"),
                    0x1CE: ("mov", "rcx, qword ptr [rdi + 0x5a0]"), 0x1DA: ("mov", "rcx, rax"),
                    0x1DD: ("lea", "rdx, [rdi + 0x6f8]")},
    # FbUiBundle = [[UiContext]+0xc8]; the full-body view at +0xd168: look-at x,y,z (+0, +4, +8), distance (+0xc), then
    # pitch, yaw and FOV (+0x10, +0x14, +0x18) times degrees-to-radians; the model rotation starts at 0.
    "ViewConfig": {0x19E: ("mov", "dword ptr [rsi + 0xf4], r14d"), 0x203: ("mov", "rax, qword ptr [rip + 0x1cce43e]"),
                   0x20A: ("mov", "rcx, qword ptr [rax + 0xc8]"), 0x211: ("movss", "xmm6, dword ptr [rcx + 0xd178]"),
                   0x219: ("mov", "eax, dword ptr [rcx + 0xd170]"), 0x21F: ("movsd", "xmm2, qword ptr [rcx + 0xd168]"),
                   0x227: ("movss", "xmm3, dword ptr [rcx + 0xd17c]"), 0x22F: ("movss", "xmm5, dword ptr [rcx + 0xd180]"),
                   0x237: ("movss", "xmm1, dword ptr [rcx + 0xd174]"), 0x23F: ("mulss", "xmm5, xmm0"),
                   0x24C: ("mulss", "xmm6, xmm0"), 0x254: ("mulss", "xmm3, xmm0"), 0x258: ("shufps", "xmm4, xmm4, 0x93"),
                   0x26B: ("shufps", "xmm4, xmm4, 0x39"), 0x26F: ("unpcklps", "xmm0, xmm3"),
                   0x272: ("movups", "xmmword ptr [rbx], xmm4"), 0x27C: ("movsd", "qword ptr [rbx + 0x10], xmm0"),
                   0x289: ("movss", "dword ptr [rbx + 0x18], xmm5")},
    # The stock description D = rbp+0x2f0 (payload offsets in the comments): the layout Kiln's options record follows.
    "Description": {0xB89: ("mov", "word ptr [rbp + 0xb9c], 0x100"),            # +0x8ac = 0, +0x8ad = 1
                    0xB92: ("lea", "rcx, [rbp + 0x2f0]"), 0xB99: ("mov", "byte ptr [rbp + 0xbb4], al"),  # +0x8c4 = 0
                    0xBF8: ("mov", "dword ptr [rbp + 0xbb8], eax"),              # +0x8c8 prefix mask
                    0xC05: ("movups", "xmmword ptr [rbp + 0xb30], xmm0"),        # +0x840 camera
                    0xC0C: ("mov", "dword ptr [rbp + 0xbbc], eax"),              # +0x8cc selection mask
                    0xC20: ("movss", "dword ptr [rbp + 0xbac], xmm0"),           # +0x8bc model rotation
                    0xC28: ("movsd", "qword ptr [rbp + 0xb40], xmm1"),           # +0x850 pitch, yaw
                    0xC30: ("mov", "dword ptr [rbp + 0xb48], eax"),              # +0x858 FOV
                    0xC55: ("movups", "xmmword ptr [rbp + 0xb5c], xmm0"),        # +0x86c scene reference
                    0xC84: ("movups", "xmmword ptr [rbp + 0xb6c], xmm0"),        # +0x87c post-processing reference
                    0xC8E: ("movups", "xmmword ptr [rbp + 0xb4c], xmm1"),        # +0x85c panel rectangle
                    0xCA8: ("mov", "dword ptr [rbp + 0xb7c], ecx"),              # +0x88c animation GUID
                    0xD40: ("movzx", "ecx, byte ptr [r15 + 0x1100]"),            # gender = CharacterSetup+0
                    0xD48: ("mov", "dword ptr [rbp + 0xba8], eax"),              # +0x8b8 GUID hash
                    0xD55: ("mov", "dword ptr [rbp + 0xba4], eax"),              # +0x8b4 beard colour
                    0xD62: ("mov", "dword ptr [rbp + 0xba0], eax"),              # +0x8b0 hair colour
                    0xD68: ("test", "ecx, ecx"), 0xD6C: ("cmp", "ecx, 1"),
                    0xDC5: ("movups", "xmmword ptr [rbp + 0xb8c], xmm0")},       # +0x89c gender GUID
    "InnerRender": {0x13A: ("mov", "rcx, rdi")},
    "ImageFormatOf": {0x0: ("movzx", "eax, word ptr [rcx + 8]"), 0x4: ("mov", "rcx, qword ptr [rcx]"),
                      0xB: ("mov", "rax, qword ptr [rcx + 0x190]"), 0x15: ("movzx", "eax, byte ptr [rax + rdx*8 + 0x15]"),
                      0x1A: ("ret", "")},
    "ImageSize": {0x15: ("mov", "eax, dword ptr [rcx + rdx*8 + 4]"), 0x1D: ("mov", "eax, dword ptr [rcx + rdx*8 + 8]"),
                  0x2A: ("ret", "")},
    "ImagePending": {0xA: ("mov", "eax, dword ptr [rcx + 8]"), 0x13: ("bt", "eax, 0x18"),
                     0x2C: ("cmp", "byte ptr [rcx + 2], 0"), 0x30: ("sete", "al")},
}
CALLS_2C = {
    "ClientCreate": {0x181: 0x250F50, 0x1CB: 0x241CC0},
    "ClientTeardown": {0x4F7: 0x242440, 0x50F: 0x2510C0},
    "RecordFrame": {0x47D: 0x1031520, 0x499: 0x1030C60},
    "InnerRender": {0x13D: 0x1030B00},
}
# Kiln's options record = the stock description's payload offsets (D+), as kpreview::OptionsLayout declares them.
OPTIONS_LAYOUT = {"camera": 0x840, "rect": 0x85C, "scene": 0x86C, "post": 0x87C, "animation": 0x88C, "gender": 0x89C,
                  "flag0": 0x8AC, "flag1": 0x8AD, "hair": 0x8B0, "beard": 0x8B4, "hash": 0x8B8, "rotation": 0x8BC,
                  "optional_value": 0x8C0, "optional_on": 0x8C4, "prefix_mask": 0x8C8, "selection_mask": 0x8CC,
                  "valid": 0x8D0, "bytes": 0x8D4}
CONSTANTS_2C = {"app.options": 0x34428, "app.client_host": 0x352A0, "client_host.client": 0x1B8, "client.ready": 0x188,
                "client.started": 0x47D4E0, "client.preview": 0x466B00, "client.time": 0x47D4C8,
                "client.time_prev": 0x47D4D0, "client.resources": 0x58, "client.renderer": 0x50, "client.shared": 0x10,
                "client.color_helper": 0x466AF8, "app.target_renderer": 0x5A0, "image.descs": 0x190,
                "image.desc_format": 0x15, "ui.bundle": 0xC8,
                # kiln#430: Kiln's preview's own 3D scene (instance +0x20), its flags and the auto-size bit, and the two
                # fields the waiting line prints (the scene's size, the instance's scene resource handle)
                "instance.scene": 0x20, "instance.resource": 0x38, "scene.flags": 0xC, "scene.auto_size": 0x100,
                "scene.size": 0x1C,
                # ... and its view's picture index, the sign that a Render drew
                "scene.view": 0xA0, "view.picture": 0x850}
LEAF_SCOPES = {"preview/ImageFormatOf", "preview/ImageSize"}

# ---- step 3 (kiln#167): engine image reference -> VkImage, the overlay's sampling bridge. ----
# ref = {owner u64, index u32 at +8 (a u16, flags bits 24..27 clear), 0 u32}; object = [[owner+0x178]+index*8] is the
# graphics texture createTextureWithMemory([owner+8], desc) returned; it is made by the device's backend
# [[owner+8]+0x278] through vtable slot +0x50 = thunk (rcx += 0x1690) -> VulkanCreateTexture, which stores the VkImage
# vkCreateImage([backend+0x1690+0x798], ..., &object[+0x30]) made, and the width/height/layers/type/format/samples/mips/
# usage it was made with.
INSTRUCTIONS_3 = {
    # allocate: the backing texture from createTextureWithMemory([owner+8], desc) into owner+0x178[index]; the
    # reference written is {owner, index, 0}
    "ImageAllocate": {0x17: ("mov", "rbp, rdx"), 0x1A: ("mov", "rsi, rcx"), 0x87: ("mov", "rcx, qword ptr [rbp + 8]"),
                      0x8B: ("mov", "rdx, r14"), 0x93: ("mov", "rdx, rax"), 0x96: ("test", "rax, rax"),
                      0x10F: ("mov", "rax, qword ptr [rbp + 0x178]"), 0x116: ("movzx", "r15d, r8w"),
                      0x11A: ("mov", "qword ptr [rax + r15*8], rdx"),
                      0x208: ("mov", "qword ptr [rsp + 0x28], 0"), 0x220: ("mov", "dword ptr [rsp + 0x28], r15d"),
                      0x22A: ("mov", "qword ptr [rsp + 0x20], rbp"), 0x22F: ("movups", "xmm0, xmmword ptr [rsp + 0x20]"),
                      0x234: ("mov", "rax, rsi"), 0x237: ("movups", "xmmword ptr [rsi], xmm0")},
    # the reference resolver (a leaf): owner = [ref], index = u16 [ref+8], object = [[owner+0x178]+index*8]
    "TextureOf": {0x0: ("mov", "rax, qword ptr [rcx]"), 0x8: ("movzx", "ecx, word ptr [rcx + 8]"),
                  0xC: ("mov", "rax, qword ptr [rax + 0x178]"), 0x13: ("mov", "rax, qword ptr [rax + rcx*8]"),
                  0x17: ("ret", "")},
    # createTextureWithMemory(device RCX, desc RDX): the backend's texture, memory bound, returned in RAX
    "TextureCreate": {0x15: ("mov", "r14, rdx"), 0x18: ("mov", "rsi, rcx"), 0x20: ("mov", "rbx, rax"),
                      0x1A4: ("mov", "rax, rbx")},
    # the device's backend [device+0x278], its vtable slot +0x50 (RCX = backend, RDX = desc)
    "BackendCreateTexture": {0x16: ("mov", "rdi, rcx"), 0x1C: ("mov", "rsi, rdx"),
                             0x24: ("mov", "rcx, qword ptr [rdi + 0x278]"), 0x2B: ("mov", "rdx, rsi"),
                             0x2E: ("mov", "rax, qword ptr [rcx]"), 0x31: ("call", "qword ptr [rax + 0x50]"),
                             0x34: ("mov", "rdi, rax"), 0x9D: ("mov", "rax, rdi")},
    # the vtable's thunk: RCX = backend + 0x1690, then createTexture
    "CreateTextureThunk": {0x0: ("add", "rcx, 0x1690"), 0x7: ("jmp", "0x140fe4520")},
    # VulkanCreateTexture(state R13 = backend+0x1690, desc RDI): the object RSI keeps the description's size, layers,
    # type, format, samples, mips and usage; vkCreateImage(device [R13+0x798], &info, allocator, &object[+0x30]) with
    # imageType from desc+0x14, format = VkFormatOf(desc+0x15), extent desc+4/+8/+0xc, mips desc+0x12, layers desc+0x10,
    # samples desc+0x13, tiling OPTIMAL, initial layout UNDEFINED; RAX = the object only when it succeeded.
    "VulkanCreateTexture": {0x15: ("mov", "r13, rcx"), 0x18: ("mov", "rdi, rdx"), 0x1B: ("movzx", "ecx, byte ptr [rdx + 0x15]"),
                            0x24: ("mov", "r15d, eax"), 0xBA: ("mov", "rsi, rax"), 0xCC: ("mov", "r12d, 1"),
                            0x119: ("mov", "dword ptr [rsi + 0x10], ecx"), 0x124: ("mov", "dword ptr [rsi + 0x14], ecx"),
                            0x12A: ("mov", "dword ptr [rsi + 0x18], ecx"), 0x13E: ("mov", "word ptr [rsi + 0x1e], cx"),
                            0x142: ("movzx", "eax, byte ptr [rdi + 0x14]"), 0x146: ("mov", "byte ptr [rsi + 0x20], al"),
                            0x149: ("movzx", "eax, byte ptr [rdi + 0x15]"), 0x14D: ("mov", "byte ptr [rsi + 0x21], al"),
                            0x150: ("movzx", "eax, byte ptr [rdi + 0x13]"), 0x154: ("mov", "byte ptr [rsi + 0x22], al"),
                            0x157: ("movzx", "eax, byte ptr [rdi + 0x12]"), 0x15B: ("mov", "byte ptr [rsi + 0x24], al"),
                            0x15E: ("movzx", "eax, byte ptr [rdi + 0x16]"), 0x162: ("mov", "byte ptr [rsi + 0x25], al"),
                            0x198: ("xor", "r14d, r14d"), 0x19F: ("mov", "dword ptr [rbp - 0x50], 0xe"),
                            0x247: ("mov", "dword ptr [rbp - 0x3c], eax"), 0x24D: ("mov", "dword ptr [rbp - 0x34], eax"),
                            0x253: ("mov", "dword ptr [rbp - 0x30], eax"), 0x259: ("mov", "dword ptr [rbp - 0x2c], eax"),
                            0x25C: ("movzx", "eax, byte ptr [rdi + 0x12]"), 0x260: ("mov", "dword ptr [rbp - 0x28], eax"),
                            0x263: ("mov", "dword ptr [rbp - 0x38], r15d"), 0x280: ("mov", "dword ptr [rbp - 0x24], ecx"),
                            0x283: ("movzx", "ecx, byte ptr [rdi + 0x13]"), 0x294: ("mov", "dword ptr [rbp - 0x20], eax"),
                            0x29A: ("mov", "dword ptr [rbp - 0x1c], r14d"), 0x2E9: ("mov", "dword ptr [rbp], r14d"),
                            0x2F0: ("mov", "dword ptr [rbp - 0x18], eax"),
                            0x4E5: ("lea", "r9, [rsi + 0x30]"), 0x4E9: ("mov", "rax, qword ptr [r13 + 0x780]"),
                            0x4F0: ("lea", "rdx, [rbp - 0x50]"), 0x4F4: ("mov", "rcx, qword ptr [r13 + 0x798]"),
                            0x4FE: ("mov", "r10, qword ptr [rax + 0x210]"), 0x505: ("call", "r10"),
                            0x50E: ("test", "eax, eax"), 0x510: ("je", "0x140fe4a98"), 0x578: ("mov", "r14, rsi"),
                            0x592: ("mov", "rax, r14")},
    # the Vulkan backend's constructor stores its vtable; its factory allocates 0x30e0 bytes, constructs, then
    # initializes (0x140fd0dd0: two engine frame slots, r167c section 3)
    "VulkanBackendInit": {0x17: ("lea", "rax, [rip + 0xe035a2]"), 0x1E: ("mov", "qword ptr [rcx], rax")},
    "VulkanBackendCreate": {0x36: ("mov", "edx, 0x30e0"), 0x59: ("mov", "rcx, rax")},
    # the device function table: vkCreateImage's pointer goes to +0x210, the device to +8
    "DeviceFunctions": {0x1F: ("mov", "qword ptr [rcx], rdx"), 0x25: ("mov", "qword ptr [rcx + 8], r8"),
                        0x15E7: ("call", "rax"), 0x15E9: ("mov", "r12, rax"),
                        0x165A: ("mov", "qword ptr [rdi + 0x210], r12")},
    # release: the graphics device destroys the backing texture, then the entry and the reference are cleared
    "ImageRelease": {0xB7: ("lea", "r14, [rdi + 0x178]"), 0xC4: ("mov", "rax, qword ptr [r14]"),
                     0xCA: ("lea", "rdx, [rax + rcx*8]"), 0xCE: ("mov", "rcx, qword ptr [rdi + 8]"),
                     0x169: ("mov", "qword ptr [rax + r15*8], r12")},
    # the converter's range check: engine formats 0..0x92, anything else is fatal
    "VkFormatOf": {0x4: ("cmp", "cl, 0x92"), 0x7: ("ja", "0x140ff842e")},
}
CALLS_3 = {
    "ImageAllocate": {0x8E: 0xFE50E0}, "TextureCreate": {0x1B: 0xFE4B50}, "VulkanCreateTexture": {0x1F: 0xFF7E50},
    "ImageRelease": {0xD2: 0xFEBE20}, "VulkanBackendCreate": {0x5C: 0xFC3730, 0x75: 0xFD0DD0},
}
CONSTANTS_3 = {"owner.device": 0x8, "owner.textures": 0x178, "device.backend": 0x278, "backend.create_texture": 0x50,
               "backend.vulkan": 0x1690, "vulkan.dispatch": 0x780, "vulkan.device": 0x798, "dispatch.create_image": 0x210,
               "texture.width": 0x10, "texture.height": 0x14, "texture.layers": 0x1E, "texture.type": 0x20,
               "texture.format": 0x21, "texture.samples": 0x22, "texture.mips": 0x24, "texture.usage": 0x25,
               "texture.image": 0x30, "vk_format.max": 0x92}


def engine_guid(text):
    """0x1402b1ab0's parse: Data1/Data2/Data3 as big-endian hex numbers stored little-endian, then eight bytes."""
    h = lambda at: int(text[at:at + 2], 16)  # noqa: E731
    d1 = (h(0) << 24) | (h(2) << 16) | (h(4) << 8) | h(6)
    return struct.pack("<IHH", d1, (h(9) << 8) | h(11), (h(14) << 8) | h(16)) + bytes(
        h(at) for at in (19, 21, 24, 26, 28, 30, 32, 34))


# Step 2b's COMPLETE direct-store inventory after the gate (+0x99) through ret (+0x38e).
# Addresses are 0x140388e60 + key. All 83 instructions are gate-true-only; the false edge joins at +0x35a.
# Stack writes below are scratch/arguments, not game components. Vector destinations are listed explicitly because
# Capstone omits CS_AC_WRITE on some movups/movsd instructions. No direct store is silently dropped for that reason.
SELECTION_ZERO_ROWS = [
    (0x0DC, 0x0E3, 0x0EA, 0x0F0, 0x0F7), (0x0FD, 0x104, 0x10B, 0x111, 0x118),
    (0x11E, 0x125, 0x12C, 0x132, 0x139), (0x13F, 0x146, 0x14D, 0x153, 0x15A),
    (0x160, 0x167, 0x16E, 0x174, 0x17B), (0x181, 0x188, 0x18F, 0x195, 0x19C),
    (0x1A2, 0x1A9, 0x1B0, 0x1B6, 0x1BD), (0x1C3, 0x1CA, 0x1D1, 0x1D7, 0x1DE),
    (0x1E4, 0x1EB, 0x1F2, 0x1F8, 0x1FF), (0x205, 0x209, 0x20D, 0x210, 0x217),
    (0x21A, 0x21E, 0x222, 0x225, 0x229), (0x22C, 0x230, 0x234, 0x237, 0x23B),
]
PRODUCER_STORE_GOLDEN = {
    0x0A1: ("mov", "dword ptr [rbp + 0x4c0], esi", "stack mask"),
    0x0AD: ("mov", "dword ptr [rbp + 0x4b8], esi", "stack mask"),
    0x251: ("mov", "qword ptr [rbp - 0x48], rax", "stack input"),
    0x268: ("mov", "qword ptr [rbp - 0x40], rax", "stack input"),
    0x275: ("mov", "qword ptr [rbp - 0x38], rax", "stack input"),
    0x27E: ("mov", "qword ptr [rbp - 0x30], rax", "stack input"),
    0x286: ("mov", "qword ptr [rbp - 0x28], rax", "stack input"),
    0x28E: ("mov", "qword ptr [rbp - 0x20], rax", "stack input"),
    0x296: ("mov", "qword ptr [rbp - 0x18], rax", "stack input"),
    0x29F: ("mov", "qword ptr [rbp - 0x10], rax", "stack input"),
    0x2A8: ("mov", "qword ptr [rbp - 8], rax", "stack input"),
    0x2B1: ("mov", "qword ptr [rbp], rax", "stack input"),
    0x2B9: ("mov", "qword ptr [rbp - 0x60], rax", "stack input"),
    0x2BD: ("mov", "qword ptr [rbp - 0x50], rdi", "stack input"),
    0x2C1: ("mov", "qword ptr [rbp - 0x58], 0x18", "stack input"),
    0x2EF: ("mov", "qword ptr [rsp + 0x28], rax", "stack call argument"),
    0x2F9: ("mov", "qword ptr [rsp + 0x20], rax", "stack call argument"),
    0x30E: ("mov", "dword ptr [rax + 0x112c], ecx", "P+0x112c prefix mask"),
    0x31F: ("mov", "dword ptr [rax + 0x1130], ecx", "P+0x1130 selection mask"),
    0x332: ("movups", "xmmword ptr [rcx + 0x1100], xmm0", "P+0x1100..0x110f CharacterSetup"),
    0x33D: ("movups", "xmmword ptr [rcx + 0x1110], xmm1", "P+0x1110..0x111f CharacterSetup"),
    0x349: ("movsd", "qword ptr [rcx + 0x1120], xmm0", "P+0x1120..0x1127 CharacterSetup"),
    0x354: ("mov", "dword ptr [rcx + 0x1128], eax", "P+0x1128..0x112b CharacterSetup"),
}
for record, row in enumerate(SELECTION_ZERO_ROWS):
    for at, mnemonic, size, displacement, value in zip(row, ("movups", "mov", "mov", "movups", "mov"),
            ("xmmword", "qword", "dword", "xmmword", "dword"),
            (-0x22C, -0x21C, -0x214, -0x240, -0x230), ("xmm0", "rdx", "edx", "xmm0", "esi")):
        disp = displacement + record * 0x30
        number = hex(-disp) if -disp >= 10 else str(-disp)
        PRODUCER_STORE_GOLDEN[at] = (mnemonic, f"{size} ptr [rax - {number}], {value}", "stack selection array")
# RAX starts at RBP+0x10 and advances 0x240 before each of TWO loop turns: the 60 store instructions above fill only
# [RBP+0x10, RBP+0x490), the producer's 24x0x30 local array. Other gate-only callees: +0xb7 memset of that local array;
# +0x2c9 selection outputs that array and local masks; +0x2fe writes the prefix at P+0x8c0..P+0x10ff and a local mask.
# BOTH PATHS: +0x368 -> 0x1409c2780 advances the query; its +0x2c9 (0x1409c2a49) increments [r9+8], the caller's ECS
# iteration context. R9=RCX on entry. Other iterator writes populate/advance the caller's STACK accessor buffer.
# Coordinator clarification: these both-path writes are NOT effects added by forcing the preview predicate result.
# Complete explicit memory-store inventory of that common iterator, address = 0x1409c2780 + key. The first eight save
# registers/locals on its own stack; the next seventeen update the producer's output accessor buffer at producer
# RSP+0x30; only +0x2c9 advances the caller-owned iteration context. None is introduced by forcing the gate true.
ITERATOR_STORE_GOLDEN = {
    0x032: ("mov", "qword ptr [rsp + 0x38], rbx"), 0x042: ("mov", "qword ptr [rsp + 0x40], rbp"),
    0x047: ("mov", "qword ptr [rsp + 0x48], rsi"), 0x04C: ("mov", "qword ptr [rsp + 0x18], r12"),
    0x059: ("mov", "qword ptr [rsp + 0x10], r13"), 0x061: ("mov", "qword ptr [rsp + 8], r14"),
    0x06E: ("mov", "qword ptr [rsp], r15"), 0x072: ("mov", "dword ptr [rsp + 0x30], ebx"),
    0x099: ("mov", "qword ptr [rbx + rcx + 8], r10"), 0x0F7: ("mov", "qword ptr [r8], rax"),
    0x162: ("mov", "qword ptr [rax - 0x10], rcx"), 0x169: ("mov", "qword ptr [rax - 8], r11"),
    0x183: ("mov", "qword ptr [rax - 0x10], rcx"), 0x19B: ("mov", "qword ptr [rax], r10"),
    0x1AC: ("mov", "qword ptr [rax + 8], rdx"), 0x1B5: ("mov", "word ptr [rax + 0x10], cx"),
    0x1B9: ("mov", "byte ptr [rax + 0x12], r15b"), 0x1CC: ("mov", "qword ptr [rax + 8], 0"),
    0x1DB: ("mov", "word ptr [rax + 0x10], cx"), 0x1DF: ("mov", "byte ptr [rax + 0x12], r15b"),
    0x1E3: ("mov", "qword ptr [rax + 0x18], rdx"), 0x218: ("add", "qword ptr [rcx], rax"),
    0x289: ("add", "qword ptr [r10 - 0x18], rax"), 0x28D: ("add", "qword ptr [r10], r8"),
    0x2B6: ("movdqu", "xmmword ptr [r10 - 0x10], xmm1"), 0x2C9: ("inc", "dword ptr [r9 + 8]"),
}
# Other addresses the checks below read (client 26430625): the producer's memset and common iterator, the prefix
# initializer, the shared HUD-screen predicate, the unreferenced duplicate teardown state and the third Destroy caller
# (another owner's preview), ClientCreate's state table, createTextureView's thunk (vtable +0x58), the case tables of
# the format, texture-type, sample-count and layout converters, the cube test and the render-graph owner's creation.
AT = {"Memset": 0x13CAD40, "Iterator": 0x9C2780, "PrefixInit": 0x45ACF0, "Predicate": 0x12219F0,
      "DestroyDuplicate": 0x84E8B0, "DestroyOther": 0x858401, "ClientCreateCases": 0x84C328, "CreateTextureView": 0xFE4C00,
      "FormatCases": 0xFF8450, "TextureTypeCases": 0xFE4B30, "IsCube": 0x8A1C40, "SampleIndex": 0xFF5C60,
      "SampleCases": 0xFF5C40, "LayoutTranslate": 0xFF4D20, "LayoutCases": 0xFF4E08, "OwnerCreate": 0x102B890}
# Values the checks compare with (client 26430625): the captured layout constants, the stock description's frame offset
# (D = rbp + 0x2f0), Factory's size, the vtable slots of the Vulkan frame submission and of the frame begin, and
# Allocate's error-path constant load.
VALUES = {
    "layout": {"bundle.full": 0xD168, "resources.scene": 0x8D0, "resources.post": 0x910, "frame.context.disp8": 0xC8,
               "target.usage": 0x4C, "render.layout": 7, "options.valid": 0x8D0, "play.prefix": 0x8C0,
               "play.prefix_bytes": 0x840, "play.prefix_mask": 0x112C, "play.selection_mask": 0x1130, "play.setup": 0x1100,
               "play.hair_color": 0x1114, "play.beard_color": 0x1118},
    "description.frame": 0x2F0, "factory.size": 0x501, "vtable.submit": (0x158, 0x1010FD0), "vtable.begin": (0x148, 0xFC8A50),
    "allocate.error_load": ("movups", "xmm0, xmmword ptr [rip + 0xda0676]"),
}
# r167c section 3 (the overlay's sampling): the graphics queue index is copied into the present queue index; the submit
# picks the graphics queue and calls vkQueueSubmit (dispatch +0xb8), signalling the frame's presentation semaphores
# (frame +0xd88 records of 0x20 bytes, the semaphore at +8); the present waits on those same semaphores and presents on
# the present queue (vkQueuePresentKHR, dispatch +0x5a0); the targets' images are exclusive (no queue sharing).
QUEUE = {
    0xFD89ED: ("mov", "eax, dword ptr [rdi + 0x15b8]"), 0xFD8A02: ("mov", "dword ptr [rdi + 0x15c4], eax"),
    0x100664C: ("mov", "edi, dword ptr [rdx + rax*4 + 0xe28]"), 0x10066AD: ("call", "r10"),
    0x10063FE: ("mov", "rdi, qword ptr [rsi + 0xd88]"), 0x1006405: ("mov", "r14, qword ptr [rsi + 0xd90]"),
    0x1006431: ("mov", "rax, qword ptr [rdi + 8]"),
    0xFEE550: ("mov", "r15, qword ptr [r13 + 0xd88]"), 0xFEE584: ("mov", "rcx, qword ptr [r15 + r14 + 8]"),
    0xFEE78B: ("mov", "edi, dword ptr [rax + 0xe34]"), 0xFEE7AA: ("call", "rax"),
    0xFE47FD: ("mov", "qword ptr [rbp - 0x14], r14"),  # sharing mode/count = zero
    0xFE482F: ("je", "0x140fe4855"),
}
# kpreview::kFramesInFlight (r167c section 3): the Vulkan backend's init asks for 2 engine frames (config +0x30), the
# allocation keeps that count at frames +0x48; the frame begin (vtable slot) picks counter % count and first waits on
# the frame-completion timeline (vkWaitSemaphores, dispatch +0x1a0) of that slot's previous use; the application frame
# begins a frame (+0x5b0), records (+0x891, RecordFrame's path) and submits (+0xa87) in one call, and the submit's
# backend frame work presents.
FRAMES = {
    0xFD1441: ("mov", "dword ptr [rbp - 0x40], 2"), 0xFD1448: ("call", "0x140fd22c0"),
    0xFD2325: ("mov", "esi, dword ptr [rdx + 0x30]"), 0xFD233F: ("imul", "rdx, rsi, 0x5ee8"),
    0xFD235C: ("lea", "rbx, [rdi + 0x48]"), 0xFD2364: ("mov", "qword ptr [rbx], rsi"),
    0xFC8A9C: ("mov", "eax, dword ptr [r14 + 0x1628]"), 0xFC8AA3: ("lea", "rcx, [r14 + 0x15d8]"),
    0xFC8AAC: ("div", "qword ptr [r14 + 0x1620]"), 0xFC8AB3: ("imul", "rbx, rdx, 0x5ee8"),
    0xFC8AD2: ("call", "0x14101d280"),
    0x101D2C2: ("lea", "rax, [r13 + 0xa0]"), 0x101D2F2: ("mov", "r9, qword ptr [rax + 0x1a0]"), 0x101D2F9: ("call", "r9"),
    0x90E650: ("call", "0x140903260"), 0x9032BE: ("call", "0x140fc91c0"), 0xFC91D8: ("call", "qword ptr [rax + 0x148]"),
    0x90E931: ("call", "r8"), 0x90EB27: ("call", "0x1410110c0"), 0x10111DD: ("call", "qword ptr [rax + 0x158]"),
    0x101100E: ("call", "0x140fedb30"), 0xFEE3AA: ("call", "0x1410059f0"),
}

# ---- client 27054636 (9dc2f50d): what differs from 26430625's tables above; every other fact holds there unchanged ----
# Instruction and call tables: function -> {26430625 offset: (this build's offset, fact)}. Measured statically on this
# exe: the play data's fields moved by 8, the client by 0x3610, the UI bundle by 0x5a0, the application by 0x640, the
# Vulkan backend's state by 0x18 and its device fields by 0x68 (all captured per build in sigdb); the stock description's
# frame by 0x20; Factory's inner-renderer defaults grew by 0x10 bytes (its config reads unchanged); ViewConfig keeps the
# screen in RDI; RenderGraphOwner reads +0xe48; the backend's vtable gained three slots before the frame begin (+0x160)
# and the submission (+0x170); the present's wait list is the frame's inline array (+0xd48, count byte +0x1548).
DELTA_27054636 = {
    "steam": 27054636,
    "entries": {"Factory": 0x244150, "Destroy": 0x2448E0, "Update": 0x246370, "Render": 0x2455A0,
                "EquipmentSelection": 0x388BA0, "AppearancePrefix": 0x124FF90, "ImageAllocate": 0x10530B0,
                "ImageRelease": 0x1055190, "RenderGraphOwner": 0x90E200, "ImageFormat": 0x90AF00, "RecordFrame": 0x867ED0,
                "RecordHook": 0x8684BF, "FrameFinalize": 0x10BA90, "LocalProducer": 0x38D6B0, "StockTarget": 0x85EB50,
                "Description": 0xBB7CB0, "ViewConfig": 0xB79660, "PredicateResult": 0x38D747, "ClientCreate": 0x852040,
                "ClientTeardown": 0x854630, "TeardownHook": 0x854B16, "VulkanCreateTexture": 0x10086C0,
                "VulkanBackendInit": 0xFE61F0, "UiFrame": 0xBDBED0, "UiSlotHook": 0xBDBED0 + 0x47,
                "RendererInit": 0x1036C0},
    "captured": {"SelectionTarget": 0x388BA0, "DegreesToRadians": 0x14054D8, "UiContext": 0x287A4C8,
                 "AnimationGuidText": 0x1DC73A0, "HashGuidText": 0x1DC73C8, "Gender0Guid": 0x1DC6340,
                 "Gender1Guid": 0x1DC6330, "FactorySize": 0x1DA3F88, "ImagePending": 0x1057980, "ImageSize": 0x10570C0,
                 "InnerRender": 0xF7EB0, "SceneRender": 0x12DD90, "ImageFormatOf": 0x1056F60, "TextureCreate": 0x1009280,
                 "BackendCreateTexture": 0x1008CF0, "VkFormatOf": 0x101D3A0, "VulkanBackendVtable": 0x1E02C50},
    "static_only": {"TextureOf": 0x1056D40, "VulkanBackendCreate": 0x100A0F0, "DeviceFunctions": 0x101FCD0,
                    "CreateTextureThunk": 0x10086B0, "TextureDestroy": 0x1011170},
    "instructions": {
        "Factory": {0x2F3: (0x303, ("cmp", "byte ptr [rdi + 0x28], 0")), 0x329: (0x339, ("mov", "rax, qword ptr [rdi + 0x20]")),
                    0x332: (0x342, ("mov", "rdx, qword ptr [rdi + 8]")), 0x4C7: (0x4D7, ("mov", "qword ptr [r12 + 8], r14")),
                    0x4D3: (0x4E3, ("mov", "byte ptr [r12], 0")), 0x4E0: (0x4F0, ("mov", "dword ptr [r12 + 4], ebx")),
                    0x4E9: (0x4F9, ("mov", "rax, r12"))},
        "RenderGraphOwner": {0: (0, ("mov", "rax, qword ptr [rcx + 0xe48]"))},
        "RecordFrame": {0x3E8: (0x3E8, ("mov", "r8, qword ptr [rbx + 0x480ad8]")),
                        0x3F9: (0x3F9, ("mov", "rdx, qword ptr [rbx + 0x480ae0]"))},
        "ViewConfig": {0x21F: (0x21C, ("movsd", "xmm2, qword ptr [rcx + 0xd708]"))},
    },
    "calls": {
        "Destroy": {0x2E: (0x2E, 0x244A10), 0x48: (0x48, 0x246370), 0x51: (0x51, 0xF6D90)},
        "Render": {0x6E3: (0x6E3, 0xF7EB0)}, "AppearancePrefix": {0x7C: (0x7C, 0x460810)},
        "RecordFrame": {0x7C: (0x7C, 0xFF620), 0x44A: (0x44A, 0x246370), 0x474: (0x474, 0x2455A0), 0x5F3: (0x5F3, 0x10BA90)},
        "LocalProducer": {0x79: (0x79, 0x3C0810), 0x92: (0x92, 0x12508D0), 0x2C9: (0x2C9, 0x388BA0), 0x2FE: (0x2FE, 0x124FF90)},
        "StockTarget": {0xF5: (0xF5, 0x90AF00), 0x11D: (0x11D, 0x90E200), 0x12D: (0x12D, 0x10530B0),
                        0x1D5: (0x1D5, 0x90E200), 0x1E4: (0x1E4, 0x1055190)},
    },
    "instructions_2c": {
        "RecordFrame": {0xD4: (0xD4, ("lea", "r14, [rbx + 0x34a68]")), 0x198: (0x198, ("mov", "rax, qword ptr [rbx + 0x358e0]")),
                        0x1C2: (0x1C2, ("cmp", "qword ptr [rax + 0x480af0], 0")),
                        0x345: (0x345, ("mov", "rbx, qword ptr [rbx + 0x358e0]")),
                        0x3D8: (0x3D8, ("mov", "r10, qword ptr [rbx + 0x46a110]")),
                        0x3E8: (0x3E8, ("mov", "r8, qword ptr [rbx + 0x480ad8]")),
                        0x3F9: (0x3F9, ("mov", "rdx, qword ptr [rbx + 0x480ae0]")),
                        0x45B: (0x45B, ("mov", "rcx, qword ptr [rbx + 0x46a110]")), 0x484: (0x484, ("jne", "0x1408684bf")),
                        0x49E: (0x49E, ("mov", "qword ptr [rbx + 0x1340], rax"))},
        "ClientCreate": {0x186: (0x186, ("mov", "rcx, qword ptr [rip + 0x1551dbb]")),
                         0x1BA: (0x1BA, ("mov", "qword ptr [rdi + 0x46a108], rax")),
                         0x20B: (0x20B, ("mov", "qword ptr [rdi + 0x46a110], rax"))},
        "ClientTeardown": {0x4E6: (0x4E6, ("mov", "rdx, qword ptr [r14 + 0x46a110]")),
                           0x4FC: (0x4FC, ("mov", "qword ptr [r14 + 0x46a110], rbx")),
                           0x503: (0x503, ("mov", "rcx, qword ptr [r14 + 0x46a108]")),
                           0x51B: (0x51B, ("mov", "rcx, qword ptr [r14 + 0x46a100]"))},
        "ViewConfig": {0x19E: (0x19B, ("mov", "dword ptr [rdi + 0xf4], r14d")),
                       0x203: (0x200, ("mov", "rax, qword ptr [rip + 0x1d00c61]")),
                       0x20A: (0x207, ("mov", "rcx, qword ptr [rax + 0xc8]")),
                       0x211: (0x20E, ("movss", "xmm6, dword ptr [rcx + 0xd718]")),
                       0x219: (0x216, ("mov", "eax, dword ptr [rcx + 0xd710]")),
                       0x21F: (0x21C, ("movsd", "xmm2, qword ptr [rcx + 0xd708]")),
                       0x227: (0x224, ("movss", "xmm3, dword ptr [rcx + 0xd71c]")),
                       0x22F: (0x22C, ("movss", "xmm5, dword ptr [rcx + 0xd720]")),
                       0x237: (0x234, ("movss", "xmm1, dword ptr [rcx + 0xd714]")), 0x23F: (0x23C, ("mulss", "xmm5, xmm0")),
                       0x24C: (0x249, ("mulss", "xmm6, xmm0")), 0x254: (0x251, ("mulss", "xmm3, xmm0")),
                       0x258: (0x255, ("shufps", "xmm4, xmm4, 0x93")), 0x26B: (0x268, ("shufps", "xmm4, xmm4, 0x39")),
                       0x26F: (0x26C, ("unpcklps", "xmm0, xmm3")), 0x272: (0x26F, ("movups", "xmmword ptr [rbx], xmm4")),
                       0x27C: (0x279, ("movsd", "qword ptr [rbx + 0x10], xmm0")),
                       0x289: (0x286, ("movss", "dword ptr [rbx + 0x18], xmm5"))},
        # D = rbp + 0x310 here: every store keeps its payload offset (D+, the comments of INSTRUCTIONS_2C)
        "Description": {0xB89: (0xB89, ("mov", "word ptr [rbp + 0xbbc], 0x100")), 0xB92: (0xB92, ("lea", "rcx, [rbp + 0x310]")),
                        0xB99: (0xB99, ("mov", "byte ptr [rbp + 0xbd4], al")),
                        0xBF8: (0xBF8, ("mov", "dword ptr [rbp + 0xbd8], eax")),
                        0xC05: (0xC05, ("movups", "xmmword ptr [rbp + 0xb50], xmm0")),
                        0xC0C: (0xC0C, ("mov", "dword ptr [rbp + 0xbdc], eax")),
                        0xC20: (0xC20, ("movss", "dword ptr [rbp + 0xbcc], xmm0")),
                        0xC28: (0xC28, ("movsd", "qword ptr [rbp + 0xb60], xmm1")),
                        0xC30: (0xC30, ("mov", "dword ptr [rbp + 0xb68], eax")),
                        0xC55: (0xC55, ("movups", "xmmword ptr [rbp + 0xb7c], xmm0")),
                        0xC84: (0xC84, ("movups", "xmmword ptr [rbp + 0xb8c], xmm0")),
                        0xC8E: (0xC8E, ("movups", "xmmword ptr [rbp + 0xb6c], xmm1")),
                        0xCA8: (0xCA8, ("mov", "dword ptr [rbp + 0xb9c], ecx")),
                        0xD40: (0xD40, ("movzx", "ecx, byte ptr [r15 + 0x1108]")),
                        0xD48: (0xD48, ("mov", "dword ptr [rbp + 0xbc8], eax")),
                        0xD55: (0xD55, ("mov", "dword ptr [rbp + 0xbc4], eax")),
                        0xD62: (0xD62, ("mov", "dword ptr [rbp + 0xbc0], eax")),
                        0xDC5: (0xDC5, ("movups", "xmmword ptr [rbp + 0xbac], xmm0"))},
        "InnerRender": {0x13A: (0x13C, ("mov", "rcx, rdi"))},
    },
    "calls_2c": {
        "ClientCreate": {0x181: (0x181, 0x253200), 0x1CB: (0x1CB, 0x244150)},
        "ClientTeardown": {0x4F7: (0x4F7, 0x2448E0), 0x50F: (0x50F, 0x253370)},
        "RecordFrame": {0x47D: (0x47D, 0x1057980), 0x499: (0x499, 0x10570C0)}, "InnerRender": {0x13D: (0x13F, 0x1056F60)},
    },
    "constants_2c": {"scene.view": 0xA8, "app.options": 0x34A68, "app.client_host": 0x358E0, "client.started": 0x480AF0,
                     "client.preview": 0x46A110, "client.time": 0x480AD8, "client.time_prev": 0x480AE0,
                     "client.color_helper": 0x46A108},
    "instructions_3": {
        "VulkanCreateTexture": {0x4E9: (0x4E9, ("mov", "rax, qword ptr [r13 + 0x7e8]")),
                                0x4F4: (0x4F4, ("mov", "rcx, qword ptr [r13 + 0x800]")), 0x510: (0x510, ("je", "0x141008c38"))},
        "VulkanBackendInit": {0x17: (0x17, ("lea", "rax, [rip + 0xe1ca42]"))},
        "VulkanBackendCreate": {0x36: (0x36, ("mov", "edx, 0x3168"))},
        "CreateTextureThunk": {0x0: (0x0, ("add", "rcx, 0x16a8")), 0x7: (0x7, ("jmp", "0x1410086c0"))},
        "VkFormatOf": {0x7: (0x7, ("ja", "0x14101d97e"))},
    },
    "calls_3": {
        "ImageAllocate": {0x8E: (0x8E, 0x1009280)}, "TextureCreate": {0x1B: (0x1B, 0x1008CF0)},
        "VulkanCreateTexture": {0x1F: (0x1F, 0x101D3A0)}, "ImageRelease": {0xD2: (0xD2, 0x1011170)},
        "VulkanBackendCreate": {0x5C: (0x5C, 0xFE61F0), 0x75: (0x75, 0xFF36F0)},
    },
    "constants_3": {"backend.vulkan": 0x16A8, "vulkan.dispatch": 0x7E8, "vulkan.device": 0x800},
    "producer_stores": {
        0x30E: ("mov", "dword ptr [rax + 0x1134], ecx", "P+0x1134 prefix mask"),
        0x31F: ("mov", "dword ptr [rax + 0x1138], ecx", "P+0x1138 selection mask"),
        0x332: ("movups", "xmmword ptr [rcx + 0x1108], xmm0", "P+0x1108..0x1117 CharacterSetup"),
        0x33D: ("movups", "xmmword ptr [rcx + 0x1118], xmm1", "P+0x1118..0x1127 CharacterSetup"),
        0x349: ("movsd", "qword ptr [rcx + 0x1128], xmm0", "P+0x1128..0x112f CharacterSetup"),
        0x354: ("mov", "dword ptr [rcx + 0x1130], eax", "P+0x1130..0x1133 CharacterSetup"),
    },
    "at": {"Memset": 0x13FA380, "Iterator": 0x9C8EC0, "PrefixInit": 0x460810, "Predicate": 0x12508D0,
           "DestroyDuplicate": 0x854BE0, "DestroyOther": 0x85E841, "ClientCreateCases": 0x852618,
           "CreateTextureView": 0x1008DA0, "FormatCases": 0x101D9A0, "TextureTypeCases": 0x1008CD0, "IsCube": 0x8A8040,
           "SampleIndex": 0x101B320, "SampleCases": 0x101B300, "LayoutTranslate": 0x101A3C0, "LayoutCases": 0x101A4A8,
           "OwnerCreate": 0x1051CF0},
    "values": {
        "layout": {"bundle.full": 0xD708, "play.prefix": 0x8C8, "play.prefix_mask": 0x1134, "play.selection_mask": 0x1138,
                   "play.setup": 0x1108, "play.hair_color": 0x111C, "play.beard_color": 0x1120},
        "description.frame": 0x310, "factory.size": 0x511, "vtable.submit": (0x170, 0x1036A90),
        "vtable.begin": (0x160, 0xFEB400), "allocate.error_load": ("movups", "xmm0, xmmword ptr [rip + 0xdb6dd6]"),
    },
    # complete for this build (replaces QUEUE / FRAMES)
    "queue": {
        0xFFB996: ("mov", "eax, dword ptr [rdi + 0x15d0]"), 0xFFB9AB: ("mov", "dword ptr [rdi + 0x15dc], eax"),
        0x102CC78: ("mov", "edi, dword ptr [rdx + rax*4 + 0xe30]"), 0x102CCD5: ("call", "r10"),
        0x102CA1E: ("movzx", "esi, byte ptr [r15 + 0x1548]"), 0x102CA26: ("lea", "rdi, [r15 + 0xd48]"),
        0x102CA5F: ("mov", "rcx, qword ptr [rdi + 8]"),
        0x1013A86: ("lea", "rbx, [r12 + 0xd50]"), 0x1013AC1: ("mov", "rcx, qword ptr [rbx]"),
        0x1013CBB: ("mov", "edi, dword ptr [rax + 0xe3c]"), 0x1013CDA: ("call", "rax"),
        0x100899D: ("mov", "qword ptr [rbp - 0x14], r14"), 0x10089CF: ("je", "0x1410089f5"),
    },
    "frames": {
        0xFF3D6C: ("mov", "dword ptr [rbp - 0x40], 2"), 0xFF3D73: ("call", "0x140ff4c60"),
        0xFF4CC7: ("mov", "ebx, dword ptr [rdx + 0x30]"), 0xFF4CEC: ("imul", "rdx, rbx, 0x5dc8"),
        0xFF4D0D: ("lea", "rsi, [rdi + 0x48]"), 0xFF4D1C: ("mov", "qword ptr [rsi], rbx"),
        0xFEB44C: ("mov", "eax, dword ptr [r14 + 0x1640]"), 0xFEB453: ("lea", "rcx, [r14 + 0x15f0]"),
        0xFEB45C: ("div", "qword ptr [r14 + 0x1638]"), 0xFEB463: ("imul", "rbx, rdx, 0x5dc8"),
        0xFEB482: ("call", "0x1410431a0"),
        0x10431DD: ("lea", "rax, [rcx + 0xa0]"), 0x104320A: ("mov", "r9, qword ptr [rax + 0x1a0]"), 0x1043211: ("call", "r9"),
        0x914C70: ("call", "0x140909830"), 0x909891: ("call", "0x140febb70"), 0xFEBB88: ("call", "qword ptr [rax + 0x160]"),
        0x914F51: ("call", "r8"), 0x915147: ("call", "0x141036b80"), 0x1036C9D: ("call", "qword ptr [rax + 0x170]"),
        0x1036ACE: ("call", "0x141013060"), 0x10138DA: ("call", "0x14102bff0"),
    },
}
# ---- client 27063612 (20f1d447, hotfix): 27054636's code moved; every offset, layout value and instruction as there,
# the addresses and rip/branch operands of this exe (derived from DELTA_27054636 and checked by this test) ----
DELTA_27063612 = {
    "steam": 27063612,
    "entries": {
        "Factory": 0x244150,
        "Destroy": 0x2448E0,
        "Update": 0x246370,
        "Render": 0x2455A0,
        "EquipmentSelection": 0x388BA0,
        "AppearancePrefix": 0x1250A70,
        "ImageAllocate": 0x1053B90,
        "ImageRelease": 0x1055C70,
        "RenderGraphOwner": 0x90E170,
        "ImageFormat": 0x90AE70,
        "RecordFrame": 0x867E90,
        "RecordHook": 0x86847F,
        "FrameFinalize": 0x10BA90,
        "LocalProducer": 0x38D6B0,
        "StockTarget": 0x85EB10,
        "Description": 0xBB7C60,
        "ViewConfig": 0xB79610,
        "PredicateResult": 0x38D747,
        "ClientCreate": 0x852000,
        "ClientTeardown": 0x8545F0,
        "TeardownHook": 0x854AD6,
        "VulkanCreateTexture": 0x10091A0,
        "VulkanBackendInit": 0xFE6CD0,
        "UiFrame": 0xBDBE70,
        "UiSlotHook": 0xBDBE70 + 0x47,
        "RendererInit": 0x1036C0,
    },
    "captured": {
        "SelectionTarget": 0x388BA0,
        "DegreesToRadians": 0x14064D8,
        "UiContext": 0x287C4C8,
        "AnimationGuidText": 0x1DC8AF0,
        "HashGuidText": 0x1DC8B18,
        "Gender0Guid": 0x1DC7A90,
        "Gender1Guid": 0x1DC7A80,
        "FactorySize": 0x1DA5708,
        "ImagePending": 0x1058460,
        "ImageSize": 0x1057BA0,
        "InnerRender": 0xF7EB0,
        "SceneRender": 0x12DD90,
        "ImageFormatOf": 0x1057A40,
        "TextureCreate": 0x1009D60,
        "BackendCreateTexture": 0x10097D0,
        "VkFormatOf": 0x101DE80,
        "VulkanBackendVtable": 0x1E043A0,
    },
    "static_only": {
        "TextureOf": 0x1057820,
        "VulkanBackendCreate": 0x100ABD0,
        "DeviceFunctions": 0x10207B0,
        "CreateTextureThunk": 0x1009190,
        "TextureDestroy": 0x1011C50,
    },
    "at": {
        "Memset": 0x13FAE60,
        "Iterator": 0x9C8E30,
        "PrefixInit": 0x460810,
        "Predicate": 0x12513B0,
        "DestroyDuplicate": 0x854BA0,
        "DestroyOther": 0x85E801,
        "ClientCreateCases": 0x8525D8,
        "CreateTextureView": 0x1009880,
        "FormatCases": 0x101E480,
        "TextureTypeCases": 0x10097B0,
        "IsCube": 0x8A7FB0,
        "SampleIndex": 0x101BE00,
        "SampleCases": 0x101BDE0,
        "LayoutTranslate": 0x101AEA0,
        "LayoutCases": 0x101AF88,
        "OwnerCreate": 0x10527D0,
    },
    "instructions": {
        "Factory": {
            0x2F3: (0x303, ("cmp", "byte ptr [rdi + 0x28], 0")),
            0x329: (0x339, ("mov", "rax, qword ptr [rdi + 0x20]")),
            0x332: (0x342, ("mov", "rdx, qword ptr [rdi + 8]")),
            0x4C7: (0x4D7, ("mov", "qword ptr [r12 + 8], r14")),
            0x4D3: (0x4E3, ("mov", "byte ptr [r12], 0")),
            0x4E0: (0x4F0, ("mov", "dword ptr [r12 + 4], ebx")),
            0x4E9: (0x4F9, ("mov", "rax, r12")),
        },
        "RenderGraphOwner": {0: (0, ("mov", "rax, qword ptr [rcx + 0xe48]"))},
        "RecordFrame": {
            0x3E8: (0x3E8, ("mov", "r8, qword ptr [rbx + 0x480ad8]")),
            0x3F9: (0x3F9, ("mov", "rdx, qword ptr [rbx + 0x480ae0]")),
        },
        "ViewConfig": {0x21F: (0x21C, ("movsd", "xmm2, qword ptr [rcx + 0xd708]"))},
    },
    "instructions_2c": {
        "RecordFrame": {
            0xD4: (0xD4, ("lea", "r14, [rbx + 0x34a68]")),
            0x198: (0x198, ("mov", "rax, qword ptr [rbx + 0x358e0]")),
            0x1C2: (0x1C2, ("cmp", "qword ptr [rax + 0x480af0], 0")),
            0x345: (0x345, ("mov", "rbx, qword ptr [rbx + 0x358e0]")),
            0x3D8: (0x3D8, ("mov", "r10, qword ptr [rbx + 0x46a110]")),
            0x3E8: (0x3E8, ("mov", "r8, qword ptr [rbx + 0x480ad8]")),
            0x3F9: (0x3F9, ("mov", "rdx, qword ptr [rbx + 0x480ae0]")),
            0x45B: (0x45B, ("mov", "rcx, qword ptr [rbx + 0x46a110]")),
            0x484: (0x484, ("jne", "0x14086847f")),
            0x49E: (0x49E, ("mov", "qword ptr [rbx + 0x1340], rax")),
        },
        "ClientCreate": {
            0x186: (0x186, ("mov", "rcx, qword ptr [rip + 0x155357b]")),
            0x1BA: (0x1BA, ("mov", "qword ptr [rdi + 0x46a108], rax")),
            0x20B: (0x20B, ("mov", "qword ptr [rdi + 0x46a110], rax")),
        },
        "ClientTeardown": {
            0x4E6: (0x4E6, ("mov", "rdx, qword ptr [r14 + 0x46a110]")),
            0x4FC: (0x4FC, ("mov", "qword ptr [r14 + 0x46a110], rbx")),
            0x503: (0x503, ("mov", "rcx, qword ptr [r14 + 0x46a108]")),
            0x51B: (0x51B, ("mov", "rcx, qword ptr [r14 + 0x46a100]")),
        },
        "ViewConfig": {
            0x19E: (0x19B, ("mov", "dword ptr [rdi + 0xf4], r14d")),
            0x203: (0x200, ("mov", "rax, qword ptr [rip + 0x1d02cb1]")),
            0x20A: (0x207, ("mov", "rcx, qword ptr [rax + 0xc8]")),
            0x211: (0x20E, ("movss", "xmm6, dword ptr [rcx + 0xd718]")),
            0x219: (0x216, ("mov", "eax, dword ptr [rcx + 0xd710]")),
            0x21F: (0x21C, ("movsd", "xmm2, qword ptr [rcx + 0xd708]")),
            0x227: (0x224, ("movss", "xmm3, dword ptr [rcx + 0xd71c]")),
            0x22F: (0x22C, ("movss", "xmm5, dword ptr [rcx + 0xd720]")),
            0x237: (0x234, ("movss", "xmm1, dword ptr [rcx + 0xd714]")),
            0x23F: (0x23C, ("mulss", "xmm5, xmm0")),
            0x24C: (0x249, ("mulss", "xmm6, xmm0")),
            0x254: (0x251, ("mulss", "xmm3, xmm0")),
            0x258: (0x255, ("shufps", "xmm4, xmm4, 0x93")),
            0x26B: (0x268, ("shufps", "xmm4, xmm4, 0x39")),
            0x26F: (0x26C, ("unpcklps", "xmm0, xmm3")),
            0x272: (0x26F, ("movups", "xmmword ptr [rbx], xmm4")),
            0x27C: (0x279, ("movsd", "qword ptr [rbx + 0x10], xmm0")),
            0x289: (0x286, ("movss", "dword ptr [rbx + 0x18], xmm5")),
        },
        "Description": {
            0xB89: (0xB89, ("mov", "word ptr [rbp + 0xbbc], 0x100")),
            0xB92: (0xB92, ("lea", "rcx, [rbp + 0x310]")),
            0xB99: (0xB99, ("mov", "byte ptr [rbp + 0xbd4], al")),
            0xBF8: (0xBF8, ("mov", "dword ptr [rbp + 0xbd8], eax")),
            0xC05: (0xC05, ("movups", "xmmword ptr [rbp + 0xb50], xmm0")),
            0xC0C: (0xC0C, ("mov", "dword ptr [rbp + 0xbdc], eax")),
            0xC20: (0xC20, ("movss", "dword ptr [rbp + 0xbcc], xmm0")),
            0xC28: (0xC28, ("movsd", "qword ptr [rbp + 0xb60], xmm1")),
            0xC30: (0xC30, ("mov", "dword ptr [rbp + 0xb68], eax")),
            0xC55: (0xC55, ("movups", "xmmword ptr [rbp + 0xb7c], xmm0")),
            0xC84: (0xC84, ("movups", "xmmword ptr [rbp + 0xb8c], xmm0")),
            0xC8E: (0xC8E, ("movups", "xmmword ptr [rbp + 0xb6c], xmm1")),
            0xCA8: (0xCA8, ("mov", "dword ptr [rbp + 0xb9c], ecx")),
            0xD40: (0xD40, ("movzx", "ecx, byte ptr [r15 + 0x1108]")),
            0xD48: (0xD48, ("mov", "dword ptr [rbp + 0xbc8], eax")),
            0xD55: (0xD55, ("mov", "dword ptr [rbp + 0xbc4], eax")),
            0xD62: (0xD62, ("mov", "dword ptr [rbp + 0xbc0], eax")),
            0xDC5: (0xDC5, ("movups", "xmmword ptr [rbp + 0xbac], xmm0")),
        },
        "InnerRender": {0x13A: (0x13C, ("mov", "rcx, rdi"))},
    },
    "instructions_3": {
        "VulkanCreateTexture": {
            0x4E9: (0x4E9, ("mov", "rax, qword ptr [r13 + 0x7e8]")),
            0x4F4: (0x4F4, ("mov", "rcx, qword ptr [r13 + 0x800]")),
            0x510: (0x510, ("je", "0x141009718")),
        },
        "VulkanBackendInit": {0x17: (0x17, ("lea", "rax, [rip + 0xe1d6b2]"))},
        "VulkanBackendCreate": {0x36: (0x36, ("mov", "edx, 0x3168"))},
        "CreateTextureThunk": {0: (0, ("add", "rcx, 0x16a8")), 7: (7, ("jmp", "0x1410091a0"))},
        "VkFormatOf": {7: (7, ("ja", "0x14101e45e"))},
    },
    "calls": {
        "Destroy": {0x2E: (0x2E, 0x244A10), 0x48: (0x48, 0x246370), 0x51: (0x51, 0xF6D90)},
        "Render": {0x6E3: (0x6E3, 0xF7EB0)},
        "AppearancePrefix": {0x7C: (0x7C, 0x460810)},
        "RecordFrame": {0x7C: (0x7C, 0xFF620), 0x44A: (0x44A, 0x246370), 0x474: (0x474, 0x2455A0), 0x5F3: (0x5F3, 0x10BA90)},
        "LocalProducer": {
            0x79: (0x79, 0x3C0810),
            0x92: (0x92, 0x12513B0),
            0x2C9: (0x2C9, 0x388BA0),
            0x2FE: (0x2FE, 0x1250A70),
        },
        "StockTarget": {
            0xF5: (0xF5, 0x90AE70),
            0x11D: (0x11D, 0x90E170),
            0x12D: (0x12D, 0x1053B90),
            0x1D5: (0x1D5, 0x90E170),
            0x1E4: (0x1E4, 0x1055C70),
        },
    },
    "calls_2c": {
        "ClientCreate": {0x181: (0x181, 0x253200), 0x1CB: (0x1CB, 0x244150)},
        "ClientTeardown": {0x4F7: (0x4F7, 0x2448E0), 0x50F: (0x50F, 0x253370)},
        "RecordFrame": {0x47D: (0x47D, 0x1058460), 0x499: (0x499, 0x1057BA0)},
        "InnerRender": {0x13D: (0x13F, 0x1057A40)},
    },
    "calls_3": {
        "ImageAllocate": {0x8E: (0x8E, 0x1009D60)},
        "TextureCreate": {0x1B: (0x1B, 0x10097D0)},
        "VulkanCreateTexture": {0x1F: (0x1F, 0x101DE80)},
        "ImageRelease": {0xD2: (0xD2, 0x1011C50)},
        "VulkanBackendCreate": {0x5C: (0x5C, 0xFE6CD0), 0x75: (0x75, 0xFF41D0)},
    },
    "constants_2c": {
        "scene.view": 0xA8,
        "app.options": 0x34A68,
        "app.client_host": 0x358E0,
        "client.started": 0x480AF0,
        "client.preview": 0x46A110,
        "client.time": 0x480AD8,
        "client.time_prev": 0x480AE0,
        "client.color_helper": 0x46A108,
    },
    "constants_3": {"backend.vulkan": 0x16A8, "vulkan.dispatch": 0x7E8, "vulkan.device": 0x800},
    "producer_stores": {
        0x30E: ("mov", "dword ptr [rax + 0x1134], ecx", "P+0x1134 prefix mask"),
        0x31F: ("mov", "dword ptr [rax + 0x1138], ecx", "P+0x1138 selection mask"),
        0x332: ("movups", "xmmword ptr [rcx + 0x1108], xmm0", "P+0x1108..0x1117 CharacterSetup"),
        0x33D: ("movups", "xmmword ptr [rcx + 0x1118], xmm1", "P+0x1118..0x1127 CharacterSetup"),
        0x349: ("movsd", "qword ptr [rcx + 0x1128], xmm0", "P+0x1128..0x112f CharacterSetup"),
        0x354: ("mov", "dword ptr [rcx + 0x1130], eax", "P+0x1130..0x1133 CharacterSetup"),
    },
    "values": {
        "layout": {
            "bundle.full": 0xD708,
            "play.prefix": 0x8C8,
            "play.prefix_mask": 0x1134,
            "play.selection_mask": 0x1138,
            "play.setup": 0x1108,
            "play.hair_color": 0x111C,
            "play.beard_color": 0x1120,
        },
        "description.frame": 0x310,
        "factory.size": 0x511,
        "vtable.submit": (0x170, 0x1037570),
        "vtable.begin": (0x160, 0xFEBEE0),
        "allocate.error_load": ("movups", "xmm0, xmmword ptr [rip + 0xdb7a46]"),
    },
    "queue": {
        0xFFC476: ("mov", "eax, dword ptr [rdi + 0x15d0]"),
        0xFFC48B: ("mov", "dword ptr [rdi + 0x15dc], eax"),
        0x102D758: ("mov", "edi, dword ptr [rdx + rax*4 + 0xe30]"),
        0x102D7B5: ("call", "r10"),
        0x102D4FE: ("movzx", "esi, byte ptr [r15 + 0x1548]"),
        0x102D506: ("lea", "rdi, [r15 + 0xd48]"),
        0x102D53F: ("mov", "rcx, qword ptr [rdi + 8]"),
        0x1014566: ("lea", "rbx, [r12 + 0xd50]"),
        0x10145A1: ("mov", "rcx, qword ptr [rbx]"),
        0x101479B: ("mov", "edi, dword ptr [rax + 0xe3c]"),
        0x10147BA: ("call", "rax"),
        0x100947D: ("mov", "qword ptr [rbp - 0x14], r14"),
        0x10094AF: ("je", "0x1410094d5"),
    },
    "frames": {
        0xFF484C: ("mov", "dword ptr [rbp - 0x40], 2"),
        0xFF4853: ("call", "0x140ff5740"),
        0xFF57A7: ("mov", "ebx, dword ptr [rdx + 0x30]"),
        0xFF57CC: ("imul", "rdx, rbx, 0x5dc8"),
        0xFF57ED: ("lea", "rsi, [rdi + 0x48]"),
        0xFF57FC: ("mov", "qword ptr [rsi], rbx"),
        0xFEBF2C: ("mov", "eax, dword ptr [r14 + 0x1640]"),
        0xFEBF33: ("lea", "rcx, [r14 + 0x15f0]"),
        0xFEBF3C: ("div", "qword ptr [r14 + 0x1638]"),
        0xFEBF43: ("imul", "rbx, rdx, 0x5dc8"),
        0xFEBF62: ("call", "0x141043c80"),
        0x1043CBD: ("lea", "rax, [rcx + 0xa0]"),
        0x1043CEA: ("mov", "r9, qword ptr [rax + 0x1a0]"),
        0x1043CF1: ("call", "r9"),
        0x914BE0: ("call", "0x1409097a0"),
        0x909801: ("call", "0x140fec650"),
        0xFEC668: ("call", "qword ptr [rax + 0x160]"),
        0x914EC1: ("call", "r8"),
        0x9150B7: ("call", "0x141037660"),
        0x103777D: ("call", "qword ptr [rax + 0x170]"),
        0x10375AE: ("call", "0x141013b40"),
        0x10143BA: ("call", "0x14102cad0"),
    },
}
# ---- client 27093864 (12360f80, hotfix): 27063612's code moved; every offset, layout value and instruction as there,
# the addresses and rip/branch operands of this exe (derived from DELTA_27063612 and checked by this test) ----
DELTA_27093864 = {
    "steam": 27093864,
    "entries": {
        "Factory": 0x244280,
        "Destroy": 0x244A10,
        "Update": 0x2464A0,
        "Render": 0x2456D0,
        "EquipmentSelection": 0x388CD0,
        "AppearancePrefix": 0x124FFF0,
        "ImageAllocate": 0x1054420,
        "ImageRelease": 0x1056500,
        "RenderGraphOwner": 0x90E270,
        "ImageFormat": 0x90AF70,
        "RecordFrame": 0x867F90,
        "RecordHook": 0x86857F,
        "FrameFinalize": 0x10B980,
        "LocalProducer": 0x38D7E0,
        "StockTarget": 0x85EC10,
        "Description": 0xBB81C0,
        "ViewConfig": 0xB79B60,
        "PredicateResult": 0x38D877,
        "ClientCreate": 0x852100,
        "ClientTeardown": 0x8546F0,
        "TeardownHook": 0x854BD6,
        "VulkanCreateTexture": 0x1009A30,
        "VulkanBackendInit": 0xFE7560,
        "UiFrame": 0xBDC3D0,
        "UiSlotHook": 0xBDC3D0 + 0x47,
        "RendererInit": 0x1035B0,
    },
    "captured": {
        "SelectionTarget": 0x388CD0,
        "DegreesToRadians": 0x14054D8,
        "UiContext": 0x287B4C8,
        "AnimationGuidText": 0x1DC7AF0,
        "HashGuidText": 0x1DC7B18,
        "Gender0Guid": 0x1DC6A90,
        "Gender1Guid": 0x1DC6A80,
        "FactorySize": 0x1DA4708,
        "ImagePending": 0x1058CF0,
        "ImageSize": 0x1058430,
        "InnerRender": 0xF7DA0,
        "SceneRender": 0x12DCF0,
        "ImageFormatOf": 0x10582D0,
        "TextureCreate": 0x100A5F0,
        "BackendCreateTexture": 0x100A060,
        "VkFormatOf": 0x101E710,
        "VulkanBackendVtable": 0x1E033A0,
    },
    "static_only": {
        "TextureOf": 0x10580B0,
        "VulkanBackendCreate": 0x100B460,
        "DeviceFunctions": 0x1021040,
        "CreateTextureThunk": 0x1009A20,
        "TextureDestroy": 0x10124E0,
    },
    "at": {
        "Memset": 0x13FA3E0,
        "Iterator": 0x9C9170,
        "PrefixInit": 0x460940,
        "Predicate": 0x1250930,
        "DestroyDuplicate": 0x854CA0,
        "DestroyOther": 0x85E901,
        "ClientCreateCases": 0x8526D8,
        "CreateTextureView": 0x100A110,
        "FormatCases": 0x101ED10,
        "TextureTypeCases": 0x100A040,
        "IsCube": 0x8A80B0,
        "SampleIndex": 0x101C690,
        "SampleCases": 0x101C670,
        "LayoutTranslate": 0x101B730,
        "LayoutCases": 0x101B818,
        "OwnerCreate": 0x1053060,
    },
    "instructions": {
        "Factory": {
            0x2F3: (0x303, ("cmp", "byte ptr [rdi + 0x28], 0")),
            0x329: (0x339, ("mov", "rax, qword ptr [rdi + 0x20]")),
            0x332: (0x342, ("mov", "rdx, qword ptr [rdi + 8]")),
            0x4C7: (0x4D7, ("mov", "qword ptr [r12 + 8], r14")),
            0x4D3: (0x4E3, ("mov", "byte ptr [r12], 0")),
            0x4E0: (0x4F0, ("mov", "dword ptr [r12 + 4], ebx")),
            0x4E9: (0x4F9, ("mov", "rax, r12")),
        },
        "RenderGraphOwner": {0: (0, ("mov", "rax, qword ptr [rcx + 0xe48]"))},
        "RecordFrame": {
            0x3E8: (0x3E8, ("mov", "r8, qword ptr [rbx + 0x480ad8]")),
            0x3F9: (0x3F9, ("mov", "rdx, qword ptr [rbx + 0x480ae0]")),
        },
        "ViewConfig": {0x21F: (0x21C, ("movsd", "xmm2, qword ptr [rcx + 0xd708]"))},
    },
    "instructions_2c": {
        "RecordFrame": {
            0xD4: (0xD4, ("lea", "r14, [rbx + 0x34a68]")),
            0x198: (0x198, ("mov", "rax, qword ptr [rbx + 0x358e0]")),
            0x1C2: (0x1C2, ("cmp", "qword ptr [rax + 0x480af0], 0")),
            0x345: (0x345, ("mov", "rbx, qword ptr [rbx + 0x358e0]")),
            0x3D8: (0x3D8, ("mov", "r10, qword ptr [rbx + 0x46a110]")),
            0x3E8: (0x3E8, ("mov", "r8, qword ptr [rbx + 0x480ad8]")),
            0x3F9: (0x3F9, ("mov", "rdx, qword ptr [rbx + 0x480ae0]")),
            0x45B: (0x45B, ("mov", "rcx, qword ptr [rbx + 0x46a110]")),
            0x484: (0x484, ("jne", "0x14086857f")),
            0x49E: (0x49E, ("mov", "qword ptr [rbx + 0x1340], rax")),
        },
        "ClientCreate": {
            0x186: (0x186, ("mov", "rcx, qword ptr [rip + 0x155247b]")),
            0x1BA: (0x1BA, ("mov", "qword ptr [rdi + 0x46a108], rax")),
            0x20B: (0x20B, ("mov", "qword ptr [rdi + 0x46a110], rax")),
        },
        "ClientTeardown": {
            0x4E6: (0x4E6, ("mov", "rdx, qword ptr [r14 + 0x46a110]")),
            0x4FC: (0x4FC, ("mov", "qword ptr [r14 + 0x46a110], rbx")),
            0x503: (0x503, ("mov", "rcx, qword ptr [r14 + 0x46a108]")),
            0x51B: (0x51B, ("mov", "rcx, qword ptr [r14 + 0x46a100]")),
        },
        "ViewConfig": {
            0x19E: (0x19B, ("mov", "dword ptr [rdi + 0xf4], r14d")),
            0x203: (0x200, ("mov", "rax, qword ptr [rip + 0x1d01761]")),
            0x20A: (0x207, ("mov", "rcx, qword ptr [rax + 0xc8]")),
            0x211: (0x20E, ("movss", "xmm6, dword ptr [rcx + 0xd718]")),
            0x219: (0x216, ("mov", "eax, dword ptr [rcx + 0xd710]")),
            0x21F: (0x21C, ("movsd", "xmm2, qword ptr [rcx + 0xd708]")),
            0x227: (0x224, ("movss", "xmm3, dword ptr [rcx + 0xd71c]")),
            0x22F: (0x22C, ("movss", "xmm5, dword ptr [rcx + 0xd720]")),
            0x237: (0x234, ("movss", "xmm1, dword ptr [rcx + 0xd714]")),
            0x23F: (0x23C, ("mulss", "xmm5, xmm0")),
            0x24C: (0x249, ("mulss", "xmm6, xmm0")),
            0x254: (0x251, ("mulss", "xmm3, xmm0")),
            0x258: (0x255, ("shufps", "xmm4, xmm4, 0x93")),
            0x26B: (0x268, ("shufps", "xmm4, xmm4, 0x39")),
            0x26F: (0x26C, ("unpcklps", "xmm0, xmm3")),
            0x272: (0x26F, ("movups", "xmmword ptr [rbx], xmm4")),
            0x27C: (0x279, ("movsd", "qword ptr [rbx + 0x10], xmm0")),
            0x289: (0x286, ("movss", "dword ptr [rbx + 0x18], xmm5")),
        },
        "Description": {
            0xB89: (0xB89, ("mov", "word ptr [rbp + 0xbbc], 0x100")),
            0xB92: (0xB92, ("lea", "rcx, [rbp + 0x310]")),
            0xB99: (0xB99, ("mov", "byte ptr [rbp + 0xbd4], al")),
            0xBF8: (0xBF8, ("mov", "dword ptr [rbp + 0xbd8], eax")),
            0xC05: (0xC05, ("movups", "xmmword ptr [rbp + 0xb50], xmm0")),
            0xC0C: (0xC0C, ("mov", "dword ptr [rbp + 0xbdc], eax")),
            0xC20: (0xC20, ("movss", "dword ptr [rbp + 0xbcc], xmm0")),
            0xC28: (0xC28, ("movsd", "qword ptr [rbp + 0xb60], xmm1")),
            0xC30: (0xC30, ("mov", "dword ptr [rbp + 0xb68], eax")),
            0xC55: (0xC55, ("movups", "xmmword ptr [rbp + 0xb7c], xmm0")),
            0xC84: (0xC84, ("movups", "xmmword ptr [rbp + 0xb8c], xmm0")),
            0xC8E: (0xC8E, ("movups", "xmmword ptr [rbp + 0xb6c], xmm1")),
            0xCA8: (0xCA8, ("mov", "dword ptr [rbp + 0xb9c], ecx")),
            0xD40: (0xD40, ("movzx", "ecx, byte ptr [r15 + 0x1108]")),
            0xD48: (0xD48, ("mov", "dword ptr [rbp + 0xbc8], eax")),
            0xD55: (0xD55, ("mov", "dword ptr [rbp + 0xbc4], eax")),
            0xD62: (0xD62, ("mov", "dword ptr [rbp + 0xbc0], eax")),
            0xDC5: (0xDC5, ("movups", "xmmword ptr [rbp + 0xbac], xmm0")),
        },
        "InnerRender": {0x13A: (0x13C, ("mov", "rcx, rdi"))},
    },
    "instructions_3": {
        "VulkanCreateTexture": {
            0x4E9: (0x4E9, ("mov", "rax, qword ptr [r13 + 0x7e8]")),
            0x4F4: (0x4F4, ("mov", "rcx, qword ptr [r13 + 0x800]")),
            0x510: (0x510, ("je", "0x141009fa8")),
        },
        "VulkanBackendInit": {0x17: (0x17, ("lea", "rax, [rip + 0xe1be22]"))},
        "VulkanBackendCreate": {0x36: (0x36, ("mov", "edx, 0x3168"))},
        "CreateTextureThunk": {0: (0, ("add", "rcx, 0x16a8")), 7: (7, ("jmp", "0x141009a30"))},
        "VkFormatOf": {7: (7, ("ja", "0x14101ecee"))},
    },
    "calls": {
        "Destroy": {0x2E: (0x2E, 0x244B40), 0x48: (0x48, 0x2464A0), 0x51: (0x51, 0xF6C80)},
        "Render": {0x6E3: (0x6E3, 0xF7DA0)},
        "AppearancePrefix": {0x7C: (0x7C, 0x460940)},
        "RecordFrame": {0x7C: (0x7C, 0xFF510), 0x44A: (0x44A, 0x2464A0), 0x474: (0x474, 0x2456D0), 0x5F3: (0x5F3, 0x10B980)},
        "LocalProducer": {
            0x79: (0x79, 0x3C0940),
            0x92: (0x92, 0x1250930),
            0x2C9: (0x2C9, 0x388CD0),
            0x2FE: (0x2FE, 0x124FFF0),
        },
        "StockTarget": {
            0xF5: (0xF5, 0x90AF70),
            0x11D: (0x11D, 0x90E270),
            0x12D: (0x12D, 0x1054420),
            0x1D5: (0x1D5, 0x90E270),
            0x1E4: (0x1E4, 0x1056500),
        },
    },
    "calls_2c": {
        "ClientCreate": {0x181: (0x181, 0x253330), 0x1CB: (0x1CB, 0x244280)},
        "ClientTeardown": {0x4F7: (0x4F7, 0x244A10), 0x50F: (0x50F, 0x2534A0)},
        "RecordFrame": {0x47D: (0x47D, 0x1058CF0), 0x499: (0x499, 0x1058430)},
        "InnerRender": {0x13D: (0x13F, 0x10582D0)},
    },
    "calls_3": {
        "ImageAllocate": {0x8E: (0x8E, 0x100A5F0)},
        "TextureCreate": {0x1B: (0x1B, 0x100A060)},
        "VulkanCreateTexture": {0x1F: (0x1F, 0x101E710)},
        "ImageRelease": {0xD2: (0xD2, 0x10124E0)},
        "VulkanBackendCreate": {0x5C: (0x5C, 0xFE7560), 0x75: (0x75, 0xFF4A60)},
    },
    "constants_2c": {
        "scene.view": 0xA8,
        "app.options": 0x34A68,
        "app.client_host": 0x358E0,
        "client.started": 0x480AF0,
        "client.preview": 0x46A110,
        "client.time": 0x480AD8,
        "client.time_prev": 0x480AE0,
        "client.color_helper": 0x46A108,
    },
    "constants_3": {"backend.vulkan": 0x16A8, "vulkan.dispatch": 0x7E8, "vulkan.device": 0x800},
    "producer_stores": {
        0x30E: ("mov", "dword ptr [rax + 0x1134], ecx", "P+0x1134 prefix mask"),
        0x31F: ("mov", "dword ptr [rax + 0x1138], ecx", "P+0x1138 selection mask"),
        0x332: ("movups", "xmmword ptr [rcx + 0x1108], xmm0", "P+0x1108..0x1117 CharacterSetup"),
        0x33D: ("movups", "xmmword ptr [rcx + 0x1118], xmm1", "P+0x1118..0x1127 CharacterSetup"),
        0x349: ("movsd", "qword ptr [rcx + 0x1128], xmm0", "P+0x1128..0x112f CharacterSetup"),
        0x354: ("mov", "dword ptr [rcx + 0x1130], eax", "P+0x1130..0x1133 CharacterSetup"),
    },
    "values": {
        "layout": {
            "bundle.full": 0xD708,
            "play.prefix": 0x8C8,
            "play.prefix_mask": 0x1134,
            "play.selection_mask": 0x1138,
            "play.setup": 0x1108,
            "play.hair_color": 0x111C,
            "play.beard_color": 0x1120,
        },
        "description.frame": 0x310,
        "factory.size": 0x511,
        "vtable.submit": (0x170, 0x1037E00),
        "vtable.begin": (0x160, 0xFEC770),
        "allocate.error_load": ("movups", "xmm0, xmmword ptr [rip + 0xdb61b6]"),
    },
    "queue": {
        0xFFCD06: ("mov", "eax, dword ptr [rdi + 0x15d0]"),
        0xFFCD1B: ("mov", "dword ptr [rdi + 0x15dc], eax"),
        0x102DFE8: ("mov", "edi, dword ptr [rdx + rax*4 + 0xe30]"),
        0x102E045: ("call", "r10"),
        0x102DD8E: ("movzx", "esi, byte ptr [r15 + 0x1548]"),
        0x102DD96: ("lea", "rdi, [r15 + 0xd48]"),
        0x102DDCF: ("mov", "rcx, qword ptr [rdi + 8]"),
        0x1014DF6: ("lea", "rbx, [r12 + 0xd50]"),
        0x1014E31: ("mov", "rcx, qword ptr [rbx]"),
        0x101502B: ("mov", "edi, dword ptr [rax + 0xe3c]"),
        0x101504A: ("call", "rax"),
        0x1009D0D: ("mov", "qword ptr [rbp - 0x14], r14"),
        0x1009D3F: ("je", "0x141009d65"),
    },
    "frames": {
        0xFF50DC: ("mov", "dword ptr [rbp - 0x40], 2"),
        0xFF50E3: ("call", "0x140ff5fd0"),
        0xFF6037: ("mov", "ebx, dword ptr [rdx + 0x30]"),
        0xFF605C: ("imul", "rdx, rbx, 0x5dc8"),
        0xFF607D: ("lea", "rsi, [rdi + 0x48]"),
        0xFF608C: ("mov", "qword ptr [rsi], rbx"),
        0xFEC7BC: ("mov", "eax, dword ptr [r14 + 0x1640]"),
        0xFEC7C3: ("lea", "rcx, [r14 + 0x15f0]"),
        0xFEC7CC: ("div", "qword ptr [r14 + 0x1638]"),
        0xFEC7D3: ("imul", "rbx, rdx, 0x5dc8"),
        0xFEC7F2: ("call", "0x141044510"),
        0x104454D: ("lea", "rax, [rcx + 0xa0]"),
        0x104457A: ("mov", "r9, qword ptr [rax + 0x1a0]"),
        0x1044581: ("call", "r9"),
        0x914CE0: ("call", "0x1409098a0"),
        0x909901: ("call", "0x140fecee0"),
        0xFECEF8: ("call", "qword ptr [rax + 0x160]"),
        0x914FC1: ("call", "r8"),
        0x9151B7: ("call", "0x141037ef0"),
        0x103800D: ("call", "qword ptr [rax + 0x170]"),
        0x1037E3E: ("call", "0x1410143d0"),
        0x1014C4A: ("call", "0x14102d360"),
    },
}
DELTA_27234833 = {
    "steam": 27234833,
    "entries": {
        "Factory": 0x244280,
        "Destroy": 0x244A10,
        "Update": 0x2464A0,
        "Render": 0x2456D0,
        "EquipmentSelection": 0x388DC0,
        "AppearancePrefix": 0x1250520,
        "ImageAllocate": 0x1054940,
        "ImageRelease": 0x1056A20,
        "RenderGraphOwner": 0x90E660,
        "ImageFormat": 0x90B360,
        "RecordFrame": 0x868380,
        "RecordHook": 0x86896F,
        "FrameFinalize": 0x10B9D0,
        "LocalProducer": 0x38D8D0,
        "StockTarget": 0x85F2E0,
        "Description": 0xBB8440,
        "ViewConfig": 0xB79DD0,
        "PredicateResult": 0x38D967,
        "ClientCreate": 0x8527D0,
        "ClientTeardown": 0x854DC0,
        "TeardownHook": 0x8552A6,
        "VulkanCreateTexture": 0x1009F50,
        "VulkanBackendInit": 0xFE7890,
        "UiFrame": 0xBDC650,
        "UiSlotHook": 0xBDC650 + 0x47,
        "RendererInit": 0x103600,
    },
    "captured": {
        "SelectionTarget": 0x388DC0,
        "DegreesToRadians": 0x14064D8,
        "UiContext": 0x287C4C8,
        "AnimationGuidText": 0x1DC8F20,
        "HashGuidText": 0x1DC8F48,
        "Gender0Guid": 0x1DC7EC0,
        "Gender1Guid": 0x1DC7EB0,
        "FactorySize": 0x1DA5B78,
        "ImagePending": 0x1059210,
        "ImageSize": 0x1058950,
        "InnerRender": 0xF7DF0,
        "SceneRender": 0x12DD40,
        "ImageFormatOf": 0x10587F0,
        "TextureCreate": 0x100AB10,
        "BackendCreateTexture": 0x100A580,
        "VkFormatOf": 0x101EC30,
        "VulkanBackendVtable": 0x1E047C0,
    },
    "static_only": {
        "TextureOf": 0x10585D0,
        "VulkanBackendCreate": 0x100B980,
        "DeviceFunctions": 0x1021560,
        "CreateTextureThunk": 0x1009F40,
        "TextureDestroy": 0x1012A00,
    },
    "at": {
        "Memset": 0x13FA920,
        "Iterator": 0x9C93E0,
        "PrefixInit": 0x460FF0,
        "Predicate": 0x1250E60,
        "DestroyDuplicate": 0x855370,
        "DestroyOther": 0x85EFD1,
        "ClientCreateCases": 0x852DA8,
        "CreateTextureView": 0x100A630,
        "FormatCases": 0x101F230,
        "TextureTypeCases": 0x100A560,
        "IsCube": 0x8A84A0,
        "SampleIndex": 0x101CBB0,
        "SampleCases": 0x101CB90,
        "LayoutTranslate": 0x101BC50,
        "LayoutCases": 0x101BD38,
        "OwnerCreate": 0x1053580,
    },
    "instructions": {
        "Factory": {
            0x2F3: (0x303, ("cmp", "byte ptr [rdi + 0x28], 0")),
            0x329: (0x339, ("mov", "rax, qword ptr [rdi + 0x20]")),
            0x332: (0x342, ("mov", "rdx, qword ptr [rdi + 8]")),
            0x4C7: (0x4D7, ("mov", "qword ptr [r12 + 8], r14")),
            0x4D3: (0x4E3, ("mov", "byte ptr [r12], 0")),
            0x4E0: (0x4F0, ("mov", "dword ptr [r12 + 4], ebx")),
            0x4E9: (0x4F9, ("mov", "rax, r12")),
        },
        "RenderGraphOwner": {0: (0, ("mov", "rax, qword ptr [rcx + 0xe48]"))},
        "RecordFrame": {
            0x3E8: (0x3E8, ("mov", "r8, qword ptr [rbx + 0x480ad8]")),
            0x3F9: (0x3F9, ("mov", "rdx, qword ptr [rbx + 0x480ae0]")),
        },
        "ViewConfig": {0x21F: (0x21C, ("movsd", "xmm2, qword ptr [rcx + 0xd708]"))},
    },
    "instructions_2c": {
        "RecordFrame": {
            0xD4: (0xD4, ("lea", "r14, [rbx + 0x34a68]")),
            0x198: (0x198, ("mov", "rax, qword ptr [rbx + 0x358e0]")),
            0x1C2: (0x1C2, ("cmp", "qword ptr [rax + 0x480af0], 0")),
            0x345: (0x345, ("mov", "rbx, qword ptr [rbx + 0x358e0]")),
            0x3D8: (0x3D8, ("mov", "r10, qword ptr [rbx + 0x46a110]")),
            0x3E8: (0x3E8, ("mov", "r8, qword ptr [rbx + 0x480ad8]")),
            0x3F9: (0x3F9, ("mov", "rdx, qword ptr [rbx + 0x480ae0]")),
            0x45B: (0x45B, ("mov", "rcx, qword ptr [rbx + 0x46a110]")),
            0x484: (0x484, ("jne", "0x14086896f")),
            0x49E: (0x49E, ("mov", "qword ptr [rbx + 0x1340], rax")),
        },
        "ClientCreate": {
            0x186: (0x186, ("mov", "rcx, qword ptr [rip + 0x155321b]")),
            0x1BA: (0x1BA, ("mov", "qword ptr [rdi + 0x46a108], rax")),
            0x20B: (0x20B, ("mov", "qword ptr [rdi + 0x46a110], rax")),
        },
        "ClientTeardown": {
            0x4E6: (0x4E6, ("mov", "rdx, qword ptr [r14 + 0x46a110]")),
            0x4FC: (0x4FC, ("mov", "qword ptr [r14 + 0x46a110], rbx")),
            0x503: (0x503, ("mov", "rcx, qword ptr [r14 + 0x46a108]")),
            0x51B: (0x51B, ("mov", "rcx, qword ptr [r14 + 0x46a100]")),
        },
        "ViewConfig": {
            0x19E: (0x19B, ("mov", "dword ptr [rdi + 0xf4], r14d")),
            0x203: (0x200, ("mov", "rax, qword ptr [rip + 0x1d024f1]")),
            0x20A: (0x207, ("mov", "rcx, qword ptr [rax + 0xc8]")),
            0x211: (0x20E, ("movss", "xmm6, dword ptr [rcx + 0xd718]")),
            0x219: (0x216, ("mov", "eax, dword ptr [rcx + 0xd710]")),
            0x21F: (0x21C, ("movsd", "xmm2, qword ptr [rcx + 0xd708]")),
            0x227: (0x224, ("movss", "xmm3, dword ptr [rcx + 0xd71c]")),
            0x22F: (0x22C, ("movss", "xmm5, dword ptr [rcx + 0xd720]")),
            0x237: (0x234, ("movss", "xmm1, dword ptr [rcx + 0xd714]")),
            0x23F: (0x23C, ("mulss", "xmm5, xmm0")),
            0x24C: (0x249, ("mulss", "xmm6, xmm0")),
            0x254: (0x251, ("mulss", "xmm3, xmm0")),
            0x258: (0x255, ("shufps", "xmm4, xmm4, 0x93")),
            0x26B: (0x268, ("shufps", "xmm4, xmm4, 0x39")),
            0x26F: (0x26C, ("unpcklps", "xmm0, xmm3")),
            0x272: (0x26F, ("movups", "xmmword ptr [rbx], xmm4")),
            0x27C: (0x279, ("movsd", "qword ptr [rbx + 0x10], xmm0")),
            0x289: (0x286, ("movss", "dword ptr [rbx + 0x18], xmm5")),
        },
        "Description": {
            0xB89: (0xB89, ("mov", "word ptr [rbp + 0xbbc], 0x100")),
            0xB92: (0xB92, ("lea", "rcx, [rbp + 0x310]")),
            0xB99: (0xB99, ("mov", "byte ptr [rbp + 0xbd4], al")),
            0xBF8: (0xBF8, ("mov", "dword ptr [rbp + 0xbd8], eax")),
            0xC05: (0xC05, ("movups", "xmmword ptr [rbp + 0xb50], xmm0")),
            0xC0C: (0xC0C, ("mov", "dword ptr [rbp + 0xbdc], eax")),
            0xC20: (0xC20, ("movss", "dword ptr [rbp + 0xbcc], xmm0")),
            0xC28: (0xC28, ("movsd", "qword ptr [rbp + 0xb60], xmm1")),
            0xC30: (0xC30, ("mov", "dword ptr [rbp + 0xb68], eax")),
            0xC55: (0xC55, ("movups", "xmmword ptr [rbp + 0xb7c], xmm0")),
            0xC84: (0xC84, ("movups", "xmmword ptr [rbp + 0xb8c], xmm0")),
            0xC8E: (0xC8E, ("movups", "xmmword ptr [rbp + 0xb6c], xmm1")),
            0xCA8: (0xCA8, ("mov", "dword ptr [rbp + 0xb9c], ecx")),
            0xD40: (0xD40, ("movzx", "ecx, byte ptr [r15 + 0x1108]")),
            0xD48: (0xD48, ("mov", "dword ptr [rbp + 0xbc8], eax")),
            0xD55: (0xD55, ("mov", "dword ptr [rbp + 0xbc4], eax")),
            0xD62: (0xD62, ("mov", "dword ptr [rbp + 0xbc0], eax")),
            0xDC5: (0xDC5, ("movups", "xmmword ptr [rbp + 0xbac], xmm0")),
        },
        "InnerRender": {0x13A: (0x13C, ("mov", "rcx, rdi"))},
    },
    "instructions_3": {
        "VulkanCreateTexture": {
            0x4E9: (0x4E9, ("mov", "rax, qword ptr [r13 + 0x7e8]")),
            0x4F4: (0x4F4, ("mov", "rcx, qword ptr [r13 + 0x800]")),
            0x510: (0x510, ("je", "0x14100a4c8")),
        },
        "VulkanBackendInit": {0x17: (0x17, ("lea", "rax, [rip + 0xe1cf12]"))},
        "VulkanBackendCreate": {0x36: (0x36, ("mov", "edx, 0x3168"))},
        "CreateTextureThunk": {0: (0, ("add", "rcx, 0x16a8")), 7: (7, ("jmp", "0x141009f50"))},
        "VkFormatOf": {7: (7, ("ja", "0x14101f20e"))},
    },
    "calls": {
        "Destroy": {0x2E: (0x2E, 0x244B40), 0x48: (0x48, 0x2464A0), 0x51: (0x51, 0xF6CD0)},
        "Render": {0x6E3: (0x6E3, 0xF7DF0)},
        "AppearancePrefix": {0x7C: (0x7C, 0x460FF0)},
        "RecordFrame": {0x7C: (0x7C, 0xFF560), 0x44A: (0x44A, 0x2464A0), 0x474: (0x474, 0x2456D0), 0x5F3: (0x5F3, 0x10B9D0)},
        "LocalProducer": {
            0x79: (0x79, 0x3C0AA0),
            0x92: (0x92, 0x1250E60),
            0x2C9: (0x2C9, 0x388DC0),
            0x2FE: (0x2FE, 0x1250520),
        },
        "StockTarget": {
            0xF5: (0xF5, 0x90B360),
            0x11D: (0x11D, 0x90E660),
            0x12D: (0x12D, 0x1054940),
            0x1D5: (0x1D5, 0x90E660),
            0x1E4: (0x1E4, 0x1056A20),
        },
    },
    "calls_2c": {
        "ClientCreate": {0x181: (0x181, 0x253330), 0x1CB: (0x1CB, 0x244280)},
        "ClientTeardown": {0x4F7: (0x4F7, 0x244A10), 0x50F: (0x50F, 0x2534A0)},
        "RecordFrame": {0x47D: (0x47D, 0x1059210), 0x499: (0x499, 0x1058950)},
        "InnerRender": {0x13D: (0x13F, 0x10587F0)},
    },
    "calls_3": {
        "ImageAllocate": {0x8E: (0x8E, 0x100AB10)},
        "TextureCreate": {0x1B: (0x1B, 0x100A580)},
        "VulkanCreateTexture": {0x1F: (0x1F, 0x101EC30)},
        "ImageRelease": {0xD2: (0xD2, 0x1012A00)},
        "VulkanBackendCreate": {0x5C: (0x5C, 0xFE7890), 0x75: (0x75, 0xFF4D90)},
    },
    "constants_2c": {
        "scene.view": 0xA8,
        "app.options": 0x34A68,
        "app.client_host": 0x358E0,
        "client.started": 0x480AF0,
        "client.preview": 0x46A110,
        "client.time": 0x480AD8,
        "client.time_prev": 0x480AE0,
        "client.color_helper": 0x46A108,
    },
    "constants_3": {"backend.vulkan": 0x16A8, "vulkan.dispatch": 0x7E8, "vulkan.device": 0x800},
    "producer_stores": {
        0x30E: ("mov", "dword ptr [rax + 0x1134], ecx", "P+0x1134 prefix mask"),
        0x31F: ("mov", "dword ptr [rax + 0x1138], ecx", "P+0x1138 selection mask"),
        0x332: ("movups", "xmmword ptr [rcx + 0x1108], xmm0", "P+0x1108..0x1117 CharacterSetup"),
        0x33D: ("movups", "xmmword ptr [rcx + 0x1118], xmm1", "P+0x1118..0x1127 CharacterSetup"),
        0x349: ("movsd", "qword ptr [rcx + 0x1128], xmm0", "P+0x1128..0x112f CharacterSetup"),
        0x354: ("mov", "dword ptr [rcx + 0x1130], eax", "P+0x1130..0x1133 CharacterSetup"),
    },
    "values": {
        "layout": {
            "bundle.full": 0xD708,
            "play.prefix": 0x8C8,
            "play.prefix_mask": 0x1134,
            "play.selection_mask": 0x1138,
            "play.setup": 0x1108,
            "play.hair_color": 0x111C,
            "play.beard_color": 0x1120,
        },
        "description.frame": 0x310,
        "factory.size": 0x511,
        "vtable.submit": (0x170, 0x1038320),
        "vtable.begin": (0x160, 0xFECAA0),
        "allocate.error_load": ("movups", "xmm0, xmmword ptr [rip + 0xdb70f6]"),
    },
    "queue": {
        0xFFD236: ("mov", "eax, dword ptr [rdi + 0x15d0]"),
        0xFFD24B: ("mov", "dword ptr [rdi + 0x15dc], eax"),
        0x102E508: ("mov", "edi, dword ptr [rdx + rax*4 + 0xe30]"),
        0x102E565: ("call", "r10"),
        0x102E2AE: ("movzx", "esi, byte ptr [r15 + 0x1548]"),
        0x102E2B6: ("lea", "rdi, [r15 + 0xd48]"),
        0x102E2EF: ("mov", "rcx, qword ptr [rdi + 8]"),
        0x1015316: ("lea", "rbx, [r12 + 0xd50]"),
        0x1015351: ("mov", "rcx, qword ptr [rbx]"),
        0x101554B: ("mov", "edi, dword ptr [rax + 0xe3c]"),
        0x101556A: ("call", "rax"),
        0x100A22D: ("mov", "qword ptr [rbp - 0x14], r14"),
        0x100A25F: ("je", "0x14100a285"),
    },
    "frames": {
        0xFF540C: ("mov", "dword ptr [rbp - 0x40], 2"),
        0xFF5413: ("call", "0x140ff6300"),
        0xFF6367: ("mov", "ebx, dword ptr [rdx + 0x30]"),
        0xFF638C: ("imul", "rdx, rbx, 0x5dc8"),
        0xFF63AD: ("lea", "rsi, [rdi + 0x48]"),
        0xFF63BC: ("mov", "qword ptr [rsi], rbx"),
        0xFECAEC: ("mov", "eax, dword ptr [r14 + 0x1640]"),
        0xFECAF3: ("lea", "rcx, [r14 + 0x15f0]"),
        0xFECAFC: ("div", "qword ptr [r14 + 0x1638]"),
        0xFECB03: ("imul", "rbx, rdx, 0x5dc8"),
        0xFECB22: ("call", "0x141044a30"),
        0x1044A6D: ("lea", "rax, [rcx + 0xa0]"),
        0x1044A9A: ("mov", "r9, qword ptr [rax + 0x1a0]"),
        0x1044AA1: ("call", "r9"),
        0x9150D0: ("call", "0x140909c90"),
        0x909CF1: ("call", "0x140fed210"),
        0xFED228: ("call", "qword ptr [rax + 0x160]"),
        0x9153B1: ("call", "r8"),
        0x9155A7: ("call", "0x141038410"),
        0x103852D: ("call", "qword ptr [rax + 0x170]"),
        0x103835E: ("call", "0x1410148f0"),
        0x101516A: ("call", "0x14102d880"),
    },
}
# Hotfix 9. Reuse 27234833's unchanged instruction, layout and store expectations. The renderer's
# getter changed one field offset. The preview calls the getter, including in both StockTarget paths.
DELTA_27410447 = {
    **DELTA_27234833,
    "steam": 27410447,
    "entries": {
        **DELTA_27234833["entries"],
        "AppearancePrefix": 0x1250770, "ImageAllocate": 0x1054A10, "ImageRelease": 0x1056AF0,
        "RenderGraphOwner": 0x90E6F0, "ImageFormat": 0x90B3F0,
        "RecordFrame": 0x868410, "RecordHook": 0x8689FF, "StockTarget": 0x85F370,
        "Description": 0xBB8510, "ViewConfig": 0xB79EA0,
        "ClientCreate": 0x852860, "ClientTeardown": 0x854E50, "TeardownHook": 0x855336,
        "VulkanCreateTexture": 0x100A020, "VulkanBackendInit": 0xFE7960,
        "UiFrame": 0xBDC720, "UiSlotHook": 0xBDC767,
    },
    "captured": {
        **DELTA_27234833["captured"],
        "DegreesToRadians": 0x1406518, "UiContext": 0x287C4D8,
        "AnimationGuidText": 0x1DC8FA0, "HashGuidText": 0x1DC8FC8,
        "Gender0Guid": 0x1DC7F40, "Gender1Guid": 0x1DC7F30,
        "FactorySize": 0x1DA5BF8, "ImagePending": 0x10592E0, "ImageSize": 0x1058A20, "ImageFormatOf": 0x10588C0,
        "TextureCreate": 0x100ABE0, "BackendCreateTexture": 0x100A650, "VkFormatOf": 0x101ED00,
        "VulkanBackendVtable": 0x1E04840,
    },
    "static_only": {
        "TextureOf": 0x10586A0, "VulkanBackendCreate": 0x100BA50, "DeviceFunctions": 0x1021630,
        "CreateTextureThunk": 0x100A010, "TextureDestroy": 0x1012AD0,
    },
    "at": {
        "Memset": 0x13FAB80, "Iterator": 0x9C94B0, "PrefixInit": 0x460FF0, "Predicate": 0x12510B0,
        "DestroyDuplicate": 0x855400, "DestroyOther": 0x85F061, "ClientCreateCases": 0x852E38,
        "CreateTextureView": 0x100A700, "FormatCases": 0x101F300, "TextureTypeCases": 0x100A630,
        "IsCube": 0x8A8530, "SampleIndex": 0x101CC80, "SampleCases": 0x101CC60,
        "LayoutTranslate": 0x101BD20, "LayoutCases": 0x101BE08, "OwnerCreate": 0x1053650,
    },
    "instructions": {
        **DELTA_27234833["instructions"],
        "RenderGraphOwner": {0: (0, ("mov", "rax, qword ptr [rcx + 0xe50]"))},
    },
    "instructions_2c": {
        **DELTA_27234833["instructions_2c"],
        "RecordFrame": {
            **DELTA_27234833["instructions_2c"]["RecordFrame"],
            0x484: (0x484, ("jne", "0x1408689ff")),
        },
        "ClientCreate": {
            **DELTA_27234833["instructions_2c"]["ClientCreate"],
            0x186: (0x186, ("mov", "rcx, qword ptr [rip + 0x155320b]")),
        },
        "ViewConfig": {
            **DELTA_27234833["instructions_2c"]["ViewConfig"],
            0x203: (0x200, ("mov", "rax, qword ptr [rip + 0x1d02431]")),
        },
    },
    "instructions_3": {
        **DELTA_27234833["instructions_3"],
        "VulkanCreateTexture": {
            **DELTA_27234833["instructions_3"]["VulkanCreateTexture"],
            0x510: (0x510, ("je", "0x14100a598")),
        },
        "VulkanBackendInit": {0x17: (0x17, ("lea", "rax, [rip + 0xe1cec2]"))},
        "CreateTextureThunk": {0: (0, ("add", "rcx, 0x16a8")), 7: (7, ("jmp", "0x14100a020"))},
        "VkFormatOf": {7: (7, ("ja", "0x14101f2de"))},
    },
    "calls": {
        **DELTA_27234833["calls"],
        "LocalProducer": {
            0x79: (0x79, 0x3C0AA0), 0x92: (0x92, 0x12510B0), 0x2C9: (0x2C9, 0x388DC0), 0x2FE: (0x2FE, 0x1250770),
        },
        "StockTarget": {
            0xF5: (0xF5, 0x90B3F0), 0x11D: (0x11D, 0x90E6F0), 0x12D: (0x12D, 0x1054A10),
            0x1D5: (0x1D5, 0x90E6F0), 0x1E4: (0x1E4, 0x1056AF0),
        },
    },
    "calls_2c": {
        **DELTA_27234833["calls_2c"],
        "RecordFrame": {0x47D: (0x47D, 0x10592E0), 0x499: (0x499, 0x1058A20)},
        "InnerRender": {0x13D: (0x13F, 0x10588C0)},
    },
    "calls_3": {
        "ImageAllocate": {0x8E: (0x8E, 0x100ABE0)},
        "TextureCreate": {0x1B: (0x1B, 0x100A650)},
        "VulkanCreateTexture": {0x1F: (0x1F, 0x101ED00)},
        "ImageRelease": {0xD2: (0xD2, 0x1012AD0)},
        "VulkanBackendCreate": {0x5C: (0x5C, 0xFE7960), 0x75: (0x75, 0xFF4E60)},
    },
    "values": {
        **DELTA_27234833["values"],
        "vtable.submit": (0x170, 0x10383F0),
        "vtable.begin": (0x160, 0xFECB70),
        "allocate.error_load": ("movups", "xmm0, xmmword ptr [rip + 0xdb70a6]"),
    },
    "queue": {
        0xFFD306: ("mov", "eax, dword ptr [rdi + 0x15d0]"),
        0xFFD31B: ("mov", "dword ptr [rdi + 0x15dc], eax"),
        0x102E5D8: ("mov", "edi, dword ptr [rdx + rax*4 + 0xe30]"),
        0x102E635: ("call", "r10"),
        0x102E37E: ("movzx", "esi, byte ptr [r15 + 0x1548]"),
        0x102E386: ("lea", "rdi, [r15 + 0xd48]"),
        0x102E3BF: ("mov", "rcx, qword ptr [rdi + 8]"),
        0x10153E6: ("lea", "rbx, [r12 + 0xd50]"),
        0x1015421: ("mov", "rcx, qword ptr [rbx]"),
        0x101561B: ("mov", "edi, dword ptr [rax + 0xe3c]"),
        0x101563A: ("call", "rax"),
        0x100A2FD: ("mov", "qword ptr [rbp - 0x14], r14"),
        0x100A32F: ("je", "0x14100a355"),
    },
    "frames": {
        0xFF54DC: ("mov", "dword ptr [rbp - 0x40], 2"),
        0xFF54E3: ("call", "0x140ff63d0"),
        0xFF6437: ("mov", "ebx, dword ptr [rdx + 0x30]"),
        0xFF645C: ("imul", "rdx, rbx, 0x5dc8"),
        0xFF647D: ("lea", "rsi, [rdi + 0x48]"),
        0xFF648C: ("mov", "qword ptr [rsi], rbx"),
        0xFECBBC: ("mov", "eax, dword ptr [r14 + 0x1640]"),
        0xFECBC3: ("lea", "rcx, [r14 + 0x15f0]"),
        0xFECBCC: ("div", "qword ptr [r14 + 0x1638]"),
        0xFECBD3: ("imul", "rbx, rdx, 0x5dc8"),
        0xFECBF2: ("call", "0x141044b00"),
        0x1044B3D: ("lea", "rax, [rcx + 0xa0]"),
        0x1044B6A: ("mov", "r9, qword ptr [rax + 0x1a0]"),
        0x1044B71: ("call", "r9"),
        0x9151A0: ("call", "0x140909d20"),
        0x909D81: ("call", "0x140fed2e0"),
        0xFED2F8: ("call", "qword ptr [rax + 0x160]"),
        0x915481: ("call", "r8"),
        0x915677: ("call", "0x1410384e0"),
        0x10385FD: ("call", "qword ptr [rax + 0x170]"),
        0x103842E: ("call", "0x1410149c0"),
        0x101523A: ("call", "0x14102d950"),
    },
}
# The client builds this test measured; the feature's sigdb qualification names exactly these.
BUILDS = {CLIENT_26430625: {"steam": 26430625}, CLIENT_27054636: DELTA_27054636, CLIENT_27063612: DELTA_27063612,
          CLIENT_27093864: DELTA_27093864, CLIENT_27234833: DELTA_27234833, CLIENT_27410447: DELTA_27410447}


def build_facts(sha):
    """The complete facts of one measured client build: 26430625's tables with that build's differences applied."""
    delta = BUILDS[sha]

    def moved(table, key):
        for name, facts in delta.get(key, {}).items():  # a difference names a fact of 26430625's table, never a new one
            assert name in table and set(facts) <= set(table[name]), (key, name, set(facts) - set(table.get(name, {})))
        return {name: dict(delta.get(key, {}).get(name, {}).get(off, (off, fact)) for off, fact in facts.items())
                for name, facts in table.items()}
    for key, base in (("entries", ENTRIES), ("captured", CAPTURED), ("static_only", STATIC_ONLY), ("at", AT),
                      ("constants_2c", CONSTANTS_2C), ("constants_3", CONSTANTS_3), ("producer_stores", PRODUCER_STORE_GOLDEN)):
        assert set(delta.get(key, {})) <= set(base), (key, set(delta.get(key, {})) - set(base))
    return {
        "steam": delta["steam"],
        "entries": {**ENTRIES, **delta.get("entries", {})}, "captured": {**CAPTURED, **delta.get("captured", {})},
        "static_only": {**STATIC_ONLY, **delta.get("static_only", {})},
        "instructions": moved(INSTRUCTIONS, "instructions"), "calls": moved(CALLS, "calls"),
        "instructions_2c": moved(INSTRUCTIONS_2C, "instructions_2c"), "calls_2c": moved(CALLS_2C, "calls_2c"),
        "constants_2c": {**CONSTANTS_2C, **delta.get("constants_2c", {})},
        "instructions_3": moved(INSTRUCTIONS_3, "instructions_3"), "calls_3": moved(CALLS_3, "calls_3"),
        "constants_3": {**CONSTANTS_3, **delta.get("constants_3", {})},
        "producer_stores": {**PRODUCER_STORE_GOLDEN, **delta.get("producer_stores", {})},
        "at": {**AT, **delta.get("at", {})},
        "values": {**VALUES, **delta.get("values", {}),
                   "layout": {**VALUES["layout"], **delta.get("values", {}).get("layout", {})}},
        "queue": delta.get("queue", QUEUE), "frames": delta.get("frames", FRAMES),
    }


def memory_store(ins):
    return bool(ins.operands and ins.operands[0].type == X86_OP_MEM and
                (ins.operands[0].access & CS_AC_WRITE or ins.mnemonic in ("mov", "movups", "movsd", "movdqu")))


def changed(image, at, data):
    raw = bytearray(image.img)
    raw[at:at + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def cases(client, server):
    class CharacterPreviewSigdbTest(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.client, cls.server = Image(client), Image(server)
            with client.open("rb") as stream:
                cls.sha = hashlib.file_digest(stream, "sha256").hexdigest()
            if cls.sha not in BUILDS:
                measured = ", ".join(str(b["steam"]) for b in BUILDS.values())
                raise AssertionError(f"client {cls.sha[:8]} is not a build this test measured ({measured})")
            cls.F = build_facts(cls.sha)
            cls.E, cls.at, cls.v = cls.F["entries"], cls.F["at"], cls.F["values"]
            file = ROOT / "sigdb/symbols/client.d/character-preview.json"
            cls.doc = json.loads(file.read_text()) if file.exists() else {"symbols": {}, "constants": {}, "features": {}}
            cls.symbols, cls.constants, cls.features = Resolver(cls.client, cls.doc).run()
            cls.decoder = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.decoder.detail = True

        def need_resolution(self):
            if not self.features.get(FEATURE):
                self.skipTest("feature resolution is a prerequisite, asserted separately")

        def decode(self, name):
            F = self.F
            start = F["entries"][name] if name in F["entries"] else F["captured"][name] if name in F["captured"] else \
                F["static_only"][name]
            size = 0x1800 if name == "DeviceFunctions" else 0x1600  # the device-function loader's vkCreateImage block
            return {i.address - self.client.base - start: i for i in
                    self.decoder.disasm(self.client.img[start:start + size], self.client.base + start)}

        def test_producer_store_golden_and_gate_path_partition(self):
            code = self.decode("LocalProducer")
            actual = {off: (ins.mnemonic, ins.op_str) for off, ins in code.items() if 0x99 <= off <= 0x38E and memory_store(ins)}
            golden = self.F["producer_stores"]
            expected = {off: fact[:2] for off, fact in golden.items()}
            self.assertEqual(len(expected), 83)
            self.assertEqual(actual, expected)
            self.assertEqual((code[0x99].mnemonic, code[0x99].operands[0].imm),
                             ("je", self.client.base + self.E["LocalProducer"] + 0x35A))
            self.assertTrue(all(0x9F <= off < 0x35A for off in actual))
            self.assertEqual(sorted(off for off, fact in golden.items() if fact[2].startswith("P+")),
                             [0x30E, 0x31F, 0x332, 0x33D, 0x349, 0x354])
            self.assertEqual((code[0xBC].mnemonic, code[0xBC].op_str), ("lea", "rax, [rbp + 0x10]"))
            self.assertEqual((code[0xC0].mnemonic, code[0xC0].op_str), ("mov", "ecx, 2"))
            self.assertEqual((code[0xD2].mnemonic, code[0xD2].op_str), ("lea", "rax, [rax + 0x240]"))
            calls = {off: ins.operands[0].imm - self.client.base for off, ins in code.items()
                     if 0x99 <= off <= 0x38E and ins.mnemonic == "call"}
            it = self.at["Iterator"]
            self.assertEqual(calls, {0xB7: self.at["Memset"], 0x2C9: self.F["captured"]["SelectionTarget"],
                                     0x2FE: self.E["AppearancePrefix"], 0x368: it})
            # The false edge and successful refresh both join at +0x35a BEFORE the same iterator-advance call.
            iterator = list(self.decoder.disasm(self.client.img[it:it + 0x2F7], self.client.base + it))
            self.assertEqual({ins.address - self.client.base - it: (ins.mnemonic, ins.op_str)
                              for ins in iterator if memory_store(ins)}, ITERATOR_STORE_GOLDEN)
            self.assertEqual((code[0x360].mnemonic, code[0x360].op_str), ("lea", "rdx, [rsp + 0x30]"))
            by_address = {ins.address: ins for ins in iterator}
            self.assertEqual(by_address[self.client.base + it + 0xF].op_str, "r9, rcx")
            inc = by_address[self.client.base + it + 0x2C9]
            self.assertEqual((inc.mnemonic, inc.op_str), ("inc", "dword ptr [r9 + 8]"))

        def test_prefix_copy_source_and_initializer_stay_in_preview_fields(self):
            producer, screen = self.decode("LocalProducer"), self.decode("Description")
            self.assertEqual((producer[0x2D7].mnemonic, producer[0x2D7].op_str), ("mov", "rcx, qword ptr [rsp + 0x78]"))
            prefix = self.v["layout"]["play.prefix"]  # the play data's prefix: P+0x8c0 on 26430625, P+0x8c8 on 27054636
            self.assertEqual((producer[0x2E8].mnemonic, producer[0x2E8].op_str), ("add", f"rcx, {prefix:#x}"))
            self.assertEqual((screen[0xB9F].mnemonic, screen[0xB9F].op_str), ("lea", f"rdx, [r15 + {prefix:#x}]"))
            self.assertEqual((screen[0xBA6].mnemonic, screen[0xBA6].op_str), ("mov", "r8d, 0x840"))
            init = self.at["PrefixInit"]
            initializer = list(self.decoder.disasm(self.client.img[init:init + 0x62D], self.client.base + init))
            stores = [ins.operands[0] for ins in initializer if ins.mnemonic in ("movups", "movsd") and
                      ins.operands[0].type == X86_OP_MEM]
            self.assertEqual(len(stores), 144)
            self.assertTrue(all(self.decoder.reg_name(op.mem.base) == "rcx" and op.mem.index == 0 for op in stores))
            self.assertEqual([(op.mem.disp, op.size) for op in stores],
                             [(record * 0x58 + offset, size) for record in range(24)
                              for offset, size in ((0, 16), (0x10, 16), (0x20, 16), (0x30, 16), (0x40, 16), (0x50, 8))])
            self.assertEqual(max(op.mem.disp + op.size for op in stores), 0x840)
            self.assertFalse([ins for ins in initializer if ins.mnemonic == "call"])
            self.assertEqual(initializer[-1].mnemonic, "ret")

        def test_predicate_result_site_is_this_producer_only(self):
            definition = self.doc["symbols"].get("preview/PredicateResult")
            self.assertIsNotNone(definition, "new predicate-result site missing")
            spec = definition["find"][0]
            self.assertEqual(spec["scope"]["symbol"], "preview/LocalProducer")
            result = self.symbols["preview/PredicateResult"]
            self.assertEqual(result["rva"], self.E["LocalProducer"] + 0x97)
            code = self.decode("LocalProducer")
            self.assertEqual(code[0x92].address + code[0x92].size, self.client.base + result["rva"])
            self.assertEqual((code[0x97].mnemonic, code[0x97].op_str), ("test", "al, al"))
            self.assertNotEqual(result["rva"], self.at["Predicate"])  # never hook the shared predicate itself
            self.assertEqual(self.F["calls"]["LocalProducer"][0x92], self.at["Predicate"])

        def test_pinned_images(self):
            self.assertIn(self.sha, BUILDS)
            with server.open("rb") as stream:
                self.assertIn(hashlib.file_digest(stream, "sha256").hexdigest(), SERVERS)

        def test_composition_and_gate(self):
            tree = Tree(ROOT / "sigdb/symbols/client.json")
            self.assertFalse(tree.problems, tree.problems)
            self.assertEqual(self.doc.get("side"), "client")
            self.assertTrue(self.features.get(FEATURE), self.symbols)
            feature = self.doc["features"][FEATURE]
            self.assertEqual(set(feature["symbols"]), set(self.symbols))
            self.assertEqual(set(feature["constants"]), set(self.constants))
            server_tree = Tree(ROOT / "sigdb/symbols/server.json")
            self.assertNotIn(FEATURE, server_tree.doc["features"])
            for name in self.symbols:
                self.assertIn(name, tree.doc["symbols"] if name in self.doc["symbols"] else feature["symbols"])

        def test_equipped_subject_inputs(self):
            # The optional program site is independent of the local backend. The typed call takes the exact
            # selections, item registry and character preset registry used by the stock local producer.
            doc = json.loads((ROOT / "sigdb/symbols/client.d/character-preview-subject.json").read_text())
            feature = doc["features"]["ui.character_preview_subject_inputs"]
            builds = {row["exe_sha256"]: row for row in feature["qualification"]["builds"]}
            self.assertEqual(len(builds), len(feature["qualification"]["builds"]))
            self.assertEqual(set(builds), set(BUILDS) - {CLIENT_26430625})
            self.assertNotIn("ui.character_preview_subject_inputs", Tree(ROOT / "sigdb/symbols/server.json").doc["features"])
            srv_symbols, _, _ = Resolver(self.server, doc).run()
            self.assertFalse({name: res for name, res in srv_symbols.items() if res.get("ok")})
            if self.sha not in builds:
                self.assertEqual(BUILDS[self.sha]["steam"], 26430625)
                return
            self.assertEqual(builds[self.sha]["steam_build"], BUILDS[self.sha]["steam"])
            # Exercise the real composed client definitions. The lifetime observers share the typed
            # world sites, but have their own client-only qualification, independent of hosted worlds.
            _, (symbols, constants, features) = lifetime.resolve(self.client, "client")
            self.assertTrue(features["ui.character_preview_subject_inputs"])
            self.assertTrue(features["world.entity_incarnation"])
            self.assertTrue({lifetime.RETIRE, lifetime.EMPLACE} <= set(feature["symbols"]))
            retire, insert = (symbols[key]["rva"] for key in (lifetime.RETIRE, lifetime.EMPLACE))
            self.assertEqual(self.client.img[insert + 38], 0xe8)
            claim = insert + 43 + struct.unpack_from("<i", self.client.img, insert + 39)[0]
            for target, count in ((retire, 5), (insert, 2), (claim, 3)):
                self.assertEqual(len(lifetime.calls_to(self.client, target)), count)
                self.assertEqual(lifetime.jumps_to(self.client, target), [])
            for key in ("storage.kind", "spawn/storage.entity_map", "spawn/record.id"):
                self.assertEqual(builds[self.sha]["constants"][key], lifetime.PINS[key])
            self.assertTrue(symbols["preview/SubjectResolveReturn"].get("ok"), symbols)
            spec = doc["symbols"]["preview/SubjectResolveReturn"]["find"][0]
            pat, _, pat_size = parse(spec["pattern"])
            lo, hi = self.client.text_va, self.client.text_va + len(self.client.text)
            hits = Resolver(self.client, {}).scan(pat, lo, hi)
            self.assertEqual(len(hits), 1)
            # Negative mutation checks: missing pattern and ambiguous duplicate both fail SubjectResolveReturn.
            mut_miss, _, _ = Resolver(changed(self.client, hits[0], bytes([self.client.img[hits[0]] ^ 1])), doc).run()
            self.assertFalse(mut_miss["preview/SubjectResolveReturn"].get("ok"))
            dup_at = hi - pat_size if hits[0] + pat_size <= hi - pat_size else lo
            mut_dup, _, _ = Resolver(changed(self.client, dup_at, self.client.img[hits[0]:hits[0] + pat_size]), doc).run()
            self.assertFalse(mut_dup["preview/SubjectResolveReturn"].get("ok"))
            at = symbols["preview/SubjectResolveReturn"]["rva"]
            call = next(self.decoder.disasm(self.client.img[at-5:at], self.client.base + at - 5))
            self.assertEqual(call.mnemonic, "call")
            self.assertEqual(call.operands[0].imm - self.client.base, self.F["captured"]["SelectionTarget"])
            layout = {key: constants[key]["value"] for key in feature["constants"]}
            self.assertEqual(layout, builds[self.sha]["constants"])
            self.assertEqual(layout["preview/prefix.base"] + layout["preview/prefix.flag_disp"], 0x54)
            self.assertEqual([layout["preview/subject." + name] - layout["preview/subject.params"]
                              for name in ("setup", "items", "presets")], [32, 64, 80])
            self.assertEqual(self.client.img[at-9:at-5], (24).to_bytes(4, "little"))
            self.assertEqual(self.constants["preview/selection.count"]["value"], 24)
            self.assertEqual(self.constants["preview/prefix.stride"]["value"], 0x58)
            self.assertEqual(self.constants["preview/play.hair_color"]["value"] - self.constants["preview/play.setup"]["value"], 20)
            self.assertEqual(self.constants["preview/play.beard_color"]["value"] - self.constants["preview/play.setup"]["value"], 24)
            # Update's default prefix writes 0x3f800000 (1.0f) at record +0x44 while leaving the 16-byte GUID at +0 zero,
            # proving why subject::snapshot must check primary model GUID bytes (prefix_has_model) rather than any byte.
            update = self.decode("Update")
            self.assertTrue(any(ins.mnemonic == "mov" and ins.op_str == "dword ptr [rax + 8], 0x3f800000"
                                for off, ins in update.items() if off < 0x100))
            prefix = self.decode("AppearancePrefix")
            self.assertEqual(prefix[0x38].op_str, "xmmword ptr [rsp + 0x4c], xmm0")
            self.assertEqual(prefix[0x5d].op_str, "xmmword ptr [rsp + 0x84], xmm0")
            load = prefix[0x53]
            data = load.address + load.size + load.operands[1].mem.disp - self.client.base
            self.assertEqual(struct.unpack_from("<f", self.client.img, data + 12)[0], 1.0)
            # Destroy supplies valid=0 to Update. Hidden slots take the zero-GUID branch and changed
            # GUIDs release both mesh references before advancing to the next of 24 records.
            self.assertEqual(self.decode("Destroy")[0x1d].op_str, "ebx, ebx")
            self.assertEqual(update[0xc2a].mnemonic, "bt")
            self.assertEqual(update[0xc2d].operands[0].imm, update[0xc3b].address)
            self.assertEqual(update[0xc2f].op_str, "xmm0, xmmword ptr [r15 - 0x54]")
            self.assertEqual(update[0xc34].op_str, "xmm6, xmmword ptr [r15 - 0x44]")
            self.assertEqual((update[0xc3b].mnemonic, update[0xc3b].op_str), ("xorps", "xmm0, xmm0"))
            self.assertEqual(update[0xc3e].op_str, "xmm6, xmm6")
            self.assertEqual([update[off].mnemonic for off in (0xca6, 0xce4)], ["call", "call"])
            self.assertEqual(update[0xca6].operands[0].imm, update[0xce4].operands[0].imm)
            self.assertEqual([update[off].mnemonic for off in (0xd2f, 0xd9e)], ["call", "call"])
            self.assertEqual(update[0xd2f].operands[0].imm, update[0xd9e].operands[0].imm)
            self.assertEqual(update[0x1078].op_str, "r15, 0x58")
            self.assertEqual(update[0x1080].op_str, "r12, 0x18")
            self.assertEqual(update[0x1084].operands[0].imm, update[0xc20].address)

        def test_equipped_model_rig_fields(self):
            if self.sha == CLIENT_26430625:
                return  # local preview only
            sys.path.insert(0, str(ROOT / "tools/kfc"))
            from kfc.refl import TypeDb
            types = TypeDb.from_exe(client, cache=False)
            # Mirror the recording thread's kiln.types lookup, including the width and owner extent.
            for name in ("keen::RenderModel", "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"):
                ty = types.get(name)
                fields = [f for f in ty["fields"] if f["name"] == "hierarchy"]
                self.assertEqual(len(fields), 1, name)
                field = fields[0]
                self.assertEqual(types.resolve(types.get(field["type"]))["size"], 16)
                self.assertLessEqual(field["offset"] + 16, ty["size"])
            setup = types.get("keen::ecs::CharacterSetup")
            self.assertEqual(setup["size"], 44)
            members = {f["name"]: f["offset"] for f in types.all_fields(setup)}
            self.assertEqual([members[key] for key in ("gender", "hairColorId", "beardColorId")], [0, 20, 24])

        def test_measured_build_qualification(self):
            # kiln.preview installs only where KilnApi.feature("qualified/ui.character_preview_backend") is true: the
            # feature on (not held) and the running exe one of its qualification's builds with each of that build's
            # constants at exactly its measured value (sigdb::qualified). Those builds are exactly the ones this test
            # measured, and each entry lists every constant of the feature at its value on that exe: nothing about a
            # build is compiled into kiln-ui, and a build this test has not measured never qualifies.
            gate = self.doc["features"][FEATURE]["qualification"]
            self.assertEqual((gate["side"], gate["level"]), ("client", "static"))
            builds = {b["exe_sha256"]: b for b in gate["builds"]}
            self.assertEqual(len(builds), len(gate["builds"]))
            self.assertEqual(set(builds), set(BUILDS))
            self.assertEqual({sha: b["steam_build"] for sha, b in builds.items()},
                             {sha: delta["steam"] for sha, delta in BUILDS.items()})
            mine = builds[self.sha]
            feature = self.doc["features"][FEATURE]
            self.assertEqual(set(mine["constants"]), set(feature["constants"]))
            self.assertEqual(mine["constants"], {name: self.constants[name]["value"] for name in mine["constants"]})
            for name in FOLLOWED:  # the values the guards follow per build are pinned per build here
                self.assertIn(name, mine["constants"])
            for name, value in {**self.F["constants_2c"], **self.F["constants_3"], **self.v["layout"]}.items():
                if PREFIX + name in mine["constants"]:
                    with self.subTest(constant=name):
                        self.assertEqual(mine["constants"][PREFIX + name], value)

        def test_every_entry_and_capture_resolves_once(self):
            for name, want in {**self.F["entries"], **self.F["captured"]}.items():
                with self.subTest(name=name):
                    result = self.symbols.get(PREFIX + name, {})
                    self.assertTrue(result.get("ok"), result or "definition missing")
                    self.assertEqual(result["rva"], want)
                    print(f"RESOLVED {PREFIX + name} = {self.client.base + want:#x}", flush=True)
            for name, definition in self.doc["symbols"].items():
                for spec in definition["find"]:
                    lo, hi = self.client.text_va, self.client.text_va + len(self.client.text)
                    if "scope" in spec:
                        lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                        hi = min(hi, lo + spec["scope"]["size"])
                    hits = Resolver(self.client, {}).scan(parse(spec["pattern"])[0], lo, hi)
                    self.assertEqual(len(hits), 1, (name, hits))

        def test_client_definitions_have_zero_server_resolutions(self):
            self.assertTrue(self.doc["symbols"], "definitions missing")
            symbols, _, features = Resolver(self.server, self.doc).run()
            self.assertFalse(features.get(FEATURE))
            self.assertFalse({name: result for name, result in symbols.items() if result.get("ok")})

        def test_key_instructions_at_cited_offsets(self):
            for name, expected in self.F["instructions"].items():
                code = self.decode(name)
                for offset, want in expected.items():
                    with self.subTest(function=name, offset=hex(offset)):
                        self.assertIn(offset, code)
                        self.assertEqual((code[offset].mnemonic, code[offset].op_str), want)

        def test_call_targets_and_argument_setup(self):
            for name, expected in self.F["calls"].items():
                code = self.decode(name)
                for offset, target in expected.items():
                    with self.subTest(function=name, offset=hex(offset)):
                        ins = code[offset]
                        self.assertEqual(ins.mnemonic, "call")
                        self.assertEqual(ins.operands[0].type, X86_OP_IMM)
                        self.assertEqual(ins.operands[0].imm, self.client.base + target)

        def test_guards_stay_in_their_pinned_functions(self):
            self.need_resolution()
            # Unwind chaining splits large functions into several records; retain their common root, not just the
            # short prologue's first record. Guards may use a smaller span, but must never reach another function.
            pdata, size = self.client.sections[".pdata"]
            roots = {}
            for at in range(pdata, pdata + size, 12):
                begin, end, unwind = struct.unpack_from("<III", self.client.img, at)
                root = begin
                while self.client.img[unwind] & 0x20:
                    count = self.client.img[unwind + 2]
                    chain = unwind + 4 + ((count + 1) & ~1) * 2
                    root, _, unwind = struct.unpack_from("<III", self.client.img, chain)
                roots[root] = max(end, roots.get(root, 0))
            for definition in self.doc["symbols"].values():
                for spec in definition["find"]:
                    if "scope" in spec:
                        scope = spec["scope"]
                        lo = self.symbols[scope["symbol"]]["rva"]
                        if lo not in roots and scope["symbol"] in LEAF_SCOPES:
                            # A leaf has no unwind data: its scope is exactly its body, up to its only ret, then int3s.
                            body = list(self.decoder.disasm(self.client.img[lo:lo + scope["size"]], self.client.base + lo))
                            self.assertEqual(sum(i.size for i in body), scope["size"], scope)
                            self.assertEqual([i.mnemonic for i in body].count("ret"), 1)
                            self.assertEqual(body[-1].mnemonic, "ret")
                            self.assertEqual(self.client.img[lo + scope["size"]], 0xCC)
                            continue
                        self.assertIn(lo, roots)
                        self.assertLessEqual(lo + scope["size"], roots[lo])
            # Every semantic guard is scoped, not a bare byte-sequence fallback elsewhere in .text.
            for name, definition in self.doc["symbols"].items():
                if not name.startswith("@"):
                    continue
                for spec in definition["find"]:
                    if name.endswith(".pin"):
                        # A global pin is the function's complete entry pattern, not a generic instruction guard.
                        entry = name[1:-4]
                        self.assertEqual(spec, self.doc["symbols"][entry]["find"][0])
                        continue
                    self.assertIn("scope", spec, name)
                    scope = spec["scope"]
                    self.assertIn(scope["symbol"], self.symbols)
                    lo = self.symbols[scope["symbol"]]["rva"]
                    hits = Resolver(self.client, {}).scan(parse(spec["pattern"])[0], lo, lo + scope["size"])
                    self.assertEqual(len(hits), 1)
                    self.assertLess(hits[0] + parse(spec["pattern"])[2], lo + scope["size"] + 1)

        def assert_guid_data(self, image):
            for name, text in GUIDS.items():
                at = self.symbols[PREFIX + name]["rva"]
                want = text.encode() + b"\0" if name.endswith("Text") else uuid.UUID(text).bytes_le
                self.assertEqual(image.img[at:at + len(want)], want, name)
                if not name.endswith("Text"):
                    words = struct.unpack("<IIII", want)
                    for n, value in enumerate(words):
                        self.assertEqual(self.constants[f"preview/{name}.word{n}"]["value"], value)
            raw = uuid.UUID(GUIDS["HashGuidText"]).bytes_le
            h = 2166136261
            for b in raw:
                h = ((h ^ b) * 16777619) & 0xFFFFFFFF
            self.assertEqual(h, 0x9E099CFC)
            self.assertEqual(self.constants["preview/description.guid_hash"]["value"], h)

        def test_guid_bytes_hash_and_captured_layout_constants(self):
            self.need_resolution()
            self.assert_guid_data(self.client)
            for name, value in self.v["layout"].items():
                with self.subTest(constant=name):
                    self.assertEqual(self.constants[PREFIX + name]["value"], value)

        # ---- step 2c ----
        def test_2c_key_instructions_and_calls(self):
            for name, expected in self.F["instructions_2c"].items():
                code = self.decode(name)
                for offset, want in expected.items():
                    with self.subTest(function=name, offset=hex(offset)):
                        self.assertIn(offset, code)
                        self.assertEqual((code[offset].mnemonic, code[offset].op_str), want)
            for name, expected in self.F["calls_2c"].items():
                code = self.decode(name)
                for offset, target in expected.items():
                    with self.subTest(function=name, offset=hex(offset)):
                        self.assertEqual(code[offset].mnemonic, "call")
                        self.assertEqual(code[offset].operands[0].imm, self.client.base + target)
            # the stock factory call's operands land where the config record says (ClientCreate +0x186 loads FactorySize)
            create = self.decode("ClientCreate")
            self.assertEqual(create[0x186].address + create[0x186].size + create[0x186].operands[1].mem.disp,
                             self.client.base + self.F["captured"]["FactorySize"])
            self.assertEqual(self.symbols["preview/TeardownHook"]["rva"], self.E["ClientTeardown"] + 0x4E6)
            self.assertEqual(self.symbols["preview/RecordHook"]["rva"], self.E["RecordFrame"] + 0x5EF)

        def test_ui_frame_slot_bundle_and_uicontext_clear(self):
            # kiln#167: GameUiFrame writes preview/UiContext on entry (+0x186) and clears it to r12 (zero) on exit (+0x6a9),
            # so preview/UiContext is always null during MainLoop::RecordFrame. The persistent GameUiData* slot read at +0x44
            # carries owner at [slot+0] and FbUiBundle* at [slot + preview/slot.bundle] across frames.
            # preview/UiSlotHook sits at +0x47 (RCX = GameUiData*), spanning non-RIP-relative instructions through +0x5a.
            self.need_resolution()
            self.assertEqual(self.constants["preview/slot.bundle"]["value"], 8)
            self.assertEqual(self.symbols["preview/UiSlotHook"]["rva"], self.E["UiFrame"] + 0x47)
            frame = self.decode("UiFrame")
            self.assertEqual((frame[0x44].mnemonic, frame[0x44].op_str), ("mov", "rcx, qword ptr [rax]"))
            self.assertEqual((frame[0x47].mnemonic, frame[0x47].op_str), ("mov", "qword ptr [rbp + 0x30], rcx"))
            self.assertEqual((frame[0x4B].mnemonic, frame[0x4B].op_str), ("mov", "rax, qword ptr [rcx + 8]"))
            self.assertEqual((frame[0x4F].mnemonic, frame[0x4F].op_str), ("mov", "qword ptr [rbp + 0x28], rax"))
            self.assertEqual((frame[0x47].size, frame[0x4B].size, frame[0x4F].size, frame[0x53].size), (4, 4, 4, 7))
            self.assertEqual(frame[0x53].mnemonic, "cmp")
            for off in (0x47, 0x4B, 0x4F, 0x53):
                ins = frame[off]
                self.assertFalse(ins.mnemonic.startswith(("j", "call", "ret")))
                self.assertFalse(any(op.type == X86_OP_MEM and self.decoder.reg_name(op.mem.base) == "rip" for op in ins.operands))
            base = self.client.base + self.E["UiFrame"]
            targets = {i.operands[0].imm - base for off, i in frame.items()
                       if off < 0x725 and i.mnemonic.startswith("j") and i.operands and i.operands[0].type == X86_OP_IMM}
            self.assertFalse([t for t in targets if 0x47 < t < 0x5A])
            ui_ctx_va = self.client.base + self.F["captured"]["UiContext"]
            self.assertEqual((frame[0x181].mnemonic, frame[0x181].op_str), ("lea", "rax, [rsp + 0x60]"))
            store_ctx = frame[0x186]
            self.assertEqual(store_ctx.mnemonic, "mov")
            self.assertEqual(store_ctx.address + store_ctx.size + store_ctx.operands[0].mem.disp, ui_ctx_va)
            clear_ctx = frame[0x6A9]
            self.assertEqual(clear_ctx.mnemonic, "mov")
            self.assertEqual(clear_ctx.address + clear_ctx.size + clear_ctx.operands[0].mem.disp, ui_ctx_va)
            self.assertIn("r12", clear_ctx.op_str)

        def test_renderer_init_scene_pool_contract(self):
            # Stock startup sets config.maxScenes = 2 (world + stock character preview) and config.maxViews = 32.
            # RendererInit consumes config+0x64 in three places (maxRenderScenes clamp, single-chunk power-of-two
            # renderScenePool via bsr, and VfxCreateSystem). Entry mid-hook at +0 raises config.maxScenes safely.
            self.need_resolution()
            max_scenes = self.constants["preview/renderer_config.max_scenes"]["value"]
            max_views = self.constants["preview/renderer_config.max_views"]["value"]
            self.assertEqual((max_scenes, max_views), (0x64, 0x68))
            entry = self.E["RendererInit"]
            body = {i.address - self.client.base - entry: i for i in
                    self.decoder.disasm(self.client.img[entry:entry + 0x24BF], self.client.base + entry)}
            # First 17 bytes are pure prologue pushes/home store: safe to mid-hook with no RIP-relative operands or branch targets.
            for off in (0x0, 0x5, 0x6, 0x7, 0x8, 0x9, 0xB, 0xD, 0xF):
                ins = body[off]
                self.assertFalse(ins.mnemonic.startswith(("j", "call", "ret")))
                self.assertFalse(any(op.type == X86_OP_MEM and self.decoder.reg_name(op.mem.base) == "rip" for op in ins.operands))
            base = self.client.base + entry
            targets = {i.operands[0].imm - base for i in body.values()
                       if i.mnemonic.startswith("j") and i.operands and i.operands[0].type == X86_OP_IMM}
            self.assertFalse([t for t in targets if 0 < t < 0x11])
            self.assertEqual((body[0x26].mnemonic, body[0x26].op_str), ("mov", "r15, r8"))
            self.assertEqual((body[0x184].mnemonic, body[0x184].op_str), ("mov", f"ecx, dword ptr [r15 + {max_scenes:#x}]"))
            self.assertEqual((body[0x188].mnemonic, body[0x188].op_str), ("cmp", f"dword ptr [r15 + {max_views:#x}], ecx"))
            self.assertEqual((body[0x191].mnemonic, body[0x191].op_str), ("cmovb", f"ecx, dword ptr [r15 + {max_views:#x}]"))
            self.assertEqual((body[0xA55].mnemonic, body[0xA55].op_str), ("mov", f"ebx, dword ptr [r15 + {max_scenes:#x}]"))
            self.assertEqual((body[0xA6D].mnemonic, body[0xA6D].op_str), ("bsr", "rcx, rbx"))
            self.assertEqual((body[0xABF].mnemonic, body[0xABF].op_str), ("mov", "qword ptr [rdi + 0x18], 1"))
            self.assertEqual((body[0x1B31].mnemonic, body[0x1B31].op_str), ("mov", f"eax, dword ptr [r15 + {max_scenes:#x}]"))
            # Exactly one direct caller, initializing [rbp+0x64]=2 and [rbp+0x68]=32.
            text = self.client.img[self.client.text_va:self.client.text_va + len(self.client.text)]
            callers = [self.client.text_va + m.start() for m in re.finditer(rb"[\xe8\xe9]", text)
                       if self.client.text_va + m.start() + 5 + struct.unpack_from("<i", self.client.img, self.client.text_va + m.start() + 1)[0] == entry]
            self.assertEqual(len(callers), 1)
            win = self.client.img[callers[0] - 0x200:callers[0]]
            self.assertIn(b"\xc7\x45" + bytes([max_scenes]) + struct.pack("<I", 2), win)
            self.assertIn(b"\xc7\x45" + bytes([max_views]) + struct.pack("<I", 32), win)

        def test_2c_constants_and_static_data(self):
            self.need_resolution()
            for name, value in self.F["constants_2c"].items():
                with self.subTest(constant=name):
                    self.assertEqual(self.constants[PREFIX + name]["value"], value)
            for name, value in {"options.valid": 0x8D0, "options.snapshot_bytes": 0x8D4, "description.bytes": 0x8D0,
                                "frame.context.disp8": 0xC8, "target.desc_flags": 0x1010001, "target.usage": 0x4C,
                                "image_ref.bytes": 16, "image_desc.bytes": 0x30, "instance.bytes": 0x510}.items():
                self.assertEqual(self.constants[PREFIX + name]["value"], value)
            # the factory config's initial size: the stock .rdata qword is zero (the inner renderer sizes to the target)
            at = self.symbols["preview/FactorySize"]["rva"]
            self.assertEqual(self.client.img[at:at + 8], bytes(8))
            rdata = self.client.sections[".rdata"]
            self.assertTrue(rdata[0] <= at < rdata[0] + rdata[1])
            # the animation GUID as the engine parses its text, and the degrees-to-radians float
            at = self.symbols["preview/AnimationGuidText"]["rva"]
            text = self.client.img[at:at + 36].decode()
            raw = engine_guid(text)
            self.assertEqual(raw, uuid.UUID(GUIDS["AnimationGuidText"]).bytes_le)
            for n, word in enumerate(struct.unpack("<IIII", raw)):
                self.assertEqual(self.constants[f"preview/AnimationGuid.word{n}"]["value"], word)
            self.assertEqual(engine_guid(GUIDS["HashGuidText"]), uuid.UUID(GUIDS["HashGuidText"]).bytes_le)
            at = self.symbols["preview/DegreesToRadians"]["rva"]
            self.assertEqual(struct.unpack_from("<I", self.client.img, at)[0], 0x3C8EFA35)
            self.assertEqual(struct.unpack("<I", struct.pack("<f", 3.141592653589793 / 180))[0], 0x3C8EFA35)

        def test_2c_options_layout_matches_the_stock_description(self):
            code = self.decode("Description")
            base = self.v["description.frame"]  # D = rbp + 0x2f0 (0x310 on 27054636): lea rcx, [rbp + D] before the copy
            self.assertEqual((code[0xB92].mnemonic, code[0xB92].op_str), ("lea", f"rcx, [rbp + {base:#x}]"))
            stores = {"camera": 0xC05, "rect": 0xC8E, "scene": 0xC55, "post": 0xC84, "animation": 0xCA8,
                      "gender": 0xDC5, "flag0": 0xB89, "hair": 0xD62, "beard": 0xD55, "hash": 0xD48, "rotation": 0xC20,
                      "optional_on": 0xB99, "prefix_mask": 0xBF8, "selection_mask": 0xC0C}
            for field, at in stores.items():
                with self.subTest(field=field):
                    self.assertEqual(code[at].operands[0].mem.disp - base, OPTIONS_LAYOUT[field])
            self.assertEqual(code[0xB89].operands[1].imm, 0x100)  # +0x8ac = 0, +0x8ad = 1
            self.assertEqual(OPTIONS_LAYOUT["flag1"], OPTIONS_LAYOUT["flag0"] + 1)
            self.assertEqual(OPTIONS_LAYOUT["valid"], self.constants["preview/options.valid"]["value"])
            self.assertEqual(OPTIONS_LAYOUT["bytes"], self.constants["preview/options.snapshot_bytes"]["value"])
            # update's local copy L = rbp+0x160 reads the same offsets
            update = self.decode("Update")
            for field, at in {"scene": 0xE0, "post": 0x167, "gender": 0x235, "animation": 0x3C9, "flag0": 0x3F1,
                              "flag1": 0x791, "rotation": 0xA29, "hair": 0xE23, "beard": 0xE31, "prefix_mask": 0xE53,
                              "selection_mask": 0xE60}.items():
                with self.subTest(update=field):
                    op = next(o for o in update[at].operands if o.type == X86_OP_MEM)
                    self.assertEqual(op.mem.disp - 0x160, OPTIONS_LAYOUT[field])
            camera = [0x11DD, 0x11ED, 0x11E5, 0x118B, 0x10F5, 0x1169, 0x127E]  # x, y, z, distance, pitch, yaw, FOV
            self.assertEqual([update[at].operands[1].mem.disp - 0x160 for at in camera],
                             [OPTIONS_LAYOUT["camera"] + 4 * n for n in range(7)])

        def test_2c_recording_status_does_not_mean_image_allocation(self):
            # Factory initializes +0x508 to false. Render may return before its inner call while resources/revisions
            # are unresolved; ImagePending only tests backing allocation, so it cannot certify those paths rendered.
            self.assertEqual(self.constants["preview/instance.recorded"]["value"], 0x508)
            factory, render, update = self.decode("Factory"), self.decode("Render"), self.decode("Update")
            self.assertEqual((factory[0x14B].mnemonic, factory[0x14B].op_str), ("mov", "byte ptr [r14 + 0x508], bl"))
            for off in (0xED, 0xFF, 0x113):
                self.assertEqual(render[off].operands[0].imm, self.client.base + self.E["Render"] + 0x6FF)
            self.assertEqual((render[0x6F0].mnemonic, render[0x6F0].op_str), ("cmp", "dword ptr [rax], 0x7ff"))
            self.assertEqual((render[0x6F6].mnemonic, render[0x6F6].op_str), ("sete", "al"))
            self.assertEqual((render[0x6F9].mnemonic, render[0x6F9].op_str), ("mov", "byte ptr [rsi + 0x508], al"))
            for code, size, expected in ((factory, self.v["factory.size"], [0x14B]), (update, 0x12CF, []), (render, 0x73C, [0x6F9])):
                actual = [off for off, ins in code.items() if off < size and any(
                    op.type == X86_OP_MEM and op.mem.disp == 0x508 for op in ins.operands)]
                self.assertEqual(actual, expected)  # never read as an input: resetting Kiln's own status is safe

        def test_2c_factory_scene_has_no_size_until_something_sizes_it(self):
            # kiln#430. Factory creates the preview's scene with flags 8 and the stock FactorySize (0, 0); the game sizes
            # its own preview's scene from its window-resize handlers. InnerRender resizes a scene whose size differs
            # from the target's only when the scene's flags have 0x100, which is why Kiln sets it on its own scene.
            factory, inner, render = self.decode("Factory"), self.decode("InnerRender"), self.decode("Render")
            flags = [off for off, ins in factory.items() if off < self.v["factory.size"] and
                     (ins.mnemonic, ins.op_str) == ("mov", "dword ptr [rsp + 0x44], 8")]
            self.assertEqual(len(flags), 1)
            self.assertEqual((inner[0x75].mnemonic, inner[0x75].op_str), ("mov", "rdx, qword ptr [rbx + 0x1c]"))
            self.assertEqual((inner[0x93].mnemonic, inner[0x93].op_str), ("test", "dword ptr [rbx + 0xc], 0x100"))
            # The resize is the first call past the test and the flag's branch jumps over it (+0x105; +0x103 on 26430625).
            resize = min(off for off, ins in inner.items() if off > 0x93 and ins.mnemonic == "call")
            self.assertEqual(inner[0x9A].mnemonic, "je")
            self.assertGreater(int(inner[0x9A].op_str, 16), inner[resize].address)
            self.assertLess(resize, 0x110)
            scene = [off for off, ins in render.items() if off < 0x73C and
                     (ins.mnemonic, ins.op_str) == ("mov", "rdx, qword ptr [rsi + 0x20]")]
            self.assertEqual(len(scene), 1)

        def test_2c_the_views_picture_index_says_that_a_render_drew(self):
            # kiln#430. The game never reads its preview's status byte and shows the picture from the first frame. Ten of
            # the eleven bits behind the byte say that nothing is left to load, for the whole renderer; only bit 0 says
            # "drawn". SceneRender flips the view's index once, after its last early exit, and sets bit 0 once, later.
            view, index = self.constants["preview/scene.view"]["value"], self.constants["preview/view.picture"]["value"]
            inner, code = self.decode("InnerRender"), self.decode("SceneRender")
            base = self.client.base + self.F["captured"]["SceneRender"]
            loads = [off for off, ins in inner.items() if off < 0x475 and ins.op_str == f"r8, qword ptr [rbx + {view:#x}]"]
            self.assertEqual(len(loads), 1)
            call = min(off for off, ins in inner.items() if off > loads[0] and ins.mnemonic == "call")
            self.assertEqual(inner[call].operands[0].imm, base)
            after = inner[call + inner[call].size]
            self.assertEqual((after.mnemonic, after.op_str[:9], after.operands[1].imm), ("test", "byte ptr ", 1))
            flips = [off for off, ins in code.items() if (ins.mnemonic, ins.op_str) == ("mov", "dword ptr [r13], eax")]
            self.assertEqual(len(flips), 1)
            lea = max(off for off, ins in code.items() if off < flips[0] and ins.mnemonic == "lea" and "r13, " in ins.op_str)
            self.assertEqual(code[lea].op_str, f"r13, [rdi + {index:#x}]")
            # both far targets (the plain return, the return that also drops its two command scopes) are only reached before
            far = {}
            for off, ins in code.items():
                if ins.mnemonic.startswith("j") and ins.operands[0].type == X86_OP_IMM and ins.operands[0].imm - base > 0x10000:
                    far.setdefault(ins.operands[0].imm - base, []).append(off)
            self.assertEqual(sorted(len(v) for v in far.values()), [2, 13])
            self.assertLess(max(max(v) for v in far.values()), flips[0])
            body = self.client.img[base - self.client.base:base - self.client.base + max(far)]
            drawn = [m.start() for m in re.finditer(rb"\x41\x83\x0c\x24\x01", body)]  # or dword ptr [r12], 1
            self.assertEqual(len(drawn), 1)
            self.assertGreater(drawn[0], flips[0])

        def test_2c_unused_rectangle_and_render_option_reads(self):
            update = self.decode("Update")
            local = [(off, i) for off, i in update.items() if off < 0x12CF for o in i.operands
                     if o.type == X86_OP_MEM and self.decoder.reg_name(o.mem.base) == "rbp" and 0x9BC <= o.mem.disp < 0x9CC]
            self.assertEqual(local, [])  # the panel rectangle (L+0x85c..+0x86b) is not read by update
            leas = [off for off, i in update.items() if off < 0x12CF and i.mnemonic == "lea" and "[rbp + 0x160]" in i.op_str]
            self.assertEqual(leas, [0x9D])  # L only reaches the payload copy
            render = self.decode("Render")
            reads = sorted({o.mem.disp for off, i in render.items() if 0x105 < off < 0x70F for o in i.operands
                            if o.type == X86_OP_MEM and self.decoder.reg_name(o.mem.base) == "rbx"})
            self.assertEqual(reads, [0x8C0, 0x8C4, 0x8D0])

        def test_2c_hook_sites_are_safe_to_patch(self):
            record = self.decode("RecordFrame")
            body = {off: i for off, i in record.items() if off < 0x623}
            base = self.client.base + self.E["RecordFrame"]
            targets = {}
            for off, i in body.items():
                if i.mnemonic.startswith("j") and i.operands[0].type == X86_OP_IMM:
                    targets.setdefault(i.operands[0].imm - base, []).append(off)
            # RecordHook's patch spans the context load (4 bytes) and the finalizer call (5): no branch lands inside it
            self.assertEqual((body[0x5EF].size, body[0x5F3].size), (4, 5))
            self.assertFalse([t for t in targets if 0x5EF < t < 0x5F8])
            # every path to RecordHook comes after the frame context's null check (+0x92/+0x95)
            self.assertTrue(all(src > 0x95 for src in targets[0x5EF]), targets[0x5EF])
            self.assertEqual((body[0x95].mnemonic, body[0x95].operands[0].imm - base), ("je", 0x610))
            # R14 = application + 0x34428 from +0xd4 to RecordHook (nothing writes it in between)
            for off, i in body.items():
                if 0xD4 < off < 0x5EF:
                    _, written = i.regs_access()
                    self.assertNotIn("r14", [self.decoder.reg_name(r) for r in written], hex(off))
            # ...while RBX is re-pointed on two of the branches (the stock local preview, the fallback pass): capture the
            # application at entry
            self.assertEqual([off for off, i in body.items() if 0xD4 < off < 0x5EF and
                              "rbx" in [self.decoder.reg_name(r) for r in i.regs_access()[1]]], [0x345, 0x3AA, 0x58A])
            # the entry hook's patch: no branch back into the prologue
            self.assertFalse([t for t in targets if 0 < t < 0xC])
            # TeardownHook: one 7-byte instruction, no branch into it
            teardown = self.decode("ClientTeardown")
            tbase = self.client.base + self.E["ClientTeardown"]
            self.assertEqual(teardown[0x4E6].size, 7)
            self.assertFalse([off for off, i in teardown.items() if off < 0x5A4 and i.mnemonic.startswith("j") and
                              i.operands[0].type == X86_OP_IMM and 0x4E6 < i.operands[0].imm - tbase < 0x4ED])

        def test_2c_teardown_guards_the_live_stock_destroy(self):
            # Destroy's rel32 callers: the guarded client teardown, an unreferenced duplicate of that state and the other
            # owner's preview (not the client C). The duplicate 0x14084e8b0 is neither called nor referenced.
            text = self.client.img[self.client.text_va:self.client.text_va + len(self.client.text)]
            def callers(target):
                out = []
                for m in re.finditer(rb"[\xe8\xe9]", text):
                    at = self.client.text_va + m.start()
                    if at + 5 + struct.unpack_from("<i", self.client.img, at + 1)[0] == target:
                        out.append(at)
                return out
            duplicate = self.at["DestroyDuplicate"]
            self.assertEqual(callers(self.E["Destroy"]), [self.E["ClientTeardown"] + 0x4F7, duplicate + 0x3A, self.at["DestroyOther"]])
            self.assertEqual(callers(duplicate), [])
            self.assertNotIn(struct.pack("<Q", self.client.base + duplicate), self.client.img)
            # the factory config's flag byte (+0x28) is SIL = 0: set at +0x58 and not written before the call
            create = self.decode("ClientCreate")
            for off, i in create.items():
                if 0x58 < off < 0x1CB:
                    _, written = i.regs_access()
                    self.assertFalse({"rsi", "esi", "si", "sil"} & {self.decoder.reg_name(r) for r in written}, hex(off))
            table = self.at["ClientCreateCases"]
            self.assertEqual(create[0x41].op_str, f"r9d, dword ptr [rcx + rax*4 + {table:#x}]")  # its state switch (13 states)
            self.assertEqual(create[0x31].op_str, "eax, 0xc")
            cases = [self.client.base + struct.unpack_from("<i", self.client.img, table + 4 * n)[0] for n in range(13)]
            start = self.client.base + self.E["ClientCreate"]
            self.assertFalse([c for c in cases if start + 0x58 < c <= start + 0x1CB])

        # ---- step 3 ----
        def test_3_reference_to_vkimage_chain(self):
            for name, expected in self.F["instructions_3"].items():
                code = self.decode(name)
                for offset, want in expected.items():
                    with self.subTest(function=name, offset=hex(offset)):
                        self.assertIn(offset, code)
                        self.assertEqual((code[offset].mnemonic, code[offset].op_str), want)
            for name, expected in self.F["calls_3"].items():
                code = self.decode(name)
                for offset, target in expected.items():
                    with self.subTest(function=name, offset=hex(offset)):
                        self.assertEqual(code[offset].mnemonic, "call")
                        self.assertEqual(code[offset].operands[0].imm, self.client.base + target)
            # the "vkCreateImage" lookup the +0x210 slot holds (DeviceFunctions+0x15d3 names it, +0x15e7 resolves it)
            loader = self.decode("DeviceFunctions")
            lea = loader[0x15D3]
            at = lea.address + lea.size + lea.operands[1].mem.disp - self.client.base
            self.assertEqual(self.client.img[at:at + 14], b"vkCreateImage\0")
            # VulkanCreateTexture's vtable thunk is the 16 bytes right before it (CC padding in between)
            thunk = self.F["static_only"]["CreateTextureThunk"]
            self.assertEqual(self.client.img[thunk + 0xC:thunk + 0x10], b"\xcc" * 4)
            self.assertEqual(thunk + 0x10, self.E["VulkanCreateTexture"])

        def test_3_vulkan_backend_vtable_and_slots(self):
            self.need_resolution()
            vtable = self.symbols["preview/VulkanBackendVtable"]["rva"]
            rdata = self.client.sections[".rdata"]
            self.assertTrue(rdata[0] <= vtable < rdata[0] + rdata[1])
            slot = lambda off: struct.unpack_from("<Q", self.client.img, vtable + off)[0] - self.client.base  # noqa: E731
            # +0x50 createTexture = the thunk into VulkanCreateTexture; the Vulkan frame submission (r167c: +0x158 on
            # 26430625, +0x170 on 27054636, three slots more before it)
            self.assertEqual(slot(self.constants["preview/backend.create_texture"]["value"]),
                             self.F["static_only"]["CreateTextureThunk"])
            submit_slot, submit = self.v["vtable.submit"]
            self.assertEqual(slot(submit_slot), submit)
            # createTextureView: the view path r167b names, also on the backend's Vulkan state (add rcx, backend.vulkan)
            view = self.at["CreateTextureView"]
            self.assertEqual(slot(0x58), view)
            self.assertEqual(self.client.img[view:view + 7],
                             b"\x48\x81\xc1" + struct.pack("<I", self.F["constants_3"]["backend.vulkan"]))
            # the vtable's only constructor reference is VulkanBackendInit (and its two code refs are the ctor/dtor)
            text = self.client.img[self.client.text_va:self.client.text_va + len(self.client.text)]
            leas = []
            for m in re.finditer(rb"[\x48\x4c]\x8d[\x05\x0d\x15\x1d\x25\x2d\x35\x3d]", text):
                at = self.client.text_va + m.start()
                if at + 7 + struct.unpack_from("<i", self.client.img, at + 3)[0] == vtable:
                    leas.append(at)
            self.assertIn(self.E["VulkanBackendInit"] + 0x17, leas)
            self.assertEqual(len(leas), 3)

        def test_3_engine_format_is_the_vulkan_format(self):
            # every one of the converter's 0x93 cases returns its own number: engine format n is VkFormat n
            table = self.at["FormatCases"]
            lea = self.decode("VkFormatOf")
            # RDX = the image base (lea rdx, [rip - X] with X the RVA of the next instruction), the case table at base + table
            fn = self.F["captured"]["VkFormatOf"]
            self.assertEqual((lea[0xD].mnemonic, lea[0xD].op_str), ("lea", f"rdx, [rip - {fn + 0x14:#x}]"))
            for n in range(0x93):
                target = struct.unpack_from("<I", self.client.img, table + 4 * n)[0]
                ins = next(self.decoder.disasm(self.client.img[target:target + 16], self.client.base + target))
                with self.subTest(format=n):
                    if n == 0:
                        self.assertEqual((ins.mnemonic, ins.op_str), ("xor", "eax, eax"))
                    else:
                        self.assertEqual((ins.mnemonic, ins.op_str), ("mov", f"eax, {n:#x}" if n > 9 else f"eax, {n}"))
            self.assertEqual(self.constants["preview/vk_format.max"]["value"], 0x92)
            self.assertEqual((lea[0x14].mnemonic, lea[0x17].mnemonic), ("movzx", "mov"))
            self.assertEqual(lea[0x17].op_str, f"eax, dword ptr [rdx + rax*4 + {table:#x}]")

        def test_3_type_samples_and_usage_translation(self):
            # desc+0x14 type 1 -> VK_IMAGE_TYPE_2D (eax = r12d = 1); not a cube (the cube test: types 3 and 6 only)
            code = self.decode("VulkanCreateTexture")
            table = self.at["TextureTypeCases"]
            self.assertEqual(code[0x1C8].op_str, f"ecx, dword ptr [r8 + rdx*4 + {table:#x}]")  # the type switch
            entry = struct.unpack_from("<I", self.client.img, table + 4)[0]
            ins = next(self.decoder.disasm(self.client.img[entry:entry + 8], self.client.base + entry))
            self.assertEqual((ins.mnemonic, ins.op_str), ("mov", "eax, r12d"))
            cube_at = self.at["IsCube"]
            self.assertEqual(code[0x10F].operands[0].imm, self.client.base + cube_at)
            cube = list(self.decoder.disasm(self.client.img[cube_at:cube_at + 0x10], self.client.base + cube_at))
            self.assertEqual([(i.mnemonic, i.op_str) for i in cube[:2]],
                             [("cmp", "cl, 3"), ("je", f"{self.client.base + cube_at + 0xD:#x}")])
            self.assertEqual((cube[2].mnemonic, cube[2].op_str), ("cmp", "cl, 6"))
            # samples 1 -> VK_SAMPLE_COUNT_1_BIT: index 0 of the byte table, case 0 of the dword table returns 1
            samples = code[0x287].operands[0].imm - self.client.base
            convert = {i.address - self.client.base - samples: i for i in
                       self.decoder.disasm(self.client.img[samples:samples + 0x30], self.client.base + samples)}
            self.assertEqual(convert[0x1B].op_str, f"eax, byte ptr [rdx + rax + {self.at['SampleIndex']:#x}]")
            self.assertEqual(convert[0x23].op_str, f"ecx, dword ptr [rdx + rax*4 + {self.at['SampleCases']:#x}]")
            self.assertEqual(self.client.img[self.at["SampleIndex"]], 0)
            case = struct.unpack_from("<I", self.client.img, self.at["SampleCases"])[0]
            ins = next(self.decoder.disasm(self.client.img[case:case + 8], self.client.base + case))
            self.assertEqual((ins.mnemonic, ins.op_str), ("mov", "eax, 1"))
            # usage: engine bit 0x01 TRANSFER_SRC, 0x02 TRANSFER_DST, 0x04 SAMPLED, 0x08 COLOR_ATTACHMENT, 0x40 STORAGE;
            # the targets' 0x4c is SAMPLED | COLOR_ATTACHMENT | STORAGE (r167b: 0x1c)
            want = {0x297: ("and", "ecx, r12d"), 0x2A0: ("or", "edx, 2"), 0x2A3: ("test", "r8b, 2"),
                    0x2AC: ("or", "ecx, 4"), 0x2AF: ("test", "r8b, 4"), 0x2B8: ("or", "edx, 0x10"),
                    0x2BB: ("test", "r8b, 8"), 0x2DA: ("or", "eax, 8"), 0x2E1: ("test", "r8b, 0x40")}
            for off, ins in want.items():
                self.assertEqual((code[off].mnemonic, code[off].op_str), ins)
            usage = 0x4C
            vk = (usage & 1) | (2 if usage & 2 else 0) | (4 if usage & 4 else 0) | (0x10 if usage & 8 else 0) | \
                 (0x20 if usage & 0x30 else 0) | (8 if usage & 0x40 else 0)
            self.assertEqual(vk, 0x1C)
            self.assertEqual(self.constants["preview/target.usage"]["value"], 0x4C)
            # exclusive sharing: desc+0x17 bit 0 picks CONCURRENT; the targets' word 0x004c leaves +0x17 zero
            self.assertEqual((code[0x30B].mnemonic, code[0x30B].op_str), ("test", "byte ptr [rdi + 0x17], r12b"))

        def test_3_graphics_present_queue_and_terminal_layout(self):
            # Re-derived from this executable, not a claim that an external injector preserves the stock path.
            for rva, want in self.F["queue"].items():
                ins = next(self.decoder.disasm(self.client.img[rva:rva + 16], self.client.base + rva))
                with self.subTest(rva=hex(rva)):
                    self.assertEqual((ins.mnemonic, ins.op_str), want)
            # Render's terminal engine layout 7 is Vulkan layout 5 (SHADER_READ_ONLY_OPTIMAL): the converter's case 7
            convert, table = self.at["LayoutTranslate"], self.at["LayoutCases"]
            head = {i.address - self.client.base - convert: i for i in
                    self.decoder.disasm(self.client.img[convert:convert + 0x20], self.client.base + convert)}
            self.assertEqual(head[0x13].op_str, f"ecx, dword ptr [r8 + rdx*4 + {table:#x}]")
            handler = struct.unpack_from("<I", self.client.img, table + 7 * 4)[0]
            self.assertEqual(handler, convert + 0x5C)
            ins = next(self.decoder.disasm(self.client.img[handler:handler + 8], self.client.base + handler))
            self.assertEqual((ins.mnemonic, ins.op_str), ("mov", "eax, 5"))

        def test_3_two_engine_frames_begin_before_recording(self):
            # kpreview::kFramesInFlight = 2 and the fences (an epoch is complete two engine frames later): the facts
            # behind them on this build (FRAMES), and the frame begin is the backend vtable's slot that waits.
            for rva, want in self.F["frames"].items():
                ins = next(self.decoder.disasm(self.client.img[rva:rva + 16], self.client.base + rva))
                with self.subTest(rva=hex(rva)):
                    self.assertEqual((ins.mnemonic, ins.op_str), want)
            vtable = self.F["captured"]["VulkanBackendVtable"]
            begin_slot, begin = self.v["vtable.begin"]
            self.assertEqual(struct.unpack_from("<Q", self.client.img, vtable + begin_slot)[0] - self.client.base, begin)
            init = self.F["calls_3"]["VulkanBackendCreate"][max(self.F["calls_3"]["VulkanBackendCreate"])]
            self.assertTrue(any(init < rva < init + 0x1000 and want == ("mov", "dword ptr [rbp - 0x40], 2")
                                for rva, want in self.F["frames"].items()), "the frame count 2 is set in the backend's init")

        def test_3_texture_table_is_fixed_capacity(self):
            # Owner creation allocates the complete pointer table once from the configured u16 slot count. Allocate
            # consumes that fixed free list and fails if empty; it never grows or replaces the table. The other slots
            # can change concurrently, but Kiln's own reference stays allocated until the recording-thread retirement.
            start = self.at["OwnerCreate"]
            code = {i.address - self.client.base - start: i for i in
                    self.decoder.disasm(self.client.img[start:start + 0x1070], self.client.base + start)}
            expected = {0x8B: ("movzx", "edi, word ptr [r15 + 8]"),
                        0xBB: ("lea", "rdx, [rdi*8]"), 0xD0: ("mov", "rcx, r14"),
                        0xD8: ("mov", "qword ptr [rsi + 0x178], rax"),
                        0xDF: ("mov", "qword ptr [rsi + 0x180], rdi"),
                        0x429: ("movzx", "r8d, word ptr [r15 + 8]"),
                        0x42E: ("lea", "rcx, [rsi + 0x230]")}
            for off, want in expected.items():
                self.assertEqual((code[off].mnemonic, code[off].op_str), want)
            allocate = self.decode("ImageAllocate")
            self.assertEqual((allocate[0x41].mnemonic, allocate[0x41].op_str), ("cmp", "qword ptr [rbp + 0x238], 0"))
            self.assertEqual((allocate[0x49].mnemonic, allocate[0x49].op_str),
                             ("jne", f"{self.client.base + self.E['ImageAllocate'] + 0x87:#x}"))
            self.assertEqual((allocate[0x7B].mnemonic, allocate[0x7B].op_str), self.v["allocate.error_load"])
            # There is no assignment to the table/capacity in the complete allocator, not merely in its pinned prefix.
            self.assertFalse([i for off, i in allocate.items() if off < 0x254 and memory_store(i) and
                              i.operands[0].mem.base == allocate[0x17].operands[0].reg and
                              i.operands[0].mem.disp in (0x170, 0x178, 0x180)])

        def test_3_documented_live_client_limits(self):
            page = (ROOT / "docs/kiln/ui.md").read_text().split("## The player's character in a window", 1)[1].split("## Radial wheel", 1)[0]
            notes = (ROOT / "docs/kiln/release-notes/0.2.0-dev.32.2.md").read_text()
            for text in (page, notes):
                self.assertIn("half-rate", text)
                self.assertIn("another thread", text)
                self.assertIn("not", text.lower())

        def test_3_constants(self):
            self.need_resolution()
            for name, value in self.F["constants_3"].items():
                with self.subTest(constant=name):
                    self.assertEqual(self.constants[PREFIX + name]["value"], value)
            # the reference resolver and allocate agree on the table, VulkanCreateTexture on the fields
            self.assertEqual(self.constants["preview/image.desc_format"]["value"], 0x15)

        def test_entry_and_guard_mutations_disable_the_gate(self):
            self.need_resolution()
            count = 0
            for name, definition in self.doc["symbols"].items():
                for spec in definition["find"]:
                    lo, hi = self.client.text_va, self.client.text_va + len(self.client.text)
                    if "scope" in spec:
                        lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                        hi = min(hi, lo + spec["scope"]["size"])
                    at = Resolver(self.client, {}).scan(parse(spec["pattern"])[0], lo, hi)[0]
                    with self.subTest(symbol=name, fixture="missing"):
                        _, _, features = Resolver(changed(self.client, at, bytes([self.client.img[at] ^ 1])), self.doc).run()
                        self.assertFalse(features[FEATURE])
                    count += 1
            print(f"MUTATIONS: {count} entry/semantic guard fixtures refused", flush=True)

        def test_ambiguous_entries_and_guards_disable_the_gate(self):
            self.need_resolution()
            count = 0
            for name, definition in self.doc["symbols"].items():
                spec = definition["find"][0]
                size = parse(spec["pattern"])[2]
                lo, hi = self.client.text_va, self.client.text_va + len(self.client.text)
                if "scope" in spec:
                    lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                    hi = min(hi, lo + spec["scope"]["size"])
                at = Resolver(self.client, {}).scan(parse(spec["pattern"])[0], lo, hi)[0]
                if hi - lo < 2 * size:
                    # A guard spanning more than half its scope cannot have a disjoint duplicate in it (a leaf's whole
                    # body, step 2c): ambiguity is impossible by construction; the mutation tests still refuse it.
                    self.assertIn(spec["scope"]["symbol"], LEAF_SCOPES, name)
                    continue
                # An in-scope duplicate is ambiguous. Entry anchors use the end of .text; guards use the function's
                # start (or end if the pattern itself starts there). No file is written.
                candidates = [point for point in (hi - size, lo) if point + size <= at or at + size <= point]
                self.assertTrue(candidates, name)
                duplicate = candidates[0]
                fixture = changed(self.client, duplicate, self.client.img[at:at + size])
                self.assertEqual(len(Resolver(fixture, {}).scan(parse(spec["pattern"])[0], lo, hi)), 2, name)
                with self.subTest(symbol=name, fixture="ambiguous"):
                    _, _, features = Resolver(fixture, self.doc).run()
                    self.assertFalse(features[FEATURE])
                count += 1
            print(f"MUTATIONS: {count} ambiguous entry/guard fixtures refused", flush=True)

        def test_captured_constant_mutations_and_guid_data_mutations(self):
            self.need_resolution()
            count, followed = 0, set()
            for name, definition in self.doc["symbols"].items():
                for spec in definition["find"]:
                    _, holes, _ = parse(spec["pattern"])
                    lo, hi = self.client.text_va, self.client.text_va + len(self.client.text)
                    if "scope" in spec:
                        lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                        hi = min(hi, lo + spec["scope"]["size"])
                    at = Resolver(self.client, {}).scan(parse(spec["pattern"])[0], lo, hi)[0]
                    for constant, kind, offset in holes:
                        if kind == "rel32":
                            continue
                        point = at + offset
                        with self.subTest(constant=constant):
                            _, constants, features = Resolver(changed(self.client, point, bytes([self.client.img[point] ^ 1])), self.doc).run()
                            if constant in FOLLOWED:
                                # a layout offset the game moved between builds, read from this one place: the resolver
                                # follows the build's byte (no number of one build to compare it with)
                                self.assertNotIn("value", self.doc["constants"][constant], constant)
                                self.assertEqual(constants[constant]["value"], self.constants[constant]["value"] ^ 1)
                                followed.add(constant)
                                continue
                            self.assertFalse(features[FEATURE])
                        count += 1
            for name in GUIDS:
                at = self.symbols[PREFIX + name]["rva"]
                with self.subTest(guid=name):
                    with self.assertRaises(AssertionError):
                        self.assert_guid_data(changed(self.client, at, bytes([self.client.img[at] ^ 1])))
            self.assertEqual(followed, FOLLOWED)
            print(f"MUTATIONS: {count} captured-layout fixtures and 4 static GUID-data fixtures refused, "
                  f"{len(followed)} single-site layout offsets followed per build", flush=True)

    return CharacterPreviewSigdbTest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    args = parser.parse_args()
    result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(cases(args.client, args.server)))
    return 0 if result.wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
