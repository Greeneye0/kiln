# The mod API, by area

Namespace `Kiln` for everything. Each service is its own assembly: list it in `KilnServices` ([setup.md](setup.md)), and
[which assembly holds a type](api-contract.md#which-assembly-holds-a-type-kilnservices) says which entry a type needs.
The guides below keep the how-to prose, rules and examples with the common signatures. Public types and members, with
the mod API that added them and the first sentence of their doc, are in [api-index/](api-index/INDEX.md): generated each release, one
file per assembly named by its `KilnServices` entry, and `native.md` for the native ABI rows. Grep it
(`grep -rn "BlockAt" api-index/`) before you write a signature; the XML docs and the generated API reference
([docs-map.md](docs-map.md)) have the long text. The index leaves lab and test helpers (`KILNX001`) out.
Talents, quests, NPCs and sounds:
[quests-talents-sounds.md](quests-talents-sounds.md). Queries, terrain, refusable events, watches, stations and gems:
[gameplay.md](gameplay.md). Kiln tasks: [tasks.md](tasks.md). OnBoot and resource patches: [boot.md](boot.md).

| You want | Read |
|---|---|
| Which thread runs my code, the error rule, capabilities, `EntityRef` and `PlayerRef`, the `Mod` class, lifecycle events, other mods, **which `KilnServices` entry a type needs**, `Is.*` and `Act.*` | [api-contract.md](api-contract.md) |
| Events and filters, configs, commands and permissions, chat, players, progression, kick and bans, NoClip and player rules | [api-events.md](api-events.md) |
| Server characters, starting profiles, personal quest resets and separate world resets (dev.32.38) | [api-server-characters.md](api-server-characters.md) |
| Give, take, move and equip items (`EquipOptions.InPlace`, dev.32.30), data kept on one item (`InstanceData`), affixes, a recipe's menu tab, knowledge tracking, ids of another loader, crafting and Shroud Forge / Flame Altar payments from linked chests (`Crafting.AddSource`, `CraftSourceOptions.Gems`, `CraftSourceOptions.Altar`, dev.32.30), **exact costs with receipts** (`ItemCosts`, dev.32) | [api-items.md](api-items.md) |
| **Gear** (dev.30+): make an item Rare, enhancements and level, one item's power and armour, rarity upgrades and upgrade stations, rarity rolls, a type's damage and armour (`Content.Gear`, the `gear` section), gear rules on the registry (dev.32) | [api-gear.md](api-gear.md) |
| Content registries and game data (items, recipes, buffs), creatures and variants, abilities and Impact natives, **explosions at a position** (`Explosions.Explode`, dev.32.37), assets | [api-content.md](api-content.md) |
| **Impact instances** (dev.32.37+): read the server's impact pool and instances, track a program or template, `ImpactOrphanedEvent`, end an orphan (`Abilities.Impacts.Release`, `AutoRelease`), `WatchPressure` | [api-content.md](api-content.md#abilities) |
| **Registries** (dev.31 and dev.32): the registries (`items` to `randomLoot`, and the rest of the list in api-registry.md), a data pack's `registry` section, `OnRegistry`, `Registries.Change`, **`Registries.Reauthor`**, the edit cap per call, `RegistryViews`, what a joined client sees | [api-registry.md](api-registry.md) |
| Live state through the Gate (`Gate.Read`, `Hold`, `Write`, `Act`; dev.32) | `docs/kiln/services/gate.md` |
| Names for players (`DisplayName`, `DisplayNameSource`; `Items.DisplayName` can return null) | [api-items.md](api-items.md#items); `docs/kiln/modding/display-names.md` |
| **Pets** (dev.32): `PetBlock`, `Pets.Grant/Summon/Command/Revive`, going down, revive costs, PvP by your rule, the owner's bar; the game's own tamed animals (`Animals`: needs, feeders, beds, `Reset`) | [api-pets.md](api-pets.md) |
| **Taming** (dev.32): `TamingBlock`, `Taming.Begin/Advance`, steps with exact costs, refunds, the game's own taming | [api-taming.md](api-taming.md) |
| **NPC speech and dialogue**: bubbles (`Npcs.Say`, dev.31.16+); dev.32+: greeting picks, farewells, the menu's line, talk pages (`Npcs.Topics`) | [api-npcs.md](api-npcs.md) |
| **The game's attributes** (dev.32.37): `GameAttributes` (all 307 by debug name: `Ids`, `Guids`, `All`, `Find`), `AttributeId` (`DisplayName`, `Info`: group, value type, format, player default, formula), `Stat.Of(id)` and the new premades (`ManaCost`, `SpellChargeTime`, `DrawTime`, crit bonuses, stagger, weapon-class and enemy-family damage), `player.Attribute(id)` / `AttributeValues.Read` (any attribute, server only), `player.Attributes()` (every row of the game's Attributes screen, any side: the only attribute data on a joined client). `Stat.SprintSpeed` is m/s and `Stat.Parry` a flat base (both obsolete); ManaRechargeMod does nothing on players | `docs/kiln/services/attributes.md` |
| Damage calculation (`Combat.OnDamageCalculated`, mod API 0.2.37); attack speed (`ActionSpeed`), per-category rates and `GameComboSpeed` | [api-world.md](api-world.md#damage-and-attack-speed-dev3130-dev329) |
| **Mods' own attributes (dev.32.37)**: `Attributes.Define`, `ModAttribute` (`Get`, `Add`, `Set`, slots), formulas, `ModAttributeChangedEvent`, `Stat.Of(attr)`, `EquipBonus.Of(attr)` on any item (blocks, `item.Bonus` / `AddBonus` in the items registry), `Attributes.ItemBonuses`, the Kiln Attributes panel | [api-world.md](api-world.md#mods-own-attributes-dev3237) |
| **Projectile count and spread (dev.32.37)**: `Combat.OnRelease`, `ReleaseEvent` (extra arrows, per-weapon multishot, fan spread, free extras) | [api-world.md](api-world.md#damage-and-attack-speed-dev3130-dev329) |
| **Spell lifecycle (dev.32.37)**: `SpellEvents.OnCastStart/OnCastReady/OnCast/OnImpact`, `SpellCastStartEvent` (cancel, charge time), `SpellCastReadyEvent` (hold, abort), `SpellCastEvent` (releases, count), `SpellImpactEvent` (hits, heals, buffs, world touches; cancel, `Apply`), staff spells only, creatures' magic | [api-world.md](api-world.md#damage-and-attack-speed-dev3130-dev329) |
| **Usage costs and regeneration rates (dev.32.37)**: `Combat.OnCost` (stamina, mana, fuel, special ability; payment and can-afford check), `Combat.OnRegen` (health, stamina, mana, body heat) | [api-world.md](api-world.md#damage-and-attack-speed-dev3130-dev329) |
| **Summon ownership, hit cause, and unheld combat (dev.32.30+)**: `EntitySpawnedByOwnerEvent`, `Spawn.OwnerPlayerOf`, `Abilities.CauseOf`, `HitCause`, unheld `EntityDamagedEvent` (`ImpactId`, `ProgramId`, `DamageByType`, `OwnerPlayer`), `EntityHealEvent` (`HealthAfter`, `EffectiveAmount`, `Overheal`) | [api-world.md](api-world.md#summon-ownership-hit-cause-and-unheld-combat-events-dev3230) |
| **Gem damage attribution & Shroud Forge (dev.32.30+)**: `GemDamageEvent`, `Gems.Attribute`, `Gems.AttributeHit`, `Gems.EnableClientDamageAttribution` | [gameplay.md](gameplay.md#gems-and-the-shroud-forge-kilnabilities-dev2911) |
| Talent requests from the player's own input (`ClientSkills.Unlock`, `Unlearn`, `ResetAll`; mod API 0.2.37, hosted worlds only) | [quests-talents-sounds.md](quests-talents-sounds.md#talents-skillsjson-service-skills) |
| The game's skill-tree page: its nodes on the screen, highlights, the view's glide (`SkillTreeCanvas`; dev.32.14, client only) | [quests-talents-sounds.md](quests-talents-sounds.md#talents-skillsjson-service-skills) |
| Spawn, time, settings, combat, typed ECS reads, tracked world writes, terrain edits (overlays; baked tiles are tools only in dev.32), **block queries and breaking** (`Build.BlockAt`, `FindWall`, `BreakBox`), **building tools** | [api-world.md](api-world.md) |
| The game look, UiKit (mod API 0.2.37), menu sections, widgets and mod icons | [api-ui.md](api-ui.md#mod-windows-in-the-games-look-and-uikit-dev322-uikit-dev329) |
| **Visual overrides and transmog (dev.32.30+, `Kiln.Visuals`)**: `Visuals.Set`, `Visuals.SetLocalPreview`, `VisualSlot`, `VisualOverride` | [api-ui.md](api-ui.md#visual-overrides-and-transmog-kilnvisuals-dev3230); `docs/kiln/services/visuals.md` |
| Menus, screens, HUD, key bindings (also controller keys), themes, item icons, values in the game's UI, floating damage numbers (`Ui.DamageNumbers`), enemy health bars (`Ui.EnemyBars`), the player's own bars (`Ui.PlayerBars`, dev.32.37), character preview rotation (`UiCharacterPreview.Rotation`), native backpack scrolling (`ui.backpack_scroll`), the game's inventory slots, tooltip lines, outlines | [api-ui.md](api-ui.md) |
| Network channels, Steam messages, the client (`BuildingInput`, `SteamGuard`) | [api-network.md](api-network.md) |
| **World map** (dev.32+, `Kiln.Map`): `Map.Clicked` (any button, the world position, the Kiln marker under the cursor), `Map.View`, `MapMenu` entries in Kiln's popup, `MapActions.Handle` with a `MapPermission` you choose, `MapGameMenu.Rebind`/`Opening`; dev.32.12+ `MapView.GameMarker` (the game's own marker under the cursor: position with height, icon, name; read only; check `Map.GameMarkersAvailable`); since 0.2.0-dev.32.13 the explored map (`MapFog.Read`/`Reveal`/`ScaleDiscoveryRange`: the player's saved progress, client only), `Map.SetZoomSteps`, and rules on the game's own markers (`MapGameMarkers.SetRules`: Hide/Show/Retype, `Current`; check `RulesAvailable` / `RulesUnavailableReason` before writes, `Available` before reads); since 0.2.0-dev.32.17 a server-only mod offers map menu entries to its players without a client half (`MapActions.Offer` with a `MapOffer`, `OfferProvider` for a per-click submenu, `SetMenuTrigger` for what opens Kiln's menu, `RefreshOffers`; the action's permission decides who sees it, `MapActionRequest.OfferCheck`); since 0.2.0-dev.32.17 Kiln has no limits on a mod's map menu entries, labels, submenu depth or map actions (the old `Max*` consts are obsolete) | `docs/kiln/services/map.md`; sample `MapActionsSample`; since 1.0 rules for single game markers (`MapGameMarkers.SetMarkerRules`: hide, `DrawAs`, title, colour, opacity, size; its handle's `State` says when the set is gone; `MarkerRulesShowing`), the markers not found yet (`WatchHidden`, `KnowledgeOf`) and a mod's own marker types (`MapMarkerTypes.Register`); since 1.0 a mod reads its own back: `Map.ZoomSteps` (its list, null: none), `MapActions.Offers` (its offers by id); since 1.0 the open map as the player uses it: `Map.Hold()` while your mod drags something (the map stands still and sets no pin; end the drag at `Map.Released`, which comes exactly once for every `Map.Clicked`), `Map.PointAt`/`Select`/`Selection`/`Card` for the marker under the cursor and the selected one (`MapMarkerPick.Place` selects a free place), `Map.Filters` and `Map.PlayerArrows` (reads), `MapFog.SetLook` and `Map.TintPlayerArrows` (picture only), `MapLayerOptions.HidesTerrain` for a dungeon map |
| **Added in dev.33:** downed players and `Players.Revive`, damage of one element, shape casts and ground height, air currents, grapple anchors, night light and weather at a place | [api-world.md](api-world.md#new-in-dev33) |
| Rides, attachments, creature control and flight (dev.33+) | [gameplay.md](gameplay.md#creature-control-kilncreaturecontrol-dev28); `docs/kiln/services/ride-seats.md`, `attachments.md` |
| Extra slots on the Character tab (`Items.RegisterEquipmentSlot`, dev.33+), player storage | [api-items.md](api-items.md#extra-equipment-slots); `docs/kiln/services/player-storage.md` |
| Character looks (33.17+), body and the character editor (33.18+) | `docs/kiln/modding/player-body.md`, `cosmetics.md` |
| A mod that shares game functions with other mods (community libraries, `GameFunctions`; dev.33.7+) | `docs/kiln/modding/community-libraries.md` |
| Player and creature animations (`PlayerAnimStates`, `ActorAnimations`), a harvest swing, saved buffs | [api-content.md](api-content.md#abilities) |
| Hooks (Native tier), another mod's DLL, native plugin rows, typed hooks, EML, EMF, other engines' mods | [api-hooks.md](api-hooks.md) |

Where the sections of the old single page went (links to `api.md#...` land here):

| Old section | Now |
|---|---|
| Threads, in one table; The API contract; The mod; Lifecycle events; Other mods | [api-contract.md](api-contract.md) |
| Events; Configs; Commands and permissions; Chat; Players and progression; Player rules and NoClip | [api-events.md](api-events.md) |
| Items; Inventory transfers; [Persistent data](api-items.md#persistent-data) (`InstanceData`, affixes); [exact costs](api-items.md#exact-costs-and-receipts-dev32) | [api-items.md](api-items.md) |
| Items, spawn, world, time, settings, combat | [Items](api-items.md#items); [Spawn, world, time, settings, combat](api-world.md#spawn-world-time-settings-combat) |
| Content and game data; Creatures; [Abilities](api-content.md#abilities); Assets | [api-content.md](api-content.md) |
| Typed ECS reads; Tracked world writes; World edits; ECS world programs | [api-world.md](api-world.md) |
| Game UI, HUD, keys | [api-ui.md](api-ui.md) |
| Network; [Client](api-network.md#client) | [api-network.md](api-network.md) |
| Hooks and other DLL mods; Other engines' mods next to yours | [api-hooks.md](api-hooks.md) |
