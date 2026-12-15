#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Compare the actual AFTER registrations across two DLLs. The gate unwinds in ascending priority."""
from pathlib import Path
import re

services = Path(__file__).resolve().parents[2]


def priority(path, callback):
    source = (services / path).read_text(encoding='utf-8')
    source = re.sub(r'//[^\n]*|/\*.*?\*/', '', source, flags=re.S)
    # The two generated overloads take the callback as a template argument or after the owner.
    registration = (rf'resourceInit::after\s*(?:<\s*&{callback}\s*>\s*\(\s*\w+|'
                    rf'\(\s*\w+\s*,\s*&{callback})\s*,\s*(-?\d+)\s*,')
    found = re.findall(registration, source)
    if len(found) != 1:
        raise AssertionError(f'{path}: expected one ResourceInit AFTER registration of {callback}, saw {found}')
    return int(found[0])


assets = priority('assets/hooks.cpp', 'on_init_after')
quests = priority('quests/native_pack.cpp', 'on_resource_init_after')
if quests <= assets:
    raise AssertionError(f'quest clones ({quests}) must read the served template after asset patches ({assets})')
print(f'quest clone order passed (assets {assets}, quests {quests})')

# The two collectors share the winning block index for just this synchronous prepare attempt.
boot = (services.parent / 'core/src/services/boot_service.cpp').read_text(encoding='utf-8')
order = re.search(r'kCollectors\[kCollectorCount\]\s*=\s*\{([^}]+)\}', boot)
names = re.findall(r'"([^"]+)"', order[1]) if order else []
if names.index('knowledge') >= names.index('patches'):
    raise AssertionError('the knowledge collector must index NPC blocks before patches')
