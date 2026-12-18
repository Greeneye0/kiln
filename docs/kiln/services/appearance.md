# Character looks: Appearance, CharacterLook, CharacterCatalog

Since 0.2.0-dev.33, `Kiln.Visuals` (`<KilnServices>Visuals</KilnServices>`) reads and changes a character's look by name:
its body type, voice, preset, hairstyle, beard and five colours. A mod's own hairstyle or beard can be part of the look
too: Kiln keeps it in a look layer of its own that travels with the character, so the game's save stays a look every game
can draw. This is phase 1A of the character editor. The API is experimental (`KILNX037`): opt in with
`<NoWarn>$(NoWarn);KILNX037</NoWarn>` ([analyzers.md](../modding/analyzers.md#kilnx037)).

| Part | Where | What |
|---|---|---|
| `CharacterLook` | `managed/services/Kiln.Visuals/Looks/CharacterLook.cs` | The look as a record: `Body`, `Voice`, `Preset`, `Hair`, `Beard`, `HairColor`, `BeardColor`, `Skin`, `EyeBrows`, `Eyes`, `NewProportions`; `Decode` / `Encode` of the game's byte forms, `WithPreset`, `FromPreset`, `ToHex` / `FromHex` |
| Id types | same file | `CharacterPresetRef`, `CharacterColorRef`, `VoicePackRef`, `LookItemRef` (a hairstyle or beard item), `BodyType`; each has a `DisplayName` |
| `CharacterCatalog` | `Looks/CharacterCatalog.cs`, `Looks/Data/character-looks.tsv` | The creator's lists in its order (`Presets`, `SkinColors`, `HairColors`, `EyeColors`, `EyeBrowColors`, `Voices`, `HairStyles`, `Beards`), lookups by id, `Find*` by name, `Nearest` colour |
| `Appearance` | `Looks/Appearance.cs`, `Looks/AppearanceRuntime.cs` | `Of`, `GameLook`, `Set`; `CharacterLookChangingEvent`, `CharacterLookChangedEvent`, `LookChangeSource` |
| Body slots | [visuals.md](visuals.md#body-slots-since-020-dev33-experimental-kilnx037) | `VisualSlot.Skin`, `EyeBrows`, `Eyes`, `Hair`, `Beard`: tints of any colour and drawn styles that don't change the look |
| Server characters | [server-characters.md](server-characters.md) | A profile's `appearance` by name |
| Sample | [mods/samples/CharacterLooks](../../../mods/samples/CharacterLooks/) | `/look`, presets by name, skin and hair tints, a lock against the barber |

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
  entry of Kiln's own in the [body slots](visuals.md#body-slots-since-020-dev33-experimental-kilnx037), drawn on a bald
  or beardless character too; a mod's `Hair` or `Beard` item or hiding wins over it, and a mod's recolour colours it);
  players without Kiln, and Kiln players without the mod, see the game's style. Other layer fields (a mod preset or
  colour, a body type) are kept and returned by `Of`, but nothing draws them yet.
- **A player's layer** travels with the character (`CharacterData.Carried` of Kiln's owner `kiln-looks`, key `look`). A
  villager's lasts for the session.

`Barber.Wear` (Kiln.Blocks, unchanged signature) goes through `Appearance` too: a mod's hair or beard block goes into the
layer, a game style into the bytes.

Tints of any colour (a blue skin, pink hair) are not part of the look: they are visual overrides on the
[body slots](visuals.md#body-slots-since-020-dev33-experimental-kilnx037), held by the mod that sets them.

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

The launcher's server character profile editor sets these by tiles (Servers > Characters > a profile > Appearance >
Set): a preset tile, colour swatches, hairstyle and beard tiles, body type and voice, each with an "as it is" tile that
leaves the field to the capture, the preset or the player. It writes the names above (styles by their full name, "Hair:
Pony Bun"). Kiln's style names repeat for five hairstyles and four beards (four "Pony Bun"s) and `FindStyle` takes the
first of a name, so the editor names each later one by its item id in hex without `0x` ("910b2b2d"), which `FindStyle`
also reads: every style can be picked. (A repeated style whose id is all digits would have no name a server takes; no
such style exists today.)

## In the launcher's save editor

The save editor (the launcher's Editor page, and the Deck's) has an Appearance tab: the creator's choices as tiles, from
Kiln.Visuals' table of the selected install's game build (`launcher/src/editor/data/character-looks.json`, made offline by
`launcher/scripts/gen-character-looks.ts`; never from a running game). Every tile is a look of the game's own lists, so
an edited save always holds a look the game draws without mods: the editor and the launcher's `editor_write_save` both
refuse a changed part whose id no list has (`kiln_manage::saves::editor_look`). Parts the save already had stay as they
are. A mod's look in Kiln's layer (below) shows beside its part; picking a game look for that part takes it out of the
layer, as `Appearance.Set` does, and "Remove mod looks" takes them all out. The layer is written with the save
(`editor_look_write`: the game closed, both files compared with what was read, both backed up, the layer first, its
sidecar's `revision` one higher so a server takes the copy). The editor never adds a mod's look.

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
`BeardColor`, `Skin`, `EyeBrows` and `Eyes` (0: the game's field shows) and `Body` (a body type other than 0 and 1; null
or missing: the game's). A save editor that shows a character's look puts the layer's set fields over the bytes.

## Not yet

- The inventory and character creator previews draw the game's bytes: a mod hairstyle and the body slot tints show in
  the world only.
- Mod presets and colours (`CharacterPresetBlock`), native creator tabs and body shape are later phases.
- A free hair colour is drawn with the nearest game hair colour's gradient; exact colours need Kiln-made gradients.
- The barber is watched on the server tick, not stopped before it applies: a canceled change may show for a moment.

RE: [character-editor-body.md](../../re/character-editor-body.md) (body colours, scale),
[character-editor-creator.md](../../re/character-editor-creator.md) (the creator, the barber's write).
