# SPDX-License-Identifier: MIT
"""Exercise kiln new with its own template hive inside the extracted examples."""

import hashlib
import json
from pathlib import Path
import runpy
import subprocess
import sys
import xml.etree.ElementTree as ET


def scaffold(cli, feed, version):
    # local-authoring.sh supplies a fresh HOME, package cache and project root.
    # Keep the generated project under the examples' offline build settings.
    root = Path.cwd() / "CLI rehearsal"
    root.mkdir()

    def new(*args):
        result = subprocess.run([cli, "new", "--json", "--hive", root / "hive", *args],
                                cwd=root, text=True, stdout=subprocess.PIPE, check=True)
        return json.loads(result.stdout)

    template, = (entry for entry in new("--list") if entry["id"] == "kiln-library")
    assert template["language"] == "C#" and template["kind"] == "code"
    assert {"feed", "modId"} <= {opt["name"] for opt in template["options"]}
    folder = root / "Quote provider"
    owner = "workshop-market"
    created = new("library", "WorkshopPack", "--dir", folder, "--feed", feed, "--set", f"modId={owner}")
    assert created["ok"] and created["template"] == template["id"]
    project = folder / "WorkshopPack.csproj"
    assert Path(created["project"]) == project
    assert ET.parse(project).getroot().get("Sdk") == f"Kiln.Sdk/{version}"
    sources = ET.parse(folder / "nuget.config")
    source = sources.find("./packageSources/add[@key='kiln-local']")
    assert Path(source.get("value")).samefile(feed)
    assert sources.find("./packageSourceMapping/packageSource[@key='kiln-local']/package[@pattern='Kiln.*']") is not None

    packages = root / "Reviewed packages"
    subprocess.run(["dotnet", "build", project, "-c", "Release", "-t:KilnPack", "-m:2", "--nologo",
                    "-v", "quiet", "--source", feed, f"-p:KilnPackageOutputPath={packages}"],
                   cwd=folder, check=True)
    archive, = packages.glob("*.kiln")
    manifest = json.loads((folder / "kiln.mod.json").read_bytes())
    assert manifest["id"] == owner and manifest["entryAssembly"] == "WorkshopPack.dll"
    assert not manifest.get("native") and not manifest.get("advanced")
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    fixture = Path(__file__).with_name("local-selections.py")
    helpers = runpy.run_path(str(fixture), init_globals={"TOOLS": cli.parent, "OUT": root})
    pin = root / "reference.json"
    added = helpers["kiln"]("add", archive, "--out", pin, "--sha256", digest)
    assert added["owner"] == owner
    assert pin.read_bytes() == (folder / "obj/Release/net10.0" / f"{owner}.contract.json").read_bytes()
    lock = packages / "libraries.lock.json"
    row = dict(id=owner, version=manifest["version"], label=owner, origin="file", path=archive.name, sha256=digest)
    lock.write_text(json.dumps(dict(format=1, mode="server", sources=[row])), encoding="utf8")
    helpers["exercise"](lock, "scaffold")
    print("PASS kiln new library with a fresh hive, custom ID, generated API pin and checked provider profile")


if __name__ == "__main__":
    scaffold(Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3])
