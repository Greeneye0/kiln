# SPDX-License-Identifier: MIT
"""Pack consumers from the published JSON imports and C# examples, using only the offline SDK."""

import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
import zipfile


def consumer(name, side, providers, sdk):
    root = Path(name)
    root.mkdir()
    project = ET.Element("Project", Sdk=f"Kiln.Sdk/{sdk}")
    props = ET.SubElement(project, "PropertyGroup")
    ET.SubElement(props, "KilnModId").text = name.lower()
    ET.SubElement(props, "KilnSide").text = side
    ET.SubElement(props, "Version").text = "1.0.0"
    ET.SubElement(props, "NoWarn").text = "$(NoWarn);KILNX036"
    items = ET.SubElement(project, "ItemGroup")
    uses, statements, dependencies = [], [], {}
    for folder in providers:
        manifest = json.loads(Path(folder, "kiln.mod.json").read_bytes())
        owner = manifest["id"]
        dependencies[owner] = "=" + manifest["version"]
        filename = f"{owner}.contract.json"
        shutil.copyfile(Path(folder, "obj/Release/net10.0", filename), root / filename)
        ET.SubElement(items, "KilnLibraryReference", Include=filename)
        basename = "market-prices" if folder == "MarketPrices" else owner
        published = Path(__file__).resolve().parents[3] / "docs/kiln/modding/libraries" / f"{basename}.api.md"
        assert published.read_bytes() == Path(folder, "obj/Release/net10.0", f"{owner}.api.md").read_bytes(), published
        page = published.read_text(encoding="utf-8")
        imports = [json.loads(row) for row in re.findall(r"```json\n(.*?)\n```", page, re.S)]
        examples = re.findall(r"```csharp\n(.*?)\n```", page, re.S)
        assert len(examples) == len(imports) == len(manifest["libraries"]["provides"]) > 0, published
        uses.extend(imports)
        statements.extend("{ " + line + " }" for line in examples)
    ET.ElementTree(project).write(root / f"{name}.csproj", encoding="utf-8")
    metadata = dict(id=name.lower(), version="1.0.0", gate=1, apiVersion="0.2.64" if any(row["kind"] == "gameFunction" for row in uses) else "0.2.63", side=side,
                    entryAssembly=name + ".dll", dependencies=dependencies,
                    libraries=dict(format=1, binding=1, uses=uses))
    (root / "kiln.mod.json").write_text(json.dumps(metadata), encoding="utf-8")
    (root / "PageMod.cs").write_text(
        "using Kiln;\npublic sealed class PageMod : Mod { public override void OnLoad() {\n"
        + "\n".join(statements) + "\n} }\n", encoding="utf-8")
    dest = root.resolve() / "packed"
    subprocess.run(["dotnet", "build", f"{name}.csproj", "-c", "Release", "-t:KilnPack",
                    "-m:2", "-nologo", "-v", "quiet", f"-p:KilnPackageOutputPath={dest}"],
                   check=True, cwd=root)
    with zipfile.ZipFile(dest / f"{name.lower()}-1.0.0.kiln") as package:
        assert json.loads(package.read("kiln.mod.json"))["libraries"]["uses"] == uses
        assert [path for path in package.namelist() if path.lower().endswith(".dll")] == [name + ".dll"]
    print(f"PASS {name} built {len(uses)} documented imports from {len(providers)} public API pages")


if __name__ == "__main__":
    # One side per consumer. Only one version of Market may be selected.
    consumer("ServerPages", "server", ["Barometer", "Market", "Mint", "Skytime", "Travel", "Weatherlog", "Wick", "Orchard"], sys.argv[1])
    consumer("PricePages", "server", ["MarketPrices"], sys.argv[1])
    consumer("ClientPages", "client", ["Clockbook"], sys.argv[1])
