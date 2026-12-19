# Character looks: Appearance, CharacterLook, CharacterCatalog

Since 0.2.0-dev.33.17, `Kiln.Visuals` (`<KilnServices>Visuals</KilnServices>`) reads and changes a character's look by name:
its body type, voice, preset, hairstyle, beard and five colours, and its body shape (size). A mod's own hairstyle or
beard can be part of the look too: Kiln keeps it in a look layer of its own that travels with the character, so the
game's save stays a look every game can draw. The body shape lives in the same layer. This is phase 1A and phase 1B
of the character editor. The API is experimental (`KILNX037`): opt in with
`<NoWarn>$(NoWarn);KILNX037</NoWarn>` ([analyzers.md](../modding/analyzers.md#kilnx037)).

| Part | Where | What |
|---|---|---|
| `CharacterLook` | `managed/services/Kiln.Visuals/Looks/CharacterLook.cs` | The look as a record: `Body`, `Voice`, `Preset`, `Hair`, `Beard`, `HairColor`, `BeardColor`, `Skin`, `EyeBrows`, `Eyes`, `NewProportions`; `Decode` / `Encode` of the game's byte forms, `WithPreset`, `FromPreset`, `ToHex` / `FromHex` |
| Id types | same file | `CharacterPresetRef`, `CharacterColorRef`, `VoicePackRef`, `LookItemRef` (a hairstyle or beard item), `BodyType`; each has a `DisplayName` |
| `CharacterCatalog` | `Looks/CharacterCatalog.cs`, `Looks/Data/character-looks.tsv` | The creator's lists in its order (`Presets`, `SkinColors`, `HairColors`, `EyeColors`, `EyeBrowColors`, `Voices`, `HairStyles`, `Beards`), lookups by id, `Find*` by name, `Nearest` colour |
| `Appearance` | `Looks/Appearance.cs`, `Looks/AppearanceRuntime.cs` | `Of`, `GameLook`, `Set`; `CharacterLookChangingEvent`, `CharacterLookChangedEvent`, `LookChangeSource` |
| `BodyShape`, `CharacterBody` | `Looks/BodyShape.cs`, `Looks/BodyShapeSync.cs`, `Looks/BodyPhysicsNative.cs` | A character's size: `Height`, `Width`, `Labels`, `Colliders`, `Step`, `Camera`; `CharacterBody.Of`, `Set`, `Reset`; `CharacterLook.Shape` ([below](#body-shape)) |
| Body slots | [visuals.md](visuals.md#body-slots-since-020-dev3317-experimental-kilnx037) | `VisualSlot.Skin`, `EyeBrows`, `Eyes`, `Hair`, `Beard`: tints of any colour and drawn styles that don't change the look |
| Server characters | [server-characters.md](server-characters.md) | A profile's `appearance` by name |
| Sample | [mods/samples/CharacterLooks](../../../mods/samples/CharacterLooks/) | `/look`, presets by name, skin and hair tints, `/look height 1.2` and the other size commands, a lock against the barber |

## Reading a look

```csharp
var look = Appearance.Of(player.Entity);            // null until the character is set up
if (look is not null)
    Log.Info(look.DisplayName);                     // "Preset 07 (Female), Skin 03, Hair: Pony Bun, Hair Colour 12"
```

`Appearance.Of` is the look as players with Kiln see it: the game's look with Kiln's layer over it. `Appearance.GameLook`
is what the game's own bytes hold (what players without Kiln see). Both are for the server world (server or host) on the
tick thread, for players and villagers alike.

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

`WithPreset` applies a preset the way the creator's preset tile does: its body type, voice, hairstyle, beard and colours.
`Appearance.Set` raises `CharacterLookChangingEvent` first, writes the look, then raises `CharacterLookChangedEvent`. It
returns false when the entity has no character setup, when the bytes can't be written (tracked writes off on this build,
or kiln.visuals' write of `CharacterSetup` not taken), or when a handler canceled. A preset of `CharacterPresetRef.None`
keeps the character's own (the game draws no body without one).

What goes where (owner picks D1 and D2 of 2026-12-18):

- **The game's bytes** (`CharacterSetup`, saved with the character and sent to every player) get every field whose id a
  game list has. Kiln writes them through kiln.world's tracked writes (as `kiln.visuals`, declared by the native service),
  so the save and every player's game learn of the change as they do of the barber's. The write lands in the next sim
  step; `Of` reads the new look meanwhile.
- **Kiln's look layer** gets a field no game list has: a mod's hairstyle or beard, a body type other than female or
  male, or any other unknown id. The bytes keep a value every game draws there: the character's current one, or the
  preset's hairstyle or beard when that is a mod's too. Kiln clients draw the layer's hairstyle and beard (a base-layer
  entry of Kiln's own in the [body slots](visuals.md#body-slots-since-020-dev3317-experimental-kilnx037), drawn on a bald
  or beardless character too; a mod's `Hair` or `Beard` item or hiding wins over it, and a mod's recolour colours it);
  players without Kiln, and Kiln players without the mod, see the game's style. Other layer fields (a mod preset or
  colour, a body type) are kept and returned by `Of`, but nothing draws them yet.
- **A player's layer** travels with the character (`CharacterData.Carried` of Kiln's owner `kiln-looks`, key `look`). A
  villager's lasts for the session.

`Barber.Wear` (Kiln.Blocks, unchanged signature) goes through `Appearance` too: a mod's hair or beard block goes into the
layer, a game style into the bytes.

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
| `Join` | Kiln first reads a player's look in the world (`Old` is null); again when the player's carried layer arrives after the look (`Old` is the look before it) | first read: the character keeps the look it came with (an edit is dropped; `CharacterLookChangedEvent` is still raised, with that look). Late layer: the character keeps the layer it had |
| `Barber` | the game's bytes changed and Kiln didn't change them: the barber, or anything outside Kiln | the old bytes go back; the player's game may show the barber's pick for a moment |
| `Mod` | `Appearance.Set`, `Barber.Wear` | `Set` returns false |
| `Creator` | reserved: not raised yet (the creator runs on a client with no world) | |

`Look` can be edited in `CharacterLookChangingEvent` (any ids, as `Appearance.Set`). While it is raised, `Appearance.Of`
and `GameLook` give the look before the change, and `Appearance.Set` or `Barber.Wear` on the same character edits the
change being decided (no second event; `Set` returns true unless the change is canceled already). Kiln reads each
player's bytes on the server tick to see joins and barber changes; a write of Kiln's own is not taken for the barber's.
Both events run on the tick thread on the server world.

## Body shape

Since 0.2.0-dev.33 (phase 1B; `KILNX037`) a character has a size. Like a mod hairstyle, it lives in Kiln's look
layer (owner pick 2026-12-18): the game's bytes never hold it, so a save and players without Kiln see the game's size.

```csharp
CharacterBody.Set(player.Entity, new BodyShape { Height = 1.2f });        // 1.2 times as tall and as wide
var shape = CharacterBody.Of(player.Entity) ?? BodyShape.Normal;          // null until the character is set up
CharacterBody.Set(player.Entity, shape with { Width = 0.9f });            // slimmer, same height
CharacterBody.Reset(player.Entity);                                       // the game's size
```

| Factor | Effect |
|---|---|
| `Height` | The drawn body's height, about its feet; also the default for any other factor left null. Drawn on every Kiln client (`visuals.body_scale`). |
| `Width` | The drawn body's X and Z; null follows `Height` (`visuals.body_scale`). |
| `Labels` | The heights of the nameplate, health bar and interaction prompt over the character (`UiOffsets`); null follows `Height` (`visuals.body_labels`). |
| `Colliders` | Server Jolt hit/push colliders (`visuals.body_colliders`) and server/client movement collider width and height (`visuals.body_step`), without writing `CurrentTransform.scale`; null follows `Height`. |
| `Step` | Maximum step-up height over voxels and props on the server and Kiln client movement prediction (`visuals.body_step`); null follows `Height`. |
| `Camera` | Local Kiln client 3C camera pivot height, shoulder offset and boom arm distance for the local player (`visuals.body_camera`); null follows `Height`. A mod that wants a drawn-only size sets `Colliders`, `Step` and `Camera` to 1. |

Every factor is finite and above 0; Kiln refuses nothing else (mechanism, not policy): a server that wants a range edits
the change in `CharacterLookChangingEvent`. `BodyShape.Normal` (every factor 1) is the game's size, and `DisplayName`
reads "Normal size" or "Height 1.2, width 0.9".

The shape is part of the look:

- `CharacterLook.Shape` (never null) is in `Appearance.Of`. `Appearance.Set` with a look whose `Shape` changed sets it,
  and `CharacterBody.Set` is the same as `Appearance.Set` with only the shape changed. Both raise the look events with
  `Source` `Mod`. A handler can cancel the change or edit `e.Look.Shape` as any other field. `Encode` and `GameLook` leave
  the shape out: it is not in the 38 bytes.
- A player's shape travels with the character in the carried layer, so it comes back when the player joins again; the
  barber keeps it. A villager's shape lasts for the session.
- The server sends shapes to Kiln clients on `kiln:bodies` ([visuals.md](visuals.md#body-shapes-since-020-dev33-experimental-kilnx037)).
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
- Previews draw at the game's size. The equipment screen's paper doll and `Ui.CreateCharacterPreview` do show body tints
  and mod styles ([Not yet](#not-yet)); the creator's and the character select screen's previews show the saved look.
- Animation: the same clips play on the scaled body; feet may slide a little at large factors.

`CharacterBody.DrawnCapability` (`visuals.body_scale`), `CharacterBody.LabelsCapability` (`visuals.body_labels`),
`visuals.body_colliders`, `visuals.body_step` and `visuals.body_camera` report availability on each side: `Capabilities.Why`
tells why a piece is off on a given build.

## Server characters

A server character profile can name a look instead of giving its 38 bytes
([server-characters.md](server-characters.md#profile-files)):

```json
"appearance": {"set": {"preset": "Preset 07", "skin": "Skin 03", "hair": "Pony Bun"}}
```

The fields are `body` (`female` or `male`), `preset`, `voice`, `hair`, `beard` (`none` for none), `hairColor`,
`beardColor`, `skin`, `eyeBrows` and `eyes`, by `CharacterCatalog` name. The preset applies first, as the creator applies
it, then each named field. They apply over `data` when it is given, else over the character's own look, so a server can
choose a race by preset and keep the rest of what the player made. Only the game's own looks can be named here.

`shape` sets the [body shape](#body-shape): `"appearance": {"set": {"preset": "Preset 07", "shape": {"height": 1.2,
"width": 1.1}}}`. Its fields are `height` (default 1), `width`, `labels`, `colliders`, `step` and `camera` (left out:
follows `height`), each finite and above 0. A shape alone keeps the character's own 38 bytes. It is saved to the
character's look layer when the upload is committed; without a `shape` the character keeps the one it has. A captured
profile carries the character's shape.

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
or missing: the game's) and `Shape` (null or missing: the game's size; else an object with `Height` and the optional
`Width`, `Labels`, `Colliders`, `Step` and `Camera`, as `BodyShape`; a factor that is not finite and above 0 reads as 1). A
save editor that shows a character's look puts the layer's set fields over the bytes.

## Not yet

- Previews: the equipment screen's paper doll and `Ui.CreateCharacterPreview` show the local player's skin, eyebrow and
  eye tints (body slot colours, when `visuals.colors_preview` and `visuals.body_colors` are both on), each preview with
  its own copy; a mod hairstyle or beard should show there too, as the preview takes the same resolved slots the world
  draws. They do not show the body shape (the
  preview has no size of its own yet) or a free hair colour's gradient (the preview binds its gradient in `preview/Update`,
  not hooked). Not seen in a real client.
- Mod presets and colours (`CharacterPresetBlock`) and native creator tabs are later phases.
- A free hair colour is drawn with the nearest game hair colour's gradient; exact colours need Kiln-made gradients.
- The barber is watched on the server tick, not stopped before it applies: a canceled change may show for a moment.

RE: [character-editor-body.md](../../re/character-editor-body.md) (body colours, scale),
[character-editor-creator.md](../../re/character-editor-creator.md) (the creator, the barber's write).
