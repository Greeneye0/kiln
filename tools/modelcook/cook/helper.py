# SPDX-License-Identifier: MIT
"""One helper of a cook that makes several models side by side. pool.py starts it as `python [-I] helper.py`, the same way on every system; it reads its
work from stdin and writes what it made to stdout, as pickles, and it ends when the cook closes its end or is gone. It only works for the cook that started it:
never run it on what another program sends."""
import os
import pickle
import queue
import signal
import sys
import threading


def main():
    # the two pipes are this file's alone: what anything else prints goes to stderr, and nothing else reads stdin
    inp = os.fdopen(os.dup(0), "rb")
    out = os.fdopen(os.dup(1), "wb")
    null = os.open(os.devnull, os.O_RDONLY)
    os.dup2(null, 0)
    os.close(null)
    os.dup2(2, 1)
    signal.signal(signal.SIGINT, signal.SIG_IGN)  # Ctrl+C is the cook's: it ends its helpers
    if hasattr(os, "nice") and os.environ.get("KILN_COOK_PLAY") != "1":
        os.nice(19)  # lowest Unix priority so the person at this machine comes first (Windows: below normal)
    try:
        if os.environ.get("KILN_SERVER_COOK") != "1":
            with open("/proc/self/oom_score_adj", "w", encoding="ascii") as f:
                f.write("800")  # a Linux out of memory ends this helper, whose work the cook then does, and not the game or the server beside it
    except OSError:
        pass
    # the cook's own: -I, and a Python with a ._pth, add nothing of it by themselves
    sys.path[:] = pickle.load(inp)
    if os.environ.get("KILN_SERVER_COOK") == "1":
        from cook import cookpaths  # noqa: F401  install the same file checks before reading any clip source
    from cook import pool, steps  # noqa: F401  (all of the cook, before a thread waits on a pipe)

    messages = queue.Queue()

    def read():
        try:
            while True:
                messages.put(pickle.load(inp))
        except BaseException:  # the cook closed the pipe or is gone: there is nobody to work for, whatever is being made
            os._exit(0)

    first = pickle.load(inp)  # the game, before the thread: nothing is imported while a thread waits on a pipe (Windows)
    messages.put(first)
    threading.Thread(target=read, daemon=True).start()
    pool.serve(messages.get, out)


if __name__ == "__main__":
    main()
