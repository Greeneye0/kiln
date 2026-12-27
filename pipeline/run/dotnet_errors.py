# SPDX-License-Identifier: MIT
"""What a red build says in its report, so that the status names the first error and not only "exit 1".

dotnet_errors.py MESSAGE [LOG] >$PIPE_REPORT      the errors that dotnet wrote into LOG, each once; without any: MESSAGE"""
import json
import os
import re
import sys

# FILE(12,5): error CS0103: text [project]      project : error NU1101: text [solution]      FILE(198,5): error : text
ERROR = re.compile(r"^\s*(.*?)(?:\((\d+)(?:,\d+)*\))?\s*: (?:fatal )?error ?([A-Z]+\d+)? ?: (.*?)(?: \[[^\[\]]*\])?\s*$")
MOST = 20


def errors(lines, root):
    out = {}
    for m in filter(None, map(ERROR.match, lines)):
        path, line, code, text = m.groups()
        text = f"{code}: {text}" if code else text
        here = path.startswith(root + "/")
        f = {"message": text if here or not path else f"{path}: {text}"}
        if here:
            f["file"], f["line"] = path[len(root) + 1:], int(line or 0)
        out[json.dumps(f)] = f
    return list(out.values())


def main():
    found = []
    if len(sys.argv) > 2:
        with open(sys.argv[2], encoding="utf-8", errors="replace") as f:
            found = errors(f, os.getcwd())
    found = found or [{"message": sys.argv[1]}]
    json.dump({"message": found[0]["message"], "findings": found[:MOST]}, sys.stdout, ensure_ascii=False)


if __name__ == "__main__":
    main()
