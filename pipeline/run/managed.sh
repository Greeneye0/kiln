#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The managed part of the runtime: host, services, Kiln.Game with its variant per game build, the Hello sample and Kiln.Admin.
# As in tools/package/stage.sh: one solution, then the variants.
. pipeline/run/runtime-env.sh
. pipeline/run/dotnet-env.sh
# As in managed-check.sh: the packages of the one list, unpacked for this build alone, and no assembly says where it was built. The
# names are those of the native code.
export NUGET_PACKAGES=$work/packages PathMap=${PathMap:-$src/=/kiln/,$KILN_OUT/=/build/work/out/}
python3 "$src/pipeline/run/unpack.py" nuget "$work/nuget" "$PIPE_DEP/fetch-check-nuget/nuget.tar"
python3 -I "$src/tools/package/one_solution.py" runtime \
  --to "$KILN_OUT/host" "$src/managed/Kiln.Host/Kiln.Host.csproj" "$src"/managed/services/*/*.csproj "$src/managed/Kiln.Game/Kiln.Game.csproj" \
  --to "$KILN_OUT/mods/hello" "$src/mods/samples/Hello/Hello.csproj" \
  --to "$KILN_OUT/mods/kiln-admin" "$src/mods/Kiln.Admin/Kiln.Admin.csproj"
"$src/tools/typegen/build-game.sh" "$KILN_OUT/host"
# which packages went into it, for THIRD-PARTY-NOTICES.txt (tools/release/lib/notices.py --nuget-assets). Not where a later dotnet build of a
# lab's mods would take them for its own
while IFS= read -r list; do
  install -D -m 644 "$list" "$KILN_OUT/notices/nuget/$(basename "$(dirname "$list")")/project.assets.json"
done < <(find "$KILN_OUT/dotnet/obj" -name project.assets.json -not -path '*Tests*')
[[ -s $KILN_OUT/notices/nuget/Kiln.Host/project.assets.json ]] || { echo "managed: no list of the packages of Kiln.Host in $KILN_OUT/dotnet/obj: the notices would miss their licences" >&2; exit 1; }
keep host mods notices
