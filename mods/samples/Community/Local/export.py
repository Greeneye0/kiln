#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Export editable source projects for one packed MDK. Include no executable or build output."""

import argparse
from pathlib import Path
import re
import xml.etree.ElementTree as ET
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
PROJECTS = """Almanac Barometer CampLights Chime CiderPress Clockbook Cloudwatch Dungeon
              Fertilizer FirstQuote FrostGuard Guild Harvester Ledger Loyalty Market
              MarketPrices Mint MintShop Orchard QuoteReminder Rates Shop Skytime Tally
              Timetable Travel Weatherlog Wick""".split()


def project(name, version, files):
    folder = HERE / name
    root = ET.parse(folder / f"{name}.csproj").getroot()
    root.set("Sdk", f"Kiln.Sdk/{version}")
    for item in root.findall("Import"):
        if item.get("Project") not in ("../../../../../managed/Kiln.Sdk/Sdk/Sdk.props",
                                        "../../../../../managed/Kiln.Sdk/Sdk/Sdk.targets"):
            raise ValueError(f"Review the new import in {name}")
        root.remove(item)
    source = folder / f"{name}Mod.cs"
    for group in root.findall("ItemGroup"):
        for link in group.findall("Compile"):
            if link.get("Include") != f"../../{name}/*.cs":
                raise ValueError(f"Review the new source link in {name}")
            source = HERE.parent / name / source.name
            group.remove(link)
        for reference in group.findall("KilnLibraryReference"):
            path = Path(reference.attrib["Include"])
            parent = path.parent.as_posix()
            if parent == "../../contracts" and path.name.endswith(".contract.json"):
                source_contract = HERE.parent / "contracts" / path.name
            elif parent == "../contracts" and path.name.endswith(".contract.json"):
                source_contract = HERE / "contracts" / path.name
            else:
                raise ValueError(f"Review the new contract reference in {name}")
            reference.set("Include", f"contracts/{path.name}")
            files[f"{name}/contracts/{path.name}"] = source_contract.read_bytes()
        if not len(group):
            root.remove(group)
    ET.indent(root)
    files[f"{name}/{name}.csproj"] = ET.tostring(root, encoding="utf-8") + b"\n"
    files[f"{name}/{source.name}"] = source.read_bytes()
    files[f"{name}/kiln.mod.json"] = (folder / "kiln.mod.json").read_bytes()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sdk", type=Path, help="Kiln.Sdk.<version>.nupkg from the same MDK")
    parser.add_argument("output", type=Path, help="new source archive")
    args = parser.parse_args()
    with ZipFile(args.sdk) as package:
        spec = ET.fromstring(package.read("Kiln.Sdk.nuspec")).find("{*}metadata")
        version = spec.findtext("{*}version", "")
        if spec.findtext("{*}id") != "Kiln.Sdk" or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[\w.-]+)?", version):
            parser.error("Choose a Kiln.Sdk package with a versioned manifest")
    if not args.sdk.with_name(f"Kiln.Api.{version}.nupkg").is_file():
        parser.error("Keep the matching Kiln.Api package beside Kiln.Sdk")
    files = {
        "LICENSE": (ROOT / "LICENSE").read_bytes(),
        "README.md": (HERE / "AUTHORING.md").read_text(encoding="utf8").replace("KILN_SDK_VERSION", version).encode(),
        "selection.py": (HERE / "selection.py").read_bytes(),
        # Some .NET SDKs ship the core targeting pack separately from ASP.NET.
        # No example references a web framework. Do not ask the two-package
        # offline feed to supply unused transitive framework targeting packs.
        "Directory.Build.props": b"""<Project>
  <PropertyGroup>
    <DisableTransitiveFrameworkReferenceDownloads>true</DisableTransitiveFrameworkReferenceDownloads>
  </PropertyGroup>
</Project>
""",
        "nuget.config": b"""<configuration>
  <packageSources>
    <clear />
    <add key="kiln-local" value="../sdk" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="kiln-local"><package pattern="Kiln.*" /></packageSource>
  </packageSourceMapping>
</configuration>
""",
    }
    for name in PROJECTS:
        project(name, version, files)
    for name in ("Amber/kiln.mod.json", "Amber/registries/currencies.json", "MarketPrices/registries/prices.json",
                 "Skytime/gameFunctions.json", "Barometer/gameFunctions.json"):
        files[name] = (HERE / name).read_bytes()
    with ZipFile(args.output, "x") as archive:
        for path, data in sorted(files.items()):
            entry = ZipInfo(f"examples/{path}")
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data, compress_type=ZIP_DEFLATED)
    print(f"Exported {len(PROJECTS)} editable C# projects and one data pack for Kiln.Sdk {version}")


if __name__ == "__main__":
    main()
