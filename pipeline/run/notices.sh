#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# THIRD-PARTY-NOTICES.txt, by tools/release/lib/notices.py: what the build's own lists say is in it (Cargo's, npm's, NuGet's), each with its
# licence. Without the network: the packages are those of the fetch steps.
# It does not know the release yet: @VERSION@ stands where its version goes. release-stage.sh puts it in and adds the licences that lie in
# the runtime. So this step runs again only when a list changes, not for every release.
. pipeline/run/runtime-env.sh
export KILN_RUST=linux CARGO_NET_OFFLINE=true npm_config_offline=true npm_config_ignore_scripts=true
crates "$PIPE_DEP"/fetch-{rust,eml,sfi,shroudlink,shroudforge,enshwick}-crates/crates.tar
unpack() { python3 "$src/pipeline/run/unpack.py" "$@"; }

# ShroudForge's fork, and the packages of its page in the game
sf=$src/third_party/shroudforge
unpack source "$sf" "$PIPE_DEP/fetch-shroudforge/source.tar"
unpack npm "$PIPE_DEP/fetch-shroudforge-npm/npm.tar"
unpack npm "$PIPE_DEP/fetch-vscode-npm/npm.tar"
(cd "$sf/modules/modloader/ui" && npm ci --offline --no-audit --no-fund)
(cd "$src/tools/vscode" && npm ci --offline --no-audit --no-fund)
python3 "$src/pipeline/run/bun-packages.py" install "$src/launcher" "$PIPE_DEP/fetch-launcher-bun/bun.tar"

# Enshwick's source. notices.py asks git for its commit: here it is the commit of the tar, which the fetch step looked at file by file
ew=$work/enshwick
unpack source "$ew" "$PIPE_DEP/fetch-enshwick/source.tar"
git init -q "$ew"
git get-tar-commit-id <"$PIPE_DEP/fetch-enshwick/source.tar" >"$ew/.git/HEAD"

# NuGet's packages as `dotnet restore` lays them out
export NUGET_PACKAGES=$work/packages
python3 -I - "$PIPE_DEP/fetch-check-nuget/nuget.tar" "$NUGET_PACKAGES" <<'PY'
import io, re, sys, tarfile, zipfile
with tarfile.open(sys.argv[1]) as t:
    for m in t:
        with zipfile.ZipFile(io.BytesIO(t.extractfile(m).read())) as z:
            spec = next(n for n in z.namelist() if n.endswith(".nuspec") and "/" not in n)
            text = z.read(spec).decode("utf-8-sig")
            name, version = (re.search(rf"<{x}>\s*([^<\s]+)\s*</{x}>", text)[1].lower() for x in ("id", "version"))
            wanted = [n for n in z.namelist() if "/" not in n or n in re.findall(r'<license type="file">([^<]+)</license>', text)]
            z.extractall(f"{sys.argv[2]}/{name}/{version.partition('+')[0]}", wanted)
PY
lists=()
for f in "$PIPE_DEP"/managed-runtime/notices/nuget/*/project.assets.json; do lists+=(--nuget-assets "$f"); done

# the standard texts for packages that name a licence and bring no file of it: this machine has none, and notices.py would only leave them out
mkdir "$work/texts"
tar --zstd -xf "$PIPE_DEP"/fetch-licence-texts/*.zst -C "$work/texts" usr/share/licenses/spdx
export KILN_SPDX_TEXTS=$work/texts/usr/share/licenses/spdx
[[ -s $KILN_SPDX_TEXTS/Apache-2.0.txt ]] || { echo "notices: the step fetch-licence-texts brought no Apache-2.0.txt" >&2; exit 1; }

dotnet=$work/dotnet python=$work/python
unzip -q "$PIPE_DEP"/fetch-dotnet-win/*.zip LICENSE.txt ThirdPartyNotices.txt -d "$dotnet"
unzip -q "$PIPE_DEP"/fetch-python-win/*.zip LICENSE.txt -d "$python"
python3 "$src/tools/release/lib/notices.py" --src "$src" --out "$PIPE_OUT/notices.txt" --version @VERSION@ --dotnet-root "$dotnet" \
  --python-root "$python" --enshwick-src "$ew" "${lists[@]}"
# a list that could not be read leaves its chapter out, and nobody would hear of it
for chapter in "Rust crates (the launcher" "Shroudlink server plugin" "ShroudForge runtime Rust" "ShroudForge embedded UI" "npm packages (the launcher" \
    "npm packages (the VS Code" "NuGet packages" "Vendored code" "Fonts" "Credited projects" "Kiln's interpreter" "GPL plugins" "Enshwick's loader" ".NET runtime" "Python (" "Installer"; do
  awk -v c="$chapter" 'index($0, c) == 1 { ok = 1 } END { exit !ok }' "$PIPE_OUT/notices.txt" || { echo "notices: the chapter '$chapter…' is missing (tools/release/lib/notices.py)" >&2; exit 1; }
done
