# Kiln event bus (`Kiln.Events`, like Forge's `EVENT_BUS`)

`managed/Kiln.Api/Events.cs`. One bus for every mod and service. Tests: `managed/tests/Kiln.Api.Tests/EventsTests.cs`,
lab: `mods/tests/api-test`.

## Using it
```csharp
public sealed class MyMod : Mod
{
    [Subscribe]                                         // registered by Kiln before OnLoad, removed on unload
    private void OnJoin(PlayerJoinedEvent e) => Log.Info($"{e.Player.Name} joined");

    [Subscribe(EventPriority.High, ReceiveCanceled = true)]
    private void OnChat(ChatMessageEvent e) { if (e.Text.Contains("badword")) e.Cancel(); }

    public override void OnLoad()
    {
        var sub = Events.On<CommandExecutedEvent>(e => Log.Info($"{e.Source} ran {e.Line}"));  // sub.Dispose() to stop
        var ev = Events.Post(new MyEvent());           // your own event class: tick thread, returns it after dispatch
    }
}
```
- `Events.On<T>(handler, priority, receiveCanceled)`, `Events.Register(obj)` (its `[Subscribe]` methods; a `Type`: static
  ones), `Events.Unregister(obj)`, `Events.Post(ev)` (tick thread), `Events.Enqueue(ev)` (any thread, posted at the next
  step), `Events.HasSubscribers<T>()` (lock-free: two memory reads), `Events.Subscriptions`,
  `Events.Diagnostics.{Handlers, Posts, HandlerCalls, Queued, ResetStats}`.
- Order: `Highest, High, Normal, Low, Lowest, Monitor`, then subscription order. A handler of a base class receives
  derived events (a `KilnEvent` handler receives all).
- `CancelableEvent`: `Cancel()` / `Canceled`; later handlers are skipped unless `receiveCanceled`; those may un-cancel.
  `CanceledBy` = mod id of the handler that canceled.
- `ResultEvent` / `CancelableResultEvent` (Forge `@HasResult`): `Result` = `Default | Allow | Deny`, `Allow()`,
  `Deny()`, `Decide(vanilla)`.
- Each handler runs as its mod (`await`, scheduler and service calls are attributed to it). A throwing handler is
  logged, the others still run; after 5 faults it is removed (`Events.MaxFaults`); `HandlerFaulted` tells the loader.
- Dispatch works on a snapshot: posting inside a handler works (up to 32 levels, `MaxDepth`); a handler subscribed
  during dispatch sees the next post; a handler disposed during dispatch does not run any more.
- Unload: every subscription of a mod ends when it unloads (also the bus's caches of the mod's own event types, so the
  load context can be collected; verified by `ModLeakTests` and the lab's `gc` control command). Since 1.0 that holds for a
  handler subscribed on the mod's own thread, from a timer or after an `await` too: before, it counted as Kiln's and stayed.
  Code of a mod that has unloaded subscribes nothing: `Events.On` returns a subscription whose `Active` is false and
  `Events.Register` an empty list, without an exception, and the log names the mod once.
- Producing an event lazily: an event class's static constructor runs when the first handler subscribes to that class
  (`PlayerJoinedEvent` starts its pump that way). Build events only when `HasSubscribers<T>()`.
- Per-handler timing: `EventSubscription.Stats` (calls, total/avg/max ms, faults).
- **Filters (dev.27):** `Events.On<T>(handler, EventFilter.ForEntity(doll))` (or `ForEntities(...)`, or
  `new EventFilter { Entities = ... }`) runs the handler only for events about those entities. The event type says which
  entities it is about by implementing `IEntityEvent.Involves(entity)`; an entity filter on a type that does not throws
  `ArgumentException`. Kiln.Combat's events do (a hit: target, part hit, attacker, source; a death: victim, killer,
  source; ...): a filter on a creature gets the hits it takes and the hits it deals (its attack on a player has the
  player as `Target`), so a handler that wants only the first tests `e.Target`. A service that holds work for its handlers asks the bus for the union of their filters: kiln.combat
  holds only the hits that name a watched entity, every other hit applies at once (one handler without a filter, also a
  `KilnEvent` catch-all, holds every hit again) ([services/combat.md](services/combat.md)). `EventSubscription.Filter`
  says what a subscription has. `[Subscribe]` methods take no filter: subscribe with `Events.On` for one. Filters by
  template or component are not there: a handler checks those itself. Tests: `Kiln.Api.Tests/EventFilterTests.cs`; lab
  `mods/tests/event-filter-test` (BetterDummies' case).

## The service tick (internal)
`ServiceTick` (Events*.cs) gives Kiln's services one tick without a mod of their own: event pumps, the config and
permission file watchers, the console folder, `Enqueue`'s queue. Kiln.Host does not drive it yet, so it rides on the
Pre tick of the first loaded mod (moving on when that mod unloads); its time shows in that mod's tick statistics.
Requested host change: call `ServiceTick.Run(tick)` at the start of `HostRuntime.Pre` and set
`ServiceTick.HostDriven = true` (see the api worker's report).

## Events Kiln posts (all on the tick thread)

| Event | Assembly | When | Cancel | Handlers may change |
|---|---|---|---|---|
| `ChatMessageEvent` | Kiln.Chat | a player's line (or an injected one), Pre of the step after it arrived, after the `Chat.Received` handlers, before anyone sees it | drop the line: nobody sees it, no command runs | `Text`: the line is dropped and said again by the sender (`Chat.Say`, needs the sender's entity); a rewritten command line runs as the command |
| `CommandExecutingEvent` | Kiln.Chat | a found command the source may use, before parsing | the command does not run; the source gets `CancelMessage` | `CancelMessage` |
| `CommandExecutedEvent` | Kiln.Chat | after a command ran, failed to parse, failed or was canceled | - | - (`Result`, `ElapsedMs`) |
| `PlayerJoinedEvent` / `PlayerLeftEvent` | Kiln.Players | start of the step after kiln.players saw it (same moment as `Players.Joined/Left`); players already in game when you subscribe raise nothing | - | - |
| `TimeSetEvent` | Kiln.Time | right after `Time.Set` (any mod; `By` = mod id); not for in-game changes | - | - |
| `HookRefusedEvent` | Kiln.Hooks | a typed hook was refused (`ModId`, `Symbol`, `Reason`: the function's code does not fit its descriptor on this build, or its symbol does not resolve); posted on the tick thread, queued for the next step when asked for on another thread, only while something subscribes | - | - |
| `TimeSpeedChangedEvent` | Kiln.Time | right after `Time.SetSpeed` / `SetCycle` / `ReleaseAllSpeed` changed the held clock speed, and (since 1.0) when the mod that held it unloads (`Before`, `After`, `By`); a change made inside its own dispatch waits for the next step | - | - |
| `ImpactVariableChangedEvent` | Kiln.Abilities | right after `ImpactInstance.Write` (or `Set`) changed a live instance's variable; a change made inside its own dispatch waits for the next step and is dropped if the instance has ended by then | - | - |
| `DayStartedEvent` / `NightStartedEvent` | Kiln.Time | the day/night phase flipped (also by a set or sleeping); sampled every 12 steps while someone listens | - | - |
| `SettingChangedEvent` | Kiln.Settings | after `Settings.Set/Reset/ResetAll` changed a value (`By` = mod), or within ~1 s for changes outside Kiln (`By` = "game", polled on the settings revision while someone listens) | - | - |
| `EntitySpawnedEvent` | Kiln.Spawn | right after `Spawn.Entity/Group/Item` created an entity (not the game's own spawns) | - | - |
| `EntityDestroyedEvent` | Kiln.Spawn | after `Spawn.Destroy` (`Reason` "destroy") or `Spawn.CleanupTracked` ("cleanup") | - | - |
| `ItemsGivenEvent` / `ItemsTakenEvent` (base `ItemsTransactionEvent`) | Kiln.Items | when a Kiln.Items give/take completes with something moved (not dry runs), before the caller's task continues | - | - |
| `WaterRefilledEvent` | Kiln.Items | Pre, at most once per step and refill policy (`Items.Fuel.Refill`), with every container it gave water back since the last one | - | - |
| `InventoryTransferEvent` | Kiln.Items | Pre of the step after the game's quick stack or move all ran (a player's R key, a Quick Stack Station, `Items.QuickStack` / `MoveAll`), except dry-run moves, while a handler subscribes: `Kind`, `From`, `To`, `Player`, `ByMod`, `Canceled`, `Moved`, `Kept`. Nothing is hooked until someone subscribes or adds an `Items.Transfers` rule | - (it ran; use `Items.Transfers` rules, [modding/inventory.md](modding/inventory.md)) | - |
| `ItemsReceivedEvent` | Kiln.Items | Pre of the step after items entered a player's inventories, whatever put them there (a pickup, a container take, crafting, a reward, `Items.Give` / `Move` of any mod), while a handler subscribes: one per player and item per transaction (one per piece of gear): `Player`, `Item`, `DisplayName`, `Count`, `Slot`, `ItemEntity`, `Level`, `Rarity`, `Kind` (`Inventory`, `World`, `Created`), `Source`, `Pickup`, `Mod`; since 0.2.0-dev.32.11 `Replaces` / `ReplacesDisplayName` (the item an `Items.Replace` took the place of, checked by Kiln); since 1.0.0 `Fresh`, `RewardId`, `RewardSource` and `RewardFromGround` (a fresh reward from gathering; to change one before it is delivered: `Gathering.OnReward`, [below](#which-thread-runs-a-handler)). Moves inside one player's inventories are none. Since 0.2.0-dev.32.11, capability `items.received` ([services/items.md](services/items.md#items-received-since-020-dev3211)) | - (it happened) | - |
| `ContainerContentsEvent` | Kiln.Items | Pre of the step after what a container holds changed, whatever changed it (a drag, quick stack, deposit, crafting from chests, loot rolled into it, any mod's call), while a handler subscribes: one per container and step with the net of it: `Container`, `Template`, `Came`, `Went`, `Player`, `SeveralPlayers`, `Mod`, `Incomplete`. Loading, streaming and dismantling are none. One kind of container: `Items.OnContentsChanged`. Since 1.0, capability `items.contents` ([services/items.md](services/items.md#a-containers-contents-changed-since-10)) | - (it happened; before a player's move: `ContainerTransferEvent`) | - |
| `PlayerProgressionChangedEvent` | Kiln.Players | when a Kiln progression request completed that changed a player's experience or skill points (`What`, `Before`, `After`, `Request`, `Origin`), before the caller's task continues; only what the request changed, and only while the player it was made for is still there | - | - |
| `PlayerKickedEvent` | Kiln.Players | after the login failure of `Players.Kick`, `Network.Kick`, a ban or a login refusal went out (or the connection left on the refusal first) | - | - |
| `PlayerBannedEvent` / `PlayerUnbannedEvent` | Kiln.Players | right after `Bans.Add` / `Bans.Remove` (also `/ban`, `/unban`); not when a ban runs out | - | - |
| `PlayerLoginEvent` | Kiln.Players (posted by Kiln.Network) | once per connection, when it first names its player (Kiln.Network's server tick, about once a second); not for a banned player | refuse the connection: Kiln's REJECT with `Reason` (a Kiln client shows it), then the game's login failure | `Reason` |
| `BuffRemovedEvent` | Kiln.Abilities | when an `Abilities.RemoveBuff` took a buff off (the game's removeBuff said so), before the caller's task continues; not for buffs that run out or that the game's programs remove | - | - |
| `PlayerRulesChangedEvent` | Kiln.Rules | when a player's combined rules change (a rule set applied, updated or ended; an area entered or left; a duration ran out) | - | - |
| `ConfigChangedEvent` | Kiln.Api | a config's values changed while running (file edit or `ConfigFile.Set`), after the new values are in place | - | - |
| `PermissionsChangedEvent` | Kiln.Permissions | permissions.json reloaded/edited or the server's user groups changed | - | - |
| `EntityDyingEvent` | Kiln.Combat | an entity's health reached 0 and the game is about to let it die: Pre, one or two steps after the lethal step (the game skips its death until the answer); only entities a filter names, every one for a handler without a filter; capability `events.death` (on since 0.2.0-dev.29, not yet confirmed in a real game) | the entity survives with `SurvivalHealth` (written with kiln.combat's setter, clamped to its maximum) | `SurvivalHealth` (positive, 1 by default) ([services/decisions.md](services/decisions.md)) |
| `ItemPickingUpEvent` | Kiln.Gameplay | a walk-over pickup (not an interaction pickup: that is `LootEvent`): Pre, one or two steps after the game first tried; `Receiver`, `GroundEntity`, `Item`, read-only `Amount`, `Position` (null when the drop had none), `ExposureEpoch`; capability `events.pickup` (on since 0.2.0-dev.29, not yet confirmed in a real game) | the item stays and later attempts are refused until the sampled exposure changes or `Decisions.ReevaluatePickup` | - |
| `PiecePlacingEvent` | Kiln.Gameplay | a player tries to place a block, blueprint piece or prop with the build tool: Pre of the next step, before the game paid for it, recorded it for undo or placed it; `Player`, `Kind` (`PlaceBlock`, `PlaceProp`), `Item`, `Material` (none for a prop), `Position`, `Rotation`; not for undo, dismantling or terraforming; capability `events.build.pieces` (not yet confirmed in a real game) | the attempt is dropped: nothing placed, nothing paid. Not canceled: it goes back to the game's own checks once, if the player still aims the same piece at the same spot | - ([services/decisions.md](services/decisions.md#player-piece-placement)) |
| `PlayerEquippingEvent` | Kiln.Items | a player's equipment input (one slot, or the game's collection swap): Pre of the step after it arrived, after the same input's `PlayerClientActionEvent` (same `DecisionId`), starting with its vote (`PriorCanceled`); capability `events.equip` | the input is skipped; refused when the generic OR the typed handlers canceled | - (`Change`: `SingleEquipmentChange`, `CollectionEquipmentChange`, `SetEquipmentChange`) |
| `DecisionCompletedEvent` | Kiln.Api | once for every decision above, in a Pre after it ended: `Result.Status` (`Allowed`, `Prevented`, `AlreadyAlive` are `Ok`; the others carry a `Reason`), `Subject`, `Actor`, the death's health values | - | - |
| `ComponentValueChangedEvent` | Kiln.World | a component a `ComponentChanges.Watch` covers changed between two of the step's compares (net: a value that came back raises nothing): Pre of the next step, one event per entity and component (two of one pair in one step when a new watch joined it between two of its changes: the interval is split); `Entity`, `Key`, `Component`, copies of `Before` / `After` (empty when absent or larger than 256 bytes), `Origin` (`Kiln` with `SourceMod` when Kiln's own writers reported a chain to the bytes after, `Mixed`, else `Unknown`; never `Game`), `RootEntities` (a filter on a root sees its linked inventories), `WatchIds`. Subscribing alone watches nothing; capability `events.component_net` (since 0.2.0-dev.29) | - | - ([services/decisions.md](services/decisions.md#named-component-watches-componentchanges-since-020-dev29)) |
| `AttributeValueChangedEvent` | Kiln.World | with a `ComponentValueChangedEvent` of Health, Stamina, Mana or Fuel whose current or maximum value changed, where the build reads them typed: `Before`, `After`, `MaximumBefore`, `MaximumAfter` (Fuel in units, 64 per charge) | - | - |
| `ComponentWatchStateChangedEvent` | Kiln.World | Kiln suspended or ended a watch (a budget, a root gone or another entity now, an unread queue, the world's stop, the mod's unload): Pre after it happened; `State`, `Reason`, `LastCompleteStep`. Not for the mod's own `Dispose` or `Resume` | - | - |

### World progress (Kiln.Quests)
Read-only reports of what the game already did; details: [services/world-progress.md](services/world-progress.md#events).

| Event | When | Cancel |
|---|---|---|
| `FlameLevelChangedEvent` | the world's flame level changed (sampled every 30 steps) | - |
| `SpireUnlockedEvent` | an Ancient Spire's unlock was set (world, or a character's twin), or a character reached its top (`TopReached`) | - |
| `ShrineFoundEvent` | a character found a Flame Shrine or Flame Sanctum | - |
| `ShroudRootDestroyedEvent` | a character destroyed a Shroud Root (an Elixir Well's: `Root.ElixirWell`) | - |
| `BossKilledEvent` | a boss (a creature with a boss health bar) died; `Recorded` when its kill record changed | - |
| `ChestLootedEvent` | a loaded chest was emptied after it was opened (sampled every 30 steps) | - |
| `QuestStatusChangedEvent` | a player's quest (vanilla or Kiln) changed status or step | - |

### Player state and actions (Kiln.Players)
One scan per tick, only while a handler subscribes to one of these. Details and what Cancel does: [services/player-state.md](services/player-state.md). Every state and action the game has: [modding/player-states.md](modding/player-states.md).

| Event | When | Cancel |
|---|---|---|
| `PlayerStateChangedEvent` | any state entered or left: `State`, `Entered`, `Name`. Glide, swim, climb, grapple, dodge, sit, sleep, sprint, sneak, Shroud, base and about 340 more, and states of a newer game by raw id | - |
| `PlayerActionEvent` | anything the game runs as an action sequence: attack, cast, dodge, block, jump, glide, item use, interact, emote, hit reaction, death. `Trigger`, `Input`, `Item`, `SequenceName`, `Action` | stops the sequence before its next event |
| `PlayerConsumeEvent` : `PlayerActionEvent` | eating, drinking, a potion, a scroll, before the item goes: `Item`, `Kind`, `Buffs` | item stays, no buff |
| `PlayerConsumedEvent` | the stack really went down | - |
| `PlayerActionEndedEvent` | an action finished or was replaced: `Duration`, `Canceled` | - |
| `PlayerClientActionEvent` | a client sent a versioned command, by the game's field name: `changeEquipmentAction`, `inventoryTransferAction`, `teleportAction` and 43 more. `Name`, `Payload`. Held one step before the game runs it | where `CanCancel`: it never runs |
| `PlayerJumpEvent` | a jump: `Type`, `Count`, `IsDoubleJump` | - |
| `PlayerEnemiesNearbyEvent` | (since 1.0) the first enemy came near a player, or the last one is gone: `Nearby`, `Enemies` | - |
| `PlayerGlideEvent` | a glide started or ended: `Started`, `Glider` (worn), `ShownGlider` (seen, since 1.0), `Duration` | - |
| `PlayerEquipmentChangedEvent` | a slot's item changed, within 4 steps: `Slot`, `Before`, `Now` | - |
| `SeenGearChangedEvent` (Kiln.Visuals, since Kiln 1.0) | what a player is **seen** in changed, within 4 steps, the open glider wing too: `Slot`, `Before`, `Now`. Server and client ([worn-effects.md](modding/worn-effects.md)) | - |
| `HitBlockedEvent`, `AttackParriedEvent` (Kiln.Combat, since 0.2.0-dev.33.42) | a guard took a hit (`GuardBroken`: and broke), somebody parried. Server and host ([combat.md](services/combat.md#blocks-and-parries-since-020-dev3342)) | - |
| `PlayerHotbarChangedEvent` | the bar selection or the item in hand changed, within 4 steps | - |

Fall damage, death and respawn stay in Kiln.Combat: `EntityFallEvent`, `EntityDeathEvent`, `PlayerRespawnEvent`.

Services add their own event classes in their assemblies (combat, gameplay, saves, content, loader): see their
docs. Added in docs/kiln/services/combat.md and gameplay.md: `EntityKnockbackEvent`, `EntityFallEvent`,
`EntityHealEvent.Cause` (Hit, Kiln, Regeneration, Attribute) in Kiln.Combat; `EntityJoinLevelEvent`,
`EntityLeaveLevelEvent` (every entity, filtered by `Gameplay.WatchEntities`) and `ItemTossEvent` in Kiln.Gameplay.

### Which thread runs a handler
Checked in code for 0.2.0-dev.32.37.
Every event class on this page is posted on the tick thread (Pre), where any API works. The synchronous hooks below are
not events: Kiln calls them inside the game's simulation step, on the game's own threads, possibly several at once.
There: read and decide, keep shared state thread-safe (`ConcurrentDictionary`, `Interlocked`, `lock` held briefly),
don't block, don't call `[TickThreadOnly]` APIs, and queue other work with `Context.Scheduler.Post` (in an impact native,
`ctx.Post`). This table is about the thread a *handler* runs on, not where you subscribe: subscribe from your mod's code
(`OnLoad` as a rule); which threads may subscribe, and when a subscription takes effect (at once, or once a server world steps
on a client), is each hook's own page's to say.

| Handler | Runs on | Source of truth |
|---|---|---|
| `Events.On<T>` for every event above (`EntityDamagedEvent`, `EntityHurtEvent`, `EntityHealEvent`, `EntityDeathEvent`, `EntityFallEvent`, `PlayerActionEvent`, `ContentReadyEvent`, ...) | the tick thread, in Pre (hits are held one step for hurt/heal handlers) | `Kiln.Combat/CombatEvents.cs` header, `Combat.cs` `Dispatch` |
| `Content.OnReady` | the tick thread | `Kiln.Content/Content.cs` `Dispatch` |
| `SpellEvents.OnCastStart`, `OnCastReady`, `OnCast`, `OnImpact` | the game's job threads inside the server world's step, several at once (each cast, each delivery's program) | `Kiln.Abilities/Spells/SpellEvents.cs`, [modding/spell-events.md](modding/spell-events.md) |
| `Combat.OnRelease` | the worker thread that runs the server world's action sequences | `Kiln.Combat/ReleaseEvent.cs`, [services/combat.md](services/combat.md) |
| `Combat.OnCost`, `Combat.OnRegen` | the game's job threads | `Kiln.Combat/CostRegenNative.cs` |
| `Combat.OnDamageCalculated` | the worker thread that concludes the step's hits | `Kiln.Combat/DamageCalculation.cs` |
| `Abilities.OnDamage`, `Abilities.Natives.Wrap` | the thread that runs the program: a job thread (a dedicated server's lab saw the tick thread, a client host's job threads; rely on neither) | `Kiln.Abilities/Natives.cs`, [services/abilities.md](services/abilities.md) |
| an `[ImpactNative]` method, `Abilities.Natives.RegisterSync` | inside the program's call, on impact_simulation's thread, never the tick thread | `Kiln.Abilities/ImpactNatives.cs`, [modding/impact.md](modding/impact.md) |
| `Content.OnRoll` | a game job thread, server world only | [services/content.md](services/content.md) |
| `Gathering.OnReward` | a game job thread, server world only, several at once | [services/items.md](services/items.md#gathering-who-gets-what-and-when-since-10) |
| `Players.OnJumpSelecting` | a game job thread, in the server world and in the client's prediction (a host runs both; prediction may replay it) | [services/player-state.md](services/player-state.md) |
| `RenderFrameEvent` | the game's render thread (client) | [render.md](render.md) |

What these handlers may read: their own event or call, `Attributes` (mod attributes), and Kiln calls marked `[AnyThread]`,
such as `Blocks.Find(name, mod)`, which reads without a lock. A job thread has no calling mod, so pass the mod id; look
your blocks up once in `OnLoad` or `Content.OnReady` and keep the handles (see [modding/blocks.md](modding/blocks.md#when-a-mods-blocks-are-there)).

### Render thread (Kiln.Ui, client)
One event is posted **outside the tick thread**: `RenderFrameEvent`, once per presented frame on the game's render
thread, while a handler subscribes to that class (a `KilnEvent` catch-all does not get it). Handlers draw through it
and get a time budget per frame; a slow or throwing one is turned off. Details: [render.md](render.md).
