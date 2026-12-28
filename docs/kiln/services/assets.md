# kiln.assets: mod resources, overrides, icons and retextures

Give a mod its own game resources and let it override vanilla ones at run time — item icons, retextures, and (with the
models track) meshes — the way a resource pack does. **No game file on disk is changed.** kiln.assets answers the
game's resource service (key → handle → data) and its content reader (content hash → bytes) from memory, so a mod's
resources live only while the mod is loaded and come off cleanly. Evidence and the RE: `docs/re/resources.md`.

| Layer | Where |
|---|---|
| Symbols | `sigdb/symbols/server.d/assets.json` (features `assets.resources`, `assets.content`); client overlay `client.d/assets.json` (`assets.ui_icons`) |
| C table | `native/core/abi/services/kiln_assets.h` (`kiln.assets` v1) |
| Native | `native/services/assets/` → `kiln/services/kiln-assets.dll` (embeds stb_image + bc7enc_rdo, `native/third_party/{stb,bc7enc}`) |
| Managed | `managed/services/Kiln.Assets/` → `kiln/host/Kiln.Assets.dll` (namespace `Kiln`, class `Assets`) |
| Tool | `tools/assets/make-sample-pngs.py` (the sample art); `tools/assets/render-icon.py` (an item icon rendered from a glTF); `tools/kfc` (models worker's reader) lists resource GUIDs and formats |
| Sample | `mods/samples/AssetSample/` (a new item's PNG icon + a retexture of a vanilla UI image) |
| Test | `mods/tests/assets-test/` (server-side PASS/FAIL: resources, blobs, overrides, dump) |

## Texture header safety (since 0.2.0-dev.32.15)

Client retextures and new item icons resolve their resource fields by name through `kiln.types`.
Both `keen::UiTextureResource` and `keen::RenderTextureResource` use the running build's resource size,
content-hash field, dimensions, pixel-format field and mip count. New icons also resolve `Texture2D` and
`R8G8B8A8_unorm` by enum name. A UI texture's width and height are the `x` and `y` fields of its `size`.
These write paths have no texture-header offset or resource-size fallback. A retexture key whose type is neither
texture resource is refused as an invalid argument.

If a required type or field is missing, unreadable or has an unsupported width, the operation returns
`KILN_ERR_UNAVAILABLE`; icon creation logs the missing reflection, and retexture calls return the reason
to their caller. Resources and blobs unrelated to textures remain available. The shared `texture_rgba`
pixel reader is unchanged: dedicated servers do not carry the UI texture reflection needed for this migration.
The existing supported pixel formats and mip-selection rules are unchanged.

## What a mod can do
- **Icon** for an item: a PNG shown in the inventory and crafting UI, keyed by the item's GUID (client). A new item gets
  a new icon texture; a game item (a model override that needs a matching icon) has its own icon texture retextured
  in that texture's format, size and mips (see "Icons for model overrides").
- **Retexture**: replace a vanilla texture's pixels with a PNG, re-encoded to the texture's own BCn/RGBA format (client).
- **Resource**: supply a new resource, or override a vanilla one's bytes, for any resource type (both sides where the
  game loads the type).
- **Content blob**: supply new blob bytes, or override a vanilla blob, that a resource references (both sides).
- **Dump**: write a resource's or blob's bytes to `kiln/data/assets/dump/` (for tooling, e.g. the models cooker).

Sides: icons and textures are **client only** (`[ClientOnly]`; a dedicated server never draws; the calls throw
`KilnUnavailableException` there, naming `assets.ui_icons` or `assets.textures`; it is a `NotSupportedException`, as
before). Each member carries `[RequiresCapability]` with the row it needs: `kiln.assets`, `assets.resources`,
`assets.content`, `assets.ui_icons` or `assets.textures` ([caps.md](caps.md)); every member is `[AnyThread]`.
Resources and content blobs work on **both** sides — the server loads templates and
item data too. The server's game data has no `keen::RenderModel`, so meshes only show on the client.

## Mod layout: `assets/assets.json`
A mod folder may hold `assets/assets.json`, loaded natively at boot (before the game's UI builds) for every mod in the
load order, and also loadable from code with `Assets.LoadManifest(dir)`. The load at boot is the only one Kiln makes: its
entries stay served when the mod is unloaded and the file is not read again at a reload
([mods of data only](../modding/manifest.md#mods-of-data-only)). Paths are relative to the `assets/` folder;
subfolders are allowed; absolute paths and `..` are rejected.

```json
{
  "format": 1,
  "entries": [
    { "kind": "icon", "guid": "<item GUID>", "file": "icons/my_item.png" },
    { "kind": "texture", "guid": "<UiTextureResource GUID>", "type": "keen::UiTextureResource", "part": 0,
      "file": "retex/grenade.png" },
    { "kind": "resource", "guid": "<GUID>", "type": "keen::RenderModel", "part": 0, "mode": "override",
      "file": "cooked/sword.bin", "patch": [ { "offset": 272, "blob": "cooked/sword.blob" } ] },
    { "kind": "blob", "file": "cooked/sword.blob" },
    { "kind": "blob", "hash": "<decimal size>-<h0>-<h1>-<h2>", "file": "retex/pixels.bin" }
  ]
}
```

- **`kind`**: `icon` | `texture` | `resource` | `blob`. On a dedicated server the entries only a game client uses are
  skipped by what they are, whether or not their files are there: `icon` and `texture` entries, a `resource` of a type a
  server's files never hold (`keen::RenderModel`, `keen::RenderMaterialResource`, `keen::RenderTextureResource`,
  `keen::UiTextureResource`), and a `blob` that only such resources name in `patch` (a model's render data; a blob with
  a fixed `hash` is always kept: it replaces game content a server mod may read by that hash). The report
  counts them (`… (4 entries for clients only, skipped on this server) …`). So the manifest is the same file on a server
  and in a player's game: a server's cook makes no models, and nothing has to be marked for it (dev.27; the cook of
  0.2.0-dev.26 wrote `"side": "client"` on the models' entries of the server's copy, and the server now names such a
  copy in a warning: it is another file than the players').
- **`assets/cooked/looks.v1.json`** is a second list, which only a cook writes and only a player's game reads: the models of
  worn looks that name another look's file in their own way ([cosmetics.md](../modding/cosmetics.md#the-cook)). Its entries
  are new `keen::RenderModel` resources. Each names a cooked model, its SHA-256 and one cooked mesh. The model must
  still match that digest and the mesh must match the model's stored content hash. The list is limited to 4 MiB and
  4096 entries. It is separate
  because `assets.json` is part of the mod, the same file for every player and for a Kiln that makes no such models. An
  error in it is logged and refuses no mod. Checked in host tests, not yet seen in a real game.
- **Every file is read from the mod's own `assets` folder** (`contained.cpp`, its portable half `scan.cpp` with the host
  test `tests/test_scan.cpp`): a link or junction at the `assets` folder itself or below it (by name, which shows Wine's
  links to folders; on Windows the final paths too: the assets folder's inside the mod folder's, the opened file's
  inside the assets folder's) makes the entry an error, as does a file whose identity (volume, file index) is that of a
  cooked file of any mod of the load order while its name is not under the mod's own `assets/cooked` (a Unix link to a
  file is a plain file under Wine). The cooked folders of every enabled mod of the load order, with an `assets.json` or
  not, are scanned whole (an explicit stack, no link followed, at most 200000 entries each); a scan that is cut is named in kiln.log, and then a file outside its own `assets/cooked` is
  refused under `"local"` and named under `"warn"`. The bytes come from the handle that was checked.
- **A file in `assets/cooked`** (a `patch` blob too) is compared with the cook receipts of this game
  (`<game>/kiln/state/cook-receipts/*.json`, written by the cook tools when Kiln runs them:
  [../modding/cooking.md](../modding/cooking.md)). One no receipt lists is handled by `kiln.json` `"cooked"`: `"warn"`
  (the default, `kCookedDefault`) loads it and says once per mod which files and how to cook them (`…, 2 cooked files
  not made here (loaded)`), `"local"` leaves the entry out (a resource whose patch blob is not listed, whole: `…, 2
  cooked files not made here`), `"any"` loads it. A receipt store that is a link, or lies under one, is not read. The
  check is `cooktrust.cpp` (host test `tests/test_cooktrust.cpp`, run by `tests/run.sh`).
- **`guid`**: a resource GUID, in .NET `Guid` text form. The GUID bytes match `Guid.ToByteArray()` = the game's
  resource-id order = the bytes of `ItemInfo.objectId`.
- **`type`**: a qualified reflection name (`keen::UiTextureResource`) hashed FNV-1a-32, or `"0x<hash>"`.
- **`mode`** (resource): `override` (the game has the key, or a mod makes it), `new` (the game must not have it), or omitted (either).
  An override that is put while a world runs (`Assets.Override`, a Gate write) counts **from the next world on** for creature templates,
  buffs, enemy arsenals, recipes, the skill tree and the balancing table: the game asked for them in the world's first frame and keeps
  what it got. kiln.log says so once per resource. Items, perks and action sequences are asked for just after that: an override put in
  `OnLoad` on a dedicated server is in time, a later one counts from the next world on too, and nothing is logged. To change values in
  the running world, change fields ([field edits](gamedata.md#field-edits-and-data-rules-on-one-resource)) or use a data rule.
- **`patch`** (resource): writes a referenced blob's 16-byte `ContentHash` at `offset` in the resource bytes before
  serving — so a cooker need not precompute the hash; it emits the offset of the `ResourceContentReference.hash` field.
- **`blob`** with a `file` only: a new blob (hash derived from the bytes). With a `hash`: the file is served under that hash, whether or
  not the game has it: an override of a game blob, or a new blob under a hash you chose (shader code must use the game's own `ContentHash`,
  [docs/re/vfx.md](../../re/vfx.md) §6). The file length must equal the hash's size, else the entry is an error
  (`blob <file>: its hash says <n> bytes, the file has <m> (the size is decimal)`). The text is the one `ContentHash.ToString()`
  writes: **the size in decimal**, then the three hash words in hex (1 to 8 digits each), with nothing before, between or after
  (`7170-f308b489-d7bff57f-264db8de`). A `hash` that is not a string or not that text makes the entry an error
  (`blob <file>: bad hash … (want <decimal size>-<h0>-<h1>-<h2>)`); the other entries still load. Up to 0.2.0-dev.31.21 a
  hash kiln.assets could not read (a size in hex, say) was served under the hash derived from the bytes, with no error, and
  the game then found nothing under the hash the mod named.
- Files no entry names are ignored (e.g. sources, a cook recipe).

## C# (mods)
```xml
<ProjectReference Include="…/managed/services/Kiln.Assets/Kiln.Assets.csproj" Private="false" ExcludeAssets="runtime" />
```
```csharp
using Kiln;

public override void OnLoad()
{
    if (!Assets.Available) return;                            // off in safe idle / unsupported build
    Assets.RegisterIcon(itemGuid, "icons/frost.png");         // client; PNG path (abs or rel to kiln) or byte[]
    Assets.OverrideTexture(new AssetKey(texGuid, AssetKey.UiTextureType), File.ReadAllBytes(pngPath));
    var hash = Assets.AddBlob(meshBlob);                      // ContentHash to put in a resource reference
    Assets.Register(new AssetKey(guid, "keen::RenderModel"), resourceBytes, mustBeNew: true);
    Assets.Override(new AssetKey(guid, AssetKey.ItemInfoType), editedItemInfo);
    byte[]? bytes = Assets.ReadResource(new AssetKey(guid, AssetKey.ItemInfoType));  // override if any, else vanilla
    var keys = Assets.ListResources(AssetKey.UiTextureType);  // game's + new
    var item = Assets.Reflect(new AssetKey(guid, AssetKey.ItemInfoType));  // the same resource as a reflected struct: item["maxStackSize"]
    IReadOnlyList<BlobEntry> mine = Assets.ListBlobs();       // the blobs this mod added or overrode (ListAllBlobs: every mod's)
    string report = Assets.LoadManifest(Context.Directory);   // register this folder's assets/assets.json
    string dumpReport = Assets.Dump($"{guid}:keen::RenderModel");  // plain-text summary or error
}
```
- `Assets.Dump(spec)` writes files under `kiln/data/assets/dump/` and returns a report. A successful list
  reports the resource count. A failed dump returns an error message.
  - Use `<guid>[:<type>[:<part>]]` for a resource. The default type is `keen::RenderModel` and the default
    part is `0`. For example, `$"{guid}:keen::RenderModel:1"` selects part 1.
  - Use `list` for a JSON list of UI textures or `type:<type>` to list another resource type. Both resource
    and list selectors accept a qualified type name or a hexadecimal type hash beginning with `0x`.
  - Use `blob:<size>-<h0>-<h1>-<h2>` for a blob. Write the byte count in decimal and the three hash words in hex.
- If Kiln cannot read the game's list for a type, `Assets.ListResources` throws `KilnUnavailableException`
  (native `resource_list` returns `KILN_ERR_UNAVAILABLE` with count zero). Earlier versions could silently
  list just the keys added by mods. A readable list with no keys still succeeds.
- Everything a mod's code registers is owned by it and reverted when it unloads (`Assets.RemoveIcon/RemoveResource/RemoveBlob`
  do it sooner; what `assets/assets.json` registered at boot stays, above). Calls may be made from any thread; game lookups are thread-safe reads.
- Since 0.2.0-dev.28 a native owner the core revokes (a plugin whose `kiln_plugin_main` failed, say) loses its resources,
  blobs and icons without anyone calling `revert_owner`: from the revocation on its registrations are refused
  (`KILN_ERR_REVOKED`), and what it had registered is taken off moments later, by kiln.assets' next call or its own
  cleanup thread (until then the game may still be served its bytes, for a few milliseconds). A `revert_owner` before
  or after does nothing more.
- `Assets.Reflect(key)` and `ReflectedResources` read any resource by field path, find resources by a field's value, and change a
  field claim-backed and reversible: [typed-fields.md](../modding/typed-fields.md#any-resource). `ListBlobs` lists what this
  mod supplied through `Assets`; blobs from `assets.json` and the game's own are not listed: the
  [content blob catalog](#the-content-blob-catalog) lists every one.
- `Assets.IconStateOf(guid)` → `None` / `Pending` / `Served` / `Failed`: content code aliases a new item's GUID to its
  base item's only until `Served` (the UI cache is fatal on a key it was never told about). kiln.content already does
  this; a mod does not need to.
- `Assets.Status()` returns JSON (hooks on, counts, container, reads, and the catalog's generation and last change).

## Water textures

A mod can replace any of nine shared textures for **all water on that client**. Each slot affects
appearance only. Water volumes, flow speed, surface sounds and character splash effects stay the same.

For a local texture pack, put this `kiln.mod.json` at the root of the mod folder or `.kiln` package.
The `side` field lets the client load it. The [clients field](../modding/manifest.md#clients) describes
what joining players need. A server cannot send these pixels through content sync.

```json
{ "id": "water-look", "version": "1.0.0", "apiVersion": "0.2", "side": "client", "clients": "mod" }
```

Put the PNG at `assets/water/flow-mask.png`. This `assets/assets.json` replaces the flow mask on client
builds 27234833 and 27410447 (Hotfix 9). The file path is relative to `assets/`. Add one entry per slot.

```json
{
  "format": 1,
  "entries": [
    {
      "kind": "texture",
      "guid": "4ae2414d-c834-49b5-9321-0d45ae5a9b83",
      "type": "keen::RenderTextureResource",
      "part": 4,
      "file": "water/flow-mask.png"
    }
  ]
}
```

The boot loader queues the texture until game resources are ready. A dedicated server skips texture entries.
For a choice made in C#, use the named slot instead of the manifest entry. Call from client mod code
after resources are ready. The capability reports hook availability and can be on before the renderer
list is readable. `Context.Files` reads from the mod root in both folders and packages.

```csharp
if (Capabilities.Is("assets.textures"))
    Assets.OverrideWaterTexture(WaterTextureSlot.FlowMask, Context.Files.ReadAllBytes("assets/water/flow-mask.png"));
```

| `WaterTextureSlot` | Manifest part on both builds | Square side (px) | PNG channels |
|---|---:|---:|---|
| `Caustics` | 1 | 512 | Red |
| `WaveNormal` | 2 | 1024 | Red and green |
| `FlowNormal` | 3 | 2048 | Red and green |
| `FlowMask` | 4 | 2048 | Red |
| `WaterfallNormal` | 5 | 2048 | Red and green |
| `WaterfallMask` | 6 | 2048 | Red |
| `ShorelineNormal` | 7 | 1024 | Red and green |
| `ShorelineMask` | 8 | 1024 | Red |
| `ShorelineWave` | 9 | 1024 | Red |

Supply a PNG up to 64 MiB with each dimension at most 4096 pixels. Kiln resizes it to the slot's
dimensions and rebuilds the original mip chain. Masks and intensity use BC4.
Normals use BC5. Supply the two normal components in red and green. A colour photograph will give
unexpected normals. Use the table's part numbers only on the two listed builds.

The managed method looks up the renderer and part by name on the running client. Missing reflection,
an unreadable or ambiguous renderer list, or a missing texture raises `KilnUnavailableException`.
An undefined slot raises `ArgumentOutOfRangeException` and a rejected PNG raises `ArgumentException`.
Registration ends when the mod unloads. A texture already in the renderer cache can persist until
restart, so prefer the boot manifest for a fixed replacement.
The client renderer and the texture keys were checked offline. The visible result still needs a game check.

## The asset registry (0.2.0-dev.32 round 3, the Gate)

kiln.assets is the binder of the Gate's asset registry ([registries/assets.md](../modding/registries/assets.md),
`schema/registry/assets.json`; DESIGN 6.1, owner decision 14): a registry of **references** to the game's and the mods'
assets, never their bytes (they stay in the mods' files and in the blob catalog). Nothing about what is served changes:

- **Every registration is a layer** of one asset entry with its owner: an assets.json entry (its mod, its file), a
  `Kiln.Assets` call (`Register`, `Override`, `OverrideTexture`, `AddBlob`, `OverrideBlob`, `RegisterIcon`), a native call of
  `kiln.assets`, kiln.vfx's built VFX and materials, kiln.playeranim's merged graph (the pin), Kiln.Blocks' Impact programs,
  Kiln.Audio's cue overrides, and a Gate write. The **served layer** is the one the store serves: the last registration of
  a key or hash (an owner's second registration replaces its first in place; an override is
  above the resource another mod made, whichever came first), with **two stacks** (owner decision Q1): a
  layer of a mod built for the Gate (generation 1) is served over every layer of an older mod (generation 0), whatever the
  load order. Among old mods nothing changes (the last registration, as before the Gate): old mods keep their bytes. A layer
  takes its mod's generation when it is registered: the mod's owner's as the Gate composes it (Kiln.Host's order,
  `declare_generation`; a hosted loader's package is 0); an assets.json entry its mod folder's `kiln.mod.json` (or
  `native.json`); a Kiln service's layer for a mod (kiln.vfx's built VFX, and since 0.2.0-dev.33.33 its reskins of game
  materials) that mod's; Kiln's own layers are 0, except the composed ones below.
  The content catalog's served registration and the report's winner follow the same rule, and the conflict line says when a
  new-SDK layer sits above old-SDK ones.
- **What Kiln composes into a resource** (since 0.2.0-dev.33.33). A Kiln service that reads the served copy, changes it and
  puts it back (kiln.content's resource patches, restart registry fields and villager bodies, the quest pack, kiln.skills'
  tree, kiln.worldtables, kiln.surfaces) takes the generation of the copy it read and is served right above it, so a mod's
  whole copy does not hide those changes, whatever that mod's generation (before, a mod built for the Gate did). Composed
  over the game's own copy it is generation 0, as before. It holds its source's bytes, so it goes with them: the mod removed,
  unloaded or reloaded, or its copy put again with other bytes, and Kiln's changes to that resource are served again from the
  next start; the skill tree's from the next world load. One kiln.log line per removal names the resources and the mods whose
  changes went. A copy that is gone between the read and the put is never served: that put is refused
  (`KILN_ERR_UNAVAILABLE`).
- **A mod's whole copy put after Kiln's changes** (while the game runs) is a later layer like any other: it is served when it
  is of the same or a newer generation, and kiln.log names the resource, that mod and the mods whose changes it hides. A copy
  made from the served one (read it, change it, put it back) has them: nothing is said.
- **Two mods replacing one resource whole**: kiln.log names it once per start (type, its name where it has one, id), which
  mod is served and which is not, in the words of the registry's conflict line; not when the served copy has everything the
  other changed (a patch made for both mods). Nothing is refused.
- Each of these three kinds of line comes at most five times in a start, then one line says that there are more.
- **Ids**: `game:<kind>/<resource id>[/<part>]` for what the game has (kinds: model, texture, material, sound, vfx, animation,
  impactProgram, icon, uiImage; `game:resource.<type hash>/<id>` for any other resource), `<mod>:...` for what a mod adds,
  `game:blob/<size>-<h0>-<h1>-<h2>` for a content blob, `<mod>:<kind>/<name>` for a reference a Kiln service declared (a
  VFX block: `<mod>:vfx/<block>`, used by its VFX resource). The namespace does not make another entry: one resource key is
  one entry. A retexture's or an icon's pixel blob is a layer of the texture or icon, not an asset of its own.
- **The report**: `registry_json` (C: `kiln_assets.h`; C#: `Assets.RegistryJson()`, typed `Assets.Registry()` and
  `Assets.RegistryEntry(id)`) lists every asset with a layer: kind, whether the game has it, where the served bytes
  come from (game, file, code, kiln), the winner, every layer (who, mod, the layer's generation, via, origin, source, label,
  served, state: beneath, pending until the game's resources are up, skipped or refused with the reason) and what uses it,
  plus a conflict line (`overridden`) for each asset two owners layer. These three build the whole registry when a layer
  changed since the last build (about 0.8 s at 10,000 layers with sanitizers, a fraction of that in a release build) and
  `RegistryEntry` parses all of it: read them off the world tick, or read one asset through the Gate
  (`assets[<id>].<field>`), which builds that entry alone. kiln.content writes it into `kiln/state/registry.json`
  as the top-level `assets` member at every write of that file, and writes the file again within about 2 s when a layer
  changed after the last report (a Gate override, an `Assets` call in `OnLoad`, a retexture applied after the game's
  resources came up), also in a start where no mod uses the registry: it reads kiln.assets' registry generation from its
  tick (nothing is built there) and makes the file on its report writer's thread.
- **Through the Gate** (`kiln.gate`, Kiln.Gate's `AssetRegistry` fields): `assets[<id>].override` is the one writable field,
  a layer of the writing mod: `"<mod>:file/<path>"` serves a file of the writing mod's own assets folder (read as an
  assets.json entry's file is; a picture for a texture, an icon or a UI image is re-encoded to the texture's own format, game
  client only), another asset id of the same kind serves that asset's bytes, `""` takes the writer's layer off. `kind`,
  `source`, `layers` and `usedBy` read the registry. Removing the mod takes its layers off (as every registration). The kind
  is the process's: a game client's on its client world, a server's on its server world.
- **Run-time writers' loaded scalars** (`loaded_scalar_compare_exchange(_named)`, kiln-sfi's ShroudForge runtime): each
  committed write is noted to the Gate as the caller's one-time write of `assets[<asset id>@<offset>:<width>].loaded`
  (journaled with its owner and writer, in the Gate's report). When the writer is removed the Gate puts the scalar back if it
  still holds the writer's value: kiln.assets does the compare-exchange on a thread of its own (the engine's write gate
  refuses a world's own thread), retried while a frame runs. The Gate's report says `pending` for that removal until the
  thread answers, then `reverted` (put back), `drifted` (another writer changed it before the compare-exchange), `dropped`
  (the resource is not loaded any more) or `kept: <reason>` (the engine never took it); kiln.log says the same. The write
  itself stays immediate, as before.
- **References** other services serve (`ref_declare` / `ref_remove`, kiln_assets.h): kiln.vfx declares each mod's VFX block at
  boot and at `define_vfx_result` (registered or pending for the next start).

## The content blob catalog
Since 0.2.0-dev.28. Every content blob the game serves, and where each one comes from: the game's own content index and
every live registration (`assets.json`, `AddBlob`/`OverrideBlob`, native callers), one entry per hash. It is the C#
equivalent of ShroudForge's file-content listing and EML's `get_all_contents` as a **live served catalog** (what the game
reads now), not a listing of the archive on disk. Sample: `mods/samples/BlobCatalog` (`/blobs`).
```csharp
var opened = Assets.OpenBlobCatalog();                     // BlobCatalogMode.RequireComplete: the game's index + registrations
if (!opened.Ok) { Log.Warn(opened.Reason); return; }       // a budget would be exceeded: a result, never a truncated list
using var snapshot = opened.Snapshot!;                     // immutable: registrations made later do not show in it
for (ulong at = 0; at < snapshot.Total;)
{
    var page = snapshot.ReadPage(at);                      // up to 256 entries, sorted by (size, hash0, hash1, hash2)
    foreach (var e in page) { /* e.ContentHash, e.Origins, e.SelectedOrigin, e.Owner, e.Sequence, e.Overridden */ }
    at += (ulong)page.Count;
}
byte[]? bytes = Assets.ReadBlob(hash);                     // the bytes the game reads for one hash now
byte[]? off = Assets.ReadResidentBlob(hash);               // the same from a worker: null until the blob is resident
```
| Member | Threads | Answers |
|---|---|---|
| `Assets.OpenBlobCatalog(mode)` | any (from mod code: the mod owns the snapshot) | `BlobCatalogOpenResult(Ok, Reason, Snapshot, Info)` |
| `BlobCatalogSnapshot.ReadPage(first, capacity)` | any | bounded copies of entries `first..`; empty when `first == Total` |
| `BlobCatalogSnapshot.Info`, `Total`, `Dispose()` | any | the header (generation, total, status, completeness); closes it |
| `Assets.ReadBlob(hash)` | any; a worker reads with `ReadResidentBlob` (below) | a registration's bytes, else the game's own from its container; null when no blob has the hash |
| `Assets.ReadResidentBlob(hash)` | any (since 0.2.0-dev.29.16) | the same once the blob is resident; null when it is not |
| `AssetsCatalogChangedEvent(Generation, Reason)` | tick thread | the catalog changed (registration, removal, a mod's unload, the game's index became readable) |

- **What an entry says.** `Origins` has `Game` when the game's index lists the hash (also when a mod overrides it), plus
  the origin of every live registration: `Manifest` (a mod's `assets.json`, its icons and textures too), `Managed`
  (`AddBlob`, `OverrideBlob`), `NativeApi` (any other caller, and icons and textures registered by call).
  `SelectedOrigin`, `Owner` and `Sequence` name whose bytes the game reads now: the latest registration of the hash
  (kiln.assets' rule, unchanged), else the game's own (owner 0, sequence 0). `Overridden`: the game lists the hash and a
  registration's bytes are served in its place. Origins are descriptive: a native caller says what it is.
- **Modes.** `RequireComplete` (the default) needs the game's content index; before the game has opened it the call
  throws `KilnUnavailableException("assets.blob_catalog")`. `RegistrationsOnly` lists the registrations alone and says so:
  `Status = Incomplete`, `GameComplete = false`.
- **Reading a blob off the game's threads.** `ReadBlob` asks the game for its content index itself while the game has
  not opened it yet, and only the game's own threads may do that (its loading can own the index's reader then): call it
  from OnLoad, a tick or a UI callback. A worker thread or a task calls `ReadResidentBlob` (kiln.assets'
  `blob_read_resident`), which never asks the game for anything. It reads a **resident** blob: a live registration
  (`assets.json`, `AddBlob`/`OverrideBlob`, a native caller), resident from the moment it is made, or a game blob the
  content index the game has already opened lists. Resident is not "in memory": a game blob's bytes (that blob's only)
  are read from its container file on the calling thread, and a registration's from
  [Kiln's content file](windows-content-and-controller.md) where that is in use (Windows 11). On a hard disk the game
  is loading from that can take a while, so keep either read off a frame and don't repeat it every tick. Once the game
  has opened its index the answer is `ReadBlob`'s; before that a game blob is not resident and the answer is **null**,
  as for a hash no blob has: try again later (the `AssetsCatalogChangedEvent` with reason `Ready` says the index
  became readable). It throws `KilnUnavailableException("assets.content")` without kiln.assets or with one older than
  0.2.0-dev.29.15. The test kit models it: `KilnHarness.Assets.IndexReady = false`
  hides the game's blobs from it, not from `ReadBlob`.
- **Budgets.** 1,000,000 entries and 64 MiB per snapshot, 128 MiB for every snapshot held, 64 open at once. Over a budget
  the result is `Ok = false` with `Info.Status = LimitExceeded` and the reason; nothing is opened. The server build
  f0d824be's index lists 39,818 blobs, the game client's about 101,000.
- **Lifetime.** A snapshot never changes; two opens at the same generation share one. Dispose it when done; a mod's open
  snapshots close when it unloads, and a read after that throws `ObjectDisposedException`. The event is posted by a
  check every 25 steps, only while someone subscribes; several changes between two checks are one event.
- **JSON.** `JsonSerializer.Serialize(info)` / `(entry)` writes the shape of
  [`schema/blob-catalog.schema.json`](../../../schema/blob-catalog.schema.json) (uint64 fields as decimal strings).
- **Capability** `assets.blob_catalog` (Kiln.Assets' row): kiln.assets' table has the catalog and its content hooks are
  on. It is open on servers and in every game since 0.2.0-dev.29 (lab-proven on a server).
  Check `13-assets.catalog-client` still has not confirmed it in a real game client.
- **Cost and lifecycle limits.** Opening a catalog synchronously copies and sorts metadata and can block its caller; prefer a worker thread for opening. Snapshot budgets exclude temporary merge and sorting memory. The native index pointer is kept for the process; its validity across hosted leave/join/reload remains unconfirmed, even though each completed snapshot owns its copies.
- Registrations made through `AddBlob` and `OverrideBlob` are tagged `Managed` (a kiln.assets older than 0.2.0-dev.28
  records them as native). Which bytes are served did not change.

## C (native plugins / services)
```c
const KilnAssetsApi* a = api->service((KilnStr){"kiln.assets", 11}, 1);   // in on_ready
if (a) a->icon_register_file(owner, item_guid, (KilnStr){"icons/x.png", 11});
```
Full contract: the header. The **icon-resolver** part (`icon_register_png/file`, `icon_remove`, `icon_state`) is the
first four functions after the header; content-data uses `icon_state` in its UI-texture hook. `resource_read`
(7th function) is callable from any thread and from both world threads and stays at its slot — content-data's ref
resolver calls it. `resource_data(key, &ptr, &len)` (appended last) gives a **zero-copy, read-only** view of a
resource's live loaded bytes (a Kiln override/new resource if registered, else the game's resident copy), valid until
the next tick — for workers that read lots of game resource data cheaply (gamedata, abilities, creatures). Do not
write through it. Both answer what the game gets for the key. A put the game does not take is **skipped** (an override of
a resource neither the game nor a mod has, a new resource whose key the game has; kiln.log and the registry's layer say so), and
its bytes are never returned: the read gives the resource that is served, else the game's own, else `KILN_ERR_NOT_FOUND`
(`null` from `Assets.ReadResource`). The kiln.log line names the mod, the resource and what to put instead. An owner's next
put of a resource it already serves is never skipped, whichever of new and override it names: it replaces the bytes (an
override under the handle the game has). A skipped or refused put leaves every other owner's resource as it is.

Since 0.2.0-dev.29.15 (check `header.size >= offsetof(KilnAssetsApi, texture_rgba) + sizeof(void*)`): `texture_rgba(key,
min_side, rgba, cap, &w, &h)`, a texture resource's pixels as the game reads them now (`keen::UiTextureResource` or
`keen::RenderTextureResource`, a retexture or a mod's icon included), one mip level (the smallest whose sides are both at least
`min_side`) decoded to RGBA8 (RGBA8, BGRA8, R8, BC1, BC3, BC4, BC5, BC7; others `KILN_ERR_INVALID_ARGUMENT`). A level no mip
fits (longer side over twice `min_side`: a mod's PNG icon has one level up to 512) is box-scaled down so its longer side is
`min_side`, its shape kept; the size answered is that size. Ask the size first (`rgba` NULL: `KILN_ERR_BUFFER_TOO_SMALL` with
the size, no pixel read). It reads that one blob (an item icon's chain is 87 KB), without asking the game for its content
index (as `blob_read_resident`). The game's resident bytes are copied under a fault guard: a resource the game dropped
meanwhile is `KILN_ERR_NOT_FOUND`, as is any `resource_read` of the game's own bytes that cannot be read.

`blob_read_resident(hash, buffer, capacity, &len)` (since 0.2.0-dev.29.15, after `texture_rgba`; check `header.size >=
offsetof(KilnAssetsApi, blob_read_resident) + sizeof(void*)`): `blob_read` for callers off the game's threads. `blob_read`
asks the game's content-map accessor itself while the game has not opened its content index, which only the game's own
threads may do (loading can own the reader then); `blob_read_resident` answers `KILN_ERR_NOT_FOUND` until the game has opened
it, and is otherwise the same. Kiln.Items reads the game's texts with it (`Items.DisplayName`). Mods call it as `Assets.ReadResidentBlob` (since
0.2.0-dev.29.16, [above](#the-content-blob-catalog)). `texture_rgba` is not a managed API: Kiln.Ui draws the game's item
icons with it ([ui.md](../ui.md#item-icons-and-names)), and Kiln writes the pixels nowhere. The pure part (layouts, the level, the decoders) is `native/services/assets/texture_rgba.h`,
host-tested by `tests/test_texture_rgba.cpp` (`tests/run.sh`).

Since 0.2.0-dev.28 (check `header.size` before each): `blob_add_ex` / `blob_override_ex` are `blob_add` /
`blob_override` with the registration's origin (`KILN_BLOB_ORIGIN_MANAGED` or `_NATIVE_API`; anything else is
`KILN_ERR_INVALID_ARGUMENT`), and `blob_catalog_open` / `blob_catalog_read` / `blob_catalog_close` are the
[content blob catalog](#the-content-blob-catalog) (`KilnBlobCatalogInfo`, 32 bytes; `KilnBlobCatalogEntry`, 48 bytes;
statuses, reasons and result codes in the header). `blob_add` and `blob_override` tag `NATIVE_API`, `load_manifest`
tags `MANIFEST`.

### Loaded resources from tasks
Since 0.2.0-dev.30.3 (check `header.size >= offsetof(KilnAssetsApi, loaded_list) + sizeof(void*)`; capability
`assets.loaded`): `loaded_snapshot(owner, key, bytes, capacity, &required, &info)` and `loaded_list(owner, type, out,
capacity, &required, &info)` read the resources the game has loaded **now**, from any thread, on the exact game builds
only (kiln.engine's profile of the running exe and its resource layout; client 26430625 and dedicated server 26430253).
They are what kiln mode's `game.assets.get_loaded_resource` and `get_loaded_resources_by_type` stand on.
- **In a world only.** The game's resource service must be bound to the running world's item registry. In the main menu,
  and while a world loads or unloads, both answer `KILN_ERR_UNAVAILABLE` with `KilnLoadedInfo.status`
  `KILN_LOADED_NOT_READY`.
- **A copy, never a pointer.** A snapshot is copied twice and compared, then its key is looked up again: if anything
  moved meanwhile the answer is `KILN_LOADED_CHANGED` (ask again), never a torn or partial copy. A listing copies the
  game's resource index twice and compares the copies. Nothing is written and no engine gate is taken.
- **What the game reads.** A key kiln.assets serves (an override of a game resource, a mod's new resource) answers its
  served bytes with `KILN_LOADED_SERVED` in `info.flags`; a listing has the mods' new keys after the game's own, each
  once. `info.handle` is the game's 1-based handle of the key (0 for a mod's new resource).
- **Missing is not unavailable.** `KILN_ERR_NOT_FOUND` (`KILN_LOADED_MISSING`) means the service is ready and has no such
  key; a key looked up while the index changed is `KILN_LOADED_CHANGED`.
- **Buffers.** `KILN_ERR_BUFFER_TOO_SMALL` sets `*required` and `info.bytes` and copies nothing; sizes can change between
  calls, so ask again with the larger buffer. `KilnLoadedInfo` is 24 bytes; set `info.size` first.
- Bounds: a resource of at most 256 MiB (the profile's limit), a listing of at most the profile's 1,048,576 index entries
  plus the mods' new keys. A listing leaves out a key whose bytes are not committed, readable memory.

**Writing one scalar** (since 0.2.0-dev.30.3, after `loaded_list`; capability `assets.loaded_write`):
`loaded_scalar_compare_exchange(owner, key, expected_session, expected_full, resource_size, offset, desired, width, &reply)`
writes one naturally aligned 1, 2, 4 or 8-byte scalar of a loaded resource, only while the whole resource is still exactly
`expected_full` (a `loaded_snapshot`'s bytes) and the server world's session is still `expected_session`. One hold of
kiln.engine's write gate (the server world of a host or a dedicated server, between frames, as kiln.world's ECS writes)
with the content worker's lifetime guard borrowed from it: the resource looked up again, compared in full, its page made
writable for the one scalar, the scalar compare-exchanged, the whole resource compared again and the page protection put
back. `reply` is kiln.world's `KilnMutationReply` (set `reply.size`): `KILN_ECS_OK` written, `CONFLICT` the resource or the
scalar changed (nothing written), `STALE` another session (also one that began during the call), the resource moved or is
not `resource_size` bytes now, `BUSY` the gate was busy (try at a later step), `NOT_WRITABLE` a key kiln.assets serves (an
override or a mod's new resource: the game reads that copy, so change the mod's copy instead) or a `resource_size` over the
profile's limit. Since 0.2.0-dev.32.14 a key served by an override that keeps the game's layout
(`KILN_ASSET_PUT_GAME_LAYOUT`, in "How it runs" below) is written in the served copy the game reads. `expected_full` is then `loaded_snapshot`'s served bytes. kiln.assets compares them and the scalar under
its own lock, writes the scalar with one aligned store and records the write as usual. No engine gate is taken, because
the memory is Kiln's. A scalar in a word a Kiln layer set, past the game copy's size, or not a carried numeric scalar
stays `NOT_WRITABLE`; while carrying is parked (no world) or after the session changed it is `STALE`. Further
answers: `UNAVAILABLE` no exact profile, a joined client, no world, the gate or guard refused, or the scalar's page
is not one Kiln makes writable (a private committed read-only or read-write page of the content worker's data).
`UNCERTAIN` (the page protection could not be put back, the exchange faulted, or the resource changed during it) latches
every later write of the process: those answer `UNCERTAIN` with `KILN_ECS_WRITE_WHY_TARGET_LATCHED` and attempt nothing. Not a transaction: one scalar per call. Every committed write
is recorded with its owner, key, offset, width, session and a write id (the last 256 in `status`'s `"loadedWrites"`) and
logged in kiln.log.

**Naming who wrote** (since 0.2.0-dev.32, after `loaded_scalar_compare_exchange`; check
`header.size >= offsetof(KilnAssetsApi, loaded_write_records) + sizeof(void*)`):
`loaded_scalar_compare_exchange_named(owner, key, expected_session, expected_full, resource_size, offset, desired, width,
writer, field, &reply)` is the same write, whose record also names `writer` (who the write is for) and `field` (the
caller's own words for the field, for diagnostics). Each is up to 127 bytes of UTF-8 without a control character; an
empty `writer` names nobody, as the unnamed member. A name that is not such text is `KILN_ERR_INVALID_ARGUMENT` before
anything happens. The name is what the caller says, not a security claim. Kiln's interpreter of ShroudForge mods
(kiln-sfi, kiln mode) names each package's writes `shroudforge:<package id>`, so kiln.content's registry report names
that package on the field it changed at run time instead of "another writer" (see
[registry.md](registry.md)).
- `loaded_write_records(out, record_size, capacity, &required)` copies one `KilnLoadedWriteRecord` (336 bytes) per
  **place** (a resource's key, offset and width) for its newest committed write, oldest first: its id, owner, session,
  the place, the writer and field it named (`""` none), `after` (the value the newest write left) and `before` (the value
  its run began over: consecutive writes there by the same owner and writer, each over the value the one before left).
  Any other write starts a new record, an unnamed one too, so a place is named only while its newest writer named itself.
  `KILN_ERR_BUFFER_TOO_SMALL` sets `required` and copies nothing; `record_size` must be at least 336 (bytes past it are
  zeroed). A copy under kiln.assets' own lock, any thread, no call out.
- Records live for the process (the game keeps its loaded resources across worlds): at most 16,384 places, the place
  written longest ago dropped first (kiln.log says so once). `status`'s `"loadedWrites"` rows carry `"writer"` and
  `"field"` when a write named them, and kiln.log's line names them.

Adapted from ShroudForge by bonsaibauer, MIT (its loaded ResourceService reads and its guarded resource scalar update).
The portable part is
`native/services/assets/loaded.{h,cpp}` (the write records too: `WriteRecords`), host-tested over a fake engine by
`tests/test_loaded.cpp` (`tests/run.sh`, ASan and TSan; the CMake target `assets-loaded-test` builds the same test as a
Windows program).

## Icons for model overrides
The game's icons are baked: a `keen::UiTextureResource` per item GUID (BC7 256×256 with mips on client 26430625),
never drawn from the model at run time. So a mod that changes a model ships the matching icon:
- `{"kind": "icon", "guid": "<item GUID>", "file": "icons/x.png"}` in assets.json (or `Assets.RegisterIcon`) works for
  both kinds of item. For a **game item** kiln.assets retextures the item's own UiTextureResource (the PNG resized and
  encoded to its format; kiln.log "icon icons/cube_sword.png: 1d622bd9-… is a game item: its own icon texture is
  retextured"); at boot, before the resource service is up, the icon is registered as new and switched over when it
  appears. For a **new item** it is a new UiTextureResource (icon state `Served` once the UI cache knows it). New items
  whose icon is aliased to their base (kiln.content) follow a retextured base.
- A **default icon** made from the model: `tools/assets/render-icon.py MODEL.gltf OUT.png [--uv-colors …]` renders the
  same glTF the model was cooked from (orthographic three-quarter view, a weapon along +Y drawn diagonally, lit, with
  an outline and a soft shadow, transparent background, 256×256; pure Python). `--uv-colors 'u0,v0,u1,v1=#rrggbb;…'`
  colours triangles by the UV region they use (models that point into a game texture's regions). ModelSample's
  `build-assets.sh` renders its two icons with it.
- Registered after boot, a game item's retexture shows once the UI loads that texture again (the next start at the
  latest); put icons in assets.json.

## How it runs
- At boot (hooks on): kiln.assets hooks the resource service slots (`assets.resources`), the content reader and the
  async IO queue (`assets.content`), and on the client the UI texture cache's populate (`assets.ui_icons`). It adds one
  empty container (`kiln/data/assets/kiln-content.dat`) to the IO queue and answers reads of it from memory.
- Before the game unpacks its own resource data (`assets.resource_room`): the game reserves 490 MiB for it and never checks
  whether it fits, so a .kfc that data mods made larger ends the start. Kiln reads the need from the .kfc and makes the room
  larger when it can. If the hook or its settings are unavailable, Kiln can only report the default .kfc and warn
  when it would exceed the usual capacity. On a supported build kiln.log gives the need and capacity
  (`docs/re/resources.md`, section 9).
- `assets/assets.json` for every mod in the load order is applied before the game's UI builds, so boot-time icons and
  overrides are in place from the first frame. Mods come from the active profile (`kiln.profile`); `kiln/mods/*` is
  also scanned when there is no profile, or when the profile opts its drop-ins in (`dropins() & (1<<KIND_KILN)`), like
  Kiln.Host. Icons register immediately; a `resource`/`blob` entry registers and is served once the game opens its
  container (during resource-system init); a `texture` entry is queued at boot and applied when the resource service
  appears (it must read the vanilla texture first) — all still before the UI draws.
- A new resource gets a synthetic handle and joins its type's list; an override keeps the game's handle and swaps the
  bytes. A new content blob's hash is `SHA-256(bytes)[0:12]` + the size; an override reuses the game's hash. Textures
  and models work under that key. Shader code and streamed sounds are checked against the real `ContentHash`: VFX
  cooks compute it ([docs/re/vfx.md](../../re/vfx.md) §6.3), sounds are handled as below.
- **An override of a resource another mod made** works as one of a game resource does, in either load order: it is served in its
  place, under the handle the game has, and the resource is listed once. Among several overrides the order is the one for a game
  resource. The override removed, the first mod's bytes are served again; the mod that made the resource unloaded, the resource is
  gone and the override is skipped until a mod makes it again, then it applies to that one. The registry lists the mod that made it
  first (`beneath`) and the override above it (`served`), and kiln.log has a line that names both.
- **What the game has read already** it keeps, for a resource of its own and for one a mod made alike: the copy stays valid and
  unchanged, and the new bytes are used the next time the game reads the resource by its key or handle.
- Icons registered after boot become visible within a few UI frames (kiln.assets makes the cache refill once there is
  room). Overrides of a resource the game already uploaded (a UI texture, a streamed mesh) apply at the next load/
  eviction — so put visual overrides in assets.json.

### Sound blobs (0.2.0-dev.33.27)
The game's sound loader checks a streamed take's bytes against the `ContentHash` its SoundResource names, and drops the
sound without a line when they differ ([docs/re/audio.md](../../re/audio.md) 3.4). When a SoundResource that names a
blob Kiln serves is registered, kiln.assets serves the same bytes under the game's hash too and writes that hash into its
copy of the resource. Mods change nothing and cooked packages need no new cook; the SHA key still works for whoever uses
it, and removing the blob removes both. A resource may come before its blob: it is served with the game's hash from the
moment the blob is there.

A blob override of one of the **game's own** sounds (its hash, other bytes) cannot play: the game's SoundResource still names
the old hash, and the loader refuses the new bytes. Override the SoundResource instead, with a blob of your own; soundcook's
override takes do that.

kiln.log says once per blob what the game did with it: `assets: sound <key>: the game asked for its blob <hash>:
answered N of M bytes`, or a warning with the reason it will not play. Where the game reads Kiln's content file itself
(the I/O ring), Kiln cannot see the read and says that instead. Nothing is logged per play.

### The game's I/O ring (0.2.0-dev.32.37)

Since 0.2.0-dev.33.20 the Windows 11 client uses the [disk container](windows-content-and-controller.md#the-disk-container-assetsdisk_container)
by default. Kiln writes mod files into one file the game's I/O ring reads directly. Mods can add files after the
game opens it. The game can also load mod files from Kiln's memory through its `ReadFile` and completion-port queue.

- **Settings.** In kiln.json, `"assets": {"ioRing": "auto"}` and `"disk"` both request the disk container.
  To load from memory, set `"ioRing": "off"` and restart. Kiln then hides the ring from the game. With `"on"` the game
  keeps its ring without Kiln's container, so mod files can be missing. A valid `KILN_IORING` setting takes
  precedence ([client.md](../client.md#kilnjson-per-side)). Dedicated servers, Windows 10, Wine/Proton and
  `--disable-ioring` use the memory queue even with `"on"`.
- **Timing.** Kiln decides once after boot, at the game's first I/O ring lookup or the content queue's `AsyncIoCreate`,
  whichever comes first. By then Kiln knows about assets.json blobs, queued icons and textures, cooked effects,
  boot content and the materials reported by `KilnWorldTablesApi.defined_count`. Managed mods can register more
  files later in `OnLoad`.
- **If file setup fails**, Kiln follows the rules that `"auto"` used before 0.2.0-dev.33.20. It switches to memory
  when it already has files to serve, a loaded mod needed files before, or a mod is new or has changed version.
  This includes a downgrade. Otherwise the game keeps the ring and leaves Kiln's container out of its queue.
- **If the game refuses the queue or misses the file open**, the game has already chosen how to read. Kiln cannot
  switch to memory until the next start. Check `assets.disk_container` for the reason and restart with `"off"`.
- **Remembered mods.** Kiln keeps up to 512 mod IDs and the last version seen for up to 2048 mods in
  `kiln/state/ioring-mods.json`, shared by all profiles in the game folder. A version change clears the mod's
  entry until it registers files again. EMF mods count as `emf:<id>` in the load order. Mods of other hosted
  loaders absent from kiln.profile count while remembered. A missing or unreadable file makes every mod new.
  Deleting it is safe. If two starts share one folder, the last write wins.
- **Late files without a container.** When the game left Kiln's container out of the queue, registering a file still
  returns `KILN_OK`. Kiln remembers the mod and warns once per mod. Overrides keep the game's bytes, new blobs stay
  out of the content map and failed icons leave the base icon in place. Restart with `"auto"` or `"off"`.
  Content sync at join adds no blobs. An item's icon comes from a mod on the client. Kiln's own “Missing mod item”
  icon does not count toward the memory decision and keeps the base icon when the container is absent.
- **Diagnostics.** `I/O ring lookup hook installed, decision pending` reports only the startup hook. Look for
  `assets: I/O ring decision:` in kiln.log to see the choice and any setup failure. In `assets status`, the hooks
  object shows `ioRing` as `undecided`, `hidden` or `game`. With `game`, check `diskContainer` and `diskOpen`.
  Both are true when the game has opened Kiln's file and the queue is active.
- **Launcher memory estimate.** The launcher's per-mod RAM estimate in `crates/kiln-manage/src/memory_notice.rs`
  (`HoldPolicy::for_kiln_v1` and `disk_container_expected`) models this behavior: `.kiln` package bytes are freed after
  unpack, cooked blobs are counted as held in RAM only when the Windows 11 disk container is not active (Windows 10,
  Wine/Proton, Linux, dedicated servers, or `"ioRing": "off"`). Effect texture blobs follow the same rule on clients.
  Cooked resources stay in memory. Keep `HoldPolicy::for_kiln_v1` in sync if a later release stops holding cooked blobs in RAM on
  additional platforms.
- **Another DLL in the same imports (0.2.0-dev.33.13).** Kiln serves its container through five KERNEL32 imports of the
  game exe (`CreateFileW`, `CreateIoCompletionPort`, `ReadFile`, `CloseHandle`, `GetProcAddress`). Just before the game
  makes its kfc queue, Kiln checks each again (`native/services/assets/iat_reassert.h`): Kiln's hook stays; Windows' own
  function, put back over Kiln's hook (Ultimate ASI Loader loaded before Kiln does that), gets Kiln's hook back, which
  then calls Windows' function (one WARN naming the imports); another DLL's function is left alone (one WARN per import,
  naming the DLL). When the game made the queue without Kiln seeing it open Kiln's container, kiln.log says that another
  DLL replaced Kiln's `CreateFileW` hook (`Kiln never saw the game open its container`) instead of the I/O ring warning.
  The launcher loads Ultimate ASI Loader after Kiln (the shipped `ultimate-asi-loader-after-kiln` rule,
  [engines/README.md](../engines/README.md#closed-source-dll-mods)).

### Overrides that keep the game's layout (`KILN_ASSET_PUT_GAME_LAYOUT`, since 0.2.0-dev.32.14)
An override swaps the bytes behind the game's handle: the game's systems read Kiln's copy from then on. The game's own copy
stays loaded, and a writer that finds the resource through the resource service's own index still writes there: hosted
ShroudForge's guarded write (a Lua mod's `game.assets` write in a ShroudForge pack), a native DLL. Before 0.2.0-dev.32.14
such a write landed in a copy nothing read once Kiln served an override of the same resource. The player report (32.11):
UTL set 10 skill points per level, per Flame Altar root and per well, and only the level value worked. kiln.knowledge
serves its own copy of `GameKnowledgeResource` as soon as any Kiln mod has a knowledge record, so UTL's root and well
values went to the game's copy and the game kept counting 1 and 3.

A put with `KILN_ASSET_PUT_GAME_LAYOUT` (with `KILN_ASSET_PUT_OVERRIDE`) promises that the bytes keep the layout of the
game's copy. Below the game copy's size, every byte the put did not change means what it means there, and whatever moved
or is new lies past that size. Kiln's own layers are built that way: a copy of the bytes served before, values changed in
place, moved lists and new data appended. These layers carry the bit: kiln.content's resource patches, restart registry
fields and impact templates, kiln.knowledge's knowledge, journal and NPC tables and its templates (the shared build and
each mod's boot pack), and kiln.skills' tree. kiln.assets then keeps the served copy in step with the game's copy:
- **Words.** It compares complete 8-byte words from the resource's start, below both sizes. A partial trailing word is
  not carried: publishing it with `memcpy` would not guarantee an untorn scalar read.
- **Scalars only.** Only numeric scalars are carried: the bytes the resource's type in kiln.types marks as a bool,
  integer, float, enum or flag set, at the same place in the served copy and in the game's copy. The map follows the root
  struct's fields, static arrays, and blob arrays, optionals and variants through each copy's own headers. Blob offsets
  and counts, strings, GUIDs, object references and padding are never carried, so a carried word never points anywhere
  new and no multi-word structure changes under a reader. A word holds at most a few scalars; each is stored whole in one
  aligned 8-byte store. A blob header of the game's copy that changes ends carrying for the key ("layout" in the status).
  Without kiln.types for the type (`untyped`), only ranges a Kiln service declared scalar are carried: kiln.players
  declares the knowledge rewards' amounts (`kiln.internal.assets` `carry_scalars`, Kiln-internal).
- **Kiln's words.** A word is Kiln's when a layer changed it. The first served copy is compared with the game's copy
  when it is put. A later put is compared with the copy its layer composed from: the served copy that thread read through
  `resource_data` or `resource_read` before the put, else the copy served at the put. Each such read keeps a baseline:
  the copy's carried scalar words as the read saw them (12 bytes per word; only those words are ever stored into a served
  copy, so every other word still holds what the read saw). Reads of one copy between two stores into it share one
  baseline. A word the put left as its baseline had it (or as the copy holds it now: a carry between the read and the
  layer's use of the `resource_data` pointer) is not an edit: it keeps the claim it had and takes the value served now, so
  a carry between the layer's read and its put stays, however many words it changed. `resource_read` copies the bytes
  under the same lock as the baseline, so they are exactly the baseline. Only words the layer changed are claimed; a word edited to the last sampled game word releases its
  claim. Kiln's layers read and put on one thread (kiln.content's resource patches and restart registry fields,
  kiln.knowledge's boot packs, impact templates); kiln.skills composes from the game's own tree and puts the result, so
  its put is compared with the copy served at the put. Taking a later copy off restores the claims of the copy served
  again.
- **Carrying.** A thread looks every 250 ms. It calls the game's lookup, makes a fault-guarded copy and calls the lookup
  again. For every word that is not Kiln's and whose scalar bytes changed in the game's copy since the last look, it
  writes those bytes into the served copy with one aligned 8-byte store. A reader sees the old word or the new one.
- **Kiln's edit wins.** A changed word that a Kiln layer set keeps Kiln's value. kiln.log says so once per word: the key,
  the offset and "keeps Kiln's value". So a data pack's explicit `knowledge.skillPoints` edit still beats another mod's
  write of the same amount. Every amount the data pack leaves alone follows the other mod.
- **A reader can ask first.** kiln.players' 32-bit KnowledgePoints sum asks for its range before it adds
  (`kiln.internal.assets` `carry_now`, Kiln-internal). So the game's join check sees an amount written just before it,
  without waiting for the next pass. `carry_now` reads only its range, in 64 KiB chunks, and holds the carry lock for
  one chunk's merge at a time, so it never waits behind a whole pass.
- **Cost.** At most 4 MiB of scalar bytes per resource and 8 MiB over all carried resources: a resource past either is
  not carried, and kiln.log says so with the sizes. A pass reads at most 1 MiB of the game's copies, in chunks of at most
  64 KiB, round robin over the keys; the next pass goes on where the last one stopped. A resource whose game copy could
  not be read when it was first served reads its base from the same budget (at most half of it while other resources
  have chunks to look at), a part per pass, kept until the whole base is read; a game copy that moves or changes size
  meanwhile starts it again. A copy over 64 MiB is refused.
- **Lifetime.** Every read of the game's copy holds a lease. A stopping server or client world and the process's exit
  (kiln.assets' unload) park carrying: no new read lease is issued until a world starts again. The park waits at most
  250 ms for in-flight reads; a timeout logs a warning but does not cancel or pin those reads. Without world events
  (an older core), a read needs a running world, asked of the core
  before each read. A scalar write into a served copy re-checks the caller's session after it took the carry lock, and
  answers `STALE` while carrying is parked.
- **When it stops.** A game copy that moved (the game loaded it again), changed handle or changed size ends carrying
  for the key, as does a changed blob header in it. A live item put without the bit also ends carrying,
  for example a mod's own replacement in `assets.json`, `Assets.Override` or a Gate override: that copy is the mod's,
  not the game's with edits. Carrying stays off for that key for the process, and kiln.log says "no longer kept in step"
  with the key and the owner.
- **Status.** `status` lists the carried keys in `"carried"`: the size, the scalar bytes, Kiln's words, the words
  carried and kept, and the passes. It lists the stopped keys with the reason in `"carriedOff"`. `"carryState"` has
  `paused`, `worldStops`, `scalarBytes` and `scalarBytesMax`, `passBytes` and `openReads`. A pass that carried something
  is logged as "carried N word(s)", at info level for a key's first 8 passes and at debug level after that.
- **Not carried.** The layers' own bytes past the game copy's size. A table a layer moved past that size, such as
  kiln.knowledge's rebuilt knowledge maps (the `unlockedSkillPoints` values) or kiln.skills' node array: the game reads
  the moved copy, and a write to the old place in the game's copy changes nothing, as before. A new resource has no game
  copy, so it is never carried. An older kiln.assets ignores the bit.

**Limits.** Carrying is not a transaction across scalars: a reader can see one scalar of a pass carried and another not
yet. Only independent numeric values are carried, never a pointer, offset or count, so no reader follows a half-carried
structure. A layer that composes on one thread and puts on another, or from a copy it kept across a carry, is compared
with the copy served at the put: a carried value it copied unchanged is then still taken as its own if a carry changed
that word between. A different thread's unrelated read is never guessed to be the putting thread's baseline. A layer that
reads with `resource_data` and uses the pointer while a word is carried twice can still take the middle value for an
edit; `resource_read` has no such window.

Open reads are bounded without dropping history silently. There is one read per thread and resource; it goes when that
thread puts the resource, reads it again or ends, or the resource stops being carried. Past 1,024 open reads or 64 MiB of
baselines, the oldest reads are lost (logged, counted in `carryState.lostReads`). That thread's next put of the resource
without a read since is refused before anything is published: `resource_put` answers `KILN_ERR_UNAVAILABLE` and kiln.log
names the resource; the layer reads the resource again and puts again. Status shows `openReads`, `baselineBytes` and
`baselineBytesMax`.

The game-copy read is fault-guarded and its address and size are checked before and after. A lease is a drain counter,
not an engine allocation pin; the bounded stop wait alone does not prove the original allocation stays resident after a
timeout.

## Limits
- **Client only** for anything drawn (icons, textures, meshes). The dedicated server verifies the resource/content
  plumbing but shows nothing visual, and has no `RenderModel` at all.
- **Already-uploaded GPU resources** keep their old pixels/geometry until evicted; assets.json (boot) avoids the race.
  There is no forced reload of a live texture atlas entry in v1.
- **Formats**: encodes RGBA8/BGRA8, BC1, BC3, BC4, BC5, BC7. BC6H (HDR) and BC2 are not encoded. A retexture to an
  unsupported format fails with a logged reason.
- **The player's animation graph is reserved** for kiln.playeranim (GUID `21319e83-5087-4fff-8795-22997843649e`,
  `keen::anim_graph::runtime_graph::AnimationGraphResource2_0`, part 0), from process start, also when kiln.playeranim
  is off or has nothing to merge. `resource_put` answers `KILN_ERR_UNAVAILABLE` for it (and, once kiln.playeranim has
  put the merged graph, `resource_remove` too), an
  `assets.json` entry for it is refused at boot with a kiln.log line naming the key, and `Assets.Override` /
  `Assets.Register` throw `ArgumentException`. Add states in `assets/player-states.json` instead
  ([playeranim.md](playeranim.md)). `KILN_ASSET_PUT_PIN` is for native services only; kiln.playeranim is its one caller.
- **The villagers' graph** (`402df515-5965-4b01-a17b-17d482a91af4`) is not reserved: a mod may serve its own copy of it.
  Since 0.2.0-dev.33.33 kiln.playeranim makes its merge from the served bytes and pins it. The pin is taken over the mod's
  copy because it was made from the copy served at that moment (a pin made from anything else is refused as before); the mod's
  registration stays beneath it, and Registry Conflicts does not call the two rivals. The pin is there only in a start where
  a mod uses villager combat or villager states. In such a start the graph is settled before play, so a mod brings its own
  copy as a file of its package, not with `Assets.Override` from code: that one comes after the pin and is refused.
- **No save impact**: nothing is written to the game's files or the save; mod resources exist only while the mod runs.
  A removed mod's resources come off; items that referenced only a mod's resources fall back to the vanilla look/name.
- The merged content map the game is handed, and the per-type key lists it is given, are kept for the session: the game holds on to them.
  They are made again only when a blob, or a resource of that type, changes.
- What the hooks read is published as immutable indexes and freed once no reader can hold them (reader counts by epoch). A put adds to a
  small index of recent resources, and the main one is built again after 64 of them, so a put costs about the same however many resources
  are served: 3,097 template, sequence and perk clones put one at a time take 0.2 s, and the server stays at 1.3 GB.

## Tests and labs
```sh
export KILN_OUT=<build dir>
native/build.sh kiln-core kiln-proxy kiln-assets
dotnet build mods/tests/assets-test/AssetsTest.csproj -c Release -o $KILN_OUT/mods/assets-test --artifacts-path $KILN_OUT/dotnet
tools/lab/lab.sh new assets 26060 --save <savegame dir>
tools/deploy-server.sh ~/srv/enshrouded/labs/assets --policy any --samples
tools/lab/lab.sh start assets        # assets-test: 8 PASS, 0 FAIL (resources, blobs, overrides, dump)
```
Overrides that keep the game's layout (0.2.0-dev.32.14): `test_carry` in `native/services/assets/tests/run.sh` (host, the
real store and `carry.cpp` over the faked game and a faked kiln.types: claims against each layer's read, carrying,
Kiln's words, `carry_now`, scalar writes into the served copy, moved and unreadable copies, puts without the bit, the
scalar map and declared ranges, budgets, parking at a world stop). Lab: `out/served-knowledge-writes/lab` of the dev.32 wave
(UTL under hosted ShroudForge with a kiln.knowledge recipe record present).
The catalog (0.2.0-dev.28): `native/services/assets/tests/run.sh` (host, no game: provenance, the served winner,
`PASS assets.catalog-snapshot`); `managed/tests/Kiln.Api.Tests/BlobCatalogTests.cs` over the test kit's kiln.assets table
(`managed/Kiln.TestKit/Fakes/Assets`; not in a `KilnHarness` yet: see the note there); in a lab, before the start,
`python3 mods/tests/assets-test/catalog_fixture.py <lab> <lab>/kiln/data/assets-test/catalog-fixture.json` (the game's
index read by Kiln's own KFC reader), then assets-test logs `PASS assets.full-catalog`.
Client (icons, retextures, meshes): deploy with
`tools/client/client.sh deploy --real --policy any --mod $KILN_OUT/mods/asset-sample`.

## Manual test (client 26404966)
1. A new item's `assets.json` icon (AssetSample's Emberseal) shows its PNG in the backpack (tooltip
   "Emberseal — Materials — Level 5 Rare") and in the hand-crafting menu; NewItems' Glacier PNG shows on the hotbar,
   in the backpack and in the crafting menu. No "corrupted game ui texture" crash.
2. The Powder Ball T1 retexture (`010932d7-…`, BC7 256×256, 9 mips) shows the new image on the hotbar, in
   the backpack and on its crafting recipe.
3. ModelSample's RenderModel overrides render: the Bronze Sword shows the cube blade in hand, and the new
   Kiln Tower Sword (crafted from 1 twig) shows its stacked-block model.
4. Icons for model overrides: ModelSample's `"kind": "icon"` entries, rendered
   from the cooking glTF by `tools/assets/render-icon.py`. The Kiln Tower Sword (new) showed its tower icon in the
   crafting menu and on the hotbar; the Bronze Sword's own icon texture was retextured (seen through Frost Edge, a
   NewItems clone whose icon aliases to the Bronze Sword's texture, which showed the cube sword).
5. Open: the spiral handedness of the cube blade (the game camera stays behind the character; synthetic pointer moves
   don't rotate it), and unloading the mod in a live session.

`side`: `client` on an entry skips it on a dedicated server (soundcook writes it on sounds and cues, in the manifest the mod ships). A model's entries need no mark: a server skips them by their type.

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Assets.OverrideWaterTexture(slot, png)` → `Assets.ReadResource(new AssetKey(guid, "keen::RenderTextureResource", part))` with the GUID of the manifest example above and the slot's part from the table (the two listed builds): the cooked texture Kiln made from the PNG (BC4 or BC5), not the PNG itself.
