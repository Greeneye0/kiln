#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Wine integration tests for kiln-shroudforge pre-start pass settlement (Condition 1),
reuse logging, and live per-mod progress (n of m) via shroudforge_set_pass_progress."""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time

build, adapter = map(lambda p: Path(p).resolve(), sys.argv[1:3])
prepass_exe = Path(sys.argv[3]).resolve() if len(sys.argv) > 3 and sys.argv[3] else None

def wpath(p: Path) -> str:
    return 'Z:' + str(p).replace('/', '\\')

def wait_for(path: Path, timeout: float = 15.0):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if path.is_file():
            return
        time.sleep(0.05)
    raise TimeoutError(f'timed out waiting for {path}')

with tempfile.TemporaryDirectory(prefix='kiln-sf-prepass-wine-', dir=build.parent) as tmp:
    root = Path(tmp)
    env = dict(
        os.environ,
        WINEPREFIX=str(root / 'wine'),
        WINEDEBUG='-all',
        KILN_SHROUDFORGE='1',
        WAYLAND_DISPLAY='kiln-no-display',
        WINEDLLOVERRIDES='mscoree=;mshtml=;winedbg.exe=d',
    )
    env.pop('DISPLAY', None)
    subprocess.run(['wine', 'wineboot', '-i'], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)

    def setup_game(name: str, state_json=None) -> tuple[Path, Path]:
        game = root / name
        for kind in ('shroudforge', 'kiln/plugins/shroudforge'):
            dest = game / kind
            dest.mkdir(parents=True)
            (dest / 'version.json').write_text(json.dumps({'version': '1.8.5'}))
            (dest / 'profiles').mkdir()
            shutil.copyfile(build / 'good_kfc.dll', dest / 'kfc-runtime.dll')
            shutil.copyfile(build / 'runtime.dll', dest / 'shroudforge-runtime.dll')
        (game / 'kiln/kiln.json').write_text(json.dumps({'shroudforge': {'useInstalled': False}}))
        (game / 'enshrouded_server.kfc').write_bytes(b'ORIGINAL-KFC-BYTES')
        (game / 'enshrouded_server.kfc_resources').write_bytes(b'ORIGINAL-RESOURCES-BYTES')
        if state_json is not None:
            (game / 'shroudforge/state.json').write_text(json.dumps(state_json))
        return game, game / 'calls.txt'

    def run_host(game: Path, log: Path, early: bool = True, extra_env=None, timeout: int = 40):
        call_env = dict(env, KILN_SF_TEST_LOG=wpath(log))
        call_env.update(extra_env or {})
        cmd = ['wine', str(build / 'sfhost.exe'), str(game), str(adapter)] + (['early'] if early else [])
        return subprocess.run(cmd, env=call_env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)

    # 1. Condition 1 (Steam start while pass runs, cooperative stop + stage repair)
    game, log = setup_game('steam-while-running-coop')
    holder = subprocess.Popen(
        ['wine', str(build / 'prepass_fake/kiln-prepass.exe'), str(game), 'enshrouded_server', 'coop'],
        env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
    )
    try:
        wait_for(game / 'holder.ready')
        assert (game / 'enshrouded_server.kfc_resources').read_bytes() == b'HALF-WRITTEN-CORRUPT'
        res = run_host(game, log, early=True)
        holder.wait(timeout=10)
    finally:
        if holder.poll() is None:
            holder.kill()
    out = res.stdout.decode(errors='replace')
    assert res.returncode == 0, f'coop exit {res.returncode}\n{out}'
    assert holder.returncode == 11, f'expected coop exit 11, got {holder.returncode}'
    assert (game / 'enshrouded_server.kfc').read_bytes() == b'ORIGINAL-KFC-BYTES'
    assert (game / 'enshrouded_server.kfc_resources').read_bytes() == b'ORIGINAL-RESOURCES-BYTES'
    assert not (game / '.enshrouded_server.shroudforge-stage').exists()
    pre = json.loads((game / 'kiln/state/prepass.json').read_text())
    assert pre['status'] == 'interrupted' and pre.get('repaired') is True, pre
    assert 'stopped running ShroudForge pre-start pass' in out, out
    assert 'prepare' in log.read_text().splitlines()
    print('PASS steam-while-running-coop')

    # 2. Condition 1 (Steam start while pass runs, hung pass ignores stop -> verified TerminateProcess + repair)
    game, log = setup_game('steam-while-running-hung')
    holder = subprocess.Popen(
        ['wine', str(build / 'prepass_fake/kiln-prepass.exe'), str(game), 'enshrouded_server', 'hung'],
        env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
    )
    try:
        wait_for(game / 'holder.ready')
        assert (game / 'enshrouded_server.kfc_resources').read_bytes() == b'HALF-WRITTEN-CORRUPT'
        t0 = time.monotonic()
        res = run_host(game, log, early=True)
        elapsed = time.monotonic() - t0
        holder.wait(timeout=10)
    finally:
        if holder.poll() is None:
            holder.kill()
    out = res.stdout.decode(errors='replace')
    assert res.returncode == 0, f'hung exit {res.returncode}\n{out}'
    assert elapsed >= 2.5 and elapsed < 20.0, f'expected bounded wait ~3s, got {elapsed:.2f}s'
    assert (game / 'enshrouded_server.kfc').read_bytes() == b'ORIGINAL-KFC-BYTES'
    assert (game / 'enshrouded_server.kfc_resources').read_bytes() == b'ORIGINAL-RESOURCES-BYTES'
    assert not (game / '.enshrouded_server.shroudforge-stage').exists()
    pre = json.loads((game / 'kiln/state/prepass.json').read_text())
    assert pre['status'] == 'interrupted' and pre.get('repaired') is True, pre
    assert 'terminated running ShroudForge pre-start pass' in out, out
    assert 'prepare' in log.read_text().splitlines()
    print(f'PASS steam-while-running-hung ({elapsed:.2f}s)')

    # 3. Condition 1 (pass killed externally in the middle -> dead lock, instant repair, zero hang)
    game, log = setup_game('killed-in-the-middle')
    holder = subprocess.Popen(
        ['wine', str(build / 'prepass_fake/kiln-prepass.exe'), str(game), 'enshrouded_server', 'kill-me'],
        env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
    )
    try:
        wait_for(game / 'holder.ready')
        assert (game / 'enshrouded_server.kfc_resources').read_bytes() == b'HALF-WRITTEN-CORRUPT'
        holder.kill()
        holder.wait(timeout=5)
        # Small pause for Wine server to reap dead process lock handles.
        time.sleep(0.2)
        t0 = time.monotonic()
        res = run_host(game, log, early=True)
        elapsed = time.monotonic() - t0
    finally:
        if holder.poll() is None:
            holder.kill()
    out = res.stdout.decode(errors='replace')
    assert res.returncode == 0, f'killed exit {res.returncode}\n{out}'
    assert elapsed < 10.0, f'dead lock must repair immediately, took {elapsed:.2f}s'
    assert (game / 'enshrouded_server.kfc').read_bytes() == b'ORIGINAL-KFC-BYTES'
    assert (game / 'enshrouded_server.kfc_resources').read_bytes() == b'ORIGINAL-RESOURCES-BYTES'
    assert not (game / '.enshrouded_server.shroudforge-stage').exists()
    pre = json.loads((game / 'kiln/state/prepass.json').read_text())
    assert pre['status'] == 'interrupted' and pre.get('repaired') is True, pre
    assert 'ended unexpectedly; repaired before game start' in out, out
    assert 'prepare' in log.read_text().splitlines()
    print(f'PASS killed-in-the-middle ({elapsed:.2f}s)')

    # 4. Prepass finishes cleanly during grace wait -> FinishedBeforeStart + "the pass was done before this start"
    past = int(time.time()) - 120
    sf_state = {
        'assets': {
            'status': 'applied',
            'phase': 'startup',
            'target': 'enshrouded_server',
            'completedAt': past,
            'mods': [{'id': 'alpha', 'version': '1.0.0'}, {'id': 'beta', 'version': '1.0.0'}],
        }
    }
    game, log = setup_game('finish-clean-and-reuse', state_json=sf_state)
    holder = subprocess.Popen(
        ['wine', str(build / 'prepass_fake/kiln-prepass.exe'), str(game), 'enshrouded_server', 'finish-clean', str(past)],
        env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
    )
    try:
        wait_for(game / 'holder.ready')
        res = run_host(game, log, early=True)
        holder.wait(timeout=10)
    finally:
        if holder.poll() is None:
            holder.kill()
    out = res.stdout.decode(errors='replace')
    assert res.returncode == 0, f'finish-clean exit {res.returncode}\n{out}'
    status = json.loads((game / 'kiln/state/shroudforge.json').read_text())
    assert status.get('prepass') is True and status.get('prepassMs') == 4200, status
    assert 'finished cleanly while this start waited' in out, out
    assert 'the pass was done before this start, 4 s' in out, out
    print('PASS finish-clean-and-reuse')

    # 5. Unrelated image holding prepass.lock -> refused termination, bounded timeout, stops start (exit 32)
    game, log = setup_game('unrelated-holder-bounded-timeout')
    holder = subprocess.Popen(
        ['wine', str(build / 'prepass_fake/unrelated.exe'), str(game), 'enshrouded_server', 'hung'],
        env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
    )
    try:
        wait_for(game / 'holder.ready')
        t0 = time.monotonic()
        res = run_host(game, log, early=True)
        elapsed = time.monotonic() - t0
        still_alive = holder.poll() is None
    finally:
        if holder.poll() is None:
            holder.kill()
            holder.wait(timeout=5)
    out = res.stdout.decode(errors='replace')
    assert still_alive, 'unrelated.exe must NEVER be terminated by settle_prepass_before_start'
    assert res.returncode == 32, f'expected ERROR_SHARING_VIOLATION (32), got {res.returncode}\n{out}'
    assert elapsed >= 7.0 and elapsed < 25.0, f'expected bounded wait ~8s, got {elapsed:.2f}s'
    assert not log.exists(), 'timed-out start must never reach prepare or game entry'
    assert 'stopping this start so the game does not open half-written files' in out, out
    print(f'PASS unrelated-holder-bounded-timeout ({elapsed:.2f}s)')

    # 6. Live per-mod progress (n of m) via shroudforge_set_pass_progress
    game, log = setup_game('live-pass-progress')
    res = run_host(
        game,
        log,
        early=True,
        extra_env={'KILN_SF_PROGRESS': '1', 'KILN_SF_PROGRESS_EVENTS': '1'},
    )
    out = res.stdout.decode(errors='replace')
    assert res.returncode == 0, f'progress exit {res.returncode}\n{out}'
    calls = log.read_text().splitlines()
    assert 'set-pass-progress' in calls and 'clear-pass-progress' in calls, calls
    assert calls.index('set-pass-progress') < calls.index('prepare') < calls.index('clear-pass-progress'), calls
    assert re.search(r"\[fake kiln\.progress\] task 7 line: Preparing the game's files: Alpha Stacker, 1 of 2 \(1 of 2\)", out), out
    assert re.search(r"\[fake kiln\.progress\] task 7 line: Preparing the game's files: Beta Tweaker, 2 of 2 \(2 of 2\)", out), out
    assert "step early-plugins label= detail=Preparing the game's files: Alpha Stacker, 1 of 2 (0/0)" in out, out
    assert "Preparing the game's files: Beta Tweaker, 2 of 2" in out, out
    print('PASS live-pass-progress')

    # 6b. Dedicated server / headless (task == 0, no window): still logs and updates progress.json step
    game, log = setup_game('live-pass-progress-server')
    res = run_host(
        game,
        log,
        early=True,
        extra_env={'KILN_SF_PROGRESS': '1', 'KILN_SF_PROGRESS_EVENTS': '1', 'KILN_SF_PROGRESS_NO_WINDOW': '1'},
    )
    out = res.stdout.decode(errors='replace')
    assert res.returncode == 0, f'server progress exit {res.returncode}\n{out}'
    assert '[fake kiln.progress] task 7 line:' not in out, out
    assert "step early-plugins label= detail=Preparing the game's files: Alpha Stacker, 1 of 2 (0/0)" in out, out
    assert "Preparing the game's files: Beta Tweaker, 2 of 2" in out, out
    print('PASS live-pass-progress-server')

    # 6c. PassTail streams [sf] log lines live during prepare AND exits cleanly when prepare faults (SEH)
    game, log = setup_game('pass-tail-live-and-fault')
    res = run_host(
        game,
        log,
        early=True,
        extra_env={
            'KILN_SF_PROGRESS': '1',
            'KILN_SF_PROGRESS_EVENTS': '1',
            'KILN_SF_PREPARE_LIVE_LOG': '1',
            'KILN_SF_PREPARE_FAULT': '1',
        },
    )
    out = res.stdout.decode(errors='replace')
    assert res.returncode == 0, f'pass-tail fault exit {res.returncode}\n{out}'
    calls = log.read_text().splitlines()
    assert 'set-pass-progress' in calls and 'clear-pass-progress' in calls, calls
    live_pos = out.find('live-pass-line-before-return')
    fail_pos = out.find("ShroudForge's startup preparation failed")
    assert live_pos >= 0 and fail_pos > live_pos, f'expected live [sf] line before failure summary\n{out}'
    print('PASS pass-tail-live-and-fault')

    if prepass_exe is not None:
        # 7. Real kiln-prepass.exe running under Wine: progress JSON, prepass.json, exit 0
        game, log = setup_game('real-prepass-exe-done')
        (game / 'enshrouded_server.exe').write_bytes(b'MZ-fake-server')
        call_env = dict(env, KILN_SF_TEST_LOG=wpath(log))
        res = subprocess.run(
            ['wine', str(prepass_exe), '--game', wpath(game), '--side', 'server',
             '--kiln-version', '0.2.0-dev.33.30', '--no-profile-gate'],
            env=call_env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=40,
        )
        out = res.stdout.decode(errors='replace')
        assert res.returncode == 0, f'real kiln-prepass exit {res.returncode}\n{out}'
        lines = [json.loads(l) for l in out.splitlines() if l.strip().startswith('{')]
        mods = [(l['modName'], l['current'], l['total']) for l in lines if l.get('type') == 'progress' and l.get('stage') == 'mod']
        assert mods == [('Alpha Stacker', 1, 2), ('Beta Tweaker', 2, 2)], lines
        result_lines = [l for l in lines if l.get('type') == 'result']
        assert result_lines and result_lines[-1]['status'] == 'done' and result_lines[-1]['applied'] is True, result_lines
        pre = json.loads((game / 'kiln/state/prepass.json').read_text())
        assert pre['status'] == 'done' and pre['applied'] is True and pre['kilnVersion'] == '0.2.0-dev.33.30', pre
        print('PASS real-prepass-exe-done')

        # 8. Real kiln-prepass.exe stops cooperatively on prepass.stop -> exit 11, status="stopped"
        game, log = setup_game('real-prepass-exe-cancel')
        (game / 'enshrouded_server.exe').write_bytes(b'MZ-fake-server')
        call_env = dict(env, KILN_SF_TEST_LOG=wpath(log), KILN_SF_PREPASS_WAIT_CANCEL='1')
        proc = subprocess.Popen(
            ['wine', str(prepass_exe), '--game', wpath(game), '--side', 'server',
             '--kiln-version', '0.2.0-dev.33.30', '--no-profile-gate'],
            env=call_env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
        )
        try:
            wait_for(game / 'kiln/state/prepass.json')
            (game / 'kiln/state/prepass.stop').write_text('stop\n')
            out_b, _ = proc.communicate(timeout=20)
        finally:
            if proc.poll() is None:
                proc.kill()
        out = out_b.decode(errors='replace')
        assert proc.returncode == 11, f'expected cancel exit 11, got {proc.returncode}\n{out}'
        pre = json.loads((game / 'kiln/state/prepass.json').read_text())
        assert pre['status'] == 'stopped', pre
        assert not (game / 'kiln/state/prepass.stop').exists()
        print('PASS real-prepass-exe-cancel')

        # 9. Review regression: --runtime-dir outside <game>/kiln/plugins/shroudforge is refused.
        outside = root / 'outside-runtime'
        outside.mkdir(parents=True)
        shutil.copyfile(build / 'runtime.dll', outside / 'shroudforge-runtime.dll')
        (outside / 'version.json').write_text(json.dumps({'version': '1.8.5'}))
        res = subprocess.run(
            ['wine', str(prepass_exe), '--game', wpath(game), '--side', 'server',
             '--runtime-dir', wpath(outside), '--no-profile-gate'],
            env=call_env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=30,
        )
        out = res.stdout.decode(errors='replace')
        assert res.returncode == 1 and '--runtime-dir' in out, f'expected refusal, rc={res.returncode}\n{out}'
        print('PASS real-prepass-exe-refuses-outside-runtime-dir')

        # 10. Review regression: DLL search order ignores game-folder proxy DLLs (version.dll / winmm.dll)
        #     even when shroudforge-runtime.dll imports them and cwd is the game folder.
        game_hijack, log_hijack = setup_game('real-prepass-exe-dll-hijack')
        (game_hijack / 'enshrouded_server.exe').write_bytes(b'MZ-fake-server')
        shutil.copyfile(build / 'runtime_imports.dll', game_hijack / 'kiln/plugins/shroudforge/shroudforge-runtime.dll')
        shutil.copyfile(build / 'proxy.dll', game_hijack / 'version.dll')
        shutil.copyfile(build / 'proxy.dll', game_hijack / 'winmm.dll')
        hijack_env = dict(env, KILN_SF_TEST_LOG=wpath(log_hijack))
        res = subprocess.run(
            ['wine', str(prepass_exe), '--game', wpath(game_hijack), '--side', 'server', '--no-profile-gate'],
            cwd=str(game_hijack),
            env=hijack_env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=40,
        )
        out = res.stdout.decode(errors='replace')
        assert res.returncode == 0, f'dll-hijack exit {res.returncode}\n{out}'
        calls = log_hijack.read_text().splitlines() if log_hijack.exists() else []
        assert not any('proxy' in c.lower() for c in calls), f'game-folder proxy DLL was loaded! calls={calls}'
        print('PASS real-prepass-exe-dll-search-order')

print('sf prepass wine: all checks passed')
