#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""gate-check: keeps "nothing else touches game data" true (DESIGN.md 1.13, owner decision D1).

Scans every non-test C/C++ source under native/ (new files too: folder.py) for game-memory access patterns: SEH/guarded copies and
reads, raw writes (pointer stores through casts, memcpy into cast addresses, seh_write, write_u32-style helpers,
VirtualProtect, write batches), game calls through function-pointer casts, hook installs, singleton lookups, KilnApi
symbol/constant lookups, sigdb symbol or constant names (sigdb/symbols/*.d) and kiln.content store layer calls. The
patterns are G0's inventory scanner's (out/gate-design/tools/scan_native.py), so a file is flagged exactly when the
inventory would list it.

A flagged file passes when:
  - it carries a tag line   // gate: binder <kind>   (its accesses are a Gate binder's or back-end's), or
                            // gate: exempt <class>  (a closed class: process plumbing, kiln record, offline cook, lab tier);
  - or tools/gate/inventory.tsv lists it exempt (the allowlist, DESIGN 8.0's classes; a row exempt for another class
    fails);
  - or the inventory lists it with its lane's route still to do ("pending"; --strict fails these: the TM3/INT3 gate,
    once every round-3 lane landed).
Everything else fails: a new file that reads or writes game memory outside the Gate, a tag with a class outside the
closed set, or the Gate's switch API (DESIGN 3.3) differing between its six places (SWITCH_PLACES). Inventory rows whose file no longer has a hit (or no longer exists) are listed as stale (not a failure).

Orthogonally, gate-check enforces the gameFunctions registry ratchet on native/services/* and native/plugins/*
(outside native/core/, excluding /tests/, /third_party/, /spikes/, and *_test.*): any raw hook install (RawHook,
MidHook2, safetyhook::InlineHook/MidHook/create_inline/create_mid, SafetyHookInline/Mid, ->raw_detour, ->detour*,
->mid*, ->call_with_frame, ->call_original2, ->call_original_frame), direct symbol lookup (->symbol, ->sig_status,
sigdb::symbol, resolve_symbol, preview_symbol, sym("...")), or raw game function-pointer cast (reinterpret_cast,
std::bit_cast, or C-style cast, excluding Win32 GetProcAddress / vkGet*ProcAddr / dlsym) must either:
  - migrate to kiln::gate::functions (game_functions.g.h or game_functions/<area>.g.h, leaving zero raw hits),
  - carry an audited tag   // gate: raw-function <reason>   (at least 8 chars, non-placeholder), or
  - be listed in tools/gate/functions_legacy.tsv as kind "exempt" with an audited reason (non-game DLLs).
The migration is finished (0.2.0-dev.32.35): a "legacy" row (pending migration) fails in every mode, so CI's plain run
(tools/check.sh) keeps the list at zero; --strict-functions is still accepted and changes nothing.
A tag or an exempt row allows the raw access a file has, not more: tools/gate/functions_raw.tsv holds each allowlisted
file's ceiling per kind (raw_hook, symbol_lookup, fn_cast). An allowlisted file with no row, or with more access of a
kind than its row allows, fails (a new raw hook in an already tagged file is new raw access); a file with less is
listed as a stale ceiling to lower. --write-functions-raw rewrites the ceilings from the tree (review the diff).
New un-allowlisted raw function access fails in both default and --strict mode. Stale functions_legacy.tsv rows are
reported so the baseline shrinks monotonically as files migrate.

  python3 -I tools/gate/gate_check.py [--root <repo>] [--strict] [--strict-functions] [--write-functions-raw] [--list]
                                      [--json <out>]
Exit 0: passed; 1: a finding; 2: could not run. The last line is the result.
"""
import argparse
import bisect
import collections
import glob
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import folder  # noqa: E402

EXEMPT_CLASSES = ('process plumbing', 'kiln record', 'offline cook', 'lab tier')
TAG = re.compile(r'^\s*(?://|/\*|\*)\s*gate:\s*(binder|exempt)\s+([A-Za-z0-9 ._/-]+?)\s*(?:\*/)?\s*(?:\(.*)?$')
LIT = re.compile(r'"([A-Za-z0-9_]+/[A-Za-z0-9_.:@<>\-]+)"')
PATTERNS = {
    'hook': re.compile(r'\.install\(|\binstall_hook\w*\(|\bhook_install\w*\(|\bKilnHook\b|->hook\w*\(|\bcreate_hook\w*\(|'
                       r'\bmid_hook\w*\(|\bwrap_program\w*\(|\binstall_detour\w*\('),
    'write': re.compile(r'\*reinterpret_cast<[^;]*?\*>\([^;]*?\)\s*=(?!=)|reinterpret_cast<[^;]*?\*>\([^;]*?\)\[[^;\]]*\]\s*=(?!=)|'
                        r'\bseh_write\w*\(|\bgate_write\(|ecs_gate_write\(|\bwrite_(u8|u16|u32|u64|i32|f32|bytes|field|value|mem|guid)\(|'
                        r'\bput_f32\(|\bwrite_batch\(|VirtualProtect|WriteProcessMemory|'
                        r'\b(std::)?memcpy\(\s*reinterpret_cast<(void|uint8_t|char|std::uint8_t)\s*\*>\(|\bpatch_code\w*\(|\bguarded_write\w*\('),
    'read': re.compile(r'\bseh_(copy|read)\w*\(|\bguarded_(copy|read)\w*\(|\btry_read\w*\(|reinterpret_cast<const [^;]*?\*>\(|->copy\('),
    'call': re.compile(r'reinterpret_cast<\s*\w*Fn\w*\s*>\(|reinterpret_cast<[^>]*\(\s*\*\s*\)\([^>]*\)>\('),
    'singleton': re.compile(r'\bsingleton\(\s*\w'),
    'lookup': re.compile(r'->symbol\(|->constant\(|\bsym\(\s*"|\bconst_of\(|\bresolve_symbol\('),
    'store': re.compile(r'\bstore_(put|put_eval|put_prepared|drop|flush|set_gate)\w*\('),
}

# gameFunctions ratchet (outside native/core/: native/services/* and native/plugins/*)
MIN_RAW_FN_REASON_LEN = 8
RAW_FN_TAG = re.compile(r'^\s*(?://|/\*|\*)\s*gate:\s*raw-function(?:\s+(.*?))?\s*(?:\*/)?\s*$')
RAW_FN_PLACEHOLDER_WORDS = frozenset({
    'todo', 'tbd', 'fixme', 'hack', 'temp', 'placeholder', 'none', 'na', 'wip',
    'later', 'xxx', 'unknown', 'skip', 'ignore', 'exempt', 'raw', 'rawfunction',
})
RAW_FN_PLACEHOLDER_PREFIX = re.compile(r'^(?:todo|tbd|fixme)\b', re.IGNORECASE)
FN_LEGACY_KINDS = ('legacy', 'exempt')
_CALL_CONV = r'(?:__fastcall|__cdecl|__stdcall|__vectorcall|__thiscall|KILN_CALL|WINAPI|NTAPI|APIENTRY|CALLBACK)'
_CAST_OP = r'\b(?:reinterpret_cast|(?:std::)?bit_cast)\s*'
FN_RAW_HOOK = re.compile(
    r'\b(?:kiln::)?(?:RawHook|MidHook2)\b'
    r'|\b(?:safetyhook::)?(?:InlineHook|MidHook|create_inline|create_mid)\b'
    r'|\bSafetyHook(?:Inline|Mid)\b'
    r'|\busing\s+namespace\s+safetyhook\b'
    r'|->\s*(?:raw_detour|detour|detour2|detour_typed|detour_typed_checked|mid|mid2|mid2_checked|'
    r'call_with_frame|call_original2|call_original_frame)\s*\('
    r'|\.\s*(?:raw_detour|detour2|detour_typed|detour_typed_checked|mid2|mid2_checked|'
    r'call_with_frame|call_original2|call_original_frame)\s*\('
)
FN_SYMBOL_LOOKUP = re.compile(
    r'(?:->|\.)\s*(?:symbol|sig_status)\s*\('
    r'|\b(?:sigdb::symbol|resolve_symbol|preview_symbol)\s*\('
    r'|\bsym\s*\(\s*"'
)
FN_RCAST_KNOWN = re.compile(
    _CAST_OP + r'<\s*(?:(?:const|volatile)\s+)*(?:::\s*)?(?:[A-Za-z_]\w*\s*::\s*)*\w*Fn\w*\s*>\s*\('
    r'|' + _CAST_OP + r'<[^>]*\(\s*' + _CALL_CONV + r'?\s*\*\s*\)\s*\([^>]*\)\s*(?:noexcept\s*)?>\s*\('
)
FN_RCAST_ANY = re.compile(_CAST_OP + r'<[^>]+(?<!&)>\s*\(')
FN_ALIAS_DECL = re.compile(
    r'\busing\s+(\w+)\s*=\s*[^;{}]*\(\s*' + _CALL_CONV + r'?\s*\*\s*\)\s*\('
    r'|\btypedef\s+[^;{}]*\(\s*' + _CALL_CONV + r'?\s*\*\s*(\w+)\s*\)\s*\('
)
FN_CSTYLE_SIG = re.compile(
    r'\(\s*(?:(?:const|volatile|struct|enum|unsigned|signed|long|short)\s+)*'
    r'[A-Za-z_][\w:]*(?:\s*\*(?:\s*(?:const|volatile)\b)*)*\s*'
    r'\(\s*' + _CALL_CONV + r'?\s*\*\s*\)\s*'
    r'\([^;{}]*?\)\s*(?:noexcept\s*)?\)'
)
FN_CSTYLE_NAME = re.compile(
    r'\(\s*(?:(?:const|volatile)\s+)*(?:::\s*)?(?:[A-Za-z_]\w*\s*::\s*)*[A-Z]\w*Fn\w*\s*\)'
)
FN_STAR_RPAREN = re.compile(r'\*\s*\)')
NON_GAME_PROC = re.compile(r'\b(?:GetProcAddress|vkGet\w*ProcAddr|dlsym|wglGetProcAddress|eglGetProcAddress)\b')
RAW_STR_PREFIX = re.compile(r'^(?:u8|u|U|L)?R$')
CODE_SPECIAL = re.compile(r'[/\\"\']')
SKIP_DIRECTIVE = re.compile(r'^[ \t]*#[ \t]*(?:error|warning)\b')
INCLUDE_DIRECTIVE = re.compile(r'^[ \t]*#[ \t]*include[ \t]*(?:<[^>\n]*>|"[^"\n]*")')
C_CAST_BAD_AFTER = frozenset({
    'const', 'volatile', 'noexcept', 'override', 'final', 'throw', 'requires', 'mutable',
    'constexpr', 'consteval', 'try', 'catch', 'struct', 'class', 'enum', 'union', 'typename',
})
C_CAST_OK_BEFORE = frozenset({'return', 'co_return', 'case', 'else', 'do', 'delete', 'new', 'throw'})


def sigdb_names(root):
    names = set()
    for f in glob.glob(os.path.join(root, 'sigdb/symbols/*.d/*.json')):
        try:
            d = json.load(open(f, encoding='utf-8'))
        except (OSError, ValueError):
            continue
        for k in ('symbols', 'constants', 'features', 'structs'):
            v = d.get(k)
            if isinstance(v, dict):
                names.update(n.lstrip('@') for n in v)
    return names


def sources(root):
    return [f for f in folder.files(root, ['native']) if re.search(r'\.(cpp|h|hpp|c)$', f) and '/tests/' not in f and '/third_party/' not in f
            and '/spikes/' not in f and not f.endswith('_test.cpp')]


def scan(root, path, names):
    hits = collections.Counter()
    first = None
    tags = []
    try:
        lines = open(os.path.join(root, path), encoding='utf-8', errors='replace').read().split('\n')
    except OSError:
        return hits, first, tags
    for i, line in enumerate(lines, 1):
        m = TAG.match(line)
        if m:
            tags.append((m.group(1), m.group(2).strip(), i))
        s = line.strip()
        if s.startswith('//') or s.startswith('*') or s.startswith('/*'):
            continue
        for k, rx in PATTERNS.items():
            n = len(rx.findall(line))
            if n:
                hits[k] += n
                first = first or i
        for lit in LIT.findall(line):
            if lit in names:
                hits['sigdb'] += 1
                first = first or i
    return hits, first, tags


def is_function_gate_source(path):
    if not (path.startswith('native/services/') or path.startswith('native/plugins/')):
        return False
    if re.search(r'_test\.[^/]+$', path):
        return False
    return True


def valid_raw_fn_reason(reason):
    r = (reason or '').strip()
    if len(r) < MIN_RAW_FN_REASON_LEN:
        return False
    alnums = [ch.lower() for ch in r if ch.isalnum()]
    if len(alnums) < 6 or len(set(alnums)) < 4:
        return False
    if ''.join(alnums) in RAW_FN_PLACEHOLDER_WORDS:
        return False
    if RAW_FN_PLACEHOLDER_PREFIX.match(r):
        return False
    return True


def _ident_before(line, pos):
    k = pos
    while k > 0 and (line[k - 1].isalnum() or line[k - 1] == '_'):
        k -= 1
    return line[k:pos]


def _lex_cpp(lines):
    """Strip C/C++ comments, string/char literal bodies, and non-code directives.

    Returns (code_lines, code_continuations, in_string_at_line_start).
    """
    out = []
    conts = []
    in_str_starts = []
    in_block = False
    raw_end = None
    in_str = None
    str_escape = False
    in_line_comment = False
    in_skip_dir = False
    for lineno, line in enumerate(lines, 1):
        in_str_starts.append((raw_end is not None) or (in_str is not None))
        n = len(line)
        if in_line_comment:
            in_line_comment = line.rstrip(' \t').endswith('\\')
            out.append((lineno, ''))
            conts.append(False)
            continue
        if in_skip_dir:
            in_skip_dir = line.rstrip(' \t').endswith('\\')
            out.append((lineno, ''))
            conts.append(False)
            continue
        j = 0
        if not in_block and raw_end is None and in_str is None:
            if SKIP_DIRECTIVE.match(line):
                in_skip_dir = line.rstrip(' \t').endswith('\\')
                out.append((lineno, ''))
                conts.append(False)
                continue
            m_inc = INCLUDE_DIRECTIVE.match(line)
            if m_inc:
                j = m_inc.end()
        buf = []
        code_cont = False
        str_cont = False
        while j < n:
            if raw_end is not None:
                pos = line.find(raw_end, j)
                if pos == -1:
                    break
                buf.append('"')
                j = pos + len(raw_end)
                raw_end = None
            elif in_block:
                pos = line.find('*/', j)
                if pos == -1:
                    break
                buf.append(' ')
                in_block = False
                j = pos + 2
            elif in_str is not None:
                if str_escape:
                    str_escape = False
                    if line[j] == '\\' and line[j + 1:].strip(' \t') == '':
                        str_cont = True
                        break
                    j += 1
                    continue
                if line[j] == '\\':
                    k = j
                    while k < n and line[k] == '\\':
                        k += 1
                    bs = k - j
                    if k == n or line[k:].strip(' \t') == '':
                        str_cont = True
                        str_escape = (bs % 2 == 0)
                        break
                    j = k + 1 if (bs % 2 == 1) else k
                elif line[j] == in_str:
                    buf.append(in_str)
                    in_str = None
                    j += 1
                else:
                    p1 = line.find('\\', j)
                    p2 = line.find(in_str, j)
                    if p1 == -1 and p2 == -1:
                        break
                    if p1 == -1:
                        j = p2
                    elif p2 == -1:
                        j = p1
                    else:
                        j = p1 if p1 < p2 else p2
            else:
                m = CODE_SPECIAL.search(line, j)
                if not m:
                    buf.append(line[j:])
                    break
                pos = m.start()
                if pos > j:
                    buf.append(line[j:pos])
                ch = line[pos]
                if ch == '/':
                    if pos + 1 < n and line[pos + 1] == '/':
                        in_line_comment = line.rstrip(' \t').endswith('\\')
                        break
                    if pos + 1 < n and line[pos + 1] == '*':
                        in_block = True
                        j = pos + 2
                    else:
                        buf.append('/')
                        j = pos + 1
                elif ch == '\\':
                    if line[pos + 1:].strip(' \t') == '':
                        code_cont = True
                        break
                    buf.append('\\')
                    j = pos + 1
                elif ch == '"':
                    prefix = _ident_before(line, pos)
                    if RAW_STR_PREFIX.match(prefix):
                        paren = line.find('(', pos + 1, min(n, pos + 18))
                        if paren != -1:
                            delim = line[pos + 1:paren]
                            if not any(c.isspace() or c in '()\\' for c in delim):
                                buf.append('"')
                                raw_end = ')' + delim + '"'
                                j = paren + 1
                                continue
                    buf.append('"')
                    in_str = '"'
                    j = pos + 1
                else:  # "'"
                    prefix = _ident_before(line, pos)
                    if prefix and prefix[0].isdigit():
                        # C++14 numeric digit separator (e.g. 1'000'000, 0xDEAD'BEEF)
                        buf.append("'")
                        j = pos + 1
                    else:
                        buf.append("'")
                        in_str = "'"
                        j = pos + 1
        if in_str is not None and not str_cont:
            in_str = None
            str_escape = False
        out.append((lineno, ''.join(buf)))
        conts.append(code_cont)
    return out, conts, in_str_starts


def strip_cpp_comments_and_strings(lines):
    """Return list of (lineno, code) with C/C++ comments and string/char literal bodies removed."""
    code_lines, _, _ = _lex_cpp(lines)
    return code_lines


def _extract_paren_arg(text, open_pos):
    depth = 0
    limit = min(len(text), open_pos + 512)
    for i in range(open_pos, limit):
        ch = text[i]
        if ch == '(':
            depth += 1
        elif ch == ')':
            depth -= 1
            if depth == 0:
                return text[open_pos + 1:i], i + 1
    return text[open_pos + 1:limit], limit


def _extract_c_cast_operand(text, pos):
    n = len(text)
    while pos < n and text[pos].isspace():
        pos += 1
    depth = 0
    limit = min(n, pos + 256)
    i = pos
    while i < limit:
        ch = text[i]
        if ch == '(':
            depth += 1
        elif ch == ')':
            if depth == 0:
                break
            depth -= 1
        elif depth == 0 and ch in ';,}]=?:':
            break
        i += 1
    return text[pos:i]


def _is_c_fn_cast(text, m, allow_unary_ops):
    i = m.start() - 1
    while i >= 0 and text[i].isspace():
        i -= 1
    if i >= 0 and (text[i].isalnum() or text[i] == '_'):
        if _ident_before(text, i + 1) not in C_CAST_OK_BEFORE:
            return False
    j = m.end()
    n = len(text)
    while j < n and text[j].isspace():
        j += 1
    if j >= n:
        return False
    ch = text[j]
    if ch == ':':
        return j + 1 < n and text[j + 1] == ':'
    if allow_unary_ops:
        if ch == '&':
            return not (j + 1 < n and text[j + 1] == '&')
        if ch == '*':
            return not (j + 1 < n and text[j + 1] == '=')
        if not (ch.isalnum() or ch in '_('):
            return False
    else:
        if not (ch.isalnum() or ch in '_('):
            return False
    if ch.isalpha() or ch == '_':
        k = j
        while k < n and (text[k].isalnum() or text[k] == '_'):
            k += 1
        if text[j:k] in C_CAST_BAD_AFTER:
            return False
    return True


def scan_functions(root, path):
    hits = collections.Counter()
    first = None
    tags = []
    try:
        with open(os.path.join(root, path), encoding='utf-8', errors='replace') as fh:
            lines = fh.read().split('\n')
    except OSError:
        return hits, first, tags
    code_lines, conts, in_str_starts = _lex_cpp(lines)
    for i, line in enumerate(lines, 1):
        if in_str_starts[i - 1]:
            continue
        m = RAW_FN_TAG.match(line)
        if m:
            tags.append(((m.group(1) or '').strip(), i))

    chunks = []
    line_starts = []
    off = 0
    for idx, (_, code) in enumerate(code_lines):
        line_starts.append(off)
        chunks.append(code)
        off += len(code)
        if not conts[idx]:
            chunks.append('\n')
            off += 1
    full = ''.join(chunks)
    if not full.strip():
        return hits, first, tags

    def record(kind, pos):
        nonlocal first
        hits[kind] += 1
        ln = bisect.bisect_right(line_starts, pos)
        if first is None or ln < first:
            first = ln

    for m in FN_RAW_HOOK.finditer(full):
        record('raw_hook', m.start())
    for m in FN_SYMBOL_LOOKUP.finditer(full):
        record('symbol_lookup', m.start())

    has_cast = ('reinterpret_cast' in full) or ('bit_cast' in full)
    has_star_rparen = bool(FN_STAR_RPAREN.search(full))
    seen_casts = set()

    if has_cast:
        for m in FN_RCAST_KNOWN.finditer(full):
            seen_casts.add(m.start())
            arg, _ = _extract_paren_arg(full, m.end() - 1)
            if NON_GAME_PROC.search(arg):
                continue
            record('fn_cast', m.start())

        if has_star_rparen:
            aliases = set()
            for m in FN_ALIAS_DECL.finditer(full):
                name = m.group(1) or m.group(2)
                if name:
                    aliases.add(name)
            if aliases:
                alt = '|'.join(re.escape(a) for a in sorted(aliases))
                alias_rx = re.compile(
                    _CAST_OP + r'<\s*(?:(?:const|volatile)\s+)*(?:::\s*)?(?:[A-Za-z_]\w*\s*::\s*)*(?:' + alt + r')\s*>\s*\('
                )
                for m in alias_rx.finditer(full):
                    if m.start() in seen_casts:
                        continue
                    seen_casts.add(m.start())
                    arg, _ = _extract_paren_arg(full, m.end() - 1)
                    if NON_GAME_PROC.search(arg):
                        continue
                    record('fn_cast', m.start())

        for m in FN_RCAST_ANY.finditer(full):
            if m.start() in seen_casts:
                continue
            arg, after = _extract_paren_arg(full, m.end() - 1)
            k = after
            while k < len(full) and full[k].isspace():
                k += 1
            if k < len(full) and full[k] == '(':
                seen_casts.add(m.start())
                if NON_GAME_PROC.search(arg):
                    continue
                record('fn_cast', m.start())

    if has_star_rparen:
        for m in FN_CSTYLE_SIG.finditer(full):
            if not _is_c_fn_cast(full, m, allow_unary_ops=True):
                continue
            if NON_GAME_PROC.search(_extract_c_cast_operand(full, m.end())):
                continue
            record('fn_cast', m.start())

    if 'Fn' in full:
        for m in FN_CSTYLE_NAME.finditer(full):
            if not _is_c_fn_cast(full, m, allow_unary_ops=False):
                continue
            if NON_GAME_PROC.search(_extract_c_cast_operand(full, m.end())):
                continue
            record('fn_cast', m.start())

    return hits, first, tags


FN_KINDS = ('fn_cast', 'raw_hook', 'symbol_lookup')
FUNCTIONS_RAW = 'tools/gate/functions_raw.tsv'
FUNCTIONS_RAW_HEAD = (
    '# SPDX-License-Identifier: MIT\n'
    '# Ceilings of raw game-function access in the files a "// gate: raw-function <reason>" tag or an exempt\n'
    '# tools/gate/functions_legacy.tsv row allows (tools/gate/gate_check.py): a file may hold at most this much raw access\n'
    '# per kind, so a new raw hook, symbol lookup or function-pointer cast in an already allowlisted file fails like one\n'
    '# in a new file. Migrate the new access to kiln::gate::functions, or raise the ceiling here in the same reviewed\n'
    '# change; lower a stale ceiling when access goes away. gate_check.py --write-functions-raw rewrites this file.\n'
    '# path\tceiling (kind count, ...)\n'
)


def parse_fn_counts(text):
    out = {}
    for part in (text or '').split(','):
        part = part.strip()
        if not part:
            continue
        bits = part.split()
        if len(bits) != 2 or bits[0] not in FN_KINDS or not bits[1].isdigit():
            raise ValueError(part)
        out[bits[0]] = int(bits[1])
    return out


def format_fn_counts(counts):
    return ', '.join('%s %d' % (k, counts[k]) for k in sorted(counts) if counts[k])


def functions_raw(root):
    rows, errors = {}, []
    p = os.path.join(root, FUNCTIONS_RAW)
    if not os.path.exists(p):
        return rows, errors
    with open(p, encoding='utf-8') as fh:
        for n, line in enumerate(fh, 1):
            if line.startswith('#') or not line.strip():
                continue
            c = line.rstrip('\n').split('\t')
            try:
                if len(c) != 2:
                    raise ValueError(line.strip())
                counts = parse_fn_counts(c[1])
            except ValueError:
                errors.append('%s:%d: a row is "<path>\\t<kind count>[, <kind count>...]" with kinds %s' % (
                    FUNCTIONS_RAW, n, ', '.join(FN_KINDS)))
                continue
            path = c[0].strip()
            if path in rows:
                errors.append('%s: duplicate functions_raw row' % path)
            rows[path] = counts
    return rows, errors


def write_functions_raw(root, allowed):
    with open(os.path.join(root, FUNCTIONS_RAW), 'w', encoding='utf-8') as fh:
        fh.write(FUNCTIONS_RAW_HEAD)
        for path in sorted(allowed):
            fh.write('%s\t%s\n' % (path, format_fn_counts(allowed[path])))


def functions_legacy(root):
    rows = {}
    dups = []
    p = os.path.join(root, 'tools/gate/functions_legacy.tsv')
    if not os.path.exists(p):
        return rows, dups
    with open(p, encoding='utf-8') as fh:
        for line in fh:
            if line.startswith('#') or not line.strip():
                continue
            c = line.rstrip('\n').split('\t')
            if len(c) < 4:
                raise SystemExit('gate-check: functions_legacy.tsv: a row without path, subsystem, kind and note: ' + line.strip())
            path = c[0].strip()
            if path in rows:
                dups.append(path)
            rows[path] = {'subsystem': c[1].strip(), 'kind': c[2].strip(), 'note': c[3].strip()}
    return rows, dups


# The Gate's switch API (DESIGN 3.3): the mod API of the release that ships the Gate, written in six places that must agree
# (the generation cases are the reference all three readers' tests compare with; the schema text and the manifest page say it
# to mod authors). A release before the Gate that takes the switch's mod API first moves it here, in all six at once
# (docs/kiln/launcher/releasing.md, "The Gate's switch API").
SWITCH_CASES = 'native/services/content/tests/gate_generation_cases.json'
SWITCH_PLACES = (
    (SWITCH_CASES, re.compile(r'"switchApi":\s*"([^"]+)"')),
    ('managed/Kiln.Host/GateGeneration.cs', re.compile(r'public const string SwitchApi = "([^"]+)";')),
    ('native/services/content/registry/stage_generation.h', re.compile(r'kSwitchApi = "([^"]+)";')),
    ('crates/kiln-manage/src/manifest.rs', re.compile(r'pub const GATE_SWITCH_API: &str = "([^"]+)";')),
    ('schema/kiln.mod.schema.json', re.compile(r"the Gate's switch API \(([0-9][0-9.]*[0-9])")),
    # review-base3: what mod authors read (it still said 0.2.29 after the switch had moved to 0.2.31 and 0.2.32; INT3d: 0.2.33)
    ('docs/kiln/modding/manifest.md', re.compile(r"at least the Gate's switch API \(([0-9][0-9.]*[0-9])\)")),
)


def switch_api(root):
    """(the switch API or None, findings): every place says the cases' value; a tree without the cases has no switch."""
    if not os.path.exists(os.path.join(root, SWITCH_CASES)):
        return None, []
    found, findings = {}, []
    for path, rx in SWITCH_PLACES:
        try:
            m = rx.search(open(os.path.join(root, path), encoding='utf-8').read())
        except OSError:
            m = None
        if not m:
            findings.append('%s: the Gate\'s switch API is not there (it must say the same as %s)' % (path, SWITCH_CASES))
        else:
            found[path] = m.group(1)
    ref = found.get(SWITCH_CASES)
    for path, v in found.items():
        if ref is not None and v != ref:
            findings.append('%s: the Gate\'s switch API is %s, %s says %s: the six places move together (DESIGN 3.3)' % (path, v, SWITCH_CASES, ref))
    return ref, findings


def inventory(root):
    rows = {}
    p = os.path.join(root, 'tools/gate/inventory.tsv')
    for line in open(p, encoding='utf-8'):
        if line.startswith('#') or not line.strip():
            continue
        c = line.rstrip('\n').split('\t')
        if len(c) < 3:
            raise SystemExit('gate-check: inventory.tsv: a row without path, lane and class: ' + line.strip())
        rows[c[0]] = {'lane': c[1], 'class': c[2], 'route': c[3] if len(c) > 3 else ''}
    return rows


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--root', default=os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
    ap.add_argument('--strict', action='store_true', help='pending inventory rows fail too (TM3/INT3)')
    ap.add_argument('--strict-functions', action='store_true',
                    help='accepted for older callers: legacy functions_legacy.tsv rows fail in every mode now')
    ap.add_argument('--write-functions-raw', action='store_true',
                    help='rewrite tools/gate/functions_raw.tsv from the tree (the allowlisted files\' raw access)')
    ap.add_argument('--list', action='store_true', help='list every flagged file and its standing')
    ap.add_argument('--json', help='write the findings as JSON here')
    a = ap.parse_args()
    try:
        names = sigdb_names(a.root)
        inv = inventory(a.root)
        fn_inv, fn_dups = functions_legacy(a.root)
        fn_raw, fn_raw_errors = functions_raw(a.root)
        files = sources(a.root)
    except (OSError, folder.subprocess.CalledProcessError) as e:
        print('gate-check: could not run: %s' % e)
        return 2
    counts = collections.Counter()
    findings, pending, stale, listing = [], collections.Counter(), [], []
    switch, findings = switch_api(a.root)
    flagged = set()
    # the allowlist is the closed set too: an inventory row may only be exempt for one of the closed classes
    for f, row in sorted(inv.items()):
        if row['class'].startswith('exempt:') and row['class'][len('exempt:'):] not in EXEMPT_CLASSES:
            findings.append('%s: inventory class "%s" is not a closed class (%s)' % (f, row['class'], ', '.join(EXEMPT_CLASSES)))
    for f, (hits, first, tags) in zip(files, folder.each(lambda f: scan(a.root, f, names), files)):
        for kind, cls, line in tags:
            if kind == 'exempt' and cls not in EXEMPT_CLASSES:
                findings.append('%s:%d: "gate: exempt %s" is not a closed class (%s)' % (f, line, cls, ', '.join(EXEMPT_CLASSES)))
        if not hits:
            continue
        flagged.add(f)
        what = ', '.join('%s %d' % kv for kv in sorted(hits.items()))
        row = inv.get(f)
        if tags:
            standing = 'tagged ' + '; '.join('%s %s' % (k, c) for k, c, _ in tags)
            counts['tagged'] += 1
        elif row and row['class'].startswith('exempt:'):
            standing = row['class'].replace(':', ' ')
            counts['exempt'] += 1
        elif row:
            standing = 'pending %s' % row['lane']
            pending[row['lane']] += 1
            counts['pending'] += 1
            if a.strict:
                findings.append('%s:%d: still outside the Gate (%s; lane %s: %s)' % (f, first, what, row['lane'], row['route']))
        else:
            standing = 'NOT IN THE GATE'
            findings.append('%s:%d: game-memory access outside the Gate (%s): move it behind a binder and tag the file '
                            '"// gate: binder <kind>", or "// gate: exempt <class>" for %s' % (f, first, what, ', '.join(EXEMPT_CLASSES)))
        listing.append((f, first, what, standing))
    for f, row in sorted(inv.items()):
        if f not in flagged:
            stale.append('%s (%s)' % (f, 'gone' if not os.path.exists(os.path.join(a.root, f)) else 'no access found now'))

    # Orthogonal gameFunctions ratchet on native/services/* and native/plugins/* (outside native/core/)
    fn_counts = collections.Counter()
    fn_legacy_sub = collections.Counter()
    fn_findings, fn_stale, fn_listing = [], [], []
    fn_flagged = set()
    fn_tagged_files = set()
    fn_files = [f for f in files if is_function_gate_source(f)]
    fn_allowed = {}  # allowlisted file (tag or exempt row) -> its raw access per kind now
    fn_findings.extend(fn_raw_errors)
    for dup in sorted(set(fn_dups)):
        fn_findings.append('%s: duplicate functions_legacy row' % dup)
    for f, row in sorted(fn_inv.items()):
        if row['kind'] not in FN_LEGACY_KINDS:
            fn_findings.append('%s: functions_legacy kind "%s" must be "legacy" or "exempt"' % (f, row['kind']))
        elif row['kind'] == 'exempt' and not valid_raw_fn_reason(row['note']):
            fn_findings.append('%s: functions_legacy exempt row requires an explicit reason (at least %d chars)' % (f, MIN_RAW_FN_REASON_LEN))
    for f, (fn_hits, fn_first, fn_tags) in zip(fn_files, folder.each(lambda f: scan_functions(a.root, f), fn_files)):
        valid_fn_tags = []
        for reason, line in fn_tags:
            if valid_raw_fn_reason(reason):
                valid_fn_tags.append((reason, line))
            else:
                fn_findings.append('%s:%d: "gate: raw-function" requires a non-empty reason (at least %d chars) explaining why it cannot use gameFunctions' % (f, line, MIN_RAW_FN_REASON_LEN))
        if not fn_hits:
            continue
        fn_flagged.add(f)
        what = ', '.join('%s %d' % kv for kv in sorted(fn_hits.items()))
        row = fn_inv.get(f)
        if valid_fn_tags:
            standing = 'raw-function ' + '; '.join(r for r, _ in valid_fn_tags)
            fn_counts['fn_tagged'] += 1
            fn_tagged_files.add(f)
            fn_allowed[f] = dict(fn_hits)
        elif row and row['kind'] == 'exempt':
            if valid_raw_fn_reason(row['note']):
                standing = 'exempt ' + row['subsystem']
                fn_counts['fn_exempt'] += 1
                fn_allowed[f] = dict(fn_hits)
            else:
                standing = 'INVALID EXEMPT NOTE'
        elif row and row['kind'] == 'legacy':
            standing = 'legacy ' + row['subsystem']
            fn_counts['fn_legacy'] += 1
            fn_legacy_sub[row['subsystem']] += 1
            fn_findings.append('%s:%d: legacy raw game-function access still outside gameFunctions (%s; subsystem %s: %s): the migration is finished, migrate it or tag it "// gate: raw-function <reason>"' % (f, fn_first, what, row['subsystem'], row['note']))
        elif row:
            standing = 'INVALID KIND'
        elif fn_tags:
            standing = 'INVALID RAW-FUNCTION TAG'
        else:
            standing = 'NOT IN GAMEFUNCTIONS'
            fn_findings.append('%s:%d: raw game-function access outside gameFunctions (%s): register it in schema/registry/gameFunctions.json and use kiln::gate::functions (game_functions.g.h), or tag "// gate: raw-function <reason>"' % (f, fn_first, what))
        fn_listing.append((f, fn_first, what, standing))
    for f, row in sorted(fn_inv.items()):
        if f not in fn_flagged:
            fn_stale.append('%s (%s)' % (f, 'gone' if not os.path.exists(os.path.join(a.root, f)) else 'no raw function access found now'))
        elif f in fn_tagged_files:
            fn_stale.append('%s (redundant: tagged with gate: raw-function in source)' % f)
    # ceilings: an allowlisted file keeps the raw access it has, a new raw hook in a tagged file fails like a new file
    fn_ceiling_stale = []
    if a.write_functions_raw:
        write_functions_raw(a.root, fn_allowed)
        fn_raw = {f: dict(c) for f, c in fn_allowed.items()}
        print('gate-check: wrote %s (%d files)' % (FUNCTIONS_RAW, len(fn_allowed)))
    for f in sorted(fn_allowed):
        now = fn_allowed[f]
        if f not in fn_raw:
            fn_findings.append('%s: raw game-function access allowed by a tag or an exempt row has no ceiling in %s: add the row "%s\t%s" in this reviewed change (or run gate_check.py --write-functions-raw)' % (f, FUNCTIONS_RAW, f, format_fn_counts(now)))
            continue
        cap = fn_raw[f]
        grew = ['%s %d > %d' % (k, now.get(k, 0), cap.get(k, 0)) for k in FN_KINDS if now.get(k, 0) > cap.get(k, 0)]
        if grew:
            fn_findings.append('%s: new raw game-function access in an allowlisted file (%s; ceiling in %s): register it in schema/registry/gameFunctions.json and use kiln::gate::functions, or raise the ceiling in the same reviewed change' % (f, ', '.join(grew), FUNCTIONS_RAW))
        elif any(now.get(k, 0) < cap.get(k, 0) for k in FN_KINDS):
            fn_ceiling_stale.append('%s (ceiling %s, now %s: lower it)' % (f, format_fn_counts(cap), format_fn_counts(now)))
    for f in sorted(fn_raw):
        if f not in fn_allowed:
            fn_ceiling_stale.append('%s (%s)' % (f, 'gone' if not os.path.exists(os.path.join(a.root, f)) else 'no allowlisted raw function access found now'))
    findings.extend(fn_findings)

    if a.list:
        for f, first, what, standing in listing:
            print('  %-60s %-28s %s' % ('%s:%s' % (f, first), standing, what))
        if fn_listing:
            print('gate-check: gameFunctions raw-function access:')
            for f, first, what, standing in fn_listing:
                print('  %-60s %-28s %s' % ('%s:%s' % (f, first), standing, what))
    for s in stale:
        print('gate-check: stale inventory row: ' + s)
    for s in fn_stale:
        print('gate-check: stale functions_legacy row: ' + s)
    for s in fn_ceiling_stale:
        print('gate-check: stale functions_raw ceiling: ' + s)
    for x in findings:
        print('gate-check: FAIL ' + x)
    if a.json:
        with open(a.json, 'w', encoding='utf-8') as jf:
            json.dump({
                'files': len(files), 'flagged': len(flagged), 'counts': counts, 'pending': pending, 'stale': stale,
                'findings': findings,
                'functions': {
                    'files': len(fn_files), 'flagged': len(fn_flagged), 'counts': fn_counts,
                    'legacy_by_subsystem': fn_legacy_sub, 'stale': fn_stale, 'stale_ceilings': fn_ceiling_stale,
                    'findings': fn_findings,
                },
            }, jf, indent=1, sort_keys=True)
    lanes = ', '.join('%s %d' % kv for kv in sorted(pending.items(), key=lambda kv: (len(kv[0]), kv[0])))
    summary = '%d files scanned, %d with game-memory access: %d tagged, %d exempt, %d pending%s' % (
        len(files), len(flagged), counts['tagged'], counts['exempt'], counts['pending'], ' (' + lanes + ')' if lanes else '')
    if switch:
        summary += '; switch API %s' % switch
    summary += '; gameFunctions: %d files scanned, %d with raw function access: %d tagged, %d exempt, %d legacy' % (
        len(fn_files), len(fn_flagged), fn_counts['fn_tagged'], fn_counts['fn_exempt'], fn_counts['fn_legacy'])
    if findings:
        print('gate-check: FAILED: %d finding(s); %s' % (len(findings), summary))
        return 1
    modes = []
    if a.strict:
        modes.append('strict')
    if a.strict_functions:
        modes.append('strict-functions')
    mode_str = ' (%s)' % ', '.join(modes) if modes else ''
    print('gate-check: OK%s: %s' % (mode_str, summary))
    return 0


if __name__ == '__main__':
    sys.exit(main())
