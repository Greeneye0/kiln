"""Fail-closed decision for both published beta pointers, and for any channel when publish.sh goes on after a stop. No
network or shell calls."""
import argparse
import json
from pathlib import Path
import re
import sys
sys.path.insert(0, str(Path(__file__).resolve().parent))
from release import build_order


def valid_version(v):
    if not isinstance(v, str) or len(v) > 256:
        return False
    m = re.fullmatch(r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z.-]+))?(?:\+([0-9A-Za-z.-]+))?', v)
    if not m:
        return False
    if m[5] and (m[5] == "beta" or m[5].startswith("beta.")) and not re.fullmatch(r"beta\.[1-9][0-9]{0,8}", m[5]):
        return False
    for group in (m[4], m[5]):
        if group is not None and any(not p for p in group.split('.')):
            return False
    return not m[4] or all(not (p.isdigit() and len(p) > 1 and p[0] == '0') for p in m[4].split('.'))


def decide(target, live, force=False, disabled=False):
    if disabled:
        return False, 'Beta channel stays: --no-beta-channel.'
    if force:
        return True, 'WARNING: forcing both beta pointers regardless of their live versions.'
    if not valid_version(target) or len(live) != 2 or not all(valid_version(v) for v in live):
        return False, 'WARNING: BETA CHANNEL NOT MOVED: both hosts could not be read, parsed and compared. Inspect both pointers or use --force-beta-channel explicitly.'
    if any(build_order(v, target) > 0 for v in live):
        return False, f'WARNING: BETA CHANNEL NOT MOVED: a host names a newer build ({", ".join(live)}).'
    return True, 'Both beta pointers are no newer than the release.'


def again(target, live, channel):
    """publish.sh runs again for a release that is published already: 0 move `channel` to it, 1 leave it (a newer build is
    there by now), 2 nobody knows. `live`: the channel's manifest on frostdev.io and on GitHub; '' for one that is not there."""
    if not valid_version(target) or not all(v == '' or valid_version(v) for v in live):
        return 2, f"the {channel} channel's manifests name no version that can be compared ({', '.join(str(v) for v in live)})"
    newer = [v for v in live if v and build_order(v, target) > 0]
    if newer:
        return 1, f'The {channel} channel stays: it offers {newer[0]} by now, newer than {target}.'
    return 0, f'the {channel} channel moves to {target}'


def read_manifest(path):
    try:
        return json.loads(Path(path).read_text())['version']
    except (OSError, ValueError, KeyError, TypeError):
        return None


def main():
    p = argparse.ArgumentParser()
    p.add_argument('target')
    p.add_argument('frostdev')
    p.add_argument('github')
    p.add_argument('--force', action='store_true')
    p.add_argument('--again', metavar='CHANNEL')
    a = p.parse_args()
    if a.again:
        # no file: the host has no manifest there (a 404); an empty or broken one is one nobody can read
        code, reason = again(a.target, ['' if not Path(f).exists() else read_manifest(f) for f in (a.frostdev, a.github)], a.again)
        print(reason)
        return code
    move, reason = decide(a.target, [read_manifest(a.frostdev), read_manifest(a.github)], force=a.force)
    print(reason)
    return 0 if move else 1

if __name__ == '__main__':
    raise SystemExit(main())
