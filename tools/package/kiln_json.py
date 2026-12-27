#!/usr/bin/env python3
"""A server's kiln/kiln.json as tools/deploy-server.sh reads and changes it.

  kiln_json.py policy <kiln.json> <given policy or "">  prints the policy the server runs with: the one given, else the
                                                       "server" section's, else the top level's (verified-only there
                                                       counts as ask), else ask; "unreadable" when the file is not JSON
  kiln_json.py set <kiln.json> <key> <value>           changes one setting and keeps the rest: key policy (the "server"
                                                       section's when the value is verified-only or the section has one)
                                                       or cooked
kiln.json may have comments and trailing commas, as Kiln reads it; a changed file is written as plain JSON.
"""
import json
import os
import re
import sys

_QUOTED = r'"(?:\\.|[^"\\])*"'


def _jsonc(text):
    """kiln.json as Kiln reads it (native/core common.h jsonc_to_json): // and /* */ comments and trailing commas
    outside strings are dropped; text inside strings stays as it is."""
    text = re.sub(f"({_QUOTED})|//[^\\r\\n]*|/\\*[\\s\\S]*?\\*/", lambda m: m[1] if m[1] else " ", text)
    text = re.sub(f"({_QUOTED})|,(\\s*[}}\\]])", lambda m: m[1] if m[1] else m[2], text)
    return json.loads(text)


def read(path):
    """The file's settings; {} when there is no file, None when it cannot be read or is not a JSON object."""
    try:
        with open(path, encoding="utf-8-sig") as f:
            cfg = _jsonc(f.read())
    except FileNotFoundError:
        return {}
    except (OSError, ValueError):
        return None
    return cfg if isinstance(cfg, dict) else None


def effective_policy(path, given):
    cfg = read(path)
    if cfg is None:
        return "unreadable"
    if given:
        return given
    top = cfg.get("policy") or "ask"
    if top == "verified-only":
        top = "ask"
    server = cfg.get("server")
    if isinstance(server, dict) and isinstance(server.get("policy"), str):
        return server["policy"]
    return top


def set_key(path, key, value):
    cfg = read(path)
    if cfg is None:
        raise SystemExit(f"deploy: {path} cannot be read as JSON; {key} not changed")
    if key == "policy":
        server = cfg.get("server")
        if value == "verified-only" or (isinstance(server, dict) and "policy" in server):
            if not isinstance(server, dict):
                server = cfg["server"] = {}
            server["policy"] = value
        else:
            cfg["policy"] = value
    else:
        cfg[key] = value
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(cfg, f, indent=2)
        f.write("\n")
    os.replace(tmp, path)  # a failed write leaves the old file whole


def main(argv):
    if len(argv) == 3 and argv[0] == "policy":
        print(effective_policy(argv[1], argv[2]))
    elif len(argv) == 4 and argv[0] == "set" and argv[2] in ("policy", "cooked"):
        set_key(argv[1], argv[2], argv[3])
    else:
        raise SystemExit(__doc__)


if __name__ == "__main__":
    main(sys.argv[1:])
