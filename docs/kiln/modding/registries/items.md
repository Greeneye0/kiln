# The `items` registry

<!-- Generated from schema/registry/items.json by tools/registrygen/registrygen.py. Do not edit. -->

Every item the game or a mod defines: stack sizes, rarity, levels, the gear numbers a tooltip shows (power, speed, damage, armour), costs, perks and sockets.

Schema version 1.0.0, stable (frozen by the API 1.0.0 contract: additive only). C# entry type `Kiln.Registry.ItemEntry`. What registries are, the stages, the conflict rules and how ids are made: [README](README.md).

Edits per call: 4,096. One `OnRegistry` callback (one phase of one entry point) or one `Registries.Change` takes at most this many edits of this registry; a call with more is refused whole, with the reason in kiln.log and registry.json, and nothing of it applies (the other calls do). The default for a registry whose schema declares none (4,096).

## Ids

- Game entries: `game:<stable name>`. Mod entries: `<mod id>:<name>`. All ids are lower case. The mod ids `game` and `kiln` are reserved: no mod's entries use them.
- The stable name starts as the item's debug name in lower case (Material_T1_Wood_Logs is game:material_t1_wood_logs). An item without a debug name is game:item_<its 32-bit item id as 8 hex digits>. When two items would get the same name, the one that held it first keeps it and the other is game:<name>~<first 8 hex digits of its GUID>.
- Names: `DisplayName` (never empty; [display names](../display-names.md)) is the item's name as ItemInfo.DisplayName gives it: the game's text, Kiln's shipped name, the name of the mod that added the item, else one made from its debug name. An id the game's item list does not have is made readable from the id.

## Fields

Applies: `now` = takes effect at the next use; `worldLoad` = takes effect when a world loads; `restart` = takes effect after a game restart. Ops: `number` = a value or the relative operations (mul, add, min, max, raiseOnly, lowerOnly); `set` = a value; `list` = clear, append, remove, replace; `indexed` = a list of fixed length, edited one element at a time (`xpPerLevel[2]`) with a value or a number operation. A field of a list's elements is named with [] in this table and with the element's index in an edit (`entries[3].chance`, or [*] for every element). Mapping: whether this Kiln maps the field onto the game; an unproven or unmapped field is refused per entry, with the reason, until a Kiln update maps it. Joined client: when a joined Kiln client consumes a server edit; see [README](README.md#what-a-joined-client-sees).

Groups of fields:

- `levels`: The item's level range. New copies are made inside it. Lowering the maximum preserves saved copies above it through Kiln's level guard; raising the minimum is refused.
- `damage`: The kinds of damage a hit deals. The hit kinds (cut to poison) are shares that should add up to 1; wood, stone, metal and explosion are whole numbers.
- `armor`: The armour of each kind the tooltip shows at levels.min. Kiln solves the game's share for it with the balance table's constants.
- `fuel`: What the item gives as fuel. No game code reads the burn time on this game build (only whether an item is a fuel); Kiln accepts edits of it and logs a notice once per field in kiln.log.
- `launch`: What the item launches when it is used: a spell's projectile, an arrow, a thrown bomb or bait. The launch's speed, in metres per second, relative to the one who launches it. A staff's or a bow's own value counts when its ammunition (the spell, the arrow) has none of its own. Read at each launch: the next one takes it. A cast whose spawn sets a speed of its own ignores the item's (the Lightning Ball spells' cast): an edit changes nothing there.
- `gem`: A gem's own numbers (an item of the gem kind, in a weapon's socket): the values its effect starts from at the gem's first level; the game grows each with the gem's level. Read when the gem's effect starts: when the weapon is equipped or taken into the hand, or the socket's gem changes. A gem already at work keeps its numbers until then.
- `buff`: The buff an item gives when it is used, such as the status a food gives when it is eaten.
- `bonus`: What an item adds to its user's numbers: a food or a potion with the buff it gives, a ring or a piece of armour while it is worn. These are the item's own amounts: a food's buff takes them from the item that applied it. Read when the item's effect starts: the next use of a food, the next time gear is put on (gear worn keeps its numbers until it is taken off and put on again).
- `restore`: What a use of the item gives back: a potion's health or mana, a bandage's share of health, a mana-over-time potion's mana per tick.
- `glider`: How a glider flies (the glider items; other items hold zeros the game never reads). Read at every step of a glide from the glider being flown, on the server and in a player's own prediction: the next step takes an edit. The game's own: the first glider 0.8 acceleration, drag 0.39 forward, 1.8 sideways, 0.7125 vertical; the last 1.0 and 0.155, 1.5, 3.0. Kiln's glide rules (Rules GlideBoost, GlideSteer) act on top of these.
- `fishingRod`: How a fishing rod weights non-fish catches (fishing rods; other items hold defaults the game ignores). Read on the server on every cast.
- `fishingBait`: Per-fish weight boosts carried by a fishing bait item (restart; Kiln keeps the written list sorted by item id so every boost matches during a fishing roll).

| Field | Type | Applies | Ops | Since | Mapping | Joined client | About |
|---|---|---|---|---|---|---|---|
| `maxStack` | int 1..65535 | worldLoad | number | 0.1.0 | mapped | worldLoad | The largest stack. In place before the world's save is read: a lower value cuts stacks in that save. |
| `rarity` | enum (common, uncommon, rare, epic, legendary) | now | set | 0.1.0 | mapped | now | The rarity a new copy gets when it does not roll one. Copies that exist keep theirs. |
| `rolled` | bool | now | set | 0.1.0 | mapped | serverOnly | New copies roll their rarity (and perks) instead of taking rarity. Copies that exist keep theirs. |
| `levels.min` | int 1..105 | now | number | 0.1.0 | mapped | now | The lowest level (also the level power and armour are shown at). |
| `levels.max` | int 1..105 | now | number | 0.1.0 | mapped | now | The highest level. |
| `socket` | bool | now | set | 0.1.0 | mapped | serverOnly | New copies get a gem socket. |
| `perks` | list of ref perks, at most 5 | now | list | 0.1.0 | mapped | now | The perk of each rarity slot, common first. A copy fills rarity + 1 slots. New copies only. |
| `power` | int 0..100000 | now | number | 0.1.0 | mapped | now | The damage the tooltip shows at levels.min. Kiln solves the game's damage factor for it with the balance table's constants. Formula: `gear.power`. |
| `speed` | float 0.01..100 | now | number | 0.1.0 | mapped | now | The speed factor of the weapon's damage (multiplies power). |
| `hasDamage` | bool | now | read-only | 0.1.0 | mapped | serverOnly | The item deals damage (power, speed and damage apply). |
| `damage.cut` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit dealt as cut damage. |
| `damage.pierce` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit dealt as pierce damage. |
| `damage.blunt` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit dealt as blunt damage. |
| `damage.fire` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit dealt as fire damage. |
| `damage.ice` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit dealt as ice damage. |
| `damage.shroud` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit dealt as shroud damage. |
| `damage.lightning` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit dealt as lightning damage. |
| `damage.poison` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit dealt as poison damage. |
| `damage.healing` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of a hit that heals instead of hurting; not counted in the hit shares. |
| `damage.wood` | int 0..1000000 | now | number | 0.1.0 | mapped | now | The damage a hit deals to wood, a whole number. |
| `damage.stone` | int 0..1000000 | now | number | 0.1.0 | mapped | now | The damage a hit deals to stone, a whole number. |
| `damage.metal` | int 0..1000000 | now | number | 0.1.0 | mapped | now | The damage a hit deals to metal, a whole number. |
| `damage.explosion` | int 0..1000000 | now | number | 0.1.0 | mapped | now | The explosion damage a hit deals, a whole number. |
| `hasArmor` | bool | now | read-only | 0.1.0 | mapped | serverOnly | The item gives armour (armor applies). |
| `armor.physical` | int 0..100000 | now | number | 0.1.0 | mapped | now | The physical armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `armor.magical` | int 0..100000 | now | number | 0.1.0 | mapped | now | The magical armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `armor.cut` | int 0..100000 | now | number | 0.1.0 | mapped | now | The cut armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `armor.pierce` | int 0..100000 | now | number | 0.1.0 | mapped | now | The pierce armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `armor.blunt` | int 0..100000 | now | number | 0.1.0 | mapped | now | The blunt armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `armor.fire` | int 0..100000 | now | number | 0.1.0 | mapped | now | The fire armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `armor.ice` | int 0..100000 | now | number | 0.1.0 | mapped | now | The ice armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `armor.shroud` | int 0..100000 | now | number | 0.1.0 | mapped | now | The shroud armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `armor.lightning` | int 0..100000 | now | number | 0.1.0 | mapped | now | The lightning armour the tooltip shows at levels.min. Formula: `gear.armor`. |
| `block` | float 0..1 | now | number | 0.1.0 | mapped | now | How well the item blocks (0 to 1). The game reads it for each new block or attack of the item, so an edit applies at the next one. |
| `staminaCost` | float 0..100000 | now | number | 0.1.0 | mapped | now | The stamina a use costs, at the next payment. |
| `manaCost` | float 0..100000 | now | number | 0.1.0 | mapped | now | The mana a use costs, at the next cast. |
| `fuel.burnTime` | time s 0..86400 | worldLoad | number | 0.1.0 | mapped (this game version does not read it; edits are taken and logged once) | unknown | How long one item burns. |
| `comfort` | int 0..1000 | now | number | 0.1.0 | mapped | now | The comfort the item gives while a player plays it (the game's instruments). The game reads it at every pass, so an edit applies at once. |
| `toolWear` | int 0..32767 | now | number | 0.1.7 | mapped | serverOnly | What one of the game's durability debits costs a tool, in durability points: the game's own is 1, 0 keeps the tool from wearing. Per debit, not per swing (two hits spend twice). For tools with an item entity and durability of their own (axes, pickaxes); other items are refused, a torch included (it burns down another way). Above the older tool wear rules (Items.SetToolWearPerDebit, a ToolBlock's wearPerDebit): a relative edit of a mod built for the Gate computes on such a rule's cost, one of an older mod on the game's 1. Kiln keeps a value for up to 256 items per game process. |
| `launch.speed` | float m/s 0..1000 | now | number | 0.1.2 | mapped | now | The forward speed: how fast a projectile or a throw leaves (0: the item launches nothing at a speed of its own). |
| `launch.lift` | float m/s -1000..1000 | now | number | 0.1.2 | mapped | now | The upward part of the launch: the arc of a throw (0 for spells and arrows, which fly straight). |
| `configs` | map: config id (0x and 8 hex digits), or a mod attribute's key (mymod:name), to the config's own kind, raw | now | number | 0.1.10 | mapped (raw: what a key means is not proven) | now | Raw: every config the item carries, by the game's config id (an edit names one: configs.0x and its 8 hex digits), each valued by its own kind on that item: a whole number (sint32, uint32: a fraction is refused, never rounded), a number (float), a time in seconds, true or false, or one of an enum config's value names as the game names them. A reference config or a material id is read, never written. A key the item lacks takes an absolute number, which adds the config (built from the game's own data for that id) and, for an equipment bonus the game shows, its tooltip row after the item's own rows (a relative edit has no number to change there); this is how any of the 117 equipment bonuses reaches any item (Kiln.Blocks' ItemEntry.Bonus writes it). What a config does is the program that reads it: the equipment program turns its configs into the wearer's attributes while the item is worn (worn armour, the weapon in hand), a weapon's and an ability's programs read others; one id can mean different things in different programs, and Kiln proves on each game build that an edit is read, written and taken back, never what a key means, so mods use it at their own risk and prefer a named field where one fits. A key that is a named field's place on the item (manaCost, bonus.health, overcharge, ...) is that field: the two names are one value, the later edit wins and Conflicts shows both. Read when the item's effect starts: the next equip or use; gear already worn keeps its numbers until it is taken off and put on again. A key an edit added reads by its key; the whole map lists the configs the item carries in the game's data. A vanilla client shows its own tooltip. Since 0.2.0-dev.32.37 a mod attribute's bonus on the item is a key here too: named by the attribute's key (configs.<mod>:<name>, or with :base or :multiplier for those slots; resolved at load to the attribute's id) or by that id in hex (Attributes.Define: any of its four ids; Kiln.Blocks' ItemEntry.Bonus with EquipBonus.Of writes it by key). It is Kiln's own value, no game config (nothing is added to the item's data), and counts from 0, so relative edits stack; kiln.combat gives it to whoever has the item active (in hand, worn, the arrows or spell the weapon in hand takes), from the next step, while the game keeps the item in its equipment slots. A key no item carries and no game program declares counts from 0 the same way and gives nothing until a mod attribute has its id; a mod attribute's id that is also a game config's (the same 32-bit hash space: rare) is refused on every item, so neither changes. Kiln clients' tooltips show their server's. The raw tier: an edit names one key (`configs.0x<8 hex digits>`); Kiln proves its read, write and revert per game build, never what a key means. An absolute value of a key the entry lacks adds the config. |
| `overcharge` | float share 0..10 | now | number | 0.1.10 | mapped | now | A wand's Overcharge: each projectile hit deals up to this share more damage, rolled per hit (0.3: up to 30 % more; the game's wands have 0.1 to 0.3). The wand's projectile programs read it at every hit: the next shot takes an edit. Its tooltip row (Overcharge, in percent) follows, and an item without one gets it after its own rows. The melee swing program never reads it: on a sword it changes the tooltip only. Items without it read null; an absolute value adds it, a relative edit is refused there. A Kiln client shows the new row through the content sync; a vanilla client shows its own. |
| `drawTime` | float s 0..3600 | now | number | 0.1.10 | mapped | now | How long a bow takes to draw an arrow fully, in seconds (the game's bows: 0.6 to 1.0), before the player's own draw time modifier (the ranged skills). The same value as chargeTime (a staff's or a spell's charge): one config, the later edit wins and Conflicts shows both. The next draw takes an edit (one already drawing keeps its time). The tooltip row follows (Draw Speed, in ms); an item without the row gets one. Items without it read null; an absolute value adds it, a relative edit is refused there. A Kiln client predicts the new draw through the content sync; a vanilla client predicts its own (the server decides when the arrow leaves). |
| `chargeTime` | float s 0..3600 | now | number | 0.1.10 | mapped | now | How long a staff or a spell charges before it casts, in seconds (Fireball I: 2.5; a staff's own 0 leaves it to its spell: the cast takes the longer of the two), before the player's spell charge modifier (Quick Charge, charge time perks). The same value as drawTime (a bow's draw): one config, the later edit wins and Conflicts shows both. The next cast takes an edit. The tooltip row follows (Charge Time, in ms); an item without the row gets one. Items without it read null; an absolute value adds it, a relative edit is refused there. A Kiln client predicts the new charge through the content sync; a vanilla client predicts its own. |
| `fireTime` | float s 0..3600 | now | number | 0.1.10 | mapped | now | How long the release of a shot or a cast takes after the draw or the charge, in seconds (bows 0.5, wands 0.416, spells 1 to 1.5; a staff takes the longer of its own and its spell's). The next shot or cast takes an edit. No tooltip row shows it. Items without it read null; an absolute value adds it, a relative edit is refused there. |
| `parryPower` | float 0..10000 | now | number | 0.1.10 | mapped | now | How hard the item parries: the equipment program puts it into the wearer's parry proficiency while the item is in hand (shields 1.0; two-handed weapons, greatswords and daggers 0.7; one-handed weapons have none, the shield gives it). A parry takes this times a level-scaled power off the attacker's stun bar. Read when the item's effect starts: the next time it is taken into the hand. The tooltip row follows (Parry Power, a whole number: 0.7 shows 1); an item without the row gets one. Items without it read null; an absolute value adds it, a relative edit is refused there. |
| `attackSpeedShown` | float s 0..3600 | now | number | 0.1.10 | mapped | now | The Attack Speed row of the item's tooltip, in seconds (the game's weapons: 0.4 dual-wield, 0.6 one-handed and a shield, 0.775 two-handed and greatsword; wands 0.6). Display only: nothing in the game reads it (the row's config carries other rows on other items, so Kiln writes the row itself). The real speed is attackSpeed (or Kiln.ActionSpeed). An item without the row gets one after its own rows. Items without it read null; an absolute value adds it, a relative edit is refused there. A Kiln client shows it through the content sync; a vanilla client shows its own. |
| `attackSpeed` | float 0.5..10 | now | number | 0.1.10 | mapped | now | How fast every action that uses the item plays, as a factor (1: the game's speed; 1.25: 25 % faster; 0.8: slower): swings and combos, a bow's draw, shot and reload, a tool's use. Kiln's own value (no game member holds an item's speed), held by kiln.combat's action speed beside the mods' ActionSpeed.SetItem values (the two multiply, as do the player and weapon class factors, within 0.5 to 10 in all). The next action takes it, on the server or the host; joined Kiln clients follow through kiln.combat's own relay. Every item reads 1 until a value is set. The item's Attack Speed tooltip row, where it has one, shows its own seconds divided by the factor (unless attackSpeedShown sets the row). |
| `arrowSpeed` | float m/s 0..1000 | now | number | 0.1.10 | mapped | now | A bow's arrow speed, in metres per second (the game's bows: 75 to 100): the same value as launch.speed (one member, the later edit wins and Conflicts shows both), named for bows. The next shot takes it. The bow's Arrow Speed row follows (the share above 75 m/s, in percent: 90 m/s shows 20 %); an item without the row gets one when the edit names arrowSpeed (an edit of launch.speed only follows a row the item has). A Kiln client shows it through the content sync; a vanilla client shows its own row and predicts its own arrows. |
| `gem.damage` | float 0..100000 | now | number | 0.1.3 | mapped | now | The damage the gem's effect deals (its cut, fire, shock or other damage, per hit or per tick), at the gem's first level. A whole number on this game build: a fraction is refused. Gems without one read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `gem.debuffDuration` | time s 0..3600 | now | number | 0.1.3 | mapped | now | How long the debuff the gem applies lasts (a bleed, a burn, a slow), in seconds, at the gem's first level. Gems whose debuff has no time of their own read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `gem.debuffDamageMod` | float 0..100 | now | number | 0.1.4 | mapped | now | The damage modifier the gem's debuff hits with (the bleed's, the burn's: a factor of its damage). It replaces the debuff's own amount (buffs.magnitude) whenever the gem applies it. Gems without one read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `buff.duration` | time s 0..86400 | now | number | 0.1.3 | mapped | now | How long the buff the item gives lasts, in seconds (a food's status after it is eaten; the world's food duration setting still applies on top). Read at each use: the next one takes it; a buff already running keeps its end. Items without a time of their own read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.health` | float -100000..100000 | now | number | 0.1.3 | mapped | now | What the item adds to its user's maximum health, in points: a food's buff while it lasts, a ring or a piece of armour while it is worn. A whole number on this game build: a fraction is refused. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.stamina` | float -100000..100000 | now | number | 0.1.3 | mapped | now | What the item adds to its user's maximum stamina, in points: a food's buff while it lasts, a ring or a piece of armour while it is worn. A whole number on this game build: a fraction is refused. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.mana` | float -100000..100000 | now | number | 0.1.3 | mapped | now | What the item adds to its user's maximum mana, in points: a food's buff while it lasts, a ring or a piece of armour while it is worn. A whole number on this game build: a fraction is refused. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.healthRegen` | float -100000..100000 | now | number | 0.1.3 | mapped | now | What the item adds to its user's health regeneration, in points: a food's buff while it lasts, a ring or a piece of armour while it is worn. A whole number on this game build: a fraction is refused. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.staminaRegen` | float -100000..100000 | now | number | 0.1.3 | mapped | now | What the item adds to its user's stamina regeneration, in points: a food's buff while it lasts, a ring or a piece of armour while it is worn. Whole numbers on this game build (a fraction is refused there), but for one boot armour that keeps it as a fraction. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.manaRegen` | float -100000..100000 | now | number | 0.1.3 | mapped | now | What the item adds to its user's mana regeneration, in points: a food's buff while it lasts, a ring or a piece of armour while it is worn. A whole number on this game build: a fraction is refused. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.meleeDamage` | float -10..10 | now | number | 0.1.3 | mapped | now | What the item adds to its user's melee damage, as a share (0.05 is 5%): a food's buff while it lasts, a ring or a piece of armour while it is worn. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.rangedDamage` | float -10..10 | now | number | 0.1.3 | mapped | now | What the item adds to its user's ranged damage, as a share (0.05 is 5%): a food's buff while it lasts, a ring or a piece of armour while it is worn. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.magicDamage` | float -10..10 | now | number | 0.1.3 | mapped | now | What the item adds to its user's magic damage, as a share (0.05 is 5%): a food's buff while it lasts, a ring or a piece of armour while it is worn. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.movement` | float -1..10 | now | number | 0.1.4 | mapped | now | What the item adds to its user's movement speed, as a share (below 0: a slow; the bad butter's -0.9, a gem's -0.3). It replaces the amount of the buff the item applies (buffs.magnitude) whenever this item applies it. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.attribute` | float -100000..100000 | now | number | 0.1.4 | mapped | now | What the item adds to the attribute the item names (an attribute flask's amount, some armour's share): the item's own amount, which replaces that of the buff it applies (buffs.magnitude). Its unit is the attribute's (points, a share, seconds). Whole numbers on the items that keep it whole (a fraction is refused there). Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `bonus.shroudTime` | int s -86400..86400 | now | number | 0.1.11 | mapped | now | The Time in the Shroud the item gives or takes from its wearer, in seconds (a fog armour piece +30, a ring +60), through the game's equipment program while the item is worn. The Shroud Beam and Shroud Meteor spells carry -240 with its tooltip row, but a game spell item names no equipment impact, so no program applies it to the player (lab, server 27235125); a Kiln spell with a bonus names one (SpellBlock.Bonus), and then its value applies while the spell is selected. 0 removes it and its row. Since items 0.1.11. Items without it read null; an absolute value adds it to such an item with its tooltip row, a relative edit is refused there. |
| `bonus.fellDamage` | float -10..10 | now | number | 0.1.5 | mapped | now | What the item adds to its user's damage against the Fell (the shroud's fogger enemies), as a share (0.1 is 10%): the Fog Elixir's buff (its 0.1 on this build) while it lasts. A food's or a ring's damage against the Fell is another config, not this field. Read when the buff starts (the next use). Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `restore.health` | float 0..100000 | now | number | 0.1.3 | mapped | now | The health a use of the item gives (a health potion's heal). Most potions keep it as whole points (a fraction is refused there). The game's unused heal-over-time potions hold it twice, a whole number and a fraction: Kiln's field is the last of the two, the one a program of the variable's type reads (the whole number on four of them, the fraction on T1 and T4). Read at each use. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `restore.mana` | float 0..100000 | now | number | 0.1.3 | mapped | now | The mana a use of the item gives (a mana potion's). A whole number on this game build: a fraction is refused. Read at each use. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `restore.healthShare` | float 0..1 | now | number | 0.1.4 | mapped | now | The share of its user's maximum health a use of the item heals (a bandage's: 0.04 to 0.08). It replaces the amount of the buff the item applies (buffs.magnitude). Read at each use. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `restore.manaGain` | float 0..100000 | now | number | 0.1.4 | mapped | now | The mana a use gains as it goes: a mana-over-time potion's at each tick, a mana leech beam spell's at each hit. It replaces the amount of the buff the item applies (buffs.magnitude). The spells keep it as whole numbers (a fraction is refused there). Read at each use. Items without it read null; an absolute value adds it to such an item (since items 0.1.10; its tooltip row comes with it where the game has one), and a relative edit is refused there (it has no number to change). |
| `category` | enum (customization, equipment, weapons, tools, instrument, fishingRod, buildTools, consumables, ammunition, materials, blueprints, currency, collectibles, animalFood, petFood, weaponGem, colorPalette) | now | read-only | 0.1.6 | mapped | serverOnly | The item's category: where the inventory sorts it and what kind of item the game treats it as. |
| `equipSlot` | enum (none, meleeWeapon, tool, buildTool, midRangeWeapon, rangeWeapon, arrow, spell, fishingBait, terrainMaterial, wallMaterial, roofMaterial, overgrowthMaterial, head, chest, hands, legs, feet, shield, bodyHead, bodyHair, bodyEyebrows, bodyBeard, bodyNeck, bodyCollar, bodyChest, bodyWaist, bodyCrotch, bodyUpperArms, bodyLowerArms, bodyHands, bodyUpperLegs, bodyLowerLegs, bodyFeet, hookShot, glider, consumable, ring, backpack) | now | read-only | 0.1.6 | mapped | serverOnly | The equipment slot the item goes in (none: an item no slot takes): a weapon, a tool, an armour piece, a ring, a body part of the character, a building material. |
| `placedTemplate` | ref templates, optional | now | set | 0.1.6 | mapped | now | What the item places or launches: the template of a placed prop, a station, a projectile or a thrown bomb; absent for an item that places nothing. Writable since items 0.1.11: a spell, an arrow or a thrown item then launches another template, a game one or a mod's own (an impacts or creatures entry the mod added, a template a block or kiln.gamedata made). Read at each use (a cast's or a shot's spawn, a placement): the next one takes it. A cast whose spawn names a template of its own ignores the item's (as for launch.speed). An id that is no template in this world is refused; null clears it (the item then places or launches nothing of its own). |
| `ability` | ref abilities, optional | now | set | 0.1.11 | mapped | now | The ability the item plays when it is used: the timed sequence of its first use entry (a spell's cast, a weapon's first attack, a food's eating; a wand's first entry is its plain attack). Since items 0.1.11. Another ability, the game's or a mod's own (an abilities entry the mod added: a cast with other timing, releases or costs), makes the item play that one, so a spell item can cast a cloned sequence. Read at each use: the next one takes it. An id that is no ability in this world is refused. Null on an item that plays nothing; an edit of such an item is refused (it has no use entry to point elsewhere). |
| `debuff` | ref buffs, optional | now | set | 0.1.11 | mapped | now | The status (a buffs id) the hits made with the item apply, for the game's hit programs that read it as their BuffType: the explosion of Fireball, Ice Bolt, Acid Cone and Shroud Meteor and the projectiles of Fire Bolt, the totems and the wisps (a projectile's explosion takes its spell item's configs too). The game's spells keep their status on the hit template, not the item: the item's value replaces the template's at each hit. Programs that read their status from another config (the zones of Blizzard, Fire Pillar and Root, Ice Bolt's slowing ground, Ice Bolt I's own projectile) do not read it, and a Kiln block's program applies the statuses its effects name. Since items 0.1.11. Items without one read null; an absolute value adds it to such an item. A game buff, which the game knows by its 32-bit id alone, is written as a reference the game hashes to that id (since 0.2.0-dev.32.37). An id that is no buff in this world is refused. |
| `debuffDuration` | time s 0..86400 | now | number | 0.1.11 | mapped | now | How long the status a hit made with the item applies lasts, in seconds, for the programs that read it as their DebuffDuration with debuff: the explosion of Fireball, Ice Bolt, Acid Cone and Shroud Meteor (its own time otherwise: 12 s). Fire Bolt's, the totems' and the wisps' projectiles take their time from another config. The zones of Blizzard, Fire Pillar and Root, Ice Bolt's slowing ground and Ice Bolt I's own projectile read this config as the time of their own status, which debuff does not replace, so it sets how long that status lasts (from the game's code: not yet seen in a lab). Since items 0.1.11. Items without one read null; an absolute value adds it to such an item, a relative edit is refused there. |
| `visualTemplate` | ref templates, optional | now | read-only | 0.1.6 | mapped | serverOnly | The template the item is drawn with while equipped: the one a holster shows on the back or the belt; absent for an item without one. |
| `glider.acceleration` | float m/s -1000..1000 | now | number | 0.1.8 | mapped | now | The speed the glider adds along its nose at each 1/60 s of a glide, in metres per second (negative: a push backwards). Against the drag it sets the glide's speed: about 11 m/s for the first glider, 20 m/s for the last. |
| `glider.dragForward` | float 0..1000 | now | number | 0.1.8 | mapped | now | The drag along the glider's nose: each step takes the share speed x drag x time of that part of the speed away (0: none, so the speed grows while the glide lasts). Never negative: a negative drag would make the speed grow without end. |
| `glider.dragSideways` | float 0..1000 | now | number | 0.1.8 | mapped | now | The drag sideways (the same rule as dragForward), what keeps a glider from sliding sideways. |
| `glider.dragVertical` | float 0..1000 | now | number | 0.1.8 | mapped | now | The drag up and down (the same rule as dragForward), what slows the sink under gravity: a higher drag sinks more slowly. |
| `glider.yawSpeed` | float deg/s -3600..3600 | now | number | 0.1.8 | mapped | now | How fast the glider turns left and right at full input, in degrees per second. |
| `glider.pitchSpeed` | float deg/s -3600..3600 | now | number | 0.1.8 | mapped | now | How fast the glider's nose moves up and down at full input, in degrees per second (the game keeps the nose 5 to 80 degrees down; 0: the nose never moves). |
| `glider.rollSpeed` | float deg/s -3600..3600 | now | number | 0.1.8 | mapped | now | How fast the glider banks into a turn, in degrees per second. |
| `altarSlot` | bool | now | set | 0.1.8 | mapped | now | Whether placing the item takes one of the base's altar slots: true on the Flame Altars, so the game's altar limit counts them (limits.maxAltars, balance.altarsPerFlameLevel). Read at each placement: the next placement takes an edit; altars already placed stay. |
| `placedMaterial` | ref materials, optional | now | read-only | 0.1.8 | mapped | serverOnly | The building material a block item places (a wall, floor or roof block); absent for an item that places no building material. |
| `placedTerrain` | ref terrainMaterials, optional | now | read-only | 0.1.8 | mapped | serverOnly | The terrain material a terrain item places (soil, stone, sand); absent for an item that places no terrain material. |
| `ammunition` | enum (none, arrow, spell, fishingBait) | now | read-only | 0.1.9 | mapped | serverOnly | The kind of ammunition the item is (an arrow, a spell, a bait) or, for a weapon or a rod, the kind it shoots (a bow: arrow, a staff: spell); none for every other item. Select by it with a where: {"ammunition": "spell"}. |
| `itemClass` | enum (none, warrior, mage, ranger) | now | set | 1.0.0 | mapped | now | The class the item is for. The game uses it for item lists and what the screen shows of an item, and nothing on the server was found that reads it: a change gives nobody a bonus and stops nobody from using the item. none: the game names no class, which is so for its gliders, vanity pieces, weapons and a few armour sets, so a list of items is the way to tell those apart. Mods read it with Items.ClassOf. Not a skill's class numbers. |
| `fishingRod.shoeWeightFactor` | float 0..1000 | now | number | 1.0.0 | mapped | serverOnly | Multiplier on boot/shoe catch chance when fishing with this rod (0 disables shoe weight scaling; 1 = normal). |
| `fishingRod.trashWeightFactor` | float 0..1000 | now | number | 1.0.0 | mapped | serverOnly | Multiplier on trash/treasure catch chance when fishing with this rod (1 = normal). |
| `fishingBait.boosts` | list of entries, at most 512 | restart | list | 1.0.0 | mapped | serverOnly | Fish weight multipliers applied when casting with this bait (supports adding, removing and replacing entries at GameStart). |
| `fishingBait.boosts[].item` | ref items | restart | set | 1.0.0 | mapped | serverOnly | The fish item boosted by this bait. |
| `fishingBait.boosts[].weightFactor` | float 0..1000 | restart | number | 1.0.0 | mapped | serverOnly | Weight multiplier applied to that fish while using this bait. |

## Traits

Selectors ask for these with `has` / `hasNot`.

| Trait | Means |
|---|---|
| `weapon` | deals damage (hasDamage) |
| `armor` | gives armour (hasArmor) |
| `stackable` | maxStack above 1 |

## Entries

- Add (stage add, id `<your mod id>:<name>`): yes.
- Add requires GameStart and an explicit present Kiln `like` id; clone chains end at a game entry. Kiln retains the stable identity and pins the structural base install-wide. Use a new id for an incompatible base.
- Shown texts (since 0.2.0-dev.32.37): an add takes `name` and `description`, a text in every language or per language (`{"en": ..., "de": ...}`); without them the entry shows its like entry's. An alter or final edit with `select` and no field changes them on entries a mod added. [Names and descriptions](README.md#names-and-descriptions-of-added-entries).
- Remove (hidden): GameStart only. Retains records and usable saved copies in inventory, equipment and containers; hides random loot and dependent recipes, and disables direct-drop slots without resizing. Whole removal is refused for unproven drop/recipe dependencies, missing group metadata or a group with no surviving spawnable stack. Removal wins later registry chance/weight conflicts.
- Raw game paths in edits (the Advanced tier): allowed (written at game start; changes take effect after a restart, from GameStart only).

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
