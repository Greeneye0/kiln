## Edit it from a data pack

A data pack is a `content/*.json` file of your mod: `"format": 1` and a `registry` section with the three stages `add`, `alter`
and `final` (what they mean: [README](README.md#stages-and-conflicts)). An edit names the registry, the entries (`select`),
a field and an operation:

- `select`: `{"id": "game:material_t1_wood_logs"}`, a glob (`"game:material_t1_*"`), or a trait (`"has": ["weapon"]`, see Traits).
  `where` keeps the entries whose fields meet a condition (`{"maxStack": ">=100"}`).
- `op`: a value (set), or `{"mul": 2, "max": 9999}` (relative operations stack with other mods' edits), or for `perks` a list
  operation: `"list": {"append": ["game:perk_damage_ice"]}`. One slot: `"field": "perks[0]"`.
- Add and remove an item (GameStart only): `{"registry": "items", "entry": "add", "id": "my-mod:crate", "like": "game:material_t1_wood_logs",
  "fields": {"maxStack": 50}}` in `add`, and `{"registry": "items", "entry": "remove", "select": {"id": "..."}}`.
  What removal hides and what it keeps: [entry add and remove](README.md#entry-add-and-remove-gamestart-only).
- An added item's own name and description (since 0.2.0-dev.32.37): `"name"` and `"description"` on the add, a text in every
  language or per language (`{"en": "Frost Lance", "de": "Frostlanze"}`); left out, the copy shows its like item's. An alter
  or final edit with `select` and `name` / `description` and no `field` changes them on items a mod added, this mod's or
  another's (a game item's are refused): [names and descriptions](README.md#names-and-descriptions-of-added-entries).

The gear numbers (`power`, `speed`, `damage.*`, `armor.*`) are what the tooltip shows at `levels.min`; Kiln solves the
game's own factors for them. A data pack's older `gear` section says the same things by other names
([content.md](../../services/content.md#gear-values-and-the-items-registry-020-dev32)).

An item's own effect numbers (items 0.1.2 to 0.1.4, dev.32) are its impact configurations:

- `launch.speed` and `launch.lift`: the speed what the item launches (a spell's bolt, an arrow, a throw) leaves with, straight
  ahead and upward, read at each launch ([impacts](impacts.md) holds the projectile's own lifetime, size and gravity).
- `gem.damage`, `gem.debuffDuration`, `gem.debuffDamageMod`: a gem's damage, its debuff's time and damage modifier at the gem's
  first level (the game grows them with the gem's level). A gem takes them when its effect starts: when the weapon is equipped or
  taken into the hand.
- `buff.duration`: how long the buff an item gives lasts (a food's, times the world's food duration setting).
- `bonus.*` (`health`, `stamina`, `mana`, their `*Regen`, `meleeDamage`, `rangedDamage`, `magicDamage`, `movement`, `attribute`):
  what a food's buff or worn gear adds to its user.
- `restore.health`, `restore.mana`, `restore.healthShare` (a bandage's share), `restore.manaGain` (a mana-over-time potion's per tick).
- Each is read when the item's effect starts. An item without the value reads `null`; since items 0.1.10 an absolute value adds
  the config to it (built from the game's own data for that config), with its tooltip row where the game shows one, after the
  item's own rows, and a relative edit is refused there (the item has no number to change). The whole-number ones refuse a
  fraction (`not_exact`). An item that applies a buff with its own amount replaces the buff's `magnitude` ([buffs](buffs.md)):
  edit the item's field.

`itemClass` (since Kiln 1.0) is the class the game names for an item: `none`, `warrior`, `mage` or `ranger`. The game uses it for
item lists and for what the screen shows, and mods read it with `Items.ClassOf`. We found nothing on the server that reads it, so
changing it gives nobody a bonus. The game names no class for its vanity pieces, gliders and weapons, for some shields and for
some armour sets: they read `none`. A 0.2.0-dev.33.x Kiln doesn't know the field and leaves such an edit out.

Weapon and gear attributes (items 0.1.10, attr-gear), any item, the game's own included, the tooltip following:

| Field | What it is | Tooltip row |
|---|---|---|
| `overcharge` | a wand's Overcharge: up to this share more damage per projectile hit (0.3: up to 30 %) | Overcharge, % |
| `drawTime` / `chargeTime` | a bow's draw, a staff's or a spell's charge, in seconds: one value under two names | Draw Speed / Charge Time, ms |
| `fireTime` | the release after the draw or the charge, in seconds | none |
| `parryPower` | how hard the item parries (shields 1.0, two-handed weapons 0.7) | Parry Power |
| `attackSpeed` | how fast every action with the item plays, a factor (1.25: 25 % faster; Kiln's own value, through kiln.combat) | the item's own Attack Speed row, divided |
| `attackSpeedShown` | the Attack Speed row itself, in seconds (display only: the game reads no attack speed from an item) | itself |
| `arrowSpeed` | a bow's arrow speed in m/s: one value with `launch.speed` | Arrow Speed, % above 75 m/s |
| `configs` | raw: every config of the item by its id; a key the item lacks takes a number and adds the config (an equipment bonus with its row); a mod attribute's id is that attribute's bonus (below) | an equipment bonus's own; a Kiln line for a mod attribute |

```json
{ "registry": "items", "select": { "id": "game:weapon_t5_1h_wand_01_ice" }, "field": "overcharge", "op": 0.4 },
{ "registry": "items", "select": { "id": "game:weapon_t2_2h_bow_02" }, "field": "drawTime", "op": { "mul": 0.5 } },
{ "registry": "items", "select": { "id": "game:weapon_t1_2h_greatsword_01" }, "field": "configs.0x7a1297c6", "op": 0.08 }
```

The last line gives a greatsword 8 % melee critical chance (`CritChance_Adder_Melee`): the equipment program turns every config it
knows (117 of them, [the list](../../../../tools/typegen/equip-bonus.json)) into the wearer's attribute while the item is worn or
held, so any of them reaches any weapon or armour this way, the game's own items included; Kiln.Blocks' `ItemEntry.Bonus` writes it
by name. A config a named field covers is that field (`configs.0x9d74c0c0` is `bonus.health`): one value, the later edit wins.

**A mod attribute's bonus on any item** (since 0.2.0-dev.32.37): `configs.<mod>:<name>` names that attribute's bonus on the item
([attributes](../../services/attributes.md#item-bonuses-any-item-the-games-own-too)), with `:base` or `:multiplier` for one of its
slots. The key is resolved when the pack loads, from the key alone (it works before the defining mod has run); the attribute's id in
hex (`configs.0x1a2b3c4d`: `echo.Id`, `echo.IdOf(slot)`, `EquipBonusRegistry.KeyOf(EquipBonus.Of(echo))`) is the same key. It is
Kiln's own value, not a config of the game's: nothing is added to the item's data, it counts from 0 (relative edits stack: two mods'
`add` sum), and kiln.combat gives it to whoever has the item active (in hand, worn, the arrows or spell the weapon in hand takes,
never while broken or disabled by a two-handed weapon), from the next step, while the game keeps the item in its equipment slots. A
mod's unload or a revert takes it back. Kiln clients show a line for it in the item's tooltip ("+15% Spell Echo"), as their server
has it; a vanilla client shows nothing, and the bonus counts all the same.

```json
{ "registry": "items", "select": { "id": "game:weapon_t1_1h_sword_01" }, "field": "configs.mymod:spell-echo", "op": 0.1 },
{ "registry": "items", "select": { "id": "game:armor_t2_*_chest" }, "field": "configs.mymod:spell-echo:base", "op": { "add": 1 } }
```

```csharp
var echo = Attributes.Define("spell-echo", new() { DisplayName = "Spell Echo", Format = AttributeFormat.Percent });
registry.Alter(stage =>
{
    stage.Items["game:weapon_t1_1h_sword_01"].Bonus(EquipBonus.Of(echo), 0.1);   // the game's sword: +10% Spell Echo in hand
    stage.Items["game:armor_t2_warrior_tank_chest"].AddBonus(EquipBonus.Of(echo), 0.05);  // adds to what other mods gave the chest
});
```

A key no item carries and no game program declares counts from 0 the same way and grants nothing until a mod attribute has that id.
A mod attribute's id that is also one of the game's config ids (both are 32-bit hashes: about one attribute in a million) is
refused on every item in either form, naming both, so neither changes; kiln.log reports it when the attribute is defined.

Configs and rows an edit adds go after the item's own, in a stable order: the named fields by name, then `configs.*` keys by id. An
added row whose label the item already shows (another config's row of the same name) takes the number there instead of a second row.
- `bonus.shroudTime` (items 0.1.11): the Time in the Shroud the item gives or takes from its wearer, in seconds (fog armour +30,
  rings +60), through the game's equipment program while it is worn. The Shroud Beam and Shroud Meteor spells carry -240 and its
  tooltip row, but a game spell item names no equipment impact, so nothing applies it to the player (lab, server 27235125). A
  copy of one shows the row unless you set it to 0: `{ "registry": "items", "select": "my-mod:fire-beam", "field": "bonus.shroudTime", "op": 0 }`.
- `bonus.fellDamage` (items 0.1.5): the damage against the Fell the Fog Elixir's buff adds, as a share (its 0.1 on this build). A
  food's or a ring's damage against the Fell is another config, not this field.
- Read-only (items 0.1.6, round 3): `category` (where the inventory sorts it), `equipSlot` (the slot it goes in: a weapon, a
  tool, an armour piece, a ring, a body part, a building material; `none` for an item no slot takes) and `visualTemplate` (what it
  is drawn with while equipped, the template a holster shows). Select by them with `where`: `{"where": {"equipSlot": "ring"}}`.

A spell item's links (items 0.1.11): a spell is an item that names its cast, what it launches and what that applies. These are
cross-registry references, so a cloned spell can use cloned parts:

| Field | What it names | Reads |
|---|---|---|
| `placedTemplate` | what the item places, casts or throws: a `templates` id, a game template or a mod's own (an `impacts` or `creatures` entry the mod added, a block's or kiln.gamedata's clone). Read-only up to items 0.1.10 | at each spawn: a cast's, a shot's, a throw's, a placement's |
| `ability` | the ability (an `abilities` id: a timed sequence) its first use entry plays: a spell's cast, a weapon's first attack | at each use |
| `debuff`, `debuffDuration` | the status (a `buffs` id) and its time that the hits made with the item apply, for the game's hit programs that read them (Fireball's, Ice Bolt's, Acid Cone's and Shroud Meteor's explosion, Fire Bolt's projectile; not the zones); added to an item without them, the template's own replaced | at each hit's start |

```json
{ "registry": "impacts", "entry": "add", "id": "my-mod:lance-bolt", "like": "game:projectile_player_staff_icebolt_1", "fields": { "lifetime": 2 } },
{ "registry": "abilities", "entry": "add", "id": "my-mod:lance-cast", "like": "game:attack_player_staff_fixedanim_icebolt_fast", "fields": { "timing.release": 0.3 } },
{ "registry": "items", "entry": "add", "id": "my-mod:lance", "like": "game:ammo_t1_spell_ice_bolt_lvl5" }
```

and then, in `alter`:

```json
{ "registry": "items", "select": "my-mod:lance", "field": "placedTemplate", "op": "my-mod:lance-bolt" },
{ "registry": "items", "select": "my-mod:lance", "field": "ability", "op": "my-mod:lance-cast" },
{ "registry": "items", "select": "my-mod:lance", "field": "debuff", "op": "game:buff_5f425faf" }
```

A spell's status is applied by the program of the template that deals its hit, from its configs: the game's spells keep theirs
on that template (Ice Bolt's explosion its Frost Slow), and an item's `debuff` replaces it at each hit, a projectile's
explosion included. `debuff` and `debuffDuration` are the BuffType and DebuffDuration configs, which the game's generic explosion
(Fireball, Ice Bolt, Acid Cone, Shroud Meteor) reads; Fire Bolt's, the totems' and the wisps' projectiles read `debuff` and take
their time elsewhere; the zones (Blizzard, Fire Pillar, Root, Ice Bolt's slowing ground) and Ice Bolt I's own projectile read
their status from another config (Debuff1 `0x81456618`, which no field writes) and do not take `debuff`, but they read
`debuffDuration` as that status's time. So a cloned Fireball with `debuff` Burning burns what its blast hits
(docs/re/abilities.md, "What a hit applies"). The Shroud Beam's and Shroud Meteor's Shroud debuff is not a hit's: their cast puts
it on the caster.

An id that names no entry (or an entry another edit refused) refuses the edit with the cause; reverting the edit puts the game's
reference back (`ability` keeps the entry's 32-bit sequence id in step with its reference). The spell builder
([spells.md](../spells.md)) makes these entries for you from one definition.

## Edit it from C#

```csharp
[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
public sealed class Stacks : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;                      // kiln.registry: the host's registry transport
        var registry = Kiln.Registry.Registries.For(context);
        registry.Alter(stage =>
        {
            stage.Items["game:material_t1_wood_logs"].MaxStack = 500;
            foreach (var weapon in stage.Items.Select("game:weapon_t1_*"))
                if (weapon.HasDamage) weapon.Power = weapon.Power * 2;
        });
        if (context.EntryPoint == RegistryEntryPoint.GameStart && Capabilities.Is("registry.items.add"))   // adding has its own row
            registry.Add(stage => stage.Items.AddLike(new("my-mod:stout_logs"), new("game:material_t1_wood_logs"), item => item.MaxStack = 100));
    }
}
```

Weapon attributes are one line each, on the game's items too:

```csharp
stage.Items["game:weapon_t5_1h_wand_01_ice"].Overcharge = 0.4;
stage.Items["game:weapon_t2_2h_bow_02"].DrawTime = 0.6;              // seconds; ChargeTime is the same value for staffs and spells
stage.Items["game:weapon_t1_2h_greatsword_01"].AttackSpeed = 1.25;   // 25 % faster swings (kiln.combat's action speed)
stage.Items["game:weapon_t1_2h_greatsword_01"].Configs.Set(0x7a1297c6, 0.08);  // any equipment bonus, added where it is missing
```

An added item's own name and description (since 0.2.0-dev.32.37; a text left out shows the like item's), and another mod's item
renamed in French:

```csharp
if (Capabilities.Is("registry.items.add"))                                   // in Add, at GameStart
    stage.Items.AddLike(new("my-mod:frost_lance"), new("game:ammo_t1_spell_ice_bolt_lvl5"),
        new RegistryTexts { Name = new("Frost Lance") { ["de"] = "Frostlanze" }, Description = "A lance of ice." }, item => item.ManaCost = 20);
stage.Items.SetTexts("other-mod:*", new RegistryTexts { Name = new() { ["fr"] = "Lance de givre" } });   // in Alter or Final
```

`stage.Items[id]` is an `ItemEntry`; `Select(pattern)` lists entries by glob. What a read inside the callback shows:
[C# authoring](README.md#c-authoring-api-0217). To change an item while a world runs, use `Registries.Change(stage => ...)`
(and `change.Revert()`); to follow a setting, declare the `WorldLoad` point and call
`Registries.Reauthor()` when it changes. [RegistryEdits sample](../../../../mods/samples/RegistryEdits/RegistryEditsMod.cs).

## Views

`RegistryViews.Find("items")` is the registry's stable view: every field above as it resolves on the running build
(`Mapped`, `Unmapped` or `Unproven`, with the reason), read-only. The advanced view over the game's item data
(`itemInfo`) lists members this registry does not map; where it does, the member reports `CoveredBy` (`"items.maxStack"`).
Write through the registry, read through either ([views.md](views.md)).

## Worked example

Every tier 1 material stacks twice as high (but never above 9,999), and one sword gets a socket and 10 more power. As a data pack (`content/stacks.json`):

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "items", "select": { "id": "game:material_t1_*" }, "field": "maxStack", "op": { "mul": 2, "max": 9999 } },
      { "registry": "items", "select": { "id": "game:weapon_t1_1h_sword_craft" }, "field": "socket", "op": true },
      { "registry": "items", "select": { "id": "game:weapon_t1_1h_sword_craft" }, "field": "power", "op": { "add": 10 } }
    ]
  }
}
```

`maxStack` applies at the next world load (`worldLoad`), `socket` and `power` at the next use (`now`; `socket` only for
copies made afterwards). In C# the data pack's `max` is `item.MaxStack = Math.Min(item.MaxStack * 2, 9999)`.

## In multiplayer

The server applies every edit. A joined Kiln client gets the item layer through the content sync (the Joined client column:
`now` for the gear numbers, perks, levels and costs; `worldLoad` for `maxStack`, which a client reads at its next world load;
`serverOnly` for `rolled`, `socket`, `hasDamage` and `hasArmor`), so its tooltips match. A vanilla client keeps the game's
numbers on its screen while the server's numbers decide what happens. A config or a tooltip row an edit adds reaches a Kiln client the
same way (the item's added configs by their ids, its rows as one list); a vanilla client shows its own tooltip. `attackSpeed` is
applied by kiln.combat on the server or the host and reaches joined Kiln clients through kiln.combat's own relay. For a pack with only item edits set `clients` to `kiln`
(matching tooltips) or `none` (vanilla players welcome; their tooltips differ). Adding or removing an item needs `kiln` at least,
and `mod` for assets of your own ([choosing clients](README.md#registry-only-packs-choosing-clients)).

An added item's name and description travel in its definition (the content sync), so a joined Kiln client shows the server's
texts in its own language; a vanilla client has no definition of an added item at all.

## Known limits

- `fuel.burnTime` is not read by game code on this build (only whether an item is a fuel): Kiln accepts edits of it and logs once per field in `kiln.log`.
- A gem's numbers reach a weapon at its next equip; the tooltip rows of the effect numbers follow on Kiln clients, a vanilla client
  shows the game's. The heal-over-time potions (`_..._HoT`, no use of the game's own) hold `restore.health` twice, a whole number and a
  fraction: the field is the last of the two (see below).
- `perks` and `socket` reach new copies only; a copy that exists keeps its rarity, perks and socket. A lower `maxStack`
  is guarded (stacks a save holds stay whole). Lowering `levels.max` is allowed: saved items above the new maximum keep their level (Kiln turns off the game's upper level clamp while needed); raising `levels.min` is still refused. A level lowering is refused if its guard is unavailable, and any resulting minimum above the maximum is refused for that entry
  ([edits that change existing saves](README.md#edits-that-change-existing-saves)).
- `toolWear` is Kiln's own value (no game member holds it): kiln.items' per-use debit applies it to axes, pickaxes and the
  other tools with an item entity of their own; other items are refused per entry, and kiln.items keeps values for 256 items
  per game process (past that the entry is refused). It sits above `Items.SetToolWearPerDebit` and a ToolBlock's
  `wearPerDebit`; a relative edit of a mod built for the Gate computes on such a rule's cost (taken when the edit applies: a rule
  set later is not seen until the next application), an older mod's on the game's 1. Not yet seen in a real game: a pickaxe's hits
  spending the edited wear.
- `glider.*` (since 0.2.0-dev.32.1) is read at every step of a glide, on the server and in the player's own prediction: a joined
  vanilla client keeps the game's values in its prediction, so its glide stutters toward the server's; Kiln clients get the edit.
  The drags are never negative (a negative drag grows the speed at every step without end). `altarSlot` is read at each
  placement: altars already placed keep counting as they did.
- `placedTemplate`, `ability`, `debuff`, `debuffDuration` and `bonus.shroudTime` (items 0.1.11) are proven on server 27235125
  and client 27234833 (a lab round trip of each write; `debuff` since 0.2.0-dev.32.37: a buff written and read back through its
  reference); on an older build an edit of them is refused with "no lab round trip of its write on this build yet". A new template or ability (a clone) needs Kiln on a joined client to be drawn and played;
  a vanilla client predicts its own spell's cast and charge time (docs/re/abilities.md). `debuff` matters only for programs that
  read it from the item: a Kiln block's own program applies the statuses its effects name. `ability` names the item's first use
  entry; an item without one refuses it. Null writes a zero reference and id into the entry: what the game does when such an item
  is used is not traced, so point it at another ability instead.
- `placedMaterial` and `placedTerrain` (since 0.2.0-dev.32.1) are read-only: what a block or terrain item places is named by a
  material number and the material's own reference, and Kiln does not yet write the reference in step with the number.
- Not yet seen in a real game: a glide and a Flame Altar placement after an edit (both traced in the game's code only).
- A config or row an edit adds (items 0.1.10): an edit inside a new item's first values (`entry: add`'s `fields`) does not add one
  its like item lacks (edit the item once it is added), and a replayed package does not add one (the package is not replayed). A
  relative edit never adds one. The whole `configs` map lists the configs the item carries in the game's data: a key an edit
  added reads by its own name (`configs.0x...`) or its named field. Gear already worn keeps its numbers until it is taken off and
  put on again. `overcharge` on a melee weapon changes the tooltip only (the swing program never reads it).
- An item that holds one config id twice (on this build 80 wands' `0x63d242a0`, four gliders' `0x9c371827`, an epic bow's
  `0xef8da388`, and the unused heal-over-time potions' `0xbbe4bf53`, `restore.health`): its `configs` key, and a named field on that
  id, is the last of the two (the `scaled` list comes after `simple`), the one Kiln reads and writes. That is the one the game's
  programs read: as a program starts, the game writes each config of the item in that order into the program's variable with its
  id, so a later copy overwrites an earlier one; a copy of another type than the variable's is skipped, so where the two copies are
  of two kinds (only the unused potions on this build) the program's own type decides, whichever copy Kiln names.
- `attackSpeedShown` is display only: the game reads no attack speed from an item; `attackSpeed` is the speed. `drawTime` is
  multiplied by the player's own draw time modifier; `chargeTime` by the spell charge modifier (Quick Charge); a vanilla client
  predicts its own draw and charge.
- Not yet seen in a real game: a joined client's tooltips after a server edit, equipped copies after an item is removed,
  and an item added here on a vanilla client (it has no look for it).
