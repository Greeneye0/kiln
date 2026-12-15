#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Statically qualify the server's check before a client opens a chest, factory or Flame Altar screen (ui.entity_check)
on explicit read-only PE copies of both game executables.

    python3 -I native/services/ui/tests/ui_entity_check_sigdb_test.py --client <client.exe> --server <server.exe>

Pass a measured pair from SERVER_BUILDS and CLIENT_BUILDS below. Requires Capstone.
No game code is run and no file is mutated. kiln.ui.entitycheck (ui_entity_check.cpp and
its service) calls the game's own target-selection test from a mid hook in the game's query update and stops it before
its geometry with a second mid hook; it copies the press's lock rules, calling the press's helpers; it decodes the
press's sequence for the screen it opens. Checked here, on the server exe and the client exe (which hosts worlds with
the same code), each against its own build's measurements: every name resolves once at its measured address, through
the strategy written for that build's code (the other strategies match nothing there); the client fragment only
extends the server's; the candidate test's rules, its refusal exit and epilogue, the lock check (but for the press's
program slots) and every helper are the same code on all exes; both hook sites are whole position-independent
instructions no branch lands in; the update's block, player id and permission byte are what the game passes to the
candidate test; every rule of the candidate test comes before the geometry site and refuses through the refusal exit,
which returns through the function's own epilogue; on 27054986 the geometry hook is the rules' join itself and what
27054986 added there (the entity the range test measures from) decides nothing before the range test; the arguments
Kiln does not supply are read only by the geometry; each lock helper answers "unlocked" when its enable flag is 0 and is
a leaf (the daytime one calls leaves only); GuidToSeq is FNV-1a over the 16 bytes; the sequence lookup is a leaf; the
press's argument slots are BuffContainer, BasicPlayerInfos and Daytime; the sequence's track and event layout and the
OpenHudScreen event (client); the adapter's SHAs, names and per-build values agree; a changed, missing or ambiguous
anchor turns off ui.entity_check only.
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
sys.path.insert(0, str(ROOT / "tools" / "typegen"))

from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86 import X86_OP_IMM, X86_OP_MEM, X86_REG_RIP  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = "ui.entity_check"
CSHA = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77"     # client 26430625
C2SHA = "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c"    # client 27054636
C3SHA = "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d"    # client 27063612 (hotfix: 27054636's code moved)
C4SHA = "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33"    # client 27093864 (hotfix: 27063612's code moved)
C5SHA = "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6"    # client 27234833 (27093864's code moved)
C6SHA = "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478"    # client 27410447 (Hotfix 9)
SSHA = "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2"     # server 26430253
S2SHA = "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605"    # server 27054986
S3SHA = "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956"    # server 27094742 (hotfix: 27054986's code)
S4SHA = "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3"    # server 27235125 (27094742's code moved)
S5SHA = "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"    # server 27410843 (Hotfix 9)
SERVER_BUILDS = {SSHA: 26430253, S2SHA: 27054986, S3SHA: 27094742, S4SHA: 27235125, S5SHA: 27410843}
CLIENT_BUILDS = {CSHA: 26430625, C2SHA: 27054636, C3SHA: 27063612, C4SHA: 27093864, C5SHA: 27234833, C6SHA: 27410447}
# the code generation of each exe: client 26430625 carries server 26430253's code, client 27054636 server 27054986's
GENERATION = {CSHA: 1, SSHA: 1, C2SHA: 2, S2SHA: 2, C3SHA: 2, S3SHA: 2, C4SHA: 2, C5SHA: 2, S4SHA: 2, C6SHA: 2, S5SHA: 2}

# The resolved names of each exe. NAMES have a pattern of their own; CAPTURED come from another anchor's rel32 hole.
NAMES = {
    CSHA: {"ui/EntityCheckQuery": 0x2AA360, "ui/EntityCheckQueryHook": 0x2AA5C2, "ui/EntityCheckCandidateCall": 0x2AAA27,
           "ui/EntityCheckCandidate": 0x2A5550, "ui/EntityCheckGeometry": 0x2A59FC, "ui/EntityCheckRefusal": 0x2A5E9A,
           "ui/EntityCheckTracks": 0x2A5843, "ui/EntityCheckLock": 0x2C5350, "ui/EntityCheckLockOffer": 0x2C54AD,
           "ui/EntityCheckLockRules": 0x2C559C, "ui/EntityCheckLockWater": 0x2C567B, "ui/EntityCheckLockSuccess": 0x2C56E3,
           "ui/EntityCheckBuffLock": 0x2A6430, "ui/EntityCheckToggleLock": 0x2A64D0, "ui/EntityCheckDaytimeLock": 0x2A6500,
           "ui/EntityCheckPermissions": 0x3B8410, "ui/EntityCheckGuidToSeq": 0x223400, "ui/EntityCheckOpenHud": 0x2657E0},
    SSHA: {"ui/EntityCheckQuery": 0xA77D0, "ui/EntityCheckQueryHook": 0xA7A32, "ui/EntityCheckCandidateCall": 0xA7E97,
           "ui/EntityCheckCandidate": 0xA2D90, "ui/EntityCheckGeometry": 0xA323C, "ui/EntityCheckRefusal": 0xA36DA,
           "ui/EntityCheckTracks": 0xA3083, "ui/EntityCheckLock": 0xB08A0, "ui/EntityCheckLockOffer": 0xB09FD,
           "ui/EntityCheckLockRules": 0xB0AEC, "ui/EntityCheckLockWater": 0xB0BCB, "ui/EntityCheckLockSuccess": 0xB0C33,
           "ui/EntityCheckBuffLock": 0xA3C70, "ui/EntityCheckToggleLock": 0xA3D10, "ui/EntityCheckDaytimeLock": 0xA3D40,
           "ui/EntityCheckPermissions": 0x163040, "ui/EntityCheckGuidToSeq": 0x40720},
    C2SHA: {"ui/EntityCheckQuery": 0x2AD020, "ui/EntityCheckQueryHook": 0x2AD1DD, "ui/EntityCheckCandidateCall": 0x2AD713,
            "ui/EntityCheckCandidate": 0x2A81F0, "ui/EntityCheckGeometry": 0x2A8694, "ui/EntityCheckRefusal": 0x2A8B5A,
            "ui/EntityCheckTracks": 0x2A84E3, "ui/EntityCheckLock": 0x2C8120, "ui/EntityCheckLockOffer": 0x2C827D,
            "ui/EntityCheckLockRules": 0x2C836C, "ui/EntityCheckLockWater": 0x2C844B, "ui/EntityCheckLockSuccess": 0x2C84B3,
            "ui/EntityCheckBuffLock": 0x2A9100, "ui/EntityCheckToggleLock": 0x2A91A0, "ui/EntityCheckDaytimeLock": 0x2A91D0,
            "ui/EntityCheckPermissions": 0x3BD4E0, "ui/EntityCheckGuidToSeq": 0x225870, "ui/EntityCheckOpenHud": 0x267BB0},
    C3SHA: {"ui/EntityCheckQuery": 0x2AD020, "ui/EntityCheckQueryHook": 0x2AD1DD, "ui/EntityCheckCandidateCall": 0x2AD713,
            "ui/EntityCheckCandidate": 0x2A81F0, "ui/EntityCheckGeometry": 0x2A8694, "ui/EntityCheckRefusal": 0x2A8B5A,
            "ui/EntityCheckTracks": 0x2A84E3, "ui/EntityCheckLock": 0x2C8120, "ui/EntityCheckLockOffer": 0x2C827D,
            "ui/EntityCheckLockRules": 0x2C836C, "ui/EntityCheckLockWater": 0x2C844B, "ui/EntityCheckLockSuccess": 0x2C84B3,
            "ui/EntityCheckBuffLock": 0x2A9100, "ui/EntityCheckToggleLock": 0x2A91A0, "ui/EntityCheckDaytimeLock": 0x2A91D0,
            "ui/EntityCheckPermissions": 0x3BD4E0, "ui/EntityCheckGuidToSeq": 0x225870, "ui/EntityCheckOpenHud": 0x267BB0},
    C4SHA: {"ui/EntityCheckQuery": 0x2AD150, "ui/EntityCheckQueryHook": 0x2AD30D, "ui/EntityCheckCandidateCall": 0x2AD843,
            "ui/EntityCheckCandidate": 0x2A8320, "ui/EntityCheckGeometry": 0x2A87C4, "ui/EntityCheckRefusal": 0x2A8C8A,
            "ui/EntityCheckTracks": 0x2A8613, "ui/EntityCheckLock": 0x2C8250, "ui/EntityCheckLockOffer": 0x2C83AD,
            "ui/EntityCheckLockRules": 0x2C849C, "ui/EntityCheckLockWater": 0x2C857B, "ui/EntityCheckLockSuccess": 0x2C85E3,
            "ui/EntityCheckBuffLock": 0x2A9230, "ui/EntityCheckToggleLock": 0x2A92D0, "ui/EntityCheckDaytimeLock": 0x2A9300,
            "ui/EntityCheckPermissions": 0x3BD610, "ui/EntityCheckGuidToSeq": 0x2259A0, "ui/EntityCheckOpenHud": 0x267CE0},
    C5SHA: {"ui/EntityCheckQuery": 0x2AD240, "ui/EntityCheckQueryHook": 0x2AD3FD, "ui/EntityCheckCandidateCall": 0x2AD933,
            "ui/EntityCheckCandidate": 0x2A8410, "ui/EntityCheckGeometry": 0x2A88B4, "ui/EntityCheckRefusal": 0x2A8D7A,
            "ui/EntityCheckTracks": 0x2A8703, "ui/EntityCheckLock": 0x2C8340, "ui/EntityCheckLockOffer": 0x2C849D,
            "ui/EntityCheckLockRules": 0x2C858C, "ui/EntityCheckLockWater": 0x2C866B, "ui/EntityCheckLockSuccess": 0x2C86D3,
            "ui/EntityCheckBuffLock": 0x2A9320, "ui/EntityCheckToggleLock": 0x2A93C0, "ui/EntityCheckDaytimeLock": 0x2A93F0,
            "ui/EntityCheckPermissions": 0x3BD770, "ui/EntityCheckGuidToSeq": 0x2259F0, "ui/EntityCheckOpenHud": 0x267CE0},
    S2SHA: {"ui/EntityCheckQuery": 0xA9130, "ui/EntityCheckQueryHook": 0xA92ED, "ui/EntityCheckCandidateCall": 0xA9823,
            "ui/EntityCheckCandidate": 0xA46E0, "ui/EntityCheckGeometry": 0xA4B84, "ui/EntityCheckRefusal": 0xA504A,
            "ui/EntityCheckTracks": 0xA49D3, "ui/EntityCheckLock": 0xB2250, "ui/EntityCheckLockOffer": 0xB23AD,
            "ui/EntityCheckLockRules": 0xB249C, "ui/EntityCheckLockWater": 0xB257B, "ui/EntityCheckLockSuccess": 0xB25E3,
            "ui/EntityCheckBuffLock": 0xA55F0, "ui/EntityCheckToggleLock": 0xA5690, "ui/EntityCheckDaytimeLock": 0xA56C0,
            "ui/EntityCheckPermissions": 0x166280, "ui/EntityCheckGuidToSeq": 0x41550},
    S4SHA: {"ui/EntityCheckQuery": 0xA9120, "ui/EntityCheckQueryHook": 0xA92DD, "ui/EntityCheckCandidateCall": 0xA9813,
            "ui/EntityCheckCandidate": 0xA46D0, "ui/EntityCheckGeometry": 0xA4B74, "ui/EntityCheckRefusal": 0xA503A,
            "ui/EntityCheckTracks": 0xA49C3, "ui/EntityCheckLock": 0xB2240, "ui/EntityCheckLockOffer": 0xB239D,
            "ui/EntityCheckLockRules": 0xB248C, "ui/EntityCheckLockWater": 0xB256B, "ui/EntityCheckLockSuccess": 0xB25D3,
            "ui/EntityCheckBuffLock": 0xA55E0, "ui/EntityCheckToggleLock": 0xA5680, "ui/EntityCheckDaytimeLock": 0xA56B0,
            "ui/EntityCheckPermissions": 0x166270, "ui/EntityCheckGuidToSeq": 0x41550},
    S5SHA: {"ui/EntityCheckQuery": 0xA9170, "ui/EntityCheckQueryHook": 0xA932D, "ui/EntityCheckCandidateCall": 0xA9863,
            "ui/EntityCheckCandidate": 0xA4720, "ui/EntityCheckGeometry": 0xA4BC4, "ui/EntityCheckRefusal": 0xA508A,
            "ui/EntityCheckTracks": 0xA4A13, "ui/EntityCheckLock": 0xB2290, "ui/EntityCheckLockOffer": 0xB23ED,
            "ui/EntityCheckLockRules": 0xB24DC, "ui/EntityCheckLockWater": 0xB25BB, "ui/EntityCheckLockSuccess": 0xB2623,
            "ui/EntityCheckBuffLock": 0xA5630, "ui/EntityCheckToggleLock": 0xA56D0, "ui/EntityCheckDaytimeLock": 0xA5700,
            "ui/EntityCheckPermissions": 0x1662C0, "ui/EntityCheckGuidToSeq": 0x415A0},
}
NAMES[C6SHA] = dict(NAMES[C5SHA])  # client 27410447: the anchors stayed in place, their captured targets moved
NAMES[S3SHA] = dict(NAMES[S2SHA])  # server 27094742: the same code at the same addresses as 27054986
# kiln#181: the offer-byte JE is at +0xa2 in every measured candidate (the null-offer check precedes it).
for _names in NAMES.values():
    _names["ui/EntityCheckOffered"] = _names["ui/EntityCheckCandidate"] + 0xA2
CAPTURED = {
    CSHA: {"ui/EntityCheckIterEntity": 0x9BF9E0, "ui/EntityCheckDaytimeRange": 0xEA2C60,
           "ui/EntityCheckDaytimeDay": 0xEA2CA0, "ui/EntityCheckDaytimeNight": 0xEA4C90,
           "ui/EntityCheckSequence": 0xE8B680},
    SSHA: {"ui/EntityCheckIterEntity": 0x65B870, "ui/EntityCheckDaytimeRange": 0x949EB0,
           "ui/EntityCheckDaytimeDay": 0x949EF0, "ui/EntityCheckDaytimeNight": 0x94BEE0,
           "ui/EntityCheckSequence": 0x9327C0},
    C2SHA: {"ui/EntityCheckIterEntity": 0x9C6120, "ui/EntityCheckDaytimeRange": 0xEC2770,
            "ui/EntityCheckDaytimeDay": 0xEC27B0, "ui/EntityCheckDaytimeNight": 0xEC47A0,
            "ui/EntityCheckSequence": 0xEAB050},
    C3SHA: {"ui/EntityCheckIterEntity": 0x9C6090, "ui/EntityCheckDaytimeRange": 0xEC3250,
            "ui/EntityCheckDaytimeDay": 0xEC3290, "ui/EntityCheckDaytimeNight": 0xEC5280,
            "ui/EntityCheckSequence": 0xEABB30},
    C4SHA: {"ui/EntityCheckIterEntity": 0x9C63D0, "ui/EntityCheckDaytimeRange": 0xEC38E0,
            "ui/EntityCheckDaytimeDay": 0xEC3920, "ui/EntityCheckDaytimeNight": 0xEC5910,
            "ui/EntityCheckSequence": 0xEAC1C0},
    C5SHA: {"ui/EntityCheckIterEntity": 0x9C6640, "ui/EntityCheckDaytimeRange": 0xEC3C10,
            "ui/EntityCheckDaytimeDay": 0xEC3C50, "ui/EntityCheckDaytimeNight": 0xEC5C40,
            "ui/EntityCheckSequence": 0xEAC4F0},
    C6SHA: {"ui/EntityCheckIterEntity": 0x9C6710, "ui/EntityCheckDaytimeRange": 0xEC3CE0,
            "ui/EntityCheckDaytimeDay": 0xEC3D20, "ui/EntityCheckDaytimeNight": 0xEC5D10,
            "ui/EntityCheckSequence": 0xEAC5C0},
    S2SHA: {"ui/EntityCheckIterEntity": 0x65F480, "ui/EntityCheckDaytimeRange": 0x95B2E0,
            "ui/EntityCheckDaytimeDay": 0x95B320, "ui/EntityCheckDaytimeNight": 0x95D310,
            "ui/EntityCheckSequence": 0x943AB0},
    S3SHA: {"ui/EntityCheckIterEntity": 0x65F620, "ui/EntityCheckDaytimeRange": 0x95B870,
            "ui/EntityCheckDaytimeDay": 0x95B8B0, "ui/EntityCheckDaytimeNight": 0x95D8A0,
            "ui/EntityCheckSequence": 0x944040},
    S4SHA: {"ui/EntityCheckIterEntity": 0x65F4B0, "ui/EntityCheckDaytimeRange": 0x95B700,
            "ui/EntityCheckDaytimeDay": 0x95B740, "ui/EntityCheckDaytimeNight": 0x95D730,
            "ui/EntityCheckSequence": 0x943ED0},
    S5SHA: {"ui/EntityCheckIterEntity": 0x65F510, "ui/EntityCheckDaytimeRange": 0x95B8E0,
            "ui/EntityCheckDaytimeDay": 0x95B920, "ui/EntityCheckDaytimeNight": 0x95D910,
            "ui/EntityCheckSequence": 0x9440B0},
}
# the sequence lookup is captured from ui/EntityCheckTracks: its body is not unique (an identical lookup of another
# registry type). The game's calls of what Kiln calls or resumes at: each must equal its body-pinned twin.
TWINS = {"ui/EntityCheckBuffLockCall": "ui/EntityCheckBuffLock",
         "ui/EntityCheckPermissionsCall": "ui/EntityCheckPermissions",
         "ui/EntityCheckDaytimeLockCall": "ui/EntityCheckDaytimeLock",
         "ui/EntityCheckToggleLockCall": "ui/EntityCheckToggleLock",
         "ui/EntityCheckGuidToSeqCall": "ui/EntityCheckGuidToSeq",
         "ui/EntityCheckCandidateCallee": "ui/EntityCheckCandidate",
         "ui/EntityCheckGeometryExit": "ui/EntityCheckRefusal",
         "ui/EntityCheckOfferRefusal": "ui/EntityCheckRefusal"}
for _sha, _names in CAPTURED.items():
    _names.update({twin: NAMES[_sha][body] for twin, body in TWINS.items()})
CLIENT_ONLY = {"ui/EntityCheckOpenHud"}
# The strategy each exe's code matches, where a symbol has one per code shape (find[1]: server 27054986's).
STRATEGY = {name: {CSHA: 0, SSHA: 0, S2SHA: 1, C2SHA: 1, C3SHA: 1, S3SHA: 1, C4SHA: 1, C5SHA: 1, S4SHA: 1, C6SHA: 1, S5SHA: 1}
            for name in ("ui/EntityCheckQueryHook", "ui/EntityCheckCandidateCall", "ui/EntityCheckGeometry")}
_COMMON = {"ui/entity_check.perm": 0xF88, "ui/entity_check.offer_offered": 0x2D,
           "ui/entity_check.offer_override": 0xC, "ui/entity_check.offer_default": 0x8,
           "ui/entity_check.lock_item": 0x10, "ui/entity_check.dyn_used": 0x1,
           "ui/entity_check.lock_permission": 0x14, "ui/entity_check.toggle_extinguished": 0x10,
           "ui/entity_check.lock_water": 0x19, "ui/entity_check.lock_success": 0xE0,
           "ui/entity_check.seq_tracks": 0x10, "ui/entity_check.seq_count": 0x14,
           # since 0.2.0-dev.32.16 (pr-s5-core): the lock helpers' enable flags (their own bodies), the candidate test's
           # spark code (ui/EntityCheckSpark), the event walk's layout (ui/EntityCheckEventWalk) and the track stride
           # (a fixed value: only the scale of ui/EntityCheckTracks' lea rcx,[rax+rax*8] / [rdx+rcx*8] holds it)
           "ui/entity_check.buff_enable": 0x64, "ui/entity_check.daytime_enable": 0xA0,
           "ui/entity_check.spark_out": 0x1E, "ui/entity_check.track_stride": 0x48,
           "ui/entity_check.track_event_count": 4, "ui/entity_check.event_payload": 4,
           "ui/entity_check.event_stride": 0xC}
FIXED = {"ui/entity_check.track_stride"}
# ui/entity_check.block: the raw disp8 of lea rdx,[rbp+block] (0xa0 = -0x60, 0xe0 = -0x20)
CONSTANTS = {CSHA: {**_COMMON, "ui/entity_check.player": 0xF90, "ui/entity_check.block": 0xA0},
             SSHA: {**_COMMON, "ui/entity_check.player": 0xF90, "ui/entity_check.block": 0xA0},
             S2SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0},
             C2SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0},
             C3SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0},
             C4SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0},
             C5SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0},
             C6SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0},
             S3SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0},
             S4SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0},
             S5SHA: {**_COMMON, "ui/entity_check.player": 0xF98, "ui/entity_check.block": 0xE0}}
CLIENT_CONSTANTS = {"ui/entity_check.open_hud": 0x30F29E01, "ui/entity_check.open_hud_screen": 0x60}
UNSCOPED = {"ui/EntityCheckQuery", "ui/EntityCheckCandidate", "ui/EntityCheckLock", "ui/EntityCheckBuffLock",
            "ui/EntityCheckToggleLock", "ui/EntityCheckDaytimeLock", "ui/EntityCheckPermissions",
            "ui/EntityCheckGuidToSeq", "ui/EntityCheckOpenHud", "ui/EntityCheckEventWalk"}
# The code layout of each exe (offsets from the function's start). Client 26430625 and server 26430253 carry the same
# code; server 27054986 moved the query update's frame and added a call at the candidate test's rules' join.
_OLD = {"query_size": 0xB4B, "cand_size": 0x9A3, "lock_size": 0x4CF, "block": -0x60, "player": 0xF90,
        "hook": 0x262, "hook_regs": ("xmm13", "xmm12", "xmm14"),
        "infos": (0x22D, "rbx, qword ptr [rbp + 0x78]"), "iter_lea": 0x231, "iter_call": 0x23B, "perm_lea": 0x243,
        "perm_call": 0x24C, "fill_lea": (0x2F, 0x41),
        "join": 0x4A4, "geometry": 0x4AC, "refusal": 0x94A, "range_call": 0x4F3,
        "geometry_first": (("lea", "rcx, [rsp + 0x50]"), ("mov", "rax, qword ptr [rbp + 0x170]"), ("mov", "r9d, esi")),
        "geometry_len": 15}
_NEW = {"query_size": 0xBB6, "cand_size": 0x9C3, "lock_size": 0x4CF, "block": -0x20, "player": 0xF98,
        "hook": 0x1BD, "hook_regs": ("xmm13", "xmm14", "xmm15"),
        "infos": (0x18F, "rbx, qword ptr [rbp + 0xb8]"), "iter_lea": 0x181, "iter_call": 0x196,
        "perm_lea": 0x19E, "perm_call": 0x1A7, "fill_lea": (0x2F, 0x41),
        "join": 0x4A4, "geometry": 0x4A4, "refusal": 0x96A, "range_call": 0x50F, "root_call": 0x4BB,
        "geometry_first": (("mov", "r8, qword ptr [r12 + 0x148]"), ("mov", "r9d, esi"),
                           ("mov", "rdx, qword ptr [r12 + 0x128]")),
        "geometry_len": 19}
# the event walk and the client's track function (actor_client_play's sequence track) of each exe
LAYOUT = {CSHA: dict(_OLD, event_walk=0x217680, track=0xE8B790), SSHA: dict(_OLD, event_walk=0x34620, daytime_slot=0x408),
          S2SHA: dict(_NEW, event_walk=0x35450, daytime_slot=0x418),
          C2SHA: dict(_NEW, event_walk=0x219AF0, track=0xEAB160, daytime_slot=0x418),
          C3SHA: dict(_NEW, event_walk=0x219AF0, track=0xEABC40, daytime_slot=0x418),
          C4SHA: dict(_NEW, event_walk=0x219C20, track=0xEAC2D0, daytime_slot=0x418),
          C5SHA: dict(_NEW, event_walk=0x219C70, track=0xEAC600, daytime_slot=0x418),
          C6SHA: dict(_NEW, event_walk=0x219C70, track=0xEAC6D0, daytime_slot=0x418),
          S3SHA: dict(_NEW, event_walk=0x35450, daytime_slot=0x418),
          S4SHA: dict(_NEW, event_walk=0x35450, daytime_slot=0x418),
          S5SHA: dict(_NEW, event_walk=0x354A0, daytime_slot=0x418)}
# since 0.2.0-dev.32.16: the candidate test's spark refusal (+0xb2: its last rule's test, then out = {0x1e, 0, 0, 0}) and
# the event walk (the whole function, the same bytes on every exe but one call's rel32) anchor their captures
for _sha, _names in NAMES.items():
    _names.update({"ui/EntityCheckSpark": _names["ui/EntityCheckCandidate"] + 0xB2,
                   "ui/EntityCheckEventWalk": LAYOUT[_sha]["event_walk"]})
COMPONENTS = ("InteractionOfferRuntime", "InteractionLock", "DynamicInteractionLock", "BuffContainer",
              "ServerToggleState", "DynamicIsInWaterCheck")
HELPER_SIZES = (("ui/EntityCheckBuffLock", 0x91), ("ui/EntityCheckToggleLock", 0x22), ("ui/EntityCheckDaytimeLock", 0x92),
                ("ui/EntityCheckPermissions", 0x2E), ("ui/EntityCheckGuidToSeq", 0x130), ("ui/EntityCheckSequence", 0xAC))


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


def fragment(doc, names, constants):
    return {"symbols": {n: d for n, d in doc["symbols"].items() if n in names},
            "constants": {n: d for n, d in doc["constants"].items() if n in constants},
            "features": {n: d for n, d in doc["features"].items() if n == FEATURE}}


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def qualified(gate):
    """The SHA-256s a feature's qualification names (one build, or "builds")."""
    return [b["exe_sha256"] for b in gate["builds"]] if "builds" in gate else [gate["exe_sha256"]]


def cases(client, server):
    class EntityCheckSigdbTest(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.images = {"c": Image(client), "s": Image(server)}
            cls.paths = {"c": client, "s": server}
            cls.sha = {"c": sha256(client), "s": sha256(server)}
            cls.docs = {"c": merged(ROOT / "sigdb" / "symbols" / "client.json"),
                        "s": merged(ROOT / "sigdb" / "symbols" / "server.json")}
            cls.frag = {}
            cls.res = {}
            for side in "cs":
                sha = cls.sha[side]
                names = set(NAMES.get(sha, {})) | set(CAPTURED.get(sha, {}))
                consts = set(CONSTANTS.get(sha, {})) | (set(CLIENT_CONSTANTS) if side == "c" else set())
                f = fragment(cls.docs[side], names, consts)
                f["constants"]["fixture/unrelated"] = {"value": 1}
                f["features"]["fixture.unrelated"] = {"constants": ["fixture/unrelated"]}
                cls.frag[side] = f
                cls.res[side] = Resolver(cls.images[side], f).run()
            cls.md = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.md.detail = True

        def known(self):
            if self.sha["c"] not in CLIENT_BUILDS or self.sha["s"] not in SERVER_BUILDS:
                self.skipTest("not a measured pair of exes (test_pinned_images says which)")

        def rva(self, side, name):
            sha = self.sha[side]
            return {**NAMES[sha], **CAPTURED[sha]}[name]

        def lay(self, side):
            return LAYOUT[self.sha[side]]

        def strategy(self, side, name):
            """The find[] index written for this exe's code, and its spec."""
            k = STRATEGY.get(name, {}).get(self.sha[side], 0)
            return k, self.frag[side]["symbols"][name]["find"][k]

        def code(self, side, lo, size):
            img = self.images[side].img
            return {i.address: i for i in self.md.disasm(img[lo:lo + size], lo)}

        def at(self, code, address, mnemonic, operands):
            self.assertIn(address, code, f"{address:#x} is not an instruction boundary")
            self.assertEqual((code[address].mnemonic, code[address].op_str), (mnemonic, operands), f"{address:#x}")

        def norm(self, side, lo, size):
            out = []
            for i in self.code(side, lo, size).values():
                s = f"{i.mnemonic} {i.op_str}"
                s = re.sub(r"rip [+-] 0x[0-9a-f]+", "rip+X", s)
                s = re.sub(r"0x[0-9a-f]{5,}", "ADDR", s)
                out.append(s)
            return out

        def targets(self, code):
            return {i.operands[0].imm for i in code.values() if (i.mnemonic.startswith("j") or i.mnemonic == "call")
                    and i.operands and i.operands[0].type == X86_OP_IMM}

        def require(self, side):
            self.known()
            if not self.res[side][2].get(FEATURE):
                self.skipTest("signature resolution is checked separately")

        def refused(self, side, edits, symbol=None, reason=None):
            image = changed(self.images[side], edits)
            symbols, _, features = Resolver(image, self.frag[side]).run()
            self.assertFalse(features.get(FEATURE), features)
            self.assertTrue(features["fixture.unrelated"])
            if symbol:
                self.assertFalse(symbols.get(symbol, {}).get("ok"), symbols.get(symbol))
                if reason:
                    self.assertIn(reason, symbols[symbol].get("error", ""))

        # ---- resolution ----

        def test_pinned_images(self):
            for side, builds in (("c", CLIENT_BUILDS), ("s", SERVER_BUILDS)):
                self.assertIn(self.sha[side], builds, f"expected one of {list(builds.values())}")
                print(f"PINNED {side} {builds[self.sha[side]]} {self.sha[side]}", flush=True)

        def test_resolution_is_unique_and_function_scoped(self):
            self.known()
            for side in "cs":
                sha = self.sha[side]
                symbols, constants, features = self.res[side]
                names = {**NAMES[sha], **CAPTURED[sha]}
                feature = self.frag[side]["features"][FEATURE]
                self.assertEqual(set(feature["symbols"]), set(names))
                for name in names:
                    with self.subTest(side=side, symbol=name):
                        self.assertTrue(symbols.get(name, {}).get("ok"), symbols.get(name))
                        self.assertEqual(symbols[name]["rva"], self.rva(side, name))
                img = self.images[side]
                for name, definition in self.frag[side]["symbols"].items():
                    k, spec = self.strategy(side, name)
                    with self.subTest(side=side, pattern=name):
                        self.assertEqual(symbols[name]["source"], f"{name}.find[{k}]", "the strategy of this build's code")
                    for j, other in enumerate(definition["find"]):
                        lo, hi = img.text_va, img.text_va + len(img.text)
                        if "scope" in other:
                            scope = other["scope"]["symbol"]
                            lo = symbols[scope]["rva"]
                            hi = min(hi, lo + other["scope"]["size"])
                            size = {"ui/EntityCheckQuery": "query_size", "ui/EntityCheckCandidate": "cand_size",
                                    "ui/EntityCheckLock": "lock_size"}[scope]
                            if j == k:
                                self.assertLessEqual(other["scope"]["size"], self.lay(side)[size],
                                                     f"{name}: the scope ends inside {scope}")
                        else:
                            self.assertIn(name, UNSCOPED)
                        with self.subTest(side=side, pattern=name, strategy=j):
                            hits = Resolver(img, {}).scan(parse(other["pattern"])[0], lo, hi)
                            # one strategy per code shape: another build's pattern matches nothing here
                            self.assertEqual(hits, [self.rva(side, name) - other.get("offset", 0)] if j == k else [])
                consts = {**CONSTANTS[sha], **(CLIENT_CONSTANTS if side == "c" else {})}
                self.assertEqual(set(feature["constants"]), set(consts))
                for name, want in consts.items():
                    with self.subTest(side=side, constant=name):
                        self.assertTrue(constants[name].get("ok"), constants[name])
                        self.assertEqual(constants[name]["value"], want)
                        if name in FIXED:
                            self.assertEqual(constants[name]["source"], "fixed")
                            continue
                        votes = int(constants[name]["source"].split()[0])
                        self.assertEqual(votes, self.frag[side]["constants"][name]["min_votes"],
                                         "min_votes is every capture of this build's strategies")
                self.assertTrue(features[FEATURE])
            print(f"RESOLVED server {SERVER_BUILDS[self.sha['s']]}: " +
                  ", ".join(f"{n}={v:#x}" for n, v in {**NAMES[self.sha['s']], **CAPTURED[self.sha['s']]}.items()),
                  flush=True)

        def test_client_fragment_only_extends_the_server_one(self):
            over = json.loads((ROOT / "sigdb/symbols/client.d/ui-entity-check.json").read_text())
            base = json.loads((ROOT / "sigdb/symbols/server.d/ui-entity-check.json").read_text())
            self.assertEqual(over["extends"], "server.d/ui-entity-check.json")
            self.assertEqual(set(over["symbols"]), CLIENT_ONLY)
            self.assertEqual(set(over["constants"]), set(CLIENT_CONSTANTS))
            self.assertFalse(set(over["symbols"]) & set(base["symbols"]))
            self.assertEqual(set(over["features"][FEATURE]["symbols"]) - CLIENT_ONLY,
                             set(base["features"][FEATURE]["symbols"]))
            self.assertEqual(set(over["features"][FEATURE]["constants"]) - set(CLIENT_CONSTANTS),
                             set(base["features"][FEATURE]["constants"]))

        def test_measured_build_qualification(self):
            # The measured builds are data (sigdb::qualified, since 0.2.0-dev.32.6): each entry names its exe and every
            # value measured there; the adapter compiles in no build and no value.
            server = json.loads((ROOT / "sigdb/symbols/server.d/ui-entity-check.json").read_text())
            gate = server["features"][FEATURE]["qualification"]
            self.assertEqual((gate["side"], gate["level"]), ("server", "static"))
            self.assertEqual(qualified(gate), list(SERVER_BUILDS))
            self.assertEqual([b["steam_build"] for b in gate["builds"]], list(SERVER_BUILDS.values()))
            for b in gate["builds"]:
                with self.subTest(server=b["steam_build"]):
                    self.assertEqual(b["constants"], CONSTANTS[b["exe_sha256"]])
            gate = self.frag["c"]["features"][FEATURE]["qualification"]
            self.assertEqual((gate["side"], gate["level"], qualified(gate)), ("client", "static", list(CLIENT_BUILDS)))
            self.assertEqual([b["steam_build"] for b in gate["builds"]], list(CLIENT_BUILDS.values()))
            for b in gate["builds"]:
                with self.subTest(client=b["steam_build"]):
                    self.assertEqual(b["constants"], {**CONSTANTS[b["exe_sha256"]], **CLIENT_CONSTANTS})
            self.assertIn(self.sha["s"], qualified(self.frag["s"]["features"][FEATURE]["qualification"]))
            self.assertIn(self.sha["c"], qualified(gate))
            # the entry of the exes under test is what they resolve to
            for side in "cs":
                if not self.res[side][2].get(FEATURE):
                    continue
                entry = next(b for b in self.frag[side]["features"][FEATURE]["qualification"]["builds"]
                             if b["exe_sha256"] == self.sha[side])
                for name, value in entry["constants"].items():
                    with self.subTest(side=side, constant=name):
                        self.assertEqual(self.res[side][1][name]["value"], value)

        def test_no_other_capability_depends_on_these_anchors(self):
            mine = set(CLIENT_CONSTANTS) | CLIENT_ONLY | set(TWINS)
            for sha in NAMES:
                mine |= set(NAMES[sha]) | set(CAPTURED[sha]) | set(CONSTANTS[sha])
            for side in "cs":
                for name, definition in self.docs[side]["features"].items():
                    if name != FEATURE:
                        with self.subTest(side=side, feature=name):
                            used = set(definition.get("symbols", [])) | set(definition.get("constants", []))
                            self.assertFalse(used & mine)

        # ---- the same code on every exe ----

        def test_client_and_server_code_are_the_same(self):
            self.require("s")
            c, s = (self.rva("c", "ui/EntityCheckCandidate"), self.rva("s", "ui/EntityCheckCandidate"))
            lc, ls = self.lay("c"), self.lay("s")
            for name, size in HELPER_SIZES:
                with self.subTest(name=name):
                    self.assertEqual(self.norm("c", self.rva("c", name), size), self.norm("s", self.rva("s", name), size))
            # the candidate test: its rules up to the join, the refusal exit and the error tails after it, the epilogue
            self.assertEqual(self.norm("c", c, lc["join"]), self.norm("s", s, ls["join"]))
            self.assertEqual(self.norm("c", c + lc["refusal"], lc["cand_size"] - lc["refusal"]),
                             self.norm("s", s + ls["refusal"], ls["cand_size"] - ls["refusal"]))
            ec, es = (self.code("c", c + lc["refusal"], 0x17), self.code("s", s + ls["refusal"], 0x17))
            epi_c, epi_s = (ec[c + lc["refusal"] + 0x12].operands[0].imm, es[s + ls["refusal"] + 0x12].operands[0].imm)
            self.assertEqual(self.norm("c", epi_c, 0x26), self.norm("s", epi_s, 0x26))
            if GENERATION[self.sha["s"]] == GENERATION[self.sha["c"]]:
                # the same generation (26430625 / 26430253, 27054636 / 27054986): the whole test, the lock check and
                # the query update as the client's
                for name, size in (("ui/EntityCheckCandidate", "cand_size"), ("ui/EntityCheckLock", "lock_size"),
                                   ("ui/EntityCheckQuery", "query_size")):
                    with self.subTest(name=name):
                        self.assertEqual(self.norm("c", self.rva("c", name), lc[size]),
                                         self.norm("s", self.rva("s", name), ls[size]))
                return
            # across generations: the lock check is the same but for the press's program slots ([rsi + 0x3b8...]: two
            # systems more since 27054986); the query update is other code (its hook site and frame are checked below)
            old, new = ("c", "s") if GENERATION[self.sha["c"]] == 1 else ("s", "c")
            a = self.norm(old, self.rva(old, "ui/EntityCheckLock"), self.lay(old)["lock_size"])
            b = self.norm(new, self.rva(new, "ui/EntityCheckLock"), self.lay(new)["lock_size"])
            self.assertEqual([i.split(" ")[0] for i in a], [i.split(" ")[0] for i in b])
            slot = re.compile(r"\[rsi \+ 0x([0-9a-f]+)\]")
            moved = []
            for k, (x, y) in enumerate(zip(a, b)):
                if x != y:
                    self.assertEqual(slot.sub("[rsi + SLOT]", x), slot.sub("[rsi + SLOT]", y), f"instruction {k}")
                    self.assertTrue(all(int(v, 16) >= 0x3B8 for v in slot.findall(x) + slot.findall(y)))
                    moved.append((slot.findall(x)[0], slot.findall(y)[0]))
            self.assertIn(("408", "418"), moved, "the Daytime slot the daytime lock gets")
            self.assertNotIn("3c8", {m[0] for m in moved}, "the BasicPlayerInfos slot stays")
            self.assertNotIn("18", {m[0] for m in moved}, "the BuffContainer slot stays")

        # ---- the query update and the hook in it ----

        def test_query_hook_site(self):
            for side in "cs":
                self.require(side)
                lay = self.lay(side)
                upd = self.rva(side, "ui/EntityCheckQuery")
                code = self.code(side, upd, lay["query_size"])
                hook = upd + lay["hook"]
                self.assertEqual(self.rva(side, "ui/EntityCheckQueryHook"), hook)
                ins = [code[hook], code[hook + 4], code[hook + 9]]
                r = lay["hook_regs"]
                self.assertEqual([(i.mnemonic, i.op_str) for i in ins],
                                 [("movups", f"{r[0]}, xmmword ptr [rax]"), ("movups", f"{r[1]}, xmmword ptr [rax + 0x10]"),
                                  ("movups", f"{r[2]}, xmmword ptr [rax + 0x20]")])
                self.assertEqual(sum(i.size for i in ins), 14)
                for i in ins:
                    self.assertFalse(any(op.type == X86_OP_MEM and op.mem.base == X86_REG_RIP for op in i.operands))
                self.assertFalse({t for t in self.targets(code) if hook < t < hook + 14})
                self.assertFalse([i for i in code.values() if i.mnemonic == "jmp" and i.operands[0].type != X86_OP_IMM],
                                 "the update has no jump table that could land in the hook")
                # right before: IterEntity(iterator, &[rbp+player]) and PlayerPermissions(&[rbp+perm], id, the block's
                # BasicPlayerInfos at block+0xd8)
                self.at(code, upd + lay["iter_lea"], "lea", f"rdx, [rbp + {lay['player']:#x}]")
                self.at(code, upd + lay["iter_lea"] + 7, "mov", "rcx, r14")
                self.at(code, upd + lay["iter_call"], "call", hex(self.rva(side, "ui/EntityCheckIterEntity")))
                self.at(code, upd + lay["infos"][0], "mov", lay["infos"][1])
                self.assertEqual(int(lay["infos"][1].split("+ ")[1].rstrip("]"), 16), lay["block"] + 0xD8)
                self.at(code, upd + lay["iter_call"] + 5, "mov", "r8, rbx")
                self.at(code, upd + lay["perm_lea"], "lea", "rcx, [rbp + 0xf88]")
                self.at(code, upd + lay["perm_call"], "call", hex(self.rva(side, "ui/EntityCheckPermissions")))
                # nothing between them and the hook writes the player's id or the permission byte, or calls
                between = [i for a, i in code.items() if upd + lay["perm_call"] < a < hook]
                self.assertFalse([i for i in between if i.mnemonic in ("call", "ret") or i.mnemonic.startswith("j")])
                self.assertFalse([i for i in between if i.op_str.split(",")[0].startswith(("byte ptr", "dword ptr",
                                                                                            "qword ptr"))])
                # rbp is the update's frame pointer from its prologue on: never written again before the hook
                self.at(code, upd + 4, "lea", "rbp, [rsp - 0xf68]")
                writes = [hex(a) for a, i in code.items() if upd + 8 < a < hook and "rbp" in i.op_str.split(",")[0]
                          and i.op_str.split(",")[0].strip() in ("rbp", "ebp")]
                self.assertEqual(writes, [])
                # the block the iterator fills is the one the game hands the candidate test
                block = f"rdx, [rbp - {-lay['block']:#x}]"
                for off in lay["fill_lea"]:
                    self.at(code, upd + off, "lea", block)
                call = self.rva(side, "ui/EntityCheckCandidateCall")
                self.at(code, call - 0x2A, "lea", block)
                self.at(code, call - 0x3F, "movzx", "eax, byte ptr [rbp + 0xf88]")
                self.at(code, call - 0x26, "mov", "byte ptr [rsp + 0x30], al")
                self.at(code, call, "call", hex(self.rva(side, "ui/EntityCheckCandidate")))
                # and both of the update's calls of the test pass that block and that byte
                test = hex(self.rva(side, "ui/EntityCheckCandidate"))
                calls = [a for a, i in code.items() if i.mnemonic == "call" and i.op_str == test]
                self.assertEqual(len(calls), 2)
                for a in calls:
                    before = [i for b, i in code.items() if a - 0x50 < b < a]
                    self.assertIn(("lea", block), [(i.mnemonic, i.op_str) for i in before])
                    self.assertIn(("movzx", "eax, byte ptr [rbp + 0xf88]"), [(i.mnemonic, i.op_str) for i in before])
            # IterEntity writes the id through its second argument
            for side in "cs":
                it = self.code(side, self.rva(side, "ui/EntityCheckIterEntity"), 0x30)
                stores = [i.op_str for i in it.values() if i.mnemonic == "mov" and i.op_str.startswith("dword ptr [")]
                self.assertTrue(all(s.startswith(("dword ptr [rdx]", "dword ptr [r8]")) for s in stores), stores)

        # ---- the candidate test ----

        def test_crafting_offer_hook_skips_only_the_prompt_byte(self):
            for side in "cs":
                self.require(side)
                lo = self.rva(side, "ui/EntityCheckCandidate")
                code = self.code(side, lo, self.lay(side)["cand_size"])
                hook = self.rva(side, "ui/EntityCheckOffered")
                refusal = self.rva(side, "ui/EntityCheckRefusal")
                self.assertEqual(hook, lo + 0xA2)
                self.at(code, hook - 0xD, "test", "rbx, rbx")
                self.at(code, hook - 0xA, "je", hex(refusal))  # missing runtime still refuses
                self.at(code, hook - 4, "cmp", "byte ptr [rbx + 0x2d], 0")
                self.at(code, hook, "je", hex(refusal))
                self.assertEqual(self.rva(side, "ui/EntityCheckOfferRefusal"), refusal)
                # A relocatable 16-byte JE/mov/call block: no branch enters its interior. The trampoline executes
                # this JE with only ZF cleared for a crafting call, then goes on to the original spark/knowledge/etc.
                self.assertEqual([code[hook + off].size for off in (0, 6, 11)], [6, 5, 5])
                self.at(code, hook + 6, "mov", "rcx, qword ptr [r12 + 0x30]")
                self.at(code, hook + 11, "call", code[hook + 11].op_str)
                self.at(code, hook + 16, "test", "al, al")
                self.assertFalse({t for t in self.targets(code) if hook < t < hook + 16})
                for off in (0, 6, 11):
                    self.assertFalse(any(op.type == X86_OP_MEM and op.mem.base == X86_REG_RIP
                                         for op in code[hook + off].operands))

        def test_candidate_rules_end_at_the_geometry_site(self):
            for side in "cs":
                self.require(side)
                lay = self.lay(side)
                lo = self.rva(side, "ui/EntityCheckCandidate")
                code = self.code(side, lo, lay["cand_size"])
                geo, refusal, join = lo + lay["geometry"], lo + lay["refusal"], lo + lay["join"]
                self.assertEqual((self.rva(side, "ui/EntityCheckGeometry"), self.rva(side, "ui/EntityCheckRefusal")),
                                 (geo, refusal))
                first, at = [], geo
                while at < geo + lay["geometry_len"]:
                    first.append(code[at])
                    at += code[at].size
                self.assertEqual(at, geo + lay["geometry_len"], "the hook takes whole instructions")
                self.assertGreaterEqual(lay["geometry_len"], 14)
                self.assertEqual(tuple((i.mnemonic, i.op_str) for i in first), lay["geometry_first"])
                for i in first:
                    self.assertFalse(any(op.type == X86_OP_MEM and op.mem.base == X86_REG_RIP for op in i.operands))
                self.assertFalse({t for t in self.targets(code) if geo < t < geo + lay["geometry_len"]})
                self.assertFalse([i for i in code.values() if i.mnemonic == "jmp" and i.operands[0].type != X86_OP_IMM],
                                 "the test has no jump table that could land in the hook")
                self.assertIn(join, self.targets(code))
                if geo != join:  # 26430253 and the client: a rip-relative movss at the join, the hook right after it
                    self.at(code, join, "movss", code[join].op_str)
                    self.assertEqual(join + code[join].size, geo)
                # the refusal exit: out = {6,0,0,0}, then the epilogue every refusal takes
                self.at(code, refusal + 0xE, "mov", "byte ptr [r15], 6")
                epi = code[refusal + 0x12].operands[0].imm
                self.at(code, epi, "mov", "rbx, qword ptr [rsp + 0x250]")
                self.at(code, epi + 0x8, "mov", "rax, r15")
                rets = [a for a, i in code.items() if epi <= a < epi + 0x30 and i.mnemonic == "ret"]
                self.assertEqual(len(rets), 1)
                # the epilogue restores what the prologue saved (rbx, xmm6); xmm7..10 are saved only after the hook
                self.assertIn(("movaps", "xmm6, xmmword ptr [rsp + 0x200]"),
                              [(i.mnemonic, i.op_str) for a, i in code.items() if epi <= a < rets[0]])
                self.at(code, lo + 0x2D, "movaps", "xmmword ptr [rax - 0x48], xmm6")
                saves = [a for a, i in code.items() if i.mnemonic == "movaps" and re.fullmatch(
                    r"xmmword ptr \[rsp \+ 0x[0-9a-f]+\], xmm([7-9]|1[0-5])", i.op_str)]
                self.assertTrue(saves and min(saves) > geo, [hex(a) for a in saves])
                # every jump out of the rule section goes to the refusal exit, the spark exit or stays inside
                spark = lo + 0xCE
                self.at(code, lo + 0xCA, "mov", "byte ptr [r15], 0x1e")
                self.assertEqual(code[spark].operands[0].imm, epi)
                outs = {i.operands[0].imm for a, i in code.items() if lo <= a < join and i.mnemonic.startswith("j")
                        and i.operands and i.operands[0].type == X86_OP_IMM and not lo <= i.operands[0].imm <= join}
                self.assertEqual(outs, {refusal, epi})
                self.assertFalse([i for a, i in code.items() if lo <= a < geo and i.mnemonic in ("ret", "int3")])
                # r15 is out from +0x2a on and nothing in the rules writes it; the only non-stack stores are into out
                self.at(code, lo + 0x2A, "mov", "r15, rcx")
                for a, i in code.items():
                    if lo + 0x2D < a < geo:
                        dst = i.op_str.split(",")[0]
                        if i.mnemonic.startswith("mov") and "ptr [" in dst:
                            self.assertTrue(any(r in dst for r in ("rsp", "rbp", "r15")), f"{a:#x} {i.op_str}")
                        self.assertFalse(i.mnemonic in ("mov", "lea") and dst.strip() == "r15", f"{a:#x}")
                # the arguments Kiln does not supply (r8 home, a5, a6, the float) are read only from the geometry on;
                # the permission byte (a7) is read by the rules
                for a, i in code.items():
                    for slot in ("[rbp + 0x160]", "[rbp + 0x170]", "[rbp + 0x178]", "[rbp + 0x188]"):
                        if slot in i.op_str:
                            self.assertGreaterEqual(a, geo, f"{a:#x} reads {slot} before the geometry")
                self.at(code, lo + 0x2F3, "movzx", "r13d, byte ptr [rbp + 0x180]")
                self.at(code, lo + 0x7, "mov", "qword ptr [rax + 0x18], r8")
                # from the hook to the range and view test nothing decides: no branch, the test's own call
                rng = lo + lay["range_call"]
                self.at(code, rng, "call", code[rng].op_str)
                self.assertFalse([i for a, i in code.items() if geo <= a < rng and (i.mnemonic.startswith("j")
                                                                                    or i.mnemonic == "ret")])
                self.at(code, rng + 5, "cmp", "byte ptr [rsp + 0x50], 0")
                self.at(code, rng + 0xA, "jne", hex(refusal))
                if "root_call" in lay:
                    # 27054986's addition at the join: the entity the range test measures from, root(block world, block
                    # +0x128, block +0x148, the entity); its result goes only into the range test's entity argument
                    root = lo + lay["root_call"]
                    self.at(code, root - 0x4, "mov", "rcx, qword ptr [r12]")
                    callee = code[root].operands[0].imm
                    self.at(code, root + 0x5 + 0x8, "mov", "r9d, eax")
                    used = [i for a, i in code.items() if root < a < rng and ("eax" in i.op_str or "rax" in i.op_str)]
                    self.assertEqual([(i.mnemonic, i.op_str) for i in used], [("mov", "r9d, eax")])
                    self.assertFalse([i for a, i in code.items()
                                      if root + 0xD < a < rng and "r9" in i.op_str.split(",")[0]])
                    # a recursion over GetComponent and an existence test, writing only its own frame
                    body = self.code(side, callee, 0x9B)
                    self.assertFalse([i for i in body.values() if i.mnemonic.startswith("mov") and "ptr [" in
                                      i.op_str.split(",")[0] and "rsp" not in i.op_str.split(",")[0]])

        # ---- the press's lock helpers ----

        def test_lock_helpers(self):
            for side in "cs":
                self.require(side)
                checks = (("ui/EntityCheckBuffLock", 0x91, "byte ptr [rcx + 0x64]"),
                          ("ui/EntityCheckToggleLock", 0x22, "byte ptr [rcx + 0x3c]"),
                          ("ui/EntityCheckDaytimeLock", 0x92, "byte ptr [rcx + 0xa0]"))
                for name, size, flag in checks:
                    lo = self.rva(side, name)
                    code = self.code(side, lo, size)
                    with self.subTest(side=side, helper=name):
                        cmp = [i for i in code.values() if i.mnemonic == "cmp" and i.op_str == flag + ", 0"]
                        self.assertEqual(len(cmp), 1)
                        je = next(i for i in code.values() if i.address > cmp[0].address and i.mnemonic == "je")
                        tgt = code[je.operands[0].imm]
                        path = [i for a, i in sorted(code.items()) if a >= tgt.address][:6]
                        self.assertTrue(any((i.mnemonic, i.op_str) in (("xor", "al, al"),) for i in path),
                                        f"{name}: the disabled path answers 0")
                        stores = [i for i in code.values() if i.mnemonic.startswith("mov") and
                                  i.op_str.split(",")[0].startswith(("byte ptr", "dword ptr", "qword ptr")) and
                                  "rsp" not in i.op_str.split(",")[0]]
                        self.assertEqual(stores, [], f"{name} stores into memory")
                        calls = [i.operands[0].imm for i in code.values() if i.mnemonic in ("call", "jmp") and
                                 i.operands and i.operands[0].type == X86_OP_IMM and not lo <= i.operands[0].imm < lo + size]
                        if name != "ui/EntityCheckDaytimeLock":
                            self.assertEqual(calls, [])
                        else:
                            leaves = {self.rva(side, n) for n in ("ui/EntityCheckDaytimeRange", "ui/EntityCheckDaytimeDay",
                                                                  "ui/EntityCheckDaytimeNight")}
                            self.assertEqual(set(calls), leaves)
                            for leaf in leaves:
                                lc = list(self.md.disasm(self.images[side].img[leaf:leaf + 0x40], leaf))
                                end = next(k for k, i in enumerate(lc) if i.mnemonic == "ret")
                                body = lc[:end + 1]
                                if any(i.mnemonic == "ret" for i in lc[end + 1:end + 8]):
                                    body = lc[:next(k for k, i in enumerate(lc) if k > end and i.mnemonic == "ret") + 1]
                                self.assertFalse([i for i in body if i.mnemonic in ("call", "jmp") or
                                                  (i.mnemonic.startswith("mov") and "ptr [" in i.op_str.split(",")[0])])
                # PlayerPermissions: a leaf storing only through its out argument
                lo = self.rva(side, "ui/EntityCheckPermissions")
                code = self.code(side, lo, 0x2E)
                self.at(code, lo, "lea", "eax, [rdx - 1]")
                self.at(code, lo + 3, "cmp", "eax, 0x3fe")
                self.assertEqual({i.op_str.split(",")[0] for i in code.values() if i.mnemonic == "mov" and "ptr" in
                                  i.op_str.split(",")[0]}, {"byte ptr [rcx]"})
                self.assertFalse([i for i in code.values() if i.mnemonic == "call"])
                # GuidToSeq: zero GUID -> 0, else FNV-1a 32 over the 16 bytes in memory order
                lo = self.rva(side, "ui/EntityCheckGuidToSeq")
                code = list(self.code(side, lo, 0x130).values())
                self.assertEqual(sum(1 for i in code if i.mnemonic == "imul" and i.op_str.endswith("0x1000193")), 16)
                self.assertTrue(any(i.mnemonic == "xor" and i.op_str.endswith("0x811c9dc5") for i in code))
                self.assertFalse([i for i in code if i.mnemonic == "call" or
                                  (i.mnemonic.startswith("mov") and "ptr [" in i.op_str.split(",")[0] and
                                   "rsp" not in i.op_str.split(",")[0])])
                # the sequence lookup: a leaf
                lo = self.rva(side, "ui/EntityCheckSequence")
                code = list(self.code(side, lo, 0xAC).values())
                self.assertFalse([i for i in code if i.mnemonic == "call" or
                                  (i.mnemonic.startswith("mov") and "ptr [" in i.op_str.split(",")[0] and
                                   "rsp" not in i.op_str.split(",")[0])])
            # FNV-1a over 16 bytes as the adapter recomputes it (a check of the oracle the host tests use)
            self.assertEqual(fnv("keen::ecs::InteractionLock"), 0xFBA1F222)

        def press(self):
            """The press's program (player_control_action_sequence) on the server exe: from its committed catalog, else
            read from the exe's own registration as tools/typegen/catalog.py dump does (static)."""
            path = ROOT / "sigdb/programs/server" / f"{self.sha['s']}.json"
            if path.is_file():
                catalog = json.loads(path.read_text())
                return next(p for p in catalog["programs"] if p["name"] == "player_control_action_sequence")
            import catalog as cat  # noqa: E402 (tools/typegen)
            img, reg = cat.resolve_register_program(str(self.paths["s"]), "server")
            for site, _ in cat.registrations(img, reg):
                d = cat.descriptor_at(img, site)
                if d is not None:
                    p = cat.read_descriptor(img, d)
                    if p["name"] == "player_control_action_sequence":
                        return p
            self.fail("player_control_action_sequence is not registered in the server exe")

        def test_press_slots_and_components(self):
            # The lock check's helper arguments: [rsi+0x18] the presser's BuffContainer (its three lists of 12-byte
            # entries at +0, +0x30, +0xf0, 4/16/16 long: foodBuffs, genericBuffs, genericDebuffs), [rsi+0x3c8]
            # BasicPlayerInfos, [rsi+0x408] (26430253) or [rsi+0x418] (27054986: two systems more) the Daytime
            # singleton (the program catalog's lists of the press).
            self.require("s")
            lay = self.lay("s")
            rules = self.rva("s", "ui/EntityCheckLockRules")
            code = self.code("s", rules, 0xE0)
            self.at(code, rules, "mov", "rdx, qword ptr [rsi + 0x18]")
            self.assertIn(("mov", "rbx, qword ptr [rsi + 0x3c8]"), [(i.mnemonic, i.op_str) for i in code.values()])
            self.assertIn(("mov", f"rdx, qword ptr [rsi + {lay['daytime_slot']:#x}]"),
                          [(i.mnemonic, i.op_str) for i in code.values()])
            press = self.press()
            self.assertEqual(press["lists"]["read"][0], "BuffContainer")
            # sys_read slots are 8 bytes from 0x3b8, as the code reads them
            self.assertEqual(0x3B8 + 8 * press["lists"]["sys_read"].index("BasicPlayerInfos"), 0x3C8)
            self.assertEqual(0x3B8 + 8 * press["lists"]["sys_read"].index("g38_daytime::Daytime"), lay["daytime_slot"])
            for name in ("DynamicInteractionLock", "InteractionOfferRuntime", "DynamicIsInWaterCheck", "ServerToggleState"):
                self.assertIn(name, press["lists"]["other_read"])
            self.assertIn("InteractionLock", press["lists"]["other_tpl"])
            types_path = ROOT / "sigdb/types/server" / f"{self.sha['s']}.json"
            if types_path.is_file():  # the build's reflection, where the repo has it
                types = json.loads(types_path.read_text())
                by = {t["qualifiedName"]: t for t in types["types"] if isinstance(t, dict) and "qualifiedName" in t}
                buff = {f["name"]: f["offset"] for f in by["keen::ecs::BuffContainer"]["fields"]}
                self.assertEqual((buff["foodBuffs"], buff["genericBuffs"], buff["genericDebuffs"]), (0, 0x30, 0xF0))
                offer = {f["name"]: f["offset"] for f in by["keen::ecs::InteractionOfferRuntime"]["fields"]}
                self.assertEqual((offer["isOffered"], offer["overrideSequence"], offer["defaultSequence"]), (0x2D, 0xC, 8))
                lock = {f["name"]: f["offset"] for f in by["keen::ecs::InteractionLock"]["fields"]}
                self.assertEqual((lock["requiredItem"], lock["requiredPermission"], lock["enableWaterLock"],
                                  lock["successfulAttempt"], lock["enableToggleLock"], lock["enableBuffLock"],
                                  lock["enableDaytimeLock"]), (0x10, 0x14, 0x19, 0xE0, 0x3C, 0x64, 0xA0))
                toggle = {f["name"]: f["offset"] for f in by["keen::ecs::ServerToggleState"]["fields"]}
                self.assertEqual(toggle["isExtinguished"], 0x10)
                self.assertEqual(by["keen::ecs::InteractionLock"]["hash"], "0xFBA1F222")
            else:
                print(f"NOTE no sigdb/types/server/{self.sha['s'][:8]}... in the repo: the field offsets are the code's "
                      "captures (docs/re/game-ui.md: the reflection of every type the check reads is unchanged)",
                      flush=True)
            for side in "cs":
                img = self.images[side].img
                for name in COMPONENTS:
                    with self.subTest(side=side, component=name):
                        self.assertIn(b"keen::ecs::" + name.encode() + b"\x00", img)
            for name, h in (("InteractionOfferRuntime", 0x78EE0F23), ("BuffContainer", 0x39B3D879),
                            ("ServerToggleState", 0xE996DA6D), ("DynamicInteractionLock", 0x7CD057A3),
                            ("DynamicIsInWaterCheck", 0x3AC9045A)):
                self.assertEqual(fnv("keen::ecs::" + name), h)

        # ---- the screen a sequence opens ----

        def test_sequence_layout_and_open_hud_event(self):
            # client: actor_client_play's OpenHudScreen case: event type, payload = event+4 + rel, screen at +0x60,
            # into OpenHudScreenEvent (hash 0xfe6077fc, 24 bytes) +0x10 = screen (reflection)
            self.require("c")
            case = self.rva("c", "ui/EntityCheckOpenHud")
            code = self.code("c", case, 0xE8)
            self.at(code, case, "cmp", "ecx, 0x30f29e01")
            self.at(code, case + 0xC, "movsxd", "rcx, dword ptr [rax + 4]")
            self.at(code, case + 0x1B, "lea", "rsi, [rcx + 0x64]")
            self.at(code, case + 0x1F, "add", "rsi, rax")
            self.at(code, case + 0x3D, "mov", "edx, 0xfe6077fc")
            self.at(code, case + 0x42, "mov", "r8d, 0x18")
            self.at(code, case + 0xDC, "movzx", "eax, byte ptr [rsi]")
            self.at(code, case + 0xDF, "mov", "byte ptr [rbx + 0x10], al")
            dump = ROOT / "sigdb/types/client" / f"{self.sha['c']}.json"
            if dump.is_file():  # the client's layout dump (sigdb/types; 27054636's lands with its typedump commit)
                types = json.loads(dump.read_text())
                by = {t["qualifiedName"]: t for t in types["types"] if isinstance(t, dict) and "qualifiedName" in t}
                ev = by["keen::ecs::OpenHudScreenEvent"]
                self.assertEqual((ev["hash"], ev["size"]), ("0xFE6077FC", 24))
                self.assertEqual({f["name"]: f["offset"] for f in ev["fields"]}["screen"], 0x10)
                screens = {v["name"]: v["value"] for v in by["keen::HudScreenType"]["values"]}
                self.assertEqual((screens["StorageChest"], screens["FactoryCrafting"], screens["FlameAltar"]),
                                 (22, 28, 12))
            else:
                print(f"NOTE no sigdb/types/client/{self.sha['c'][:8]}.json in this tree: the reflection part is "
                      "checked where the dump is", flush=True)
            # the track the actor plays (C 0xe8b790, C2 0xeab160): sequence +0x10 self-relative tracks, +0x14 count,
            # stride 0x48
            t = self.lay("c")["track"]
            tr = self.code("c", t, 0x5F)
            self.at(tr, t + 0x29, "mov", "eax, dword ptr [rax + 0x14]")
            self.at(tr, t + 0x31, "movsxd", "rax, dword ptr [r8 + 0x10]")
            self.at(tr, t + 0x4D, "lea", "rcx, [r8 + rax]")
            self.at(tr, t + 0x51, "lea", "rax, [rdx + rdx*8]")
            self.at(tr, t + 0x55, "lea", "rax, [rcx + rax*8]")
            self.at(tr, t + 0xB, "call", hex(self.rva("c", "ui/EntityCheckSequence")))
            # the event walk (C 0x217680, S 0x34620, S2 0x35450, the same code): track +0 self-relative events, +4 count,
            # stride 12, event +0 type, +4 self-relative payload
            self.known()
            for side in "cs":
                walk = self.lay(side)["event_walk"]
                wc = self.code(side, walk, 0x1F8)
                self.at(wc, walk + 0x2E, "mov", "eax, dword ptr [rdx + 4]")
                self.at(wc, walk + 0x70, "movsxd", "r9, dword ptr [r15]")
                self.at(wc, walk + 0x81, "movsxd", "r8, dword ptr [rdx + rbp + 4]")
                self.at(wc, walk + 0x1D4, "add", "rbp, 0xc")
                self.at(wc, walk + 0x1CD, "mov", "eax, dword ptr [r15 + 4]")
            self.assertEqual(self.norm("c", self.lay("c")["event_walk"], 0x1F8),
                             self.norm("s", self.lay("s")["event_walk"], 0x1F8))

        def test_spark_walk_and_track_stride_anchors(self):
            # since 0.2.0-dev.32.16: where ui.entity_check's spark code, event layout and track stride come from
            for side in "cs":
                self.require(side)
                spark = self.rva(side, "ui/EntityCheckSpark")
                code = self.code(side, spark, 0x21)
                self.at(code, spark + 0x4, "cmp", "byte ptr [rbx + 0x30], 0")
                self.at(code, spark + 0xA, "xor", "eax, eax")
                self.at(code, spark + 0x18, "mov", "byte ptr [r15], 0x1e")
                # the jump goes where the rules' refusal exit goes: the function's epilogue
                refusal = self.code(side, self.rva(side, "ui/EntityCheckRefusal"), 0x17)
                ref_jmp = refusal[self.rva(side, "ui/EntityCheckRefusal") + 0x12]
                self.assertEqual(code[spark + 0x1C].operands[0].imm, ref_jmp.operands[0].imm)
                walk = self.rva(side, "ui/EntityCheckEventWalk")
                self.assertEqual(walk, self.lay(side)["event_walk"])
                wc = self.code(side, walk, 0x1FC)
                self.at(wc, walk + 0x143, "movsxd", "rax, dword ptr [rsi + 4]")
                self.at(wc, walk + 0x14F, "lea", "rdx, [rax + 4]")
                self.at(wc, walk + 0x1F8, "xor", "al, al")
            # the track stride: no capture can hold it (an addressing mode's scale); the pattern of ui/EntityCheckTracks,
            # which the feature needs, pins that very code on every build (lea rcx,[rax+rax*8]; test [rdx+rcx*8+0x41])
            doc = self.docs["s"]
            stride = doc["constants"]["ui/entity_check.track_stride"]
            self.assertEqual((stride["value"], "min_votes" in stride), (0x48, False))
            for spec in doc["symbols"]["ui/EntityCheckTracks"]["find"]:
                self.assertTrue(spec["pattern"].endswith("41 8B C0 48 8D 0C C0 F6 44 CA 41 02"), spec["pattern"][-40:])

        # ---- refusals ----

        def test_missing_or_mutated_anchor_refuses_only_entity_check(self):
            for side in "cs":
                self.require(side)
                for name in self.frag[side]["symbols"]:
                    _, spec = self.strategy(side, name)
                    at = self.res[side][0][name]["rva"] - spec.get("offset", 0)
                    with self.subTest(side=side, symbol=name):
                        self.refused(side, [(at, bytes([self.images[side].img[at] ^ 1]))], name, "0 matches")
                # a hook site's own bytes
                for name, k in (("ui/EntityCheckQueryHook", 5), ("ui/EntityCheckGeometry", 3),
                                ("ui/EntityCheckOffered", 0)):
                    at = self.rva(side, name) + k
                    with self.subTest(side=side, byte=hex(at)):
                        self.refused(side, [(at, bytes([self.images[side].img[at] ^ 1]))])

        def test_capture_disagreement_refuses(self):
            for side in "cs":
                self.require(side)
                call = self.rva(side, "ui/EntityCheckCandidateCall")
                lay = self.lay(side)
                perm = call - 0x3F + 3
                self.assertEqual(self.images[side].img[perm:perm + 4], struct.pack("<I", 0xF88))
                block = call - 0x2A + 3
                self.assertEqual(self.images[side].img[block], lay["block"] & 0xFF)
                for at, raw, constant in ((perm, struct.pack("<I", 0xF8C), "ui/entity_check.perm"),
                                          (block, bytes([(lay["block"] - 0x40) & 0xFF]), "ui/entity_check.block")):
                    with self.subTest(side=side, constant=constant):
                        image = changed(self.images[side], [(at, raw)])
                        _, constants, features = Resolver(image, self.frag[side]).run()
                        self.assertIn("captures disagree", constants[constant].get("error", ""))
                        self.assertFalse(features[FEATURE])
                        self.assertTrue(features["fixture.unrelated"])

        def test_ambiguous_anchors_and_out_of_function_decoys(self):
            # Every pattern's bytes, to place a decoy where it overwrites none of them.
            def spans(side):
                out = []
                for n in self.frag[side]["symbols"]:
                    _, sp = self.strategy(side, n)
                    at = self.res[side][0][n]["rva"] - sp.get("offset", 0)
                    out.append((at, at + parse(sp["pattern"])[2]))
                return out

            text = json.dumps
            for side in "cs":
                self.require(side)
                img = self.images[side]
                taken = spans(side)
                captured = set(re.findall(r"\{(ui/[A-Za-z]+):rel32\}", text(self.frag[side]["symbols"])))
                for name in self.frag[side]["symbols"]:
                    _, spec = self.strategy(side, name)
                    size = parse(spec["pattern"])[2]
                    at = self.res[side][0][name]["rva"] - spec.get("offset", 0)
                    raw = img.img[at:at + size]
                    outside = img.text_va + len(img.text) - size
                    with self.subTest(side=side, symbol=name):
                        if "scope" not in spec:
                            if name in captured:
                                # Another anchor's call names it: its own pattern failing (2+ matches) leaves the
                                # captured address, which is the one the game calls.
                                symbols, _, features = Resolver(changed(img, [(outside, raw)]), self.frag[side]).run()
                                self.assertTrue(features[FEATURE])
                                self.assertEqual(symbols[name]["rva"], self.res[side][0][name]["rva"])
                                self.assertIn("captured by", symbols[name]["source"])
                            else:
                                self.refused(side, [(outside, raw)], name, "2+ matches")
                            continue
                        symbols, _, features = Resolver(changed(img, [(outside, raw)]), self.frag[side]).run()
                        self.assertTrue(features[FEATURE], "an out-of-function decoy must not compete")
                        scope = self.res[side][0][spec["scope"]["symbol"]]["rva"]
                        inside = next(p for p in range(scope + 0x10, scope + spec["scope"]["size"] - size, 0x10)
                                      if all(p + size <= lo or hi <= p for lo, hi in taken))
                        image = changed(img, [(inside, raw)])
                        symbols, _, features = Resolver(image, self.frag[side]).run()
                        self.assertFalse(features.get(FEATURE))
                        self.assertTrue(features["fixture.unrelated"])
                        self.assertIn("2+ matches", symbols[name].get("error", ""))

        # ---- the adapter ----

        def test_adapter_gate_names_and_values(self):
            src = ROOT / "native/core/src/services/ui_entity_check_service.cpp"
            logic = ROOT / "native/core/src/services/ui_entity_check.cpp"
            if not src.is_file():
                self.skipTest("kiln.ui.entitycheck is not in this tree yet (step 1: anchors only)")
            text = logic.read_text(encoding="utf-8")
            source = src.read_text(encoding="utf-8") + text
            # no build and no measured value is compiled in: the measured builds are the qualification's data
            self.assertEqual(re.findall(r'"([0-9a-f]{64})"', source), [], "no exe SHA in the adapter")
            self.assertNotIn("kBuilds", text)
            self.assertIn("env().qualified(kFeature, &q)", text)
            self.assertIn("e.qualified = [](const char* f, std::string* why) { return sigdb::qualified(f, why); };", source)
            named = set(re.findall(r'"(ui/[A-Za-z0-9_.]+)"', source))
            consts = set(CONSTANTS[SSHA])
            for sha in (*SERVER_BUILDS, *CLIENT_BUILDS):
                self.assertEqual(set(CONSTANTS[sha]), consts)
            self.assertEqual(named, {"ui/EntityCheckQueryHook", "ui/EntityCheckCandidate", "ui/EntityCheckGeometry",
                                     "ui/EntityCheckOffered",
                                     "ui/EntityCheckRefusal", "ui/EntityCheckBuffLock", "ui/EntityCheckToggleLock",
                                     "ui/EntityCheckDaytimeLock", "ui/EntityCheckPermissions", "ui/EntityCheckGuidToSeq",
                                     "ui/EntityCheckSequence"} | set(TWINS) | consts)
            # every field the adapter reads has a measured value in every build's entry (else qualified() could not
            # tell another build's value apart)
            fields = re.findall(r'"(ui/entity_check\.[a-z_]+)"', re.search(r"kFieldNames\[\] = \{(.*?)\};", text, re.S).group(1))
            self.assertEqual(set(fields), consts)
            for frag in ("server.d", "client.d"):
                gate = json.loads((ROOT / f"sigdb/symbols/{frag}/ui-entity-check.json").read_text())["features"][FEATURE]
                for b in gate["qualification"]["builds"]:
                    with self.subTest(fragment=frag, build=b["steam_build"]):
                        self.assertLessEqual(consts, set(b["constants"]))
            # the block is the raw disp8, sign-extended
            self.assertRegex(text, r"block\(\) const \{ return static_cast<int8_t>\(static_cast<uint8_t>\(f\[2\]\)\); \}")
            self.assertEqual(re.findall(r'"(ui/entity_check\.[a-z_]+)"', re.search(
                r"kFieldNames\[\] = \{(.*?)\};", text, re.S).group(1))[2], "ui/entity_check.block")
            for k, v in (("kOpenHudType", 0x30F29E01), ("kOpenHudScreen", 0x60), ("kRefusedOut", 6)):
                m = re.search(rf"\b{k} = (-?0x[0-9a-fA-F]+|-?\d+)", text)
                self.assertTrue(m, k)
                self.assertEqual(int(m.group(1), 0), v, k)
            # since 0.2.0-dev.32.16 these are the build's sigdb values (kFieldNames above), not compiled in
            for k in ("kTrackStride", "kEventStride", "kSparkOut", "kBuffEnable", "kDaytimeEnable"):
                self.assertNotRegex(text, rf"\b{k}\b", k)
            for n in ("buff_enable", "daytime_enable", "spark_out", "track_stride", "track_event_count",
                      "event_payload", "event_stride"):
                self.assertIn(f"ui/entity_check.{n}", fields)
            for name in COMPONENTS:
                self.assertIn(f'"keen::ecs::{name}"', text)
            for label in ("ui.entity_check/QueryHook", "ui.entity_check/Geometry", "ui.entity_check/Offered"):
                self.assertIn(f'"{label}"', text)
            header = (ROOT / "native/core/abi/services/kiln_ui_entity_check.h").read_text(encoding="utf-8")
            self.assertFalse(re.findall(r"0x[0-9a-fA-F]{4,}", header), "the public header carries no game address")
            # the public header's availability names every build the adapter is measured on, and no other
            availability = re.search(r"\* Availability: (.*?)\n \*/", header, re.S)
            self.assertTrue(availability, "the header's Availability paragraph")
            self.assertEqual(sorted(set(re.findall(r"\b2\d{7}\b", availability.group(1)))),
                             sorted({str(b) for b in SERVER_BUILDS.values()} | {str(b) for b in CLIENT_BUILDS.values()}))

    return EntityCheckSigdbTest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    args = parser.parse_args()
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(cases(args.client, args.server))
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
