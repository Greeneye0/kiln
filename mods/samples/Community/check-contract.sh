#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# CI for one trusted SDK project. Reads the last public contract and never changes it.
set -euo pipefail
if [[ $# != 4 ]]; then
    echo "usage: check-contract.sh <trusted kiln executable> <baseline.contract.json> <project.csproj> <new absolute output directory>" >&2
    exit 2
fi
kiln=$1
baseline=$2
project=$3
out=$4
[[ "$kiln" == */* && -f "$kiln" && -x "$kiln" && -f "$baseline" && -f "$project" && "$out" == /* ]] || {
    echo "Provide the trusted local CLI, a saved reference, your project and a new absolute result path." >&2
    exit 2
}
# Keep MSBuild list delimiters out of the package destination.
[[ "$out" != *';'* && "$out" != *','* && "$out" != *'%'* ]] || { echo "Choose a simple package output path." >&2; exit 2; }
mkdir -- "$out"
dotnet build "$project" -c Release -v quiet --nologo -m:4 -t:KilnPack -p:KilnPackageOutputPath="$out"
shopt -s nullglob
packages=("$out"/*.kiln)
if [[ ${#packages[@]} != 1 ]]; then
    echo "Expected one provider package. Build a single project." >&2
    exit 2
fi
# Extract only what a consumer can import. Keep both the package and reference digests.
"$kiln" library --json add "${packages[0]}" --out "$out/current.contract.json" > "$out/identity.json"
# Keep the CLI exit status. A missing or changed shape fails the job, with a machine-readable report.
"$kiln" library --json diff "$baseline" "$out/current.contract.json" | tee "$out/changes.json"
