# Character looks: Appearance, CharacterLook, CharacterCatalog

Since 0.2.0-dev.33.17, `Kiln.Visuals` (`<KilnServices>Visuals</KilnServices>`) reads and changes a character's look by name:
its body type, voice, preset, hairstyle, beard and five colours, and its body shape (size). A mod's own hairstyle or
beard can be part of the look too: Kiln keeps it in a look layer of its own that travels with the character, so the
game's save stays a look every game can draw. The body shape lives in the same layer. Mods add named colours, presets and hairstyles and phase 1B
of their own as blocks ([Mod looks](#mod-looks)). The API is
experimental (`KILNX037`): opt in with
`<NoWarn>$(NoWarn);KILNX037</NoWarn>` ([analyzers.md](../modding/analyzers.md#kilnx037)).

| Part | Where | What |
|---|---|---|
| `CharacterLook` | `managed/services/Kiln.Visuals/Looks/CharacterLook.cs` | The look as a record: `Body`, `Voice`, `Preset`, `Hair`, `Beard`, `HairColor`, `BeardColor`, `Skin`, `EyeBrows`, `Eyes`, `NewProportions`, `Parts`; `Decode` / `Encode` of the game's byte forms, `WithPreset`, `FromPreset`, `WithPart`, `WithoutPart`, `WithoutParts`, `Part`, `ToHex` / `FromHex` |
| Id types | same file | `CharacterPresetRef`, `CharacterColorRef`, `VoicePackRef`, `LookItemRef` (a hairstyle, beard or body-part item), `BodyType`, `BodyPartSlot`; each ref has a `DisplayName` |
| `CharacterCatalog` | `Looks/CharacterCatalog.cs`, `Data/character-looks.tsv`, `Data/character-parts.tsv` | The creator's lists in its order (`Presets`, `SkinColors`, `HairColors`, `BeardColors`, `EyeColors`, `EyeBrowColors`, `Voices`, `HairStyles`, `Beards`) with mods' entries after the game's, plus `AllParts`, `Parts`, `Part`, `FindPart` covering game humanoid body parts and registered mod parts (`BodyPartBlock`, `HairBlock`, `BeardBlock`), lookups by id, `Find*` by name or block name, `Nearest` game colour |
| Mod looks | `CharacterColorBlock`, `CharacterPresetBlock` (Kiln.Blocks `Items/CharacterLookBlocks.cs`), `HairBlock` / `BeardBlock` `Colors`, `Unlock`, `Preview`; `Looks/ModLooks.cs` | A mod's named colours, presets ("races") and hairstyles in Kiln's look layer; `LookUnlock` |
| `Appearance` | `Looks/Appearance.cs`, `Looks/AppearanceRuntime.cs` | `Of`, `GameLook`, `Set`; `CharacterLookChangingEvent`, `CharacterLookChangedEvent`, `LookChangeSource` |
| `BodyShape`, `CharacterBody` | `Looks/BodyShape.cs`, `Looks/BodyShapeSync.cs`, `Looks/BodyPhysicsNative.cs` | A character's size: `Height`, `Width`, `Labels`, `Colliders`, `Step`, `Camera`; `CharacterBody.Of`, `Set`, `Reset`; `CharacterLook.Shape` ([below](#body-shape)) |
| `BodyProportions`, `BoneSize` | `Looks/BodyProportions.cs`, `Looks/ProportionSync.cs` | The length and thickness of parts of the body and of single bones: `BodyShape.Proportions` ([below](#proportions-since-020-dev3334)) |
| Body slots | [visuals.md](visuals.md#body-slots-since-020-dev3317-experimental-kilnx037) | `VisualSlot.Skin`, `EyeBrows`, `Eyes`, `Hair`, `Beard`, and `VisualSlot.BodyHead`..`VisualSlot.BodyFeet`: tints of any colour and drawn styles or body parts that don't change the look |
| Custom body parts | [cosmetics.md](../modding/cosmetics.md#body-parts-since-020-dev3318-experimental-kilnx037) | `BodyPartBlock` (`"bodyParts"` in `blocks/*.json`) and `BodyParts.Wear` / `BodyParts.Clear` for custom meshes or game models across the 15 humanoid body slots on the existing player rig |
| Creator & barber | [character-editor.md](character-editor.md) | `CharacterEditor`, `EditorTab`, `EditorRow`, `CharacterEditorOpenedEvent` / `FinishedEvent`: native creator/barber tabs, 3D draft preview and live draft edits |
| Server characters | [server-characters.md](server-characters.md) | A profile's `appearance` by name, including `parts` and mod styles |
| Sample | [mods/samples/CharacterLooks](../../../mods/samples/CharacterLooks/) | `/look`, presets by name, custom body parts (`/look part`), skin and hair tints, `/look height 1.2` and the other size commands, a lock against the barber, a native creator/barber "Looks" tab; a race pack in `blocks/races.json` (`/look races`) |

## Reading a look

```csharp
var look = Appearance.Of(player.Entity);            // null until the character is set up
if (look is not null)
    Log.Info(look.DisplayName);                     // "Preset 07 (Female), Skin 03, Hair: Pony Bun, Hair Colour 12"
```

`Appearance.Of` is the look as players with Kiln see it: the game's look with Kiln's layer over it. `Appearance.GameLook`
is what the game's own bytes hold (what players without Kiln see). Both are for the server world (server or host) on the
tick thread, for players and villagers alike.

On a client, also one joined to a server without Kiln, `Appearance.ClientOf` (since 1.0) is the game's look as that
player's own game holds it, for the local player or any other it draws: the voice a character speaks with, for one. It has
none of Kiln's layer, and answers null when the game cannot tell ([Reading a joined client](../modding/client-reads.md)).

Ids are the game's: FNV-1a-32 of the preset's, colour's or voice's GUID, and the item id for a hairstyle or beard. A look
may name ids the game doesn't have, and Kiln refuses none. `CharacterCatalog` lists the game's own, in the creator's
order, with names that match the creator's tiles: "Preset 07" (the 25 presets the creator offers; the game's other 29
are NPC presets, named by id), "Skin 03", "Hair Colour 12", "Eye Colour 02", "Eyebrow Colour 05", "Voice 04", and the
items' own names for hairstyles and beards. `FindPreset`, `FindColor`, `FindVoice` and `FindStyle` take a name, the
creator's number or the id in hex. The lists come from the running game when it can be read, else from Kiln's shipped
table (`CharacterCatalog.FromGame`).

## Changing a look

```csharp
var hero = CharacterCatalog.FindPreset("Preset 07")!;
Appearance.Set(player.Entity, Appearance.Of(player.Entity)!.WithPreset(hero.Id));
```

`WithPreset` applies the preset's body type, voice, hairstyle, beard, colours and body parts.
`Appearance.Set` raises `CharacterLookChangingEvent` first, writes the look, then raises `CharacterLookChangedEvent`. It
returns false when the entity has no character setup, when the bytes can't be written (tracked writes off on this build,
or kiln.visuals' write of `CharacterSetup` not taken), or when a handler canceled. A preset of `CharacterPresetRef.None`
keeps the character's own (the game draws no body without one).

What goes where (owner picks D1 and D2 of 2026-12-18):

- **The game's bytes** (`CharacterSetup`, saved with the character and sent to every player) get every field whose id a
  game list has. Kiln writes them through kiln.world's tracked writes (as `kiln.visuals`, declared by the native service),
  so the save and every player's game learn of the change as they do of the barber's. The write lands in the next sim
  step; `Of` reads the new look meanwhile.
- **Kiln's look layer** gets a field no game list has: a mod's hairstyle or beard, custom humanoid body-part overrides in
  `CharacterLook.Parts` (since 0.2.0-dev.33.18; any of the 13 non-hair/non-beard `BodyPartSlot` slots: replacing a preset
  part, adding an `EyeBrow` mesh where vanilla presets are empty, or hiding a slot with `LookItemRef.None`), a body type
  other than female or male, or any other unknown id. The bytes keep a value every game draws there: the character's
  current one, or the preset's hairstyle or beard when that is a mod's too. Kiln clients draw the layer's hairstyle, beard
  and body parts through base-layer entries of Kiln's own in the
  [body slots](visuals.md#body-slots-since-020-dev3317-experimental-kilnx037) (using `ApplyWhenEmpty` so empty slots such
  as `EyeBrow` or a bald head draw too; a mod's `Visuals.Set` override or local preview wins over the base layer, a mod's
  recolour colours the hair and beard, and equipped armour hides custom body parts by the game's normal `hideMask`
  rules). Players without Kiln see the game's style and the preset's parts. Kiln players whose game lacks an
  item (for example, an older version of a mod without that part) should see the character's own head, body part, hair
  or beard in that slot. If the server has a stand-in for an item or refused it, everyone should see the character's
  own part. A hair or beard colour that is still available can still colour it. The saved look keeps the mod's part.
  Once the real item replaces the stand-in, the part should return at the next check (every 25 steps, about a second).
  Unloading a mod while the world runs leaves its registered items in place until restart. Players who still have an
  item can keep seeing it (not yet seen in a real game). A mod's colour is drawn the same way: a skin, eyebrow or eye colour
  as a tint of its slot, a hair or beard colour on the hair or beard. A mod's preset is kept and returned by `Of`; what it
  looks like are its fields. A body type other than female or male is kept, but nothing draws it yet.
- **A player's layer** travels with the character (`CharacterData.Carried` of Kiln's owner `kiln-looks`, key `look`). A
  villager's lasts for the session. Applying a preset with `WithPreset` replaces the character's custom parts with
  `CharacterPresetInfo.Parts` and keeps the body shape. The game's presets have no overrides. A new preset in the
  barber's game bytes also replaces the parts. Changing another field keeps them. If the unlock rule refuses a
  preset in those bytes, Kiln restores the previous preset and parts.

**An NPC's look goes on the living NPC, on the server (`Appearance.Set`), not into its template as well.** The server sends
an entity as the difference from its template, and the client fills in the rest from its own copy of that template. With the
same look in both places on the server, the difference is empty: nothing about the look is sent, and a player whose game
doesn't have the template change yet sees its own template's look, and keeps it.

`Barber.Wear` and `BodyParts.Wear` / `BodyParts.Clear` (Kiln.Blocks) go through `Appearance` too: a mod's hair, beard or
body part block goes into the layer, and a game hairstyle or beard goes into the bytes. `CharacterCatalog.AllParts`,
`CharacterCatalog.Parts(slot)` and `CharacterCatalog.FindPart(...)` list both the game's humanoid body parts
(`Data/character-parts.tsv`) and every registered `BodyPartBlock`, `HairBlock` and `BeardBlock` with never-null
`DisplayName` values.

Tints of any colour (a blue skin, pink hair) are not part of the look: they are visual overrides on the
[body slots](visuals.md#body-slots-since-020-dev3317-experimental-kilnx037), held by the mod that sets them.

## Events

```csharp
[Subscribe]
void OnLook(CharacterLookChangingEvent e)
{
    if (e.Source == LookChangeSource.Barber && e.Look.Body != e.Old!.Body) e.Cancel();   // no body change at the barber
}
```

| `Source` | When | Cancel |
|---|---|---|
| `Join` | Kiln first reads a player's look in the world (`Old` is null); again when the player's carried layer arrives after the look (`Old` is the look before it) | first read: the character keeps the look it came with (an edit is dropped; `CharacterLookChangedEvent` is still raised, with that look). Late layer: the character keeps the layer it had, for this visit. The one that arrived stays saved, and at the next join it is part of the look the character comes with |
| `Barber` | the game's bytes changed and Kiln didn't change them: the barber, or anything outside Kiln. A barber draft staged with `CharacterEditor.SetDraft` is one change (on a joined server since 0.2.0-dev.33.42), raised when the editor finishes ([character-editor.md](character-editor.md)) | the old bytes go back; the player's game may show the barber's pick for a moment |
| `Mod` | `Appearance.Set`, `Barber.Wear` | `Set` returns false |
| `Creator` | reserved: not raised yet (the creator runs on a client with no world) | |

`Look` can be edited in `CharacterLookChangingEvent` (any ids, as `Appearance.Set`). While it is raised, `Appearance.Of`
and `GameLook` give the look before the change, and `Appearance.Set` or `Barber.Wear` on the same character edits the
change being decided (no second event; `Set` returns true unless the change is canceled already). Kiln reads each
player's bytes on the server tick to see joins and barber changes; a write of Kiln's own is not taken for the barber's.
Both events run on the server tick thread. An `Appearance.Of` call or edit can process a pending join, carried layer import or barber change before the regular player check. A slot edit then builds on the accepted look.

## Body shape

Since 0.2.0-dev.33.18 (phase 1B; `KILNX037`) a character has a size. Like a mod hairstyle, it lives in Kiln's look
layer (owner pick 2026-12-18): the game's bytes never hold it, so a save and players without Kiln see the game's size.

```csharp
CharacterBody.Set(player.Entity, new BodyShape { Height = 1.2f });        // 1.2 times as tall and as wide
var shape = CharacterBody.Of(player.Entity) ?? BodyShape.Normal;          // null until the character is set up
CharacterBody.Set(player.Entity, shape with { Camera = 1f });            // camera at the game's height
CharacterBody.Reset(player.Entity);                                       // the game's size
```

| Factor | Effect |
|---|---|
| `Height` | The drawn body's size on every axis, about its feet, with its worn gear and held items; also the default for any other factor left null. Drawn on every Kiln client (`visuals.body_scale`). |
| `Width` | How wide the body is; null follows `Height`. Since 0.2.0-dev.33.34 it is drawn, as the thickness of the body's bones against the height ([Proportions](#proportions-since-020-dev3334)); before, it was saved and not drawn, so widths saved earlier show now. No effect on collision. The launcher's preview uses `Height` on every axis. |
| `Labels` | The heights of the nameplate, health bar and interaction prompt over the character (`UiOffsets`); null follows `Height` (`visuals.body_labels`). |
| `Colliders` | Server Jolt hit/push colliders (`visuals.body_colliders`) and server/client movement collider width and height (`visuals.body_step`), without writing `CurrentTransform.scale`; null follows `Height`. |
| `Step` | Maximum step-up height over voxels and props on the server and Kiln client movement prediction (`visuals.body_step`); null follows `Height`. |
| `Camera` | Local Kiln client 3C camera pivot height, shoulder offset and boom arm distance for the local player (`visuals.body_camera`); null follows `Height`. A mod that wants a drawn-only size sets `Colliders`, `Step` and `Camera` to 1. |

Every factor must be finite and above 0. A server can set its own range in `CharacterLookChangingEvent`.
Kiln keeps the requested value even if a squared length would overflow or underflow a normal float. In that case
the affected calculation uses the game's value. `BodyShape.Normal` (every factor 1) is the game's size, and `DisplayName`
reads "Normal size" or "Height 1.2, width 0.9".

The shape is part of the look:

- `CharacterLook.Shape` (never null) is in `Appearance.Of`. `Appearance.Set` with a look whose `Shape` changed sets it,
  and `CharacterBody.Set` is the same as `Appearance.Set` with only the shape changed. Both raise the look events with
  `Source` `Mod`. A handler can cancel the change or edit `e.Look.Shape` as any other field. `Encode` and `GameLook` leave
  the shape out: it is not in the 38 bytes.
- A player's shape travels with the character in the carried layer, so it comes back when the player joins again; the
  barber keeps it. A villager's shape lasts for the session.
- The server sends shapes to Kiln clients on `kiln:bodies` ([visuals.md](visuals.md#body-shapes-since-020-dev3318-experimental-kilnx037)).
  Each Kiln client draws them in its own world: the body, its worn equipment and held items, and the label heights. A
  host draws its own world's shapes directly.

What stays vanilla, by design:

- `CurrentTransform.scale` and the 38 game bytes: never written (owner pick D1). Players without Kiln draw the game's
  size, and server rules that read `CurrentTransform` directly still see scale 1. A Kiln client whose `kiln.visuals`
  predates body shapes or `kiln.internal.body_physics` keeps the game's size for the missing side (the client logs it).
- Players without Kiln draw every character at the game's size, with the game's camera. The server's colliders and
  step height still follow `Colliders` and `Step`, so they meet a shaped character where the server has it: a 2x
  character blocks, pushes and is hit over its 2x shape while their screen draws it at 1x (a 0.5x one is missed where
  its 1x drawing stands). A player without Kiln who is given a shape (a server mod can shape any player) moves on the
  server with the scaled step and capsule while their own game predicts the game's size, so the server may pull them
  back at steps, gaps and doorways. Kiln clients predict with the server's factors. Not seen in a real game yet.
- Mounted riders and creatures: only what has a look is shaped (players; a villager through its look). A rider carried by
  `client_entity_attachment` takes the parent's `RenderTransform` directly and is not multiplied in-place (when the parent
  is missing the game leaves `RenderTransform` untouched, and when present a scaled mount's transform already carries its
  scale).
- The figure at the barber, in the character creator and on the inventory, character and tinting pages has the shape since 0.2.0-dev.33.42
  ([the preview](character-editor.md#body-shape-in-the-preview-since-020-dev3342)); other previews draw at the game's size. The equipment screen's paper doll and `Ui.CreateCharacterPreview` do show body tints
  and mod styles ([Not yet](#not-yet)); the creator's and the character select screen's previews show the saved look.
- Animation: the same clips play on the scaled body; feet may slide a little at large factors.

`CharacterBody.DrawnCapability` (`visuals.body_scale`), `CharacterBody.LabelsCapability` (`visuals.body_labels`),
`visuals.body_colliders`, `visuals.body_step` and `visuals.body_camera` report availability on each side: `Capabilities.Why`
tells why a piece is off on a given build.

### Proportions (since 0.2.0-dev.33.34)

(What else a mod can do to the body: [player-body.md](../modding/player-body.md).) A shape can also change how long and how thick parts of the body are. Experimental (`KILNX037`), and **not yet seen in a
real game**: what follows is how it is built to look.

```csharp
// a dwarf
CharacterBody.Set(player.Entity, BodyShape.Uniform(0.8f) with { Proportions = new()
{
    Legs = new(Length: 0.75f, Thickness: 1.3f), Arms = new(0.9f, 1.3f), Torso = new(0.95f, 1.25f), Head = new(1.15f, 1.15f),
} });

// single bones and groups by name, on top of what the character has: a longer left arm and a thin neck
var shape = CharacterBody.Of(player.Entity) ?? BodyShape.Normal;
CharacterBody.Set(player.Entity, shape with { Proportions = new()
{
    Bones = new Dictionary<string, BoneSize> { ["ArmL"] = new(Length: 1.2f), ["j16"] = new(Thickness: 0.7f) },
} });
var legs = CharacterBody.Of(player.Entity)?.Proportions?.Legs;               // what is set now (null: the game's)
```

- **`BoneSize(Length, Thickness)`** is two factors of the game's, each 1 by default, finite and above 0. Length is along
  the bone: how far the bones that follow it sit. Thickness is how thick the body is drawn around the bone, and how far
  out to its sides the bones that follow sit: a thicker torso sets the shoulders wider and the arms with them. The bones
  that follow don't get thicker themselves.
- **Sizes that do nothing.** A bone with none after it has no length: the toes (`Feet`; the foot up to them belongs to
  `Legs`), the last bones of the fingers, and single bones of the face, which the head's own size moves. `j0` only carries
  the character's place and takes no size. Kiln names such a size in the log once.
- **Parts:** `Head`, `Neck`, `Torso` (spine and shoulders), `Arms`, `Hands`, `Legs`, `Feet`. A part left null has the
  game's length.
- **`Bones`** names single bones (`j40`, `j17_Head`, as `kiln skeleton player` writes them) and groups: `Hips`, `Spine`,
  `Shoulders`, `Neck`, `Head`, `ArmL`, `ArmR`, `HandL`, `HandR`, `LegL`, `LegR`, `FootL`, `FootR`, `Arms`, `Hands`,
  `Legs`, `Feet` and `Body` (all of them). Names are case-sensitive. A name wins over the part, a narrower group over a
  wider one, a single bone over every group. A name the body doesn't have is an `ArgumentException`. Bones of a mod's
  own are not named here.
- **Width.** `Width` against `Height` is the thickness of every bone that has no `BoneSize`. A part or bone that has one
  has exactly its thickness, also 1.
- **Legs and hips.** Other leg lengths lower or raise the hips while the character stands, walks or swims, so that the
  feet stay on the ground. Sitting, riding and climbing leave the hips where the game has them.
- **What does not follow:** colliders, step height, camera and labels go by `BodyShape`'s factors as before, never by the
  proportions, and the server keeps the game's pose, so hits and reach are the game's.
- **What is not corrected:** with other arm lengths a two-handed grip lets go; with other leg lengths the feet can slide,
  and float or sink a little on slopes; armour stretches with the body, and thick limbs can poke through it.
- **Like the rest of the shape** it is part of the look: the same events, saved with the character, and compared by value
  (two shapes with the same names and sizes are equal). Proportions that name nothing read back as null.
- **Kiln clients** get a list per bone on `kiln:body-proportions` (a channel of its own: a Kiln without it draws the
  height alone); a host draws its own world. Players without Kiln see the game's body. It is drawn where
  `CharacterBody.ProportionsCapability` (`visuals.body_proportions`) is available. Mods that use none of it cost nothing.

## Mod looks

A mod adds looks of its own as blocks: named colours (`CharacterColorBlock`), presets (`CharacterPresetBlock`) and
hairstyles and beards (`HairBlock`, `BeardBlock`, [cosmetics.md](../modding/cosmetics.md#hair-and-beards)).
`CharacterCatalog` lists them after the game's entries, `Find*` take their block names (`"my-mod:tiefling"`, or
`"tiefling"`), and a look names them like the game's: `WithPreset(new CharacterPresetRef(handle.Id))`, a colour's
`new CharacterColorRef(handle.Id)`, a hairstyle's `new LookItemRef(handle.Id)`. They live in Kiln's look layer only: the game's bytes keep each one's vanilla
base (a preset's `Base`, a colour's `Base` or the game's colour of its kind closest to it, the game style a hairstyle is
`Like`), so players without Kiln see that and a character keeps a look every game can draw when the mod is gone.

```jsonc
"characterColors": {
  "ember-skin": { "name": "Ember", "kind": "skin", "color": "#b8452c" },
  "ash-blond": { "name": "Ash Blond", "kind": "hair", "color": "#cbb991", "tips": "#efe6cf" },
  "night-hair": { "name": "Night", "kind": "hair", "color": "#1d1b26", "unlock": "mods" }
},
"hair": {
  "elf-braid": { "name": "Elven Braid", "look": { "like": "VC_Hair_04_01_pixie" }, "colors": [ "ash-blond", "Hair Colour 01" ] }
},
"characterPresets": {
  "tiefling": { "name": "Tiefling", "group": "Race", "base": "Preset 08", "skin": "ember-skin", "hairColor": "night-hair",
                "data": { "darkvision": 18 } },
  "elf": { "name": "Elf", "group": "Race", "base": "Preset 06", "hair": "elf-braid", "hairColor": "ash-blond" }
}
```

```csharp
var ember = Blocks.Define("ember-skin", new CharacterColorBlock { Name = "Ember", Kind = CharacterColorKind.Skin, Color = "#b8452c" });
var tiefling = Blocks.Define("tiefling", new CharacterPresetBlock
{
    Name = "Tiefling", Group = "Race", Base = "Preset 08", Skin = ember, Data = new { darkvision = 18 },
});
Appearance.Set(player.Entity, Appearance.Of(player.Entity)!.WithPreset(new CharacterPresetRef(tiefling.Id)));
```

| Block | Fields |
|---|---|
| `CharacterColorBlock` (`characterColors`) | `Kind` (`skin`, `hair`, `beard`, `eyes`, `eyeBrows`), `Color` (`#rrggbb`), `Tips` (hair and beard: the colour at the tips; default the colour), `Base` (the game colour of the kind the bytes keep; default the closest), `Unlock`, `Was` |
| `CharacterPresetBlock` (`characterPresets`) | `Base` (a game preset, required: every field left out is its), `Group` (the mod's word for it: "Race", "Ancestry"; Kiln gives it no meaning), `Body`, `Voice`, `Hair`, `Beard` (`none` for none), `HairColor`, `BeardColor`, `Skin`, `EyeBrows`, `Eyes` (a mod's block or a game name), `Parts` (head and neck to feet: a `bodyParts` block of that slot, by name, `mod:name` or its handle, one of the game's parts of the slot such as `VC_Body_Chest_01`, or `none` to hide it; see below), `Places` (parts in mods' [places](#places-and-parts), since 0.2.0-dev.33.34: `{ "my-mod:back": "my-mod:pack" }`, or block names of this mod), `Preview`, `InCreator` (since 0.2.0-dev.33.42: also a tile in the game's own creator and barber; default false), `Unlock`, `Data` (any JSON: the mod's own, read back as `CharacterPresetInfo.Data`), `Was` |
| `HairBlock`, `BeardBlock` | `Colors` (the colours a picker offers it in: mod colours or the game's), `Unlock`, `Preview` |

Colours and presets are server data (`clients: none`): a Kiln client draws a mod's colour from the colour itself, sent with
the look, and needs no mod. A hair or beard colour runs from `Color` at the root to `Tips`; the game draws hair through a
gradient image, and Kiln makes none of its own yet, so clients draw it with the gradient of its `Base` (the nearest game
hair colour without one). Both colours travel with the look ([visuals.md](visuals.md#body-slots-since-020-dev3317-experimental-kilnx037)),
ready for Kiln-made gradients.

`Unlock` says who may pick it: `always` (the default), `mods` (only a mod gives it: `LookUnlock.ModOnly`),
`knowledge:<name>` (a knowledge the character has, `LookUnlock.Knowledge`), or in code `LookUnlock.When(test, "VIP")`.
A picker asks `LookUnlock.Allows` (`CharacterColorInfo.Unlock`, `CharacterPresetInfo.Unlock`, `LookItemInfo.Unlock`);
mods always may (`Appearance.Set`). The game's own creator and barber offer a mod's preset as a tile when its block says
`"inCreator": true` (since 0.2.0-dev.33.42, [how](character-editor.md#mods-presets-in-the-games-own-list-since-020-dev3342)). They don't offer mod
colours (pickers and mods do). A mod's hairstyle or beard is in the barber's and the character screen's lists of Kiln clients, with the
preview of the game style it is like, for everyone. So the server checks what comes in through the game's bytes: a barber
pick the rule refuses is put back (the bytes and the layer as they were), and a joining character whose bytes hold a
refused one (made in the creator) gets its base. A mod's content in a joining character's bytes moves to the layer, so
players without Kiln get the base. The layer itself is Kiln's and is not checked again: on a client-side character it
travels with the character's carried data, which a modified game can edit like the character itself
([character-data.md](character-data.md)); a server that must hold looks back keeps the characters on the server
([server-characters.md](server-characters.md)). Previews are PNGs in the mod's folder for pickers, shown where the mod's
files are; a missing or broken one is left out with an error, and the block stays.

Since 0.2.0-dev.33.42 applying a preset gives its `Parts`; an older Kiln only keeps them with the preset.
For example, `"parts": { "head": "races:horns", "hands": "VC_Body_Hands_01", "feet": "none" }`
selects a mod's head, the game's hands and hidden feet. Each omitted slot uses the base preset.
Use `mod:name` to identify a block unambiguously. A part can register before or after the preset. A missing
part or one for the wrong slot leaves that slot at its base and produces a block diagnostic. The preset still loads.
When a provider loads or reloads, a fresh catalog lookup gives the parts available for the next application. If a serialized handle such as `races.horns` also names a local block, use `races:horns` to select the provider explicitly.

Use `WithPreset` or `CharacterPresetInfo.Look` to apply the preset. Applying it again resets the parts again.
`WithPart` then overrides a slot and `WithoutPart` returns it to the base. `Appearance.Set` stores the resulting
look as supplied. Setting the `Preset` id alone does not apply the preset. The game's bytes keep the base preset.
The layer keeps the chosen item ids even if a mod disappears. Missing items fall back to the game mesh.
Hidden slots and available items still apply. Loading a saved layer preserves those choices, including an empty
list of overrides. A preset leaves the character's size unchanged.

[CharacterEditor](character-editor.md) stages these parts with the draft. The creator saves them in the new
character's sidecar. A hosted barber applies them on the host, and since 0.2.0-dev.33.42 a joined server with that Kiln or a newer one does too
([how](character-editor.md#a-draft-on-a-server-the-player-joined)). Any other joined server applies only the vanilla draft fields. If a character instead arrives with a known mod preset id in the game bytes, Kiln supplies its parts
on join unless the layer already has a preset or parts, or its unlock rule refuses the pick.

If the game refuses a write, `Appearance.GameLook` shows the bytes that remain. Kiln keeps the accepted
preset and its parts for subsequent edits in that session. An unrelated slot edit cannot restore a
refused preset. If the character's saved data cannot be read right now, on join or after an import, `Appearance.Of`
returns null and edits return false. Kiln retries on the next appearance access, import or visit.
A profile edit that needs the previous layer fails then too.
Changing one part preserves unknown item ids, unrecognized slot names and other saved fields.
Kiln draws only the slots it recognizes.

**A character's saved layer is only replaced by a change made after it was read.** Reading it writes
nothing.

- While the world's saved data isn't read yet, and before the character's id has arrived, the character
  isn't known: a change lasts for the session and is joined with the saved layer once the character is.
  Where both have something, the saved layer wins; of two presets, the saved one stays with its own
  parts.
- A handler that cancels the `Join` change of a late layer keeps what shows. The saved one stays, and a
  later change puts only what it changes into it.
- A saved layer that can be read and holds no look Kiln understands (another Kiln's format, an edited
  file) isn't shown and isn't written over. When another look has to be saved, the old text is kept
  beside it in the character's carried data first, as `look-unreadable` (then `look-unreadable-2` to
  `-4`). With all four taken, a new look lasts for that visit only.
  `kiln.log` says each of these once. A server profile that names part of a look builds on nothing then, and
  the old text is kept the same way.

## Places and parts

Since 0.2.0-dev.33.34, experimental (`KILNX037`), not yet seen in a real game. A mod can put parts of its own on the
character beside the game's 15 body slots, any number of them: a **place** holds one part, a mod makes as many places as
it wants, and any mod can offer parts for any place. A part is a `BodyPartBlock` that names a `Place` instead of one of
the game's slots. How to write the blocks and make the models: [cosmetics.md](../modding/cosmetics.md#body-parts-since-020-dev3318-experimental-kilnx037).

```csharp
var places = BodyPlaces.All;                                   // every place of the loaded mods, with its parts
var parts = BodyPlaces.PartsFor("my-mod:back");                // also the registry kiln:bodyPlaces
BodyPlaces.Set(player.Entity, "my-mod:back", "my-mod:pack");   // server: saved and sent
BodyPlaces.Set(player.Entity, "my-mod:back", "my-mod:pack",
    new PartColors { Main = new Color(184, 69, 44) });         // with a colour of the part's own
var worn = BodyPlaces.Of(player.Entity);                       // server and client
BodyPlaces.Clear(player.Entity, "my-mod:back");

BodyPlaces.TryOn(player.Entity, "my-mod:back", parts[0].Id);   // client: only on this PC, not saved
var tried = BodyPlaces.TriedOn(player.Entity);                 // client: what is tried on, by place (since 1.0)
BodyPlaces.EndTryOn(player.Entity);
var state = BodyPlaces.StateOf(player.Entity, "my-mod:back");  // client: drawn, or why not

BodyRegions.Hide(player.Entity, "my-mod:ears");                // server: a region of the game's own body
BodyRegions.Show(player.Entity, "my-mod:ears");
var hidden = BodyRegions.HiddenOn(player.Entity);              // each with who asks for it
```

- **Undo one try-on.** Since 1.0, `BodyPlaces.EndTryOnAt(player.Entity, "my-mod:back")` removes just your mod's
  choice for that place. It returns true if there was one. `TryOn` with a null part shows the place empty.
  Each mod keeps its latest choice per place. The last mod to choose wins, and `TriedOn` shows those visible
  choices. Undoing a choice or unloading that mod reveals the next one, or what the character wears now.
  `EndTryOn(player.Entity)` still clears all mods' choices on that character. Changing worlds clears them too.
  Try-ons stay on this PC. A 1.0 client can undo one place with a 33.x server. A 33.x client keeps its old
  controls with a 1.0 server. The new behaviour has been tested with a simulated client and still needs a game check.
- **Saved and sent.** What a character wears is in Kiln's look layer: saved with the character, restored on join and
  respawn, sent to players who have Kiln. The game's own bytes don't change, so players without Kiln, and an older Kiln,
  see the plain character. A layer without places is saved byte for byte as before. The parts of a mod that isn't loaded
  stay saved and come back with it.
- **A change of the look.** `Set`, `Clear` and `ClearAll` go through `CharacterLookChangingEvent` (a handler may edit
  `CharacterLook.Places` or cancel) and `CharacterLookChangedEvent`, like `Appearance.Set`. `CharacterLook.Places`,
  `WithPlace`, `WithoutPlace` and `WithoutPlaces` change them with the rest of a look. A preset change (the barber's too)
  takes the places' parts off; `WithPreset` with a mod's preset puts that preset's own `Places` on. Hidden regions asked
  for with `BodyRegions.Hide` stay until `Show`.
- **On a client**, `BodyPartsShownEvent` says when what a character shows on this PC changed: the server's list, or a
  `TryOn`. Taking off a part keeps the try-on. It ends when the character leaves this client's world, even if the
  game later reuses its id. [Try-ons and turns](../modding/player-body.md) follow the same rule at a distance.
- **Capabilities:** `visuals.body_places` (drawing parts) and `visuals.body_regions` (hiding regions). `Capabilities.Why`
  tells why one is off on a given game build. Saving and sending work without them.

### Hide a bow preview while a weapon is in hand

Since 1.0, a client mod can follow [the ranged hand](players.md#the-ranged-hand) on its own
player and everyone it has loaded. This example gives everyone the same decorative bow.
Run it once on the client thread when the world and player list are ready, for example in
a one-time `Client.Tick` handler. The mod supplies the place and part. Body places still
use the experimental opt-in `KILNX037`.

```csharp
if (!Capabilities.Is(Client.RangedWeaponCapability) || !Capabilities.Is(BodyPlaces.Capability)) return;
if (BodyPlaces.FindPart("my-mod:bow") is not { } bow) return;
void UpdateBow(EntityId who, RangedWeapon hand)
{
    if (!hand.Known || hand.InHand)
    {
        if (BodyPlaces.EndTryOnAt(who, "my-mod:back")) Log.Info($"Removed the bow preview for {who}");
    }
    else if (!BodyPlaces.TryOn(who, "my-mod:back", bow.Id)) Log.Warn($"Cannot show the bow for {who}");
}
Client.RangedWeaponChanged += UpdateBow;
UpdateBow(Client.LocalPlayer, Client.GetRangedWeapon(Client.LocalPlayer));
if (Client.TryGetOtherPlayers(out var others))
    foreach (var p in others)
        if (p.IsLoaded) UpdateBow(p.Entity, Client.GetRangedWeapon(p.Entity));
```

This removes only this mod's preview in that place. It leaves equipment and saved looks
alone. The preview returns on a known empty hand. The event runs before the client builds
the frame's equipment models. Nobody has timed the visible change in a game yet.

## Server characters

A server character profile can name a look instead of giving its 38 bytes
([server-characters.md](server-characters.md#profile-files)):

```json
"appearance": {
  "set": {
    "preset": "Preset 07",
    "skin": "Skin 03",
    "hair": "Pony Bun",
    "parts": { "chest": "character-looks:elder-chest", "hands": "none" }
  }
}
```

The fields are `body` (`female` or `male`), `preset`, `voice`, `hair`, `beard` (`none` for none), `hairColor`,
`beardColor`, `skin`, `eyeBrows` and `eyes`, by `CharacterCatalog` name, and (since 0.2.0-dev.33.18) `parts`: an object
mapping a `BodyPartSlot` name such as `head`, `eyeBrow`, `chest`, `hands` or `feet` to a mod block key, a
`CharacterCatalog` part name, or `"none"` to hide that slot (the hairstyle and beard are named by `hair` and `beard`, not
in `parts`). The preset applies first, as the creator applies it (a mod preset's own body parts with it), then each
named field and body part. They apply over
`data` when it is given, else over the character's own look, so a server can choose a race by preset and keep the rest
of what the player made. Raw hex ids are refused.

A mod's look is named by its block name, `mod:block` or the block alone (`"preset": "character-looks:tiefling"`,
`"skin": "ember-skin"`), or by its display name. The game's bytes get each one's base and stay vanilla-valid; Kiln's look
layer (the character's carried `kiln-looks` data) gets the mod's ids and the body parts after the character's carried
data is in place, so `modData: "reset"` does not clear them. Only the named fields change there: naming a preset sets
every field and the body parts (the stored parts go, the preset's own and then the named ones are set; the stored body
shape stays); otherwise only the named fields and body part slots. Raw `data` without names sets every field the bytes hold, so the layer's looks and body parts go (its shape
stays), before the profile's `modData` is put in place: a captured profile, whose `modData` holds the layer its bytes go
with, keeps the captured mod looks. `"appearance": "reset"` clears the whole layer, after the `modData`. An unknown name fails the profile with the part, the name and the
choices, the mods' by block name, so a mod that isn't loaded on the server shows.

`shape` sets the [body shape](#body-shape): `"appearance": {"set": {"preset": "Preset 07", "shape": {"height": 1.2,
"width": 1.1}}}`. Its fields are `height` (default 1), `width`, `labels`, `colliders`, `step` and `camera` (left out:
follows `height`), each finite and above 0, and since 0.2.0-dev.33.34 [`proportions`](#proportions-since-020-dev3334):
`"shape": {"height": 0.8, "proportions": {"legs": {"length": 0.75, "thickness": 1.3}, "bones": {"j40": {"length": 1.2}}}}`
(`head`, `neck`, `torso`, `arms`, `hands`, `legs`, `feet` and `bones`; a `length` or `thickness` left out is 1; a name
the body doesn't have fails the profile). A shape alone keeps the character's own 38 bytes. It is saved to the
character's look layer when the upload is committed, after the named looks; without a `shape` the character keeps the
one it has. A captured profile carries the character's shape.

The launcher's server character profile editor sets these with the same look editor as the save editor (below; Servers >
Characters > a profile > Appearance > Set > Edit look, in the whole dialog): preset pictures, colour swatches, hairstyle
and beard pictures, body type and voice, each tab with an "as it is" tile that leaves the field to the capture, the
preset or the player. It writes the names above (styles by their full name, "Hair: Pony Bun"). Kiln's style names repeat
for five hairstyles and four beards (four "Pony Bun"s) and `FindStyle` takes the first of a name, so the editor names
each later one by its item id in hex without `0x` ("910b2b2d"), which `FindStyle` also reads: every style can be picked.
(A repeated style whose id is all digits would have no name a server takes; no such style exists today.) A mod's look
name (`mod:block`) shows as a card with the block's name made readable and its mod's name and icon, and can be taken
off; it is not a name "from a newer game". The `parts` show as cards on the Body parts tab (each can be taken off; the
launcher has no catalog of mod parts to add one from); the `shape`'s height and width are picked from figure tiles on
the Body size tab. The preview uses height on every axis; the game draws the width too (since 0.2.0-dev.33.34). A preset tile takes the other game names out; the mod looks
(`mod:block` names), the `parts`, the `shape` and any member the launcher doesn't know stay, as the server applies the
preset first and then each named look and part. The Body type tab says so when there are mod looks.

## In the launcher's save editor

The save editor (the launcher's Editor page, and the Deck's) has an Appearance tab laid out as the game's creator: a
large view of the character (`launcher/src/editor/kiln/LookViewport.jsx`: the camera views whole body, head and eyes, as
the creator's tabs switch them, and turning by drag; a renderer registers through `registerLookRenderer`, until then a
drawn stand-in in the look's colours) and the creator's tabs in its order (body type with the presets, skin, hair, hair
colour, beard, beard colour, eyes, eyebrows, voice) with Kiln's own after them (body size, body parts, mod looks). Every
choice is a picture: the creator's own preset, hairstyle and beard pictures and voice clips from the player's game (Game
art `looks/`, [gameart.md](../launcher/gameart.md)), the creator's colour swatches; no text inputs or number lists. The
lists are Kiln.Visuals' table of the selected install's game build (`launcher/src/editor/data/character-looks.json`, made
offline by `launcher/scripts/gen-character-looks.ts`; never from a running game). Every tile is a look of the game's own
lists, so an edited save always holds a look the game draws without mods: the editor and the launcher's
`editor_write_save` both refuse a changed part whose id no list has (`kiln_manage::saves::editor_look`). Parts the save
already had stay as they are. A mod's look in Kiln's layer (below) shows as a card on its tab (a mod item's name and mod
when the mod overlay has it, else what it is: "A mod's skin colour"; never a raw id), with a gold mark on the tab;
"Take off" takes it out of the layer, as does picking a game look for that part, as `Appearance.Set` does; the Mod looks
tab lists them all with "Remove mod looks" (the body size stays: it has its own tab).

Kiln's tabs also put looks on. The Mod looks tab shows every enabled mod's races, colours, hairstyles and beards as
picture tiles, grouped under the mod's name and icon (a look's own preview picture, else its colour or the game style
it is like, else a drawn figure); a look only mods may give (`Mods only`) is not offered, a knowledge-locked one shows
its lock. They come from the Game art's `editor-assets/modded/looks.json` (`kiln_manage::gameart::modded_looks`: what
`Kiln.Blocks` reported once the game loaded the mod, with each mod's name, its looks' names, unlocks, pictures and a
race's own look; an enabled mod without content is read for its looks too). A pick is written as `Appearance.Set` does
it (`launcher/src/editor/kiln/mod-looks.js`, `AppearanceRuntime.Split`): the look Kiln draws with the pick in it, split
into the game's bytes (only the game's own looks: a mod style's game like-style, a mod colour's base or the game colour
of the field closest to it, else the bytes' own) and Kiln's layer (the mod's look). A race is `WithPreset`: the race's
preset, then every look it names, its body parts cleared and the body size kept, then the split (the launcher does not
give a race's own `parts` yet; the game's `WithPreset` does). The Body parts tab
shows each slot on a small figure; a slot offers "The game's" (no part set), "Hidden" (0), the mods' parts and the
game's own (the parts table Kiln ships, `character-looks.json` `parts`); a pick writes the layer's `Parts`. The Body
size tab has the profile editor's height and width figure tiles; a pick writes the layer's `Shape` height and width and
keeps every other factor and any member the launcher doesn't know; "Normal size" takes `Shape` out. The 3D view uses
height on every axis: since 0.2.0-dev.33.34 the game draws the width, the view does not. Proportions a look holds are kept. An enabled mod Kiln has not read yet is named in one sentence ("Start the game once so Kiln can read
the looks of ..."). Each layer field needs a game Kiln that reads it (a mod hairstyle or beard 0.2.0-dev.33.17; colours,
races, body parts and size 0.2.0-dev.33.18, which keeps them when it writes the layer again): with an older one the
tiles stay off and one sentence opens the Runtime page (on the Mod looks tab also while a mod Kiln has not read yet
waits, before the sentence naming it: a game Kiln older than 0.2.0-dev.33.18 never reports a mod's races, colours or
parts, so starting the game alone would not bring them); "Take off" still works. The layer's custom body parts are cards
on the Body parts tab, each with "Take off", and "Take off body parts" takes them all out ("Remove mod looks" too). A
game preset tile sets the game's look beneath and keeps every mod look and body part (a mod's preset in the layer gives
way to the picked one): unlike `WithPreset` at the barber, the editor never takes off a mod's look the player didn't
take off. The layer is written with the save (`editor_look_write`: the game closed, the save and the sidecar compared
with what was read (a character with no sidecar yet: none there), both backed up, the layer first, its sidecar's
`revision` one higher so a server takes the copy; a new sidecar starts at revision 1, and none is made while the
character's Kiln data is only in its older `<id>.json.prev`, which Kiln reads when `<id>.json` is missing). A read-only
save stays as it is.

**Parts in mods' places** (since 0.2.0-dev.33.34). Above the slots, the Body parts tab has every place of an installed
mod (`bodyPlaces` blocks) with "None" and each part a mod has for it, then the worn part's three colours: the
character's own, a swatch, or on the desktop any colour. A pick writes the layer's `Places`, as Kiln saves it
(`{"mod-id:place": {"part": item, "colors": [0xRRGGBB or null, ...]}}`); hidden regions the save already holds stay.
The 3D view draws the part beside the game's, and bones of a mod's own at rest. Clothes and gear don't hide it there,
and hidden regions stay drawn: one line under the part says so (also for a mod's hairstyle or beard that hides one). A
game Kiln older than 0.2.0-dev.33.34 gets no places offered, and the server character profile editor has none.

## The byte forms

For tools that read saves (the launcher's save editor, `crates/kiln-manage/src/saves.rs`): `CharacterLook.Decode` and
`Encode` are the reference. Every number is little-endian; ids are as above (0: none).

| Field | Offset (38 bytes, saves and the creator upload) |
|---|---|
| body type (u8: 0 female, 1 male) | 0 |
| voice (u32) | 1 |
| preset (u32) | 5 |
| hairstyle item (u32) | 9 |
| beard item (u32) | 13 |
| hair colour (u32) | 17 |
| beard colour (u32) | 21 |
| skin colour (u32) | 25 |
| eyebrow colour (u32) | 29 |
| eye colour (u32) | 33 |
| new proportions (u8, 0 or 1) | 37 |

Characters before revision 5 have the 37-byte packed form (no proportions byte, read as 0). In a server character upload
the 38 bytes follow the `player_character` header (`ServerCharacterWire`). Kiln's look layer is not in the game's save: it
is in the character's carried data (`kiln/data/characters/<id>.json`, [character-data.md](character-data.md)), owner
`kiln-looks`, key `look`, an object with the unsigned fields `Preset`, `Voice`, `Hair`, `Beard`, `HairColor`,
`BeardColor`, `Skin`, `EyeBrows` and `Eyes` (0: the game's field shows), `Body` (a body type other than 0 and 1; null
or missing: the game's), and optional `Parts` (an object mapping `BodyPartSlot` names to unsigned item IDs, where 0
hides the slot) and `Shape` (null or missing: the game's size; else an object with `Height` and the optional
`Width`, `Labels`, `Colliders`, `Step` and `Camera`, as `BodyShape`; a factor that is not finite and above 0 reads as 1). A
save editor that shows a character's look puts the layer's set fields over the bytes.

## Not yet

- Previews: the equipment screen's paper doll and `Ui.CreateCharacterPreview` show the local player's skin, eyebrow and
  eye tints (body slot colours, when `visuals.colors_preview` and `visuals.body_colors` are both on), each preview with
  its own copy; a mod hairstyle or beard should show there too, as the preview takes the same resolved slots the world
  draws. The paper doll shows the body shape since 0.2.0-dev.33.42
  ([the preview](character-editor.md#body-shape-in-the-preview-since-020-dev3342)). They do not show a free hair colour's
  gradient (the preview binds its gradient in `preview/Update`, not hooked). Not seen in a real client. The character creator's and barber's 3D preview draws a draft's mod hairstyles,
  beards and body tints through [CharacterEditor](character-editor.md).
- A preset's tile in the game's own list shows its `Preview` or its base's picture; tiles drawn from a look, body shape in presets and body shape sliders in the creator are later phases;
  creator and barber tabs are mods' own ([CharacterEditor](character-editor.md), `EditorTab`).
- A free hair colour (a tint, or a mod's hair colour) is drawn with a game hair colour's gradient (its `Base`, else the
  nearest); exact colours need Kiln-made gradient images.
- The game's barber and character screen lists show a mod hairstyle with its base style's preview and offer it to
  everyone: its `Preview` and `Unlock` are for Kiln's pickers, and the server puts back a refused barber pick (a refused
  one a character joins with gets its base).
- In the game, `Preview` and `Unlock` count for presets with `inCreator` ([since 0.2.0-dev.33.42](character-editor.md#mods-presets-in-the-games-own-list-since-020-dev3342)).
  Those of other presets, of colours and of styles are read only by mods, through `CharacterCatalog` (a mod's `EditorTab` can show them). The launcher's save editor shows a mod look's `Preview` and
  a lock that names its rule (since 0.2.0-dev.33.18); it does not run the rule.
- A preset's `Parts` show in the creator's and barber's 3D preview since 0.2.0-dev.33.42
  ([CharacterEditor](character-editor.md#body-parts-in-the-preview-since-020-dev3342)); the launcher's race pick clears them (its
  `editor-assets/modded/looks.json` names them; it doesn't apply them). Eyebrows are no preset part (`parts.eyeBrow` is
  refused): a preset gives its eyebrow colour only.
- Parts in mods' places and hidden regions are drawn in the world and, since 0.2.0-dev.33.42, on the figure at the barber, in the creator
  and on the player's own pages. `Ui.CreateCharacterPreview` and the journal show the character without them.
- The barber is watched on the server tick, not stopped before it applies: a canceled change may show for a moment.
- A barber pick put back after two failed writes. If a hosted barber draft is decided while a mod's look write is still
  on its way, a refused hairstyle or beard is put back to the style that write sets (what `Appearance.Of` reads then).
  When that write and the draft's own write both fail, Kiln applies the put-back once the game's update for the draft
  arrives. If a later write of Kiln's has already left exactly the bytes of that update, Kiln can't see it arrive: the
  character keeps the style its game bytes have, the one from before the failed writes, and no event says so. The
  `Barber` events gave the put-back style. The refused style is never given, and the bytes keep only the game's ids.

RE: [character-editor-body.md](../../re/character-editor-body.md) (body colours, scale),
[character-editor-creator.md](../../re/character-editor-creator.md) (the creator, the barber's write).
