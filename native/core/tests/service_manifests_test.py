#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Compare manifest JSON with the actual names passed to register_service, without loading a DLL.

Only constant string expressions are accepted. Unknown registration syntax fails the check rather than being skipped.
This checks all possible registration branches, not whether a table starts on a particular game build.
"""
import contextlib
import json
import pathlib
import re
import sys
import tempfile
import unittest

STRING = r'"(?:\\.|[^"\\])*"'
TOKEN = re.compile(STRING + r'|[A-Za-z_]\w*')
DEFINITION = re.compile(r'^[ \t]*#[ \t]*define[ \t]+(KILN_\w+_SERVICE)\b(.*)$', re.M)
# Keep strings intact when removing comments (JSON and table names can contain comment characters).
COMMENTS = re.compile(STRING + r'|//[^\n]*|/\*.*?\*/', re.S)
REQUIRED = {"audio", "npcspeech", "screen", "steamguard", "ui", "vfx"}


def uncomment(text):
    return COMMENTS.sub(lambda m: m[0] if m[0].startswith('"') else ' ', text)


def string_value(expr, macros, resolved=None):
    if resolved is None:
        resolved = {}
    value, end = '', 0
    for token in TOKEN.finditer(expr):
        if expr[end:token.start()].strip():
            raise ValueError(f"not a constant string: {expr}")
        word = token[0]
        if word.startswith('"'):
            value += json.loads(word)
        elif word in macros:
            # Conditional definitions can share aliases. Expand each name once per expression.
            if word not in resolved:
                resolved[word] = None  # currently expanding
                values = {string_value(definition, macros, resolved) for definition in macros[word]}
                if len(values) != 1:
                    raise ValueError(f"conflicting string macro: {word}")
                resolved[word] = values.pop()
            if resolved[word] is None:
                raise ValueError(f"recursive string macro: {word}")
            value += resolved[word]
        else:
            raise ValueError(f"unknown string macro: {word}")
        end = token.end()
    if expr[end:].strip() or not end:
        raise ValueError(f"not a constant string: {expr}")
    return value


def check_sources(sources, macros):
    texts = [uncomment(s) for s in sources]
    manifests = []
    published = set()
    for text in texts:
        for match in re.finditer(r'kiln_service_manifest\(void\)\s*\{(.*?)\n\}', text, re.S):
            body = re.fullmatch(r'\s*return\s+(.*?);\s*', match[1], re.S)
            if not body:
                raise ValueError('manifest must return a constant string, with no work')
            manifests.append(json.loads(string_value(body[1], macros)))
        calls = re.findall(r'\bregister_service\s*\(', text)
        names = re.findall(r'\bregister_service\s*\(\s*[^,]+,\s*KilnStr\s*\{([^,{}]+),', text)
        if len(calls) != len(names):
            raise ValueError('unrecognized register_service call (cannot check its name)')
        published.update(string_value(name, macros) for name in names)
    if len(manifests) != 1:
        raise ValueError(f'expected one manifest, got {len(manifests)}')
    manifest = manifests[0]
    if not isinstance(manifest, dict) or type(manifest.get('format')) is not int or manifest['format'] != 1:
        raise ValueError('manifest format is not 1')
    sides = manifest.get('sides')
    if not isinstance(sides, list) or not sides or any(s not in ('client', 'server') for s in sides) or len(set(sides)) != len(sides):
        raise ValueError('manifest has invalid sides')
    listed = manifest.get('services', [])
    if not isinstance(listed, list) or any(not isinstance(s, str) or not re.fullmatch(r'[A-Za-z0-9._/-]{1,96}', s) for s in listed):
        raise ValueError('manifest has invalid service names')
    if len(set(listed)) != len(listed) or set(listed) != published:
        raise ValueError(f'manifest {sorted(listed)} vs register_service {sorted(published)}')
    return len(published)


class CheckerTests(unittest.TestCase):
    macros = {'KILN_UI_SERVICE': ['"kiln.ui"']}

    @staticmethod
    def source(manifest_name='"kiln.ui"', registration='KILN_UI_SERVICE'):
        doc = '{"format":1,"sides":["client"],"services":[' + manifest_name + ']}'
        return ('const char* kiln_service_manifest(void) {\nreturn ' + json.dumps(doc) + ';\n}\n'
                'void start() { api->register_service(owner, KilnStr{' + registration + ', 7}, &table); }')

    @contextlib.contextmanager
    def tree(self):
        with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(None):
            headers = pathlib.Path(tmp) / 'core/abi/services'
            headers.mkdir(parents=True)
            services = pathlib.Path(tmp) / 'services'
            for name in REQUIRED:
                (services / name).mkdir(parents=True)
                (services / name / 'test.cpp').write_text(self.source())
            yield services, headers / 'tables.h'

    def test_numeric_service_suffix_does_not_hide_a_missing_manifest(self):
        with self.tree() as (services, header):
            header.write_text(
                '#define KILN_CATEGORY_SERVICE 17ul\n'
                '#define KILN_UI_SERVICE "kiln." "ui"\n')
            check_tree(services)

            ui = services / 'ui/test.cpp'
            ui.write_text(self.source(registration='KILN_CATEGORY_SERVICE'))
            with self.assertRaisesRegex(ValueError, 'not a constant string'):
                check_tree(services)
            ui.write_text('void start() { api->register_service(owner, KilnStr{KILN_UI_SERVICE, 7}, &table); }')
            with self.assertRaisesRegex(ValueError, r"missing client manifests: \['ui'\]"):
                check_tree(services)

    def test_every_branch_of_a_used_alias_must_name_the_same_table(self):
        with self.tree() as (services, header):
            def check_branch(first):
                header.write_text(
                    '#define KILN_UI_SERVICE KILN_TABLE_SERVICE\n'
                    f'#if CLIENT\n#define KILN_TABLE_SERVICE {first}\n'
                    '#else\n#define KILN_TABLE_SERVICE "kiln.ui"\n#endif\n')
                check_tree(services)

            check_branch('"kiln." "ui"')
            for first, error in [('2u', 'not a constant string'), ('"kiln.changed"', 'conflicting string macro')]:
                with self.subTest(first=first), self.assertRaisesRegex(ValueError, error):
                    check_branch(first)

    def test_macro_aliases_must_resolve_to_strings(self):
        macros = {'TABLE': ['PREFIX "ui"'], 'PREFIX': ['"kiln."']}
        self.assertEqual(string_value('TABLE', macros), 'kiln.ui')
        macros['PREFIX'] = ['TABLE']
        with self.assertRaisesRegex(ValueError, 'recursive string macro'):
            string_value('TABLE', macros)

    def test_literal_and_macro_names_are_compared_by_value(self):
        self.assertEqual(check_sources([self.source()], self.macros), 1)

    def test_concatenated_strings_use_the_whole_expression(self):
        self.assertEqual(string_value('"kiln." "ui"', {}), 'kiln.ui')
        with self.assertRaises(ValueError):
            string_value('"kiln.ui" + dynamic_suffix', {})

    def test_boolean_format_is_not_an_integer_format(self):
        with self.assertRaisesRegex(ValueError, 'format is not 1'):
            check_sources([self.source().replace('format\\\":1', 'format\\\":true')], self.macros)

    def test_unlisted_literal_registration_is_rejected(self):
        with self.assertRaisesRegex(ValueError, 'vs register_service'):
            check_sources([self.source() + '\napi->register_service(owner, KilnStr{"kiln.server_useful", 18}, &other);'], self.macros)

    def test_unregistered_literal_in_manifest_is_rejected(self):
        with self.assertRaisesRegex(ValueError, 'vs register_service'):
            check_sources([self.source('"kiln.ui","kiln.extra"')], self.macros)

    def test_changed_macro_value_is_rejected(self):
        with self.assertRaisesRegex(ValueError, 'vs register_service'):
            check_sources([self.source()], {'KILN_UI_SERVICE': ['"kiln.changed"']})

    def test_unknown_registration_syntax_is_not_silently_skipped(self):
        with self.assertRaisesRegex(ValueError, 'unrecognized'):
            check_sources([self.source() + '\napi->register_service(owner, dynamic_name, &table);'], self.macros)

    def test_malformed_manifest_is_rejected(self):
        with self.assertRaises(ValueError):
            check_sources([self.source().replace('services', 'notServices')], self.macros)

    def test_comment_does_not_count_as_a_registration(self):
        self.assertEqual(check_sources([self.source() + '\n// register_service(owner, something, table)'], self.macros), 1)

    def test_work_in_manifest_is_rejected(self):
        with self.assertRaisesRegex(ValueError, 'no work'):
            check_sources([self.source().replace('return ', 'initialize(); return ')], self.macros)


def check_tree(services):
    # The suffix also names numeric constants. Expand and validate only the macros a manifest or registration uses.
    macros = {}
    for header in (services.parent / 'core/abi/services').glob('*.h'):
        for name, value in DEFINITION.findall(uncomment(header.read_text())):
            macros.setdefault(name, []).append(value.strip())
    seen = set()
    for directory in sorted(services.iterdir()):
        if not directory.is_dir():
            continue
        sources = [p.read_text() for p in sorted(directory.glob('*.cpp'))]
        if not any('kiln_service_manifest(void)' in s for s in sources):
            continue  # third-party and both-side DLLs need not export a manifest
        count = check_sources(sources, macros)
        seen.add(directory.name)
        print(f'PASS manifest: {directory.name} lists {count} actual table name(s)')
    if not REQUIRED <= seen:
        raise ValueError(f'missing client manifests: {sorted(REQUIRED - seen)}')
    print(f'PASS service manifests: {len(seen)} DLL(s), exact string names match register_service')


if __name__ == '__main__':
    if sys.argv[1:] == ['--self-test']:
        unittest.main(argv=[sys.argv[0]])
    else:
        try:
            check_tree(pathlib.Path(sys.argv[1]))
        except (ValueError, OSError) as error:
            sys.exit(f'FAIL service manifests: {error}')
