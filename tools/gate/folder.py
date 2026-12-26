# SPDX-License-Identifier: MIT
"""The source files a rule looks at: what is in the folder, not what git already knows."""
import multiprocessing
import os
import subprocess


def files(root, folders):
    """The files below these folders of root, sorted. In a git checkout the tracked ones and the new ones that .gitignore does not
    name: a file nobody has added yet is judged like the others. In an exported tree (no .git of its own) every file."""
    found = _git(root, folders)
    if found is None:
        found = []
        for folder in folders:
            for base, dirs, names in os.walk(os.path.join(root, folder)):
                dirs[:] = [d for d in dirs if d != '.git']
                found += [os.path.relpath(os.path.join(base, n), root).replace(os.sep, '/') for n in names]
    found = sorted({f for f in found if os.path.isfile(os.path.join(root, f))})
    if not found:  # a rule that looked at nothing has not passed
        raise FileNotFoundError('no file under %s of %s: is the root right?' % (', '.join(folders), root))
    return found


def each(work, items):
    """[work(x) for x in items], in several processes where that is worth it: the same results in the same order."""
    global _work
    cores = min(int(os.environ.get('PIPE_CORES') or os.cpu_count() or 1), 8)
    if cores < 2 or len(items) < 200 or 'fork' not in multiprocessing.get_all_start_methods():
        return [work(x) for x in items]
    _work = work  # a fork has it, and everything that was read so far, without being sent it
    with multiprocessing.get_context('fork').Pool(cores) as pool:
        return pool.map(_one, items, chunksize=16)


def _one(item):
    return _work(item)


def _git(root, folders):
    try:
        top = subprocess.run(['git', '-C', root, 'rev-parse', '--show-toplevel'], capture_output=True, text=True)
    except FileNotFoundError:
        return None
    if top.returncode or os.path.realpath(top.stdout.strip()) != os.path.realpath(root):
        return None  # no checkout, or a folder inside somebody else's
    out = subprocess.run(['git', '-C', root, 'ls-files', '-z', '-co', '--exclude-standard', '--', *folders], capture_output=True, check=True)
    return os.fsdecode(out.stdout).split('\0')[:-1]
