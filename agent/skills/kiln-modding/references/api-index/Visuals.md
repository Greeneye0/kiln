# Visuals (Kiln.Visuals)

## Appearance `1.0.0` — A character's look on the server world: what the game draws (`CharacterLook`) and Kiln's look overlay for what the game's own lists don't have.
- `static ClientOf(EntityId character) -> CharacterLook?` — The look the player's own game holds for a character: the local player's or any other the game draws, also for a...
- `static GameLook(EntityId character) -> CharacterLook?` — The look the game's bytes hold (what players without Kiln see).
- `static Of(EntityId character) -> CharacterLook?` — The character's look as players with Kiln see it: the game's look with the overlay over it.
- `static Set(EntityId character, CharacterLook look) -> bool` — Gives the character `look`: `CharacterLookChangingEvent` (source `LookChangeSource.Mod`) first, then the game's...

## BodyPartInfo `1.0.0` — One humanoid body part on the existing player rig: either one of the game's own body parts (including hairstyles and beards) or a custom part registered by a mod...
- `BlockKey { get; } -> string?` — The mod's block key (`mod-id:part-name`) when `BodyPartInfo.IsMod` is true; null for game parts.
- `DebugName { get; } -> string` — The game item's debug name (for example `VC_Body_Chest_Male_04_elder`), or empty when unknown.
- `DisplayName { get; } -> string` — The part's readable name, never null or empty.
- `Id { get; } -> LookItemRef` — The item representing this body part.
- `IsMod { get; } -> bool` — True when a mod registered this part; false for one of the game's own body parts.
- `Number { get; } -> int` — The 1-based number of this part in its slot's game list (0 for mod parts or unlisted game parts).
- `Part { get; } -> BodyPartSlot` — Which humanoid body slot this part occupies on the player rig.

## BodyPartSlot `1.0.0` — One of the 15 humanoid body-part slots on the existing player rig (matching the game's `BodyPart_*` visual slots).
enum: Head, Hair, EyeBrow, Beard, Neck, Collar, Chest, Waist, Crotch, UpperArms, LowerArms, Hands, UpperLegs, LowerLegs, Feet

## BodyPartsShownEvent `1.0.0` — The parts a character shows on this PC changed: the server's list, or a `BodyPlaces.TryOn`.
- `Character { get; } -> EntityId` — The character's entity.
- `DisplayName { get; } -> string` — A short description, never empty.
- `HiddenRegions { get; } -> IReadOnlyList<BodyRegionRef>` — The regions of its body that are hidden now.
- `Parts { get; } -> IReadOnlyDictionary<BodyPlaceRef, PlacedPart>` — What it shows in mods' places now.
- `TryOn { get; } -> bool` — True while a `BodyPlaces.TryOn` of this PC is over what the character wears.

## BodyPlaceInfo `1.0.0` — A place mods can put parts in.
- `Description { get; } -> string?` — The block's `Description`; null: none.
- `DisplayName { get; } -> string` — The block's `Name`.
- `ModId { get; } -> string` — The mod that makes the place.
- `Parts { get; } -> IReadOnlyList<PlacedPartInfo>` — The parts of every loaded mod that go in it, in the order their mods defined them.
- `Place { get; } -> BodyPlaceRef` — The place.
- `Unlock { get; } -> LookUnlock` — Who may pick something for it in Kiln's pickers.

## BodyPlaceRef `1.0.0` — A place on the character that holds one part, by its full name (`mod-id:name`).
- `BodyPlaceRef()`
- `BodyPlaceRef(string Key)`
- `DisplayName { get; } -> string` — The place's name as players read it, never null or empty: the block's `Name`, else one made from the full name.
- `static implicit operator BodyPlaceRef(string key) -> BodyPlaceRef` — The place with this full name.
- `Key { get; init; } -> string` — The full name.

## BodyPlaces `1.0.0` — Parts of a mod's own on the player character, any number of them: a mod makes places (`BodyPlaceBlock`), a `BodyPartBlock` with a `Place` goes in one, and every place...
- `static All { get; } -> IReadOnlyList<BodyPlaceInfo>` — Every place of the loaded mods, by name.
- `const Capability = "visuals.body_places" -> string` — The capability a game client needs to draw parts in places.
- `static Clear(EntityId character, BodyPlaceRef place) -> bool` — Empties a place of a player or villager: saved and sent.
- `static ClearAll(EntityId character) -> bool` — Empties every place of a player or villager, those of mods that aren't loaded too.
- `static EndTryOn(EntityId character) -> void` — Takes back every mod's `BodyPlaces.TryOn` on a character.
- `static EndTryOnAt(EntityId character, BodyPlaceRef place) -> bool` — Takes back this mod's `BodyPlaces.TryOn` in one place, even a choice to show it empty.
- `static Find(string name) -> BodyPlaceInfo?` — A place by its full name, or by a block name only one mod uses; null: none.
- `static FindPart(string name) -> PlacedPartInfo?` — A part for a place by its block (`mod-id:name`), or by a block name only one mod uses; null: none.
- `static Of(EntityId character) -> IReadOnlyDictionary<BodyPlaceRef, PlacedPart>` — What a character wears in mods' places: on the server (and the host) what is saved, on a joined client what the...
- `static PartsFor(BodyPlaceRef place) -> IReadOnlyList<PlacedPartInfo>` — The parts that go in a place.
- `static Set(EntityId character, BodyPlaceRef place, LookItemRef part, PartColors? colors = null) -> bool` — Puts a part in a place of a player or villager, over what was there: saved, and sent to players who have Kiln.
- `static Set(EntityId character, BodyPlaceRef place, string part, PartColors? colors = null) -> bool` — As `BodyPlaces.Set`, the part by its block.
- `static StateOf(EntityId character, BodyPlaceRef place) -> PlacedPartState` — Whether the part in a place is drawn on this PC now, and if not, why.
- `static TriedOn(EntityId character) -> IReadOnlyDictionary<BodyPlaceRef, PlacedPart?>` — What `BodyPlaces.TryOn` has over what a character wears on this PC, by place: the part tried there, or null for a...
- `static TryOn(EntityId character, BodyPlaceRef place, LookItemRef? part, PartColors? colors = null) -> bool` — Draws a part on this PC only, over what the character wears.

## BodyProportions `1.0.0` — Sizes of parts of a character's body, on top of `BodyShape.Height` (it is `BodyShape.Proportions`).
- `Arms { get; init; } -> BoneSize?` — Both arms, without the hands (the group `Arms`).
- `Bones { get; init; } -> IReadOnlyDictionary<string, BoneSize>` — Single bones and groups by name: a bone is `j40` or `j17_Head`, as `kiln skeleton player` writes it; a group is one...
- `DisplayName { get; } -> string` — A short description, never null or empty: every part and bone given ("legs (length 0.75, thickness 1.3)"), or "The...
- `Feet { get; init; } -> BoneSize?` — Both feet: the toes' bones (the group `Feet`).
- `Hands { get; init; } -> BoneSize?` — Both hands with their fingers (the group `Hands`).
- `Head { get; init; } -> BoneSize?` — The head and everything on it (the group `Head`).
- `IsNormal { get; } -> bool` — True when every size given is the game's (1, 1), or none is given.
- `Legs { get; init; } -> BoneSize?` — Both legs, without the feet (the group `Legs`).
- `Neck { get; init; } -> BoneSize?` — The neck (the group `Neck`).
- `Torso { get; init; } -> BoneSize?` — The spine and the shoulders (the groups `Spine` and `Shoulders`).

## BodyRegionInfo `1.0.0` — A region a mod describes.
- `DisplayName { get; } -> string` — The block's `Name`.
- `ModId { get; } -> string` — The mod that describes it.
- `Of { get; } -> BodyPartSlot` — The body slot it is a part of.
- `Region { get; } -> BodyRegionRef` — The region.

## BodyRegionRef `1.0.0` — A region of the game's own body that can be hidden, by its full name (`mod-id:name`).
- `BodyRegionRef()`
- `BodyRegionRef(string Key)`
- `DisplayName { get; } -> string` — The region's name as players read it, never null or empty.
- `static implicit operator BodyRegionRef(string key) -> BodyRegionRef` — The region with this full name.
- `Key { get; init; } -> string` — The full name.

## BodyRegions `1.0.0` — Regions of the game's own body hidden on a character (ears under a hat of one's own, for example), with or without a part.
- `static All { get; } -> IReadOnlyList<BodyRegionInfo>` — Every region of the loaded mods, by name.
- `const Capability = "visuals.body_regions" -> string` — The capability a game client needs to hide regions.
- `static Find(string name) -> BodyRegionInfo?` — A region by its full name, or by a block name only one mod uses; null: none.
- `static HiddenOn(EntityId character) -> IReadOnlyList<HiddenRegion>` — The regions hidden on a character, asked for by code and by worn parts, each with who asks.
- `static Hide(EntityId character, BodyRegionRef region) -> bool` — Hides a region on a player or villager: saved, and sent to players who have Kiln.
- `static Show(EntityId character, BodyRegionRef region) -> bool` — Takes back `BodyRegions.Hide`.

## BodyShape `1.0.0` — A character's body shape: the factors it is drawn and moves with.
- `Camera { get; init; } -> float?` — The factor of the local player's 3C camera pivot height, local shoulder offset and distance; null follows...
- `Colliders { get; init; } -> float?` — The factor of the character's server hit/push colliders and movement collider width/height; null follows...
- `DisplayName { get; } -> string` — A short description, never null or empty: "Normal size", or the height, every factor given and the proportions...
- `Height { get; init; } -> float` — The body's size factor: the drawn body, its worn gear and held items scale by it (on every axis, about the...
- `IsNormal { get; } -> bool` — True when every factor is 1 (as given, or through `BodyShape.Height`) and `BodyShape.Proportions` are the game's...
- `Labels { get; init; } -> float?` — The factor of the heights the game draws a character's nameplate, health bar and interaction prompt at; null follows...
- `static Normal { get; } -> BodyShape` — The game's size: every factor 1.
- `Proportions { get; init; } -> BodyProportions?` — The length and thickness of parts of the body and of single bones, on top of `BodyShape.Height`.
- `Step { get; init; } -> float?` — The factor of the height the character steps up over voxels and props; null follows `BodyShape.Height`.
- `static Uniform(float factor) -> BodyShape` — A shape with every factor `factor` (`BodyShape.Height` only; the rest follow it).
- `Width { get; init; } -> float?` — How wide the body is, null following `BodyShape.Height`.

## BodyType `1.0.0` — The body a character is drawn with: the game's `keen::Gender`, picked in the creator's preset tab ("Body type").
enum: Female, Male

## BoneClipEndedEvent `1.0.0` — A clip on a character was stopped or reached its end; it fades out from now, so it is still drawn for its fade.
- `Character { get; } -> EntityId` — The character.
- `Clip { get; } -> string` — The clip's full name, `mod:clip`.
- `DisplayName { get; } -> string` — The clip's name as players read it, never empty.
- `Involves(EntityId entity) -> bool`

## BoneClipInfo `1.0.0` — A bone clip of a loaded mod (`CharacterBones.Clips`).
- `Bones { get; } -> IReadOnlyList<string>` — The names of the bones it moves (the player's by `j17` names, a set's own as the glTF file has them).
- `DisplayName { get; } -> string` — The clip's name as players read it, never empty.
- `Loop { get; } -> bool` — True when it starts over at its end.
- `Mod { get; } -> string` — The mod that made it.
- `Name { get; } -> string` — The clip's full name, `mod:clip`: what `CharacterBones.Play` takes.
- `Seconds { get; } -> float` — The clip's length in seconds, at speed 1.
- `Set { get; } -> string` — The full name of the bone set it moves, `mod:set`; "" when it moves the player's bones only.

## BoneClipStartedEvent `1.0.0` — A clip started on a character: by `CharacterBones.Play`, a block's `while`, or (on a joined client) by the server's say, also for clips that already played when this...
- `Character { get; } -> EntityId` — The character.
- `Clip { get; } -> string` — The clip's full name, `mod:clip`.
- `DisplayName { get; } -> string` — The clip's name as players read it, never empty.
- `Involves(EntityId entity) -> bool`

## BonePlayOptions `1.0.0` — How `CharacterBones.Play` plays a clip, where it differs from the clip's block.
- `Fade { get; init; } -> float?` — Seconds in and out.
- `Place { get; init; } -> float?` — A place of the clip, 0 to 1, to hold it at (`CharacterBones.SetPlace`).
- `Speed { get; init; } -> float?` — Speed, 0 or more (1 is as made; 0 stands at the first picture: hold another with `BonePlayOptions.Place`).
- `Weight { get; init; } -> float?` — How much of the clip applies, 0 to 1.

## BoneSetInfo `1.0.0` — A bone set of a loaded mod: the bones it adds to the player's skeleton (`CharacterBones.Sets`).
- `Bones { get; } -> IReadOnlyList<string>` — The names of its own bones, as the glTF file has them.
- `DisplayName { get; } -> string` — The set's name as players read it, never empty.
- `Lines { get; } -> IReadOnlyList<SwingingLine>` — The lines of its bones the game swings by itself, each with its wind (`Visuals.LineWindCapability` says whether this...
- `Mod { get; } -> string` — The mod that made it.
- `Name { get; } -> string` — The set's full name, `mod:set`.

## BoneSize `1.0.0` — The length and thickness of one part of the body or of one bone, as factors of the game's: 1 is the game's.
- `BoneSize(float Length = 1, float Thickness = 1)`
- `DisplayName { get; } -> string` — A short description, never null or empty ("length 0.75, thickness 1.3").
- `Length { get; init; } -> float` — Along the bone: how far the bones that follow it sit from it, as a factor of the game's.
- `Thickness { get; init; } -> float` — Across the bone: how thick the body is drawn around it, and how far out to its sides the bones that follow sit, as a...

## BoneTurn `1.0.0` — A bone's turn, place and size by code, relative to its rest (a set's own bones) or to the game's pose (the player's).
- `static Euler(float x, float y, float z) -> BoneTurn` — A turn of `x`, `y` and `z` degrees about the bone's own axes, added to the pose: Z first, then X, then Y.
- `Offset { get; init; } -> Vector3?` — A move in the parent's frame, metres, each number from -1000 to 1000.
- `Replaces { get; init; } -> bool` — True: the turn, place and size given replace the pose's instead of being added to it.
- `Rotation { get; init; } -> Quaternion?` — The turn, in the bone's own frame: added to the pose (or instead of it with `BoneTurn.Replaces`).
- `Scale { get; init; } -> Vector3?` — A factor of the size, per axis, each from -1000 to 1000.
- `static To(Quaternion direction) -> BoneTurn` — The bone turned exactly to `direction` (relative to its parent), instead of the pose's turn.
- `Weight { get; init; } -> float` — How much of it applies, 0 to 1.

## CharacterBody `1.0.0` — A character's body shape (`BodyShape`) on the server world: read it, set it, put it back to normal.
- `const DrawnCapability = "visuals.body_scale" -> string` — The capability of drawing a body's size on this game: `visuals.body_scale` (a Kiln client, or a host's own client...
- `const LabelsCapability = "visuals.body_labels" -> string` — The capability of moving a body's nameplate, health bar and prompt heights on this game: `visuals.body_labels`...
- `static Of(EntityId character) -> BodyShape?` — The character's body shape (`BodyShape.Normal` when Kiln holds none).
- `const ProportionsCapability = "visuals.body_proportions" -> string` — The capability of drawing a body's `BodyShape.Proportions` and `BodyShape.Width` on this game...
- `static Reset(EntityId character) -> bool` — Puts the character back to the game's size: `CharacterBody.Set` with `BodyShape.Normal`.
- `static Set(EntityId character, BodyShape shape) -> bool` — Gives the character `shape`, as `Appearance.Set` with the character's look and this shape...

## CharacterBones `1.0.0` — The bones of the player character: the sets and clips of the loaded mods, what a character plays, and turns by code.
- `static Clear(EntityId character, string bone) -> bool` — Takes this mod's turns off a bone or group.
- `static ClearAll(EntityId character) -> void` — Takes all of this mod's turns off a character.
- `static Clips { get; } -> IReadOnlyList<BoneClipInfo>` — The bone clips of the loaded mods.
- `static Drawn(EntityId character, string bone) -> DrawnBone?` — Where one bone of a character was drawn last on this PC.
- `const LayerCapability = "visuals.bone_layer" -> string` — Capability row for clips and turns on the player's own bones.
- `static Of(EntityId character, string bone) -> IReadOnlyList<(string Mod, BoneTurn Turn)>` — Every mod's turns on a bone (or on the bones of a group), in the order they apply.
- `const OwnBonesCapability = "visuals.own_bones" -> string` — Capability row for drawing the bones of a mod's own sets.
- `static Play(EntityId character, string clip, BonePlayOptions? options = null) -> bool` — Starts a clip on a character for everyone who has Kiln.
- `static Playing(EntityId character) -> IReadOnlyList<PlayingBoneClip>` — The clips a character plays, in the order they apply (by the block's `order`, then mod and name); clips that are...
- `static Set(EntityId character, string bone, BoneTurn turn) -> bool` — Turns a bone or group on this PC until changed, cleared, the mod unloads or the character leaves this client's world.
- `static SetPlace(EntityId character, string clip, float place) -> bool` — Puts a clip at a place, 0 to 1, and holds it there (starting it when it does not play): one number for everyone...
- `static Sets { get; } -> IReadOnlyList<BoneSetInfo>` — The bone sets of the loaded mods.
- `static Stop(EntityId character, string clip, float? fade = null) -> bool` — Stops a clip on a character; it fades out.

## CharacterCatalog `1.0.0` — The character look lists, in the creator's order: presets, skin, hair, eye and eyebrow colours, voices, hairstyles and beards, with their names; after the game's...
- `static AllColors { get; } -> IReadOnlyList<CharacterColorInfo>` — Every colour preset the game has, the creator's lists first, then the mods' colours.
- `static AllParts { get; } -> IReadOnlyList<BodyPartInfo>` — Every humanoid body part across all 15 slots: the game's body parts (in slot order) followed by any custom body...
- `static BeardColors { get; } -> IReadOnlyList<CharacterColorInfo>` — The colours a beard is offered in: the creator's hair colours (its beard tab lists them), then the mods' hair...
- `static Beards { get; } -> IReadOnlyList<LookItemInfo>` — The creator's beards, in its order, then the mods' (`BeardBlock`).
- `static Color(CharacterColorRef id) -> CharacterColorInfo?` — The colour preset with this id (the game's or a mod's), or null when there is none.
- `static EyeBrowColors { get; } -> IReadOnlyList<CharacterColorInfo>` — The creator's eyebrow colours, in its order, then the mods'.
- `static EyeColors { get; } -> IReadOnlyList<CharacterColorInfo>` — The creator's eye colours, in its order, then the mods'.
- `static FindColor(CharacterColorKind kind, string name) -> CharacterColorInfo?` — A colour by name in one of the lists: its `CharacterColorRef.DisplayName` ("Skin 03", a mod's "Ember"; any case), a...
- `static FindPart(BodyPartSlot part, string name) -> BodyPartInfo?` — Finds a body part for `part` by mod block key (`mod-id:name` or short unique `name`), `BodyPartInfo.DisplayName`...
- `static FindPart(string name) -> BodyPartInfo?` — Finds a body part across all 15 slots by mod block key (`mod-id:name` or short unique `name`)...
- `static FindPreset(string name) -> CharacterPresetInfo?` — A preset by name: its `CharacterPresetRef.DisplayName` ("Preset 07", a mod's "Tiefling"; any case), a mod's block...
- `static FindStyle(LookItemKind kind, string name) -> LookItemInfo?` — A hairstyle or beard by name ("Hair: Pony Bun" or "Pony Bun", a mod's item name; any case), a mod's block name...
- `static FindVoice(string name) -> VoicePackInfo?` — A voice by name ("Voice 04", any case), number or id in hex.
- `static FromGame { get; } -> bool` — True when the lists were read from the running game; false while they are Kiln's shipped table (before the game's...
- `static HairColors { get; } -> IReadOnlyList<CharacterColorInfo>` — The creator's hair colours, in its order, then the mods' hair colours.
- `static HairStyles { get; } -> IReadOnlyList<LookItemInfo>` — The creator's hairstyles, in its order, then the mods' (`HairBlock`).
- `static Nearest(CharacterColorKind kind, Color color) -> CharacterColorInfo?` — The game's colour of a creator's list whose swatch (`CharacterColorInfo.Swatch`) is closest to `color` (alpha...
- `static Part(LookItemRef id) -> BodyPartInfo?` — The body part with this item id (mod part or game part), or null when unknown.
- `static Parts(BodyPartSlot part) -> IReadOnlyList<BodyPartInfo>` — The body parts for `part`: the game's parts for that slot followed by any custom parts registered by loaded mods.
- `static Preset(CharacterPresetRef id) -> CharacterPresetInfo?` — The preset with this id (the game's or a mod's), or null when there is none.
- `static Presets { get; } -> IReadOnlyList<CharacterPresetInfo>` — Every preset: the creator's in its order, then the game's other presets (`CharacterPresetInfo.Number` 0), then the...
- `static SkinColors { get; } -> IReadOnlyList<CharacterColorInfo>` — The creator's skin colours, in its order, then the mods'.
- `static Style(LookItemRef id) -> LookItemInfo?` — The hairstyle or beard with this item: the creator's, or a mod's (`HairBlock`, `BeardBlock`).
- `static Voice(VoicePackRef id) -> VoicePackInfo?` — The voice with this id, or null when the creator doesn't list it.
- `static Voices { get; } -> IReadOnlyList<VoicePackInfo>` — The creator's voices, in its order.

## CharacterColorInfo `1.0.0` — One of the game's character colour presets.
- `Base { get; } -> CharacterColorRef` — The game's colour the game's bytes keep for a mod's colour (its `Base`, else the game's colour of its kind closest...
- `Block { get; } -> string?` — The colour's block name in `CharacterColorInfo.Mod`, or null for the game's.
- `DisplayName { get; } -> string` — The colour's name (`CharacterColorRef.DisplayName`: "Skin 03", a mod's block `Name`).
- `Gradient { get; } -> Guid` — The colour gradient texture (a `keen::RenderTextureResource`, 256x1) a game hair colour is drawn with, or...
- `Id { get; } -> CharacterColorRef` — The colour.
- `IsMod { get; } -> bool` — True for a mod's colour.
- `Kind { get; } -> CharacterColorKind` — The creator's list the colour is in.
- `Knowledge { get; } -> uint` — The knowledge query the creator and the barber check before offering the colour, or 0 when it is always offered.
- `Mod { get; } -> string?` — The mod that defines the colour (a `CharacterColorBlock`), or null for the game's.
- `Number { get; } -> int` — The creator's number of the colour in its list (1-based), or 0 when it is in none (a mod's colour).
- `Swatch { get; } -> Color` — The colour the creator draws the colour's swatch with (its `uiDisplayColor`, 8 bits a channel; black when the game's...
- `Tint { get; } -> Color` — The colour the game tints the body with (its `color`).
- `Tips { get; } -> Color` — Hair and beard: the colour at the tips (a mod's colour runs from `CharacterColorInfo.Swatch` at the root to it on...
- `Unlock { get; } -> LookUnlock?` — Who may pick the colour (a mod's), or null for the game's (see `CharacterColorInfo.Knowledge`).

## CharacterColorKind `1.0.0` — Which of the creator's colour lists a `CharacterColorInfo` is in.
enum: Unknown, Skin, Hair, Eyes, EyeBrows, Beard

## CharacterColorRef `1.0.0` — A colour preset of a character (skin, hair, beard, eyes or eyebrows): the game's `ColorPresetId`, FNV-1a-32 of the colour's GUID.
- `CharacterColorRef()`
- `CharacterColorRef(uint Value)`
- `DisplayName { get; } -> string` — The colour's name, never null or empty: its list and the creator's number in it ("Skin 03", "Hair Colour 12", "Eye...
- `IsNone { get; } -> bool` — True for `CharacterColorRef.None`.
- `static readonly None -> CharacterColorRef` — No colour (0).
- `static Of(Guid color) -> CharacterColorRef` — The id the game gives the colour preset with this GUID.
- `Value { get; init; } -> uint` — The id; 0 is none.

## CharacterEditor `1.0.0` — Hooks, 3D draft preview, and native UI tabs inside the game's character creator and in-game barber (client-only).
- `static Available { get; } -> bool` — True on a game client when character editor lifecycle hooks are active.
- `static CanOpen { get; } -> bool` — True on a game client when `CharacterEditor.Open` can ask the game for its barber screen...
- `static CanOpenFor(EntityId player) -> bool` — On the server tick thread, checks whether the player's game can be asked to open the barber screen.
- `const Capability = "ui.character_editor" -> string` — Capability name for character editor lifecycle hooks and draft editing.
- `static ClearPreview() -> void` — Clears every 3D draft preview override owned by the calling mod, its `CharacterEditor.SetPreviewShape` too.
- `static ClearTabs() -> void` — Removes every native tab owned by the calling mod.
- `static CurrentCharacter { get; } -> CharacterKey` — The new character's identity while the main-menu character creator is open, or `CharacterKey.None` otherwise.
- `static CurrentLook { get; } -> CharacterLook?` — The current draft `CharacterLook` (including any staged non-vanilla look overlay) while an editor is open, or null...
- `static CurrentMode { get; } -> CharacterEditorMode` — Which customization screen is open on this client (`CharacterEditorMode.None` when closed).
- `static CurrentName { get; } -> string` — The current draft name while the main-menu character creator is open, or empty otherwise.
- `static CurrentOpener { get; } -> string?` — The id of the mod that opened the barber screen that is open on this client, or null: the player opened it at the...
- `static IsOpen { get; } -> bool` — True while either the main-menu character creator or the in-game barber is open on this client.
- `static KeepsWholeDraft { get; } -> bool` — True when a finished draft keeps everything `CharacterEditor.SetDraft` gave it, also what the game has no place for...
- `static NativeTabsAvailable { get; } -> bool` — True on a game client when mods can add native tabs inside the creator and barber.
- `const NativeTabsCapability = "ui.character_editor.native" -> string` — Capability name for adding native tabs and controls inside the creator and barber.
- `static Open(EntityId player, CancellationToken cancellationToken = default(CancellationToken)) -> Task<CharacterEditorOpenResult>` — On the server: opens the game's barber screen on `player`'s game, with no barber near, for example from a mirror or...
- `static Open(CancellationToken cancellationToken = default(CancellationToken)) -> Task<CharacterEditorOpenResult>` — Opens the game's barber screen for the player at this game, with no barber near.
- `const OpenCapability = "ui.character_editor.open" -> string` — Capability name for opening the game's barber screen from a mod.
- `static OpenUnavailableReason { get; } -> string` — Why `CharacterEditor.CanOpen` is false, in words; empty when it is true.
- `static PresetTiles { get; } -> IReadOnlyList<CharacterPresetInfo>` — The mods' presets that have a tile in the game's own list now, in its order, locked ones too.
- `static PresetTilesAvailable { get; } -> bool` — True on a game client when a mod's preset with `CharacterPresetBlock.InCreator` gets a tile in the first tab of the...
- `const PresetTilesCapability = "ui.character_editor.presets" -> string` — Capability name for mods' presets as tiles in the game's own creator and barber.
- `static PreviewAvailable { get; } -> bool` — True on a game client when 3D draft preview overrides are active.
- `const PreviewCapability = "ui.character_editor.preview" -> string` — Capability name for 3D draft preview overrides inside the creator and barber.
- `static PreviewPartsAvailable { get; } -> bool` — True on a game client when the figure in the game's character previews (the creator, the barber, the inventory and...
- `const PreviewPartsCapability = "visuals.preview_parts" -> string` — Capability name for mods' body parts on the figure in the game's character previews.
- `static PreviewShape { get; } -> BodyShape?` — The shape `CharacterEditor.SetPreviewShape` shows now, of whichever mod set it last; null: none.
- `static PreviewShapeAvailable { get; } -> bool` — True on a game client when the game's character previews (the creator, the barber, the inventory and character...
- `const PreviewShapeCapability = "visuals.body_preview" -> string` — Capability name for a body shape on the figure in the game's character previews.
- `static RemoveTab(string tabId) -> void` — Removes the calling mod's tab with the given `tabId`, if present.
- `static SetDraft(CharacterLook look) -> void` — Updates the open editor's live draft look.
- `static SetPreview(CharacterLook? look) -> void` — Previews a full `CharacterLook`, its `CharacterLook.Shape` too (since 1.0), on the creator/barber 3D model without...
- `static SetPreview(VisualOverride entry) -> void` — Previews a body-slot override (`VisualSlot.Skin`, `VisualSlot.EyeBrows`, `VisualSlot.Eyes`, `VisualSlot.Hair`, or...
- `static SetPreviewShape(BodyShape? shape) -> void` — Shows a body shape on the figure in the game's character previews without staging it: the creator, the barber, the...
- `static SetTab(EditorTab tab) -> IDisposable` — Registers or updates a native customization tab owned by the calling mod.

## CharacterEditorCamera `1.0.0` — Camera framing the preview uses when the player switches to a mod's native tab.
enum: Default, FullBody, Head, Eyes

## CharacterEditorFinishedEvent `1.0.0` — Raised on the client when the character creator or the in-game barber closes (either finished/applied or cancelled).
- `Applied { get; } -> bool` — True when the player created the character (Creator) or clicked Apply (Barber); false when cancelled or closed...
- `Character { get; } -> CharacterKey` — The created/cancelled character's identity in `CharacterEditorMode.Creation`, or `CharacterKey.None` in the barber.
- `DisplayName { get; } -> string` — Short description, never empty.
- `Look { get; } -> CharacterLook` — The character's look at the moment the screen closed (including any staged mod look overlay).
- `Mode { get; } -> CharacterEditorMode` — Which customization screen closed.
- `Name { get; } -> string` — The chosen character name in `CharacterEditorMode.Creation`, or empty in the barber.
- `OpenedBy { get; } -> string?` — The id of the mod that opened the barber screen with `CharacterEditor.Open`, or on the server with...

## CharacterEditorMode `1.0.0` — Which customization screen is open on this client (`CharacterEditor.CurrentMode`).
enum: None, Barber, Creation

## CharacterEditorOpenedEvent `1.0.0` — Raised on the client when the character creator or the in-game barber opens.
- `Character { get; } -> CharacterKey` — The new character's identity in `CharacterEditorMode.Creation`, or `CharacterKey.None` in the barber.
- `DisplayName { get; } -> string` — Short description, never empty.
- `Look { get; } -> CharacterLook` — The initial character look when the editor opened.
- `Mode { get; } -> CharacterEditorMode` — Which customization screen opened (`CharacterEditorMode.Creation` or `CharacterEditorMode.Barber`).
- `Name { get; } -> string` — The initial name in `CharacterEditorMode.Creation`, or empty in the barber.
- `OpenedBy { get; } -> string?` — The id of the mod that opened the barber screen with `CharacterEditor.Open`, or on the server with...

## CharacterEditorOpenRefusal `1.0.0` — Why the barber screen did not open (`CharacterEditorOpenResult.Refusal`).
enum: None, NotInWorld, HudHidden, AnotherScreen, NotSeen, Busy, Unavailable, Dead, NoKiln, NoAnswer, ModUnloaded

## CharacterEditorOpenResult `1.0.0` — What `CharacterEditor.Open` or `CharacterEditor.Open` did: `CharacterEditorOpenResult.Opened` when the game shows the barber screen, else...
- `CharacterEditorOpenResult(EntityId Player, CharacterEditorOpenRefusal Refusal, string Message)`
- `Message { get; init; } -> string` — The refusal in words; empty when it opened.
- `Ok { get; } -> bool` — True when the game shows the screen (the same as `CharacterEditorOpenResult.Opened`).
- `Opened { get; } -> bool` — True when the game shows the screen.
- `Player { get; init; } -> EntityId` — The player whose game was asked; `EntityId.None` for the player's own request outside a world.
- `Reason { get; } -> string?` — Why it did not open, in words; null when `CharacterEditorOpenResult.Ok`.
- `Refusal { get; init; } -> CharacterEditorOpenRefusal` — Why it did not open; `CharacterEditorOpenRefusal.None` when it did.

## CharacterEditorShow `1.0.0` — Which editor screens show a mod's native tab (`EditorTab.Modes`).
enum: Creation, Barber, Both

## CharacterEditorTabChangedEvent `1.0.0` — Raised on the client when the player switches tabs inside the character creator or barber.
- `DisplayName { get; } -> string` — Short description, never empty.
- `Mode { get; } -> CharacterEditorMode` — Which customization screen is open.
- `OpenedBy { get; } -> string?` — The id of the mod that opened the barber screen.
- `TabId { get; } -> string?` — The mod's `EditorTab.Id` when a custom tab is active; null for vanilla tabs.
- `TabIndex { get; } -> int` — Zero-based tab index (0..9 for vanilla tabs, 10+ for mod tabs).

## CharacterEditorTabIcon `1.0.0` — Built-in tab bar icon reused from one of the game's customization tabs (also used as fallback while a custom `EditorTab.IconImage` uploads).
enum: Body, Skin, Hair, HairColor, Beard, BeardColor, Eyes, EyeBrows, Voice, Name

## CharacterLook `1.0.0` — A character's look, typed: the game's `keen::CharacterSetup` (what the creator and the barber pick).
- `Beard { get; init; } -> LookItemRef` — The beard (`LookItemRef.None`: none).
- `BeardColor { get; init; } -> CharacterColorRef` — The beard's colour preset (the creator offers the hair colours).
- `Body { get; init; } -> BodyType` — The body type (the creator's preset tab picks it with the preset).
- `static Decode(ReadOnlySpan<byte> bytes) -> CharacterLook` — Reads a look from the packed form, told apart by length: 38 bytes, or 37 (before character revision 5...
- `DisplayName { get; } -> string` — A short name of the look, never null or empty: its preset, body, skin and hair ("Preset 07 (Female), Skin 03, Hair...
- `Encode() -> byte[]` — The 38-byte packed form (what a save and the creator upload hold; the launcher's save editor reads it).
- `EyeBrows { get; init; } -> CharacterColorRef` — The eyebrows' colour preset.
- `Eyes { get; init; } -> CharacterColorRef` — The eyes' colour preset.
- `static FromHex(string hex) -> CharacterLook` — Reads a look from hex text of a form `CharacterLook.Decode` takes (76 digits, or 74 before revision 5).
- `static FromPreset(CharacterPresetRef preset) -> CharacterLook` — The look of a new character made from `preset`: `CharacterLook.WithPreset` on an empty look, with...
- `Hair { get; init; } -> LookItemRef` — The hairstyle (`LookItemRef.None`: bald).
- `HairColor { get; init; } -> CharacterColorRef` — The hair's colour preset.
- `NewProportions { get; init; } -> bool` — The game's `useNewProportions` flag: the creator sets it for every new character (characters from before revision 5...
- `const OldPackedSize = 37 -> int` — The packed form's size below character revision 5: 37 bytes (no `CharacterLook.NewProportions` byte).
- `const PackedSize = 38 -> int` — The packed form's size: 38 bytes (character revision 5 and later).
- `Part(BodyPartSlot slot) -> LookItemRef?` — The item in body slot `slot`: `CharacterLook.Hair` for `BodyPartSlot.Hair`, `CharacterLook.Beard` for...
- `Parts { get; init; } -> IReadOnlyDictionary<BodyPartSlot, LookItemRef>` — Custom body-part overrides on the existing player rig for the 13 body slots other than `BodyPartSlot.Hair` and...
- `Place(BodyPlaceRef place) -> PlacedPart?` — What a place holds (null: nothing).
- `Places { get; init; } -> IReadOnlyDictionary<BodyPlaceRef, PlacedPart>` — What the character wears in mods' places (`BodyPlaces`): one part per place, any number of places.
- `Preset { get; init; } -> CharacterPresetRef` — The preset: the body parts (head, torso, arms, legs) the game draws come from it.
- `Shape { get; init; } -> BodyShape` — The body's shape (its size; `BodyShape.Normal` by default, also when set to null).
- `Skin { get; init; } -> CharacterColorRef` — The skin's colour preset.
- `ToHex() -> string` — The packed form in lowercase hex (76 digits), as server character profiles write an appearance.
- `Voice { get; init; } -> VoicePackRef` — The voice pack.
- `WithoutPart(BodyPartSlot slot) -> CharacterLook` — The look with the custom override for `slot` removed so the preset's default part draws.
- `WithoutParts() -> CharacterLook` — The look with all custom overrides in `CharacterLook.Parts` cleared so the preset's body parts draw (a mod preset's...
- `WithoutPlace(BodyPlaceRef place) -> CharacterLook` — The look with `place` empty.
- `WithoutPlaces() -> CharacterLook` — The look with every place empty.
- `WithPart(BodyPartSlot slot, LookItemRef item) -> CharacterLook` — The look with `item` assigned to body slot `slot` (replaces the preset's part, adds into an empty slot such as...
- `WithPlace(BodyPlaceRef place, PlacedPart part) -> CharacterLook` — The look with `part` in `place`, over what was there.
- `WithPreset(CharacterPresetRef preset) -> CharacterLook` — The look with `preset` applied the way the game's creator applies a preset tile: the preset's body type, voice...

## CharacterLookChangedEvent `1.0.0` — A character's look changed (after `CharacterLookChangingEvent`, with what was applied).
- `Character { get; } -> EntityId` — The player's or villager's entity.
- `DisplayName { get; } -> string` — A short description, never empty: the source and the look.
- `Look { get; } -> CharacterLook` — The look now (with the overlay).
- `Old { get; } -> CharacterLook?` — The look before (with the overlay); null at a player's first `LookChangeSource.Join`.
- `Source { get; } -> LookChangeSource` — What changed the look.

## CharacterLookChangingEvent `1.0.0` — A character's look is about to change.
- `Character { get; } -> EntityId` — The player's or villager's entity.
- `DisplayName { get; } -> string` — A short description, never empty: the source and the new look.
- `Look { get; set; } -> CharacterLook` — The look the character gets.
- `Old { get; } -> CharacterLook?` — The look before the change (with the overlay); null at a player's first `LookChangeSource.Join` (not when the...
- `Source { get; } -> LookChangeSource` — What is changing the look.

## CharacterPresetInfo `1.0.0` — One of the game's character presets: the body parts it draws and the voice, styles and colours the creator gives a character made from it.
- `Base { get; } -> CharacterPresetRef` — The game's preset the game's bytes keep for a mod's preset: what players without Kiln, and the game itself, draw the...
- `Beard { get; } -> LookItemRef` — The beard a character made from the preset gets.
- `BeardColor { get; } -> CharacterColorRef` — The beard colour a character made from the preset gets.
- `Block { get; } -> string?` — The preset's block name in `CharacterPresetInfo.Mod`, or null for the game's.
- `Body { get; } -> BodyType` — The preset's body type.
- `Data { get; } -> Json.JsonElement?` — The mod's own data of the preset (its `Data`, as JSON), or null.
- `DisplayName { get; } -> string` — The preset's name (`CharacterPresetRef.DisplayName`: "Preset 07", a mod's block `Name`).
- `EyeBrows { get; } -> CharacterColorRef` — The eyebrow colour a character made from the preset gets.
- `Eyes { get; } -> CharacterColorRef` — The eye colour a character made from the preset gets.
- `Group { get; } -> string?` — The mod's grouping of its presets ("Race", "Class": the mod's word), or null (the game's, or none).
- `Hair { get; } -> LookItemRef` — The hairstyle a character made from the preset gets.
- `HairColor { get; } -> CharacterColorRef` — The hair colour a character made from the preset gets.
- `Id { get; } -> CharacterPresetRef` — The preset.
- `InCreator { get; } -> bool` — True for a mod's preset that asks for a tile in the first tab of the game's own creator and barber...
- `IsMod { get; } -> bool` — True for a mod's preset.
- `Look { get; } -> CharacterLook` — The look of a new character made from this preset (`CharacterLook.FromPreset`).
- `Mod { get; } -> string?` — The mod that defines the preset (a `CharacterPresetBlock`), or null for the game's.
- `Number { get; } -> int` — The creator's number of the preset (1-based, the order of its tiles), or 0 for one it doesn't offer (an NPC's, or a...
- `Offered { get; } -> bool` — True when the creator offers the preset (`CharacterPresetInfo.Number` is not 0).
- `Parts { get; } -> IReadOnlyDictionary<BodyPartSlot, LookItemRef>` — The body parts the preset gives (a mod's preset, `CharacterPresetBlock.Parts`): a slot to a mod's part or the...
- `Preview { get; } -> string?` — The preset's picture for pickers: a PNG file of the mod (an absolute path), or null.
- `Skin { get; } -> CharacterColorRef` — The skin colour a character made from the preset gets.
- `Unlock { get; } -> LookUnlock?` — Who may pick the preset (a mod's), or null for the game's (see the creator's lists).
- `Voice { get; } -> VoicePackRef` — The voice a character made from the preset gets.

## CharacterPresetRef `1.0.0` — A character preset: the game's `CharacterPresetId`, FNV-1a-32 of the preset's GUID.
- `CharacterPresetRef()`
- `CharacterPresetRef(uint Value)`
- `DisplayName { get; } -> string` — The preset's name, never null or empty: the creator's number ("Preset 07"; the game labels its tiles with the number...
- `IsNone { get; } -> bool` — True for `CharacterPresetRef.None`.
- `static readonly None -> CharacterPresetRef` — No preset (0).
- `static Of(Guid preset) -> CharacterPresetRef` — The id the game gives the preset with this GUID.
- `Value { get; init; } -> uint` — The id; 0 is none.

## CreatureAttachment `0.2.61` — A snapshot of an independent attachment on a creature's rig.
- `DisplayName { get; } -> string` — "Visuals_Sword_01 on HandR": the child's template and its slot.
- `Hide(TimeSpan duration) -> IDisposable` `0.2.63` — Asks matching Kiln clients to hide this attachment for the given real time.
- `Model { get; } -> GameModelRef` — The attachment's look: a live model reference bound to this child incarnation (not portable, never saved).
- `Parent { get; } -> EntityRef` — The creature the attachment hangs on (the reference `CreatureAttachments.List` was given).
- `Point { get; } -> string` — The game's slot label on the creature's rig, such as "HandR" or "Generic03".
- `TemplateName { get; } -> string` `0.2.63` — The child's template name when the game supplies it, otherwise an empty string.

## CreatureAttachments `0.2.61` — Lists a creature's existing visual attachments (since 0.2.0-dev.33.3).
- `static DisplayName { get; } -> string` — "Creature attachments".
- `static List(EntityRef creature) -> IReadOnlyList<CreatureAttachment>` — Independent rigid attachments in ascending child order, on the hosted server world's tick thread.
- `const ListCapability = "visuals.creature_attachments" -> string` — The capability row of `CreatureAttachments.List`.
- `static ListForHiding(EntityRef creature) -> IReadOnlyList<CreatureAttachment>` `0.2.63` — Independent slot children with a dynamic model, including children with their own animation.
- `static TryList(EntityRef creature, out IReadOnlyList<CreatureAttachment> attachments, out string reason) -> bool` — `CreatureAttachments.List` without exceptions for an unsupported or absent creature: false with the reason instead...
- `const VisibilityCapability = "visuals.attachment_visibility" -> string` `0.2.63` — Server discovery and timed visibility requests for independent attachment models.

## CreatureModelChangedEvent `0.2.74` — A creature is now drawn with another model in this game.
- `Before { get; } -> GameModelRef` — The model it was drawn with.
- `Entity { get; } -> EntityId` — The creature.
- `Involves(EntityId entity) -> bool`
- `Now { get; } -> GameModelRef` — The model it is drawn with now.

## CreatureModelInfo `0.2.74` — One creature's look as this game has it (`CreatureModels.TryGet`).
- `Chosen { get; } -> GameModelRef` — The model a mod chose for it; `GameModelRef.None` without one.
- `DisplayName { get; } -> string` — A name to show for the creature, never null or empty.
- `Entity { get; } -> EntityId` — The creature.
- `Model { get; } -> GameModelRef` — The model it is drawn with now.
- `OwnModel { get; } -> GameModelRef` — Its template's own model.
- `Reason { get; } -> string` — Why the chosen model is not used (`CreatureModelState.Refused`), "" otherwise.
- `State { get; } -> CreatureModelState` — Where the look stands.
- `Template { get; } -> Guid` — Its template's GUID.
- `TemplateName { get; } -> string` — The template's name, "" when unknown.
- `Variant { get; } -> string?` — The id of the `CreatureVariant` the server applied to it, null without one.

## CreatureModels `0.2.74` — Which model each living creature is drawn with, on the server and on every player's game.
- `static Available { get; } -> bool` — Whether a creature's model can be changed (or, on a dedicated server, chosen for the players).
- `const Capability = "visuals.creature_model" -> string` — The capability that says a creature's model can be changed on this build.
- `static TryGet(EntityId creature, out CreatureModelInfo info) -> bool` — The creature's look in this game, also for one nobody changed (then `CreatureModelInfo.Model` is its template's own).

## CreatureModelState `0.2.74` — Where a creature's look stands in this game.
enum: Own, Loading, Chosen, Refused

## CreatureModelStates `0.2.74` — Display names of `CreatureModelState` values.
- `static DisplayName(CreatureModelState state) -> string` — A readable name of `state`, never null or empty.

## DrawnBone `1.0.0` — Where a bone was last drawn: in the world, and relative to its parent.
- `DrawnBone()`
- `DrawnBone(WorldPosition Position, Quaternion Rotation, Vector3 LocalPosition, Quaternion LocalRotation, Vector3 LocalScale)`
- `LocalPosition { get; init; } -> Vector3` — Its place in its parent's frame.
- `LocalRotation { get; init; } -> Quaternion` — Its turn in its parent's frame.
- `LocalScale { get; init; } -> Vector3` — Its size in its parent's frame.
- `Position { get; init; } -> WorldPosition` — Its place in the world.
- `Rotation { get; init; } -> Quaternion` — Its turn in the world.

## EditorButtonRow `1.0.0` — A clickable native action button row.
- `EditorButtonRow(string Id, string Label, Action? OnClick = null, Color? Color = null, bool Disabled = false)`
- `Color { get; init; } -> Color?` — The button's background colour; null for the game's own.
- `OnClick { get; init; } -> Action?` — Called when the player clicks the button; null for none.

## EditorImage `1.0.0` — An RGBA8 bitmap drawn on a tile (`EditorTile.Image`) or custom tab button (`EditorTab.IconImage`) inside the native character editor.
- `DisplayName { get; } -> string` — Short description, never empty.
- `static FromRgba(int width, int height, ReadOnlySpan<byte> rgba8) -> EditorImage` — Creates an `EditorImage` by copying tightly packed RGBA8 pixels.
- `static FromSolid(int width, int height, Color color) -> EditorImage` — Creates a solid-colour `EditorImage`.
- `Height { get; } -> int` — Image height in pixels (1..1024).
- `Rgba8 { get; } -> ReadOnlyMemory<byte>` — Tightly packed RGBA8 pixel bytes (`Width * Height * 4` bytes).
- `Width { get; } -> int` — Image width in pixels (1..1024).

## EditorLabelRow `1.0.0` — A native text header or informational label row.
- `EditorLabelRow(string Id, string Text, Color? Color = null, bool Small = false)`
- `Color { get; init; } -> Color?` — The text colour; null for the game's white.
- `Small { get; init; } -> bool` — Draws the text in the smaller font.
- `Text { get; init; } -> string` — The text drawn (also the row's `EditorRow.Label`).

## EditorRow `1.0.0` — Base class for native rows drawn inside an `EditorTab`.
- `EditorRow(EditorRow original)`
- `EditorRow(string Id, string Label, bool Disabled = false)`
- `Disabled { get; init; } -> bool` — Draws the row greyed out and ignores clicks on it.
- `DisplayName { get; } -> string` — Short description, never empty.
- `Id { get; init; } -> string` — The row's id, stable across `CharacterEditor.SetTab` calls; unique within its tab.
- `Label { get; init; } -> string` — The text beside or above the row's control.

## EditorSliderRow `1.0.0` — A native stepped/segmented slider row with decrement/increment buttons and clickable track segments.
- `EditorSliderRow(string Id, string Label, float Min, float Max, float Value, float Step = 0, Color? Color = null, Action<float>? OnChange = null, bool Disabled = false)`
- `Color { get; init; } -> Color?` — The colour of the filled track; null for the game's gold.
- `Max { get; init; } -> float` — The highest value.
- `Min { get; init; } -> float` — The lowest value.
- `OnChange { get; init; } -> Action<float>?` — Called with the new value when the player moves the slider; null for none.
- `Step { get; init; } -> float` — How far the - and + buttons move the value; 0 moves it a tenth of the range.
- `Value { get; init; } -> float` — The value drawn, between `Min` and `Max`.

## EditorSwatch `1.0.0` — One colour swatch inside an `EditorSwatchesRow`.
- `EditorSwatch(Color Color, string? Label = null)`
- `Color { get; init; } -> Color` — The swatch's colour.
- `DisplayName { get; } -> string` — Short description, never empty.
- `Label { get; init; } -> string?` — An optional caption; null for none.

## EditorSwatchesRow `1.0.0` — A grid of clickable colour swatches drawn with native UI rectangles; `Columns` is clamped to 1..16.
- `EditorSwatchesRow(string Id, string Label, IReadOnlyList<EditorSwatch> Swatches, int SelectedIndex = -1, int Columns = 8, Action<int>? OnSelect = null, bool Disabled = false)`
- `Columns { get; init; } -> int` — Swatches per line (1..16).
- `OnSelect { get; init; } -> Action<int>?` — Called with the index of the swatch the player clicks; null for none.
- `SelectedIndex { get; init; } -> int` — The highlighted swatch (zero-based), or -1 for none.
- `Swatches { get; init; } -> IReadOnlyList<EditorSwatch>` — The swatches, in grid order.

## EditorTab `1.0.0` — A native customization tab added to the game's character creator and/or barber tab bar.
- `EditorTab(string Id, string Title, IReadOnlyList<EditorRow> Rows, CharacterEditorShow Modes = CharacterEditorShow.Both, int Order = 0, CharacterEditorTabIcon Icon = CharacterEditorTabIcon.Body, EditorImage? IconImage = null, CharacterEditorCamera Camera = CharacterEditorCamera.Default)`
- `Camera { get; init; } -> CharacterEditorCamera` — How the preview is framed while the tab is selected.
- `DisplayName { get; } -> string` — Short description, never empty.
- `Icon { get; init; } -> CharacterEditorTabIcon` — The game's tab icon shown on the tab button (also while `IconImage` uploads).
- `IconImage { get; init; } -> EditorImage?` — A picture of the mod's own for the tab button; null for `Icon`.
- `Id { get; init; } -> string` — The tab's id, unique within the mod: `CharacterEditor.SetTab` with the same id updates the tab in place.
- `Modes { get; init; } -> CharacterEditorShow` — Which screens show the tab.
- `Order { get; init; } -> int` — Where the tab sorts among the mod tabs: lower first.
- `Rows { get; init; } -> IReadOnlyList<EditorRow>` — The rows drawn in the tab, top to bottom.
- `Title { get; init; } -> string` — The tab's title.

## EditorTile `1.0.0` — One visual tile inside an `EditorTilesRow`.
- `EditorTile(string Label, Color? Color = null, EditorImage? Image = null)`
- `Color { get; init; } -> Color?` — The fill colour while no image is drawn; null for the neutral tile plate.
- `DisplayName { get; } -> string` — Short description, never empty.
- `Image { get; init; } -> EditorImage?` — The picture drawn on the tile once uploaded; null for none.
- `Label { get; init; } -> string` — The caption under the tile; empty for none.

## EditorTilesRow `1.0.0` — A grid of clickable visual tiles (optional RGBA image, colour fallback, and caption); `Columns` is clamped to 1..10 and `TileAspect` (tile height, 1 = 72 px) to 0.4..2.5.
- `EditorTilesRow(string Id, string Label, IReadOnlyList<EditorTile> Tiles, int SelectedIndex = -1, int Columns = 4, float TileAspect = 1, Action<int>? OnSelect = null, bool Disabled = false)`
- `Columns { get; init; } -> int` — Tiles per line (1..10).
- `OnSelect { get; init; } -> Action<int>?` — Called with the index of the tile the player clicks; null for none.
- `SelectedIndex { get; init; } -> int` — The highlighted tile (zero-based), or -1 for none.
- `TileAspect { get; init; } -> float` — The tile height, 1 = 72 px (0.4..2.5).
- `Tiles { get; init; } -> IReadOnlyList<EditorTile>` — The tiles, in grid order.

## EditorToggleRow `1.0.0` — A native boolean toggle row (ON/OFF button beside its label).
- `EditorToggleRow(string Id, string Label, bool Checked, Action<bool>? OnToggle = null, bool Disabled = false)`
- `Checked { get; init; } -> bool` — Whether the toggle is drawn ON.
- `OnToggle { get; init; } -> Action<bool>?` — Called with the new state when the player clicks the toggle; null for none.

## GliderWing `1.0.0` — Turn the glider's rigid wing around the hand mount for everyone watching a player.
- `static Clear(EntityId player) -> bool` — Remove this mod's turn.
- `static Of(EntityId player) -> Quaternion?` — The latest turn on either side, or null when no mod is turning this wing.
- `static Set(EntityId player, Quaternion rotation) -> bool` — Apply a local turn, for example the roll of a body trick.

## HiddenRegion `1.0.0` — A region hidden on a character, and who asks for it.
- `HiddenRegion()`
- `HiddenRegion(BodyRegionRef Region, string By)`
- `By { get; init; } -> string` — `"code"` (`BodyRegions.Hide`), the block of a worn part (`mod-id:name`), or `"server"` on a joined client, which...
- `DisplayName { get; } -> string` — The region's name and who asks, never empty.
- `Region { get; init; } -> BodyRegionRef` — The region.

## ItemDyeResult `1.0.0` — The result of setting an item's dye channel.
enum: Applied, NoChannel, ModelUnavailable, ModUnloaded

## LookChangeSource `1.0.0` — What changed a character's look (`CharacterLookChangingEvent.Source`).
enum: Join, Barber, Creator, Mod

## LookItemInfo `1.0.0` — One of the hairstyles or beards the creator and the barber offer.
- `Base { get; } -> LookItemRef` — The game's style the game's bytes keep for a mod's style (the one its look is `like`, when that is one of the game's...
- `Block { get; } -> string?` — The style's block name in `LookItemInfo.Mod`, or null for the game's.
- `Colors { get; } -> IReadOnlyList<CharacterColorRef>` — The colours pickers offer with the style (a mod's `Colors`); empty: every colour of the list.
- `DisplayName { get; } -> string` — The style's name (`LookItemRef.DisplayName`: "Hair: Pony Bun", a mod's block `Name`).
- `Id { get; } -> LookItemRef` — The style (an item; `LookItemRef.None` is the creator's "None").
- `IsMod { get; } -> bool` — True for a mod's style.
- `Kind { get; } -> LookItemKind` — Hairstyle or beard.
- `Knowledge { get; } -> uint` — The knowledge query the barber checks before offering the style (the creator leaves such styles out), or 0 when it...
- `Mod { get; } -> string?` — The mod that defines the style (a `HairBlock` or `BeardBlock`), or null for the game's.
- `Number { get; } -> int` — The creator's number of the style in its list (1-based), or 0 for a mod's.
- `Preview { get; } -> string?` — The style's picture for pickers: a PNG file of the mod (an absolute path), or null (the picture of the game style it...
- `Unlock { get; } -> LookUnlock?` — Who may pick the style (a mod's), or null for the game's (see `LookItemInfo.Knowledge`).

## LookItemKind `1.0.0` — Whether a `LookItemInfo` is a hairstyle or a beard.
enum: Hair, Beard

## LookItemRef `1.0.0` — A hairstyle, beard or body part: the item the game draws in a humanoid body slot (an `ItemId`; the game's styles and parts are `VC_Hair...`, `VC_Beard...` and...
- `LookItemRef()`
- `LookItemRef(uint Value)`
- `DisplayName { get; } -> string` — The style's name, never null or empty: the item's name ("Hair: Pony Bun", "Beard: Chin Curtain" for the game's...
- `static implicit operator ItemId(LookItemRef style) -> ItemId` — The item of a style.
- `static implicit operator LookItemRef(ItemId item) -> LookItemRef` — The style of an item.
- `IsNone { get; } -> bool` — True for `LookItemRef.None`.
- `Item { get; } -> ItemId` — The item.
- `static readonly None -> LookItemRef` — No item (0): no hair or no beard.
- `Value { get; init; } -> uint` — The item id; 0 is none (no hair, no beard, or hidden body part).

## LookUnlock `1.0.0` — Who may pick a mod's look content (a `CharacterColorBlock`, `CharacterPresetBlock`, `HairBlock` or `BeardBlock`) in the game's own screens: the barber, and Kiln's...
- `Allows(EntityId character) -> bool` — Whether `character` may pick it (a picker's question).
- `static Always { get; } -> LookUnlock` — Anyone may pick it (the default).
- `DisplayName { get; } -> string` — The rule's name, never null or empty: "Always", "Mods only", "Knowledge: \<name>", or the name `LookUnlock.When` got...
- `IsModOnly { get; } -> bool` — True for `LookUnlock.ModOnly`.
- `static Knowledge(string name) -> LookUnlock` — A character may pick it when a knowledge name holds for it (`Knowledge.Has`: a game knowledge name or a mod's...
- `KnowledgeName { get; } -> string?` — The knowledge name of a `LookUnlock.Knowledge` rule, else null.
- `static ModOnly { get; } -> LookUnlock` — Only mods give it: Kiln's pickers don't offer it, and a barber pick of it is put back (the game's barber lists a mod...
- `static When(Func<EntityId, bool> test, string? displayName = null) -> LookUnlock` — A character may pick it when `test` says so (server tick, when the barber's change comes in; a test that throws...

## ModelColors `0.2.74` — Colour and glow of one creature's own model (`Visuals.SetModelColors`).
- `Duration { get; init; } -> TimeSpan?` — How long they stay; null (the default) until cleared.
- `FadeSeconds { get; init; } -> float` — Seconds each client takes from what it shows to these colours, 0 to 60.
- `Glow { get; init; } -> Color` — Multiplies the light the model's materials give off (their emissive).
- `Priority { get; init; } -> int` — Between mods on one creature the higher priority shows, at the same priority the later call.
- `Pulse { get; init; } -> ModelPulse?` — A beat of the glow that each client works out by itself; null (the default): steady.
- `Tint { get; init; } -> Color` — Multiplies the model's colour.

## ModelPulse `0.2.74` — A beat of the glow (`ModelColors.Pulse`): it swells and falls between all of `ModelColors.Glow` and `Low` of it, once every `Seconds`.
- `ModelPulse()`
- `ModelPulse(float Low, float Seconds)`
- `Low { get; init; } -> float` — The share of the glow at the bottom, 0 to 1.
- `Seconds { get; init; } -> float` — One beat, 0.1 to 60.

## OverlayGrowth `1.0.0` — How an overlay's image comes in as its strength rises.
enum: Spread, Fade

## OverlayLayer `1.0.0` — One layer of a whole-character overlay (`Visuals.SetOverlay`): a mod's image over everything a character wears and holds, such as blood, mud, ash or snow.
- `Color { get; init; } -> Color` — A tint over the image.
- `Cover { get; init; } -> float` — 0 stains what is under it, 1 paints over it.
- `FadeTime { get; init; } -> float` — Seconds to get to `OverlayLayer.Strength` from the strength shown now (from 0 for a new layer).
- `Growth { get; init; } -> OverlayGrowth` — How the image comes in as the strength rises.
- `Key { get; init; } -> string` — Tells this mod's layers apart on one character: setting a layer replaces this mod's layer with the same key.
- `Opacity { get; init; } -> float` — 0 to 1: the most the layer ever hides.
- `Priority { get; init; } -> int` — A layer with a higher priority is on top, across all mods.
- `Roughness { get; init; } -> float?` — 0 mirror to 1 matt; null keeps the surface's own.
- `Softness { get; init; } -> float` — For `OverlayGrowth.Spread`: how wide the edge of the filled part is, 0 to 1.
- `Strength { get; init; } -> float` — 0 to 1: how far the layer has come in.
- `Texture { get; init; } -> string?` — A PNG in the mod's folder (`overlays/blood.png`), up to 16384 x 16384 (tested up to 4096 x 4096; larger images warn...
- `TileSize { get; init; } -> float` — How many metres of the character one image covers.

## OverlayState `1.0.0` — One overlay layer a character has now (`Visuals.OverlayOf`, `Visuals.OverlaysOf`).
- `CurrentStrength { get; init; } -> float` — The strength shown now, 0 to 1.
- `DisplayName { get; } -> string` — Whose and which, for a player or an admin: "\<mod's name>: \<key>" ("Blood and Mud: blood"), the mod's id when this...
- `FadeRemaining { get; init; } -> float` — Seconds until the strength stops changing; 0 when it has.
- `Key { get; init; } -> string` — The layer's `OverlayLayer.Key`.
- `Layer { get; init; } -> OverlayLayer` — The layer as it was set.
- `Mine { get; init; } -> bool` — The mod whose code reads set it, on a joined client too: this is the layer `Visuals.OverlayOf` answers for its key.
- `Mod { get; init; } -> string` — The id of the mod that set it.

## PartColors `1.0.0` — Up to three colours of a part's own (sRGB).
- `PartColors(Color? Main = null, Color? Second = null, Color? Third = null)`
- `DisplayName { get; } -> string` — A short text of the colours, never empty.
- `Main { get; init; } -> Color?` — The first colour.
- `Second { get; init; } -> Color?` — The second colour.
- `Third { get; init; } -> Color?` — The third colour.

## PlacedPart `1.0.0` — What a place holds on one character.
- `PlacedPart(LookItemRef Part, PartColors? Colors = null)`
- `Colors { get; init; } -> PartColors?` — Colours of its own; null: the character's.
- `DisplayName { get; } -> string` — The part's name, never null or empty.
- `Part { get; init; } -> LookItemRef` — The part.

## PlacedPartInfo `1.0.0` — A part that goes in a place.
- `BlockKey { get; } -> string` — Its block, `mod-id:name`.
- `DisplayName { get; } -> string` — The block's `Name`.
- `Id { get; } -> LookItemRef` — The part's item, what `BodyPlaces.Set` takes.
- `ModId { get; } -> string` — The mod that defines it.
- `Place { get; } -> BodyPlaceRef` — The place its block names.

## PlacedPartState `1.0.0` — Whether a worn part is drawn here now, and if not, why.
enum: Drawn, Hidden, NotLoaded, NoPose, SceneFull, Unavailable

## PlayerAttachment `1.0.0` — A temporary, rigid item model on a player.
- `PlayerAttachment(string Joint, EquipmentSlot? Slot = null, ItemId Item = default(ItemId))`
- `HideOriginal { get; init; } -> bool` — Hide a matching dynamic model attached to the player's back while showing this copy.
- `HideWhenDrawn { get; init; } -> bool` — Hide this copy while the player's ranged weapon is in hand.
- `Item { get; init; } -> ItemId` — Show this item even when the player does not own it.
- `Joint { get; init; } -> string` — One player bone, for example `j15_Chest`.
- `Offset { get; init; } -> Vector3` — Metres along the joint's local axes.
- `Rotation { get; init; } -> Quaternion` — Local turn after the joint's own turn.
- `Scale { get; init; } -> float` — Uniform size of just this copy.
- `Slot { get; init; } -> EquipmentSlot?` — Follow the item equipped here, including changes to it.

## PlayerAttachments `1.0.0` — Show a copy of an item in a registered body place.
- `static Clear(EntityId player, string place) -> bool` — Remove this mod's choice on the server, revealing what was underneath it.
- `static EndTryOn(EntityId player, string place) -> bool` — End this mod's local preview and show the previous choice again.
- `static Of(EntityId player, string place) -> PlayerAttachmentState?` — The server's choice in this place on either side, or null if there is none.
- `static Set(EntityId player, string place, PlayerAttachment attachment) -> bool` — Show this mod's choice to everyone.
- `static Shown(EntityId player, string place) -> PlayerAttachmentState?` — The local choice including previews, or null if empty, unresolved or hidden while drawn.
- `static TryOn(EntityId player, string place, PlayerAttachment attachment) -> bool` — Show a named item or try a new fit for the server's item source here on this screen only.

## PlayerAttachmentState `1.0.0` — The latest choice in a place and the item it currently follows.
- `PlayerAttachmentState(PlayerAttachment Attachment, ItemId Item, Guid Model)`
- `Attachment { get; init; } -> PlayerAttachment` — How the model follows the player.
- `DisplayName { get; } -> string` — The resolved item's name for players, falling back to its number or the joint for an empty place.
- `Item { get; init; } -> ItemId` — The resolved item, or none for an empty slot.
- `Model { get; init; } -> Guid` — The item's render model, or empty while unavailable.

## PlayingBoneClip `1.0.0` — A clip a character plays (`CharacterBones.Playing`).
- `PlayingBoneClip(string Clip, float Weight, float Speed, float? Place, long StartedMs)`
- `Clip { get; init; } -> string` — The clip's full name, `mod:clip`.
- `DisplayName { get; } -> string` — The clip's name as players read it, never empty.
- `Place { get; init; } -> float?` — Where it is held, 0 to 1.
- `Speed { get; init; } -> float` — Its speed, 1 as made.
- `StartedMs { get; init; } -> long` — When it started, by this PC's `Environment.TickCount64`.
- `Weight { get; init; } -> float` — How much of it applies, 0 to 1.

## PropModelChangedEvent `1.0.0` — A placed piece is now drawn with another model in this game.
- `Before { get; } -> GameModelRef` — The model it was drawn with.
- `Entity { get; } -> EntityId` — The piece.
- `Involves(EntityId entity) -> bool`
- `Now { get; } -> GameModelRef` — The model it is drawn with now.

## PropModelInfo `1.0.0` — One placed piece's look as this game has it (`PropModels.TryGet`).
- `Chosen { get; } -> GameModelRef` — The model chosen for it, by a mod or by its looks; `GameModelRef.None` without one.
- `DisplayName { get; } -> string` — A name to show for the piece, never null or empty.
- `Entity { get; } -> EntityId` — The piece.
- `Model { get; } -> GameModelRef` — The model it is drawn with now.
- `OwnModel { get; } -> GameModelRef` — Its template's own model.
- `Reason { get; } -> string` — Why the chosen model is not used (`PropModelState.Refused`), "" otherwise.
- `State { get; } -> PropModelState` — Where the look stands.
- `Template { get; } -> Guid` — Its template's GUID.
- `TemplateName { get; } -> string` — The template's name, "" when unknown.

## PropModels `1.0.0` — The model one placed piece is drawn with: a full and an empty shelf, a lit lamp, a sign with another picture.
- `static Available { get; } -> bool` — Whether a placed piece's model can be changed (or, on a dedicated server, chosen for the players).
- `const Capability = "visuals.prop_model" -> string` — The capability that says a placed piece's model can be changed on this build.
- `static Set(EntityId piece, GameModelRef model) -> void` — Chooses the model for `piece` on the server tick thread.
- `static TryGet(EntityId piece, out PropModelInfo info) -> bool` — The piece's look in this game, also for one nobody changed (then `PropModelInfo.Model` is its template's own).

## PropModelState `1.0.0` — Where a placed piece's look stands in this game.
enum: Own, Loading, Chosen, Refused

## PropModelStates `1.0.0` — Display names of `PropModelState` values.
- `static DisplayName(PropModelState state) -> string` — A readable name of `state`, never null or empty.

## SeenGear `1.0.0` — What a player is seen in, in one slot (`Visuals.Seen`).
- `SeenGear()`
- `SeenGear(VisualSlot Slot, SeenGearState State, ItemId Item, EntityId Entity, EntityId AttachTo, Slot AttachSlot)`
- `AttachSlot { get; init; } -> Slot` — The slot of `AttachTo` for that effect.
- `AttachTo { get; init; } -> EntityId` — The entity to play an effect on (`Vfx.PlayOn`), right on a server and on a client: the wing itself, the player for...
- `DisplayName { get; } -> string` — The name players see for the piece, never null or empty: in the player's language on a game client, English on a...
- `Entity { get; init; } -> EntityId` — The entity that is drawn: the wing, the weapon or the shield itself, else the player.
- `Is(string nameOrId) -> bool` — Whether the piece seen there is the one called `nameOrId`, on a server, a host and a joined client alike.
- `IsShown { get; } -> bool` — Something is seen there: `SeenGearState.OnBody` or `SeenGearState.OwnEntity`.
- `Item { get; init; } -> ItemId` — The item that is shown: a mod's look before the vanity piece before the armour.
- `Name { get; } -> string` — The piece's internal name (`Items.NameOf`): what `SeenGear.Is` takes and never changes with the language.
- `Slot { get; init; } -> VisualSlot` — The slot asked for.
- `State { get; init; } -> SeenGearState` — What was found.

## SeenGearChangedEvent `1.0.0` — What a player is seen in changed, in one slot: a piece put on or off, a vanity piece, a look a mod set, a weapon drawn or put away, a wing opened or closed, a cloak.
- `Before { get; } -> SeenGear` — What was seen there before.
- `Involves(EntityId entity) -> bool` — For event filters (`EventFilter`): the player.
- `Now { get; } -> SeenGear` — What is seen there now.
- `Player { get; } -> EntityId` — The player.
- `Slot { get; } -> VisualSlot` — The slot that changed.

## SeenGearState `1.0.0` — What `Visuals.Seen` found in a slot.
enum: Unknown, Empty, OnBody, OwnEntity

## SeenGearStateNames `1.0.0` — Names of `SeenGearState`.
- `static DisplayName(this SeenGearState state) -> string` — The state in English, never null or empty: "Can't be read now", "Nothing", "On the body", "Its own entity".

## ShownModelColors `0.2.74` — What one creature is shown with (`Visuals.ModelColorsOf`).
- `Colors { get; init; } -> ModelColors` — The colours that show.
- `Mine { get; init; } -> bool` — True when they are the calling mod's; false when another mod's show, and always on a joined client.

## SlotLook `1.0.0` — An extra equipment slot and where its item is shown (`Visuals.SetSlotLook`).
- `SlotLook(ExtraEquipmentSlot Slot, VisualSlot Shown, VisualOverrideFlags Flags)`
- `DisplayName { get; } -> string` — The extra slot's name.
- `Flags { get; init; } -> VisualOverrideFlags` — How it is shown.
- `Shown { get; init; } -> VisualSlot` — Where the item is shown.
- `Slot { get; init; } -> ExtraEquipmentSlot` — The extra slot that holds the item.

## SwingingLine `0.2.82` — A line of own bones the game swings (`BoneSetInfo.Lines`).
- `SwingingLine(string RootBone, string TipBone, double Wind)`
- `RootBone { get; init; } -> string` — The first bone that swings, as the glTF file has it.
- `TipBone { get; init; } -> string` — The last bone of the line.
- `Wind { get; init; } -> double` — How much of the breeze moves it: 0 for none, 1 as the game's cloth is meant to look beside it.

## VisualColors `0.2.54` — The three tint colours a dye gives an armour piece, shield or weapon: the same three values a vanilla dye carries (its `itemColorCombinationSetup`), which the game...
- `VisualColors()`
- `VisualColors(Color Color0, Color Color1, Color Color2)`
- `static All(Color color) -> VisualColors` — All three tint channels in one colour.
- `Color0 { get; init; } -> Color` — The first tint colour (a dye's `color0`, usually the main cloth or leather).
- `Color1 { get; init; } -> Color` — The second tint colour (`color1`).
- `Color2 { get; init; } -> Color` — The third tint colour (`color2`).

## VisualOverride `0.2.51` — A single visual override entry for one `VisualSlot` on an entity: show another item's look, hide the slot's visual, recolour it, or clear the calling mod's override.
- `VisualOverride()`
- `VisualOverride(VisualSlot Slot, ItemId? Item = null, bool Hidden = false, ItemId? Dye = null, VisualOverrideFlags Flags = VisualOverrideFlags.None, int Priority = 0)`
- `static Clear(VisualSlot slot) -> VisualOverride` — Creates a clear entry that removes the calling mod's override on `slot` (an entry with no `VisualOverride.Item`, not...
- `Colors { get; init; } -> VisualColors?` `0.2.54` — Custom tint colours for the slot, drawn in place of its dye's colours; null (the default) keeps the dye's.
- `Deconstruct(out VisualSlot Slot, out ItemId? Item, out bool Hidden, out ItemId? Dye, out VisualOverrideFlags Flags, out int Priority) -> void`
- `Dye { get; init; } -> ItemId?` — Optional dye palette item to apply instead of the worn item's dye (ignored when `VisualOverrideFlags.ClearDye` is...
- `Equals(VisualOverride other) -> bool`
- `Flags { get; init; } -> VisualOverrideFlags` — Optional override behaviour flags.
- `GradientColor { get; init; } -> CharacterColorRef` `1.0.0` — For `VisualSlot.Hair` and `VisualSlot.Beard` with `VisualOverride.Colors`: the game's hair colour whose gradient...
- `static HairColor(VisualSlot slot, CharacterColorRef color, int priority = 0) -> VisualOverride` `1.0.0` — Creates a hair or beard colour override with one of the game's hair colours: drawn with its gradient, as the barber...
- `Hidden { get; init; } -> bool` — True to hide the slot's visual without removing the real equipped item or changing its stats.
- `static Hide(VisualSlot slot, int priority = 0) -> VisualOverride` — Creates a visual override that hides `slot` without altering the equipped item or its stats.
- `Item { get; init; } -> ItemId?` — Item whose visual model, entity, or glider template to display, or null when hiding or clearing.
- `static operator !=(VisualOverride left, VisualOverride right) -> bool`
- `static operator ==(VisualOverride left, VisualOverride right) -> bool`
- `Priority { get; init; } -> int` — Layer priority across mods; higher priority wins (default 0).
- `static Recolor(VisualSlot slot, VisualColors colors, int priority = 0) -> VisualOverride` `0.2.54` — Creates an override that keeps whatever the entity wears in `slot` and draws it with `colors` instead of its dye's...
- `static Show(VisualSlot slot, ItemId item, ItemId? dye = null, VisualOverrideFlags flags = VisualOverrideFlags.None, int priority = 0) -> VisualOverride` — Creates a visual override that displays `item`'s appearance in `slot`.
- `Slot { get; init; } -> VisualSlot` — The visual slot to override or clear.

## VisualOverrideFlags `0.2.51` — Behaviour modifiers for a `VisualOverride`.
enum: None, ApplyWhenEmpty, ClearDye, PreserveAnimationSets

## Visuals `0.2.51` — Entity equipment and glider visual overrides (armour, shields, main-hand weapons, and gliders) with priority layering across mods, client-only local try-on preview...
- `static AddCloakSlot() -> ExtraEquipmentSlot?` `1.0.0` — Give players a slot for a cloak, beside the chest piece they wear.
- `static AddGliderSlot() -> ExtraEquipmentSlot?` `1.0.0` — Give players a slot for a glider that is only looked at: the wing they see is this one, while flight, stamina and...
- `static Available { get; } -> bool` — True when equipment visual overrides (`Visuals.EquipmentCapability`) are active in this process.
- `static BodyAvailable { get; } -> bool` `1.0.0` — True when hairstyle and beard items and hiding (`Visuals.BodyCapability`) are available in this process.
- `const BodyCapability = "visuals.body" -> string` `1.0.0` — Capability row for hairstyle and beard items and hiding (`VisualSlot.Hair`, `VisualSlot.Beard`): the equipment hook...
- `const BodyColorsCapability = "visuals.body_colors" -> string` `1.0.0` — Capability row for drawing skin, eyebrow and eye colours (`VisualSlot.Skin`, `VisualSlot.EyeBrows`...
- `static BodyPartsAvailable { get; } -> bool` `1.0.0` — True when humanoid body-part overrides (`Visuals.BodyPartsCapability`, `VisualSlot.BodyHead` through...
- `const BodyPartsCapability = "visuals.body_parts" -> string` `1.0.0` — Capability row for humanoid body-part overrides on the existing player rig (`VisualSlot.BodyHead` through...
- `static Clear(EntityId entity, VisualSlot slot) -> void` — Clears the calling mod's server-authoritative visual override for `slot` on `entity`, falling back to any...
- `static ClearAll(EntityId entity) -> void` — Clears all of the calling mod's server-authoritative visual overrides on `entity`, leaving other mods' overrides...
- `static ClearAllLocalPreview() -> void` — Clears all of the calling mod's client-only local preview overrides on the local player.
- `static ClearHeldGlow(EntityId entity) -> void` `0.2.65` — Clears the calling mod's server-authoritative held-weapon glow on `entity`, falling back to any lower-priority mod...
- `static ClearInvisibleOutline(EntityId player) -> bool` `1.0.0` — Remove this mod's request for the player's own outline.
- `static ClearItemColors(ItemInstanceRef item) -> bool` `0.2.54` — Removes the tint colours `Visuals.SetItemColors` kept on `item`; its wearer goes back to the item's dye within a...
- `static ClearItemTint(ItemInstanceRef item) -> bool` `1.0.0` — Remove the item's whole-model multiplier, leaving dyes alone.
- `static ClearLocalHeldGlowPreview() -> void` `0.2.65` — Clears the calling mod's client-only local held-weapon glow preview on the local player, revealing any underlying...
- `static ClearLocalOverlayPreview(string key = "") -> void` `1.0.0` — Takes this mod's preview with `key` off the local player.
- `static ClearLocalPreview(VisualSlot slot) -> void` — Clears the calling mod's client-only local preview override for `slot` on the local player, revealing any underlying...
- `static ClearModelColors(EntityId entity, float fadeSeconds = 0) -> void` `0.2.74` — Ends the calling mod's colours on `entity`.
- `static ClearOverlay(EntityId entity, string key = "", float fadeTime = 0) -> bool` `1.0.0` — Takes this mod's layer with `key` off `entity`, at once or fading to nothing over `fadeTime` seconds.
- `static ClearOverlays(EntityId entity, float fadeTime = 0) -> bool` `1.0.0` — Takes every layer this mod put on `entity` off, as `Visuals.ClearOverlay` does one.
- `static ClearSlotLook(ExtraEquipmentSlot slot) -> bool` `1.0.0` — Stop showing the extra slot's item: takes back this mod's `Visuals.SetSlotLook`.
- `static CloakSlot { get; } -> ExtraEquipmentSlot?` `1.0.0` — The local registration for a cloak, including during the reload grace period, or null if absent...
- `static ColorsAvailable { get; } -> bool` `0.2.54` — True when tint colours (`Visuals.ColorsCapability`) are available in this process.
- `const ColorsCapability = "visuals.colors" -> string` `0.2.54` — Capability row for tint colours (`VisualOverride.Colors`, `Visuals.SetItemColors`): kiln.visuals v2 with its...
- `static Effective(EntityId entity, VisualSlot slot) -> VisualOverride?` — Returns the current effective winning visual override for `slot` on `entity` across all active layers (including...
- `static EffectiveChanged -> Action<EntityId, VisualSlot>?` — Raised on the server tick thread when the winning server-authoritative visual override for an `(entity, slot)` pair...
- `static EffectiveHeldGlow(EntityId entity) -> WeaponGlow?` `0.2.65` — Returns the current effective winning held-weapon glow on `entity` across all active layers (including any client...
- `const EquipmentCapability = "visuals.equipment" -> string` — Capability row for equipment visual overrides (`VisualSlot.Head` through `VisualSlot.MainHand`).
- `static GliderAvailable { get; } -> bool` — True when glider visual overrides (`Visuals.GliderCapability`) are active in this process.
- `const GliderCapability = "visuals.glider" -> string` — Capability row for glider visual overrides (`VisualSlot.Glider`).
- `static GliderSlot { get; } -> ExtraEquipmentSlot?` `1.0.0` — The local registration for a cosmetic glider, including during the reload grace period, or null if absent...
- `const HairColorsCapability = "visuals.hair_colors" -> string` `1.0.0` — Capability row for drawing hair and beard colours (`VisualSlot.Hair`, `VisualSlot.Beard` with...
- `static HeldGlowAvailable { get; } -> bool` `0.2.65` — True when held-weapon mesh glows (`Visuals.HeldGlowCapability`) are available in this process.
- `const HeldGlowCapability = "visuals.held_glow" -> string` `0.2.65` — Capability row for held-weapon mesh glows (`Visuals.SetHeldGlow`, `Visuals.SetLocalHeldGlowPreview`): active on...
- `static HeldGlowChanged -> Action<EntityId, WeaponGlow?>?` `0.2.65` — Raised on the server tick thread when the winning server-authoritative held-weapon glow on an entity changes (from...
- `static InvisibleOutlineOf(EntityId player) -> Color?` `1.0.0` — The effective colour requested by the server for this player, including its strength in alpha, or null for no request.
- `static ItemColors(ItemInstanceRef item) -> VisualColors?` `0.2.54` — The tint colours kept on `item` (`Visuals.SetItemColors`), or null when it has none.
- `static ItemDyeChannels(ItemId item) -> int?` `1.0.0` — Number of dye channels in this item's model (0 to 3), or null if the model or its material data cannot be read here...
- `static ItemTint(ItemInstanceRef item) -> Color?` `1.0.0` — The stored whole-model colour and strength, or null.
- `const LineWindCapability = "visuals.line_wind" -> string` `0.2.82` — Capability row for the breeze on swinging lines (`wind` of a model's chains and of a bone set's lines).
- `static LocalOverlayPreview(string key = "") -> OverlayLayer?` `1.0.0` — This mod's preview with `key` on the local player, or null.
- `static ModelColorsAvailable { get; } -> bool` `0.2.74` — True when model colours (`Visuals.ModelColorsCapability`) are available in this process.
- `const ModelColorsCapability = "visuals.model_colors" -> string` `0.2.74` — Capability row for `Visuals.SetModelColors`: on servers (dedicated ones too), which keep the colours and send them...
- `static ModelColorsOf(EntityId entity) -> ShownModelColors?` `0.2.74` — The colours that show on `entity` now, and whether they are the calling mod's; null when nothing is set.
- `static OverlayAvailable { get; } -> bool` `1.0.0` — True when whole-character overlays (`Visuals.OverlayCapability`) are available in this process.
- `const OverlayCapability = "visuals.overlay" -> string` `1.0.0` — Capability row for whole-character overlays (`Visuals.SetOverlay`): on a server (a dedicated server too) they are...
- `static OverlayOf(EntityId entity, string key = "") -> OverlayState?` `1.0.0` — This mod's layer with `key` on `entity`, or null.
- `static OverlaysChanged -> Action<EntityId>?` `1.0.0` — Raised when the layers on an entity change: set, cleared, or gone with the entity or a mod.
- `static OverlaysOf(EntityId entity) -> IReadOnlyList<OverlayState>` `1.0.0` — Every mod's layers on `entity`, the bottom one first; empty when it has none.
- `static Seen(EntityId player, VisualSlot slot) -> SeenGear` `1.0.0` — What a player is seen in, in `slot`, read now: the item (a mod's look before the vanity piece before the armour)...
- `static Set(EntityId entity, VisualOverride entry) -> void` — Sets or clears the calling mod's server-authoritative visual override for one slot on `entity` and syncs any change...
- `static Set(EntityId entity, ReadOnlySpan<VisualOverride> entries) -> void` — Atomically sets or clears a batch of the calling mod's server-authoritative visual overrides on `entity` and syncs...
- `static SetHeldGlow(EntityId entity, WeaponGlow glow) -> void` `0.2.65` — Sets or updates the calling mod's server-authoritative emissive glow on `entity`'s held weapon mesh(es) and...
- `static SetInvisibleOutline(EntityId player, Color tint) -> void` `1.0.0` — While this player is invisible, show them the outline of their own pose.
- `static SetItemColors(ItemInstanceRef item, VisualColors colors) -> void` `0.2.54` — Keeps the three dye colours on one item until `Visuals.ClearItemColors`.
- `static SetItemDye(ItemInstanceRef item, int channel, Color color) -> ItemDyeResult` `1.0.0` — Give this item a dye on channel 0, 1 or 2.
- `static SetItemTint(ItemInstanceRef item, Color tint) -> void` `1.0.0` — Multiply the colour of this held or sheathed weapon or shield on Kiln 1.0 clients.
- `static SetLocalHeldGlowPreview(WeaponGlow glow) -> void` `0.2.65` — Sets a client-only local preview glow on the local player's held weapon.
- `static SetLocalOverlayPreview(OverlayLayer layer) -> void` `1.0.0` — Shows a layer on the local player on this client only (a try-on): it takes the place of this mod's layer with the...
- `static SetLocalPreview(VisualOverride entry) -> void` — Sets or clears a client-only local preview override for one slot on the local player.
- `static SetLocalPreview(ReadOnlySpan<VisualOverride> entries) -> void` — Atomically sets or clears a batch of client-only local preview overrides on the local player.
- `static SetModelColors(EntityId entity, ModelColors colors) -> void` `0.2.74` — Gives one creature's own model a colour and glow of its own, for every player with this Kiln; a game without Kiln...
- `static SetOverlay(EntityId entity, OverlayLayer layer) -> void` `1.0.0` — Draws a mod's own image (or a colour) over everything one character wears and holds: blood, mud, ash, snow.
- `static SetSlotLook(ExtraEquipmentSlot slot, VisualSlot shown, VisualOverrideFlags flags = VisualOverrideFlags.None) -> void` `1.0.0` — Show whatever lies in an extra equipment slot (`Items.RegisterEquipmentSlot`) in `shown`, on every player.
- `static SlotLookOf(ExtraEquipmentSlot slot) -> SlotLook?` `1.0.0` — Where this extra slot's item is shown according to this game's local registrations, or null for no link.
- `static SlotLooks { get; } -> IReadOnlyList<SlotLook>` `1.0.0` — All local links in character sheet order.
- `const SyncCapability = "visuals.sync" -> string` — Capability row for server-to-client visual synchronization (`kiln:visuals` v1).
- `static TryGetModelBounds(GameModelRef model, out Vector3 min, out Vector3 max) -> bool` `0.2.63` — Reads the local bounding box of a prop template's model or an item's icon model before placement.

## VisualSlot `0.2.51` — Equipment, glider or body slot targeted by a visual override (`Visuals`).
enum: Head, UpperBody, Arms, LowerBody, Feet, Shield, MainHand, Glider, Skin `1.0.0`, EyeBrows `1.0.0`, Eyes `1.0.0`, Hair `1.0.0`, Beard `1.0.0`, BodyHead `1.0.0`, BodyEyeBrow `1.0.0`, BodyNeck `1.0.0`, BodyCollar `1.0.0`, BodyChest `1.0.0`, BodyWaist `1.0.0`, BodyCrotch `1.0.0`, BodyUpperArms `1.0.0`, BodyLowerArms `1.0.0`, BodyHands `1.0.0`, BodyUpperLegs `1.0.0`, BodyLowerLegs `1.0.0`, BodyFeet `1.0.0`, Cloak `1.0.0`

## VoicePackInfo `1.0.0` — One of the game's voice packs.
- `DisplayName { get; } -> string` — The voice's name (`VoicePackRef.DisplayName`: "Voice 04").
- `Id { get; } -> VoicePackRef` — The voice.
- `Knowledge { get; } -> uint` — The knowledge query the creator checks before offering the voice, or 0 when it is always offered.
- `Number { get; } -> int` — The creator's number of the voice (1-based), or 0 when it doesn't list it.
- `Resource { get; } -> Guid` — The `keen::VoicePackResource` GUID.

## VoicePackRef `1.0.0` — A voice pack: the game's `VoicePackId`, FNV-1a-32 of the `keen::VoicePackResource` GUID.
- `VoicePackRef()`
- `VoicePackRef(uint Value)`
- `DisplayName { get; } -> string` — The voice's name, never null or empty: the creator's number ("Voice 04"), "Voice 28c5c26c" for one it doesn't list...
- `IsNone { get; } -> bool` — True for `VoicePackRef.None`.
- `static readonly None -> VoicePackRef` — No voice (0).
- `static Of(Guid voicePack) -> VoicePackRef` — The id the game gives the voice pack resource with this GUID.
- `Value { get; init; } -> uint` — The id; 0 is none.

## WeaponGlow `0.2.65` — Emissive glow parameters for an entity's held weapon mesh (`Visuals.SetHeldGlow`).
- `WeaponGlow()`
- `WeaponGlow(Color Color, float Intensity = 1.5, float PulseSpeed = 0, float PulseMinFactor = 0.4, bool ClearOnUnequip = true, int Priority = 0)`
- `ClearOnUnequip { get; init; } -> bool` — When `true` (the default), the server automatically clears this glow if the entity unequips or switches away from...
- `Color { get; init; } -> Color` — Tint colour of the glow (RGB channels; alpha is ignored).
- `Deconstruct(out Color Color, out float Intensity, out float PulseSpeed, out float PulseMinFactor, out bool ClearOnUnequip, out int Priority) -> void`
- `Equals(WeaponGlow other) -> bool`
- `Intensity { get; init; } -> float` — Positive HDR radiance scale (default `1.5`; around `1.0` gives a clear enchant sheen, `2.0`-`4.0` drives vivid HDR...
- `static operator !=(WeaponGlow left, WeaponGlow right) -> bool`
- `static operator ==(WeaponGlow left, WeaponGlow right) -> bool`
- `Priority { get; init; } -> int` — Layer priority across mods; higher priority wins (default `0`).
- `PulseMinFactor { get; init; } -> float` — Minimum intensity fraction at the bottom of each pulse cycle, in `[0, 1]` (default `0.4`; ignored when `PulseSpeed`...
- `PulseSpeed { get; init; } -> float` — Pulse frequency in cycles per second (`0` for a steady glow, e.g. `0.75` for a gentle breathing enchant).
- `static Pulsing(Color color, float intensity = 1.5, float pulseSpeed = 0.8, float minFactor = 0.4, bool clearOnUnequip = true, int priority = 0) -> WeaponGlow` — Creates a pulsing held-weapon glow whose intensity breathes smoothly between `intensity * minFactor` and `intensity`.
- `static Steady(Color color, float intensity = 1.5, bool clearOnUnequip = true, int priority = 0) -> WeaponGlow` — Creates a steady (non-pulsing) held-weapon glow.
