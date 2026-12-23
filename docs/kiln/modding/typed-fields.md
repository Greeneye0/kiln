# Typed fields: the game's data as C# structures

Blocks are the way to make things ([blocks.md](blocks.md)). When you need to change what a block doesn't cover, or one of the
game's own entries, you go below them, to the game's data. A path in a string does that:
```csharp
sword.Set("damageSetup.dmgMod", 1.5);
```
A typed field does the same, and your editor completes every step:
```csharp
sword.Set(GameFields.Items.DamageSetup.DmgMod, 1.5f);
```
The field exists because your game has it. Its type comes from the game too: `1.5f` fits, `"1.5"` and the double `1.5` don't
compile.

## Turning it on
```xml
<KilnServices>Content</KilnServices>
<KilnGameIds>Items;Templates;Fields</KilnGameIds>
```
`Fields` makes `GameFields` and `GameEnums`. Like the game ids, it comes from the catalog `kiln catalog build` makes from your own game,
and nothing from the game is in Kiln.

It's off by default because of its size: all of it adds about 1.3 MB to the mod's dll and a few seconds to each compile, and nearly
all of that is templates. If you only change items, `Fields.Items` adds about 130 KB. Sections can be combined:
`<KilnGameIds>Items;Fields.Items;Fields.Perks</KilnGameIds>`.

## What you get
```csharp
using Kiln;
using Kiln.GameIds;

var sword = Content.Items.Get(GameItems.Weapon_T1_1H_SwordEpic_01)!;
sword.Set(GameFields.Items.DamageSetup.DmgMod, 1.5f);                // a number
sword.Set(GameFields.Items.MaxStackSize, 5);                         // 5 fits a ushort; 70000 doesn't compile
sword.Set(GameFields.Items.Rarity, GameEnums.ItemRarity.Legendary);  // an enum from the game
sword.Set(GameFields.Items.DisableRarityGeneration,                  // a flag set
          GameEnums.ItemRarityMask.Common | GameEnums.ItemRarityMask.Rare);

float now = sword.Get(GameFields.Items.DamageSetup.DmgMod);
float was = sword.Original(GameFields.Items.DamageSetup.DmgMod);
sword.Reset(GameFields.Items.DamageSetup.DmgMod);                    // your layer comes off
```
| In the game | In C# |
|---|---|
| `float32` | `float` |
| `uint8` ... `sint64`, ids like `ItemId` | `byte` ... `long`, `uint` |
| `bool` | `bool` |
| `Time` | `TimeSpan` |
| enum | a `GameEnums` enum |
| flag set | a `[Flags]` `GameEnums` enum |
| reference | `string`: a name or a GUID, so `GameTemplates.X` works |
| GUID | `Guid` |
| anything else | `JsonNode`, the value as a data pack writes it |

Identity fields (`itemId`, `guid`) and names can be read. Setting one doesn't compile, because Kiln refuses those changes.

**Templates** start with the component, as their paths do:
```csharp
var bolt = Content.Templates.Get(GameTemplates.Projectile_Player_Staff_IceBolt_1)!;
bolt.Set(GameFields.Templates.LifeTime.LifeTime, TimeSpan.FromSeconds(8));
bolt.Set(GameFields.Templates.StaticGravityModifier.Modifier, 0.5f);
```

**Config values** go by the names the game's Impact programs give them. The type comes from those programs:
```csharp
ammo.Set(GameFields.Items.ImpactValues.ManaCost, 20);
bolt.Set(GameFields.Templates.ImpactConfiguration.ConfigValues.SpawnTemplate, GameTemplates.Explosion_Player_Spell_IceBolt_1);
burst.Set(GameFields.Templates.ImpactConfiguration.ConfigValues.PushBackStrength, GameEnums.PushBackForce.Big);
```
A config your own program declares isn't in the catalog: `ImpactValues.Named<float>("mymod.Radius")`, or by id with
`ById<float>(0xa19409b2)`.

**A weapon's or armour's attributes** (since 0.2.0-dev.32.37). A config the item lacks is added when you set it, so any of the game's
117 gear bonuses fits any item, by the id `EquipBonus` has for it:
```csharp
sword.Set(GameFields.Items.ImpactValues.ById<float>(EquipBonus.CritChanceMelee.ConfigId), 0.08f);   // the attribute moves at the next equip
```
This path changes the config and nothing else: an added config has no tooltip row. The items registry adds the row with it, and has the
weapon numbers as fields of their own (`stage.Items["game:weapon_t5_1h_wand_01_ice"].Overcharge = 0.4`, `item.Bonus(EquipBonus.CritChanceMelee,
0.08)`: [registries/items.md](registries/items.md)); a block of your own says them in its stats ([item-blocks.md](item-blocks.md#bonuses)).

**Lists:**
```csharp
GameFields.Items.Tags[2].Tag                          // one element
GameFields.Items.Tags.All.Tag                         // every element: a write changes them all
GameFields.Items.Tags.Self                            // the list as one JSON value
GameFields.Sequences.Events["SpawnEntityEvent#0"]     // by type in a list of variants, or by GUID
```
**Past what the catalog can see.** A list of variants holds different types, so the catalog stops there. `Below` goes on with a type
you choose:
```csharp
var time = GameFields.Sequences.Events["SpawnEntityEvent#0"].Below<TimeSpan>("time");
```

## Clones and new items
```csharp
Content.Templates.Define(new GameDataClone
{
    Guid = myGuid, Name = "My_Bolt", Base = GameTemplates.Projectile_Player_Staff_IceBolt_1,
    Values =
    {
        { GameFields.Templates.LifeTime.LifeTime, TimeSpan.FromSeconds(5) },
        { GameFields.Templates.ImpactConfiguration.ConfigValues.SpawnTemplate, "My_Burst" },
    },
});

Content.Items.Register(new ItemDefinition
{
    Guid = myItem, Name = "My_Sword", BaseOn = GameItems.Weapon_T1_1H_Sword_01,
    Fields = new FieldValues { { GameFields.Items.MaxStackSize, 1 }, { GameFields.Items.Rarity, GameEnums.ItemRarity.Epic } },
});
```
They give the same definition as the same fields in a data pack.

`field.Path` is the string a data pack writes, and it's what the field does underneath. There is one set of layers, so strings and
fields can be mixed.

## String paths are checked too
Strings keep working: `base` clones, string paths and data packs didn't change. With a catalog on the machine, the compiler checks
them:
```
error KILN194: 'damageSetup.dmgMood' is not a path of items: damageSetup has no field 'dmgMood'. Did you mean 'damageSetup.dmgMod'?
```
It checks constant strings, where the code says which section the entry is in: `Content.Templates.Get(...).Set("...")`, also through
locals. A `GameDataEntry` passed in as a parameter could be anything, so it isn't guessed. In the editor, a code fix writes the
suggestion. The rules: [analyzers.md](analyzers.md#kiln194). Data packs get the same check from `kiln lint`
([lint.md](lint.md)).

## Any resource
Items and templates have typed fields. The game keeps hundreds of other kinds of data as resources: buffs, perks, balancing tables,
recipes, sound containers. `ReflectedResources` reads any of them, with the types your game reports about itself (kiln.types).
No catalog is needed.
```csharp
var sword = ReflectedResources.Get(Guid.Parse("1d622bd9-8170-41b1-822e-d3984b386d95"), "keen::ItemInfo")!;
Log.Info($"{sword["debugName"]} stacks to {sword["maxStackSize"]}");     // "Weapon_T1_1H_SwordEpic_01 stacks to 1"
sword["maxStackSize"] = 5;                                              // an override, undone when your mod unloads
```
**Paths** are the ones `Reflected.Component` takes: `"maxStackSize"`, `"damageSetup.dmgMod"`, `"tags[2]"`. They also go through the
parts the game stores behind the resource: lists (`"tags[2]"` on a list), optional parts (`"extra.power"`) and variants (`"part.x"`, the
fields of whatever struct the variant holds).
`Count("tags")`, `IsSet("extra")`, `VariantType("part")` and `Describe()` show what a resource holds. A read gives `bool`, `long`,
`ulong`, `double`, `string` or `Guid`.

**Reading large lists in one snapshot (`FindIndex` and `GetAll`).** A `ReflectedResource` keeps no bytes: every `r[path]`,
`r.Get<T>(path)`, `r.Count(path)` and `r.Bytes` copies the whole resource from `kiln.assets` first. On a large resource such
as `keen::GameKnowledgeResource` (~900 KB vanilla, larger with mod knowledge), looping `r.Get<long>($"playerKnowledge.values[{i}].id")`
across ~10,500 entries copies the whole resource 10,500 times and can stall a world load for seconds (inside `Content.OnReady`,
long enough to time out a server join). Pre-parsing a path alone would still copy the full resource on each call.
Use `ReflectedResource.FindIndex` or `ReflectedResource.GetAll` instead—each reads one consistent snapshot per call and scans it in place:
```csharp
var knowledge = ReflectedResources.All("keen::GameKnowledgeResource").FirstOrDefault();
if (knowledge is not null)
{
    int index = knowledge.FindIndex("playerKnowledge.values", "id", 0x00ec3c3eL);   // one snapshot, -1 if absent
    long[] allIds = knowledge.GetAll<long>("playerKnowledge.values", "id");          // one snapshot, detached copy
    if (index >= 0) Log.Info($"Found at {index} of {allIds.Length}");
}
```
For lists whose elements are direct values (numbers, text, GUIDs, or one-field wrapper structs such as `HashKey32`), omit the field path:
`r.FindIndex("experienceNeedPerLevel", 1000)` and `r.GetAll<uint>("experienceNeedPerLevel")`. (If you only need to adjust skill-point
rewards, prefer the [knowledge registry](registries/knowledge.md) over scanning `GameKnowledgeResource`.)
- **Ordering, first match and duplicates:** both walk indices `0` to `Count(listPath) - 1` in stored order. `FindIndex` returns
  the lowest matching index (stopping at the first duplicate) or `-1` when none matches. `GetAll<T>` returns every element in
  order, keeping duplicates.
- **Empty lists:** `listPath`, `fieldPath`, leaf readability and the value or target type `T` are still checked (for non-variant
  paths); a valid empty list returns `-1` from `FindIndex` and an empty array from `GetAll<T>`.
- **Missing fields and malformed paths:** empty or malformed paths (unmatched brackets, invalid array indices, or whitespace in a
  field name) and unknown field names on a struct throw `ArgumentException` (even on an empty list or through variants). A `listPath`
  that goes through an unset optional, empty/different variant or out-of-range outer array throws `ArgumentException`. Inside list
  elements, an unset optional, empty/different variant or shorter nested list does not match in `FindIndex` (scanning continues)
  and throws `ArgumentException` in `GetAll<T>`.
- **Type errors:** a `listPath` that is not a list (`BlobArray` or `StaticArray`), or a field that resolves to a non-leaf
  struct/list/optional/variant, throws `ArgumentException`. `FindIndex` checks the value like `Set` (numbers in range, enums by
  name or number, GUIDs or GUID text, exact ordinal `string` for text) and throws `ArgumentException` when it does not fit.
  `GetAll<T>` throws `InvalidCastException` when `T` is incompatible with the field's kind (checked even on an empty list) and
  `OverflowException` when a numeric value does not fit a narrower `T`.
- **Freshness and isolation:** the array returned by `GetAll<T>` is a detached copy—mutating it never modifies the backing
  resource. Nothing is cached across calls, so a later game update or override appears in the next read.
- **Slow `Content.OnReady` diagnostics:** `Content.OnReady` times each mod's callback and logs a warning naming slow mods when
  callbacks take 250 ms or more (including when a slow callback throws), alongside the aggregate native callback warning.

**Find by a field's value.** `FindByField` looks at every resource of a type. The value is checked like a write (an enum by name,
text for text, a GUID or its text for a reference):
```csharp
foreach (var item in ReflectedResources.FindByField("keen::ItemInfo", "maxStackSize", 1)) { /* every item that does not stack */ }
var byName = ReflectedResources.FindByField("keen::ItemInfo", "debugName", "Weapon_T1_1H_SwordEpic_01").Single();
```
A resource that has no such element (an optional that is not set, a list that is too short) does not match. A path that is no field of
the type throws. `ReflectedResources.All(type)` lists the resources of a type. `Assets.Reflect(key)` opens one by `AssetKey`.
The list is read when enumeration starts. If the service is available but the game's list cannot be read,
enumeration throws `InvalidOperationException`. Handle that failure around the loop. A successful enumeration
can still be empty. See [resource listing](../services/assets.md#c-mods).

**Writes are claims.** A write keeps the resource's size: it changes numbers, enums, flags, bools, GUIDs and references, and it does
not make text or lists longer or shorter. Your value goes into the bytes the game reads, and Kiln keeps what stood there. The value is
checked first; one that does not fit throws and changes nothing.
```csharp
var result = sword.Set("maxStackSize", 5);          // a result, not an exception, when another mod has the field
if (!result.Ok) Log.Warn(result.Message);
sword.Restore("maxStackSize");                      // the original comes back; sword.RestoreAll() for the whole resource
```
- When your mod unloads, everything it changed is given back.
- Two mods can change **different fields** of one resource: the game gets both, and each mod takes out only its own.
- Two mods that want **the same field**: the first keeps it. The second gets `OverrideStatus.Conflict`, nothing changes, and its log has
  a warning that names both mods. The indexer (`sword["x"] = 1`) throws `InvalidOperationException` with the same message.
- **Inside an `Overrides.Claim`'s apply or restore** (since 1.0), a write or a give-back (`Set`, `Restore`, `RestoreAll`,
  `Overrides.RestoreAll`) is refused while kiln.content runs a data pack's section on another thread that waits for `Overrides`:
  the two would wait for each other for ever. The write answers `OverrideStatus.Unavailable` (a give-back: false or 0), nothing
  changes, and the log has one warning that names the mod, the resource, the field and why. The indexer throws
  `InvalidOperationException` with that message, as for any refusal.
- A resource **a mod registered** (`Assets.Register`, `assets.json`), yours or another mod's, is changed the same way, once it is
  registered. When that mod is reloaded, or loaded again for the next world a client hosts, the changes go onto the bytes it
  registers then. Other bytes it registers at any other time are served without the changes, and a write is refused, until every field
  claim on the resource is given back. When the mod is unloaded, the resource is gone: a write answers `OverrideStatus.Unavailable`
  and logs a warning with the mod, the resource and the field (the indexer logs it too and does not throw), and what was changed
  before holds again when the resource is back.
- `Overrides.Active` lists every claim in force. `sword.HeldBy("path")` says who has a field. `sword.Original("path")` reads what the
  game had before any change (what it serves, or served when the first change was made, data packs' rules included).
- **Data rules on the same resource** (a data pack's change of it, a list a pack made longer): a field you set before the world
  starts is the value that data rules work on; a field you set while the world runs replaces their result until that world ends.
  Fields you don't set keep the rules' values, also when a rule is added, changed or removed while the world runs, and each rule
  counts once in the next world. An element of a list a rule replaced can't be set: the write is refused and names the list
  ([gamedata.md](../services/gamedata.md#field-edits-and-data-rules-on-one-resource)).
- **When the game sees it.** Since 1.0 a write goes into the bytes the game itself reads, so it counts wherever the game reads the
  field through the pointer it keeps: a creature template's shared values at once, the ones each creature copies at its spawn from the
  next spawn on ([the table](../services/gamedata.md#when-a-change-takes-effect-and-for-whom)). Before 1.0 a write was served as a
  copy, which reached only what the game had not asked for yet.
- **Data the game copies once at its start is out of reach of a write in `OnLoad`:** workshops, the building and voxel tables, and
  what the game sorts or indexes while it loads (which workshop a recipe belongs to, for one). Change such data with a
  [resource patch in `OnBoot`](resource-patches.md), which is in place before the game reads it. `keen::BalancingTable` belongs there
  as well: a write in `OnLoad` did not reach the game on 0.2.0-dev.27 (`experienceNeedPerLevel[0]` set to 1234 left
  `Progression.Diagnostics.ExperienceForLevel(1)` at 1000, and the same value patched before the game starts came back as 1234), and
  this was not tried again since. What a changed field does in play is up to the game and is not checked for you.
- A number is written in one piece wherever it lies at a multiple of its size, so a game thread that reads it meanwhile gets the old
  or the new one. A GUID is written in two pieces or more, as data rules write it: a read at that very moment can see a part of each.
- Don't mix field writes with `Assets.Override` of the same resource. The first field write takes what is served then (that override
  included) as the original. If the override is replaced or removed later, the fields you set stay with the bytes they were set on: a
  world that runs keeps them, a new write is refused, and the next world runs without them (kiln.log says so) until your mod is loaded
  again. A whole-resource override that is put while a world runs counts from the next world on for creature templates and other data
  the game reads when a world starts ([assets.md](../services/assets.md)).

**Reversible changes of any kind.** `Overrides.Claim` gives the same rules to anything you can undo:
```csharp
var r = Overrides.Claim("mymod:spawn-rate", () => myRate = 2, () => myRate = 1);
if (!r.Ok) Log.Warn(r.Message);    // another mod claimed "mymod:spawn-rate"; apply did not run
Overrides.Release("mymod:spawn-rate");     // or Overrides.RestoreAll(); the unload does it too
```
Use one name for one thing, the same in every mod that may want it. `restore` runs when you release the claim or your mod unloads.
Apply and restore callbacks run as their owner and are serialized with claim changes. Keep them short; do not wait for
another thread that is changing claims. A retired mod cannot acquire a new claim. A field you change or give back inside them
(since 1.0) is refused with `Unavailable` (a give-back: false or 0), nothing changed and one warning logged, while kiln.content
runs a data pack's section on another thread that waits for `Overrides`: the two would wait for each other for ever.

**Threads.** A change belongs to the mod whose code makes it. A resource you get (`ReflectedResources.Get`, `All`,
`FindByField`) remembers your mod, so you may write through it from any thread and the claim is still yours. On a thread where
no mod's code runs (a `Task.Run` or a timer thread), `Overrides.Claim`, `Release` and `RestoreAll` throw
`InvalidOperationException`, and so does a write through a resource that was also got there. Before dev.21 such a change
counted as Kiln's own and was never given back. Code of a mod that has unloaded changes nothing and gets no exception (since
1.0): `Unavailable`, false or 0, and one line in the log.
```csharp
var sword = ReflectedResources.Get(swordGuid, "keen::ItemInfo")!;   // in OnLoad: the handle is your mod's
Task.Run(() => sword["maxStackSize"] = 5);                          // fine: still your claim
Task.Run(() => Overrides.Claim("mymod:x", Apply, Undo));            // throws: post it with Scheduler.Post instead
```

### Helpers from EML and ShroudForge
Small ports that EML and ShroudForge mods use, as C# (clean implementations, MIT):
| What | In Kiln |
|---|---|
| `game.guid.hash(guid)` | `GuidHash.Of(guid)` (Kiln.Eml). `GuidHash.IdOf(guid)` is the id the game makes of a GUID: 0 for the zero GUID. `ItemInfo.itemId` is `IdOf(its GUID)` |
| `game.types.of(value)` | `GameTypes.TypeOf(value)`: a reflected component, event copy or resource, a field, or a type |
| `game.assets.get_all_contents()` | `Assets.ListBlobs()`: the blobs your mod added or overrode (`ListAllBlobs()` for every mod). Blobs from `assets.json` and the game's own are not listed |
| `image.create`, `get_pixel`, `set_pixel`, `encode`, `decode` | `DataImage` (Kiln.Eml): RGBA8 pixels, `GetPixel`/`SetPixel`, packed `0xRRGGBBAA`, `DecodePng`/`EncodePng` |
```csharp
var img = new DataImage(256, 256);
for (var y = 0; y < 256; y++) for (var x = 0; x < 256; x++) img.SetPixel(x, y, (byte)x, (byte)y, 0x80, 0xFF);
Assets.RegisterIcon(itemGuid, img.EncodePng());     // an icon drawn in code (client)
```
`DataImage` reads every PNG (all colour types and bit depths, transparency, interlaced) and writes 8-bit RGBA. Other formats and the
game's texture formats are not in it: `GameTexture` (Kiln.Api, since 0.2.0-dev.30.3, [textures.md](textures.md)) decodes and
encodes those (`image.decode_texture` / `encode_texture`), and `Assets.OverrideTexture` takes a PNG and encodes it to the texture's format.
Types by Impact name (`get_by_impact_name`) are not here: kiln.types does not report them yet.

## Limits
- **Below a variant, nothing is typed:** sequence events' own fields and collider shapes. Use `Below`, or a string.
- **A field is typed per section, not per entry.** `GameFields.Templates.Health` exists on every template, whether or not that one has
  the component. Writing it where it's missing is the same run-time error as with a string.
- **A field of another section** (an item's field on a template) is an error where the code shows both, and otherwise an exception when
  it runs.
- **Your mod compiles against your game's build.** A field the game later renames stops compiling after the next `kiln catalog build`.
  That's the point: it would have failed anyway, later.

Sample: `mods/samples/TypedFields`. `Refused/` next to it is a mod with a typo that doesn't build.
