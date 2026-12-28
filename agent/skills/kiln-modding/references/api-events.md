# The mod API: events, config, commands and players

Part of the mod API guides ([api.md](api.md) is the index). Here: events, configs, commands and permissions, chat, players
and progression, player rules and NoClip. Signatures are the common ones; the XML docs and the generated API reference
([docs-map.md](docs-map.md)) have the rest.

## Events
```csharp
[Subscribe] private void OnJoin(PlayerJoinedEvent e) => Log.Info($"{e.Player.Name} joined");
[Subscribe(EventPriority.High, ReceiveCanceled = true)] private void OnChat(ChatMessageEvent e) { e.Cancel(); }
var sub = Events.On<CommandExecutedEvent>(e => { });   // sub.Dispose() to stop
Events.Post(new MyEvent());        // tick thread; Events.Enqueue(ev) from any thread
```
dev.27+ filters: `Events.On<EntityHurtEvent>(OnHit, EventFilter.ForEntity(dummy))` (or `ForEntities`) delivers only the
events about those entities; it works for every `IEntityEvent` (the combat events, `ComponentWrittenEvent`). A hit is
about an entity as its target, the part hit, its attacker or its source, so a creature's filter also gets the hits it
deals: test `e.Target == creature` for the hits it takes. A filtered hit handler no longer has every hit in the world
held for it. `Events.On<T>(handler, default)` no longer compiles (priority or filter?): write `EventPriority.Normal`.
Priorities `Highest, High, Normal, Low, Lowest, Monitor`. `CancelableEvent.Cancel()`, `ResultEvent` (`Allow`,
`Deny`). Build your own events only when `Events.HasSubscribers<T>()`. Each service page lists its events with
thread, cancel meaning and writable fields: read it before relying on one. Bus events run on the tick thread (Pre);
synchronous hooks (`SpellEvents.*`, `Combat.OnRelease`/`OnCost`/`OnRegen`/`OnDamageCalculated`, `Abilities.OnDamage`,
`[ImpactNative]`, `Content.OnRoll`) run on game job threads: per-thread table in docs/kiln/events.md ("Which thread runs a handler"). Some player-facing events are built but not yet
confirmed with a real player. dev.29+ events a mod can refuse (`EntityDyingEvent`, `ItemPickingUpEvent`,
`PlayerEquippingEvent`, and upcoming `PiecePlacingEvent`) and component watches: [gameplay.md](gameplay.md). Since 0.2.0-dev.32.30, subscribing only to
`EntityDamagedEvent` captures `ImpactId`, `ProgramId`, `DamageByType`, and `OwnerPlayer` without enabling `kiln.combat`'s
1-step hit hold (since 0.2.0-dev.32.37 also `AttackCategory`/`Attacks`: `AttackCategories` Melee, Ranged, Magic, Tool,
Other, Area, SkillShot, as on `EntityHurtEvent`; and `RootTarget`: a weak spot with health reports twice, the weak spot and
the creature, so count hits by `ImpactId` + `RootTarget`, or skip `IsWeakSpot` events: since 0.2.0-dev.32.37 true on the weak spot's own), and `EntitySpawnedByOwnerEvent` (`Kiln.Spawn`, `[ServerOnly]`) fires for engine-spawned summons/totems
with `OwnerPlayer` and `Spawner` resolved. All `Kiln.Combat` events and `EntitySpawnedByOwnerEvent` run on the server /
co-op host only; joined clients receive none of them (use `Kiln.Network`, `Ui.DamageNumbers`, `Ui.Values`, or
`Gems.EnableClientDamageAttribution`). `GemDamageEvent` fires on the server / co-op host and on subscribed joined Kiln
clients over `kiln:gemdmg`.
dev.33+ events: `PlayerDownedEvent`, `PlayerRevivedEvent`, `PlayerGaveUpEvent` (33.23+), `PlayerSelectingAmmoEvent`
(33.23+, cancel to stop a choice of arrow, spell or bait), `SequenceCostEvent` (33.3+, cancelable),
`VillagerTargetChangedEvent` (33.2+), `SurvivorSummoningEvent` (33.7+), `PetOrderStateChangedEvent`,
`CreatureModelChangedEvent`, `PlayerSettingChangedEvent`, `GameSoundEvent` (33.28+). A hit you cancel is offered again
in every step the swing stays on the target: since 33.31 `EntityHurtEvent.IsRepeat` marks those.
```csharp
private int _hits;
[Subscribe] private void OnDown(PlayerDownedEvent e) => Log.Info($"{e.Player} is down");
[Subscribe] private void OnHit(EntityHurtEvent e) { if (!e.IsRepeat) _hits++; }
```
Since 0.2.0-dev.32.37 (kiln#244), `EntityDropsEvent.LootLevel` / `LootNode` / `LootTier` (with `LootTiers`) set what a death
container fills with while `Filled` is false (most enemy containers fill when first opened; the event comes before that open):
the item level of its drop-table items, and the loot node, or by number the tier group, of its drop table that drops (the game
gives it the creature's level and the area's node: the area picks the tier). Per creature: `Creatures.Of(e).Loot.Level` / `.Node` / `.Tier` (layers, applied
through that event; settable from an `EntityDeathEvent` handler). Details: `services/combat.md` "What a container fills with".

## Configs
```csharp
public sealed class MyConfig
{
    [Comment("How many homes a player may set."), Range(1, 50)] public int MaxHomes { get; set; } = 3;
    [RequiresRestart] public int Port { get; set; } = 8080;
    [Synced] public double DamageFactor { get; set; } = 1.0;   // the server's value on connected Kiln clients
}
_cfg = Config.Register<MyConfig>();            // ConfigKind.Common -> <configDir>/<modid>.json (Server / Client kinds too)
_cfg.Changed += e => { };                      // or [Subscribe] ConfigChangedEvent
var n = _cfg.Value.MaxHomes;                   // always current
```
`[Range(0, 1, 0.1, SoftMax = true)]` (API 0.2.26): slider 0..1 in 0.1 steps, a typed or file value above 1 is kept
(`SoftMin` likewise); the step is the third argument (`Step = 0.1` does not compile).
Commented JSONC, validated, clamped, hot-reloaded on edit. Never build the config path yourself: `Config.Directory`.
**Settings page** (dev.32.2+): a registered config is a form in Kiln's menu with no code. Don't draw your own for it
([api-ui.md](api-ui.md#mod-windows-in-the-games-look-and-uikit-dev322-uikit-dev329), "Your mod in Kiln's menu").
dev.28+: `ConfigFile.TrySet` returns false with the reason when the file cannot be written (`ConfigFile.LastWriteError`);
before, it returned true. `Config.Register<T>()` and `.Value` also work in `OnBoot`.
**dev.20+:** `Config.RegisterWorld<T>()` keeps one config per world in its sidecar; values switch before `WorldLoadedEvent`
and use defaults with no world. `[RequiresRestart]` edits apply when that world next opens. `Context.Locale.Get(key, args)`
reads this mod's `locales/<language>.json`, falling back to English/key; use it for mod text, not game-tag lookup.
dev.29.19+ `KilnLanguage` (Kiln.Api, any thread) for a mod whose pages should read in Kiln's UI language, not the game's:
`Current` (a lower-case tag, `"zh-cn"`), `Setting` (`ui.language`: `"auto"` or the tag), `OverlayInEnglish` (Kiln's overlay
cannot draw that script yet: show English too), event `Changed` (on the thread that changed it; keep it short; dropped at
unload). `Context.Locale.GetIn(KilnLanguage.OverlayInEnglish ? "en" : KilnLanguage.Current, key)`.
**dev.32.37+ (API 0.2.56) server-locked settings:** a server owner can lock ANY entry of ANY config, client configs too
(`kiln/config/locked-settings.json`: `lockAll`, `lock`, `unlock`; docs/kiln/server-locked-settings.md). On the client a
locked entry is like a synced one: `IsFromServer(path)` true, `TrySet` refused, values in memory only (the file keeps the
player's; back on leave or after a crash). A mod with its own settings UI must check `IsFromServer` and show "set by the
server" instead of a switch. `[Personal("why")]` on an entry/section/class = a hint to the admin that it is the player's
own choice (`ConfigEntry.Personal`); it never stops a lock. Do not build your own "push my settings to clients" channel.

## Commands and permissions
```csharp
[Command("heal", Description = "heals a player", Permission = CommandPermission.Admin)]
private string Heal(CommandContext c, Player target, [Range(1, 1000)] int amount = 100) => $"healed {target.Name}";

Commands.Register(Commands.Literal("give").Then(Commands.Argument("player", Arg.Player())
    .Then(Commands.Argument("item", Arg.Item()).Executes(c => Give(c.Get<Player>("player"), c.Get<ItemInfo>("item"))))));

Permissions.Register("mymod.fly", PermissionLevel.Everyone, "fly around");
if (Permissions.Has(player, "mymod.fly")) { }
```
Arg types: `Int`, `Double`, `Bool`, `Word`, `String`, `Greedy`, `Enum<T>`, `Choice`, `Player(s)`, `Entity(ies)`
(`@s @a @p @r @e[...]`), `Position` (`~` relative), `Item`, `Duration`, `TimeOfDay`. `/help` and completion are
built in. Since 0.2.0-dev.32.17: `Arg.Suggest((prefix, source) => names)` is one word with live suggestions from your
mod at each completion (per player via `source.Player`; tick thread, 200 names, 5 ms, exceptions logged once); any word
parses, unlike `Choice`. Console: `kiln/control/console/*.cmd`. Commands run on the tick thread: dev.29.18+ KILN105 warns about any
blocking wait in a `[Command]` method, a `Commands.Register`/`Executes` handler or a `Chat.Received` handler.

Since 0.2.0-dev.32.16: names and aliases may have one leading `/` (plain, typed and attributed commands).
`Commands.Register("/set", handler)` runs as `//set` with the default prefix; alias `/s` runs as `//s`. Guard
`Commands.DoubledPrefixAvailable` (`chat.double_prefix`, managed, no native dependency). Unknown `//...` stays ordinary
chat, including under Reply policy; a normal `set` does not claim `//set` without an explicit slash name/alias.
Leading-slash primaries use distinct permission nodes (`mymod.command./set`), aliases keep the primary's permissions.
Control-folder files run registered `//` commands, leaving other `//` comments alone. Guide `docs/kiln/commands.md`.
Built-in `/creature` (including `/creature spawn <template> [count] [player|x y z]`) is registered automatically from the
first service tick (`Kiln.Creatures`, `CommandPermission.Admin`).

## Chat
`Chat.Received += m => { m.Cancel = true; }`, `Chat.Broadcast(text)`, `Chat.Tell(player, text)`,
`Chat.Say(player, text, to)`, `Chat.Players`, `Chat.FindPlayer(name)`. Tick thread for sends.
dev.29.17+: a `/` line that names no Kiln command passes through untouched to the game and other mods (other loaders'
slash commands work). `"unknownCommands": "reply"` in `kiln/config/chat.json` brings back Kiln's "Unknown command";
`Commands.UnknownCommands` reads or sets it. Rich lines (dev.32.11+): `Chat.Styles.Prefix(chatText)` puts the calling
mod's prefix in front of its rich lines (null removes it; the server's `chat.json` `"prefixes"` wins when sent); 1.0+
`Chat.Styles.PrefixOf()` reads the mod's own back (null: none). Page `docs/kiln/services/chat.md`.

## Players and progression
`Players.Available`, `Players.All`, `Players.Find(name | EntityId)`, `FindBySteamId`, `PositionOf`,
`Players.Joined/Left` (`Action<Player>`). Keep what you save for a player under `player.SteamId`.
`Players.LanguageOf(entity)` (33.23+) is the player's language, null when not known. Progression: `player.Progression.Read()`, `AddExperience(n, source)`,
`SetLevel`, `GiveSkillPoints(n)` (up to the game's givable flags), `Unlock(node)`, `Lock`, `Respec()`;
`PlayerLevelChangedEvent`, `PlayerSkillsChangedEvent`. Changes return `Task<ProgressionResult>`; game refusals come
back as `Ok = false`, not exceptions. Level cap 50. New nodes and trees: [talents](quests-talents-sounds.md). A client asking the
server for a talent change through the player's own input (`ClientSkills.Unlock`, dev.32.9):
[talents](quests-talents-sounds.md#talents-skillsjson-service-skills).

**Admin (dev.27+; test connections only, no real player's game).** `await Players.Kick(playerRef, reason)` /
`Network.Kick(peer, reason)` → `KickResult`; `PlayerKickedEvent`. `Bans.Add(playerRef | steamId, reason, duration?)`,
`Bans.Remove(id)`, `Bans.Find(id)`, `Bans.All` (Kiln's own list, `kiln/data/kiln-players/bans.json`, enforced at
login); `PlayerBannedEvent`, `PlayerUnbannedEvent`. Capabilities `players.kick`, `players.bans`. `PlayerLoginEvent`
comes once per connection when it names its player (`Name`, `SteamId`, `HasKiln`): set `Reason` and `Cancel()` to
refuse it. A player with Kiln reads the reason; one without gets the game's own "could not join".

Player state (any of 350 states from the game's own enums, `docs/kiln/modding/player-states.md`): `player.Is(PlayerStateId.Soaked)`, `player.IsGliding`, `IsSwimming`, `IsAttacking`..., `player.Snapshot()` (`Health`, `Mana`, `Stamina`, `ShroudTimeLeft`, `Action`, `Active`), `player.Equipment`, `player.Buffs`. Live on the tick thread. Events: `PlayerStateChangedEvent` (any state), `PlayerActionEvent` (any action sequence, `Cancel` stops it), `PlayerConsumeEvent` (`e.Item == GameItems.Food_...`, `Cancel`: item stays), `PlayerConsumedEvent`, `PlayerClientActionEvent` (any client command), `PlayerJumpEvent`, `PlayerGlideEvent` (`Glider` is worn, `ShownGlider` is seen, 1.0+), `PlayerEquipmentChangedEvent`, `PlayerHotbarChangedEvent`. Buffs of any entity (dev.32.37+): `BuffGainedEvent` / `BuffEndedEvent` (`Reason`: Expired, Removed, TargetGone), players always, others via `Abilities.WatchBuffs(entity)`. Check the dated wiki status for player-facing verification.
dev.27+: `PlayerStates.AimOf(player)` → `PlayerAim?` (`Origin`, `Direction`, `At(metres)`; null before the player's game
sent a camera; capability `players.aim`). It is the camera, behind the character: a "what does the player look at"
ray starts at `Origin`.
dev.32.37+: `Players.AimPoint(player, maxRange = 50)` → `AimTarget?` (`Position`, `Kind` Surface/Ground/Air/Reticle/Entity,
`OnGround`, `Distance`, `YawDegrees`, `Entity`, `EntityHit`, `EntityFeet`). It is the first creature, other player or voxel
surface on the view ray (starting where it passes the chest), else the ground below the ray's end. On a creature
(`Kind = Entity`) the point is where the ray met its body, or its feet while a ground-aimed spell is in hand; a ground
ring behind a creature gives way to it. Null means not known now. It costs 1-2 of the step's 64 shared rays;
server, tick thread. Impact programs get the same point from the native `kiln.AimPoint(entity, range?, out
WorldTransform, out float3?)`, which answers 0 when there is no aim. Pages: `docs/kiln/services/player-state.md`
"Aim point", `abilities.md` "kiln.AimPoint".

Since dev.32.38 (API 0.2.57), use `Players.GroundAimPoint(player, maxRange = 50)` for placement on the server
tick thread. It keeps the server-accepted spell ring even behind a creature, otherwise uses the same voxel ray
and downward check. No entity is selected. Handle null or `Air` and check footing before a teleport.

dev.32.37+: `Players.RespawnPointOf(player)` → `RespawnPoint?` (`Kind` StartLocation/SavePoint/Base, `SceneId`,
`SpawnPoint` entity, `Position`, `IsDefault`, `DisplayName`). It is read from the player record's respawn scene id;
recall with `Teleport.ToSpawnPoint(player, p.SpawnPoint)`. Also `Items.GiveOrDrop(target, item, count)`: the rest
drops at the target's feet. `Queries.VoxelLineOfSightBetween(from, to)` is line of sight between two points;
`Obstruction` is the first voxel surface on the way.

## Player rules and NoClip (Kiln.Rules)
`Rules.Apply(player | RuleScope, new PlayerRules { ... }, duration)` → a `RuleSet` (`Update(rules)`, dispose to end);
`Rules.Of(player)` reads what counts now (dev.27+ also right after `Update`). Rules of several sets combine; a player's
`Water` rule refills containers every step (see [tracked world writes](api-world.md#tracked-world-writes-dev27)).
dev.32.38+ **Levitate**. Set `FlightPose = FlightPose.Levitate` on that player's `PlayerRules` (JSON
`"flightPose": "Levitate"`) for relaxed, upright character flight without swimming or starting a staff charge.
The pose grants no flight. Use it with an allowed `CharacterFlight` or NoClip. Both the server and the flier's
game need `rules.flight_levitate` and the flight and pose hooks. An older flier keeps the default `Superman` pose.
dev.33.23+ **Vertical speed**. `PlayerRules.FlightVerticalSpeed` (m/s up or down, null = 8) and
`FlightVerticalSprintFactor` (x with sprint, null = 2.5) set how fast character flight and NoClip climb and sink; 0
stops it, negative/NaN/infinite are refused, no upper limit; the rule set set last that names one wins. Read back with
`Rules.Of(player).FlightVerticalSpeed` (the speed in effect). A flier whose game has an older Kiln flies at 8 m/s, on
the server too: `Rules.Of` says 8 for them, with `flightVerticalSpeedUnavailable` in `Denied`.
dev.27+ **NoClip** (one real game: switched on and off; death, teleport and other players' view not tried):
`PlayerRules.NoClip = true` in a rule set, or Kiln's own switch `NoClip.Set(player, on)` → `NoClipResult` (`Ok`, `On`,
`Reason`). `NoClip.Of(player)` (`On`, `Active`, `LastFree`, `Restoring`), `NoClip.Available`, capability
`rules.noclip`. The character flies through terrain, blocks and props, with no other grant (no invulnerability). Off on
every server until its `kiln/config/rules.json` has `"allowNoClip": true` (refused with a reason); the player's game needs
Kiln dev.27. A death or a teleport ends it, and it must be asked for again; `PlayerNoClipEndedEvent` (`Reason`:
`RuleEnded`, `Death`, `Teleport`, dev.28+ `Left`: the player left in NoClip and is put at the last free position next
time; `RestoredTo` when Kiln moved the character back to open space first). Does nothing while the Creative Mode mod
flies the character. dev.29+ fixed `/noclip` and `rules.json` handling from player reports.
dev.32.12+ `PlayerRules.NoGlider = true` keeps the glider from opening (one already open ends as usual), and
`PlayerRules.FallSpeed` (0..10, multiplied across sets; 0.5 = half) scales the fall outside a glide, jump height unchanged.
Both cover a joined player's own game. FallSpeed waits per player until their Kiln confirms the hook. Without a hook the
rule is denied (`noGliderUnavailable`, `fallSpeedUnavailable`); check `RulesStatus.NoGlider` / `FallSpeed`. Not yet
seen in a running game.
dev.32.16+ tool tuning (server side): `PlayerRules.DigRadius`, `RakeRadius`, `OvergrowthRadius`, `DecayRadius`
(factors 0.25..4, multiplied across sets, held by `rules.json` `maxToolRadius`; a dig's damage grows with the factor
cubed) and `MineAnyMaterial` (tools break any material, unbreakable included; `allowMineAnyMaterial`). Guards
`Rules.ToolRadiusAvailable` / `Rules.MineAnyMaterialAvailable` (capabilities `rules.tool_radius`, `rules.mine_any`);
without them the rules are denied (`toolRadiusUnavailable`, `mineAnyMaterialUnavailable`). Per-group values are the
mod's: apply a rule set to each player of the group. Not yet seen in a running game.
1.0+ movement: `PlayerRules.AirJumps` (jumps in the air per fall), `AirJumpSpeed` (m/s, least upward speed of one),
`UpdraftsPerFlight` (1 = the game's) and `NoLandingRoll`; guards `RulesStatus.AirJumps` / `Updrafts` / `NoLandingRoll`.
Glider rules include `GlideBoostRule.MinSpeed`, `DiveThrust`, `DiveMaxSpeed` and `GlideSteerRule.PullUpFactor`. `PlayerRules.GlideTurn` works with or without `GlideSteer`. `GlideTurnRule.Factor` sets the turn rate, `FactorWhileBack` overrides it while Back is held if set, and `DiveOnHeldForward` lets a player dive on take-off. Players without Kiln keep the game's controls.

The server decides fast travel in 1.0 and later.
`TravelFromShroud`, `TravelWhileFalling`, `TravelWhileGliding`, `TravelUnderWater`, `TravelWaitForGround`. Not yet seen in
a running game.
