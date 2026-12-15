# Engine profiles

Per-build engine profiles of ShroudForge. Each file is the profile of one exact executable; kiln.engine
(`native/services/engine/`, docs/kiln/services/engine.md) selects one only when the running exe matches it exactly.
Since 0.2.0-dev.32.15 these JSON files ship verbatim in each side's runtime data component, at
`kiln/sigdb/engine/<side>/`. The service reads them at startup, validates their schema/layouts and cheap static PE
witnesses, and holds with a reason on any failed or ambiguous check. There is no compiled fallback;
`profiles.g.h` is retained only as the host tests' generated oracle. Packaging also overlays these same files in the
bundled SF runtime's existing `profiles/enshrouded/<side>/` catalog, so a new build needs no SF fork commit.

Licence: MIT, Copyright (c) 2026 bonsaibauer (`licenses/ShroudForge-LICENSE.txt`, `CREDITS.md`). Source: ShroudForge
`modules/game-runtime/profiles/enshrouded/<side>/<build>.json` at upstream `bonsaibauer/shroudforge` 38ef448d (1.8.0);
byte-identical in the 1.7.9 fork pin d8a394bc. Kiln's own ports (below) are the same format, made from such a file.

| File | sha256 of the file | Exe | Exe sha256 | TimeDateStamp | SizeOfImage | Origin |
|---|---|---|---|---|---|---|
| `client/26430625.json` | e6d2afca2636e7ea89f9a3548c1c93ccb97cac78b5cd234522e2c4546bc9ddf7 | enshrouded.exe | 5d9ef2f1…0c77 | 1793791052 | 44298240 | ShroudForge, copied verbatim |
| `server/26430253.json` | 08a4a910b7e26e8a1d4cfd1b7ff5a8b76f4a72914eeeee3bd6e0f8707b6c87f0 | enshrouded_server.exe | f0d824be…aeb2 | 1793791038 | 31318016 | ShroudForge, copied verbatim |
| `client/27054636.json` | 27edd1f129217cc14d5c3ae2e589c0a1c3165062e2f0cdefe1b9e02814a919d8 | enshrouded.exe | 9dc2f50d…253c | 1796113525 | 44539904 | Kiln's static port of `client/26430625.json` (2026-12-01) |
| `client/27063612.json` | 90ea8aee293f36fa24f5810d0ac84fedaed81d7de54cdc209cbcb286fe68bfc8 | enshrouded.exe | 20f1d447…6e9d | 1796136902 | 44548096 | Kiln's static port of `client/27054636.json` (2026-12-01) |
| `server/27054986.json` | c8f720079a25d9c4ffc21e56ac7263c79e4d9653191e066a7b28bfbc7f877547 | enshrouded_server.exe | d6037fd6…3605 | 1796113531 | 31444992 | Kiln's static port of `server/26430253.json` (2026-12-01) |
| `server/27094742.json` | d1d9b389c105912c0217bc249a94c19194d53eb428ba9ce9c55c57f2a16e82d9 | enshrouded_server.exe | 3eda8e4e…d956 | 1796228137 | 31440896 | Kiln's static port of `server/27054986.json` (2026-12-03) |
| `client/27093864.json` | 6fdac2c91673b9bde2ed7822bed85e8b137846b8169d5b4bd01cc3ad05377e34 | enshrouded.exe | 12360f80…bc33 | 1796228141 | 44544000 | Kiln's static port of `client/27063612.json` (2026-12-03) |
| `server/27235125.json` | 24e49a88a24a77e87bb090f48ee0b87cfe1cc38b68b4e4895e49f31a46e93915 | enshrouded_server.exe | 41bef056…5ea3 | 1796740909 | 31444992 | Kiln's static port of `server/27094742.json` (2026-12-09) |
| `client/27410447.json` | 02a44c995892d9e7c5e2da40baa7062701ab313705c325345568566b85de9d97 | enshrouded.exe | 189a2b13…8478 | 1797334255 | 44310528 | Kiln's static port of `client/27234833.json` (2026-12-15) |
| `server/27410843.json` | 7b08ab2ee34be42cd26728b21b67a51e192632d185ee685ce533c373328fc64d | enshrouded_server.exe | 8fbc801b…a427 | 1797334266 | 31444992 | Kiln's static port of `server/27235125.json` (2026-12-15) |

One section is Kiln's own, not ShroudForge's: `engineCalls`, the reviewed engine calls of that exact build. It is added
only by the change that brings the service calling it, and the rest of the file stays verbatim (format and review
checklist: `docs/kiln/services/engine-call-recipes.md`). No profile has one yet. Adding one changes the file's sha256:
update the table above (`profiles.g.h` names the new one); everything outside the section is still ShroudForge's text.

Apart from `engineCalls`, do not edit a profile by hand; copy a new one from ShroudForge, or port one (below), then:

```sh
python3 -I tools/engine/generate.py                     # native/services/engine/profiles.g.h (--check: drift)
python3 -I tools/engine/test_generate.py                # ShroudForge's rules
python3 -I tools/engine/validate.py <profile> <a read-only COPY of that exe>   # never the installed game, never run
```

Static validation (2026-11-15, read-only copies of the two exes): 23/23 checks pass for the client profile, 22/22 for the
server profile (sha256, PE TimeDateStamp and SizeOfImage, file name, the change tracker's 33 guard bytes at its RVA, every
code RVA a `.pdata` function start in `.text`, the thread registry lock/rows/count in `.data`, owner vtables in `.rdata`
pointing into `.text`, the "GameServer" and "KfcResourceContent" thread names present). Since 2026-12-01 validate.py also
reads the named-service, program-table, execution-mode and spawn-source fields from code and the named-service contract
from the image's data; all three files pass on their exact executables.

## Kiln's ports

A game update before ShroudForge publishes the new build's profile: `tools/engine/port.py` ports the last profile of the
same side, statically (docs/kiln/services/engine.md, "A new game build: porting a profile"). ShroudForge's own static
rebase proves the addresses and the unchanged layouts; port.py completes the fields whose consumer code changed. The old
profile is copied whole: only the image identity and the re-derived values differ, provenance and flags stay its own, as
ShroudForge's own ports keep them. Packaging ships the same canonical file to the bundled ShroudForge catalog;
before 0.2.0-dev.32.15 this required committing it to the fork's
`modules/game-runtime/profiles/enshrouded/<side>/<build>.json` as well (historical fork evidence is recorded below). When ShroudForge publishes its own profile for the build,
compare the two leaf by leaf and take ShroudForge's.

- `server/27054986.json` (dedicated server, game update 2026-12-01): from `server/26430253.json`. 26 build values
  changed: the world's program table entries grew by 8 bytes (`serviceLayout.systemStride` 7976 -> 7984, the four
  binding offsets inside an entry +8, `systemCountOffset`, `executionEntityManagerOffset` and `executionModeOffset`
  +0x1c00), the building query context's source entity list moved by 8 (`sourceEntityIdsOffset` 2096 -> 2104), the
  GameSettings contract's four addresses and 13 other function, data and vtable addresses. Profile fork commit 03dd54ff;
  release pin 3075807a adds only the review correction to its evidence page's direct-callee count (eight, including the
  logging and library helpers). Branch kiln-dev32.4 on kiln-dev32.1 6df0a6ec, evidence
  `docs/evidence/runtime/2026-12-01-port-server-27054986.en.md` there. Statically checked; the three attribute-program
  interpreters are code-identical apart from relocated references, so the attribute model stays.
  Lab 2026-12-01 (two runs each on 27054986 and 26430253, Kiln tree 6ab60210, the bundled ShroudForge runtime 6df0a6ec
  with this profile, the gate's 11 self tests, a read-only ShroudForge probe mod): kiln.engine selects the profile;
  loaded resources and their writes, voxel grid tasks, ECS reads and writes and the GameSettings named service are on;
  ShroudForge's native runtime initializes with this profile (its discovery: "a normal profile already exactly matches",
  no beta profile) and the probe reads ecs::GameSettings through runtime.services and 97 Health entities through
  runtime.ecs; the self tests give what they give on 26430253.
- `client/27054636.json` (game client, game update 2026-12-01, the same game build as server 27054986): from
  `client/26430625.json`. 31 build values changed: as on the server, the program table entries grew by 8 bytes (the
  four binding offsets +8, `systemStride` 7976 -> 7984, `systemCountOffset`, `executionEntityManagerOffset` and
  `executionModeOffset` +0x1c00) and `sourceEntityIdsOffset` 2096 -> 2104; client only, the client object grew after
  its Scene pointer (`controllerPointerOffset` 217760 -> 219360, `clientSceneOwnerOffset` stays 1584), the main owner
  before its active context (`mainActiveContextOffset` 4707552 -> 4721392) and the world context before its ItemRegistry
  service (`contextItemRegistryOffset` 15904 -> 15984); the GameSettings contract's four addresses and 15 other
  function, data and vtable addresses. port.py needed three rules more for this client (the Scene query, the client's
  Scene, the ItemRegistry store) and the tuple rule's stack-slot exclusion. validate.py passes on the exact exe (96
  checks; 22 of 29 `ecsReadLayout` fields read from code); the three attribute-program interpreters are the same code
  but for relocations. Profile fork commit 59d12b5e on branch kiln-dev32.4-client (from kiln-dev32.4 3075807a, local,
  not pushed), evidence `docs/evidence/runtime/2026-12-01-port-client-27054636.en.md` there. Static only: Kiln has no
  client lab, so neither kiln.engine nor ShroudForge's runtime has selected this profile in a running client yet.
- `client/27063612.json` (game client hotfix 27063612, the same day): from `client/27054636.json`. No layout value
  changed; 18 addresses moved (5 of the change tracker and thread registry, 4 owner vtables/root, 3 resource and thread
  callbacks, the GameSettings contract's metadata, registry slot and descriptor, 3 system-dependency functions); its
  system function stays 0x2d2ed0. ShroudForge's rebase proved 153 fields, port.py completed the other 6 (none changed)
  with no new rule. validate.py passes on the exact exe (96 checks); the 27054636 profile fails 19 of them there.
  Profile fork commit 61a62f98 on branch kiln-dev32.6-client-27063612 (from 59d12b5e, local, not pushed), evidence
  `docs/evidence/runtime/2026-12-01-port-client-27063612.en.md` there. Static only, as for 27054636.
- `server/27094742.json` (dedicated server hotfix 27094742, 2026-12-03): from `server/27054986.json`. No layout value
  changed; 13 addresses moved (the change tracker, 4 resource and thread callbacks, 2 owner vtables, the GameSettings
  contract's metadata, registry slot and descriptor, 3 system-dependency functions); the thread registry and the
  contract's system function (0xbda50) stayed. ShroudForge's rebase proved 160 fields, port.py completed the other 2 (none
  changed) with no new rule: `activeTrackingContextsOffset` from its consumer in the program stepper (world/StepPrograms,
  the function the hotfix changed: its 512 KB slice buffer moved from the stack to the heap; `lock dec [r12+0x7bbfc0]`
  is the same in both) and `valueCountOffset` by format. validate.py passes on the exact exe (92 checks); the 27054986
  profile fails 20 of them there. The three attribute-program interpreters stay at the same RVAs, the same code but for
  relocated references. Profile fork commit a00c96b9 on branch kiln-dev32.13-server-27094742 (from 808a4791, local, not
  pushed), evidence `docs/evidence/runtime/2026-12-03-port-server-27094742.en.md` there.
  Lab 2026-12-03 on the steamcmd copy of 27094742 (the 0.2.0-dev.32.13 server pack, its bundled ShroudForge runtime
  808a4791, its sigdb; a read-only ShroudForge probe mod). As released (no profile): kiln-shroudforge does not load the
  runtime ("no profile for this game build ... 16 profile file(s) read"), ShroudForge's mods are off with that reason,
  no discovery runs, the server runs on, the game files stay unchanged; kiln.engine's readers are off. With this profile
  (kiln-engine.dll of this tree with the release's build stamp, the file in `kiln/plugins/shroudforge/profiles`):
  kiln.engine selects it; loaded resources and their writes, voxel grid tasks, ECS reads and writes and the
  GameSettings named service are on; ShroudForge's runtime initializes with it (one discovery: "a normal profile already
  exactly matches", no beta profile) and the probe reads ecs::GameSettings through runtime.services and 97 Health
  entities through runtime.ecs; the gate's 11 self tests give what they give on 27054986.
- `client/27093864.json` (game client hotfix 27093864, 2026-12-03, the same game build as server 27094742): from
  `client/27063612.json`. No layout value changed; 19 addresses moved (5 of the change tracker and thread registry, 4
  owner vtables/root, 3 resource and thread callbacks, the GameSettings contract's metadata, registry slot, descriptor
  and, unlike 27063612, its system function 0x2d2ed0 -> 0x2d3000; 3 system-dependency functions). ShroudForge's rebase
  proved 159 fields, port.py completed the other 3 (none changed) with no new rule: `activeTrackingContextsOffset` from
  its consumer in the program stepper (the function the hotfix changed, as on server 27094742: its 512 KB stack buffer
  moved to the heap; `lock dec dword ptr [r12 + 0x7bbfc0]` in both), `clientSceneOwnerOffset` (scene-owner) and
  `valueCountOffset` (format). validate.py passes on the exact exe (96 checks); the 27063612 profile fails 22 of them
  there. The three attribute-program interpreters moved by +0x130, the same code but for relocated references and their
  case tables' entries. Profile fork commit ef92637c on branch kiln-dev32.13-client-27093864 (from a00c96b9, local, not
  pushed), evidence `docs/evidence/runtime/2026-12-03-port-client-27093864.en.md` there. Static only, as for 27063612.
- `server/27235125.json` (dedicated server build 27235125, game build 1321983, 2026-12-09): from `server/27094742.json`.
  No layout value changed; 17 addresses moved (5 of the change tracker and thread registry, 2 owner vtables, 3 resource
  and thread callbacks, 4 of the GameSettings contract, 3 system-dependency functions). ShroudForge's rebase proved 161
  fields and `port.py` completed `valueCountOffset` (20, unchanged) by `format`. `validate.py` passes on the exact exe
  (92 checks). Lab 2026-12-09 (`dev32-s27235125`, anonymous SteamCMD copy, 0.2.0-dev.32.30 pack): `kiln.engine` and
  ShroudForge's bundled runtime (`1.8.2 kiln.6142cb4`) both select exact profile `enshrouded-server-27235125`
  (`engine.*` 5/5 available, `settings-test` 77 PASS 0 FAIL, `registry-world-test` 16/0).
- `client/27234833.json` (game client build 27234833, game build 1321983, 2026-12-09, the same game build as server
  27235125): from `client/27093864.json`. No layout value changed; 19 addresses moved (5 of the change tracker and
  thread registry, 4 owner vtables/root, 3 resource and thread callbacks, 4 of the GameSettings contract, 3
  system-dependency functions). `validate.py` passes on the exact exe (96 checks). Static port only, as for 27093864.
- Game build 1326332 (2026-12-15) passed static profile validation on client 27410447 and server 27410843.
  In the disposable server lab, both kiln.engine and bundled ShroudForge selected the exact server profile.
  The signed Steam client was read offline. No client game was started.
