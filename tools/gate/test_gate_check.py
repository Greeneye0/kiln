#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of tools/gate/gate_check.py on a throwaway repository: an untagged new file with game-memory access fails, a
binder tag or an inventory allowlist row passes, an exempt tag outside the closed classes fails, a pending row passes
(and fails with --strict), a stale row is listed; the gameFunctions ratchet: raw function access needs a raw-function
tag or an exempt row, a legacy row fails, and an allowlisted file may not grow past its functions_raw.tsv ceiling.
python3 -I tools/gate/test_gate_check.py"""
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
CHECK = os.path.join(HERE, 'gate_check.py')


class GateCheck(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix='gate-check-')
        os.makedirs(os.path.join(self.root, 'native/services/x'))
        os.makedirs(os.path.join(self.root, 'tools/gate'))
        os.makedirs(os.path.join(self.root, 'sigdb/symbols/server.d'))
        with open(os.path.join(self.root, 'sigdb/symbols/server.d/a.json'), 'w') as f:
            f.write('{"symbols": {"combat/set_health": {}}}')
        self.inv = ['# header\n']
        self.fn_legacy = None
        self.fn_raw = None  # None: write ceilings for every allowlisted file (gate_check.py --write-functions-raw first)
        subprocess.run(['git', 'init', '-q', self.root], check=True)

    def tearDown(self):
        shutil.rmtree(self.root)

    def put(self, path, text):
        p = os.path.join(self.root, path)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, 'w') as f:
            f.write(text)
        subprocess.run(['git', '-C', self.root, 'add', path], check=True)

    def run_check(self, *args):
        with open(os.path.join(self.root, 'tools/gate/inventory.tsv'), 'w') as f:
            f.writelines(self.inv)
        fn_path = os.path.join(self.root, 'tools/gate/functions_legacy.tsv')
        if self.fn_legacy is not None:
            with open(fn_path, 'w') as f:
                f.writelines(self.fn_legacy)
        elif os.path.exists(fn_path):
            os.remove(fn_path)
        raw_path = os.path.join(self.root, 'tools/gate/functions_raw.tsv')
        if self.fn_raw is not None:
            with open(raw_path, 'w') as f:
                f.writelines(self.fn_raw)
        else:
            # the ceilings of the tree as it is: the tests below that are not about ceilings see no ceiling finding
            if os.path.exists(raw_path):
                os.remove(raw_path)
            subprocess.run([sys.executable, '-I', CHECK, '--root', self.root, '--write-functions-raw'],
                           capture_output=True, text=True)
        r = subprocess.run([sys.executable, '-I', CHECK, '--root', self.root, *args], capture_output=True, text=True)
        return r.returncode, r.stdout

    def test_untagged_new_access_fails(self):
        self.put('native/services/x/new.cpp', 'int f(uintptr_t a) { return *reinterpret_cast<int*>(a) = 3; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/new.cpp:1: game-memory access outside the Gate', out)

    def test_sigdb_name_is_access(self):
        self.put('native/services/x/sym.cpp', 'const char* n = "combat/set_health";\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('sigdb 1', out)

    # the Gate's switch API (DESIGN 3.3) in its five places: they agree, or gate-check fails naming the one that differs
    def put_switch(self, v, cs=None, doc=None):
        cs = cs or v
        self.put('native/services/content/tests/gate_generation_cases.json', '{"about": "x", "switchApi": "%s", "cases": []}\n' % v)
        self.put('managed/Kiln.Host/GateGeneration.cs', '    public const string SwitchApi = "%s";\n' % cs)
        self.put('native/services/content/registry/stage_generation.h', 'inline constexpr const char* kSwitchApi = "%s";\n' % v)
        self.put('crates/kiln-manage/src/manifest.rs', 'pub const GATE_SWITCH_API: &str = "%s";\n' % v)
        self.put('schema/kiln.mod.schema.json', '{"d": "At or above the Gate\'s switch API (%s, the mod API of the release that ships the Gate)."}\n' % v)
        self.put('docs/kiln/modding/manifest.md', "`kilnBuild.api`, or a data-only mod's `apiVersion` lower bound, is at least the Gate's switch API (%s), else 0.\n" % (doc or v))

    def test_switch_api_places_agree(self):
        self.put_switch('0.2.32')
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('switch API 0.2.32', out)

    def test_switch_api_drift_fails(self):
        self.put_switch('0.2.32', cs='0.2.31')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn("managed/Kiln.Host/GateGeneration.cs: the Gate's switch API is 0.2.31", out)

    # review-base3: the manifest page says the switch to mod authors (it said 0.2.29 after the switch had moved twice)
    def test_switch_api_manifest_page_drift_fails(self):
        self.put_switch('0.2.32', doc='0.2.29')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn("docs/kiln/modding/manifest.md: the Gate's switch API is 0.2.29", out)

    def test_switch_api_missing_place_fails(self):
        self.put_switch('0.2.32')
        os.remove(os.path.join(self.root, 'crates/kiln-manage/src/manifest.rs'))
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn("crates/kiln-manage/src/manifest.rs: the Gate's switch API is not there", out)

    def test_binder_tag_passes(self):
        self.put('native/services/x/bind.cpp', '// gate: binder creatureState (kiln.combat)\nint f(uintptr_t a) { return *reinterpret_cast<int*>(a) = 3; }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('1 tagged', out)

    def test_exempt_class_closed(self):
        self.put('native/services/x/ok.cpp', '// gate: exempt process plumbing\nbool g() { return seh_copy(0, 0, 1); }\n')
        self.put('native/services/x/bad.cpp', '// gate: exempt convenience\nbool g() { return seh_copy(0, 0, 1); }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('"gate: exempt convenience" is not a closed class', out)
        self.assertNotIn('ok.cpp:', out.split('FAIL', 1)[1] if 'FAIL' in out else '')

    def test_inventory_exempt_class_closed(self):
        # the allowlist is the closed set too: an inventory row exempt for a class outside it fails
        self.put('native/services/x/conv.cpp', 'bool g() { return seh_copy(0, 0, 1); }\n')
        self.inv += ['native/services/x/conv.cpp\tG1a\texempt:convenience\tx\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/conv.cpp: inventory class "exempt:convenience" is not a closed class', out)

    def test_inventory_allowlist_and_pending(self):
        self.put('native/services/x/plumb.cpp', 'bool g() { return seh_copy(0, 0, 1); }\n')
        self.put('native/services/x/todo.cpp', 'bool g() { return seh_copy(0, 0, 1); }\n')
        self.inv += ['native/services/x/plumb.cpp\tG1a\texempt:process plumbing\tx\n',
                     'native/services/x/todo.cpp\tG7\troute\tcreatureState binder\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('1 exempt, 1 pending (G7 1)', out)
        rc, out = self.run_check('--strict')
        self.assertEqual(rc, 1, out)
        self.assertIn('todo.cpp:1: still outside the Gate', out)

    def test_stale_rows_and_comments(self):
        self.put('native/services/x/clean.cpp', '// seh_copy(0, 0, 1) in a comment is not access\nint f() { return 1; }\n')
        self.inv += ['native/services/x/clean.cpp\tG8\troute\tx\n', 'native/services/x/gone.cpp\tG8\troute\tx\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('stale inventory row: native/services/x/clean.cpp (no access found now)', out)
        self.assertIn('stale inventory row: native/services/x/gone.cpp (gone)', out)

    def test_tests_are_not_scanned(self):
        self.put('native/services/x/tests/fake.cpp', 'bool g() { return seh_copy(0, 0, 1); }\n')
        self.put('native/services/x/y_test.cpp', 'bool g() { return seh_copy(0, 0, 1); }\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)

    def test_raw_function_access_fails_even_with_binder_tag(self):
        cases = [
            ('sym.cpp', '// gate: binder creatureState\nbool f(const Api* api, uintptr_t* o) { return api->symbol("combat/Foo", o) == 0; }\n'),
            ('rawhook.cpp', '// gate: binder creatureState\nstatic kiln::RawHook g_hook;\n'),
            ('midhook.cpp', '// gate: binder creatureState\nstatic kiln::MidHook2 g_mid;\n'),
            ('detour2.cpp', '// gate: binder creatureState\nvoid f(const Hooks* h) { h->detour2(1, 0, nullptr, 2, nullptr, nullptr, nullptr); }\n'),
            ('fncast.cpp', '// gate: binder creatureState\nvoid f(uintptr_t a) { reinterpret_cast<SomeFn>(a)(); }\n'),
            ('sigcast.cpp', '// gate: binder creatureState\nvoid f(uintptr_t a) { reinterpret_cast<void(__fastcall*)(void*)>(a)(nullptr); }\n'),
            ('safetyhook.cpp', '// gate: binder creatureState\nstatic safetyhook::InlineHook g_sh;\n'),
            ('mid2chk.cpp', '// gate: binder creatureState\nvoid f(const Hooks* h) { h->mid2_checked(1, 0, nullptr, nullptr, nullptr, nullptr, nullptr); }\n'),
            ('typed.cpp', '// gate: binder creatureState\nvoid f(const Hooks* h) { h->detour_typed_checked(1, 0, nullptr, nullptr, nullptr, nullptr, nullptr); }\n'),
        ]
        for name, code in cases:
            with self.subTest(name=name):
                path = 'native/services/x/' + name
                self.put(path, code)
                try:
                    rc, out = self.run_check()
                    self.assertEqual(rc, 1, out)
                    self.assertIn(path + ':2: raw game-function access outside gameFunctions', out)
                    rc_s, out_s = self.run_check('--strict')
                    self.assertEqual(rc_s, 1, out_s)
                finally:
                    os.remove(os.path.join(self.root, path))
                    subprocess.run(['git', '-C', self.root, 'rm', '-q', '--cached', path], check=True)

    def test_a_new_file_nobody_added_is_seen(self):
        self.put('native/services/x/clean.cpp', 'int f() { return 1; }\n')
        self.put('.gitignore', 'build/\n')
        raw = 'static kiln::RawHook g_new_hook;\n'
        for path in ('native/services/x/new_file.cpp', 'native/build/made.cpp'):
            os.makedirs(os.path.join(self.root, os.path.dirname(path)), exist_ok=True)
            with open(os.path.join(self.root, path), 'w') as f:
                f.write(raw)
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/new_file.cpp', out)
        self.assertNotIn('native/build/made.cpp', out)

    def test_an_exported_tree_without_git_is_judged_too(self):
        self.put('native/services/x/raw.cpp', 'static kiln::RawHook g_new_hook;\n')
        shutil.rmtree(os.path.join(self.root, '.git'))
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/raw.cpp', out)

    def test_a_folder_without_sources_is_no_pass(self):
        rc, out = self.run_check()
        self.assertEqual(rc, 2, out)
        self.assertIn('no file under native', out)

    def test_game_functions_registry_usage_passes_cleanly(self):
        self.put(
            'native/services/x/clean_gf.cpp',
            '#include "game_functions.g.h"\n'
            'void boot(const KilnApi* api, KilnOwner owner) {\n'
            '    const auto* gf = kiln::gate::functions::bind_from(api);\n'
            '    auto sub = kiln::gate::functions::ui::gameUiFrame::observe(gf, owner, [](const auto&) {});\n'
            '    auto res = kiln::gate::functions::items::equipItem::call(gf, nullptr, nullptr, 0, 0);\n'
            '    (void)sub; (void)res;\n'
            '}\n',
        )
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        rc_s, out_s = self.run_check('--strict', '--strict-functions')
        self.assertEqual(rc_s, 0, out_s)
        self.assertIn('0 with raw function access', out_s)

    def test_raw_function_tag_with_reason_passes(self):
        self.put(
            'native/plugins/foreign/bridge.cpp',
            '// gate: binder hooks\n'
            '// gate: raw-function dynamic loader bridge for foreign DLL\n'
            'static kiln::RawHook g_bridge;\n',
        )
        for flags in ((), ('--strict',), ('--strict-functions',), ('--strict', '--strict-functions')):
            rc, out = self.run_check(*flags)
            self.assertEqual(rc, 0, out)
            self.assertIn('1 with raw function access: 1 tagged', out)

    def test_raw_function_tag_empty_or_short_reason_fails(self):
        bad_tags = [
            '// gate: raw-function\n',
            '// gate: raw-function   \n',
            '// gate: raw-function short\n',
            '// gate: raw-function ........\n',
            '// gate: raw-function TODO migrate later\n',
        ]
        for idx, tag in enumerate(bad_tags):
            with self.subTest(tag=tag.strip()):
                path = 'native/services/x/bad_tag_%d.cpp' % idx
                self.put(path, '// gate: binder hooks\n' + tag + 'static kiln::RawHook g_h;\n')
                try:
                    rc, out = self.run_check()
                    self.assertEqual(rc, 1, out)
                    self.assertIn('"gate: raw-function" requires', out)
                finally:
                    os.remove(os.path.join(self.root, path))
                    subprocess.run(['git', '-C', self.root, 'rm', '-q', '--cached', path], check=True)

    def test_functions_legacy_allowlist_strict_and_stale(self):
        self.put(
            'native/services/x/old_hook.cpp',
            '// gate: binder creatureState\n'
            'static kiln::RawHook g_old;\n',
        )
        self.put(
            'native/services/x/win32_bridge.cpp',
            '// gate: exempt process plumbing\n'
            'static safetyhook::InlineHook g_loadlib;\n',
        )
        self.put(
            'native/services/x/migrated.cpp',
            '#include "game_functions.g.h"\n'
            'int ok() { return 1; }\n',
        )
        self.fn_legacy = [
            '# path\tsubsystem\tkind\tnote\n',
            'native/services/x/old_hook.cpp\tservices/x\tlegacy\tPhase 4 migration pending\n',
            'native/services/x/win32_bridge.cpp\tservices/x\texempt\tWin32 LoadLibraryExW process hook\n',
            'native/services/x/migrated.cpp\tservices/x\tlegacy\tAlready migrated to gameFunctions\n',
            'native/services/x/deleted.cpp\tservices/x\tlegacy\tRemoved file\n',
        ]
        # the migration is finished: a legacy row fails in every mode (tools/check.sh runs the plain mode)
        for flags in ((), ('--strict',), ('--strict-functions',), ('--strict', '--strict-functions')):
            rc, out = self.run_check(*flags)
            self.assertEqual(rc, 1, out)
            self.assertIn('1 exempt, 1 legacy', out)
            self.assertIn('stale functions_legacy row: native/services/x/migrated.cpp (no raw function access found now)', out)
            self.assertIn('stale functions_legacy row: native/services/x/deleted.cpp (gone)', out)
            self.assertIn('native/services/x/old_hook.cpp:2: legacy raw game-function access still outside gameFunctions', out)
            self.assertNotIn('win32_bridge.cpp', out.split('FAIL', 1)[1])

    def test_functions_legacy_invalid_kind_and_short_exempt_note_fail(self):
        self.put('native/services/x/a.cpp', '// gate: binder hooks\nstatic kiln::RawHook g_a;\n')
        self.put('native/services/x/b.cpp', '// gate: binder hooks\nstatic kiln::RawHook g_b;\n')
        self.fn_legacy = [
            '# path\tsubsystem\tkind\tnote\n',
            'native/services/x/a.cpp\tservices/x\twrong\tsome note here\n',
            'native/services/x/b.cpp\tservices/x\texempt\tshort\n',
        ]
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('functions_legacy kind "wrong" must be "legacy" or "exempt"', out)
        self.assertIn('functions_legacy exempt row requires', out)

    def test_core_files_are_not_blocked_by_function_gate(self):
        self.put(
            'native/core/src/gate_impl.cpp',
            '// gate: binder hooks\n'
            'static kiln::RawHook g_core_hook;\n'
            'bool f(const Api* api, uintptr_t* o) { return api->symbol("ui/GameUiFrame", o) == 0; }\n',
        )
        rc, out = self.run_check('--strict', '--strict-functions')
        self.assertEqual(rc, 0, out)
        self.assertIn('0 with raw function access', out)

    def test_win32_and_vulkan_proc_casts_not_falsely_flagged(self):
        self.put(
            'native/services/x/os_procs.cpp',
            '// gate: exempt process plumbing\n'
            'void* load(HMODULE m, VkDevice dev) {\n'
            '    auto a = reinterpret_cast<CreateFileWFn>(GetProcAddress(m, "CreateFileW"));\n'
            '    auto b = reinterpret_cast<QueryThreadFn>(\n'
            '        reinterpret_cast<void*>(GetProcAddress(m, "NtQueryInformationThread")));\n'
            '    auto c = reinterpret_cast<QueueSubmitFn>(vkGetDeviceProcAddr(dev, "vkQueueSubmit"));\n'
            '    auto d = reinterpret_cast<InitFn>(dlsym(nullptr, "init"));\n'
            '    // kiln::RawHook and api->symbol("foo", &x) inside comments are ignored\n'
            '    const char* msg = "do not call api->symbol() or kiln::RawHook";\n'
            '    (void)a; (void)b; (void)c; (void)d; (void)msg;\n'
            '    return nullptr;\n'
            '}\n',
        )
        rc, out = self.run_check('--strict', '--strict-functions')
        self.assertEqual(rc, 0, out)
        self.assertIn('0 with raw function access', out)

    def test_plugin_raw_function_access_without_allowlist_fails(self):
        self.put(
            'native/plugins/demo/hook.cpp',
            '// gate: binder hooks\n'
            'void f(const Hooks* h) { h->raw_detour(1, 0, nullptr, nullptr, nullptr, nullptr); }\n',
        )
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/plugins/demo/hook.cpp:2: raw game-function access outside gameFunctions', out)

    def test_header_test_files_not_scanned_by_function_gate(self):
        self.put('native/services/x/helper_test.h', 'static kiln::RawHook g_test_hook;\n')
        self.put('native/services/x/tests/in_tests.h', 'static kiln::RawHook g_test_hook2;\n')
        rc, out = self.run_check('--strict', '--strict-functions')
        self.assertEqual(rc, 0, out)

    def test_json_includes_functions_section(self):
        import json
        self.put('native/services/x/old.cpp', '// gate: binder hooks\nstatic kiln::RawHook g_old;\n')
        self.fn_legacy = [
            '# path\tsubsystem\tkind\tnote\n',
            'native/services/x/old.cpp\tservices/x\tlegacy\tPhase 4 migration pending\n',
        ]
        jp = os.path.join(self.root, 'report.json')
        rc, out = self.run_check('--json', jp)
        self.assertEqual(rc, 1, out)  # a legacy row fails in every mode now; the JSON still has the section
        with open(jp, encoding='utf-8') as jf:
            data = json.load(jf)
        self.assertIn('functions', data)
        self.assertEqual(data['functions']['flagged'], 1)
        self.assertEqual(data['functions']['counts']['fn_legacy'], 1)
        self.assertEqual(data['functions']['stale_ceilings'], [])
        self.assertTrue(any('legacy raw game-function access' in x for x in data['functions']['findings']))

    def test_multiline_casts_and_c_style_function_pointer_casts_caught(self):
        cases = [
            ('ml_sig.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) {\n    auto fn = reinterpret_cast<\n        void(__fastcall*)(\n            void*)\n    >(a);\n    (void)fn;\n}\n', 3),
            ('ml_fn.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) {\n    auto fn = reinterpret_cast<ApplyFn>\n        (a);\n    (void)fn;\n}\n', 3),
            ('ns_fn.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) { auto fn = reinterpret_cast<kitems::EquipFn>(a); (void)fn; }\n', 2),
            ('kiln_call_noexcept.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) { auto fn = reinterpret_cast<void(KILN_CALL*)(void*) noexcept>(a); (void)fn; }\n', 2),
            ('bit_cast_fn.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) { auto fn = std::bit_cast<ApplyFn>(a); (void)fn; }\n', 2),
            ('c_sig.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) { ((void(__fastcall*)(void*))a)(nullptr); }\n', 2),
            ('c_sig_ml.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) {\n    ((void(__fastcall*)(\n        void*))a)(nullptr);\n}\n', 3),
            ('c_named.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) { ((ApplyFn)a)(nullptr); }\n', 2),
            ('local_using_alias.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) {\n    using Callback = void(__fastcall*)(void*);\n    auto cb = reinterpret_cast<Callback>(a);\n    (void)cb;\n}\n', 4),
            ('local_typedef_alias.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) {\n    typedef void(__fastcall *EngineProc)(void*);\n    auto cb = reinterpret_cast<EngineProc>(a);\n    (void)cb;\n}\n', 4),
            ('invoked_external_alias.cpp', '// gate: binder hooks\nvoid f(uintptr_t a) { reinterpret_cast<ExternalTarget>(a)(nullptr); }\n', 2),
        ]
        for name, code, expected_line in cases:
            with self.subTest(name=name):
                path = 'native/services/x/' + name
                self.put(path, code)
                try:
                    rc, out = self.run_check()
                    self.assertEqual(rc, 1, out)
                    self.assertIn('%s:%d: raw game-function access outside gameFunctions' % (path, expected_line), out)
                finally:
                    os.remove(os.path.join(self.root, path))
                    subprocess.run(['git', '-C', self.root, 'rm', '-q', '--cached', path], check=True)

    def test_free_symbol_lookups_and_extra_hook_forms_caught(self):
        cases = [
            ('sigdb_sym.cpp', '// gate: binder hooks\nbool f(uintptr_t* o) { return sigdb::symbol("combat/Foo", o); }\n', 2),
            ('resolve_sym.cpp', '// gate: binder hooks\nuintptr_t f() { return resolve_symbol("combat/Foo"); }\n', 2),
            ('preview_sym.cpp', '// gate: binder hooks\nuintptr_t f() { return preview_symbol("preview/Foo"); }\n', 2),
            ('helper_sym.cpp', '// gate: binder hooks\nbool f(uintptr_t* o) { return sym("combat/Foo", o); }\n', 2),
            ('sig_status.cpp', '// gate: binder hooks\nvoid f(const KilnHooksApi* h, uintptr_t* a, uint64_t* r) { h->sig_status({"x", 1}, a, r); }\n', 2),
            ('dot_sym.cpp', '// gate: binder hooks\nvoid f(const KilnApi& a, uintptr_t* o) { a.symbol({"x", 1}, o); }\n', 2),
            ('call_orig_frame.cpp', '// gate: binder hooks\nvoid f(const KilnHooksApi* h, KilnCallFrame* c) { h->call_original_frame(c); }\n', 2),
            ('call_orig2.cpp', '// gate: binder hooks\nvoid f(const KilnHooksApi* h, KilnHookCall2* c) { h->call_original2(c); }\n', 2),
            ('unqual_rawhook.cpp', '// gate: binder hooks\nusing namespace kiln;\nstatic RawHook g_h;\n', 3),
            ('unqual_safetyhook.cpp', '// gate: binder hooks\nusing namespace safetyhook;\nstatic InlineHook g_h;\n', 2),
            ('macro_hook.cpp', '// gate: binder hooks\n#define MY_HOOK(h) \\\n    (h)->raw_detour(1, 0, nullptr, nullptr, nullptr, nullptr)\n', 3),
            ('multiline_arrow.cpp', '// gate: binder hooks\nvoid f(const KilnApi* api, uintptr_t* o) {\n    api\n        ->symbol({"x", 1}, o);\n}\n', 4),
        ]
        for name, code, expected_line in cases:
            with self.subTest(name=name):
                path = 'native/services/x/' + name
                self.put(path, code)
                try:
                    rc, out = self.run_check()
                    self.assertEqual(rc, 1, out)
                    self.assertIn('%s:%d: raw game-function access outside gameFunctions' % (path, expected_line), out)
                finally:
                    os.remove(os.path.join(self.root, path))
                    subprocess.run(['git', '-C', self.root, 'rm', '-q', '--cached', path], check=True)

    def test_per_cast_non_game_proc_scoping_and_no_c_cast_false_positives(self):
        # Clean file: 3-line nested GetProcAddress, C-style GetProcAddress casts, and non-cast fn-ptr syntax
        self.put(
            'native/services/x/clean_casts.cpp',
            '// gate: exempt process plumbing\n'
            'void reg(void (*)(int)) const;\n'
            'void f(HMODULE m) {\n'
            '    auto a = reinterpret_cast<QueryThreadFn>(\n'
            '        reinterpret_cast<void*>(\n'
            '            GetProcAddress(m, "NtQueryInformationThread")));\n'
            '    auto b = ((void(*)(void))GetProcAddress(m, "Foo"));\n'
            '    auto c = (void(*)(void))(void*)GetProcAddress(m, "Bar");\n'
            '    auto lam = [](void (*)(int)) -> int { return 0; };\n'
            '    auto sz = sizeof(void (*)(int)) + 1;\n'
            '    std::function<void(void(*)(int))> cb;\n'
            '    if ((MyFn) & 1) {}\n'
            '    (void)a; (void)b; (void)c; (void)lam; (void)sz; (void)cb;\n'
            '}\n',
        )
        rc, out = self.run_check('--strict', '--strict-functions')
        self.assertEqual(rc, 0, out)
        self.assertIn('0 with raw function access', out)

        # Bad case 1: GetProcAddress earlier on the same line must NOT hide a raw game-function cast
        self.put(
            'native/services/x/mixed_line.cpp',
            '// gate: binder hooks\n'
            'void f(HMODULE m, uintptr_t addr) {\n'
            '    auto a = reinterpret_cast<WinFn>(GetProcAddress(m, "X")); auto b = reinterpret_cast<GameFn>(addr);\n'
            '    (void)a; (void)b;\n'
            '}\n',
        )
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/mixed_line.cpp:3: raw game-function access outside gameFunctions', out)
        os.remove(os.path.join(self.root, 'native/services/x/mixed_line.cpp'))
        subprocess.run(['git', '-C', self.root, 'rm', '-q', '--cached', 'native/services/x/mixed_line.cpp'], check=True)

        # Bad case 2: GetProcAddress in the CALL arguments must NOT hide a raw game-function cast
        self.put(
            'native/services/x/call_arg_proc.cpp',
            '// gate: binder hooks\n'
            'void f(HMODULE m, uintptr_t addr) {\n'
            '    reinterpret_cast<GameFn>(addr)(GetProcAddress(m, "X"));\n'
            '}\n',
        )
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/call_arg_proc.cpp:3: raw game-function access outside gameFunctions', out)

    def test_game_functions_per_area_header_and_c_api_call_original_clean(self):
        self.put(
            'native/services/x/area_user.cpp',
            '#include "game_functions/ui.g.h"\n'
            '#include "game_functions/combat.g.h"\n'
            'void boot(const KilnApi* api, KilnOwner owner, KilnGameFuncCall* call) {\n'
            '    const auto* gf = kiln::gate::functions::bind_from(api);\n'
            '    KilnGameFuncInfo info{};\n'
            '    gf->find_by_symbol({"ui/GameUiFrame", 14}, &info);\n'
            '    KilnGameFuncTapInfo ti{};\n'
            '    gf->tap_info(kiln::gate::functions::combat::applyDamage::kStableId, 0, &ti);\n'
            '    gf->call_original(call);\n'
            '    auto s = kiln::gate::functions::combat::applyDamage::tap_damageRaw::observe(gf, owner, [](const auto&) {});\n'
            '    (void)s;\n'
            '}\n',
        )
        rc, out = self.run_check('--strict', '--strict-functions')
        self.assertEqual(rc, 0, out)
        self.assertIn('0 with raw function access', out)

    def test_cpp_lexer_comments_strings_raw_strings_continuations_and_directives(self):
        # Clean file exercising tricky comments, strings, raw strings, digit separators, and directives
        self.put(
            'native/services/x/lexer_clean.cpp',
            '// gate: exempt process plumbing\n'
            '#include <SafetyHookInline.hpp> /* multiline block\n'
            'static kiln::RawHook inside_include_block;\n'
            '*/\n'
            '#error don\'t use kiln::RawHook \\\n'
            '    or safetyhook::InlineHook here\n'
            '// line comment continued \\\n'
            'api->symbol("combat/Foo", &addr);\n'
            'const char* a = "escaped \\"kiln::RawHook\\" quote";\n'
            'const char* b = "continued \\\n'
            'kiln::RawHook \\\n'
            'string";\n'
            'const char* b2 = "two_bs\\\\\n'
            '"kiln::RawHook still inside string";\n'
            'const char* c = R"delim(\n'
            'kiln::RawHook\n'
            'api->symbol("x", &y)\n'
            ')other"\n'
            ')delim";\n'
            'int nums() {\n'
            '    int x = 1\'000\'000 + 0xDEAD\'BEEF;\n'
            '    char q = \'"\';\n'
            '    return x + q;\n'
            '}\n',
        )
        rc, out = self.run_check('--strict', '--strict-functions')
        self.assertEqual(rc, 0, out)
        self.assertIn('0 with raw function access', out)

        # Must still catch real code in every tricky position
        bad_cases = [
            ('escaped_bs_before_quote.cpp', '// gate: binder hooks\nvoid f(const KilnApi* api, uintptr_t* o) { const char* s = "x\\\\"; api->symbol("a", o); (void)s; }\n', 2),
            ('after_continued_string.cpp', '// gate: binder hooks\nvoid f(const KilnApi* api, uintptr_t* o) {\n    const char* s = "hello \\\nworld"; api->symbol("a", o);\n    (void)s;\n}\n', 4),
            ('block_comment_splits_tokens.cpp', '// gate: binder hooks\nstatic/*comment*/kiln::RawHook g_h;\n', 2),
            ('spliced_symbol_token.cpp', '// gate: binder hooks\nvoid f(const KilnApi* api, uintptr_t* o) {\n    api->sym\\\nbol("a", o);\n}\n', 3),
            ('fake_tag_in_raw_string.cpp', '// gate: binder hooks\nconst char* doc = R"(\n// gate: raw-function fake tag inside raw string literal\n)";\nstatic kiln::RawHook g_real;\n', 5),
        ]
        for name, code, expected_line in bad_cases:
            with self.subTest(name=name):
                path = 'native/services/x/' + name
                self.put(path, code)
                try:
                    rc, out = self.run_check()
                    self.assertEqual(rc, 1, out)
                    self.assertIn('%s:%d: raw game-function access outside gameFunctions' % (path, expected_line), out)
                finally:
                    os.remove(os.path.join(self.root, path))
                    subprocess.run(['git', '-C', self.root, 'rm', '-q', '--cached', path], check=True)

    def test_enforcement_active_when_schema_exists_and_legacy_tsv_missing(self):
        self.put('schema/registry/gameFunctions.json', '{"registry": "gameFunctions", "entries": []}\n')
        self.put('native/services/x/unlisted.cpp', '// gate: binder hooks\nstatic kiln::RawHook g_h;\n')
        self.fn_legacy = None
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/unlisted.cpp:2: raw game-function access outside gameFunctions', out)

    def test_duplicate_and_redundant_tagged_legacy_rows(self):
        self.put(
            'native/services/x/tagged_and_listed.cpp',
            '// gate: binder hooks\n'
            '// gate: raw-function Win32 process hook audited in source\n'
            'static kiln::RawHook g_h;\n',
        )
        self.fn_legacy = [
            '# path\tsubsystem\tkind\tnote\n',
            'native/services/x/tagged_and_listed.cpp\tservices/x\tlegacy\tOld entry\n',
        ]
        rc, out = self.run_check('--strict-functions')
        self.assertEqual(rc, 0, out)
        self.assertIn('stale functions_legacy row: native/services/x/tagged_and_listed.cpp (redundant: tagged with gate: raw-function in source)', out)

        self.fn_legacy.append('native/services/x/tagged_and_listed.cpp\tservices/x\tlegacy\tDuplicate entry\n')
        rc2, out2 = self.run_check()
        self.assertEqual(rc2, 1, out2)
        self.assertIn('native/services/x/tagged_and_listed.cpp: duplicate functions_legacy row', out2)

    def test_new_raw_hook_in_tagged_file_fails_against_its_ceiling(self):
        # a tag allows the raw access the file has (a data anchor here), not a new raw hook beside it
        self.put('native/services/x/anchors.cpp',
                 '// gate: binder hooks\n'
                 '// gate: raw-function non-function data anchor read through api->symbol\n'
                 'bool a(const KilnApi* api, uintptr_t* v) { return api->symbol(kstr("x/Data"), v) == KILN_OK; }\n')
        self.fn_raw = ['# path\tceiling\n', 'native/services/x/anchors.cpp\tsymbol_lookup 1\n']
        for flags in ((), ('--strict', '--strict-functions')):
            rc, out = self.run_check(*flags)
            self.assertEqual(rc, 0, out)
        with open(os.path.join(self.root, 'native/services/x/anchors.cpp'), 'a') as f:
            f.write('static kiln::RawHook g_new_hook;\n')
        subprocess.run(['git', '-C', self.root, 'add', 'native/services/x/anchors.cpp'], check=True)
        for flags in ((), ('--strict', '--strict-functions')):
            rc, out = self.run_check(*flags)
            self.assertEqual(rc, 1, out)
            self.assertIn('native/services/x/anchors.cpp: new raw game-function access in an allowlisted file (raw_hook 1 > 0', out)

    def test_more_of_the_same_kind_in_exempt_file_fails(self):
        self.put('native/services/x/win32.cpp',
                 '// gate: exempt process plumbing\n'
                 'static safetyhook::InlineHook g_loadlib;\n')
        self.fn_legacy = ['# path\tsubsystem\tkind\tnote\n',
                          'native/services/x/win32.cpp\tservices/x\texempt\tWin32 LoadLibraryExW process hook\n']
        self.fn_raw = ['native/services/x/win32.cpp\traw_hook 1\n']
        rc, out = self.run_check('--strict', '--strict-functions')
        self.assertEqual(rc, 0, out)
        self.put('native/services/x/win32.cpp',
                 '// gate: exempt process plumbing\n'
                 'static safetyhook::InlineHook g_loadlib;\n'
                 'static kiln::RawHook g_game_hook;\n')
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/win32.cpp: new raw game-function access in an allowlisted file (raw_hook 2 > 1', out)

    def test_allowlisted_file_without_ceiling_fails_and_stale_ceilings_listed(self):
        self.put('native/services/x/tagged.cpp',
                 '// gate: binder hooks\n'
                 '// gate: raw-function dynamic loader bridge for foreign DLL\n'
                 'static kiln::RawHook g_a;\nstatic kiln::RawHook g_b;\n')
        self.fn_raw = ['native/services/x/gone.cpp\traw_hook 1\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/tagged.cpp: raw game-function access allowed by a tag or an exempt row has no ceiling', out)
        self.assertIn('native/services/x/tagged.cpp\traw_hook 2', out)
        self.assertIn('stale functions_raw ceiling: native/services/x/gone.cpp (gone)', out)
        self.fn_raw = ['native/services/x/tagged.cpp\traw_hook 3\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 0, out)
        self.assertIn('stale functions_raw ceiling: native/services/x/tagged.cpp (ceiling raw_hook 3, now raw_hook 2: lower it)', out)

    def test_bad_ceiling_rows_fail(self):
        self.put('native/services/x/clean.cpp', 'int ok() { return 1; }\n')
        for bad in ('native/services/x/a.cpp\thooks 1\n', 'native/services/x/a.cpp\traw_hook x\n', 'native/services/x/a.cpp\n'):
            with self.subTest(row=bad.strip()):
                self.fn_raw = [bad]
                rc, out = self.run_check()
                self.assertEqual(rc, 1, out)
                self.assertIn('functions_raw.tsv:1: a row is', out)
        self.fn_raw = ['native/services/x/a.cpp\traw_hook 1\n', 'native/services/x/a.cpp\traw_hook 1\n']
        rc, out = self.run_check()
        self.assertEqual(rc, 1, out)
        self.assertIn('native/services/x/a.cpp: duplicate functions_raw row', out)

    def test_write_functions_raw_records_allowlisted_files_only(self):
        self.put('native/services/x/tagged.cpp',
                 '// gate: binder hooks\n'
                 '// gate: raw-function dynamic loader bridge for foreign DLL\n'
                 'static kiln::RawHook g_a;\nbool s(const KilnApi* api, uintptr_t* v) { return api->symbol(kstr("x/D"), v) == KILN_OK; }\n')
        self.put('native/services/x/clean.cpp', 'int ok() { return 1; }\n')
        self.fn_raw = []
        rc, out = self.run_check('--write-functions-raw')
        self.assertEqual(rc, 0, out)
        with open(os.path.join(self.root, 'tools/gate/functions_raw.tsv')) as f:
            rows = [l for l in f if not l.startswith('#')]
        self.assertEqual(rows, ['native/services/x/tagged.cpp\traw_hook 1, symbol_lookup 1\n'])

    def test_check_sh_summary_line_parsing(self):
        import re as _re
        self.put('native/services/x/clean.cpp', 'int ok() { return 1; }\n')
        for flags in ((), ('--strict',)):
            rc, out = self.run_check(*flags)
            self.assertEqual(rc, 0, out)
            last = out.strip().splitlines()[-1]
            # Exact sed pattern used by tools/check.sh stage gate
            stripped = _re.sub(r'^gate-check: OK( \(strict\))?: ', '', last)
            self.assertNotEqual(stripped, last, last)
            self.assertIn('files scanned', stripped)
            self.assertIn('gameFunctions:', stripped)


if __name__ == '__main__':
    unittest.main()
