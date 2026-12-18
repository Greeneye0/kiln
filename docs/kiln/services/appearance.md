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
returns false when the entity has no character setup, when the bytes can't be written, or when a handler canceled.

What goes where (owner picks D1 and D2 of 2026-12-18):

- **The game's bytes** (`CharacterSetup`, saved with the character and sent to every player) get every field whose id a
  game list has. Kiln writes them through kiln.world's tracked writes (as `kiln.visuals`, declared by the native service),
  so the save and every player's game learn of the change as they do of the barber's. The write lands in the next sim
  step; `Of` reads the new look meanwhile.
- **Kiln's look layer** gets a field no game list has: a mod's hairstyle or beard, or any other unknown id. The bytes
  keep a value every game draws there: the character's current hairstyle or beard, or the preset's when that is a mod's
  too. Kiln clients draw the layer's hairstyle and beard (a base-layer entry of Kiln's own in the [body
  slots](visuals.md#body-slots-since-020-dev33-experimental-kilnx037), so any mod's `Hair` or `Beard` override wins over
  it); players without Kiln see the game's style. Other layer fields (a mod preset or colour) are kept and returned by
  `Of`, but nothing draws them yet.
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
| `Join` | Kiln first reads a player's look in the world (`Old` is null). `CharacterLookChangedEvent` is raised again when the player's carried layer arrives after the look | the character keeps the look it came with (an edit is dropped) |
| `Barber` | the game's bytes changed and Kiln didn't change them: the barber, or anything outside Kiln | the old bytes go back; the player's game may show the barber's pick for a moment |
| `Mod` | `Appearance.Set`, `Barber.Wear` | `Set` returns false |
| `Creator` | reserved: not raised yet (the creator runs on a client with no world) | |

`Look` can be edited in `CharacterLookChangingEvent` (any ids, as `Appearance.Set`). Kiln reads each player's bytes on the
server tick to see joins and barber changes; a write of Kiln's own is not taken for the barber's. Both events run on the
tick thread on the server world.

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

## The byte forms

For tools that read saves (the launcher's save editor, `crates/kiln-manage/src/saves.rs`): `CharacterLook.Decode` and
`Encode` are the reference. Every number is little-endian; ids are as above (0: none).

| Field | Packed (38 bytes, saves and the creator upload) | Component (`CharacterSetup`, 44 bytes in memory) |
|---|---|---|
| body type (u8: 0 female, 1 male) | 0 | 0x00 (then 3 padding bytes) |
| voice (u32) | 1 | 0x04 |
| preset (u32) | 5 | 0x08 |
| hairstyle item (u32) | 9 | 0x0c |
| beard item (u32) | 13 | 0x10 |
| hair colour (u32) | 17 | 0x14 |
| beard colour (u32) | 21 | 0x18 |
| skin colour (u32) | 25 | 0x1c |
| eyebrow colour (u32) | 29 | 0x20 |
| eye colour (u32) | 33 | 0x24 |
| new proportions (u8, 0 or 1) | 37 | 0x28 (then 3 padding bytes) |

Characters before revision 5 have the 37-byte packed form (no proportions byte, read as 0). In a server character upload
the 38 bytes follow the `player_character` header (`ServerCharacterWire`). Kiln's look layer is not in the game's save: it
is in the character's carried data (`kiln/data/characters/<id>.json`, [character-data.md](character-data.md)), owner
`kiln-looks`, key `look`, an object with the unsigned fields `Preset`, `Voice`, `Hair`, `Beard`, `HairColor`,
`BeardColor`, `Skin`, `EyeBrows` and `Eyes` (0: the game's field shows). A save editor that shows a character's look
puts the layer's non-zero fields over the bytes.

## Not yet

- The inventory and character creator previews draw the game's bytes: a mod hairstyle and the body slot tints show in
  the world only.
- Mod presets and colours (`CharacterPresetBlock`), native creator tabs and body shape are later phases.
- A free hair colour is drawn with the nearest game hair colour's gradient; exact colours need Kiln-made gradients.
- The barber is watched on the server tick, not stopped before it applies: a canceled change may show for a moment.

RE: [character-editor-body.md](../../re/character-editor-body.md) (body colours, scale),
[character-editor-creator.md](../../re/character-editor-creator.md) (the creator, the barber's write).
