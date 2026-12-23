# Kiln mod manifest (kiln.mod.json), v2

<!-- Generated from schema/kiln.mod.schema.json by kiln_manage::lint::docs (cargo test -p kiln-manage --test lint with KILN_LINT_WRITE=1). Do not edit. -->

Validated by Kiln.Host at load time and by Kiln.Sdk at build time (managed/Kiln.Host/Manifest.cs is the reference). Comments and trailing commas are allowed. Docs: docs/kiln/modding/manifest.md.

- Files: `**/kiln.mod.json`
- JSON: comments allowed, trailing commas allowed
- Schema: [`schema/kiln.mod.schema.json`](../../../../schema/kiln.mod.schema.json); rules: [lint.md](../lint.md)

## Top level

| Key | Type | Required | Notes |
|---|---|---|---|
| `$schema` | string |  |  |
| `advanced` | boolean |  | Legacy ModInfo.Advanced metadata. Omit in new manifests. Has no effect on API access. |
| `apiVersion` | string | yes | Kiln mod API the mod needs. A bare version ("0.2") means that version or any later one with the same major (the API is additive within a major, 0.x included). A bare 0.x version up to the last 0.x mod API also loads on a stable Kiln 1.x mod API, so 0.x mods keep working without a repack; never on 2.x. Anything else is a range checked against Kiln.Mods.ApiVersion and keeps its meaning: "^0.2", ">=0.2 <1" and "=0.2.69" do not take 1.x. Docs: docs/kiln/modding/manifest.md, "Versions and ranges". |
| `author` | string |  | Shorthand for a single author. |
| `authors` | string or array of string |  |  |
| `boot` | boolean or `"required"` |  | The mod's Mod.OnBoot stages block definitions before the game is entered (docs/kiln/modding/manifest.md). true: a failure of its boot content drops that content; "required": it stops the start. Default `false`. |
| `built` | string \| null |  | Written by Kiln.Sdk into the output manifest (since 0.2.0-dev.32.17): the newest UTC artifact time of the assembly and the project's own sigdb/client.json and sigdb/server.json, yyyy-MM-ddTHH:mm:ssZ. No-op builds keep the value; without inputs it is omitted. This dates artifacts, not game compatibility, and never triggers a launcher warning by itself. Leave it out of a hand-written manifest: the build adds it. Invalid values are ignored with a warning (KL103), never a reason to refuse a mod. Docs: docs/kiln/modding/manifest.md, "built". Pattern `^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$`. Kiln warns (not refused). |
| `changelog` | array \| null |  | (since 0.2.0-dev.32.28) The mod's own notes for each version, newest first: {"version", "date" (optional, yyyy-MM-dd), "notes" (1 to 30 plain texts of up to 500 characters)}. When a player's mod updates, Kiln's main menu shows the entries newer than the version the player last saw, once, in one What's new window for every updated mod; the Mods page shows them all. At most 64 entries and 32768 characters of notes (the newest are kept). Plain text, no markup, one language. Never a reason to refuse a mod: an entry Kiln can't read is left out with a warning (KL103). Docs: docs/kiln/modding/manifest.md, "changelog". max items 64 Kiln warns (not refused). |
| `clients` | `"none"` \| `"kiln"` \| `"mod"` |  | What a player's game needs to join a server running this mod: none (vanilla clients join), kiln (Kiln on the client; the server sends the mod's definitions), mod (the mod itself, delivered by the server's modpack). Default from side: server -> none, client and both -> mod. |
| `dependencies` | object or array of object |  | Mods (or "kiln", the core version) this mod needs. Required ones load first and must match; optional ones load first when present and must match when present. |
| `description` | string |  |  |
| `entryAssembly` | [dll](#dll) |  | The mod's assembly, in the mod folder. Leave it out for a mod of data only (content packs, assets): Kiln loads it with no code to run, so it takes its place in the load order and its data applies. |
| `entryType` | string |  | Full name of the Kiln.Mod subclass (default: the only public one). |
| `exports` | array of [dll](#dll) |  | Assemblies dependents compile against; at run time they get these copies (shared types and state). |
| `features` | array of string |  | Kiln features that must be available on this game build (Game.HasFeature), e.g. tick, log.mirror. |
| `gate` | `0` \| `1` |  | The Gate's generation of the mod (0.2.0-dev.32 round 3). 1: built for the Gate: its relative registry and content ops stack on the value beneath them (a mod that multiplies a stack size by 4 over another mod's 2000 gives 8000), and its layers lie above every older mod's whatever the load order. 0: built before the Gate: a relative op keeps the game's value as its base, so its numbers stay what they were (x4 on the game's 250 gives 1000). Kiln.Sdk writes 1 for every build (KilnGate=0 keeps 0); a data-only mod may write it by hand. Without it: 1 when kilnBuild.api, or a data-only mod's apiVersion lower bound, is at least the Gate's switch API, else 0. Never a reason to refuse a mod: another value is ignored with a warning (KL103). Docs: docs/kiln/modding/manifest.md, "gate". Kiln warns (not refused). |
| `icon` | string \| null |  | The mod's icon (since 0.2.0-dev.32.2): a PNG in the mod folder, written relative to it with / between folders (icon.png, icons/mod.png; no .., no name starting with a dot). 256 x 256 px, sRGB, straight alpha, the silhouette centred inside the middle 214 x 214 px. Kiln's menus and the launcher show it next to the mod; without one, or when the file is missing or unreadable, they show a mod-icon.png at the mod folder's root, else the default emblem of the mod's engine (docs/kiln/modding/mod-icons.md). Never a reason to refuse a mod: a path Kiln can't read is ignored with a warning. Docs: docs/kiln/modding/manifest.md, "icon". min length 1 max length 200 Kiln warns (not refused). |
| `id` | [id](#id) | yes | Unique mod id; also the data folder kiln/data/<id>. |
| `incompatible` | array of [id](#id) or object |  | This mod does not load when one of these is present (in the given range). |
| `joinEffects` | object \| null |  | (since 0.2.0-dev.32.27) Declares that the mod changes characters or the world when players join, so the launcher's server Mods page and the asks before a mod is added to a server (or switched on) say so, in the mod's own words, instead of leaving the owner to find out at the next join. Without it Kiln knows only a short built-in list (kiln-kindred-flame). Never a reason to refuse a mod: a value Kiln can't read is ignored with a warning (KL103). Docs: docs/kiln/modding/manifest.md, "joinEffects". Kiln warns (not refused). |
| `kilnBuild` |  |  | Written by Kiln.Sdk when it builds the mod: {"version", "created"}, the Kiln build of the Kiln.Api it compiled against. Kiln and the launcher compare it with the game's runtime and name a mod built against a newer Kiln (update Kiln on the Runtime page). Leave it out of a hand-written manifest: the build adds it. Never a reason to refuse a mod: a stamp Kiln can't read is ignored with a warning (KL103). |
| `libraries` | object |  | Community library contracts that this C# mod provides or uses. Game functions require mod API 0.2.64 or later. The loader additionally checks original keys, direct grants, ranges, bounds, runtime evidence and package files. |
| `license` | string |  | SPDX expression, e.g. MIT. |
| `loadAfter` | array of [id](#id) |  | Load after these mods when they are present (no requirement). |
| `loadBefore` | array of [id](#id) |  | Load before these mods when they are present (no requirement). |
| `name` | string |  | Display name (default: the id). |
| `native` | boolean |  | Legacy ModInfo.Advanced metadata. Omit in new manifests. Has no effect on API access. |
| `settingsFor` | object |  | The gameplay mod this settings companion controls, by profile engine and id. A first add can include the other installed package. Gameplay works without the settings mod. See docs/kiln/modding/manifest.md. Kiln warns (not refused). |
| `side` | `"server"` \| `"client"` \| `"both"` |  | Where the mod loads; mods for the other side are skipped. Default `"server"`. |
| `steamMessages` | boolean |  | The mod talks to Steam users directly: it opens its own Steam peer message leases (Kiln.Network's SteamMessages, since 0.2.0-dev.30.3); exposed as ModInfo.SteamMessages. SteamMessages.Open refuses a mod without it. Default `false`. |
| `systems` | object |  | What the mod does to the game's own ECS programs (Kiln.Systems, docs/kiln/services/systems.md). |
| `tests` | boolean or object |  | Kiln.Testing: true = autoRun. |
| `updates` | object \| null |  | Where new versions of the mod are published, for the launcher's and `kiln updates check`'s update check (a check only reads; a launcher that updates itself can then install what it found). A tagged union by provider; each provider takes only its own properties. Never a reason to refuse a mod: a value Kiln can't read is ignored with a warning (KL103), and a provider this Kiln does not know means "update checks unsupported". Docs: docs/kiln/modding/manifest.md, "updates". Kiln warns (not refused). |
| `url` | string |  |  |
| `version` | string | yes | Semantic version (MAJOR.MINOR.PATCH[-pre][+build]); 1 and 1.2 are read as 1.0.0 and 1.2.0. |
| `views` | `"prepare"` \| `"advanced"` |  | Registry views (since 0.2.0-dev.32): "prepare" (the default) has the registry prepare its values while the game loads when the mod's code uses RegistryViews, so its first stable read is ready; "advanced": the mod reads only advanced views (the game's own data by type), which never need the registry's values, so the start skips that preparation for it (docs/kiln/modding/registries/views.md). Default `"prepare"`. |
| `writes` | array of string |  | Component types the mod writes through the game's write tracking (World.Write, World.Update, World.WriteField, World.WriteAt): short names such as Fuel. At most 64 entries, a repeated name counted each time and read once. A value that breaks these rules is not read: the mod still loads (a warning), and each of its tracked writes is refused with what is wrong with the list. kiln.world reads the list when the server starts, because the game fixes a program's access then; a write to a type that is not listed is refused. Kiln.Sdk adds the types the mod's code passes to World.Write<T> and World.Update<T>; list by hand what the code names only as a string. max items 64 |

## catalogMember

## dll

Pattern `^[^/\\:]+\.[dD][lL][lL]$`.

Type: string

## id

Pattern `^[a-z0-9][a-z0-9._-]{0,63}$`.

Type: string

## libraryAtom

| Key | Type | Required | Notes |
|---|---|---|---|
| `max` | [libraryDecimal](#librarydecimal) |  |  |
| `maxBytes` | integer |  | min 1 max 65536 |
| `min` | [libraryDecimal](#librarydecimal) |  |  |
| `name` | [libraryIdentifier](#libraryidentifier) |  |  |
| `nullable` | `true` |  |  |
| `optional` | `true` |  |  |
| `type` | `"bool"` \| `"i8"` \| `"i16"` \| `"i32"` \| `"i64"` \| `"u8"` \| `"u16"` \| `"u32"` \| `"u64"` \| `"f32"` \| `"f64"` \| `"contentId"` \| `"playerKey"` \| `"enum"` \| `"bytes"` \| `"text"` | yes |  |
| `values` | object |  |  |

## libraryDecimal

Pattern `^(0\|-?[1-9][0-9]{0,19})$`.

Type: string

## libraryIdentifier

Pattern `^[a-z][a-zA-Z0-9]{0,63}$`.

Type: string

## libraryMember

| Key | Type | Required | Notes |
|---|---|---|---|
| `effect` | `"query"` \| `"mutation"` | yes |  |
| `input` | [libraryShape](#libraryshape) | yes |  |
| `kind` | `"call"` \| `"modifier"` \| `"decision"` \| `"notice"` \| `"function"` \| `"gameFunction"` | yes |  |
| `role` | `"authority"` \| `"client"` | yes |  |
| `scope` | `"world"` | yes |  |
| `thread` | `"serverTick"` \| `"clientTick"` | yes |  |
| `units` | [libraryIdentifier](#libraryidentifier) | yes |  |

## libraryNumber

One server-side declared integer input. The provider owns the declaration unless a direct required data pack supplies it at startup.

| Key | Type | Required | Notes |
|---|---|---|---|
| `applies` | `"now"` \| `"worldLoad"` \| `"restart"` | yes |  |
| `dataPack` | [id](#id) |  | An independently packed JSON-only dependency that owns both the registry and its entry. Verified at startup. |
| `default` | [libraryDecimal](#librarydecimal) | yes |  |
| `edit` | object |  |  |
| `entry` | string | yes | Pattern `^[a-z0-9][a-z0-9._-]{0,63}:[a-z0-9][a-z0-9._-]{0,63}$`. |
| `field` | [libraryIdentifier](#libraryidentifier) | yes |  |
| `max` | [libraryDecimal](#librarydecimal) | yes |  |
| `min` | [libraryDecimal](#librarydecimal) | yes |  |
| `ops` | `"number"` \| `"set"` | yes |  |
| `registry` | string | yes | Pattern `^[a-z0-9][a-z0-9._-]{0,63}:[a-z][a-zA-Z0-9]{0,63}$`. |
| `type` | `"int"` | yes |  |
| `version` | string | yes | Pattern `^(0\|[1-9][0-9]{0,8})(\.(0\|[1-9][0-9]{0,8})){2}$`. |

## libraryPeer

A mandatory client counterpart on an authority-owned protocol. Grants no local import.

| Key | Type | Required | Notes |
|---|---|---|---|
| `id` | [id](#id) | yes |  |
| `members` | array of [libraryUse](#libraryuse) | yes | min items 1 max items 8 |
| `protocol` | [id](#libraryuse) | yes |  |
| `range` | [range](#libraryuse) | yes |  |
| `wire` | integer | yes | min 1 max 65535 |

## libraryProvider

| Key | Type | Required | Notes |
|---|---|---|---|
| `name` | string | yes | max length 128 Pattern `^[a-z][a-zA-Z0-9]*(\.[a-z][a-zA-Z0-9]*)+$`. |
| `version` | `#/properties/version` | yes |  |

## libraryShape

Type: `"bool"` \| `"i8"` \| `"i16"` \| `"i32"` \| `"i64"` \| `"u8"` \| `"u16"` \| `"u32"` \| `"u64"` \| `"f32"` \| `"f64"` \| `"contentId"` \| `"playerKey"` or [libraryAtom](#libraryatom) or object

## libraryUse

| Key | Type | Required | Notes |
|---|---|---|---|
| `id` | string | yes | max length 193 |
| `major` | integer | yes | min 0 max 2147483647 |
| `range` | [range](#range) | yes | min length 1 max length 256 |

## range

Version range: * \| 1.2 (= ^1.2) \| ^1.2 \| ~1.2 \| =1.2.3 \| 1.x \| >=1.0 <2 \| 1.0 - 2.0 \| [1.0,2.0) \| [1.0,) \| (,2.0] \| [1.2.3]; \|\| between alternatives.

Type: string

