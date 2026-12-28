# The mod API: content, creatures, abilities and assets

Part of the mod API guides ([api.md](api.md) is the index). Here: content registries and game data, creatures, abilities
(spells, buffs, Impact natives) and assets. Signatures are the common ones; the XML docs and the generated API reference
([docs-map.md](docs-map.md)) have the rest.

## Content and game data
Where a registry has the field, edit it by Kiln id from `Mod.OnRegistry` (the Stable tier; guide: [api-registry.md](api-registry.md)):
`Registries.For(context).Alter(stage => stage.Items["game:material_t1_wood_logs"].MaxStack = 2000)`. The `Content.*` path form below
names the game's own fields and is the Advanced tier: it works while the game's names hold, and KILN124 (info) names the registry
field that covers a constant path. Use it for what no registry field covers yet, and for new items and recipes.
```csharp
Content.OnReady(_ =>                              // after the packs, at every world load and pack reload
{
    Content.Items.Get("Material_T1_Wood_Logs")!.MaxStack = 2000;     // Advanced tier: a registry field covers it (items.maxStack)
    Content.Recipes.Get("Tool_basic_FishingRod_T0_PK")!.CraftingDuration = TimeSpan.FromSeconds(5);
    var r = Content.Apply("""{ "items": { "Material_*": { "maxStackSize": { "mul": 2 } } } }""");
});
Content.Items.Register(new ItemDefinition { Guid = ..., Name = "MyMod_FrostEdge", BaseOn = "Weapon_T1_1H_SwordEpic_01",
    DisplayName = "Frost Edge", Fields = new() { ["damageSetup.dmgMod"] = 1.5, ["rarity"] = "Rare" } });   // in OnLoad
Content.Recipes.Register(new RecipeDefinition { Guid = ..., Name = "MyMod_FrostEdge_Recipe", Station = "hand",
    Inputs = [("Material_T1_Twigs", 2)], Outputs = [("MyMod_FrostEdge", 1)] });
```
dev.33.19+ **menu order:** new recipes in one of the game's crafting lists show after the game's own in registration
order (the order of `Content.Recipes.Register` calls, mods in load order, and of a data pack's `recipes.add` list), a
station's own menu too; register them in the order players should see them (kiln#356). `docs/kiln/services/content.md`.
dev.30+ **gear:** an item type's damage, armour, levels and the rarity new copies get are `Content.Gear(item)` and the pack's
`gear` section, not raw `Fields` paths ([api-gear.md](api-gear.md#gear-values-of-a-type-contentgear-and-the-gear-section-dev30));
the rarity of an item that already exists is `Items.SetRarity` ([api-gear.md](api-gear.md)). On a new item with an item
entity, `rarity` and `itemLevelRange.minLevel` are what it is, and a copy has rarity + 1 perk slots: fill them
(`Content.Items.Get(item).SetPerks(...)`) or the item comes out one rarity lower. `docs/kiln/services/content.md` "Rarity,
level and perks of new gear".
dev.30.3+ **a recipe's tank water:** `RecipeDefinition.Water` (new recipes) and `entry.CraftingWater` (game recipes) are
`waterCharges`, charges per craft (1 charge = 64 water units), 0..1023: the six tank stations (Seedbed, Oven, Cooking
Station, Laboratory, Coffee Brewer, Beehive) take it from their own tank, crafting menus (hand, Workbench, Kitchen, NPCs)
from the player and the base's wells and barrels. Not the old "Water" canteen item. Replaces `Fields["waterCharges"]` (`Water` sends a pack's `"water"`; never both).
**Kiln registries (preferred over raw `Content` paths for data edits; the full guide is
[api-registry.md](api-registry.md)):** `Mod.OnRegistry` +
`Kiln.Registry.Registries.For(context)`: one typed property per registry (`Items`, `Recipes`, `Loot`, `Drops`, `Balance`, and since
0.2.0-dev.32 `Creatures`, `Arsenals`, `Perks`, `Skills`, `Buffs`, `Abilities`, `World`, `Limits`, `LootRules`, `RandomLoot`, and
more; the list is in [api-registry.md](api-registry.md)). `LootRules` is `game:loot`: `RarityWeights.Common..Legendary`, the
world-wide rarity weights; `RandomLoot` is every random loot table: `Level`, `LevelOffset`, `LevelOffsetRange`,
`Rarity.<rarity>.Mode/Weight`; `game:labels_*` enemies and generic containers, `game:world_*` chests placed in the world. Edits read below the mod's own layers; for settings- or
state-driven edits declare `[RegistryEntryPoints(RegistryEntryPoint.WorldLoad)]` and call
`Registries.Reauthor()` when an input changes, never from inside `OnRegistry` (the pass runs
again, replacing its layers, never stacking; its layers are then the newest, over other mods' WorldLoad edits; the
re-authored pass runs on a worker thread and lands in one turn, so read settings and game state before asking and never call
tick-thread APIs in it; requests while one runs coalesce into one more pass). One call
takes at most `RegistrySchema.EditsPerCall[registry]` edits of a registry (randomLoot 16,384, the others 4,096); a call over
it is refused whole (kiln.log, registry.json), never thrown. World table ids name the table's first chest, not its index.
Check `Capabilities.Is("registry.<registry>.<field>")` per field. Page `docs/kiln/modding/registries/README.md`;
worked mod: Loot Rarity Leveler (Kiln).
Registries: `Content.Items`, `Recipes`, `Loot`, `Drops`; game data: `Content.Templates`, `Arsenals`, `Sequences`,
`Buffs`, `Perks`, `Skills`. `entry.Get(path)`, `Original(path)`, `Set(path, value)`, `Reset(path)`.
`Content.Dump()` writes every registry with its fields to `kiln/data/content/dump.json`: look names and paths up
there instead of guessing. `Content.Status()`, `Content.PackReport()`.
dev.29.18+ **the game's own texts:** on a game client, `Content.Text(locaTag)` (a string tag, a GUID or a loca id)
gives the text the game shows now, in the player's language; `Content.TextAvailable`, `Content.TextLanguage`.
Main thread of the game client only; null on a dedicated server (there `Texts.Get` stays, English, from a catalog).
`Content.TooltipValues(itemId)` gives an item type's tooltip rows (`TooltipValue`: `Label`, `Value`, `Display`), and
`GameDataEntry.TooltipValues` does the same for a perk, a buff or a skill node. Not yet checked in a real game. Page
`docs/kiln/services/content.md` "The game's own texts".
dev.32.12+ **category and rarity labels:** `Content.CategoryLabel(ItemCategory, language = null)` and
`Content.RarityLabel(ItemRarity, language = null)` give the game's own word ("Consumables", "Legendär") as a `GameLabel`
(`DisplayName` never empty, `DisplayNameSource`, `LocaId`, `Language`, `Reason`). Any thread, never waits: until the
game's UI configuration and texts are read, on a dedicated server, and for a category the game's UI has no word for
(Instrument, FishingRod, AnimalFood, WeaponGem, ColorPalette) it is Kiln's English word with `Derived` and the reason.
Row `content.item_labels`. Item fields a search reads (perks, buff amounts, ammunition, placed template) are typed
`items` registry fields; never read `ItemInfo` by offset. Page `docs/kiln/services/content.md` "Category and rarity
labels".
dev.32.37+ (mod API 0.2.56) **item groups:** `ItemInfo.Group` / `Content.ItemGroup(ItemInfo, language = null)` give the
heading the game's crafting menus put over an item ("Blocks — Luminescent", "Essentials — Unassorted") as an `ItemGroup`
(`Tab` and `Set` `GameLabel`s, `DisplayName` "Tab — Set" never null, `Place` a `CraftingGroupRef` usable as
`RecipeDefinition.MenuGroup`, `Reason`). `Content.ItemGroups(ItemId, language = null)` lists every menu place (an item can
be in several workshops' menus; `ItemGroup` is the first in the game's configuration order, the player's own menu first).
An item no menu lists, a dedicated server (no menus there) or a read in progress gives Kiln's fallback: `Place` null, the
category word over "Unassorted", and the reason. Mods' `MenuGroup` recipes count; a mod recipe without one counts where
kiln.content puts it (its base recipe's subcategory, else its cloned item's). Any thread, never waits. Row
`content.item_labels`. Page `docs/kiln/services/content.md` "Item groups".
dev.29+ **buff clones:** room for 4,096 for all mods together (1,024 before); `Content.Buffs.GetBudget()` says what is
left. `Content.Buffs.Define(clone, new DefinitionRegistrationOptions(...))` answers Registered, AcceptedNextStart or
Refused with a reason instead of throwing; `GetRegistration(id)` reads it later. Define many buffs in a data pack or
before the world loads.
dev.33.38+: a player holds 128 effects instead of 16 (debuffs stay 16; a saved character still keeps at most 16 good,
16 bad and 4 meals). `Content.Buffs.GetSlotBudget(player)` says what holds the room (capabilities
`gamedata.buff_slot_budget`, `gamedata.expanded_buff_slots`); the admin's `"expandedRoom": false` in
`kiln/config/content.json` keeps the game's 16. To change one piece of gear (33.7+, server tick,
`copy` is an `ItemInstanceRef`), use `Items.SetItemConfig` or the helper for buff duration:
```csharp
var change = await Items.SetBuffDuration(copy, 120);
if (!change.Ok) Log.Warn($"duration: {change.Reason}");
```
dev.21+: `Overrides.Claim`/`Release`/`RestoreAll` from a thread where no mod's code runs (`Task.Run`, a timer) throw
`InvalidOperationException`; post to the tick thread with `Context.Scheduler.Post`. A `ReflectedResources` handle got in
`OnLoad` stays your claim from any thread. `Assets.Reflect(key)` returns `null` on a build without kiln.types.

## Creatures
`Creatures.Template(name)`, `Creatures.Of(entity)` → `CreatureRef` (`Level`, `Faction`, `Scale`, `Resistance[kind]`,
`SpeedFactor`, `DamageFactor`, `XpFactor`, `Loot`, `Features`, `Ai.Set(path, v)`, `VisibilityRange`,
`VisibilityRangeInfo` (since 1.0, read-only), `Reset()`), `Command.Guard /
Attack / Stay / MoveTo / Heal`. Variants: `CreatureVariants.Register(new CreatureVariant { Id, Base, Level, ... })`,
`await Creatures.Spawn(variantOrTemplate, pos)`, `CreatureVariants.AddSpawnRule(...)`. Setters are layers of your mod.
dev.26+: `Arsenals.RulesState` (`ArsenalRulesStatus`) replaces the obsolete `Arsenals.Status` (`RulesStatus`).
Since 1.0: `gamedata.template_flags` mirrors template `farCulling` and `omitTransformReplication` edits into live
`TemplateInfo` automatically; for per-template distances beyond 200 m, set `creatures.visibilityRange` or
`CreatureBlock.VisibilityRange` (`docs/kiln/services/world.md`).

## Abilities
`Abilities.Register(new AbilityDefinition { Id = "mymod:name", DefaultKey = "G", ChatCommand, Cost, Cooldown,
CastTime, Targeting, OnCast = async cast => { await cast.Impact(template, pos, configs); } })`,
`Abilities.Cast(actor, id)`, `ImpactStartingEvent` (change configs or cancel before a game impact runs; narrow with
`Abilities.HoldPrograms(ids)`; 1.0: `Abilities.HeldPrograms` reads the union back, empty = no filter), `await Abilities.RunImpact(...)`, `Abilities.PlaySequence(actor, guid)`,
`await Abilities.ApplyBuff(target, buffGuid, duration, caster)`, `Abilities.Attributes.Get/Add`,
`Abilities.Natives.Register(name, argc, call => ...)` for Impact programs.
dev.33.3+: `Abilities.TryPlaySequence(actor, guid, options)` answers why nothing started (`SequencePlayResult`);
`Abilities.HarvestSequenceOf(item)` (33.2+) is a tool's harvest swing (only the animation). A grant ends when a
player leaves, but the effect can return if its type is saved (`Abilities.IsBuffSaved(id)`). Check what is still active
before granting it again. For a clone, set `isSaved: true` explicitly (33.39+, [example](data-packs.md#a-buff-of-your-own-that-is-saved-dev3339)).
Saved clones still need a check with a real player's character.
dev.27+: `await Abilities.RemoveBuff(target, buffGuid | GameBuffs.Ids.X)` → `BuffRemoveResult` (the game's own removeBuff;
`Ok` false with a reason when the entity did not have it), then `BuffRemovedEvent`. `Abilities.BuffsOf(entity)` →
`EntityBuff` (`Id`, `Slot`, `Remaining`, `Level`); the game keeps buffs on the server, so a joined client gets an empty
list. Capabilities `abilities.buffs` (pending while no server world runs), `abilities.buff_list`.
dev.32.37+ (buffs, docs/kiln/services/abilities.md "Buffs: ids, events, cleanse and immunity"): `BuffId` names a buff
three ways (implicit from a `uint` id / `GameBuffs.Ids.X` and from a GUID, implicit to `uint`, so every `uint` buff API takes
it; `BuffId.Parse("game:buff_5ac4f364" | "0x5ac4f364")`; never-null `DisplayName`; `switch (id.Value)` for `GameBuffs.Ids` cases); `EntityBuff.Buff`/`IsIn(BuffSlots)`,
`PlayerBuff.Buff`/`IsIn`. Immunity in one line: `Abilities.GrantImmunity(player.Entity, GameBuffs.Ids.Hemotoxin_5ac4f364)`
or `GrantImmunityForAll(id)` -> `BuffImmunity` (Dispose; ends with the mod, the target, the world): the game's applyBuff
refuses it (Before attachment on `0x91f30b26`), and a buff that comes another way (food, potion, a timed follow-up, ground,
weather: applyBuffCore directly) or was there is taken off through the game's removeBuff a step later (seen gained, then ended); `IsImmune`, `ImmunitiesInForce`. Cleanse: `await Abilities.RemoveBuffs(target,
BuffSlots.Debuff)` -> one `BuffRemoveResult` per buff. Events from any source: `BuffGainedEvent` (Target, Buff, Slot,
Remaining, Level, BuffEntity) and `BuffEndedEvent` (Reason Expired / Removed / TargetGone, Mod), players always, other
entities with `Abilities.WatchBuffs(entity)`; a per-step slot diff, no allocation on a quiet step. Change a debuff instead:
the `buffs` registry (`Duration`, `Stacking`, `Magnitude`: Shroud Fatigue `game:buff_51098401` is -240 s; Hemotoxin
`game:buff_5ac4f364` has no amount, 99 h, keep).
Buff tags (dev.32.37): `BuffTag` (`Poison`, `Fire`, `Frost`, `Slow`, `Bleed`, `Shroud`, `Stun`, `Wet`, or `new BuffTag("mine")`;
never-null `DisplayName`), `BuffTags.Of(buff)`/`Has`/`Tagged`/`Known`/`Add(buff, tag)`, `EntityBuff.Tags`/`Has(tag)`. Kiln's
table comes from the game's data (tools/bufftags: attributes a buff lowers, the name a family shares; buff records carry no
damage type); a buff it misses gets its game name's tags. Cleanse by kind: `await Abilities.RemoveBuffsTagged(target,
BuffTag.Poison)` (debuff slots by default). The next N hits of a buff's holder: `Abilities.OnHitDealtWhile(buff, h => ...,
new HitDealtOptions { Hits = 3, Attacks = AttackCategories.Melee, Consume = true })` -> `BuffHitDealt` (Holder, Target, Hit,
Count, Last); game hits and Kiln spells' delivery hits only (not `Combat.Damage`, not blocks' triggered effects, statuses or
abilities; `CountKilnHits = true` for those too), per
application, one per creature hit (a weak spot's two damage events are one hit: `EntityDamagedEvent.RootTarget`). Heals
received while a buff is on: `Abilities.AddHealingReceivedWhile(buff, 0.25)`; per entity `Combat.AddHealingReceived(entity,
share)`, `Combat.HealingReceivedOf(entity)` (not regeneration); Kiln's mod attribute `Attributes.HealingReceived`
(`kiln:healing-received`, granted by `Stat.HealingReceived` in statuses, perks, talents, affixes). Page:
docs/kiln/services/abilities.md "Buff tags".
dev.32.17+: `Harvesting.Hit(entity, player)` → `HarvestResult` (`Status`: Ok, NotHarvestable, NotLoaded, WrongSide,
Unavailable, NotAPlayer; `Target`, `Planted`, `Resource`): one harvesting hit on a plant, bush, tree, rock or ore vein (or a
planted crop's current stage, found by Kiln) credited to a player, with the game's own drops; `Harvesting.TargetOf(entity)`
says what a hit would land on without hitting. Server, tick thread; capability `abilities.harvest`. Hand-gathered crops (E)
use `Gameplay.Inject.Loot`; `Combat.Damage` does not harvest (a node has no health before its first hit). 33.31+:
`Harvesting.HitWith` can credit a creature or nobody. On a server tick, hit a tree without giving drops
(`tree` and `creature` are entity IDs). Success means the game got the hit. Check the tree again on a later tick.
```csharp
var hit = Harvesting.HitWith(tree, new HarvestHit { By = creature, Drops = HarvestDrops.None });
if (!hit.Ok) Log.Warn($"harvest refused: {hit.Reason}");
```
dev.26+ (not seen by a player): a mod's own **player animation states** come from `assets/player-states.json`
(`{"format": 1, "states": {"my-slash": {"clip": "my_slash", "like": "Attack_Sword_Shield_01"}}}`), merged into the
player's graph at boot, never hot-reloaded; the mod needs `"side": "both"`, `"clients": "mod"` and its cook on the server.
Sequences enter them: a weapon's `Moves` or a cast's `Animation` names them ([blocks.md](blocks.md)).
Read player states on any thread with `Kiln.PlayerAnim`'s `PlayerAnimStates`: `Available`, `Graph`, `GraphHash`, `Find(mod, name)`, `FindGameStates(name)`,
`All`, `GuidOf(mod, name)`, `IdOf(guid)`. dev.33.22+: `PlayerAnimStates.Define` adds a state from your mod's `OnBoot`
(`Pending` until the graph is merged, `Refused` with a reason); `DefinePose` (33+) or `DefinePlayerPose` (33.28+) with
`RequestPose` play a full-body pose; `ActorAnimations` holds a sequence, locomotion or graph number on a creature or
villager. The player graph's key cannot be overridden (`Assets.Override`/`Register` throw). Page:
`docs/kiln/modding/animations.md` "Player states".
```csharp
public override void OnBoot(BootContext boot)   // manifest: "boot": true, "side": "both", "clients": "mod"
{
    // The anim.player_states row is decided only after the merge.
    try
    {
        var lunge = PlayerAnimStates.Define(new("lunge", "lunge", "SM_Main/Parry_FullBody") { BlendIn = 0.25f });
        if (lunge.Status == PlayerAnimStateStatus.Refused) Log.Warn($"lunge: {lunge.Reason}");
    }
    catch (KilnUnavailableException e) { Log.Warn(e.Message); }
}
```
Server actor sequences: `ActorAnimations.DefineSequence(boot, name, state, duration)` in OnBoot, `ActorAnimations.Play(actor, name)` on
the server tick; since 1.0 `ActorAnimations.FindSequence(mod, name)` → `ActorSequenceInfo` (`State`, `Duration` as declared;
`Served` true/false with `Reason` on the server tick, null elsewhere; null record: not declared). Page `docs/kiln/services/playeranim.md`.
A Kiln impact has no used item: give it its own `Damage1` config or it hits for 0.
dev.32.37+: **explosions at a position.** `await Explosions.Explode(pos, new ExplosionSpec { Radius, Damage, Owner, Targets,
HitsOwner, PushBack, Reaction, NoiseRange, Debuff, DebuffDuration, Look, ExactRadius, Terrain })` → `ExplosionResult`
(`Exploded`, `Path`, `Entity`, `Carrier`, `HitRadius`, `DisplayName`, `Terrain`, `Refusal`, `Reason`). By default the
game's own `Explosion_*` of the `ExplosionLook` (Tnt, Barrel, BombCrate, Fireball, IceBolt, Meteor, Mine, None) closest in
size does the hits within its own radius (`Explosions.CarrierFor(look, r)`); `ExactRadius` (or `HitsOwner`, `Look = None`)
hits exactly `Radius` with Kiln's program and the look only shows. `Damage` is always written (default 150 explosion + 40
fire), in points, not factors; no falloff, no line of sight. `Terrain = new TerrainBlast(r, TerrainStrength.Tnt)` digs a crater (zones over the
sphere, `Build.Load` first, `Keep`; an all-0 strength is an `ArgumentException`). Radius ≤ `Explosions.MaxRadius` (8; 16 with `AllowLargeRadius`); per mod and step 16
explosions and 8 craters start, the rest wait (256, then `TerrainRefusal.Budget`). Vanilla clients see it. Server, tick
thread. Page `docs/kiln/services/abilities.md` "Explosions"; the ground alone: `Terrain.Damage` ([gameplay.md](gameplay.md#terrain-overlays-kilnterrain-dev28)).

**Impact natives in the same step (dev.29+; server only; not confirmed in a real game).** `Abilities.Natives.RegisterSync(name, argc, handler)`
answers inside the program's call (the older `Register` suspends the program for one step). `Abilities.Natives.Attach(program, native,
stage, handler)` runs Before, Instead or After one vanilla native's calls in one program, without cloning it. Put
`[ImpactNative]` on a static method with typed parameters and the build makes the registration, the typed
`impact/natives.json` entry and a `Natives.<Name>` reference (KILN170 to KILN174 for shapes it cannot make; needs
`Abilities` in `KilnServices`). `EffectBlock.Run` (JSON `"run"`) names such a native: the effect's program calls it
first, with parameters bound by name (`self`, `target`, `attacker`, `caster`, `position`, `attackMod`, `damage`), so an
extra hit can change its own `attackMod` (KL340 for a parameter that binds to nothing). Inside a native,
`NativeContext.TryRead<T>` / `TryWrite<T>` reach components the program declares, on any entity; `NativeContext.Post`
defers to the tick. No limit per mod (dev.32.37+: Kiln natives take no key of the game's 128-key registry; Kiln routes
programs' calls through `kiln.Route<argc>`, 3936 natives for all mods, 21 argument counts; `Abilities.Natives.Usage`).
Before dev.32.37 all mods shared 21 keys. Handlers must not block. Sample `FrostMark`; page
`docs/kiln/modding/impact.md`; test kit `kiln.ImpactNatives`.

**Impact instances (dev.32.37+; server world, tick thread; kiln#116).** `Abilities.Impacts.Pool` (`ImpactPool`: `Live`,
`UsedBytes`, `CapacityBytes`, `UsedPercent`), `Live()` / `Live(guid)` / `Orphaned()` / `Get(id)` → `ImpactInstanceInfo`
(`Program`, `Template`, `DisplayName`, `Self`, `Root` the attacker or caster, `Target`, `Fate` Owned / Ending / Orphaned,
`Reason` EntityGone / ImpactGone / Replaced, `Age`). `Track(programOrTemplateGuid)` → `ImpactTracker` (events `Orphaned`,
`Released`; the mod's, gone when it unloads), `ImpactOrphanedEvent` once per orphan. End an orphan whose entity is
gone with `Abilities.Impacts.Release(id)` / `info.Release()` → `ImpactReleaseResult` (Released, AlreadyEnding, Owned,
EntityAlive, NotSetUp, NotFound; an instance whose entity lives is never ended: end the entity): Kiln calls the game's
own end path (`impact/ScheduleEnd`) in its next Pre and the pool drops after the game's next step;
`ImpactReleasedEvent`. A track's own clean-up: `Abilities.Impacts.AutoRelease(guid, TimeSpan.FromSeconds(30))`. `WatchPressure(75)` → `ImpactPoolPressureEvent`. Capabilities
`impact.pool`, `impact.end`. kiln.json `impacts.orphanCleanup` (off) stays the admin's switch for every program. Test kit
`KilnHarness.Impacts`. Page: `docs/kiln/services/abilities.md` "Impact instances".

## Assets
`assets/assets.json` entries `icon`, `texture`, `resource`, `blob`; loaded at boot. Icons and textures are client
only. Models and sounds: sources + `assets/cook.json`, cooked on the player's machine with `kiln cook`.
dev.27+: the launcher cooks a mod with a recipe on Play, and each cook records what it wrote
(`<game>/kiln/state/cook-receipts`). A cooked file no receipt lists (shipped in a mod, copied in) loads with a warning
(`"cooked": "warn"` in `kiln/kiln.json`, the default); `"local"` refuses it, `"any"` asks nothing (development). A mod's
assets are read from its own folder only. Page: `docs/kiln/modding/cooking.md`.
dev.28+: `Assets.OpenBlobCatalog` lists every content blob the game serves and whose bytes. dev.29.16+:
`Assets.ReadResidentBlob(hash)` reads a resident blob from any thread (null until it is resident).
