# Tasks: heavy work off the server's tick

A mod's tick handlers, event handlers and commands run on the server's tick thread, and every millisecond they take
comes out of the frame: with players online the dedicated server steps its world up to 60 times a second, so a step has
16.7 ms for the game and every mod together (an empty server makes about 24.5 steps a second). A Kiln task moves the
heavy part of a mod's work (a scan, path finding, a big calculation, file or network IO) onto Kiln's own worker threads,
and hands the result back to the tick in small pieces.

This page is the mod author's guide. The pool's contract (limits, states, configuration, exit) is in
[../services/tasks.md](../services/tasks.md); the world reads are in
[../services/world.md](../services/world.md#world-reads-from-task-threads). The example used throughout is
`mods/samples/FetchNearby`: `/fetch <item> [count]` brings items from the containers near a player into the player's
inventory, with the search for containers in a task.

## Project setup

A mod that runs tasks says so in its project file (`dotnet new kiln-mod` has the `KilnFeatures` line as a comment):

```xml
<PropertyGroup>
  <!-- Kiln's task pool: Kiln does not load the mod where it is off -->
  <KilnFeatures>tasks.pool</KilnFeatures>
  <!-- the task-thread world reads and writes (WorldConcurrent) are in Kiln.World -->
  <KilnServices>World;Items;Chat</KilnServices>
</PropertyGroup>
```

- **`<KilnFeatures>tasks.pool</KilnFeatures>`** puts `"features": ["tasks.pool"]` in `kiln.mod.json`, so Kiln loads
  the mod only where its task pool runs. Without it, [KILN121](analyzers.md#kiln121) warns at every
  `Context.Tasks.Run`, and the mod also loads where `Run` throws `KilnUnavailableException`. A mod that works without
  tasks too asks `Capabilities.Is("tasks.pool")` before it starts one instead.
- **`<KilnServices>`** lists `World` among the mod's services when its tasks read the world (FetchNearby's list is
  `World;Items;Chat`).
- **No experimental opt-in.** Since 0.2.0-dev.30.7, mod API 0.2.16 (no longer experimental).
  The task-thread world reads and writes (`WorldConcurrent` and its types) first shipped in 0.2.0-dev.29.18 under `KILNX003`.
  Neither the mod nor its test project needs that suppression now. Existing `KILNX003` entries in `NoWarn` are
  harmless and can be removed; keep opt-ins for unrelated experimental APIs ([analyzers](analyzers.md#kilnx003)).

## When to use a task

Use one for work that takes long and needs little of the game while it runs:
- a search over many entities (with the [world reads](#reading-the-world-from-a-task));
- path finding, planning, sorting, compressing, hashing;
- reading or writing files, talking to a web service.

Don't use one for:
- a few microseconds of work: the hop to a worker and back costs more;
- work made of tick-only calls (moving items, spawning, chat): it has to run on the tick anyway;
- something that must happen in this very step: a task's result comes back in a later step.

Tasks run on a dedicated server and on a game client, hosting or joined to someone else's server. A task's hops go
back to the world it was started in: the server world from server-side code, the client world (the game's main thread)
from client code ([Which world a hop goes to](#which-world-a-hop-goes-to)).

## Starting a task

`Context.Tasks.Run` starts the work on one of Kiln's workers and returns a `KilnTask` at once:

```csharp
var scan = Context.Tasks.Run("chest-scan", ctx => RebuildIndex(data));                     // KilnTask
var path = Context.Tasks.Run<Route>("path", async ctx => await PlanAsync(from, to, ctx.Cancellation));  // KilnTask<Route>
```

- **The work** is a lambda or method that gets a `KilnTaskContext`. It can be synchronous (with no result) or `async`.
  `Run<T>` with an `async` lambda that returns a `T` gives a `KilnTask<T>`; a synchronous lambda's return value is
  discarded.
- **The name** is what `kiln.log`, the watchdog and the tick statistics show for it.
- **`KilnTaskOptions`:**
  - `new KilnTaskOptions(LongRunning: true)` gives work that runs for seconds or longer, or loops until it is
    cancelled (a queue the mod serves until it unloads), a dedicated thread, so it doesn't hold one of the shared
    workers.
  - `Priority` (`KilnTaskPriority.Low`, `Normal` or `High`) orders the mod's own queued tasks; it never gives a mod more
    than its share.
- **Limits.** A mod runs at most 2 tasks at once on the shared workers (a task waiting at an `await` doesn't count),
  holds at most 1024 tasks that have not ended (`KilnTaskQueueFullException` past that), and runs at most 2
  long-running ones (8 for all mods together by default).

A `KilnTask` is awaitable. It ends `Completed`, `Faulted` (`Fault` holds the exception) or `Cancelled`.

**Results.**
- `await task` gives the result, or throws its fault or `OperationCanceledException`.
- `KilnTask<T>.Result` throws until the task has ended.
- `Wait()` is refused on the tick, on the game's main thread and inside a task: the game's threads never wait for a
  task. Await it instead.

**Cancellation.**
- `task.Cancel()` asks a task to stop. It reaches the work through `ctx.Cancellation`, which a long loop should check
  (`ctx.Cancellation.ThrowIfCancellationRequested()`). An `OperationCanceledException` of that token ends the task
  `Cancelled`.
- Kiln cancels a mod's tasks itself when the mod unloads. When a task's world stops, its hops, posts and
  `NextGateWindow` waiting there end it `Cancelled`; a task that is only computing runs on, and its next hop there ends
  it `Cancelled` too ([A world that stops](#a-world-that-stops)).

**Faults.** An exception that ends a task faults only that task: `kiln.log` says `task '<name>' faulted: ...` once, under
the mod's name. It does not count toward the [fault policy](faults.md) that disables a mod.

**Starting and replacing.** In the example, the command handler starts one search per player, and a new request
replaces the old one:

```csharp
// this player, not whoever has their slot later: the ref says when they left (IsAlive false)
var who = EntityRef.Of(player);
// one fetch per player: a new one replaces the last
if (_running.Remove(player, out var last)) last.Cancel();
var search = Context.Tasks.Run("fetch-search", ctx => SearchAsync(ctx, who, at, info.Id));
_running[player] = search;
_ = DeliverAsync(who, search, info, count);
```

A player's entity id is their slot, and the next player in it gets the same id. So the example keeps the player's
`EntityRef` and checks `who.IsAlive` before it gives them anything or tells them anything: a fetch of a player who left
brings nothing to whoever comes next, and what waited for them goes back to its container.

### A long loop

A loop that computes for seconds, or until it finds something, looks at `ctx.Cancellation` in every round, or every few
thousand rounds when a round is tiny. Otherwise nothing can end it: `task.Cancel()` and the mod's unload only ask.

```csharp
Context.Tasks.Run("count", ctx =>
{
    for (long i = 0; i < combinations; i++)
    {
        if (i % 10_000 == 0) ctx.Cancellation.ThrowIfCancellationRequested();
        Score(i);
    }
}, new KilnTaskOptions(LongRunning: true));
```

Give it an end as well (a limit on rounds or time, and an answer for "not finished"). An endless loop keeps one processor
core busy and holds one of the mod's task slots until the server stops, and the watchdog names it in `kiln.log`.

**Under Wine and Proton, on Kiln before 0.2.0-dev.33.27.** There a loop that only computes can stop the whole game, on
Linux servers and for Linux players: .NET's garbage collection waits for every managed thread, and Wine 11 (GE-Proton 11)
does not interrupt one that never calls into the system. Looking at the token is not such a call. A mod that must run on
those versions also lets go from time to time, at least every few milliseconds of work:

```csharp
if (i % 10_000 == 0) { ctx.Cancellation.ThrowIfCancellationRequested(); Thread.Yield(); }
```

Since 0.2.0-dev.33.27 Kiln makes .NET stop such a thread in the way that works in Wine 10 and later, so the
`Thread.Yield()` is not needed there. On Wine 9 it still is; `kiln.log` says so at the start (`clr: Wine: this Wine is too
old ...`). Windows was never affected.

## What a task may touch

A task's work runs on a worker, not on the tick. What it may call:
- **Its own data, .NET and IO.** Everything that is not the game's.
- **`[AnyThread]` APIs.** Kiln marks the members that work from any thread `[AnyThread]`, for example
  `Players.All`, `Context.Tasks.Run` and `KilnTaskContext.Cancellation`.
- **The task-thread world reads.** [`WorldConcurrent`](#reading-the-world-from-a-task) is made for this.

Everything else that touches game state is the tick's: members marked `[TickThreadOnly]`, and the APIs documented "tick
thread" (`World.Position`, `Items.Read`, `Chat.Tell`, ...). Off the tick they throw
`InvalidOperationException`. Take that work back to the tick ([below](#getting-back-to-the-tick)).

**What may cross between the tick and a task.**
- **Values do.** Pass `EntityId`, `ItemId`, `WorldPosition`, numbers and your own records.
- **Live views of the game don't.** Spans and pointers into component memory, objects the game reuses next step, the
  `ModContext` of an unloading mod: copy what you need on the tick, then start the task with the copy. The example reads
  the player's position on the tick and hands the task the `WorldPosition`.

The analyzers check this at build time:
- [KILN101](analyzers.md#kiln101) reports a tick-thread API used in a task's work.
- [KILN105](analyzers.md#kiln105) reports blocking on a task, a `ToTick()` nobody awaits, a world read or write where
  the task's scope is gone (next section), and a compare-exchange write in tick code, which is always busy there.

### Which mod an any-thread call belongs to

Some `[AnyThread]` APIs tie what they register to the calling mod, so that it goes when the mod unloads:
`Map.DrawCanvas` and `Map.LimitPan`, `PadInput.OnTouchpad`, `PadRumble.Play` and `StopAll`, `GrappleTargets.Subscribe`
and `Readiness`, `Visuals.SetLocalPreview`, `ClearLocalPreview`, `ClearAllLocalPreview` and `EffectiveChanged`, and
`Registries.Outcomes`. On the tick, and in every callback Kiln makes into your mod, the mod is known. Off it (a thread, a
timer, a `Task.Run`, an `await ... ConfigureAwait(false)` continuation of yours) Kiln asks, in this order:
1. **The code that calls.** The mod whose load context holds the calling code. Since 1.0 this also holds for a method or a
   lambda that is nothing but the call (`MapCanvas Make() => Map.DrawCanvas(view)`), in a Release build too.
2. **The framework in between.** When you hand the API itself to the framework (`new Lazy<T>(Api)`, `list.ForEach(Api)`), the
   nearest mod code above it.
3. **The entry the work descends from.** The mod whose callback Kiln was running when the work started: `OnLoad`, a
   `Tick.Pre` or `Tick.Post` handler, scheduled work, a task, a command or config handler, `OnBoot`. It follows a
   `Task.Run`, a `new Thread`, a `Timer` and an `await` the way any ambient value does, and it is the only answer that does not
   read the stack.

A worker started with `Context.Tasks.Run` needs none of this: its segments run as your mod.

When another mod's tick triggers your event, game hook or service callback, the work you start there inherits your
mod's identity. For example, a worker started in your UI callback can call `PadRumble.StopAll()` and stop only your
mod's effects. Outside an active entry, these dispatchers leave the third answer empty, and the code that calls
names your mod.

A [community library](community-libraries.md) keeps its mod identity in a service callback. The callback cannot
use the interrupted tick's permission to start a library operation, even when the same mod owns both. Use your
own eligible tick for that work. Once the callback returns or throws, the interrupted tick resumes with its
original permissions and scheduler.

Kiln's own calls into these APIs name no mod and are not logged. A call of yours that none of the three names is unattributed:
`kiln.log` says `<API>: Kiln could not tell which mod called it` once per API, and what it registered is not removed when
the mod unloads.

## Getting back to the tick

There are three ways back. They land on the tick of the task's world (the server world's tick before the mods' `Tick.Pre`
handlers, or the client world's step on the game's main thread: [Which world a hop goes to](#which-world-a-hop-goes-to)),
in a later step:

| | What it does | Use it for |
|---|---|---|
| `await ctx.ToTick()` | the rest of the method continues on the tick, and stays there (later awaits come back to the tick) until `await ctx.NextGateWindow()` takes it back to a worker | a stretch of tick-only work in the middle of the task |
| `await ctx.OnTick(() => ...)` | runs one function on the tick and gives its result back; the method continues on its worker | one tick-only read or call |
| `ctx.PostToTick(() => ...)` | hands a function to the tick and goes on at once, without waiting for it | telling the tick something; the task still ends only once its posts were applied |

**The budget.** Each world has its own, per step:
- **The server world:** each mod's hops and posts run up to 64 items or 2 ms, whichever comes first, and all mods
  together up to 4 ms.
- **The client world:** 64 items or 1 ms per mod, 2 ms for all mods, because the game's main thread also builds the UI
  and draws.

What doesn't fit waits for the next step; it is never dropped. So hand back small pieces, not one long function.

**When a hop can't happen.**
- **No world of that kind here, and the task has none yet**: the server world in the main menu or on a client joined
  to someone else's server, the client world on a dedicated server, in the main menu or on a loading screen.
  `ToTick`, `OnTick`, `PostToTick` and `NextGateWindow` throw `KilnUnavailableException` (`tasks.pool`) at once, naming
  the world. The task is not cancelled: a world may still come.
- **The task's world has stopped**: the hop ends the task `Cancelled`, as below ([A world that stops](#a-world-that-stops)).
- **The task was cancelled** (`task.Cancel()`, the mod unloads, the world stops): the hop never runs. The await of
  `ToTick`, `OnTick` or `NextGateWindow` throws the task's own `OperationCanceledException`, and so does a new
  `PostToTick` call; a queued `PostToTick` is dropped. The task ends `Cancelled`, `kiln.log` says nothing, and your
  `finally` blocks still run, on a worker. The cancellation comes first: a cancelled task's hop never throws
  `KilnUnavailableException`.
- **The mod unloads in the middle of a loop.** A loop that checks `ctx.Cancellation` and then hops needs nothing
  more: an unload that lands between the check and the hop ends the task `Cancelled` at the hop, as above.
- **Outside the task's work.** A `KilnTaskContext` kept after the task's work returned throws
  `InvalidOperationException`. So does one used while the mod unloads from code that is not the task's own (a raw
  thread, `Task.Run`, code after `ConfigureAwait(false)`): that is a bug in the mod, and it stays loud.

**The example's way back.**
- It tells the player how many containers it searches with `PostToTick`, and goes on at once.
- It hops with `ToTick` to read what the containers hold, because `Items.Read` is the tick's.
- It returns its plan, and the mod's own tick code moves the items:

```csharp
// a word for the player, on the tick when it comes; the task goes on at once
var found = near.Count;
ctx.PostToTick(() =>
{
    if (player.IsAlive) Chat.Tell(player, found == 0 ? $"no container within {Reach:0} m" : $"searching {found} container(s) within {Reach:0} m");
});
if (found == 0) return [];
// the player left during the search: nothing to bring
if (!await ctx.OnTick(() => player.IsAlive)) return [];
// what a container holds is the tick's to read
await ctx.ToTick();
var sources = new List<Source>();
foreach (var container in near)
    if (Items.Read(container)?.Count(item) is > 0 and var has) sources.Add(new Source(container, has));
return sources;
```

**Why the move isn't in the task.** Item moves are two transactions (take, then give), each answered in a later step.
Inside the task, an unload or a world stop between the two would stop the rest of the method from running on the tick
and leave the items taken but not given. The mod's own tick code awaits the task's plan instead
(`sources = await search;`), so a fetch cancelled before the plan moves nothing, and a plan that exists is carried out
on the tick.

## Which world a hop goes to

**A task belongs to the world it was started in**, and `ToTick()`, `OnTick`, `PostToTick` and `NextGateWindow()` go
back there. `ctx.TickWorld` says which:

| Started from | The task's world |
|---|---|
| a dedicated server's tick code (`Tick.Pre`, events, commands, `OnLoad`) | the server world |
| a hosting client's server-side code (its `Context.Tick`, events, chat commands, server-side network handlers, a server mod's `OnLoad`) | the server world (the game's server thread) |
| the game's main thread: `Client.Tick`, `Client.Post`, Kiln's UI callbacks (menu entries, key bindings, value providers), client-side network handlers, `Context.Tick` on a joined client, a client or `both` mod's `OnLoad` in the main menu | the client world (the game's main thread) |
| inside a task | its parent's world (inside a hop, that hop's world; inside a menu hop, the main menu) |
| anywhere else (a window's draw on the render thread, `Task.Run`, your own threads, after `ConfigureAwait(false)`) | the server world, as before |

**The other world, by name.** Each has an overload with a `WorldKind`:

```csharp
await ctx.ToTick(WorldKind.Client);                       // the rest of the method on the client world's step
var picked = await ctx.OnTick(WorldKind.Client, () => _view.Selected);
ctx.PostToTick(WorldKind.Server, () => Chat.Tell(player, "done"));
await ctx.NextGateWindow(WorldKind.Client);               // back to a worker after the client world's next step
```

`WorldKind.Prediction` is not a hop target (`ArgumentOutOfRangeException`). `WorldKind.Menu` is the main menu, not a
world: [Hops in the main menu](#hops-in-the-main-menu).

**Where a hop lands, and what code there may do.**
- **A server-world hop** runs on the server world's tick, before the mods' `Tick.Pre` handlers, as everywhere above.
- **A client-world hop** runs on the game's main thread at the client world's step, before its Pre subscribers (so
  before `Client.Post` work and `Client.Tick` handlers of that step). There:
  - on a client joined to someone else's server, it is the mods' tick: `Game.IsTickThread` is true, as in a
    `Context.Tick` handler there;
  - on a client that hosts, it is main-thread work like a `Client.Tick` handler. The server world's tick-only APIs
    (`Items.Read`, `Chat.Tell`, ...) belong to a server-world hop: `ToTick(WorldKind.Server)`.
- The game's UI is built on that same thread, so mod state you share with Kiln's main-thread UI callbacks needs no lock
  there. A window's draw callback runs on the render thread: hand it a snapshot.

**Sessions.** A task is bound to one session per world kind: the one it was started in, or, when none ran then (the
main menu, a loading screen, `Task.Run`), the first one a hop of it reaches. It never comes back into a later world of
the same kind.

### A world that stops

When a task's world stops (the player leaves, joins another server or quits to the menu):
- its hops, `OnTick` calls and posts still waiting there are dropped, and its `NextGateWindow` there ends: the task
  ends `Cancelled` through its own token, `kiln.log` says nothing, and its `finally` blocks run on a worker;
- a hop it asks for there later does the same;
- a task that is only computing is left alone. If it never hops back (an upload, a file it writes, a result it hands
  over through a field), it finishes;
- a task started later belongs to the new world.

On a client that hosts, the client world stops first and the server world about half a second later, so a client-world
task ends a moment before a server-world one. Client and `both` mods stay loaded through all of it.

**A loop that hops runs once per world.** Start it from code that runs in the world it serves, and start a new one in
the next world:

```csharp
private KilnTask? _overlay;
private uint _overlayWorld;

// a Client.Tick handler (subscribed in OnLoad): each client world starts its own loop at its first step
private void OnClientTick(in TickInfo t)
{
    if (_overlayWorld == Client.ClientWorldSession && _overlay?.State is KilnTaskState.Queued or KilnTaskState.Running) return;
    _overlayWorld = Client.ClientWorldSession;
    _overlay = Context.Tasks.Run("overlay", OverlayLoop, new KilnTaskOptions(LongRunning: true));  // this client world's
}

private async Task OverlayLoop(KilnTaskContext ctx)
{
    while (true)
    {
        ctx.Cancellation.ThrowIfCancellationRequested();
        var marks = ComputeMarks();        // on a worker
        await ctx.ToTick();                // this client world's step: once it has stopped, the loop ends Cancelled here
        _view.Show(marks);                 // the game's main thread
        await ctx.NextGateWindow();        // back to a worker after the world's next step
    }
}
```

A server-side loop does the same from `ServerStartedEvent` (once per hosted world) or the world's first `Context.Tick`.
A loop started from `OnLoad` in the main menu has no world yet: it belongs to the first one its first hop reaches, and
ends with it.

**A loop for the mod's whole life doesn't hop.** It computes or does IO and publishes through state the world-side code
reads, so no world can end it; only the unload does:

```csharp
public override void OnLoad() =>
    Context.Tasks.Run("prices", async ctx =>
    {
        while (true)
        {
            Volatile.Write(ref _prices, await FetchPricesAsync(ctx.Cancellation));   // read in Client.Tick or a UI provider
            await Task.Delay(TimeSpan.FromMinutes(5), ctx.Cancellation);
        }
    }, new KilnTaskOptions(LongRunning: true));
```

**Before client-world hops,** every hop went to the server world. If your client or `both` mod starts a task from
main-thread code (`Client.Tick`, `Client.Post`, a UI callback, `OnLoad` in the menu) and calls the hosted server world's
tick-only APIs after the hop, write `ToTick(WorldKind.Server)`.

### `Client.Post` from a task

`Client.Post` (Kiln.Client: `Client` in `<KilnServices>`) still works from a task, from any thread. It is not a hop of
the task:
- **Not tracked.** The task can end before the work runs, and awaiting the task doesn't wait for it.
- **Not cancelled with the task.** Work handed over before a `task.Cancel()` still runs; check a flag of your own in it
  when that matters. Work of a mod that has unloaded is dropped.
- **Outside the hop budget.** It runs at the next client step whatever it costs: hand over a result, not the work.
- **Its exceptions are the mod's**, not the task's: `kiln.log` says `Client.Post work threw` under the mod's name.
- **Not bound to a world.** In the main menu it waits until a world runs, and work handed over in a world's last frame
  runs in the next world.

Use `PostToTick(WorldKind.Client, ...)` when the task should track it. Don't `await Client.NextTick()` inside a task: the
rest of the method would run on the main thread, outside the task, and a dropped post would leave the task waiting for
good. [KILN105](analyzers.md#kiln105) reports it; write `await ctx.ToTick(WorldKind.Client)`.

### Hops in the main menu

Since 0.2.0-dev.30, a task on a game client can also hop to the **main menu**, where no world runs (the title screen,
and the stretch between leaving one world and the next one's first step):

```csharp
// a client mod's OnLoad runs in the main menu: fetch the news off the main thread, show it on the UI frame
public override void OnLoad() =>
    Context.Tasks.Run("news", async ctx =>
    {
        var news = await FetchNewsAsync(ctx.Cancellation);     // on a worker
        await ctx.ToTick(WorldKind.Menu);                      // the game's UI frame, while no world runs
        _panel.Show(news);                                     // main-thread UI work
    });
```

`ToTick(WorldKind.Menu)`, `OnTick(WorldKind.Menu, ...)` and `PostToTick(WorldKind.Menu, ...)` work as the world
overloads do, with these rules:
- **Where it lands.** On the game's UI frame (the game's main thread), about 30 times a second, only while no world
  runs. Menu hops have their own budget: 64 hops and 1 ms per mod, 2 ms in all per frame; the rest waits for the next
  frame and is never dropped.
- **What code there may do.** Only APIs that work on any thread and the game's main-thread UI APIs (Kiln.Ui's menus,
  pages, values). `Game.IsTickThread` is false there, and a world API (anything tick-only: `Items`, `Chat.Tell`,
  `Spawn`, ...) throws `InvalidOperationException` saying it was called in a menu hop.
- **One menu stretch is one session.** A menu hop still waiting when a world starts (the player hosts or joins) is
  dropped and ends the task `Cancelled` through its own token, quietly, as a world's stop does for its hops. A task bound
  to one menu stretch never hops into the next one: back in the menu after a world, its menu hops end it `Cancelled`.
  A world hop never runs in the menu either (a world's stop ends them, as above).
- **No menu, no hop.** While a world runs, and on a dedicated server, a menu hop of a task that is not bound to a menu
  stretch (one started in the world, or off the main thread) throws `KilnUnavailableException` naming `tasks.pool` at
  once, and the task stays usable. A task started in the menu is bound to that stretch: its menu hops after it end it
  `Cancelled`, as above. Right after a world ends there is no menu session until the game's next UI frame (a moment).
- **No gate windows.** The menu has no world steps: `NextGateWindow(WorldKind.Menu)` throws
  `ArgumentOutOfRangeException`. Wait with `await Task.Delay(...)` in the task instead.
- **Which world.** A task started on the main thread in the menu (`OnLoad` there, a UI callback) still belongs to the
  client world: its parameterless `ToTick()` throws `KilnUnavailableException` while no client world runs, so name
  the menu with `ToTick(WorldKind.Menu)`. A task started inside a menu hop belongs to the menu (`ctx.TickWorld` is
  `Menu`).

Menu hops are new in 0.2.0-dev.30 (mod API 0.2.12): on an older Kiln `WorldKind.Menu` does not exist, so a mod that
uses it needs this Kiln.

## Reading the world from a task

`WorldConcurrent` (Kiln.World) reads entities and components from a task's worker. Every read copies the bytes and
checks the entity again around the copy, so it returns a whole value or says why not, as a `ReadStatus`:
- `Ok`: the value is whole.
- `Absent`: no such entity or component.
- `Stale`: the id names another entity now, or the world, the entity's components or the mod's load changed.
- `Unreadable`: the copy failed or the value changed during the read; try again.
- `Unavailable`: the reads don't work here.
- `SizeMismatch`: the component is smaller than the type you read it as.
- `TooSmall` and `Changed`: see the buffer rules below.
- `Busy` and `Unsupported`: see the read modes below.

An ordinary miss never throws. The full reference is [world.md](../services/world.md#from-c-worldconcurrent).

**Where they work.**
- **Only on the game builds Kiln has an exact engine profile for.** `WorldConcurrent.IsAvailable` says whether this is
  one; everywhere else every read is `Unavailable`.
- **Fallback.** `WorldConcurrent.OrOnTick(ctx, offTick, onTick)` is the fallback in one line: `offTick` runs at once,
  where it is called, when the reads work; `onTick` runs on the tick otherwise, through `ctx.OnTick`: in the task's
  world (`ctx.TickWorld`). A task started on the game's main thread that needs the server world's tick there writes
  it out: `WorldConcurrent.IsAvailable ? offTick() : await ctx.OnTick(WorldKind.Server, onTick)`.
- **Statuses and buffers.** A query is complete or nothing: a buffer that is too short says `TooSmall` with the size
  it needs, and a query the world changed under says `Changed`.

The example's search, with the tick search as the fallback:

```csharp
// The containers within reach, nearest first: from this worker where the reads work, else on the tick. A
// search from the task that finds the reads gone after all says null, and the tick does it.
var near = await WorldConcurrent.OrOnTick(ctx, () => NearFromTask(at, ctx.Cancellation), () => NearOnTick(at))
           ?? await ctx.OnTick(() => NearOnTick(at));
```

The search from the task: a bounded query, then where each container stands, nearest first.

```csharp
/// <summary>The containers within reach of <paramref name="at"/>, nearest first, read from a task's worker; null when
/// the reads are not available here.</summary>
private static IReadOnlyList<EntityId>? NearFromTask(WorldPosition at, CancellationToken cancellation)
{
    var refs = new ConcurrentEntity[64];
    var query = new EntityQuery(WorldKind.Server, "Inventory") { Center = at, Radius = Reach };
    for (var attempt = 0; attempt < 5; attempt++)
    {
        cancellation.ThrowIfCancellationRequested();
        var result = WorldConcurrent.Query(query, refs);
        switch (result.Status)
        {
            case ReadStatus.Ok:
                var near = new List<(EntityId Id, double Distance)>();
                for (var i = 0; i < result.Count; i++)
                {
                    // a container that went or changed since the query is left out (Stale, Absent)
                    var where = WorldConcurrent.Read<Position>(refs[i], "CurrentTransform");
                    if (where.IsOk) near.Add((refs[i].Id, where.Value.ToWorld().DistanceTo(at)));
                }
                return [.. near.OrderBy(n => n.Distance).Select(n => n.Id)];
            case ReadStatus.TooSmall:
                refs = new ConcurrentEntity[result.Required + 16];  // more containers than places: ask again with room
                continue;
            case ReadStatus.Changed:
                continue;  // a container came or went during the walk: walk again
            default:
                return null;  // Unavailable here: the tick searches
        }
    }
    return null;
}
```

**Two read modes.**
- **`ReadMode.Stable`** (the default) copies at any time and refuses a value that changes during the copy.
- **`ReadMode.FrameQuiet`** copies only while no server frame runs. Use it when a half-written value would hurt.
  - A frame that ran during the read gives `Busy`: retry after `await ctx.NextGateWindow()`, which resumes the task
    on a worker after a later step without holding a worker while it waits.
  - On the tick itself (a tick handler, or after `ToTick`) the frame is running, so a frame-quiet read there is `Busy`
    at once. Read `Stable` on the tick.
  - Frame-quiet reads are for the server world; on a client world they are `Unsupported`.

```csharp
ConcurrentRead<Position> where;
while ((where = WorldConcurrent.Read<Position>(entity, "CurrentTransform", ReadMode.FrameQuiet)).Status == ReadStatus.Busy)
    await ctx.NextGateWindow();   // a server frame ran during the read: try after the next step
```

**Refs.**
- A `ConcurrentEntity` is a value, not a handle: nothing is pinned, and every read checks it again.
- Refs taken before your mod reloads come back `Stale` after the reload: open the entities again.

**Tasks change the world on the tick.** Change it there (`World.Write`, `Items.Give`, ...), with `ToTick`, `OnTick`
or `PostToTick`, or in the mod's own tick code once the task has handed over its result. The one exception: a
whole component that the game neither saves nor replicates, of plain values, can be changed from the task by compare-exchange (`WorldConcurrent.TryCompareExchange`,
[world.md](../services/world.md#from-c-compare-exchange)). Anything else stays on the tick.

That exception, like a frame-quiet read, needs a moment between two server frames. A server that can't keep up with its
30 steps a second starts the next frame at once, and the answer can stay `Busy` for many seconds: a test server at about
20 steps a second refused 600 steps in a row. Give up after some tries and make the change on the tick.

## Lifecycle: unload, reload, exit

**Unload and reload.**
1. When a mod unloads (or reloads), before its `OnUnload`, Kiln stops its tasks:
   - it takes no new task;
   - queued tasks end `Cancelled` without running;
   - running and suspended ones are signalled through `ctx.Cancellation`.
2. Their pending hops and posts never run, and a hop they ask for from then on ends them `Cancelled`.
3. Their `catch` and `finally` blocks still run on a worker.
4. The unload never waits for them on the tick. The mod's code stays loaded until its tasks have ended. A task still
   running 2 s later is named once in `kiln.log` (`tasks: mod <id>: task '<name>' (<state>) did not stop within 2 s;
   ...`) and the old code unloads when it ends.
5. A reload doesn't wait for the old tasks: the new instance loads at once while the old one's tasks finish beside it.

`OnUnload` may cancel the tasks it knows; the example does, to keep it visible:

```csharp
public override void OnUnload()
{
    // Kiln cancels an unloading mod's tasks anyway; cancelling them here says so in the mod's own code
    foreach (var task in _running.Values) task.Cancel();
    _running.Clear();
}
```

**Process exit** guarantees less: queued tasks may never start, and neither a task's end nor its `finally` blocks are
promised. Don't rely on a task to save state at exit; save on the tick (in `OnUnload`, or as you go).

## Diagnostics

**`kiln.log`.**
- A watchdog writes one warning for a task that runs, or waits in the queue, for more than 30 s:
  `kiln.tasks: <mod>/<task> (task 0x...) has been running for 31.0 s (the watchdog reports it once; nothing is stopped)`.
- A worker running a task is named `<mod>/<task>`, which a debugger shows; crash reports list the running tasks by mod
  and task name.

**`kiln/logs/tick-stats.jsonl`.** Once a minute, the line of the world that drives the mods gets a `"tasks"` object:
the server world's line on a dedicated server and a hosting client, the client world's line on a client joined to
someone else's server. On a hosting client the client world's line gets `"tasks": {"apply": ..., "hops": ...}` for its
own hops only.
- **`"pool"`:** the workers, the long-running workers and the deepest queue.
- **One row per mod load in `"owners"`:**
  - `queued` and `running` (now and the window's highest);
  - `completed`, `faulted` and `cancelled`;
  - `cpu_ms` and `wall_ms`;
  - the window's longest piece of work (`longest_ms`, `longest_name`);
  - the watchdog's counts (`queued_too_long`, `running_too_long`), `queue_full` and `unload_blocked`.
- **`"apply"`:** what came back to the tick: `applied`, `deferred` (waited for a later step), `cancelled`, the time it
  took (`ms`), the budget stops and the `backlog`.
- **`"hops"."refused"`:** hops of that world the core refused (its session had ended between the task's check and the
  hop).

Compare a mod's `cpu_ms` in tasks with the Pre time it no longer spends (`pre_parts`) to see what moving the work
bought. The field list is in [../services/tasks.md](../services/tasks.md#diagnostics).

## Check it locally with the TestKit

The [TestKit](unit-tests.md) runs a mod's tasks under `dotnet test`:
- **The workers** are real threads, as in a server.
- **Hops** run in the harness's steps, before `Tick.Pre`.
- **`kiln.Tasks.Settle()`** waits for the mod's tasks and steps as they need, until all of them have ended. A task that
  never ends fails the test with a message naming it.
- **The world reads** work on the kit's fake world. A container made with `kiln.Items.AddContainer` has the game's
  `Inventory` component.
- **The fallback.** `kiln.Capabilities.Override("world.ecs_read", false)` turns the reads off, so the tick path gets
  tested too.
- **Client sides.** `new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.JoinedClient })` has no server world
  (a server hop throws `KilnUnavailableException`, so your fallback gets tested) and steps the client world on the
  harness's tick thread. `HarnessSide.HostingClient` has both worlds, the client world on a main thread of its own:
  `kiln.OnMainThread(...)` runs code there, and a task started there comes back there. `kiln.LeaveWorld()` and
  `kiln.EnterWorld()` stop and start the worlds' sessions, as leaving and hosting or joining again do.
- **The main menu.** After `kiln.LeaveWorld()`, `kiln.MenuFrame()` is one UI frame of the main menu: it opens the
  menu's session and runs the menu hops waiting for it (`Settle()` runs menu frames while the menu is open).
  `kiln.EnterWorld()` ends the menu session, so a test can check that its waiting menu hops end `Cancelled`.

The example's tests are in `managed/tests/Kiln.TestKit.Tests/FetchNearbyTests.cs`, with their helpers (`Start`,
`Finish`, `Said`, `Wood`, `ChatOf`). The first one, without its last check:

```csharp
[Theory]
[InlineData(true)]
[InlineData(false)]
public void A_fetch_takes_from_the_nearest_containers_first(bool reads)
{
    var w = Start(reads);   // Ada, and wood in containers 4 m, 8 m and 30 m away; the reads switched off when !reads
    using var _ = w.Kiln;
    Assert.Equal("looking for 12 x Wood within 12 m", Said(w.Kiln.RunCommand(w.Ada, "fetch Wood 12")));
    Finish(w.Kiln, w.Ada);  // kiln.Tasks.Settle(), then steps until the moves are done
    Assert.Equal(12, Wood(w));
    Assert.Equal((0, 3, 50), (w.Near.Count(w.Wood), w.Middle.Count(w.Wood), w.Far.Count(w.Wood)));
    // the command's reply, the task's word from the tick (PostToTick), the result of the moves
    Assert.Equal(["[Server] looking for 12 x Wood within 12 m", "[Server] searching 2 container(s) within 12 m", "[Server] fetched 12 of 12 Wood"], ChatOf(w));
    // the search ran in the task through the world reads, or on the tick where they are off
    Assert.Equal(reads, w.Kiln.Run(() => WorldConcurrent.IsAvailable));
    // ...
}
```

## Common mistakes

**Blocking on a task.**
- `KilnTask.Wait()` would freeze the server on the tick and hold a worker other tasks need in a task, so it is refused
  there.
- `.Result` and `GetAwaiter().GetResult()` on a `KilnTask` never wait: they throw until the task has ended.
- The plain `Task` from `AsTask()` escapes all of this: `Wait()`, `.Result` or `GetAwaiter().GetResult()` on it really
  block. KILN105 reports `KilnTask.Wait()` and blocking on the `AsTask()` task.
- **Fix:** `await`.

**Raw threads and `Task.Run`.**
- Kiln does not track them: an unload leaves them running against unloaded code. An exception in a raw thread ends
  the process; one in `Task.Run` is seen only when the garbage collector finds it unobserved, and then counts as a
  [fault](faults.md) of the mod.
- They have no task scope, so the world reads refuse them.
- **Fix:** use `Context.Tasks.Run`.

**`ConfigureAwait(false)` in a task.**
- Code after it has left the task: it runs on a .NET thread-pool thread with no task scope, so `WorldConcurrent`
  refuses it.
- **Fix:** drop it (a task's awaits already resume in the task), or `await ctx.NextGateWindow()` before the next read.
- **KILN105** reports reads after it on every path, round loops, in `catch` and `finally`, and in your own async
  helpers.
- **Not caught:** an awaitable configured in one place and awaited in another
  (`var later = io.ConfigureAwait(false); ... await later;`), whose `false` the analyzer does not follow. Write
  `ConfigureAwait` where you await.

**A `ToTick()` nobody awaits.**
- `ctx.ToTick();` on its own hops nothing: the code after it still runs on the worker. KILN105 reports it.
- **Fix:** `await ctx.ToTick();`.

**Holding game objects across threads.**
- A component's bytes, a list Kiln reuses, or a mod's `ModContext` captured on the tick and read later in a task can
  change or go under it.
- **Fix:** copy values on the tick. In a task, read through `WorldConcurrent`, which copies and checks.

**Long work in one hop.**
- A hop or post is tick time: a 30 ms `OnTick` costs the same frame the task was meant to save, and it blows the
  2 ms budget.
- **Fix:** do the work on the worker and hand back only the result.
