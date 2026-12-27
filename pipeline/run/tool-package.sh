#!/usr/bin/env bash
# Lays a .NET tool's package out as `dotnet tool install --tool-path` does, without a network: tool-package.sh PACKAGE.nupkg DIR
# DIR/<command> starts it, DIR/.store/<id>/<version>/<id>/<version> has the files of the package.
set -euo pipefail
python3 -I - "$1" "$2" <<'PY'
import os, re, sys, zipfile
package, folder = sys.argv[1], os.path.abspath(sys.argv[2])
with zipfile.ZipFile(package) as z:
    names = z.namelist()
    nuspec = z.read(next(n for n in names if re.fullmatch(r"[^/]+\.nuspec", n))).decode("utf-8-sig")
    tool, version = (re.search(f"<{k}>([^<]+)</{k}>", nuspec)[1] for k in ("id", "version"))
    store = os.path.join(folder, ".store", tool.lower(), version, tool.lower(), version)
    z.extractall(store)
    settings = sorted(n for n in names if n.endswith("/DotnetToolSettings.xml"))[-1]
    command = re.search(r"<Command\b[^>]*>", z.read(settings).decode("utf-8-sig"))[0]
name, entry = (re.search(f'{k}="([^"]+)"', command)[1] for k in ("Name", "EntryPoint"))
start = os.path.join(folder, name)
with open(start, "w", encoding="utf-8") as f:
    f.write(f'#!/bin/sh\nexec dotnet "{store}/{os.path.dirname(settings)}/{entry}" "$@"\n')
os.chmod(start, 0o755)
print(f"{tool} {version}: {start}")
PY
