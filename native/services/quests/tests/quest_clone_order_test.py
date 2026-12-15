#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Compare the actual AFTER registrations across two DLLs. The gate unwinds in ascending priority."""
from pathlib import Path
import re

services = Path(__file__).resolve().parents[2]


def strip_comments(path):
    source = (services / path).read_text(encoding='utf-8')
    return re.sub(r'//[^\n]*|/\*.*?\*/', '', source, flags=re.S)


def priority(path, callback):
    source = strip_comments(path)
    # The two generated overloads take the callback as a template argument or after the owner.
    registration = (rf'resourceInit::after\s*(?:<\s*&{callback}\s*>\s*\(\s*\w+|'
                    rf'\(\s*\w+\s*,\s*&{callback})\s*,\s*(-?\d+)\s*,')
    found = re.findall(registration, source)
    if len(found) != 1:
        raise AssertionError(f'{path}: expected one ResourceInit AFTER registration of {callback}, saw {found}')
    return int(found[0])


def function_body(path, name):
    source = strip_comments(path)
    match = re.search(rf'\bvoid\s+{name}\s*\([^)]*\)\s*\{{', source)
    if not match:
        raise AssertionError(f'{path}: could not find function {name}')
    depth = 1
    i = match.end()
    while i < len(source) and depth:
        if source[i] == '{':
            depth += 1
        elif source[i] == '}':
            depth -= 1
        i += 1
    if depth != 0:
        raise AssertionError(f'{path}: unbalanced braces in {name}')
    return source[match.end():i - 1]


assets = priority('assets/hooks.cpp', 'on_init_after')
quests = priority('quests/native_pack.cpp', 'on_resource_init_after')
if quests <= assets:
    raise AssertionError(f'quest clones ({quests}) must read the served template after asset patches ({assets})')
# Pin the synchronous chain from ResourceInit AFTER (assets) -> when_resources_ready -> content boot patches.
if not re.search(r'\bon_resource_system_ready\s*\(', function_body('assets/hooks.cpp', 'on_init_after')):
    raise AssertionError('assets/hooks.cpp on_init_after must invoke on_resource_system_ready synchronously')
if not re.search(r'\brun_ready_callbacks\s*\(\s*\)', function_body('assets/store.cpp', 'on_resource_system_ready')):
    raise AssertionError('assets/store.cpp on_resource_system_ready must run when_resources_ready callbacks')
if not re.search(r'when_resources_ready\s*\(\s*&apply\b', strip_comments('content/gamedata_bootpatch.cpp')):
    raise AssertionError('content/gamedata_bootpatch.cpp must apply boot patches through when_resources_ready')
print(f'quest clone order passed (assets {assets}, quests {quests})')

# The two collectors share the winning block index for just this synchronous prepare attempt.
boot = re.sub(r'//[^\n]*|/\*.*?\*/', '', (services.parent / 'core/src/services/boot_service.cpp').read_text(encoding='utf-8'), flags=re.S)
order = re.search(r'kCollectors\[kCollectorCount\]\s*=\s*\{([^}]+)\}', boot)
names = re.findall(r'"([^"]+)"', order[1]) if order else []
if names.index('knowledge') >= names.index('patches'):
    raise AssertionError('the knowledge collector must index NPC blocks before patches')
