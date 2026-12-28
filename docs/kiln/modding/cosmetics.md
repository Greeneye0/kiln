# Cosmetics

## Folder and package installs

Cosmetic blocks and their models, materials and icons work from a folder or a `.kiln` package with the same relative paths. Native readers receive Kiln’s read-only extracted content view.

For your own file reads, use [`Context.Files`](mod-files.md) (`Open`, `ReadAllBytes`, `Exists`, `Enumerate`). Use `Context.DataDirectory` (`kiln/data/<id>/`) for writable state; settings stay under `kiln/config/`. Kiln’s `.kiln-content/<sha256>/` subtree is host-owned and replaced on package updates, not a place for mod writes.

The game has five vanity slots: head, upper body, arms, lower body and feet. A piece in one is drawn in place of the armour in the same slot, which keeps its stats. A `CosmeticBlock` makes such a piece, and a `WornLook` says what it looks like: a model of your own, or a game item's look. Since 1.0 a piece can also be a [glider that is only looked at](#a-cosmetic-glider) or a [cloak](#a-cloak).

```csharp
Blocks.Define("frost-hood", new CosmeticBlock
{
    Name = "Frost Hood",
    Slot = CosmeticSlot.Head,
    Look = new WornLook
    {
        Model = "models/frost-hood.gltf",   // a morph target named Female is its shape on a female body
        Attach = WornAttach.Head,           // a plain mesh, with its origin on the head joint
        Fits = Fit.Hood,                    // hair changes to its hood cut
        Hides = [BodyPart.Hair],
    },
    Recipe = new RecipeBlock { Needs = { [GameItems.Material_T1_Plant_Fibre] = 12 } },
});
```
```jsonc
{ "format": 1,
  "cosmetics": {
    "frost-hood": { "name": "Frost Hood", "slot": "head",
      "look": { "model": "models/frost-hood.gltf", "attach": "Head", "fits": "hood", "hides": [ "hair" ] },
      "recipe": { "needs": { "Material_T1_Plant_Fibre": 12 } } } } }
```
Sample: `mods/samples/CosmeticSample`: the hood in C# and in data, a cape in data, a look like a game item's, a cloak, and a cosmetic glider. Its models are made by `make_models.py`, with no game data, and it has no recipe. Set `<KilnServices>Blocks</KilnServices>` in the project.

## CosmeticBlock
| Field | What |
|---|---|
| `Name`, `Description`, `Was` | As every block. Ids follow from the mod id and the name |
| `Slot` | `Head`, `UpperBody`, `Arms`, `LowerBody`, `Feet`. Since 1.0 also `Glider` ([a cosmetic glider](#a-cosmetic-glider)) and `Cloak` ([a cloak](#a-cloak)) |
| `Look` | A `WornLook`: inline, from `Blocks.Define`, by name, or `"other-mod:name"` |
| `Dyes` | Takes the game's dyes. They change what a material has a tint mask for: many game materials, and a material block with [`tintMask`](materials.md#skin-and-dyes) (since 0.2.0-dev.33.42) |
| `Recipe`, `Loot`, `Tweak` | As item blocks ([item-blocks.md](item-blocks.md)) |

A piece has no armour, no stats and no tooltip rows. It is made at one level and one rarity, as its recipe shows.

## WornLook
| Field | What |
|---|---|
| `Model` | A `.glb` or `.gltf` in the mod's folder. Also `item:<name>`, or the GUID of a model your `assets/assets.json` serves |
| `Like` | A game item, or one of this mod, whose whole look this takes: models, what it hides, its fits. What else the look says wins |
| `Vfx` | An [effect on the wearer](#an-effect-on-the-wearer) while this armor or vanity look is visible. Since 1.0 |
| `Animated` | Only for a [cosmetic glider](#a-cosmetic-glider): its wing. Since 1.0 |
| `Attach` | For a mesh with no skin: the slot it sits on (`WornAttach.Head`, `Chest`, `Pelvis`, `FootLeft`, `HandRight`, ...) or `j<index>` |
| `Female` | A second file for a female body, instead of a morph target |
| `Bones` | The [bone set](character-bones.md) the model is weighted to, by block name: bones of your own on the player. Since 0.2.0-dev.33.34, not yet seen in a real game |
| `Variants` | Whole models for what the character wears or is: `[Fit.Shield] = "models/coat-shield.glb"` |
| `Fits` | Flags this piece raises, so that the rest of the character changes to suit it |
| `Hides` | Body parts, or another slot's piece, not drawn while this is worn |
| `Lods`, `PixelSizes` | Coarser files of `Model`, and when each shows |
| `Materials` | A glTF material's name, or `"*"`, to a [material block](materials.md) or a game material's GUID. One it leaves out becomes a block of its own. Names are compared exactly, upper and lower case too. Since 0.2.0-dev.33.34 the launcher's 3D appearance preview reads `Materials` on mod body parts too (see *Skin tinting* below) |
| `Icon` | A PNG in the mod's folder, or `item:<name>`. Default: the icon of `Like`, else of the item `Model` names (`item:<name>`), else of the game item the block starts from. A player without the mod sees that default in place of a PNG |

`wornLooks` in `blocks/*.json` holds looks to name from several pieces. Armor takes one too: `ArmorBlock.Look`, and an armor set's slots ([item-blocks.md](item-blocks.md)).

### An effect on the wearer

Since 0.2.0-dev.33.42, give an armor piece, a set's slot or a vanity piece a `WornLook.Vfx`. These gloves put a glow on both hands, even when the player holds nothing.

```csharp
Blocks.Define("glow", new VfxBlock
{
    Particles = [new ParticleBlock { Rate = 4, Lifetime = 1 }]
});
Blocks.Define("glowing_gloves", new CosmeticBlock
{
    Name = "Glowing gloves", Slot = CosmeticSlot.Arms,
    Look = new WornLook { Like = "Vanity_TX_noble_Gloves", Vfx = "glow" }
});
```

In a block file, write `"look": { "like": "Vanity_TX_noble_Gloves", "vfx": "glow" }`. A `model` of your own works too. The effect follows the wearer's head, chest, both hands, both knees or both feet according to the piece. A `slot` picks one attachment instead. For example, to keep the glow on the left hand and move it 5 cm along that hand's Y axis, use the full [VFX reference](blocks.md#vfx).

```json
{ "name": "glow", "slot": "leftHand", "offset": [0, 0.05, 0],
  "tint": "#4080ff", "size": 1.5, "parameters": { "speed": 0.8 } }
```

Only the visible piece glows. Vanity covers armor even if the vanity piece has no effect. Hiding the slot hides its effect too. Each player's game starts the effect when the wearer comes into view, including after joining a world. It stops when the look disappears or the wearer dies. For a steady glow choose an effect that lasts until stopped. A burst plays once.

The effect needs Kiln 0.2.0-dev.33.42 and the mod on the **viewer's** game. A viewer with an older Kiln or without the mod sees the usual look wherever the item itself works. The server sends no extra play messages, so a 0.2.0-dev.33.42 viewer can also show a matching look on an older server. Versions before 0.2.0-dev.33.42 refuse the field.

### A cosmetic glider

Since 1.0. With `Slot = CosmeticSlot.Glider` the piece supplies the wing, streaks and sound. Flight, stamina and stats stay with the worn glider. The [wing model](item-blocks.md#a-gliders-wing) has been seen in 33.39. The cosmetic slot still needs a game check.

```csharp
Blocks.Define("festival-glider", new CosmeticBlock
{
    Name = "Festival Glider", Slot = CosmeticSlot.Glider,
    Look = new WornLook { Like = "Tool_Glider_T4_REWARD" },          // another glider's wing
});
Blocks.Define("owl-glider", new CosmeticBlock
{
    Name = "Owl Glider", Slot = CosmeticSlot.Glider,
    Look = new WornLook { Animated = new AnimatedModel { Model = "owl_wing" } },  // a wing of your own, a model step of assets/cook.json
});
```
```jsonc
{ "format": 1,
  "cosmetics": {
    "festival-glider": { "name": "Festival Glider", "slot": "glider", "look": { "like": "Tool_Glider_T4_REWARD" },
      "recipe": { "needs": { "Material_T1_Plant_Fibre": 4 } } } } }
```

- **Its slot comes by itself.** The game has no cosmetic slot for a glider, so Kiln adds one to every player's Character page while a mod with such a piece is loaded, one for all mods. A mod without a piece of its own asks for it with [`Visuals.AddGliderSlot()`](inventory.md#extra-equipment-slots). The slot takes every other glider too.
- **You still need to wear a glider.** The cosmetic has equipment type `Invalid`. The game refuses it in the real glider slot, including quick equip. Kiln warns and ignores a `tweak` that would set its equipment type.
- `Look` takes `Like` (another glider), `Animated` (a wing of your own), `Vfx` (an effect on the wing while gliding) and `Icon`. It says `Like` or `Animated`. What else a `WornLook` has is for the body: it does nothing here, and a warning says so. The wing, its skeleton and its cook step are as for [a glider's wing](item-blocks.md#a-gliders-wing).
- `Dyes` does nothing: the game does not dye gliders.
- A piece like a game glider needs `clients: kiln`. One with `Animated` needs `clients: mod`.
- A new piece shows from the next glide on. The wing that is open keeps its look.
- To hear when a player puts one in or takes it out, use `ExtraEquipmentChangedEvent`. For the wing they are seen with, use `PlayerGlideEvent.ShownGlider`.
- If the mod goes away, the shared slot can stay open for other mods. A piece already there stays retrievable while its item exists. On restore, Kiln can return a known stand-in (`[Missing: ...]`) to the backpack. Without an item definition the record stays parked. [Storage and recovery](../services/player-storage.md#saving-travel-removal-and-trust) explains the conditions.

### A cloak

Since 1.0. Tests only, not yet seen in the game. A cloak hangs on the back beside the chest piece, which stays as it is. The game has no slot for one: its own cloaks and capes are part of a chest piece's model. So Kiln adds a slot, one for all mods, right under the cosmetic glider's.

A cloak that is only a look is a cosmetic. One with stats is armor:

```csharp
Blocks.Define("wool-cloak", new CosmeticBlock
{
    Name = "Wool Cloak", Slot = CosmeticSlot.Cloak,
    Look = new WornLook { Model = "models/wool-cloak.glb" },     // weighted to the player's bones, so it moves with the body
});
Blocks.Define("storm-cloak", new ArmorBlock
{
    Name = "Storm Cloak", Slot = ArmorSlot.Cloak,
    Look = new WornLook { Model = "models/storm-cloak.glb" },
    Stats = new ArmorStats { Level = 10, Physical = 12, Rarity = Rarity.Rare, Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Health] = 40 } },
});
```
```jsonc
{ "format": 1,
  "cosmetics": {
    "wool-cloak": { "name": "Wool Cloak", "slot": "cloak", "look": { "model": "models/wool-cloak.glb" },
      "recipe": { "needs": { "Material_T1_Plant_Fibre": 20 } } } },
  "armor": {
    "storm-cloak": { "name": "Storm Cloak", "slot": "cloak", "look": { "model": "models/storm-cloak.glb" },
      "stats": { "level": 10, "physical": 12, "rarity": "rare", "bonus": { "health": 40 } } } } }
```

- **Its slot comes by itself.** Every player gets it on the Character page while a mod with a cloak is loaded. A mod without one can ask with [`Visuals.AddCloakSlot()`](inventory.md#extra-equipment-slots). Only mods' cloaks fit. The game refuses a cloak in its own slots, quick equip and the vanity slots too, and Kiln warns and ignores a `tweak` that would set `equipment.slot`.
- **The look** takes what a [body part's](#body-parts-since-020-dev3318) does: `Model` on the player's skeleton or `Attach`ed to one joint, `Like`, `Female`, `Variants`, `Fits`, `Hides`, `Lods`, `Materials`, `Bones`, `Vfx` (on the chest) and `Icon`. `Like` a game item draws that item's whole worn model: of a chest piece with a cape you get the chest piece too.
- **How it hangs.** Weights to the player's bones make it follow the body. For folds that swing on their own, weight it to [bones of your own](character-bones.md), or give it cloth when you [cook it](models.md#physics).
- **A chest piece with a cape of its own** shows its cape as well, because the cape is in the chest piece's model. Your cloak can hide the whole chest piece with `Hides = [BodyPart.ArmorUpperBody]`. A cape alone can't be taken out of a game model.
- **Colours.** Your model keeps its own. `VisualBlock.Tint` on armor, or an item's own dye and colours, colour what its material has a tint mask for. To show other colours from code, use `VisualOverride.Recolor(VisualSlot.Cloak, colors)`.
- **What a worn cloak gives.** The game runs stats and perks only for its own slots, so Kiln runs them on the wearer: armour, resistances, every `Bonus`, `OnHitTaken`, [affixes](blocks.md#affixes) and unlocked perks that are a mod's own [`PerkBlock`](blocks.md#perks). A perk of the game is shown on it and does nothing, and a warning says so. The armour stays at the numbers you write. Enhancement levels don't raise it. Stats start and stop within a tenth of a second or so of the cloak going in or out.
- **Who sees it.** Kiln 1.0 clients with the cloak's mod draw it in the world. A 33.x client with extra equipment support can use the English “Cloak” row on the Character panel but draws no cloak. Players without Kiln have no row. The server applies the stats in each case. The inventory figure doesn't show parts in [a place of a mod's own](#parts-in-places-of-your-own-since-020-dev3334). A cloak with a model of its own needs `clients: mod`, one like a game item `clients: kiln`.
- **From code:** `Visuals.CloakSlot?.Equipped(player)` is the cloak a player wears, `Visuals.Seen(entity, VisualSlot.Cloak)` the one that is seen. `ExtraEquipmentChangedEvent` and [`SeenGearChangedEvent`](worn-effects.md) tell when either changes, also when a player joins with one on. `Visuals.Set` with `VisualOverride.Show(VisualSlot.Cloak, item)` puts one on anybody without an item, and `VisualOverride.Hide(VisualSlot.Cloak)` takes it from sight.
- **If the mod goes away** the item stays retrievable, by the same rules as [the cosmetic glider's](#a-cosmetic-glider).

#### A cloak that was a ring

For an `ArmorBlock`, keep the mod id and block name (or preserve the original name with `Was`). Change `ArmorSlot.Ring` to `ArmorSlot.Cloak` and supply its `Look`. Check that both builds register the same item id and still support item instances. Removing the old item and giving a replacement can lose its level, rolls and affixes.

Players who never take the ring off can keep wearing it in the old slot across joins. To move one on the server, wait for the cloak storage itself to be ready. The event fires once per storage key. This example moves the first **eligible cloak from any mod** because the slot is shared.

```csharp
public override void OnLoad() => Events.On<PlayerStorageRestoredEvent>(e =>
{
    if (e.Key == "kiln:_e1.cloak") _ = MoveOldCloak(e.Player);
});

private async Task MoveOldCloak(EntityId player)
{
    if (!Capabilities.Is("items.equip") || !Items.CheckedMovesAvailable) return;
    if (Visuals.CloakSlot is not { } cloaks || !cloaks.Status(player).Restored) return;
    foreach (var ring in new[] { EquipmentSlot.Ring0, EquipmentSlot.Ring1 })
    {
        var result = await cloaks.EquipWorn(player, ring);
        if (result.Status is not (ItemsStatus.Filtered or ItemsStatus.SlotChanged)) return;
    }
}
```

`EquipWorn` checks that the piece fits and the slot is free. An ordinary ring stays on. The game puts the cloak in the backpack first, so leave one space free. With a full backpack or an occupied cloak slot the ring stays on. Free space and rejoin, or take it off by hand. If the second move fails, look in the backpack before retrying. Never grant another copy on failure.

Only one cloak fits. Take a second one off by hand, and put the one you want in the cloak box. Once removed, a cloak cannot go back on a finger. Test on a copy of a save first, including a save and rejoin with the old ring still on. The load behaviour comes from reading server build 27410843 and still needs an in-game check.

If you used an extra slot of your own for the cloak (`Items.RegisterEquipmentSlot`), just stop registering it: Kiln returns what is in it to the backpack.

## Hair and beards
Hair styles and beards are items of the game's kind, drawn on the head from the character's choice. Their look is a `WornLook`, cooked like a cosmetic's.
```csharp
var crop = Blocks.Define("short-crop", new HairBlock { Name = "Short Crop", Look = new WornLook { Model = "models/short-crop.gltf" } });
Blocks.Define("trim", new BeardBlock { Name = "Trim", Look = new WornLook { Like = "VC_Beard12_stubble" } });
Barber.Wear(player, crop);      // on the server: the character's choice, saved with the character
```
```jsonc
"hair": { "short-crop": { "name": "Short Crop", "look": { "model": "models/short-crop.gltf" } } },
"beards": { "trim": { "name": "Trim", "look": { "like": "VC_Beard12_stubble" } } }
```
- Weight the mesh to the head joint of `kiln skeleton player`; `Attach` and `Fits` don't apply. Morph targets: `Female` on both; on hair `Hat` and `Hood`, the cut the game raises under a hat or a hood; on a beard `Jaw01`..`Jaw16`, its shape on each of the game's jaw shapes, which the character's head raises. Since 0.2.0-dev.33.34, hair and every other body part slot also accept `Jaw01`..`Jaw16` morph targets and `Variants` (`[Fit.Jaw03] = "models/trim-jaw3.glb"`).
- The barber's and the character screen's lists show a style of yours beside the game's, with the preview of the game style it starts from (its look's `Like`, else a plain one): Kiln adds it to each Kiln client's lists. `Barber.Wear(character, block)` puts one on from the server, and `Barber.Of(character)` reads what is worn.
- `clients: mod` for a look with files of the mod's own; one like a game item's needs `kiln`.
- `Colors`, the colours pickers offer it in (a mod's [colour blocks](../services/appearance.md#mod-looks) or the game's, `"Hair Colour 01"`; default any); `Unlock`, who may pick it (`always`, `mods`, `knowledge:<name>`, or `LookUnlock.When` in code; the server puts back a barber pick it refuses, and a character that joins with it refused gets the game style the save keeps for it); `Preview`, a PNG for pickers, shown where the mod's files are (the barber keeps the preview of the style it is `Like`). A character wearing it keeps the game style it is `Like` in the save: players without Kiln see that one.

## Body parts (since 0.2.0-dev.33.18)
A `BodyPartBlock` declares a custom humanoid body part on the existing 102-joint player rig for any of the 15 `BodyPartSlot` slots (`Head`, `Hair`, `EyeBrow`, `Beard`, `Neck`, `Collar`, `Chest`, `Waist`, `Crotch`, `UpperArms`, `LowerArms`, `Hands`, `UpperLegs`, `LowerLegs`, `Feet`). Its look is a `WornLook`, reusing a game item's model (`Like` or `Model = "item:<name>"`) or shipping a glTF/GLB mesh cooked by `kiln cook` (skinned to `kiln skeleton player` or attached rigidly to a bone with `Attach`).
```csharp
var hands = Blocks.Define("elder-hands", new BodyPartBlock
{
    Name = "Elder Hands",
    Part = BodyPartSlot.Hands,
    Look = new WornLook { Like = "VC_Body_Hands_Male_04_elder" },
});
BodyParts.Wear(player, hands);          // server: updates Appearance, keeps vanilla bytes valid
BodyParts.Clear(player, BodyPartSlot.Hands);
```
```jsonc
"bodyParts": {
  "horns": { "name": "Horns", "part": "eyeBrow", "look": { "model": "models/horns.glb", "attach": "Head" } }
}
```
- **Replace, add, or hide**: Slots with a preset mesh (`Head`, `Chest`, `Hands`, etc.) replace that mesh when assigned; `BodyPartSlot.EyeBrow` is empty on vanilla presets, so assigning a `BodyPartBlock` adds a mesh there (for example horns or glasses). Pass `LookItemRef.None` to `BodyParts.Wear(character, slot, LookItemRef.None)` or `CharacterLook.WithPart` to hide a slot.
- **Armour hiding**: Custom body parts participate in `ResolveEquipmentVisuals`'s 24-slot `hideMask` and `blendShapeMask` recomputation, so equipped armour hides underlying custom body parts just like vanilla body parts.
- **Catalog and profiles**: Every `BodyPartBlock` (as well as `HairBlock` and `BeardBlock`) registers automatically in `CharacterCatalog` (`AllParts`, `Parts(slot)`, `FindPart`) and can be named by block key in server character profiles (`"appearance": { "set": { "parts": { "hands": "my-mod:elder-hands" } } }`).
- **In a preset (since 0.2.0-dev.33.42)**: a `characterPresets` block gives its own parts for the head and neck to feet: `"parts": { "head": "horned-head", "hands": "VC_Body_Hands_Male_04_elder", "feet": "none" }` (a `bodyParts` block of that slot, another mod's as `"mod:name"`, a game part of the slot, or `none`). Applying the preset sets them in place of the character's custom parts; a part of the wrong slot or one that isn't loaded is left out with the mod's error. With `"inCreator": true` players find it in the game's own creator and barber ([below](#a-face-in-the-games-own-list-since-020-dev3342)). See [Appearance](../services/appearance.md#mod-looks).
- **Fit variants and morph targets (since 0.2.0-dev.33.34):** `Hair` accepts `Female`, `Hat`, `Hood` and `Jaw01`..`Jaw16`; `Beard`, `EyeBrow`, `Head`, and the other 11 body slots accept `Female` and `Jaw01`..`Jaw16`. A head of your own says its jaw with `fits`, in a data file `"fits": "jaw02"` (since 0.2.0-dev.33.42) and in code `Fits = Fit.Jaw02`; without it the beard keeps its plain shape. The head's `JawNN` flag drives both morph targets and `Variants` on every body slot (`visuals.body_masks`; checked statically and in host tests, not yet seen in a real game). Game items don't change.
- **Jaw shapes in pick lists:** outside beards, jaw shapes are drawn while some character wears a custom hair or body part. Before that, a mod style you look at in the barber or on the character screen shows its plain or `Female` shape.
- **Older Kiln (0.2.0-dev.33.33 and before):** `JawNN` morph targets on every slot but the beard are ignored there, and the plain or `Female` shape is drawn. `Variants` with a `JawNN` flag on those slots are refused (a data block is left out with the mod's error; a mod that defines one in code fails to load), so a mod that uses them asks for this Kiln: code built with the 0.2.0-dev.33.34 SDK does by itself (mod API 0.2.79), and a data-only mod writes `"apiVersion": "0.2.79"`. Parts without Jaw variants are the same on older and newer Kiln.
- **Skin tinting in the launcher preview (since 0.2.0-dev.33.34):** A mod body part whose `Look.Materials` maps a glTF material name (or `"*"`) to a game material GUID (such as the game's skin or face material) is drawn with that game material in the launcher's Editor > Appearance 3D preview and tints live with the character's skin, eyebrow, and eye colours. The preview has the materials the game's own characters are made of (skin, faces, eyes, hair, beards). A part mapped to another game material or to a material block shows the glTF's own material there. Which mapping counts is the cook's rule: a step in `assets/cook.json` for the file, else the look.
- **`clients` level**: `kiln` when reusing a game item's model, with a PNG icon of your own too (since 1.0), `mod` when shipping a glTF/GLB model. Players without Kiln still see the character's vanilla-valid base look. See [Appearance](../services/appearance.md) and `mods/samples/CharacterLooks`.

### A face in the game's own list (since 0.2.0-dev.33.42)
[Tests only; not yet seen in the game]

A head of your own that players choose like one of the game's faces, in the character creator and at the barber:
```jsonc
{ "format": 1,
  "bodyParts": {
    "fox-head": { "name": "Fox Head", "part": "head", "look": { "model": "models/fox_head.glb" } }
  },
  "characterPresets": {
    "fox": { "name": "Fox", "base": "Preset 08", "parts": { "head": "fox-head" },
             "preview": "pictures/fox.png", "inCreator": true }
  } }
```
- `base` is a game preset. Everything you leave out comes from it: body type, voice, hair, beard, colours. Players without
  Kiln see it, and so does everybody in a world without your mod.
- `preview` fills the tile. Make it upright, 512 x 768. Without one the tile shows the base's picture with `name` on it.
- `unlock` locks the tile for players who may not have it. In the creator, anything but `always` locks it.
- For female and male faces, make two presets with a base of each body type.
- The server needs the mod too. An older Kiln refuses a block with `inCreator` as an unknown field, so set
  `"apiVersion": "0.2.82"` in the manifest.
- The character list in the main menu and the journal show the base's face.

What happens on each kind of server, and how to read the tiles from code: [CharacterEditor](../services/character-editor.md#mods-presets-in-the-games-own-list-since-020-dev3342).

### Parts in places of your own (since 0.2.0-dev.33.34)
Not yet seen in a real game. What else a mod can do to the body: [player-body.md](player-body.md). A **place** is a spot on the character that holds one part. Make as many as you want; another
mod can offer parts for yours by naming it `your-mod:place`. A part with a `place` adds to the character, a part with a
`part` replaces one of the game's slots as before; a block says exactly one of the two.

A part with bones of its own that sways behind the character (without `bones` the same block is a mesh skinned to the
player's skeleton):
```jsonc
{ "format": 1,
  "bodyPlaces": { "tail": { "name": "Tail" } },
  "bodyParts": { "fox-tail": { "name": "Fox Tail", "place": "tail",
      "look": { "model": "models/fox_tail.glb", "bones": "tail-bones" }, "hiddenWith": [ "Waist" ] } } }
```
Parts that replace a piece of the game's own body. The character keeps their face, skin and settings, on every head:
```jsonc
{ "format": 1,
  "bodyPlaces":  { "ears": { "name": "Ears" } },
  "bodyRegions": { "human-ears": { "name": "Ears", "of": "head",
      "volumes": [ { "center": [0.1, 1.733, -0.024], "radii": [0.034, 0.076, 0.056], "mirror": true } ] } },
  "bodyParts":   { "fox-ears": { "name": "Fox Ears", "place": "ears", "hiddenFor": [ "hood" ],
      "look": { "model": "models/fox_ears.glb", "attach": "Head", "hidesRegions": [ "human-ears" ] } } } }
```
A smaller character with a beard in the game's slot and braids in a place of their own, with their own colour:
```csharp
CharacterBody.Set(player.Entity, BodyShape.Uniform(0.8f));
BodyParts.Wear(player.Entity, greatBeard);                     // a BodyPartBlock with part: beard, as before
BodyPlaces.Set(player.Entity, "my-mod:braids", "my-mod:iron-braids", new PartColors { Main = new Color(150, 80, 40) });
```

| Field of a `bodyParts` entry with `place` | What |
|---|---|
| `place` | A place of this mod (its block name) or another mod's (`mod-id:name`; the part waits while that mod is missing) |
| `hiddenWith` | Body parts: not drawn while what the character wears hides any of them (a chest piece covers the waist). What the part hides itself doesn't count, so a head with `hides: [ "head" ]` and `hiddenWith: [ "head" ]` stands in place of the game's, and not under a hood |
| `hiddenBy` | Equipment slots: not drawn while one of them draws something |
| `hiddenFor` | Fits: not drawn while one is raised (`hat`, `hood`, ...) |
| `hideInFirstPerson` | Not drawn on your own character in first person |
| `gradient` | `hair` or `beard`: takes that colour's gradient, where the material has one: some of the game's do, and since 0.2.0-dev.33.42 a material of your own with [`"gradient": true`](materials.md#hair) |

Nothing given, the part is always drawn. The look is a `WornLook` as everywhere: `model` or `like`, `female`, `variants`,
`materials`, `hides`, `hidesRegions`, `bones`, `attach`. A `bones` set may be any skeleton for a part in a place; in one
of the game's 15 slots only a set whose bones all swing is drawn.

- **What it hides** (`hides` in the look) is hidden while the part is there. While its model loads or is missing, or something
  worn covers the part, the game's own body shows again, so there is never a hole.
- **What follows by itself:** the character's animation and size, skin and hair colours, the fit variant (female, hat,
  hood, jaw shape: of a part's variants the one with the most raised fits is drawn, whatever the slot), invisibility,
  teleport, shadows and death. A part with `like` takes that item's models; what it hides and which fits it raises come
  from the look's own `hides` and `fits` only.
- **Colours:** the character's skin, eyebrow and eye colour, or three of the part's own (`PartColors`). They show
  where the part's material has a tint mask: a game material (its GUID in `materials`), or since 0.2.0-dev.33.42 a material of your own
  with [`tintMask`](materials.md#skin-and-dyes). Without a mask it keeps its own colours. Strands take the hair or beard colour instead:
  `gradient` on the part and [`gradient` on the material](materials.md#hair).
- **What players need:** a part with files of your own asks `clients: mod`; one like a game item's asks `kiln`. A region
  always asks `mod`: the cook on each player's PC makes its shape from their own game files.
- **Regions** (`bodyRegions`): `of` is the body slot, and at least one of `volumes` (ellipsoids, metres in the rest pose of
  `kiln skeleton player`'s GLB, y up, +z forward; `mirror` adds the other side), `model` (a closed mesh in the same space)
  or `bone` (everything weighted at least half to that joint). Hiding only: nothing is reshaped. A head another mod
  replaces keeps its own shape.
- **Costs:** one more model per part and character, about as much as a piece of equipment. No cost while nobody wears a
  part in a place.
- **Limits:** 255 places with a part on one character, 256 models (variants) in one part, 256 bones in a model, 32 blend
  shapes in a model with 4 raised at once. For regions that means at most 4 hidden on one character **per body slot**, and the
  shapes the game raises on that slot's model itself (`Female`, `Hood`, `Tight` ...) take their room first. Then come the
  regions code hides, in the order it hid them, then those of the worn parts; what has no room stays visible, and the
  server's log names the regions when more than 4 of one slot are asked for. One of the game's models takes at most 32
  different regions from all mods together (two mods that describe the same region share one). Two different regions that
  overlap on one character can look wrong. The game has room for 65,536 models and 8,192 skinned ones at once, everything it draws included; past that a part isn't drawn and Kiln logs it once.
- **In the game's own previews:** the figure at the barber, in the character creator and on the inventory, character and
  tinting pages wears parts and hides regions as in the world, since 0.2.0-dev.33.42
  ([the preview](../services/character-editor.md#body-parts-in-the-preview-since-020-dev3342)). A part bound to bones of your own
  doesn't show there. The journal and the character list of the main menu show the game's body.

## Making the model
**Skinned.** Weight the mesh to the player's skeleton. Get it from your own game:
```
kiln skeleton player player.glb             # --body female, or --body none
```
It holds the skeleton, with joints named `j<index>` and `j17_Head` where a slot sits, and a body to model around. Import it in Blender, model, weight to its bones and export the armature with your mesh. The body is the game's data, so keep `player.glb` out of your mod and `reference_body` out of what you export: the cook never makes it part of your model, but your glTF ships with the mod (`kiln pack` warns, KILN048). Both bodies share the one skeleton.

**Rigid.** A hat, a mask, a buckle: a plain mesh with no skin and `Attach`. The file's origin is the joint and its axes are the character's: y up, the wearer faces +z, their left is +x. The cook puts every vertex on that joint. No armature is needed.

**Both bodies.** Give the mesh a morph target named `Female` (in Blender, a shape key). The game raises it on a female character, so one model is both. Or give `Female` a file of its own. Blend shapes are position deltas only: normals stay the base's.

**Other flags.** A morph target named after a flag the slot looks at changes with it: `Tight` on an upper body bends sleeves when tight gloves are worn. Targets of other names are left out, with a warning. The client applies at most four at once.

| Slot | Flags it looks at, for morph targets and `Variants` |
|---|---|
| Head, Feet | `Female` |
| UpperBody | `Female`, `Tight`, `ArmsTight01`, `Shield` (unless the look hides the shield) |
| Arms | `Female`, `Shield` (the same) |
| LowerBody | `Female`, `NoArmor`, `LegsBeltTight`, `LegsFeetTight`, `LegsFeetTight01` |

A variant for a flag its slot doesn't look at is refused, since it would never be drawn. The client draws the first entry whose flags are exactly the raised ones, so Kiln writes one entry for every set of flags that a variant covers: a female body in tight gloves still gets the female file.

**What a piece raises.** `Fits = Fit.Hood` or `Hat` changes hair; `NoArmor` on an upper body changes the legs; `Tight` and `LegsFeetTight` on gloves and boots change sleeves and legs. Hair and other pieces without a cut for it stay as they are.

**Hiding.** Nothing is hidden unless the look says so. A chest piece that covers the chest says `Hides = [BodyPart.Chest, BodyPart.Waist]`, or the body shows through. `ArmorLowerBody` and the other slots hide what is worn there: a long coat over trousers. The "hide helmet" option of the game skips the head slot as it always does.

## The cook
A look's files are cooked on the player's machine, for the player's skeleton (`kiln cook`, [models.md](models.md)). `kiln cook` finds the looks in `blocks/*.json` by itself, and a mod whose looks are all there needs no recipe: `kiln cook --check` says whether they need cooking, and the report is `assets/cooked/cook-report.looks.json`. A recipe in `assets/cook.json` that has model steps cooks them too, whichever tool its top `"tool"` names, and there is no second run for the looks.

The cook doesn't read code. A look written only in code needs a step in `assets/cook.json`:
```json
{ "format": 1, "tool": "modelcook", "steps": [
  { "op": "worn", "model": "models/wander-cape.gltf", "attach": "Chest", "materials": { "*": "wander_wool" } } ] }
```
`model`, `lods`, `attach` and `materials` say what the look says; paths are relative to the mod's folder. A step for a file a look also names wins. A look in code whose file a data file also names needs no step, as the sample's hood. Code can name a block of its own mod's data files, and the other way round ([blocks.md](blocks.md)).

**One file, several looks.** Two looks can name the same model file with other `Materials`, another `Attach` or other `Lods`/`PixelSizes`: a red hat and a blue one from one glTF. Each shows its own (checked in tests, not yet seen in a real game). There is nothing to write for it: the cook makes a small model for each such look, stores the mesh once where it is the same, and says in its warnings which look it could make none for. What to know:
- `Bones` is the file's: looks of one file name the same bone set, or the cook stops and names both.
- With a step for the file in `assets/cook.json`, every look of it that differs needs a step of its own, which says what the look says. Of several steps, the last one's model has the file's plain name.
- A Kiln up to 0.2.0-dev.33.42 shows the first look's materials on all of them, and so does a mod cooked by one until it is cooked again. Give each look its own copy of the file under another name when those players have to see the difference too.
- A later look inherits omitted `Materials`, `Attach`, `Lods` and `PixelSizes` from the first look for that file. For example, a blue hat can change just `materials` and keep the red hat's attachment and levels. An empty material map also inherits. A supplied map replaces the whole map. If the number of levels changes, give one pixel size per level or let the cook choose them.
- If the first look maps every material, map every material on later looks too. Use `"*"` for a default. A later look that would need a new material block in the mod falls back to the first model with a cook warning.
- For explicit `worn` steps, the last step for that file provides the defaults. Two steps that differ only in `shapedInPose` show the last step’s model. To show both poses, give the other step its own copy of the file under another name.

The model's GUID follows from `<mod>:model:<path without the extension>`, and the block works out the same, so there's nothing to copy between them. The cooked files are `assets/cooked/<path with _ for />.bin`, `.blob` and `.model.json`. The model of a second look of the file has `-look-` and eight letters or digits after that name, and `assets/cooked/looks.v1.json` lists it, not `assets/assets.json`. The list and the extra models stay directly under `assets/cooked/` even if the recipe writes the plain model to a subfolder.

The build copies a mod's `models/` folder with it, as `blocks/` and `assets/` (`KilnModFolders`, [mdk.md](mdk.md)).

## What players' games need
A look with a model file of the mod's own needs `clients: "mod"`: every player needs the model, and nothing can send it. A look like a game item's needs `kiln`, with a PNG icon of the mod's own too (since 1.0): a player without the mod sees [the icon the piece has without it](blocks.md#a-png-icon-of-your-own). The build works it out from code and from data files, `kiln lint` checks a manifest that says less, and a block that asks for more than the manifest says is refused when it loads.

With `clients: "mod"`, a player without the mod is refused when joining. If a player gets in without a particular item, what they see depends on how it is worn. For an actual piece of armour or vanity, Kiln can give the game a "Missing mod item" copy. It can look like the game item it was based on or have no wearable model. For a replacement chosen with `Visuals.Set`, a missing replacement should leave the piece the character actually wears in view (not yet seen in a real game).

A Kiln client with the mod but without a cook sees the look the block starts from, a vanity piece of the game's, and its log says to run the cook.

## When something is wrong
| When | What |
|---|---|
| Load | `block cosmetic x, look.model: "models/hat.glb" is not in the mod's folder`, a slot or fit that doesn't exist with the ones that do, a variant its slot never looks at, clients too low |
| Load, client | A file that isn't cooked, a file cooked on another skeleton or with another `attach`, a morph target the slot never raises, two looks of one file that differ and have only one cooked model |
| Cook | A weighted vertex past four joints, a mesh with no skin and no `attach`, joints not where the player's skeleton has them, a delta a 16-bit float can't hold |
| `kiln lint` | The schema, a look's missing file, `clients` too low |

## Checks
| Check | What it does | Needs |
|---|---|---|
| `python3 -m unittest discover -s tools/modelcook/tests -p test_worn.py` | Morph targets read, written and decoded again as the vertex shader reads them; attaching; steps from blocks | nothing |
| `python3 tools/modelcook/tests/game_worn_check.py morphs` | Every model of the game with blend shapes, exported to glTF and cooked: its deltas back byte for byte | the game folder (`--game` or `KILN_GAME`) |
| `python3 tools/modelcook/tests/game_worn_check.py items`, `table`, `attach` | Vanity items and their models through tools/kfc byte for byte; the blend shape table against the executable; the game's hats attached to the head | the game folder (`--game` or `KILN_GAME`) |
| `python3 tools/modelcook/tests/game_worn_check.py blender` | `kiln skeleton player` into Blender, a piece made, weighted and given a shape key there, exported by Blender and cooked | the game folder (`--game` or `KILN_GAME`), Blender |
| `python3 tools/modelcook/tests/worn_render.py OUT.png MODEL.bin ...` | Cooked pieces on the game's body, male and female, at rest and posed, on the CPU | the game folder (`--game` or `KILN_GAME`), Pillow |
| `mods/tests/cosmetics-test` on a dedicated server | Registration, ids across a restart, C# and JSON the same, mistakes, per-body entries, a piece in a vanity slot giving no armour | a server |

The lab test needs the sample cooked (`kiln cook mods/samples/CosmeticSample`) and its own models: build it into a folder, then `tools/modelcook/modelcook.py recipe <that folder>/assets/cook.json --update-manifest`. It checks armor with a look as well. Start the server twice: the second run checks ids and stored items.

## Manual checks
Nothing here has been drawn by a game client yet. Back up your saves (`tools/client/client.sh backup-saves`), deploy the sample with `tools/client/client.sh deploy --real --policy any --mod <the built sample>`, and load a local world. `kiln.log` should say `assets: ...cosmetic-sample: icons 0, textures 0, resources 2, blobs 2, errors 0` and `blocks: cosmetic-sample: 7 block(s) from blocks/*.json, 0 error(s)`, with no `[model_loader]` line.

1. Craft the Frost Hood (12 plant fibre, in hand) and put it in the head vanity slot over a helmet. **Pass:** a blue hood, open at the face, on the head; hair gone; the helmet's armour still in the stats. It turns with the head when you look around and run.
2. The same on a female character. **Pass:** the hood is a little narrower; nothing pokes through it.
3. The Wanderer's Cape in the upper body vanity slot. **Pass:** a rust-red sheet down the back from the shoulders, following the chest when you turn. Dye it: the colour changes or stays, and either is worth writing down.
4. The game's "hide helmet": the hood goes and the hair comes back.
5. A second player with the mod sees both pieces on you; one whose copy of the mod isn't cooked sees the game's dress helmet and adventurer's top instead.
6. Back away 50 m: the pieces don't flicker or vanish before the body does.

Note even when it passes: clipping at the neck or shoulders, and whether the hood's hair cut showed (the hair should be hidden). Afterwards quit and `tools/client/client.sh undeploy --real`.
