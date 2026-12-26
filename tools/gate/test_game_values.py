#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of tools/gate/game_values.py on a throwaway repository: each kind of compiled-in game value is found (offsets,
layout constants and size checks, enum numbers by the dump's type names, HUD screen numbers by the name compared, decimal
numbers in a statement about the game, exact build lists, byte patterns), in mods/ too; comments, messages, Kiln ABI
checks, name hashes, ordinary math and Kiln limits are not; an annotation or an allowlist row exempts a value, one
more use of an allowed literal fails, malformed rows and annotations fail, stale rows are listed, the warn switch
(--warn, KILN_GAME_VALUES_WARN=1) prints but passes. python3 -I tools/gate/test_game_values.py"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
import unittest.mock

HERE = os.path.dirname(os.path.abspath(__file__))
CHECK = os.path.join(HERE, 'game_values.py')
sys.path.insert(0, HERE)
import game_values  # noqa: E402

SHA = 'd6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605'


class Lines(unittest.TestCase):
    """hits_in on one line: what is a game value and what is not."""

    @classmethod
    def setUpClass(cls):
        game_values.GAME_ENUMS.clear()
        game_values.GAME_ENUMS.update({'PlayerInputType', 'FactionType', 'CursorFlag'})
        game_values.GAME_STRUCTS.clear()
        game_values.GAME_STRUCTS.update({'ItemInfo', 'DynamicAggro'})

    def hits(self, code, comment='', above=''):
        return game_values.hits_in(code, comment, above)

    def line(self, text):
        code, comment, _ = game_values.split(text, False)
        return self.hits(code, comment)

    def scan(self, text, name='x.cpp'):
        d = tempfile.mkdtemp(prefix='game-values-scan-')
        try:
            with open(os.path.join(d, name), 'w') as f:
                f.write(text)
            hits, bad = game_values.scan(d, name)
            self.assertEqual(bad, [])
            return [(line, kind, lit) for line, kind, lit, _ in hits]
        finally:
            shutil.rmtree(d)

    def test_offsets(self):
        self.assertEqual(self.line('const bool fits = info[0x104] == slot;'), [('offset', '[0x104]')])
        self.assertEqual(self.line('ev.actor = rd32(d + 0x8);'), [('offset', '+0x8')])
        self.assertEqual(self.line('const uint8_t* info = *reinterpret_cast<uint8_t* const*>(out + 8);'), [('offset', '+8')])
        self.assertEqual(self.line('let used = *(queue.add(0x10) as *const u32) as usize;'), [('offset', 'add(0x10)')])
        self.assertEqual(self.line('var op = b.U32(at + 0x5c);'), [('offset', '+0x5c')])
        self.assertEqual(self.line('x = base + i * 0x1b0;'), [('offset', '*0x1b0')])
        self.assertIn(('offset', 'offset==0x28'), self.line('ok = api->constant(text("tools/cost.cell"), &offset) == KILN_OK && offset == 0x28;'))

    def test_accessor_offsets(self):
        # a typed accessor with the displacement as its second argument
        self.assertEqual(self.line('const uint32_t lo = rd<uint32_t>(info, 0x674), hi = rd<uint32_t>(info, 0x678);'),
                         [('offset', 'rd<uint32_t>(,0x674)'), ('offset', 'rd<uint32_t>(,0x678)')])
        self.assertEqual(self.line('if (get<uint8_t>(a->storage, 8) != 0) return;'), [('offset', 'get<uint8_t>(,8)')])
        self.assertEqual(self.line('at<float>(r, 0x2C) = 1.0f;'), [('offset', 'at<float>(,0x2c)')])
        # offset 0, std::get, a method named get, a non-accessor template: not offsets
        for text in ('const uint64_t slot = rd<uint64_t>(op, 0);', 'auto v = std::get<uint32_t>(t, 4);',
                     'auto p = pool.get<Item>(id, 16);', 'auto* mem = alloc_near(near, std::max<size_t>(size, 0x1000));'):
            self.assertEqual(self.line(text), [], text)

    def test_spaced_byte_patterns(self):
        self.assertEqual(self.line('uint8_t* loop = Find("40 53 55 56 57 48 81 EC ?? 00", nullptr);'),
                         [('bytes', '4053555657488' '1EC??00')])
        self.assertEqual(self.line('if (!qualify(site - 5, "E8 ?? ?? ?? ??")) return;'), [('bytes', 'E8????????')])
        self.assertEqual(self.line('const char* s = "pick 48 8B 05";'), [])     # text, not a pattern string
        self.assertEqual(self.line('// "48 8B ?? 05": the pattern form'), [])    # a comment

    def test_multi_line_lists(self):
        scan = self.scan
        # an enum body under a comment naming the game's enum
        self.assertEqual(scan('// keen::PixelFormat values\nenum : uint32_t {\n    R8_unorm = 9, R8_srgb = 15,\n'
                              '    BC7_unorm = 145,\n};\nint x = 9;\n'),
                         [(3, 'enum', '9'), (3, 'enum', '15'), (4, 'enum', '145')])
        # C#: the brace on its own line, the summary naming keen::
        self.assertEqual(scan('/// <summary>keen::UiState: the state.</summary>\npublic enum GameUiState : byte\n{\n'
                              '    Loading = 2,\n    Play = 7,\n}\n', 'x.cs'),
                         [(4, 'enum', '2'), (5, 'enum', '7')])
        # Kiln's own enum: nothing
        self.assertEqual(scan('enum class Mode : uint8_t {\n    Off = 0, On = 1, Auto = 2,\n};\n'), [])
        # a constant list over several lines on a game struct
        self.assertEqual(scan('constexpr size_t kItemSlot = 0x104,  // keen::ItemInfo\n    kItemLevels = 0x674;\n'),
                         [(1, 'layout', 'kItemSlot=0x104'), (2, 'layout', 'kItemLevels=0x674')])
        # Kiln's own flag list over several lines: only its first line is judged as before
        self.assertEqual(scan('public const uint ReasonNone = 0, ReasonNoWorld = 1,\n    ReasonLayoutOff = 9;\n', 'x.cs'), [])

    def test_heading_over_a_block_of_constants(self):
        # flight.cpp before 419d6459: the heading names PlayerInputType two declarations above kSprint (53 became 54)
        self.assertEqual(self.scan('// keen::actor::StateFlag and PlayerInputType bits\n'
                                   'constexpr uint8_t kGrounded = 0, kDead = 7,\n                  kUnderWater = 44;\n'
                                   'constexpr int kJump = 32, kSprint = 53, kSneak = 55;\n'
                                   'constexpr uint32_t kFlies = KILN_RULES_CHARACTER_FLIGHT;\n'),
                         [(2, 'enum', 'kDead=7'), (3, 'enum', 'kUnderWater=44'), (4, 'enum', 'kJump=32'),
                          (4, 'enum', 'kSprint=53'), (4, 'enum', 'kSneak=55')])
        # creative.h before 419d6459: a second comment inside the block names only members; kInWater 17 became 18
        self.assertEqual(self.scan('// The build cursor\'s refusal flags (keen::ecs::CursorFlag) each rule waives.\n'
                                   'constexpr uint32_t kOutsideZone = 1u << 1;\n'
                                   '// since 0.2.0-dev.32.2: CursorTooFarAway, CursorInsideWater\n'
                                   'constexpr uint32_t kTooFar = 1u << 3,\n                   kInWater = 1u << 17;\n'),
                         [(2, 'enum', 'kOutsideZone=1u<<1'), (4, 'enum', 'kTooFar=1u<<3'), (5, 'enum', 'kInWater=1u<<17')])
        # a blank line or other code ends the block: Kiln's own constants after it are not judged by the heading
        self.assertEqual(self.scan('// PlayerInputType bits\nconstexpr int kSprint = 53;\n\nconstexpr int kSlots = 12;\n'
                                   'int f();\nconstexpr int kRetries = 3;\n'),
                         [(2, 'enum', 'kSprint=53')])
        self.assertEqual(self.scan('// PlayerInputType bits\nconstexpr int kSprint = 53;\nint f();\nconstexpr int kRetries = 3;\n'),
                         [(2, 'enum', 'kSprint=53')])

    def test_screen_switch(self):
        # ui_values_inventory.cpp's pointer_screen at 0.2.0-dev.32.17: the case labels of a switch on the HUD screen are raw
        # keen::HudScreenType numbers (their comments name the screens, not the enum)
        self.assertEqual(self.scan('bool pointer_screen(const KilnUiScreen& s) {\n'
                                   '    if (s.size == 0 || s.ui_state != KILN_UI_STATE_PLAY) return false;\n'
                                   '    switch (s.hud_screen) {\n'
                                   '        case 4:   // InGameMenu\n'
                                   '        case 22:  // StorageChest\n'
                                   '            return true;\n'
                                   '        default:\n'
                                   '            return false;\n'
                                   '    }\n'
                                   '}\n'
                                   'int other(int op) {\n'
                                   '    switch (op) {\n'
                                   '        case 4: return 1;\n'
                                   '    }\n'
                                   '    return 0;\n'
                                   '}\n'),
                         [(4, 'enum', 'hud_screen==4'), (5, 'enum', 'hud_screen==22')])
        # a nested switch's labels are its own; the brace on its own line; a C# switch expression's arms
        self.assertEqual(self.scan('void f(int hud, int op) {\n    switch (hud)\n    {\n    case 9:\n'
                                   '        switch (op) { case 3: break; }\n        break;\n    case 41: break;\n    }\n}\n'),
                         [(4, 'enum', 'hud==9'), (7, 'enum', 'hud==41')])
        self.assertEqual(self.scan('var kind = (byte)st.Screen switch { 9 or 4 => 1u, 22 => 2u, _ => 0u };\n'
                                   'var z = op switch { 9 => 1, _ => 0 };\n', 'x.cs'),
                         [(1, 'enum', 'Screen==9'), (1, 'enum', 'Screen==4'), (1, 'enum', 'Screen==22')])
        # a label whose comment names the game's enum keeps the switch's literal (gv-gate review)
        self.assertEqual(self.scan('void f(const KilnUiScreen& s) {\n    switch (s.hud_screen) {\n'
                                   '        case 4:   // keen::HudScreenType InGameMenu\n        case 22:  // StorageChest\n'
                                   '            return;\n    }\n}\n'),
                         [(3, 'enum', 'hud_screen==4'), (4, 'enum', 'hud_screen==22')])
        # an annotation on a label covers its own statement
        self.assertEqual(self.scan('switch (hud) {\n    case 5: return 1;  // kiln-game-value: kiln.types keen::HudScreenType.Map\n'
                                   '    case 6: return 2;\n}\n'), [(3, 'enum', 'hud==6')])

    def test_screen_patterns_with_integer_suffixes(self):
        self.assertEqual(self.scan('switch (s.hud_screen) {\n'
                                   '    case 4u: return true;\n'
                                   '    case 0x16UL: return false;\n}\n'),
                         [(2, 'enum', 'hud_screen==4'), (3, 'enum', 'hud_screen==0x16')])
        self.assertEqual(self.line('var open = view.HudScreen is 1u or 4u;'),
                         [('enum', 'HudScreen==1'), ('enum', 'HudScreen==4')])
        self.assertEqual(self.scan('var open = view.HudScreen switch { 1u or 4u => true, _ => false };\n', 'x.cs'),
                         [(1, 'enum', 'HudScreen==1'), (1, 'enum', 'HudScreen==4')])

    def test_float_comment_over_a_run(self):
        # backdrop.h: one comment over two constants covers both; widgets_list.cpp: each constant's own comment, not the
        # comments above the earlier ones in the run
        self.assertEqual(self.scan('// The game\'s frosted glass: soft-clipped from 0.6 with a 0.4 shoulder.\n'
                                   'constexpr float kSoftClipThreshold = 0.6f;\nconstexpr float kSoftClipShoulder = 0.4f;\n'),
                         [(2, 'float', 'kSoftClipThreshold=0.6f'), (3, 'float', 'kSoftClipShoulder=0.4f')])
        self.assertEqual(self.scan('// the game\'s count plate\nconstexpr float kCornerAlpha = 0.86f;\n'
                                   '// the meter\nconstexpr float kMeterW = 118, kMeterH = 10.5f;\n\n'
                                   'constexpr float kGap = 3.5f;\n'),
                         [(2, 'float', 'kCornerAlpha=0.86f')])

    def test_annotation_covers_one_statement(self):
        scan = self.scan
        # a block statement's head, not its block
        self.assertEqual(scan('bool f(const uint8_t* p, int64_t offset) {\n'
                              '    if (offset != 0x28) {  // kiln-game-value: sigdb tools/cost.cell\n'
                              '        return p[0x104] == 1;\n    }\n    return false;\n}\n'), [(3, 'offset', '[0x104]')])
        self.assertEqual(scan('void g(uint8_t* p) {\n    if (p[0x10] == 1)  // kiln-game-value: not a game value: x\n'
                              '        p[0x20] = 2;\n}\n'), [(3, 'offset', '[0x20]')])
        # a C# enum up to its brace, not the code after it
        self.assertEqual(scan('// kiln-game-value: kept: reviewed\npublic enum Foo\n{\n    A = 0x10,\n}\n'
                              'public static class X { public static int Bar(byte* p) { return p[0x104]; } }\n', 'x.cs'),
                         [(6, 'offset', '[0x104]')])
        # one row of a table; a call and a constant list over several lines
        self.assertEqual(scan('constexpr Row kRows[] = {\n    {"a", 0x10, 0x48, 0x8b, 0xc4},  // kiln-game-value: kept: x\n'
                              '    {"b", 0x18, 0x48, 0x8b, 0xc4},\n};\n'), [(3, 'bytes', '0x18,0x48,0x8b,0xc4')])
        self.assertEqual(scan('int v = rd32(p + 0x10,  // kiln-game-value: not a game value: x\n'
                              '             q + 0x20);\nint w = rd32(p + 0x30);\n'), [(3, 'offset', '+0x30')])
        self.assertEqual(scan('// kiln-game-value: kept: x\nconstexpr uint32_t kA = 0x10,\n    kB = 0x18;\n'
                              'constexpr uint32_t kC = 0x20;\n'), [(4, 'layout', 'kC=0x20')])

    def test_layout(self):
        self.assertEqual(self.line('inline constexpr size_t kDynamicAggroSize = 0xb20;'), [('layout', 'kDynamicAggroSize=0xb20')])
        self.assertEqual(self.line('constexpr size_t kU_Known = 0x4, kU_Levels = 0x804;'),
                         [('layout', 'kU_Known=0x4'), ('layout', 'kU_Levels=0x804')])
        self.assertEqual(self.line('constexpr size_t kOffPosition = 8;'), [('layout', 'kOffPosition=8')])
        self.assertEqual(self.line('static_assert(sizeof(WorldTransform) == 56);'), [('layout', 'sizeof(WorldTransform)==56')])
        self.assertEqual(self.line('alignas(16) uint8_t buf[0x68];'), [('layout', '[0x68]')])
        self.assertEqual(self.line('const DESCRIPTOR: usize = 0xf0;'), [('layout', 'DESCRIPTOR=0xf0')])
        # a negative frame slot (ui_entity_check.cpp before b48d6b80); a negative sentinel is not one
        self.assertEqual(self.line('constexpr int64_t kBlock = -0x60;  // the iterator block, rbp-relative'),
                         [('layout', 'kBlock=-0x60')])
        self.assertEqual(self.line('constexpr int32_t kAttemptFault = -0x7fffffff;'), [])

    def test_enums_by_game_type_names(self):
        self.assertEqual(self.line('constexpr int kSprint = 53;  // PlayerInputType.Sprint'), [('enum', 'kSprint=53')])
        self.assertEqual(self.line('constexpr uint8_t kPlayerAlly = 11;  // keen::FactionType PlayerAlly'),
                         [('enum', 'kPlayerAlly=11')])
        self.assertEqual(self.line('E.trigger(out, input, 0x38 /* PlayerInputType: none */);'), [('enum', '0x38')])
        self.assertEqual(self.line('if (faction == 7) return;  // FactionType Player'), [('enum', '7')])
        # a bit constant whose comment sits above it
        self.assertEqual(self.hits('constexpr uint32_t kNoPermission = 1u << 14;', '', ' CursorFlag bits: PlayerInputType'),
                         [('enum', 'kNoPermission=1u<<14')])
        # bits ORed together under a comment naming the game's enum (client_building_input.cpp's kVerdictBits before
        # a4bfe820: DisableCursor 15 became 16): the whole expression is the literal, so a moved bit is a new one
        self.assertEqual(self.hits('constexpr uint32_t kVerdictBits = (1u << 0) | (1u << 8) | (1u << 15);', '',
                                   ' The four keen::ecs::CursorFlag bits the game\'s server takes'),
                         [('enum', 'kVerdictBits=(1u<<0)|(1u<<8)|(1u<<15)')])
        # no game enum named: Kiln's own constants
        self.assertEqual(self.line('constexpr uint32_t kSlots = 64;'), [])
        self.assertEqual(self.line('constexpr uint32_t kFlagStop = 1u << 3;'), [])
        self.assertEqual(self.line('constexpr uint32_t kStops = (1u << 3) | (1u << 4);'), [])
        self.assertEqual(self.line('new Color(0xa1, 0xae, 0x96),  // ItemRarity'), [])

    def test_build_lists(self):
        self.assertEqual(self.line('{"%s", false,' % SHA), [('build', SHA)])
        self.assertEqual(self.line('inline constexpr uint32_t kTestedBuilds[] = {1792148057, 1793791038};'),
                         [('build', '1792148057'), ('build', '1793791038')])
        self.assertEqual(self.line('if (build == 27054986) return;'), [('build', '27054986')])
        # a message naming a build is text
        self.assertEqual(self.line('const char* from = "the layout measured on server 26430253";'), [])

    def test_bytes(self):
        self.assertEqual(self.line('    0x48,0x8b,0xc4,0x48,0x89,0x58,0x18,'), [('bytes', '0x48,0x8b,0xc4,0x48')])
        self.assertEqual(self.line(r'if (std::memcmp(p, "\x48\x89\x5c\x24", 4) == 0) {'), [('bytes', r'\x48\x89\x5c\x24')])
        self.assertEqual(self.line('const uint8_t e[] = {0x48, 0x89};'), [])

    def test_screen_numbers(self):
        # Kiln.Map's MapView.cs:106 at 0.2.0-dev.32.17: the raw HUD screen 4 (keen::HudScreenType InGameMenu), no enum name
        # on the line; the old gate passed it
        self.assertEqual(self.line('    public bool InMenuTab => Data.HudScreen == 4;'), [('enum', 'HudScreen==4')])
        # the native screen checks of ui_values_*.cpp / ui_native_chest.cpp
        self.assertEqual(self.line('if (hud != 45) return 0;'), [('enum', 'hud!=45')])
        self.assertEqual(self.line('        (m.screen.hud_screen == 22 || m.screen.hud_screen == 41) && env().screen_target)'),
                         [('enum', 'hud_screen==22'), ('enum', 'hud_screen==41')])
        self.assertEqual(self.line('if (4 == s.hud_screen && n == 0) return;'), [('enum', 'hud_screen==4')])
        self.assertEqual(self.line('ok = s.ui_state == 7;'), [('enum', 'ui_state==7')])
        self.assertEqual(self.line('if (hud == 0x2d) return;'), [('enum', 'hud==0x2d')])
        # C# patterns: "is 1 or 4" (InGame or the in-game menu), "is not"
        self.assertEqual(self.line('var open = view.HudScreen is 1 or 4;'), [('enum', 'HudScreen==1'), ('enum', 'HudScreen==4')])
        self.assertEqual(self.line('if (s.HudScreen is not 5) return;'), [('enum', 'HudScreen!=5')])
        # the literal does not depend on the comments: a comment naming keen::HudScreenType (or a game enum) keeps
        # `hud_screen==4`, so an allowlist row still matches after the comment is edited (gv-gate review: before, the enum
        # rule took the span first and the literal became a bare `4`)
        self.assertEqual(self.line('if (s.hud_screen == 4) return;  // keen::HudScreenType InGameMenu'),
                         [('enum', 'hud_screen==4')])
        # not screen numbers: no screen (0), a range check, another name, a Kiln struct's offset check, a size
        for text in ('if (s.hud_screen == 0) return;', 'if (hud < 0 || hud > 255) return;', 'if (hud_anchor == 3) return;',
                     'static_assert(offsetof(KilnMapView, hud_screen) == 120);', 'if (screen.Size != 0) return;',
                     'if (fullscreen == 1) return;', 'var m = kind is 1 or 4;', 'if (screen == other) return;'):
            self.assertEqual(self.line(text), [], text)

    def test_float_values(self):
        # Kiln.Admin's creature_stats at 0.2.0-dev.32.17 (Ops.CreatureStats.cs before 928c97b3): the game's 0.01 per level
        # and 3 attribute points per level, compiled in; the old gate saw no decimal numbers
        self.assertEqual(self.line('        var growth = lv * 0.01f + 1f;  // the game\'s code: a constant of MaxHealth, not data '
                                   '(see the file\'s head)'), [('float', '0.01f')])
        self.assertEqual(self.line('        health *= lv * 3f;  // the game\'s code: a constant of the formula, not data (see the '
                                   'file\'s head)'), [('float', '3f')])
        # the comment above says it; a keen:: type or a game enum named in the code
        self.assertEqual(self.hits('var h = lv * 0.02f;', '', ' The game\'s growth term'), [('float', '0.02f')])
        self.assertEqual(self.line('auto s = rd<float>(p, kOffScale) * 1.25;  // keen::ItemInfo scale'), [('float', '1.25')])
        # a constant: name=value; a whole number given to a float declaration; a list of them
        self.assertEqual(self.line('constexpr float kCreep = 0.15f;  // the game\'s powerCreepWeapon'), [('float', 'kCreep=0.15f')])
        self.assertEqual(self.line('const float AttributePointsPerLevel = 3;  // the game\'s'),
                         [('float', 'AttributePointsPerLevel=3')])
        self.assertEqual(self.line('internal const float ShippedCreep = 0.15f, ShippedArmorOffset = 23;  // the game\'s'),
                         [('float', 'ShippedCreep=0.15f'), ('float', 'ShippedArmorOffset=23')])
        self.assertEqual(self.line('let v = x * 1.5_f32;  // the game\'s'), [('float', '1.5_f32')])
        # a game enum named in the code (outside strings) makes the line the game's
        self.assertEqual(self.line('var s = k == PlayerInputType.Sprint ? 1.25f : 1f;'), [('float', '1.25f')])
        # a limit is named by a whole word; a name that only starts like one is judged (gv-gate review: KILN_LIMIT_NAME's
        # prefixes let kCapsuleRadius, CaptionOver and kMinuteSeconds through)
        self.assertEqual(self.line('constexpr float kCapsuleRadius = 0.35f;  // the game\'s player capsule'),
                         [('float', 'kCapsuleRadius=0.35f')])
        self.assertEqual(self.line('internal const float CaptionOver = 20;  // the game\'s caption'),
                         [('float', 'CaptionOver=20')])
        self.assertEqual(self.line('constexpr float kMinuteSeconds = 60.5f;  // the game\'s'),
                         [('float', 'kMinuteSeconds=60.5f')])
        # not game values: no word of the game near it, ordinary math, a tolerance, a limit's name, a parameter's default,
        # a range, a tuple field, hex digits
        for text in ('var growth = lv * 0.01f + 1f;', 'var x = w * 0.85f;  // Kiln\'s own look',
                     'var s = ms / 1000.0;  // the game\'s clock', 'var half = d * 0.5;  // the game\'s',
                     'var deg = r * 180.0 / 3.14159265;  // the game\'s yaw', 'if (glow > 0.001f) return;  // the game\'s',
                     'constexpr double kMaxDistance = 31.5;  // the game\'s reach', 'const double ToolRadiusMinimum = 0.25;  // the game\'s',
                     'void Follow(double distance = 4) { }  // the game\'s walk', 'var r = list[1..3];  // the game\'s',
                     'var t = pair.0 + pair.1;  // the game\'s', 'var m = flags & 0x1f;  // the game\'s',
                     'var f = 4294967296.0;  // the game\'s 32.32 fixed point',
                     # a keen:: type in a message string is not the code naming it (gv-gate review)
                     'Log($"keen::ItemInfo scale {x}"); var y = x * 1.25;',
                     # limits by a whole word of their name
                     'constexpr float kHardCap = 7.5f;  // the game\'s', 'const float MAX_SPEED = 7.5f;  // the game\'s'):
            self.assertEqual(self.line(text), [], text)

    def test_not_game_values(self):
        for text in (
            '// info[0x104] is the slot type',                                 # a comment
            'return fail("the pide at +0x0c is not where it was");',            # a message
            'static_assert(sizeof(KilnItemsApi) == 400);',                      # Kiln's ABI
            'public const uint TypeUiTexture = 0xf9e86997;',                    # a name hash
            '[0x9786a9f3] = (PlaceKind.Region, "area"),',                       # a name hash as a key
            'constexpr uint32_t kMaxModels = 0x40;',                            # a Kiln limit
            'constexpr double kPiD = 3.14159265358979323846;',                  # not an integer
            'if (descriptor.Format != 1) throw new ArgumentException("x");',    # not an offset name
            'var sb = new StringBuilder(s.Length + 2);',                        # not a read helper
            'int n = count + 1;',
            'if (offset != 0) return false;',                                   # a presence test, not an offset
            'ok = f.offset == 0x0 && live_at != 0;',
        ):
            self.assertEqual(self.line(text), [], text)


class Repo(unittest.TestCase):
    """The whole check on a throwaway repository."""

    def setUp(self):
        self.root = tempfile.mkdtemp(prefix='game-values-')
        subprocess.run(['git', 'init', '-q', self.root], check=True)
        self.put('sigdb/types/server/x.json', json.dumps({'types': [
            {'name': 'PlayerInputType', 'values': [{'name': 'Sprint', 'value': 53}]},
            {'name': 'ItemInfo', 'fields': []}]}))
        self.allow = ['# path\tkind\tliteral\tcount\treason\n']

    def tearDown(self):
        shutil.rmtree(self.root)

    def put(self, path, text):
        p = os.path.join(self.root, path)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, 'w') as f:
            f.write(text)
        subprocess.run(['git', '-C', self.root, 'add', path], check=True)

    def run_check(self, *args, env=None):
        os.makedirs(os.path.join(self.root, 'tools/gate'), exist_ok=True)
        with open(os.path.join(self.root, 'tools/gate/game_values.tsv'), 'w') as f:
            f.writelines(self.allow)
        e = dict(os.environ)
        e.pop('KILN_GAME_VALUES_WARN', None)
        e.update(env or {})
        r = subprocess.run([sys.executable, '-I', CHECK, '--root', self.root, *args], capture_output=True, text=True, env=e)
        return r.returncode, r.stdout

    def test_new_value_blocks(self):
        self.put('native/services/x/x.cpp', 'bool f(const uint8_t* info) { return info[0x104] == 3; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('game-values: FAIL native/services/x/x.cpp:1: offset [0x104] outside sigdb and kiln.types', out)
        self.assertTrue(out.strip().split('\n')[-1].startswith('game-values: FAILED: 1 finding(s)'), out)

    def test_a_new_file_nobody_added_is_seen(self):
        self.put('native/services/x/x.cpp', 'bool f(int a) { return a == 0; }\n')
        with open(os.path.join(self.root, 'native/services/x/new.cpp'), 'w') as f:
            f.write('bool f(const uint8_t* info) { return info[0x104] == 3; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/new.cpp:1', out)

    def test_several_processes_give_what_a_loop_gives(self):
        items = ['%d.cpp' % i for i in range(500)]
        for cores, here in (('1', True), ('4', False)):
            with unittest.mock.patch.dict(os.environ, PIPE_CORES=cores):
                got = game_values.folder.each(lambda x: (x, os.getpid()), items)
            self.assertEqual(items, [x for x, _ in got])
            self.assertEqual(here, {pid for _, pid in got} == {os.getpid()})

    def test_a_folder_without_sources_is_no_pass(self):
        rc, out = self.run_check()
        self.assertEqual(rc, 2, out)
        self.assertIn('no file under native, managed, mods', out)

    def test_warn_switch(self):
        self.put('native/services/x/x.cpp', 'bool f(const uint8_t* info) { return info[0x104] == 3; }\n')
        for args, env in (((('--warn',)), None), ((), {'KILN_GAME_VALUES_WARN': '1'})):
            rc, out = self.run_check(*args, env=env)
            self.assertEqual(rc, 0, out)
            self.assertIn('game-values: WARN native/services/x/x.cpp:1: offset [0x104]', out)
            self.assertIn('not blocking (warn mode)', out)

    def test_scope(self):
        # tests, cook tools, the C ABI headers and code outside the binding paths are not scanned
        for p in ('native/services/x/tests/t.cpp', 'native/services/x/x_test.cpp', 'native/services/vfx/cook/w.cpp',
                  'native/core/abi/services/kiln_x.h', 'crates/kiln-manage/src/a.rs', 'native/services/x/Generated/g.cs',
                  'mods/tests/x-test/XTest.cs', 'mods/samples/X/obj/Debug/g.cs'):
            self.put(p, 'int f(const uint8_t* p) { return p[0x104]; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('0 game-value literals', out)

    def test_mods_are_scanned(self):
        # Kiln.Admin and the bundled samples are scanned (before 0.2.0-dev.32.18 nothing under mods/ was): creature_stats'
        # formula at 0.2.0-dev.32.17 (Ops.CreatureStats.cs before 928c97b3) fails, and so does a sample's screen number;
        # mods/tests stays out with the other tests
        self.put('mods/Kiln.Admin/Ops.CreatureStats.cs',
                 'internal static class CreatureStatsMath\n{\n'
                 '    public static int MaxHealth(CreatureBalance b, uint level, float factor, float worldHealthFactor)\n    {\n'
                 '        float lv = level;\n'
                 '        var growth = lv * 0.01f + 1f;  // the game\'s code: a constant of MaxHealth, not data (see the file\'s head)\n'
                 '        return (int)(b.Seed * growth * factor * worldHealthFactor);\n    }\n\n'
                 '    public static uint Hit(CreatureBalance b, uint level, float damageMod)\n    {\n'
                 '        float lv = level;\n        float health = b.PlayerHealthPerAP;\n'
                 '        health *= lv * 3f;  // the game\'s code: a constant of the formula, not data (see the file\'s head)\n'
                 '        return (uint)(health * damageMod);\n    }\n}\n')
        self.put('mods/samples/MapTab/MapTabMod.cs', 'public sealed class MapTabMod\n{\n'
                                                     '    public bool InMenuTab(MapView v) => v.Data.HudScreen == 4;\n}\n')
        self.put('mods/tests/map-test/MapTest.cs', 'public static class T { public static bool B(byte h) => h == 4; '
                                                   'public static bool C(MapView v) => v.Data.HudScreen == 4; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('game-values: FAIL mods/Kiln.Admin/Ops.CreatureStats.cs:6: float 0.01f outside sigdb and kiln.types', out)
        self.assertIn('game-values: FAIL mods/Kiln.Admin/Ops.CreatureStats.cs:14: float 3f outside sigdb and kiln.types', out)
        self.assertIn('game-values: FAIL mods/samples/MapTab/MapTabMod.cs:3: enum HudScreen==4 outside sigdb and kiln.types', out)
        self.assertNotIn('mods/tests', out)
        self.assertTrue(out.strip().split('\n')[-1].startswith('game-values: FAILED: 3 finding(s); 2 files scanned'), out)
        # the allowlist takes float rows like any other kind
        self.allow += ['mods/Kiln.Admin/Ops.CreatureStats.cs\tfloat\t0.01f\t1\tpending sigdb creatures/HealthGrowthPerLevel\n',
                       'mods/Kiln.Admin/Ops.CreatureStats.cs\tfloat\t3f\t1\tpending sigdb creatures/AttributePointsPerLevel\n',
                       'mods/samples/MapTab/MapTabMod.cs\tenum\tHudScreen==4\t1\tpending kiln.types keen::HudScreenType\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('3 pending', out)

    def test_rust_tests_module_not_scanned(self):
        self.put('native/plugins/sl/src/game.rs', 'fn f(p: *const u8) -> u8 { unsafe { *p.add(0xb0) } }\n'
                                                  '#[cfg(test)]\nmod tests { fn g(b: &mut [u8]) { b[0x3ff] = 1; } }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('game.rs:1: offset add(0xb0)', out)
        self.assertNotIn('0x3ff', out)

    def test_annotations(self):
        self.put('native/services/x/a.cpp',
                 'int a(const uint8_t* p) { return p[0x104]; }  // kiln-game-value: kiln.types keen::ItemInfo.equipmentSlotType\n'
                 '// kiln-game-value: not a game value: the x86 jmp Kiln writes\n'
                 'constexpr uint8_t kJmp[] = {\n    0xe9, 0x00, 0x00, 0x00,\n    0x00, 0x90, 0x90, 0x90};\n'
                 'int b(const uint8_t* p) { return p[0x108]; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('a.cpp:6: offset [0x108]', out)
        self.assertEqual(out.count('FAIL native'), 1, out)

    def test_annotation_needs_a_source_or_reason(self):
        self.put('native/services/x/a.cpp', 'int a(const uint8_t* p) { return p[0x104]; }  // kiln-game-value: fine\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('"kiln-game-value: fine": say the source or the reason', out)

    def test_allowlist_counts(self):
        self.put('native/services/x/a.cpp', 'int a(const uint8_t* p) { return p[0x104] + p[0x104]; }\n')
        self.allow.append('native/services/x/a.cpp\toffset\t[0x104]\t2\tpending kiln.types keen::ItemInfo.equipmentSlotType\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('2 pending', out)
        # one more use of the same literal is a new value, wherever it was added (here above the others): the finding
        # names every line of the literal; a line move alone changes nothing
        self.put('native/services/x/a.cpp', 'int z(const uint8_t* p) { return p[0x104]; }\n\n'
                                            'int a(const uint8_t* p) { return p[0x104] + p[0x104]; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('a.cpp:3: offset [0x104] outside sigdb and kiln.types (the allowlist has 2 use(s) of it, the file 3: '
                      'lines 1, 3, 3)', out)
        self.put('native/services/x/a.cpp', '\n\n// moved\nint a(const uint8_t* p) { return p[0x104] + p[0x104]; }\n')
        self.assertEqual(self.run_check()[0], 0)
        # a changed value is a new literal
        self.put('native/services/x/a.cpp', 'int a(const uint8_t* p) { return p[0x104] + p[0x10c]; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('a.cpp:1: offset [0x10c] outside sigdb and kiln.types: source it', out)

    def test_stale_rows(self):
        self.put('native/services/x/a.cpp', 'int a(const uint8_t* p) { return p[0x104]; }\n')
        self.allow += ['native/services/x/a.cpp\toffset\t[0x104]\t3\tpending kiln.types keen::ItemInfo.x\n',
                       'native/services/x/gone.cpp\toffset\t[0x8]\t1\tpending x\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('stale allowlist row: native/services/x/a.cpp offset [0x104] (1 of 3 found now)', out)
        self.assertIn('stale allowlist row: native/services/x/gone.cpp (gone)', out)
        self.assertIn('0 new; 2 stale allowlist row(s) to lower or delete', out.strip().split('\n')[-1])

    def test_whole_file_row(self):
        self.put('native/services/ui/logo.h', 'const uint8_t kLogo[] = {0x89, 0x50, 0x4e, 0x47, 0x0d};\n')
        self.allow.append('native/services/ui/logo.h\t*\t*\t*\tnot a game value: an embedded PNG\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('1 not game values', out)

    def test_malformed_rows(self):
        self.put('native/services/x/a.cpp', 'int a() { return 0; }\n')
        self.allow += ['native/services/x/a.cpp\toffset\t[0x104]\t1\tbecause\n',
                       'native/services/x/a.cpp\twhatever\t[0x8]\t1\tpending x\n',
                       'native/services/x/b.cpp\t*\t*\t*\tpending x\n',
                       'native/services/x/c.cpp\toffset\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('game_values.tsv:2: the reason must start with', out)
        self.assertIn('game_values.tsv:3: kind is one of', out)
        self.assertIn('game_values.tsv:4: a whole-file row is', out)
        self.assertIn('game_values.tsv:5: a row needs path, kind, literal, count and reason', out)

    def test_enum_from_dump_names(self):
        self.put('native/services/x/a.cpp', 'constexpr int kSprint = 53;  // PlayerInputType.Sprint\n')
        rc, out = self.run_check('--json', os.path.join(self.root, 'out.json'))
        self.assertEqual(rc, 1, out)
        self.assertIn('a.cpp:1: enum kSprint=53', out)
        with open(os.path.join(self.root, 'out.json')) as f:
            d = json.load(f)
        self.assertEqual([(h['kind'], h['literal'], h['standing']) for h in d['hits']], [('enum', 'kSprint=53', 'NEW')])


if __name__ == '__main__':
    unittest.main()
