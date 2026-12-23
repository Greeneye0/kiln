# Assets (Kiln.Assets)

## AssetKey — A game content key: a resource GUID, a type and a part index.
- `AssetKey(Guid guid, string typeName, uint part = 0)` — A key by a reflection type name (e.g. "keen::RenderModel"); the hash is FNV-1a-32.
- `AssetKey(Guid guid, uint type, uint part = 0)` — A key from a resource GUID, an already hashed type and a part index.
- `Guid { get; } -> Guid` — The resource's GUID, in the game's byte order (the same as `Guid.ToByteArray`).
- `const ItemInfoType = 3050211173 -> uint` — The type hash of `keen::ItemInfo` (an item's data resource).
- `Part { get; } -> uint` — The part index; usually 0.
- `Type { get; } -> uint` — The type hash: FNV-1a-32 of the qualified reflection type name (like `keen::ItemInfo`).
- `const UiTextureType = 4192758167 -> uint` — The type hash of `keen::UiTextureResource` (an item or UI icon texture).

## AssetLayer `1.0.0` — One layer of an asset in the asset registry: who serves bytes for it and how (`Assets.Registry`).
- `AssetLayer(string Who, string? Mod, int Generation, string Via, string Origin, string Source, bool Served, string? State)`
- `Generation { get; init; } -> int` — The owner's generation (0: a mod built before the Gate).
- `Mod { get; init; } -> string?` — The mod the layer is for (a VFX block's, a manifest's), or null.
- `Origin { get; init; } -> string` — Where from: manifest, managed (a Kiln.Assets blob call), api (any other call of the kiln.assets table), gate, kiln.
- `Served { get; init; } -> bool` — True for the layer whose bytes the game gets (the last registration).
- `Source { get; init; } -> string` — What gave the bytes: `file:<path>`, code, kiln, or the asset a Gate override names.
- `State { get; init; } -> string?` — Null when served; beneath, pending (until the game's resources are up), skipped: ..., refused: ...
- `Via { get; init; } -> string` — How it was registered: resource, blob, icon, texture, pin, gate, ref, or the assets.json kind.
- `Who { get; init; } -> string` — The owner's label: a mod, a Kiln service (`kiln.vfx`), a hosted package (`emf:<mod>`).

## AssetRegistryRow `1.0.0` — One asset of the asset registry: a reference to a game's or a mod's asset with every layer on it (DESIGN 6.1).
- `AssetRegistryRow(string Id, string Kind, bool Game, string Source, string? Winner, IReadOnlyList<AssetLayer> Layers, IReadOnlyList<string> UsedBy)`
- `Game { get; init; } -> bool` — True when the game has the asset (the layers override it).
- `Id { get; init; } -> string` — The asset id (`game:texture/<id>`, `game:resource.<type>/<id>`, `<mod>:vfx/<block>`, `game:blob/<hash>`).
- `Kind { get; init; } -> string` — model, texture, material, sound, vfx, animation, impactProgram, icon, uiImage, resource or blob.
- `Layers { get; init; } -> IReadOnlyList<AssetLayer>` — Every layer, in the order kiln.assets keeps them (the last served one wins).
- `Source { get; init; } -> string` — Where the served bytes come from: game, file, code or kiln.
- `UsedBy { get; init; } -> IReadOnlyList<string>` — What Kiln knows references the asset (declared references, other assets' overrides).
- `Winner { get; init; } -> string?` — The served layer's mod (or owner), or null when none is served yet.

## Assets — Mod resources, overrides, icons and retextures (`kiln.assets`).
- `static AddBlob(byte[] bytes) -> ContentHash` — Add a new blob; the returned hash goes into a resource's content reference. kiln.assets records it as a managed...
- `static Available { get; } -> bool` — True when kiln.assets is loaded and its hooks are on (a verified build or policy "any"; capability `kiln.assets`).
- `static Dump(string spec) -> string` — Write resources / blobs to \<game>/kiln/data/assets/dump/.
- `static IconStateOf(Guid itemGuid) -> IconState` — The UI state of an icon: used by content code to decide whether to alias to a base item.
- `static ListAllBlobs() -> IReadOnlyList<BlobEntry>` — The blobs every mod has supplied through this class (see `Assets.ListBlobs`), oldest first.
- `static ListBlobs() -> IReadOnlyList<BlobEntry>` — The content blobs this mod added with `Assets.AddBlob` or overrode with `Assets.OverrideBlob` and has not removed...
- `static ListResources(uint type) -> AssetKey[]` — Every key of a type (the game's plus new ones).
- `static LoadManifest(string modDirectory) -> string` — Register every entry of a mod folder's assets/assets.json under this mod.
- `static OpenBlobCatalog(BlobCatalogMode mode = BlobCatalogMode.RequireComplete) -> BlobCatalogOpenResult` `0.2.3` — A snapshot of every content blob the game serves: the game's own content index and every live registration...
- `static Override(AssetKey key, byte[] bytes) -> void` — Override a resource's bytes for the session: the game's own, or one a mod registered.
- `static OverrideBlob(ContentHash hash, byte[] bytes) -> void` — Serve 'bytes' instead of the game's blob 'hash' (bytes.Length must equal hash.Size).
- `static OverrideTexture(AssetKey key, byte[] png) -> void` — Override a texture resource's pixels with a PNG, encoded to the texture's own format.
- `static OverrideWaterTexture(WaterTextureSlot slot, byte[] png) -> void` `0.2.63` — Replace one shared water texture with a PNG for all water on this client.
- `static ReadBlob(ContentHash hash) -> byte[]?` `0.2.3` — The bytes the game reads for a content blob now: a registration's, else the game's own from its container...
- `static ReadResidentBlob(ContentHash hash) -> byte[]?` `0.2.8` — `Assets.ReadBlob` for any thread, a worker or a task included: the bytes of a resident content blob, without ever...
- `static ReadResource(AssetKey key) -> byte[]?` — The bytes the game gets for 'key' now (an override if any, else the game's own), or null if absent.
- `static Reflect(AssetKey key) -> ReflectedResource?` — The resource as a reflected struct: read any field by path, change one copy-on-write (see `ReflectedResource`).
- `static Register(AssetKey key, byte[] bytes, bool? mustBeNew = null) -> void` — Serve 'bytes' for 'key'. mode: null = either, true = must be new, false = must override a game resource.
- `static RegisterIcon(Guid itemGuid, byte[] png) -> void` — Register a PNG as the inventory / crafting icon of the item with this GUID.
- `static RegisterIcon(Guid itemGuid, string pngPath) -> void` — Register an icon from a PNG file (absolute, or relative to \<game>/kiln).
- `static Registry() -> IReadOnlyList<AssetRegistryRow>` `1.0.0` — The asset registry's entries (`Assets.RegistryJson`, typed): every asset some mod or Kiln service layers, in id order.
- `static RegistryEntry(string assetId) -> AssetRegistryRow?` `1.0.0` — One asset of the registry by its id (`game:texture/<id>`, `<mod>:vfx/<block>`), or null when nothing layers it.
- `static RegistryJson() -> string` `1.0.0` — The asset registry as registry.json's `assets` member has it (docs/kiln/modding/registries/assets.md): every asset...
- `static RemoveBlob(ContentHash hash) -> void` — Takes the calling mod's blob or override of `hash` off.
- `static RemoveIcon(Guid itemGuid) -> void` — Remove this mod's icon for a GUID.
- `static RemoveResource(AssetKey key) -> void` — Remove this mod's resource / override for a key.
- `static Status() -> string` — A JSON status string (hooks, counts, container, reads).
- `static TypeHash(string name) -> uint` — FNV-1a-32 of a reflection type name, e.g. "keen::UiTextureResource".

## AssetsCatalogChange `0.2.3` — What changed the catalog (`AssetsCatalogChangedEvent.Reason`).
enum: None, Ready, Registration, Remove, Revoke

## AssetsCatalogChangedEvent `0.2.3` — The content blob catalog changed: a blob was registered or a registration removed, a mod's registrations went with it, or the game's content index became readable.
- `Generation { get; } -> ulong` — The catalog's generation now (`BlobCatalogInfo.Generation` of a snapshot opened now).
- `Reason { get; } -> AssetsCatalogChange` — The last change.

## BlobCatalogEntry `0.2.3` — One content blob of a catalog snapshot.
- `BlobCatalogEntry(ContentHash ContentHash, BlobOrigins Origins, BlobOrigins SelectedOrigin, ulong Owner, ulong Sequence, bool Overridden)`
- `ContentHash { get; init; } -> ContentHash` — The blob's hash.
- `Origins { get; init; } -> BlobOrigins` — Every origin contributing it: `BlobOrigins.Game` when the game's index lists it (also when a mod overrides it), plus...
- `Overridden { get; init; } -> bool` — The game lists the hash and a registration's bytes are served in place of the game's.
- `Owner { get; init; } -> ulong` — The served registration's native owner; 0 for the game's own.
- `SelectedOrigin { get; init; } -> BlobOrigins` — Whose bytes are served now: one origin; `BlobOrigins.Game` for the game's own.
- `Sequence { get; init; } -> ulong` — The served registration's number (kiln.assets counts every registration); 0 for the game's own.

## BlobCatalogInfo `0.2.3` — A catalog snapshot's header (`BlobCatalogSnapshot.Info`), or why an open was refused (`BlobCatalogOpenResult.Info`).
- `BlobCatalogInfo(ulong Generation, ulong Total, BlobCatalogStatus Status, bool GameComplete, bool RegistrationsComplete, BlobCatalogReason Reason)`
- `GameComplete { get; init; } -> bool` — The game's whole content index is in it.
- `Generation { get; init; } -> ulong` — The catalog's generation the snapshot was built at; it moves on every registration, removal, mod unload and...
- `Reason { get; init; } -> BlobCatalogReason` — Why it was refused; `BlobCatalogReason.None` with a snapshot.
- `RegistrationsComplete { get; init; } -> bool` — Every live registration is in it.
- `Status { get; init; } -> BlobCatalogStatus` — Complete, incomplete, or why there is no snapshot.
- `Total { get; init; } -> ulong` — Entries in the snapshot; 0 without one.

## BlobCatalogMode `0.2.3` — What `Assets.OpenBlobCatalog` builds.
enum: RequireComplete, RegistrationsOnly

## BlobCatalogOpenResult `0.2.3` — What `Assets.OpenBlobCatalog` answered: a snapshot, or (`BlobCatalogOpenResult.Ok` false) a budget refusal with its reason.
- `BlobCatalogOpenResult(bool Ok, string? Reason, BlobCatalogSnapshot? Snapshot, BlobCatalogInfo Info)`
- `Info { get; init; } -> BlobCatalogInfo` — The snapshot's header, or the refusal's status and reason.
- `Ok { get; init; } -> bool` — A snapshot was opened.
- `Reason { get; init; } -> string?` — Why not, in words; null when `BlobCatalogOpenResult.Ok`.
- `Snapshot { get; init; } -> BlobCatalogSnapshot?` — The snapshot (dispose it); null when not `BlobCatalogOpenResult.Ok`.

## BlobCatalogReason `0.2.3` — Why a catalog open was refused (`BlobCatalogInfo.Reason`).
enum: None, GameNotReady, UnreadableMap, EntryBudget, MemoryBudget, UnsupportedTable

## BlobCatalogSnapshot `0.2.3` — An immutable snapshot of the content blob catalog: it never changes, whatever is registered after it was opened (open a new one to see that).
- `Dispose() -> void` — Closes the snapshot.
- `Info { get; } -> BlobCatalogInfo` — The snapshot's header: generation, total, status and completeness.
- `const MaxPage = 256 -> int` — The most entries `BlobCatalogSnapshot.ReadPage` copies at once.
- `ReadPage(ulong first, int capacity = 256) -> IReadOnlyList<BlobCatalogEntry>` — Entries `first` onward, at most `capacity`, sorted by (size, hash0, hash1, hash2): bounded copies, never borrowed...
- `Total { get; } -> ulong` — Entries in the snapshot.

## BlobCatalogStatus `0.2.3` — What a catalog open answered (`BlobCatalogInfo.Status`).
enum: Complete, Incomplete, NotReady, LimitExceeded, Unavailable

## BlobEntry — A content blob a mod supplied through `Assets` (see `Assets.ListBlobs`).
- `BlobEntry()`
- `BlobEntry(ContentHash Hash, BlobKind Kind, string Mod)`
- `Hash { get; init; } -> ContentHash` — The blob's content hash.
- `Kind { get; init; } -> BlobKind` — New blob, or an override of the game's.
- `Mod { get; init; } -> string` — The id of the mod that supplied it.

## BlobKind — How a mod supplied a content blob: new bytes under a new hash, or bytes served instead of the game's blob.
enum: Added, Override

## BlobOrigins `0.2.3` — Where the bytes of a content blob come from (`BlobCatalogEntry.Origins`).
enum: None, Game, Manifest, Managed, NativeApi

## ContentHash — A content blob hash (keen::ContentHash): the identity of a streamed blob (texture pixels, mesh data).
- `Equals(ContentHash other) -> bool` — True when size and all three hash words are equal.
- `H0 { get; } -> uint` — The first 32-bit word of the blob's hash.
- `H1 { get; } -> uint` — The second 32-bit word of the blob's hash.
- `H2 { get; } -> uint` — The third 32-bit word of the blob's hash.
- `static operator !=(ContentHash a, ContentHash b) -> bool` — True when the hashes differ.
- `static operator ==(ContentHash a, ContentHash b) -> bool` — True when both hashes are equal.
- `Size { get; } -> uint` — The blob's size in bytes.

## IconState — The UI state of a registered icon (see `Assets.IconStateOf`).
enum: None, Pending, Served, Failed

## WaterTextureSlot `0.2.63` — A shared water texture on this client.
enum: Caustics, WaveNormal, FlowNormal, FlowMask, WaterfallNormal, WaterfallMask, ShorelineNormal, ShorelineMask, ShorelineWave
