# Character looks: Appearance, CharacterLook, CharacterCatalog

Since 0.2.0-dev.33, `Kiln.Visuals` (`<KilnServices>Visuals</KilnServices>`) reads and changes a character's look by name:
its body type, voice, preset, hairstyle, beard and five colours. A mod's own hairstyle or beard can be part of the look
too: Kiln keeps it in a look layer of its own that travels with the character, so the game's save stays a look every game
can draw. Mods add named colours, presets and hairstyles of their own as blocks ([Mod looks](#mod-looks)). The API is
experimental (`KILNX037`): opt in with
`<NoWarn>$(NoWarn);KILNX037</NoWarn>` ([analyzers.md](../modding/analyzers.md#kilnx037)).

| Part | Where | What |
|---|---|---|
| `CharacterLook` | `managed/services/Kiln.Visuals/Looks/CharacterLook.cs` | The look as a record: `Body`, `Voice`, `Preset`, `Hair`, `Beard`, `HairColor`, `BeardColor`, `Skin`, `EyeBrows`, `Eyes`, `NewProportions`; `Decode` / `Encode` of the game's byte forms, `WithPreset`, `FromPreset`, `ToHex` / `FromHex` |
| Id types | same file | `CharacterPresetRef`, `CharacterColorRef`, `VoicePackRef`, `LookItemRef` (a hairstyle or beard item), `BodyType`; each has a `DisplayName` |
| `CharacterCatalog` | `Looks/CharacterCatalog.cs`, `Looks/Data/character-looks.tsv` | The creator's lists in its order (`Presets`, `SkinColors`, `HairColors`, `BeardColors`, `EyeColors`, `EyeBrowColors`, `Voices`, `HairStyles`, `Beards`) with mods' entries after the game's, lookups by id, `Find*` by name or block name, `Nearest` game colour |
| Mod looks | `CharacterColorBlock`, `CharacterPresetBlock` (Kiln.Blocks `Items/CharacterLookBlocks.cs`), `HairBlock` / `BeardBlock` `Colors`, `Unlock`, `Preview`; `Looks/ModLooks.cs` | A mod's named colours, presets ("races") and hairstyles in Kiln's look layer; `LookUnlock` |
| `Appearance` | `Looks/Appearance.cs`, `Looks/AppearanceRuntime.cs` | `Of`, `GameLook`, `Set`; `CharacterLookChangingEvent`, `CharacterLookChangedEvent`, `LookChangeSource` |
| Body slots | [visuals.md](visuals.md#body-slots-since-020-dev33-experimental-kilnx037) | `VisualSlot.Skin`, `EyeBrows`, `Eyes`, `Hair`, `Beard`: tints of any colour and drawn styles that don't change the look |
| Server characters | [server-characters.md](server-characters.md) | A profile's `appearance` by name |
| Sample | [mods/samples/CharacterLooks](../../../mods/samples/CharacterLooks/) | `/look`, presets by name, skin and hair tints, a lock against the barber; a race pack in `blocks/races.json` (`/look races`) |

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
  players without Kiln, and Kiln players without the mod, see the game's style. A mod's colour is drawn the same way: a
  skin, eyebrow or eye colour as a tint of its slot, a hair or beard colour on the hair or beard. A mod's preset is kept
  and returned by `Of`; what it looks like are its fields. A body type other than female or male is kept, but nothing
  draws it yet.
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
| `CharacterPresetBlock` (`characterPresets`) | `Base` (a game preset, required: every field left out is its), `Group` (the mod's word for it: "Race", "Ancestry"; Kiln gives it no meaning), `Body`, `Voice`, `Hair`, `Beard` (`none` for none), `HairColor`, `BeardColor`, `Skin`, `EyeBrows`, `Eyes` (a mod's block or a game name), `Parts` (head and neck to feet items, kept for a later phase: nothing draws them yet), `Preview`, `Unlock`, `Data` (any JSON: the mod's own, read back as `CharacterPresetInfo.Data`), `Was` |
| `HairBlock`, `BeardBlock` | `Colors` (the colours a picker offers it in: mod colours or the game's), `Unlock`, `Preview` |

Colours and presets are server data (`clients: none`): a Kiln client draws a mod's colour from the colour itself, sent with
the look, and needs no mod. A hair or beard colour runs from `Color` at the root to `Tips`; the game draws hair through a
gradient image, and Kiln makes none of its own yet, so clients draw it with the gradient of its `Base` (the nearest game
hair colour without one). Both colours travel with the look ([visuals.md](visuals.md#body-slots-since-020-dev33-experimental-kilnx037)),
ready for Kiln-made gradients.

`Unlock` says who may pick it: `always` (the default), `mods` (only a mod gives it: `LookUnlock.ModOnly`),
`knowledge:<name>` (a knowledge the character has, `LookUnlock.Knowledge`), or in code `LookUnlock.When(test, "VIP")`.
A picker asks `LookUnlock.Allows` (`CharacterColorInfo.Unlock`, `CharacterPresetInfo.Unlock`, `LookItemInfo.Unlock`);
mods always may (`Appearance.Set`). The game's own creator and barber lists don't offer mod colours and presets (pickers
and mods do); a mod's hairstyle or beard is in the barber's and the character screen's lists of Kiln clients, with the
preview of the game style it is like, for everyone. So the server checks what comes in through the game's bytes: a barber
pick the rule refuses is put back (the bytes and the layer as they were), and a joining character whose bytes hold a
refused one (made in the creator) gets its base. A mod's content in a joining character's bytes moves to the layer, so
players without Kiln get the base. The layer itself is Kiln's and is not checked again: on a client-side character it
travels with the character's carried data, which a modified game can edit like the character itself
([character-data.md](character-data.md)); a server that must hold looks back keeps the characters on the server
([server-characters.md](server-characters.md)). Previews are PNGs in the mod's folder for pickers, shown where the mod's
files are; a missing or broken one is left out with an error, and the block stays.

A block removed from a mod leaves the layer's id in place: nothing draws it until the mod is back, and the bytes show its
base. Body shape is not part of a preset yet.

## Server characters

A server character profile can name a look instead of giving its 38 bytes
([server-characters.md](server-characters.md#profile-files)):

```json
"appearance": {"set": {"preset": "Preset 07", "skin": "Skin 03", "hair": "Pony Bun"}}
```

The fields are `body` (`female` or `male`), `preset`, `voice`, `hair`, `beard` (`none` for none), `hairColor`,
`beardColor`, `skin`, `eyeBrows` and `eyes`, by `CharacterCatalog` name. The preset applies first, as the creator applies
it, then each named field. They apply over `data` when it is given, else over the character's own look, so a server can
choose a race by preset and keep the rest of what the player made.

A mod's look is named by its block name, `mod:block` or the block alone (`"preset": "character-looks:tiefling"`,
`"skin": "ember-skin"`), or by its display name. The game's bytes get each one's base; Kiln's look layer gets the mod's
ids after the character's carried data is in place (naming a preset sets every field; otherwise only the named ones). An
unknown name fails the profile with the part, the name and the choices, the mods' by block name, so a mod that isn't
loaded on the server shows.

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
- Native creator tabs, preset preview tiles drawn from a look, and body shape in presets are later phases.
- A free hair colour (a tint, or a mod's hair colour) is drawn with a game hair colour's gradient (its `Base`, else the
  nearest); exact colours need Kiln-made gradient images.
- The game's barber and character screen lists show a mod hairstyle with its base style's preview and offer it to
  everyone: its `Preview` and `Unlock` are for Kiln's pickers, and the server puts back a refused barber pick (a refused
  one a character joins with gets its base).
- No picker of Kiln's shows `Preview`s or asks `Unlock` yet (the creator tabs are a later phase): today only mods read
  them, through `CharacterCatalog`.
- A preset's `Parts` are kept, not drawn.
- The barber is watched on the server tick, not stopped before it applies: a canceled change may show for a moment.

RE: [character-editor-body.md](../../re/character-editor-body.md) (body colours, scale),
[character-editor-creator.md](../../re/character-editor-creator.md) (the creator, the barber's write).
