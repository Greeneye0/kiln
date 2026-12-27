#!/usr/bin/env bash
# A person's first project: made from the release's packed template, built against its packed SDK, from the local feed alone, with a package
# cache, a dotnet home and a template hive of its own.
# usage: check-template.sh mod | library | boot
#   mod      dotnet new kiln-mod
#   library  dotnet new kiln-library and its .kiln package; the example projects in sdk/ are the ones of these sources
#   boot     a mod with <KilnBoot>true</KilnBoot> and an OnBoot that reads its settings
set -euo pipefail
source pipeline/run/runtime-version.sh
sdk_release
sdk=$PIPE_IN/release/sdk d=$TMPDIR/template
mkdir "$d"
export NUGET_PACKAGES=$d/packages DOTNET_CLI_HOME=$d/home DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
new() { (cd "$d" && dotnet new "$1" -n "$2" --feed "$sdk" --debug:custom-hive "$d/hive"); }
manifest() { # project folder: the kiln.mod.json of its build
  local m
  m=$(find "$d/$1" -path '*/bin/*' -name kiln.mod.json | head -1)
  [[ -n $m ]] || { echo "no kiln.mod.json in the build output of $1" >&2; return 1; }
  echo "$m"
}
dotnet new install "$sdk/Kiln.Templates.$sdk_version.nupkg" --debug:custom-hive "$d/hive"
case $1 in
  mod)
    new kiln-mod CheckMod
    # the new project names this release's Kiln.Sdk, so it restores this release's packages and no cached older ones
    grep -q "Sdk=\"Kiln.Sdk/$sdk_version\"" "$d/CheckMod/CheckMod.csproj" || { echo "CheckMod.csproj does not name Kiln.Sdk/$sdk_version"; exit 1; }
    (cd "$d/CheckMod" && dotnet build -c Release -nologo -v q)
    m=$(manifest CheckMod)
    echo "built: ${m#"$d"/}"; cat "$m" ;;
  library)
    new kiln-library CheckLibrary
    grep -Fq "Sdk=\"Kiln.Sdk/$sdk_version\"" "$d/CheckLibrary/CheckLibrary.csproj" || { echo "CheckLibrary.csproj does not name Kiln.Sdk/$sdk_version"; exit 1; }
    (cd "$d/CheckLibrary" && dotnet build -c Release -nologo -v q -t:KilnPack -p:KilnPackageOutputPath="$d/packs")
    for f in packs/check-library-0.1.0.kiln CheckLibrary/obj/Release/net10.0/check-library.{contract.json,api.md}; do
      [[ -s $d/$f ]] || { echo "the library's build made no $f"; exit 1; }
    done
    python3 -I mods/samples/Community/Local/export.py "$sdk/Kiln.Sdk.$sdk_version.nupkg" "$d/examples.zip"
    cmp "$d/examples.zip" "$sdk/kiln-library-examples-$version.zip" ;;
  boot)
    # It builds only when the packed analyzers see KilnBoot (else KILN034, an error) and allow the settings read in boot code (KILN035, a
    # warning, made an error here); its kiln.mod.json says "boot": true.
    p=$d/BootCheck
    new kiln-mod BootCheck
    [[ -f $p/BootCheck.csproj && -f $p/BootCheckMod.cs && ! -e $p/kiln.mod.json ]] \
      || { echo "dotnet new kiln-mod -n BootCheck: not the expected project (BootCheck.csproj, BootCheckMod.cs, no kiln.mod.json)"; exit 1; }
    python3 -I - "$p" <<'PY'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
proj = p / "BootCheck.csproj"
text = proj.read_text(encoding="utf-8")
if text.count("</PropertyGroup>") < 1:
    sys.exit("BootCheck.csproj has no PropertyGroup")
text = text.replace("</PropertyGroup>", "  <KilnBoot>true</KilnBoot>\n    <WarningsAsErrors>$(WarningsAsErrors);KILN035</WarningsAsErrors>\n  </PropertyGroup>", 1)
proj.write_text(text, encoding="utf-8")
mod = p / "BootCheckMod.cs"
text = mod.read_text(encoding="utf-8")
anchor = "    public override void OnLoad()"
if anchor not in text:
    sys.exit("BootCheckMod.cs has no OnLoad override to put OnBoot before")
text = text.replace(anchor, "    public override void OnBoot(BootContext boot)\n    {\n"
                    "        if (!Config.Register<BootCheckSettings>().Value.Enabled) return;\n    }\n\n" + anchor, 1)
text += "\npublic sealed class BootCheckSettings\n{\n    public bool Enabled { get; set; } = true;\n}\n"
mod.write_text(text, encoding="utf-8")
PY
    (cd "$p" && dotnet build -c Release -nologo -v q) || { echo "the boot mod (KilnBoot, OnBoot) did not build against the packed SDK"; exit 1; }
    m=$(manifest BootCheck)
    python3 -I -c 'import json,sys; m=json.load(open(sys.argv[1])); sys.exit(0 if m.get("boot") is True else "kiln.mod.json of the KilnBoot mod has no \"boot\": true")' "$m" \
      || { cat "$m"; exit 1; }
    echo "built (KilnBoot): ${m#"$d"/}" ;;
  *) echo "check-template.sh mod | library | boot"; exit 1 ;;
esac
