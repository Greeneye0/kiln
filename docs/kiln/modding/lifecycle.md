# Lifecycle, the Mods API, IMC, hot reload

## Events (Kiln.Api `Lifecycle.cs`; posted on the event bus, tick thread, none cancelable)
| Event | Forge | When (dedicated server) |
|---|---|---|
| `ModsLoadedEvent` (`Loaded`, `NotLoaded`) | `FMLLoadCompleteEvent` | once, at the first server-world step, after the last `OnLoad` |
| `ServerStartingEvent` (`Step`) | `ServerStartingEvent` | right after ModsLoaded (step 1; the world steps, the game still loads) |
| `ServerStartedEvent` (`Step`, `Source`) | `ServerStartedEvent` | the first step after the game logs `Switching state from LoadEcsScene to Run` (seen through the game-log mirror, ~11 s / ~270 steps after step 1 in the lab). Without the mirror: at the first step; if the line never comes: after ~100 s (`Source` = `game-log` / `first-step` / `timeout`) |
| `ServerStoppingEvent` (`Step`, `Reason`) | `ServerStoppingEvent` | on Ctrl-C/SIGINT (also SIGTERM/SIGHUP/SIGQUIT), or the game's `Trigger gameflow shutdown` line; then every mod unloads in reverse order (`OnUnload`) |
| `ModReloadedEvent` (`Id`, `Version`, `Ok`, `Cascade`) | – | after a hot reload, cascade included; the new instance receives it |
| `ModDisabledEvent` (`Id`, `Faults`, `Reason`, `CrashReport`) | – | the fault policy disabled a mod (faults.md) |

```csharp
[Subscribe] private void OnStarted(ServerStartedEvent e) => Log.Info($"world live at step {e.Step}");
[Subscribe] private void OnStopping(ServerStoppingEvent e) => SaveMyState();   // still on the tick thread, world intact
```
`Lifecycle.Phase` (`Booting`, `Starting`, `Running`, `Stopping`, client: `Idle`), `Lifecycle.ModsLoaded`,
`Lifecycle.IsServerRunning`, `Lifecycle.StartedAtStep` tell a mod that loads later (hot reload) what it missed.

### How the stop is caught (Wine)
SIGINT reaches the process as a console Ctrl-C (`CTRL_C_EVENT`). Kiln.Host registers its handler
(`PosixSignalRegistration`) at the first server step, after the game registered its own, so Kiln's runs first. It
asks the tick thread to post ServerStopping and unload the mods, waits for that (at most `mods.stop_timeout_ms`,
default 5000 ms), and lets the signal through to the game, which then logs `Trigger gameflow shutdown, exit: Ctrl_C`
and saves. Lab log (SIGINT via `tools/lab/lab.sh stop`):
```
[I 00:37:03.937] [host] lifecycle: SIGINT received; stopping mods on the tick thread (up to 5000 ms) before the game shuts down
[I 00:37:03.944] [mod:sample-lib] lifecycle ServerStopping at step 4123 (SIGINT); tick thread True
[I 00:37:03.946] [host] lifecycle: server stopping (SIGINT, step 4123): 5 mod(s) notified and unloaded in 2.8 ms
[I 00:37:03.946] [host] lifecycle: mods stopped 9 ms after SIGINT; the game continues its shutdown
[I 00:37:03.987] [host] lifecycle: the game began its shutdown ('[app] Trigger gameflow shutdown, exit: Ctrl_C')
```
If no signal reaches Kiln (the game stops some other way) the game's own shutdown line starts the same sequence at
the next step, when the world still steps. The game's final save comes after ServerStopping (Kiln.Saves posts its
shutdown save event right after it).

### On a client
**Mods load in the game's menu** (like Forge loading mods at start-up): kiln.ui's UI tick (`kiln.ui.tick`,
the game's UI frame, which runs in every menu) makes Kiln.Host load the mods once the game's UI is up, before any world
exists, so a mod can put entries into the main menu (`Ui.Menus`, docs/kiln/ui.md). On a client, **`OnLoad` can run
before any world exists**: register things there (content definitions, menu entries, key bindings, windows, configs,
network channels, event handlers and game hooks, natives), but do world work in the world/server lifecycle events
(`ServerStarted` for a hosted world, `Client.Tick` / `Client.State` for the client world). Calls that read or write a
world (e.g. Content.Set or other world services) answer "wrong thread" / "unavailable" in the menu. Subscriptions and
native registrations do not: see [Which thread runs OnLoad](#which-thread-runs-onload). In the menu there are no mod ticks
(`Context.Tick`), `Scheduler.Post` / `await NextTick()` work waits for the first world step, and the control folder
is polled from world steps only; Kiln's service tick (queued events, config watchers) runs about 30 times a second.
Without kiln.ui (or with `KILN_NO_MENU_LOAD=1`) mods load at the first world step as before. Dedicated servers are
unaffected.

**The files are read ahead (since 0.2.0-dev.29.16).** That first UI frame (or the first server step) is where Kiln.Host
reads each mod's layout stamp and assemblies and the CLR maps Kiln.Game and Kiln's shared assemblies. On a hard disk
the game is loading its menu from, one player's kiln.log showed 1.56 s between the start of a mod's load and its
OnLoad, of work that takes about 20 ms with the files in memory. So at boot a background thread reads those files
once (each admitted mod's stamp, assemblies and symbols, this build's Kiln.Game, the shared assemblies the early
services, the mods and the first service tick load) and throws the bytes away; the load then finds them in the
system's file cache. Nothing else moves: no assembly loads early, the load order, checks and log lines are as before.
When `kiln/chain.ini` `[late]` names DLLs, the reading starts after they are loaded (since 0.2.0-dev.33.36).
kiln.log: `prefetch: N file(s), X MB of the mods' and Kiln's assemblies read in T ms on a background thread`;
`KILN_NO_PREFETCH=1` turns it off. Each mod's line says where its load time went:
`mod <id> <version> loaded in T ms (layout check A ms, assemblies B ms, OnLoad C ms)` (OnLoad includes the
registration of its event handlers).

Without the menu load, mods load at the first step of either the hosted server world or the client world (in game). While the client
hosts, the server world drives the mods (services and `Context.Tick` on the server thread, as in a dedicated
server); otherwise the client world does (main thread). Never both at once. A hosted session's server world start
fires ServerStarting + ServerStarted (`Source` = `world-started`); its destruction fires ServerStopping
(`Reason` = `world-stopping`, on the destroying thread, world intact). Side "server" mods load at each hosted world's
first step and unload after its ServerStopping; client and both mods stay loaded (`Lifecycle.Phase` = `Idle` between
sessions). Clear per-world handles and queued actions at `ServerStoppingEvent`. A `both` mod can serve several
worlds without another `OnLoad` or `OnUnload`. If `world.lifecycle` is unavailable, Kiln can detect the stop late,
after the world is gone. It unloads the old server mods on the next hosted start or a client step without a live
server, without posting `ServerStoppingEvent`. Reset state on each new server start too. See [Mods and sides](../client.md).

### Which thread runs OnLoad
| Where | `OnLoad` runs on | The server world steps there? |
|---|---|---|
| dedicated server | the server world's thread, at its first step | yes |
| game client, mods loaded in the main menu (the default) | the game's UI (main) thread, before any world | no |
| game client without the menu load (`KILN_NO_MENU_LOAD=1`, no kiln.ui) | the first world step's thread: the hosted server world's, or the client world's (the main thread) | only when that is the hosted world |
| side `"server"` mod on a client | the hosted server world's thread, at its first step | yes |
| hot reload | the thread processing the request, including the UI thread in the menu | only during a server step |

A reload runs `OnUnload` on the same thread as the replacement's `OnLoad`. Register handlers in `OnLoad`.
Use `ServerStartedEvent` or a running server tick for server work. A successful `Game.IsTickThread` check
alone says nothing about whether a server world exists.

`Game.IsTickThread` is true in all of them: Kiln.Host runs the mods there, so tick-thread APIs are allowed. But the game's
hooks (Kiln's links into the server world's code) go in only on the server world's own thread. **Since 0.2.0-dev.32.37,
every event subscription and native registration is accepted on all of these threads.** Off the server world's thread,
the handler or native is in at once, and its link into the game waits. It goes in at the first step of a world the client
hosts, on that world's thread, before any mod code of that step runs: before the side `"server"` mods load, before
`ServerStartingEvent`, task continuations and the mods' `Pre`. The links go in in the order the mods made them. This
covers `SpellEvents.OnCastStart`, `OnCastReady`, `OnCast`, `OnImpact`, `Combat.OnRelease`, `OnCost`, `OnRegen` and `OnDamageCalculated`, `Abilities.OnDamage`,
`Abilities.Natives.Wrap`, `Attach`, `Register` and `RegisterSync`, and a mod's `[ImpactNative]` methods.

- What is off on the game build still throws at once (`KilnUnavailableException`), on both sides.
- `NativeAttachment.State` says `Pending` while an attachment waits, and `Abilities.Natives.StateOf` says
  `NativeState.Waiting` for a waiting native.
- A link the game refuses when it goes in is logged with the API's name, and an attachment's or native's refusal goes to
  the mod's log.
- A link goes in once and stays for the process, as on a dedicated server: leaving to the menu and hosting another world
  needs nothing again (Kiln puts the natives into each new world's registry itself). A link made in the menu after that
  waits for the next hosted world.
- A mod that unloads (or is reloaded) before its links went in takes them with it: nothing of it goes in later, and its
  handlers are not kept alive.
- A joined game runs no server world, so its links wait there, harmlessly, until the player hosts one.
- Not deferred: `Abilities.Programs.Register`. It answers with the verifier's result and the program's id
  at once, so it needs the server world's thread: off it, it throws `InvalidOperationException` that says so. On a
  client, register programs from `ServerStartingEvent` (each hosted world; the mod's natives from its menu `OnLoad` are in
  by then), or ship them as assets, which need no thread.
- kiln.log: `subscriptions: N link(s) made off the server world's thread went in at its step (...)`.

Before 0.2.0-dev.32.37 these calls threw "... must be called on the tick thread" or "not on the tick thread" in a client's
`OnLoad`, and the mod failed to load. A dedicated server's `OnLoad` always worked, so labs could not catch it.
(`[ImpactNative]` methods failed with "registering its [ImpactNative] natives threw".) The fix is in Kiln: a mod
written for 0.2.0-dev.32.36 does not need to post its subscriptions with `Scheduler.Post`.

## OnBoot, before the game starts (since 0.2.0-dev.28)
A mod whose `kiln.mod.json` says `"boot": true` (or `"required"`) gets `Mod.OnBoot(BootContext)` first, on a dedicated
server or a game client (since dev.29 on clients). It runs once on Kiln's boot thread before the game's entry point, long before `OnLoad` and the
events above. It runs on a **throwaway copy**: Kiln loads the mod's assembly on its own, calls `OnBoot` on a fresh
instance and unloads it again. The instance that then gets `OnLoad` is a new one; fields and statics set in `OnBoot` are
gone. What `OnBoot` staged with `BootDefinitions` is in the game by then, and `Mods.BootState(id)` says how it went
([onboot.md](onboot.md)).

- A **hot reload** of a boot mod runs `OnLoad` only. Its boot content stays as the start committed it. `Mods.ReloadAsync`
  of a loaded boot mod is refused (`RestartRequiredBoot`); unloading it and loading it again works while its files are
  as the start read them. A changed file of the mod's folder, or a changed value of a config its `OnBoot` read, is
  refused with `RestartRequiredBoot` and the changes named, until the game is restarted
  ([onboot.md](onboot.md#after-a-change-restart)).
- `Blocks.Find` sees the mod's committed boot blocks from the commit on: in `OnLoad`, and after an unload.
- `BootDefinitionsCommittedEvent` comes after each such load, at Kiln.Blocks' next step; also for a mod whose `OnBoot`
  staged nothing, with no definitions.

## The Mods API (Forge's `ModList`)
```csharp
foreach (var m in Mods.All) Log.Info($"{m.Id} {m.Version} {m.State} {m.Error}");   // loaded first, in load order
if (Mods.IsLoaded("sample-lib")) …
var lib = Mods.Get("sample-lib");          // ModEntry: Id, Name, Version, Side, State, Error, Dependencies, LoadIndex, Info
var s = lib!.Stats;                        // Steps, TotalMs, PreMsPerStep, PostMsPerStep, MaxMs, Faults, RecentFaults, LastFault…
Mods.Current;                              // the calling mod
Mods.Side;                                 // Server / Client
var r = await Mods.ReloadAsync("my-mod");  // also UnloadAsync(id), LoadAsync(folder): run at the next step
```
`ModState`: `Pending`, `Loaded`, `Disabled` (fault policy), `Failed` (with `Error`), `Skipped` (other side,
`.disabled`), `Unloaded`. `Mods.BootState(id)` (any thread) is a boot mod's part in this process's boot generation:
`BootModState`, its committed definitions and its issues ([onboot.md](onboot.md#afterwards)). `ModInfo` (on `Context.Info` and `ModEntry.Info`) carries the whole manifest: side,
authors, description, license, url, apiVersion, dependencies, exports, features, `Advanced`.

## A mod that crashes the start (since 1.0)
Before a mod's start code runs, Kiln writes down which mod is starting, and takes the note away when the start returns.
This covers .NET mods (`OnGameTree`, `OnBoot`, `OnLoad`), native mods, Enshrouded ModLoader DLL mods, Greeneye, EMF (each DLL
mod and each Lua script), Flame, Shroudtopia, Shroudlink and SET. What a start that did not return leads to:

- **Kiln saw the game crash:** the next start leaves the mod out: "skipped, the game crashed while it was starting". That is
  an exception nobody handled, in native code or in .NET, on any thread.
- **Kiln saw no crash** (a power cut, a killed process, a game closed while it loads, `abort`, `Environment.FailFast`, a stack
  overflow): the next start tries the mod once more. Cut off again, it is left out: "skipped, its start was cut off twice (the
  game crashed, was closed or was ended)".
- A changed file, or one press of **Try again** (launcher or Mods page), brings the mod back.
- **A mod is never skipped when a world would lose things for it.** If a world on this side was last saved with placed things
  of the mod, or of a mod that needs it, that get no stand-in ([gamedata.md](../services/gamedata.md)), it is started all the
  same; the log and the launcher name the world and the things.
- Only the mod whose own start was running counts. A crash on the thread of one start is that start's; when starts ran on two
  threads and the crash was on another, or was not seen, each of them counts: Kiln cannot tell which one it was.
- A loader that starts other mods from inside its own start (EMF's Lua host) is skipped only when it had written those
  starts down.
- A skipped .NET mod is `ModState.Skipped` with that text in `Error`, and a mod that needs it is skipped with it. What they
  changed and saved in a world waits for them.
- A start that returned, also by throwing, is not this: such a mod is `Failed`, as before.
- The list is each game folder's own, one for the client and one for the server, and nothing about it goes over the
  network.

```csharp
// every loader's skipped mods on this side, not only .NET mods
foreach (var skipped in Mods.SkippedStarts)
    Log.Warn($"{skipped.Name} ({skipped.Loader}) skipped since {skipped.Since:u}");
// take one off the list: it starts at the next start of the game; a .NET mod can be started at once with a reload
if (Mods.SkippedStarts.FirstOrDefault(s => s.Id == "my-mod") is { } held && Mods.TryAgain(held.Kind, held.Id))
    Mods.Reload(held.Id, result => Log.Info(result.Message));
```

## Inter-mod messages (Forge's InterModComms)
```csharp
// receiver (in OnLoad)
Context.Messages.On("register-recipe", m => Register(m.PayloadAs<RecipeSpec>()!, from: m.Sender));
// sender (any thread)
bool sent = Mods.Send("crafting-lib", "register-recipe", new RecipeSpec(…));
```
- Delivered on the tick thread at the receiver's next step, before its Pre handlers, in the receiver's context
  (its exceptions count as the receiver's faults).
- A message waits (at most 256 per receiver, oldest dropped) until a handler for its method exists;
  `Context.Messages.Take(method)` polls instead.
- Dropped when the receiver unloads, and when the sender unloads (its payload may hold its types).
- Payloads: BCL types, Kiln types, or types from an assembly the receiver exports. A type private to the sender is
  only visible as `object`.

## Hot reload
Control folder (`kiln/control/<name>.cmd` → `<name>.result.json`), or `Mods.ReloadAsync`:
| Command | Does |
|---|---|
| `mods` | every mod: id, version, state, error, side, load index, dependencies, exports, faults, ms/step |
| `load <folder-or-file>` | load a folder or `.kiln` filename under `kiln/mods/` (retries mods that failed for want of it) |
| `unload <id>` | unload it and its dependents (reverse load order) |
| `reload <id>` | dependents unload, the mod reloads from disk, everything loads again; package lookup uses its manifest id, even with a versioned filename |
| `reload-test <id> <n>` | n reloads, one per step (auto-run tests paused), then a leak check |
| `test <id> [filter]` | run its `[KilnTest]` methods (testing.md) |
| `gc` | full collection; how many unloaded mod contexts are still alive |

`Mods.ReloadAsync` and `Mods.UnloadAsync` complete once Kiln.Host has finished reloading or unloading the mod. A mod's
data packs (`content/*.json`) are re-applied by `kiln.content` on its next world tick (`ContentReadyEvent` with `Reload`
true, or `Content.OnReady`), not before those tasks return; items the mod added stay registered and keep their names
until the server or game restarts so saved stacks stay valid ([content.md](../services/content.md#reloads-and-edits-020-dev3113)).

Kiln watches `.kiln` files in `kiln/mods/` and enabled profile package locations. A replacement is validated and read into
memory before the running mod retires; the accepted snapshot is used throughout the reload, even if another update
arrives meanwhile. A corrupt replacement leaves the running instance intact and reports its reason in the log and,
on clients, a toast. `.kilnpack` files are modpacks, not mods, and are never watched as mod packages. Folder installs
still win a same-id conflict, including when a folder arrives after startup. Existing boot/side restart requirements
still apply. Updates preserve configuration and mod data; only the host's content-cache subtree is replaced.

A `reload` checks the new `kiln.mod.json` of the mod and of its dependents before anything unloads (since 0.2.0-dev.33.23). When
this process can never load one of them, the reload is refused and the running versions stay loaded: a file that does not
read, an `apiVersion` or `kiln` range this Kiln is not in, or a `features` name that is off or depends on the session. The
reply gives the reason, and says so when a restart of the game or server clears it. A missing dependency, an
incompatible mod, and an `OnLoad` that throws are found after the unload, so they leave the mod unloaded. Fix the
new version, then use `reload <id>` again. A `features` name that a dependent needs and another mod of the same reload
registers is also left to the load. The dependent then stays out, and the reply says so:
`reloaded engine, but not all dependents came back: ui`. `reload ui` loads it once `engine` runs. An update of a `.kiln`
package that was refused because of a dependent package is tried again by itself when that dependent's package changes or
is removed.

A dependent whose folder or package you deleted while it ran does not hold up the reload. It unloads with the others and
stays unloaded, and the reply says so: `reloaded engine 1.1.0 with ui; extras stays unloaded: its files are gone from disk`.
When the files of the mod you reload are gone, the reload is refused and the running version stays.

After every unload Kiln flushes the framework's process-wide caches that can hold a mod's types (System.Text.Json
type metadata of shared options such as `JsonSerializerOptions.Default`, reflection-emit accessors; the runtime's
hot-reload `ClearCache` handlers). Without that, a mod serializing its own types with the default options never
unloads. What a mod must still release itself: threads, timers, sockets, files, static references held by *other*
(non-mod) code.

Code of a mod that outlives its unload still runs: its own thread, a timer, a `Task.Run`, or the rest of an `await`
that finishes after the unload. When that code calls Kiln, it makes a *late call*. Since 1.0 a Kiln member that keeps
something for its calling mod does nothing for a late call: it changes nothing, registers nothing and throws nothing, and it
returns what it returns when there is nothing to do (`false`, `null`, an empty result, `Ok = false` with a reason). So a
leftover thread never changes what the next load of the same mod sees after a `reload`. Kiln logs one line per mod and member, for example
`my-mod: Hud.Show was called after the mod unloaded, so it did nothing`, so you can find the code that outlived the unload.
Stop such code in `OnUnload`: cancel your loops, dispose your timers and watchers, and end your threads
([KILN106](analyzers.md#kiln106) points at the ones it can see). Kiln cancels the mod's own Kiln tasks for you
([tasks.md](tasks.md)). Calls made in `OnUnload` itself still act, and what they register is removed right after it. A
handle that a late call returns (an affix pool of nothing defined, a refused `RegistryChange`, a `Systems.Wrap` that was
not made, a component watch that has ended) never throws later: each of its members answers "nothing".

Some calls that do one thing and keep nothing still go through, or throw off the tick thread, as before 1.0: one spawn, one
block or water edit, one item moved, equipped, renamed, changed or upgraded, a buff, a station's start or stop, a pet request, the
preferred respawn altar, a load or unload of another mod, and setting the time of day, a one-off weather change or a game
setting. Don't count on Kiln to stop those. A held clock speed or held weather is not one of them (since 1.0): it is the
mod's own, an unload ends it, and a late call takes none.

Kiln can still run some of your code after `OnUnload` returns, while it takes the mod down (the rest of a Kiln task it
cancelled, a `finally`, something it disposes). A call from that code gets every check 0.2.0-dev.33.23 made for it, in the
same order, and each one throws as it did then: a wrong argument, a name already taken, a missing capability, a call off
the tick thread, "the mod is unloading" (for example `Registries.Change` throws that the mod retired, `Attachments.Watch`
that it requires a live Kiln mod context). When the checks pass, a member that would change, register or send something
does nothing instead, and Kiln logs one line per mod and member. A refusal that only Kiln's native code makes is not
repeated.

What is kept with the world or a player, and what a player would lose, are the exception. `RuleZones.Set` and `Remove`
and `AltarClasses.Set` and `Remove` still act from that code, so a zone your mod takes away as it unloads is gone from the
world. `Items.Give`, `GiveOrDrop`, `Take` and `Replace`, the water writes (`Items.Fuel.Set`, `Add`, `Fill`, `FillAll`,
`SetAll`), an item's power and armor, and which gear a player shows still act from that code, so what your mod hands back
as it unloads arrives. `Set` and `Remove` on `WorldData`, `PlayerData`, `CharacterData`, `CharacterData.Carried` and
`EntityData`, `EntityData.Clear`, and `OwnedEntityRecords.Create`, `Update` and `Delete` still save from it too, so nothing
written there is lost and what you delete there stays deleted. The value is stored as JSON
at once, and what you read there is a copy: change it and `Set` it again to save it. Once a later load of the mod has
started, its data wins and the old instance writes and deletes nothing, also after that load has unloaded in its turn.
`CharacterData.MigrateFromPlayerData` moves nothing from that code: the value stays where it was, and the next load moves it.

A *loaded* mod may call Kiln from its own thread, a timer or the rest of an `await` too, where the member allows it. Since
1.0 what such a call adds belongs to your mod and is removed when it unloads; before, Kiln kept it as its own (`kiln`)
until the game closed. What players and server owners saved under the old name still counts: a window's place, a theme the
player picked, a permission given for `kiln.command.<name>`. A quest, quest NPC or dialogue defined that way keeps its plain
id (`x`, not `<mod>:x`), because players' progress is saved under it.

## Per-world config (`WorldConfig<T>`)
Settings that an admin tunes for each world: one file per world, in the world's folder next to `WorldData`
(Enshwick's per-world `settings.toml`). The class is the same kind as for `Config.Register` (comments, ranges, enums,
sections; see [config.md](../config.md)).
```csharp
public sealed class ShopRules
{
    [Comment("Gold a new character starts with, in this world."), Range(0, 100000)]
    public int StartGold { get; set; } = 50;
    [RequiresRestart] public int Slots { get; set; } = 4;
}

public sealed class ShopMod : Mod
{
    public override void OnLoad()
    {
        var rules = WorldConfig<ShopRules>();           // the same as Config.RegisterWorld<ShopRules>()
        rules.Changed += e => { if (e.Source == ConfigChangeSource.World) Log.Info($"now {rules.WorldId}: {rules.Value.StartGold} gold"); };
    }
}
```
- **File:** `kiln/data/worlds/<world id>/config/<mod id>-world.json` (a second one, `WorldConfig<T>("name")`:
  `<mod id>-<name>-world.json`). Kiln writes it from the class when the world has none. `ConfigFile.FilePath` and `.WorldId`
  tell which one is open. Saves.Backup does not copy these files; they are settings, not world state.
- **Values follow the world.** On a dedicated server there is one world and the file is read at `OnLoad`. A game client hosts
  one world after another: when the next one opens, the old values are put away (its file keeps them), the new world's file
  (or the defaults, and a new file) takes their place, and `Changed` fires with `Source == ConfigChangeSource.World` for every
  entry whose value differs. That happens before `WorldLoadedEvent`, so read `rules.Value` there. While no world is open
  `Value` holds the defaults (in memory; nothing is written).
- **A new world** has no id until its first save. The config runs on the defaults, `Set` works in memory, and the file is written
  with the id.
- **Edits** of the file while the world runs are picked up like any config (file watcher, five-second poll), `Source == File`.
  `[RequiresRestart]` entries wait for the next time this world opens, as Enshwick's settings do.
- `[Synced]` entries reach Kiln clients like those of a server config. `Config.All` and `Config.Schema()` (what the dashboard reads) list the
  config with `perWorld: true` and `world: <id>`. There is no offline schema snapshot for the launcher: the files of a world do not exist before it does.
  (`config/schema/` in the world's folder is Kiln's own record, [config.md](../config.md#per-world).)
- A world's file is not removed when the mod is.

Lab: `mods/tests/settings-test` ran on a lab server (a new world, with no id when the mod loaded): the config bound to the world
when the game gave it its id, one world closed and another loaded on Kiln.Saves' lab hooks (the order a hosted game runs, as
`world-switch-test` plays it), the first world's values came back from its file, and an edit of the file applied 3 steps later
(the watcher works under Wine). Not yet run in a game client: hosting a second world after the first.

## Mod texts (locales)
A mod ships its strings in `locales/<language>.json` beside `kiln.mod.json`, in a folder or inside a `.kiln` package. `Mod.Text` and `Context.Locale` read the installed content and answer in the language of the game. Packages use the immutable [`Context.Files`](mod-files.md) snapshot; folder locales retain their existing filesystem and linked-file behaviour. Package locale files change on mod reload; calling `Locale.Reload()` alone only re-reads the current snapshot.
```json
// locales/en.json                      // locales/de.json
{ "greeting": "Hello {name}",           { "greeting": "Hallo {name}",
  "shop": { "buy": "Buy ({0} gold)" } }   "shop": { "buy": "Kaufen ({0} Gold)" } }
```
```csharp
Log.Info(Text("greeting", new { name = player.Name }));      // Mod.Text(key, args), on the tick thread or any other
var german = TextIn("de-de", "shop.buy", 12);                // a language you chose yourself (a player's own setting)
var l = Context.Locale;                                      // Languages, Keys, Has, TryGet, Missing("de"), Reload()
```
- **Files:** one JSON object per language, named by the language tag (`en`, `de`, `pt-BR`, `zh-CN`; case and `_` do not matter).
  Comments and trailing commas are fine. Values are strings; a nested object makes dotted keys (`shop.buy`).
- **Placeholders:** `{0}`, `{1}` for positional arguments; `{name}` for a named value (one object such as `new { name = "Ada" }`, or
  one dictionary); `{count:N0}` for a number format (always the invariant culture, so every server writes numbers alike);
  `{{` and `}}` for braces. A placeholder without a value stays as written.
- **Which text:** the file of `Game.Language` (`de-de`), then its main variety (`de`), then English (`en`). A few languages look
  in a close relative first: `es-mx` tries `es-419`, `nb` and `no` try each other. `ModLocale.LookupOrder("es-mx")` gives the list.
  A key no file has comes back as the key (so the gap shows on screen) and is logged once.
- **`Game.Language`:** a dedicated server says `en-us`, always. A game client says the language of the game's texts as
  kiln.ui reads it from the game (`de-de`, `pt-br`, ... the game's own keys), `en-us` before the game's UI has drawn a frame or
  when this build cannot tell. It is read when asked, so a player who changes the language sees the new one at the next call.
  **Not yet seen in a game client** (the client checklist has it).
- **One player's language:** since 0.2.0-dev.33.23, a server mod can use the
  [player's language](../services/players.md#a-players-game-language). Here `player` is the player's entity ID.
  ```csharp
  var reply = TextIn(Players.LanguageOf(player) ?? "en-us", "shop.buy", 12);
  ```
- **Translators:** `Context.Locale.Missing("de")` lists the keys English has and German lacks; `kiln lint` says the same
  ([KL212](lint.md#kl212-locale-key)). A translation can be late: its player reads English meanwhile.
- A mod's items, talents and other block texts have their own per-language fields (`Texts`); this is for the strings your code shows.
- **Settings:** keys under `config.` name and describe your config's settings in Kiln's Settings form, in the language of Kiln's menu
  ([config.md](../config.md#settings-in-the-players-language)).

| Other loader | Kiln |
|---|---|
| ShroudForge `locales/*.json`, `shroudforge.i18n.get(key)`, `shroudforge.locale()` | `locales/*.json`, `Mod.Text(key, args)`, `Game.Language` |
| Enshwick `src/texts.toml` (a table per language, `en` fallback), `i18n::language()` | `locales/*.json` (a file per language, `en` fallback), `Game.Language` |

## Status lines (`StatusLines`, in Kiln.Ui)
What a mod says about itself where an admin or a player looks it up. A toast is gone in seconds and a HUD line is always on
screen; a status line is read when someone asks (Enshwick's `add_status` and the `enshwick status` summary).
```csharp
StatusLines.Add(() => $"{_merged} zones merged, {_seams} seams");   // a source: Kiln calls it only when someone looks
StatusLines.Set("state", "waiting for the world");                  // or push a text; an empty text removes the line
```
- **A source** runs only when the status is read, as your mod: on the thread that calls `Lines`, `All` or `Summary`, and on a
  worker thread for the menu and the dashboard. Keep it quick; read fields or atomics the tick thread wrote; touch no game
  state. A source that throws shows nothing and is logged once. Several lines are fine (`\n`); empty ones are dropped. A line
  has an id within your mod: the same id replaces it (ids over 64 characters warn once and are kept as asked).
- **Where it shows:** the **Mods** tab of Kiln's menu on a client (under the table, refreshed about twice a second);
  `StatusLines.Summary()` as text, `StatusLines.Lines(modId)`, `StatusLines.All()`; `StatusLines.WriteToLog()` for a server's log;
  `kiln-admin`'s `mods` operation adds a `statusLines` list per mod for the dashboard.
- **The menu and the dashboard never wait for a source.** They show the lines read last and start one refresh on a worker, so a
  new or changed line shows a moment later, and the first look after a pause shows the previous lines (the very first, none):
  look again. Setting a line every tick starts at most ten refreshes a second. A source that hangs freezes the lines of every
  mod in the menu and the dashboard at their last value until it returns.
- Lines go with the mod that added them. The registry works on a dedicated server too: nothing in it draws.

## Pacing (`Pacing`)
Where the engine waits and how many worker threads it starts (Enshwick's `pacing`): a mod uses them to make the game use less CPU.
```csharp
Pacing.OnServerWait((ref long ns) => { if (ns == Pacing.ServerOnlineWaitNs) ns *= 2; });   // fewer passes between steps
Pacing.OnLoopWait((in LoopWait w) => { /* sleep up to w.LeftNanoseconds when w.Milliseconds == 0 */ });
if (!Pacing.Available) Log.Info("this build's waits are not known: the handlers above are never called");
```
- **What runs where:** handlers run inside the game's loops, on the thread that waits, as often as it waits: keep them short, take no
  locks, call no game API, and expect several threads at once for a loop wait (a lab server's loops made over 100,000 waits a
  second, almost all of them the 0 ms polls below). They run in the mods' load order, each on the last one's answer. A handler that
  throws three times in a row is removed (logged).
- **Loop wait** (`OnLoopWait`): the event loop is about to wait on its handles. `Milliseconds` is the time left to its deadline in whole
  milliseconds, truncated; with less than a millisecond left the game waits 0 ms, again and again, until the deadline passes, which is
  the polling a handler can replace by one sleep of up to `LeftNanoseconds` (never past it: the game still does its own wait and sees every event).
  With no deadline `Milliseconds` is `int.MaxValue` and `LeftNanoseconds` is `long.MaxValue`. The handler cannot change the wait.
- **Server wait** (`OnServerWait`): the server loop picked its wait between two passes: `Pacing.ServerIdleWaitNs` (40 ms) with nobody
  online, `ServerOnlineWaitNs` (1 ms) with players, `ServerSlowWaitNs` (0.1 ms) after a pass longer than 14 ms. Change it with `ref`. The
  loop still wakes for an event and for its own timers; what handlers leave is clamped into `Pacing.ServerMinWaitNs` (0.1 ms, the game's own shortest: 0 would spin the loop) to `Pacing.ServerMaxWaitNs` (1 s), and a negative value leaves the game's pick. With nobody
  online a pass is the wait plus the step itself, so doubling the idle wait roughly halves the step rate. A longer wait with players online
  means fewer passes between the simulation steps and up to that much more latency for what arrives between them.
- **Worker caps** (`CapTaskWorkers`) cannot be set by a Kiln mod. The task system sizes its pools when the game starts, before the first server
  step, and a mod loads at that step: the call returns false (`Pacing.TaskWorkersStarted` is true) and logs why once. What caps the pools on a Kiln
  server is a file the operator writes, `kiln/config/kiln-pacing.json` (in the profile's config folder when a profile is active), read at boot:
  ```json
  { "taskWorkers": { "default": 4, "background": 3 } }
  ```
  or `{ "taskWorkers": 4 }` for both. A cap is the most workers a group starts with, besides the main workers the default group always adds (a lab server
  with 16 CPUs went from `Group 'Default' Worker:10 Main:2` and `Group 'Background' Worker:8` to `Worker:6 Main:2` and `Worker:3`; the ECS task queue,
  sized from the default group, went from 8 to 6). It applies at the next start. The lowest cap of every setter wins.
- **Which places exist** is a fact about the game build: `Pacing.Sites` says which Kiln found (`PacingSites.LoopWait`, `MessageWait`,
  `ServerWait`, `TaskWorkers`); a handler's `Found` says whether it will be called. A dedicated server has `LoopWait | ServerWait | TaskWorkers`;
  a client adds `MessageWait` (its loop's second wait, on handles and window messages) and has no worker caps. Kiln finds them with byte patterns
  in its symbol database (`sigdb/symbols/server.d/pacing.json`; how they were found: docs/re/pacing.md), so a game update that changes that
  code makes `Sites` shrink, never crash: `Pacing.Available` is false and the handlers are never called. A hook goes into the game only when a mod
  registers a handler for its place, and stays in; with no handler it costs a flag check, and with none registered the game's code is untouched.
- **Next to Enshwick's own loader** (kiln-enshwick hosting an Enshwick mod that paces the same places): both run. Kiln's hook goes in at the
  first handler, later than Enshwick's, chained over it. Started the other way round (`"start": "ready"` in `kiln-enshwick.json` with a worker cap
  in `kiln-pacing.json`, so Kiln's hooks are in first) Enshwick's loader no longer finds those places and its mods are told so; nothing else
  breaks (docs/kiln/engines/enshwick.md).
- **Checked in a lab server** (Steam build 26430253, nobody online): a loop-wait and a server-wait handler were called with consistent values;
  a handler that made the idle wait 80 ms gave about half the steps (12.0 Hz against 22.2), 10 ms gave 2.5x (54.8 Hz), disposing it brought the
  rate back (22.0 Hz), and a disposed handler was never called again; the worker caps above; next to Enshwick's optimizer mod too (below). Not run: players
  online (the 1 ms and 0.1 ms waits), a client.
- `set_change` and `change_data` in Enshwick's table are not pacing: they declare changes of vanilla data values (set, times,
  reset, merged across mods). Kiln's counterpart is the typed fields of `Kiln.Content` and, with the reflected-resource work,
  reversible overrides; they are not part of `Pacing`.
