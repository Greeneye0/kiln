# kiln.time: time of day and weather

The server world's day/night clock. A change reaches every client through the game's own ServerInfo sync and is
saved with the world (it survives a restart). Evidence and offsets: [docs/re/time.md](../../re/time.md).

| Layer | File |
|---|---|
| C table | `native/core/abi/services/kiln_time.h` (`kiln.time` v5: v1 + the clock's speed + choosing the weather (v2) + the owner setters (v3) + the game client's own clock (v4, `client_get`) + holds with an owner (v5)) |
| Native | `native/services/time/time.cpp` -> `kiln/services/kiln-time.dll` |
| Symbols | `sigdb/symbols/server.d/time.json` (features `time.read`, `time.set`, `time.weather`, `time.weather_choose`, `time.scale`, `time.sync_probe`) |
| Managed | `managed/services/Kiln.Time` -> `kiln/host/Kiln.Time.dll` (static classes `Kiln.Time`, the server's clock, and `Kiln.ClientTime`, a game client's own clock) |
| Wind | `native/core/abi/services/kiln_wind.h` (`kiln.wind` v1, a table of its own), `native/services/time/wind.cpp` (in kiln-time.dll), feature `time.wind`, `managed/services/Kiln.Time/Wind.cs` |
| Test | `mods/tests/chat-test` (`WeatherTest.cs`: choosing the weather), `mods/tests/creative-test` (the clock's speed), `mods/tests/wind-test` (the drift, the weather at a place, the wind) (PASS/FAIL lines in `kiln/logs/kiln.log`); `managed/tests/Kiln.Time.Tests` (offline); `native/services/time/test-time.sh` (host) |

## C#
```csharp
// reference: <ProjectReference Include=".../managed/services/Kiln.Time/Kiln.Time.csproj" Private="false" ExcludeAssets="runtime" />
if (Time.Available && Time.Ready)
{
    DayTimeState s = Time.State;          // Hours, HoursField, IsDay, DayStart, NightStart, DayLength, NightLength,
                                          // TimeScale, ChangeCounter, SyncedCounter, GameTime, EcsTime, Weather...
    Log.Info($"it is {s.Clock}");         // "13:30"
    Time.OfDay = 7.5;                     // = Time.Set(7.5): forward to the next 07:30
    Time.Set("19:45");                    // also "7pm", "noon", "midnight", "dawn", "dusk", "7.25"
    Time.Set(20, TimeSetMode.GameReset);  // the game's own setTimeOfDay (day counter restarts)
    Time.ResetWeather();                  // end the current weather; every layer rolls a new one this frame
}
```
- `Time.Set` / `ResetWeather` must run on the tick thread (mod code: OnLoad, Tick handlers, Scheduler continuations,
  commands). Reads work anywhere.
- `TimeSetMode.Forward` (default) moves the clock forward to the next time it shows that hour and keeps the game clock
  counting up, so weather keeps changing. `GameReset` does what the admin menu does: the game clock restarts at day 0
  and weather timed on the old clock can stall; call `ResetWeather()` after it.
- `Hours` reflects a set at once; `HoursField` is the game's own field, updated in the next sim step.
- Day/night **lengths are read-only** here: the game re-applies `GameSettings.dayTimeDuration/nightTimeDuration` every
  step. Change them through the game settings (kiln.settings).
- **Set the time only once the world runs.** The world steps for a few seconds while the save loads, then the load sets
  the saved time and overwrites anything set before. Wait for the game log line
  `Switching state from LoadEcsScene to Run` (`Context.GameLog.Line`) when your mod loads with the server.
- `SyncedCounter == ChangeCounter` means the server has put the change into its ServerInfo message to clients.

### The clock's speed (day and night cycle)
```csharp
if (Time.CanSetSpeed)                     // feature time.scale on this build
{
    Time.SetCycle(TimeCycle.Stopped);     // the sun stands still (speed 0); sleeping doesn't move it
    Time.SetCycle(TimeCycle.Fast);        // a whole day and night in Time.FastCycle (90 s)
    Time.SetSpeed(4);                     // any speed 0..1000 (1 = the game's normal speed)
    Time.SetSpeed(null);                  // = SetCycle(TimeCycle.Normal): this mod's own hold ends
    double? held = Time.HeldSpeed;        // null while the game decides; Time.Cycle reads it as a TimeCycle
    double? mine = Time.OwnSpeed;         // what this mod holds itself (tick thread; since 1.0)
    string? who = Time.SpeedHolder;       // the mod whose hold the clock runs at ("kiln": no C# mod; since 1.0)
}
```
- **A hold has an owner (since 1.0).** One hold per mod; the newest wins, and when it ends (released, or the mod unloads or
  reloads) the one beneath comes back. With none left the game decides again. Setting it again, also to the same speed, makes
  the mod's hold the newest: a mod that calls `SetSpeed` every step stays on top of the others, so call it when your wish
  changes. `SetSpeed(null)` and `SetCycle(Normal)` end the calling mod's hold and nobody else's. `Time.ReleaseAllSpeed()` ends every mod's, for admin tools (`/creative cycle
  normal` and Kiln Admin use it). A reload is an unload: take the hold again in `OnLoad` or once the world runs.
- A change of `HeldSpeed` posts `TimeSpeedChangedEvent`: after a call, and (since 1.0) after the unload of the mod whose hold
  the clock ran at; `By` is the mod that called or unloaded, `Time.SpeedHolder` the one the clock runs for now.
- **A hold, not a write.** `Gate.Write` of `worldState.timeScale` sets the speed once: the game's sleep program sets its own
  speed (1, faster while everyone sleeps) at its next run, so the write is over about a step later, and it does not come back
  when a hold over it ends. Hold a speed that must last, with `SetSpeed` or `Gate.Hold`.
- While Kiln holds a speed, the game's own speed change (its sleep system asks for a faster clock while players sleep,
  and for 1 again after) is refused, and a world that loads or re-anchors gets the held speed back at the next step.
- The speed travels in the daytime anchor the server already syncs, so every client (vanilla too) follows; it is
  re-sent only when it changes.
- Session state: it ends when the world closes or a new world starts, including when the old world's stop event was missed (the save keeps the time of day, not the speed). Failed speed changes preserve the previous hold.
- `/creative cycle normal|stopped|fast` and the creative menu use it (docs/kiln/services/rules.md "Creative menu").

### Choosing the weather (since 0.2.0-dev.27)
The server's weather is a few layers (9 on game build 26430253): layer 0 is the clouds over the whole world, each of
the others a region (rain, or snowy rain in the cold one), with "nothing" between its phenomena. When a layer's time is
up the game rolls its next phenomenon by its table's weights. Kiln reads that table from the game's data and starts a
phenomenon through the game's own start of one (what its own weather states do), so the game picks its place in the
region, runs its fade-in and fade-out, and tells every player's game. Capability `time.weather_choose` (sigdb feature);
evidence: [docs/re/time.md](../../re/time.md), "Choosing the weather".

```csharp
IReadOnlyList<WeatherPhenomenon> all = Time.WeatherPhenomena;     // the game's table: clouds_few .. rain, rain_snow
foreach (WeatherLayer l in Time.Weather) Log.Info(l.ToString());  // "layer 0: clouds_overcast, next roll in 88 s"
await Time.SetWeather("rain", TimeSpan.FromMinutes(10));           // every region's rain, ten game minutes
await Time.SetWeather("clouds_overcast", layer: 0);              // held: Kiln picks it at each of the game's rolls
await Time.SetWeather("none");                                    // nothing on every layer: a clear sky (held)
WeatherResult r = await Time.ReleaseWeather(now: true);           // the game's weather again, rolled at once
Events.On<WeatherChangedEvent>(e => Log.Info(e.ToString()));      // the game's rolls and Kiln's changes
```

| Member | Side, thread | What |
|---|---|---|
| `Time.WeatherPhenomena` | `[ServerOnly][TickThreadOnly]` | the game's table: `Index`, `Name` (the game's debug name), `Guid`, `Layer` (-1: in no layer's roll, the game's debug entries), `Effect`, `Probability`, `MinDuration`, `MaxDuration`; empty until the weather ran once |
| `Time.Weather` | `[ServerOnly][TickThreadOnly]` | every layer: `Current` (a layer's "nothing" when nothing runs, null right after a reset), `Remaining` (game time to its next roll), `Held`, `HeldPhenomenon`, `HeldBy` (the mod, since 1.0), `OwnHold` (what the calling mod holds there itself, since 1.0), `Choices` |
| `Time.SetWeather(name, duration = null, layer = null)` | `[ServerOnly][TickThreadOnly]` | starts the phenomenon of that name on every layer that has one (or on `layer`); `"none"` is the layer's nothing. `duration`: that long (game time) until the game rolls the layer again, then the game's weather; null: held until released |
| `Time.SetWeather(WeatherPhenomenon, duration = null)` | same | one phenomenon on its own layer |
| `Time.ReleaseWeather(layer = null, now = false)` | same | the calling mod's holds end; where no one else holds the layer, with `now` the phenomenon ends and the game rolls at once, without it the running one finishes its time first; another mod's hold stays or comes back |
| `Time.ReleaseAllWeather(layer = null, now = false)` | same | since 1.0, for admin tools: every mod's holds end |
| `WeatherResult` (`IKilnResult`) | value | `Ok`, `Reason`, `Layers` (as they are when it completes) |
| `WeatherChangedEvent` | `[ServerOnly]`, tick thread | `Layer`, `Before`, `After`, `ByKiln` (Kiln's choice, a held roll, or the game's roll a release with `now` or a reset asked for), `By` (since 1.0: the id of the mod whose call that was, `kiln` for Kiln itself; null for the game's own roll), `Held`; one event per change, in order (kiln.time records each where it happens: A then B then A in one update is two events; a restart of the running phenomenon, a new instance, is one with `Before` equal to `After`); read once a step from the first subscription on; kiln.time keeps the newest 512 changes, so after more than 512 between two steps the oldest are not reported (kiln.log says so, once) |
| `Time.WeatherChoiceAvailable`, `Time.MaxWeatherDuration` (30 days) | any | readiness is kiln.time's own flag, not a read of the layers |

- The one error rule: a request the game did not run is a result with `Ok == false` and a reason (the server world
  closed, its weather did not update for 10 s, the game's call faulted, or the queue has no room for all its layers:
  256 layer requests wait at most, and a request that does not fit is refused whole, nothing of it queued); a bad
  argument throws `ArgumentException` (an
  unknown name, a phenomenon in no layer's roll, a layer that is not there, a duration not between 1 s and 30 days); a
  capability that is off throws `KilnUnavailableException("time.weather_choose")` (an older Kiln, a game build whose
  weather table is not known, or the weather has not run yet in this world).
- **A held layer has one hold per mod (since 1.0).** The newest wins; when it ends (released, or the mod unloads or
  reloads) the one beneath starts again. Choosing again without a duration makes the calling mod's hold the newest.
- **A choice with a duration over another mod's hold.** It ends the calling mod's own hold on the layer and runs its time.
  Meanwhile the layer reads `Current` = that choice, but `Held`, `HeldPhenomenon` and `HeldBy` = the other mod's hold, and
  `OwnHold` null. When the time is up the held phenomenon starts again: a second `WeatherChangedEvent` with `By` = the mod that
  holds it (the first one's `By` was the mod that chose). `ReleaseWeather` does not cut the time short there (a timed choice is
  no hold, and `now` ends nothing on a layer another mod holds); `ReleaseAllWeather(now: true)` does.

```csharp
await Time.SetWeather("rain", layer: 2);                  // this mod holds layer 2
var l = Time.Weather[2];                                  // l.HeldBy, l.HeldPhenomenon; l.OwnHold is this mod's
await Time.ReleaseWeather(2);                             // this mod's hold alone ends
```
- It runs in the server's next weather update (the same frame as the next sim step, after it); the task completes in
  the step after. A mod that unloads meanwhile: its request ends unrun (since 1.0), so the weather does not change for a
  mod that is gone, and the mod's task is never completed. One that already ran without a duration runs on as long as the
  game rolls for it: a mod that is gone holds nothing.
- Weather is timed on the day/night clock (game time): a held clock speed (`Time.SetSpeed`) speeds it up too.
- A duration is the time until the game rolls the layer again; the phenomenon's fade-out follows while the next one
  fades in (the game rolls when a run starts to fade, so Kiln adds the phenomenon's despawn fade to the game's override).
- **Restart: it does not survive, by design of the game.** After a restart the layers run what the game rolls anew
  (lab: a two-hour snowy rain Kiln left before an autosave and a stop was "nothing" with 373 s to its next roll after
  the load; the load also restarts the game clock in its first cycle, docs/re/time.md "Persistence"). A hold is Kiln's
  and ends with the process too. Kiln does not restore either: a mod that wants its weather after a restart sets it
  again once the world runs.
- A rain is a cloud at a random place in its region, of a random size, drifting: choosing it does not put it over a
  player. Where it is is the game's; Kiln does not move it.
- The game's debug phenomena (`debug_rain`, `debug_blizzard`, `debug_dragon` on 26430253) lie in no layer's range and
  are not offered: the game never runs them, and what they do in a region was not tried.

### How windy is it (since 0.2.0-dev.33.34)
**The game has no wind.** Every player's picture shows one fixed breeze (the same direction at 4 m/s in every place,
height, weather and hour), and the server has no wind code at all. Nothing here changes what a player sees. What the
server does have is the drift of the cloud layer and the weather at a place. Kiln reads both, and works out a number of
its own from them. Capability `time.wind`; evidence: [docs/re/wind.md](../../re/wind.md). These reads
rest on the game's code and data. In a real game on 2026-12-25 they fitted a clear sky and a rain coming in; snow and
blizzard have not been compared yet.

```csharp
if (Time.WindAvailable)
{
    CloudDrift? drift = Time.CloudDrift;                 // the game's own: Direction, Speed (10..35 m/s), Heading
    PlaceWeather? there = Time.WeatherAt(place);         // the game's own: Clear, Rain, Snow, Blizzard (sum 1)
    if (Time.KilnWindAt(place) is { } wind)              // Kiln's own number, not the game's
        Log.Info($"{wind.DisplayName} {wind.Strength:0.00}, drift {drift?.Speed ?? 0:0} m/s, {there?.DisplayName}");
}
```

| Member | Thread | Null when | What |
|---|---|---|---|
| `Time.CloudDrift` | any | no server world, its weather has not run yet, or no cloud layer runs | game data: `Direction` (unit vector of where the clouds go, x east, z north), `Speed` (metres per second of the weather's clock), `Heading` (degrees, 0 north, 90 east) |
| `Time.WeatherAt(position)` | tick | no server world, or its weather has not run yet | game data: `Clear`, `Rain`, `Snow`, `Blizzard` (0..1, together 1), the weights the game's fires and wet players sample; `Kind` (the largest), `DisplayName` |
| `Time.KilnWindAt(position)` | tick | as `WeatherAt` | Kiln's own: `Strength` (0..1), `Force` (`Calm`, `Breezy`, `Strong`, `Storm`), `Direction` and `Heading` (where it blows to, as the drift's; null without a drift), `DisplayName` |
| `Time.WindAvailable` | any | | this game build can answer the three |

**Kiln's wind rule**, all of it:

```
d        = clamp01((drift - 10) / 25), and 0 when there is no drift
strength = clamp01(0.10 + 0.40 * d + 0.30 * (rain + snow) + 0.65 * blizzard)
force    = Calm below 0.25, Breezy below 0.55, Strong below 0.75, Storm from 0.75  (0.00001 below a limit counts as reached)
```

`drift` is `CloudDrift.Speed`; `rain`, `snow` and `blizzard` are `WeatherAt`'s weights at the place. The direction is
the drift's; without a drift there is none, never a made-up one.

What comes out for the game's own weathers (build 27410843). Each of its four cloud weathers rolls its drift evenly
between 10 and 35 m/s, so a sky with few clouds is as often windy as an overcast one:

| At the place | drift 10 m/s | 20 m/s | 30 m/s | 35 m/s | So |
|---|---|---|---|---|---|
| dry, under any clouds (`clouds_few`, `clouds_medium`, `clouds_overcast`, `clouds_fluffy`) | 0.10 Calm | 0.26 Breezy | 0.42 Breezy | 0.50 Breezy | Calm below 19.4 m/s (3 of 8 rolls), else Breezy; never more |
| in the middle of `rain` or `rain_snow`, as rain or as snow | 0.40 Breezy | 0.56 Strong | 0.72 Strong | 0.80 Storm | Breezy below 19.4 m/s, Strong up to 31.9 (half of all rolls), then a Storm (1 of 8) |
| the edge of it, or while it fades (half the weight) | 0.25 Breezy | 0.41 Breezy | 0.57 Strong | 0.65 Strong | |
| a full blizzard above the snow line | 0.75 Storm | 0.91 Storm | 1.00 Storm | 1.00 Storm | always a Storm; the game never rolls one itself (its only one is a debug entry) |
| no clouds at all (a mod set the cloud layer to `none`) | 0.10 Calm dry, 0.40 Breezy in rain or snow | | | | no direction |

- **Server only.** On a game that joined someone else's server all three answer null: there is no server world there.
  A game that hosts its world answers on its server side.
- **The drift** is one for the whole world. The game rolls a new cloud weather every one to five minutes of game time, and
  the drift turns and changes speed over that weather's own fade (20 to 30 s). A mod that chooses the clouds
  (`Time.SetWeather`) starts them at once, so the drift jumps, and a held cloud weather still gets a new drift at each
  roll. The world's weather-frequency setting changes the rain, not the clouds. Kiln copies the drift at each weather
  update. After a server restart expect another drift: the game rolls its weather anew ("Choosing the weather", Restart).
- **Directions** say where the clouds and the wind go **to**, not where they come from: heading 90, `Direction` (1, 0, 0),
  is a wind from the west that pushes things east.
- **How often to ask.** `CloudDrift` is a copy and costs next to nothing. `WeatherAt` and `KilnWindAt` run the game's own
  sampler over the running weather; the weather changes over seconds, so once a second for a player is plenty.
- **Not in it: roofs, caves, hills, height** (but snow falls only above the game's snow line, and clouds or fog without
  rain are `Clear`). A place has no "sheltered" flag. A player has one
  (`PlayerStates.Is(player, PlayerStateId.Sheltered)`).
- **The trees do not follow it.** The picture's breeze is fixed, so a mod that shows the direction (a flag, smoke) can
  disagree with the grass. There is no setter for the visible wind.
- **Errors.** `KilnUnavailableException("time.wind")` on a game build (or a Kiln) that cannot answer;
  `ArgumentOutOfRangeException` for a position that is not finite or farther than 1,000,000 m from the origin;
  `InvalidOperationException` for `WeatherAt` and `KilnWindAt` off the tick thread.

A flame a player carries, blown out by a strong wind under the open sky:

```csharp
if (Time.WindAvailable && !PlayerStates.Is(player, PlayerStateId.Sheltered) &&
    Time.KilnWindAt(flame) is { Force: >= KilnWindForce.Strong })
    PutOut();
```

## C (native plugins)
```c
const KilnTimeApi* t = api->service(KilnStr{"kiln.time", 9}, 1);   // in on_ready; NULL = unavailable
if (t && t->header.size >= offsetof(KilnTimeApi, set_time_scale)) {
    KilnTimeState s; if (t->get(&s) == KILN_OK) { /* s.hours ... */ }
    t->set_time_of_day(13.5, KILN_TIME_SET_FORWARD);              // tick thread
    t->reset_weather();                                         // tick thread
}
if (t && t->header.size >= offsetof(KilnTimeApi, weather_table) && t->set_time_scale && t->time_scale_hold &&
    t->time_scale_hold() > -1.5f)
    t->set_time_scale(0.0f);                                      // tick thread: stop the clock; -1 gives it back
if (t && t->header.size >= offsetof(KilnTimeApi, set_time_of_day_by)) {  // v2: the weather (tick thread)
    KilnTimeWeatherLayer layers[16]; uint32_t n = 0;
    t->weather_layers(layers, 16, sizeof layers[0], &n);           // current, held, next_ns, now_ns per layer
    KilnTimeWeatherRequest r = { sizeof r, 0, 1, 4, 600000000000ll };  // layer 1, table index 4, ten game minutes
    t->weather_set(owner, &r, on_done, user, NULL);                // on_done(const KilnTimeWeatherResult*, user): next Pre
}
```
`weather_table` lists the game's phenomena (`KilnTimeWeatherPhenomenon`); a request's `phenomenon` must lie in the layer's
range (`first .. first + count - 1`) or be `KILN_TIME_WEATHER_NOTHING`; `KILN_TIME_WEATHER_HOLD` holds it,
`KILN_TIME_WEATHER_RELEASE` (+ `KILN_TIME_WEATHER_NOW`) hands a layer back. `weather_set` returns
`KILN_ERR_BUFFER_TOO_SMALL` when 256 requests wait (nothing queued); a request for several layers checks `weather_room()`
first (only the tick thread adds, so the room it saw is still there). `weather_change_seq()` and
`weather_changes(after_seq, ...)` give each change of a layer in order (`KilnTimeWeatherChange`: before and after, the
instances, `by_kiln`, `held`; the newest 512 are kept). `KilnTimeState.weather_choice_ready` says, on any thread, whether
`weather_set` takes a request now.
v5 (since 1.0; check `header.size >= offsetof(KilnTimeApi, weather_holder) + sizeof(void*)`): every hold has an owner
(`set_time_scale_by`, `weather_set`; the v1 members are owner 0). The newest wins and the one beneath comes back when it
ends; a release ends the caller's own; an owner revoked (a mod unloading) loses its holds. `time_scale_holder`,
`time_scale_held_by(owner)` and `weather_holder(layer, owner, ...)` read them; `release_time_scales` and
`KILN_TIME_WEATHER_EVERYONE` (with `RELEASE`) end everyone's.
Errors: `KILN_ERR_UNAVAILABLE` (no world yet / build lacks it), `KILN_ERR_WRONG_THREAD`, `KILN_ERR_INVALID_ARGUMENT`
(non-finite scale, scale above 1000, NaN time, unknown mode).

The wind (since 0.2.0-dev.33.34) is a table of its own, `kiln.wind` (`native/core/abi/services/kiln_wind.h`):
```c
const KilnWindApi* w = api->service(KilnStr{"kiln.wind", 9}, 1);    // in on_ready; NULL = unavailable
KilnCloudDrift d = { sizeof d };
if (w && w->drift(&d) == KILN_OK) { /* d.heading_deg, d.speed_mps */ }          // any thread
KilnWindAt at = { sizeof at };
if (w && w->wind_at(x, y, z, &at) == KILN_OK) { /* at.strength, at.force */ }   // tick thread; also weather_at
```
`drift` answers `KILN_ERR_UNAVAILABLE` without a server world (or before its weather ran) and `KILN_ERR_NOT_FOUND`
when no cloud layer runs. `dir_x`, `dir_z` and `heading_deg` say where it goes to.

### The Gate (since 0.2.0-dev.32)

The clock and the weather are `worldState[world].timeOfDay`, `timeScale` and `weather.layer<N>` of the Gate
(docs/kiln/services/worldstate.md): `Gate.Write(WorldState.TimeOfDay, GateKey.World, seconds)`, a pin of
`WorldState.TimeScale` (it lies above `Time.SetSpeed`'s holds; when it goes the newest of them comes back) or of a weather layer.
The functions above keep their write at once for every mod and name their caller in the Gate's journal: kiln.time v3
`set_time_of_day_by(owner, hours, mode)` and `set_time_scale_by(owner, scale)` (Kiln.Time uses them; the v1 members are
journaled under kiln.time itself), `weather_set` with its owner. When a mod is removed, its time of day stays (the clock
moved on: drifted), its `Time.SetSpeed` hold ends (kiln.time gives it back; the Gate lists the call as an action) and its
weather holds end; what another mod holds beneath comes back. Its `weather_set` requests still waiting end unrun, as
dropped ("the mod that asked was removed"), and no `done` callback of the removed mod runs any more.

## For Kiln.Admin
`Time.State` gives `{hours, clock, isDay, dayLength, nightLength}`; a set request maps to `Time.Set(hours)` (or
`Time.Set(text)` for "HH:MM"), inside the tick thread. The command registry can expose it to chat as well, e.g.
`Commands.Register("time", ..., CommandPermission.Admin)` (see chat-test's `/kt-time`).

## Client checklist
1. Join the lab, run `/kt-time 22:30` (admin user group) or have a mod call `Time.Set(22.5)`: the sky turns to night
   within a second, without a reconnect.
2. `/kt-time 6 game` then `Time.ResetWeather()`: clouds/rain disappear and new weather arrives later.
3. Stop and start the server: the time is where it was at the last save (autosave every 30 s, and on shutdown).
4. The weather a mod chose: the guided check `time.weather` (mods/tests/client-pass, session 1).

## In a game client (hosted worlds)
- kiln.time binds the **server world's** `g38_daytime::Daytime` and `WeatherSystem` singletons at the first step of
  each server-world session (`time: server world ...: Daytime ... (setTimeOfDay saw ...: same)`). A client's own world
  has a Daytime of its own; `setTimeOfDay` calls on it are ignored (logged once). On the dedicated server the singletons
  are the same objects the hooks saw before (checked in the lab), so nothing changes there.
- Weather works on the client too (`client.d/time.json`: the client's WeatherSystem update is a larger function; the
  layer layout is the same). Only a WeatherSystem of mode 0 that is the server world's own singleton is used.
- When the game closes the server world, the Daytime, WeatherSystem, GameServer and a pending sync check are released;
  the next session binds its own.

## On a game client: the client's own clock (since 0.2.0-dev.32.12)
`Time` is the **server's** clock (`[ServerOnly]`): a client that joined someone else's server, a vanilla one too, has no
server world, so `Time.State` has nothing to read there. `ClientTime` reads the clock the game client itself keeps: the
client world's `g38_daytime::Daytime`, which the client's program `client_update_daytime` advances every client step from
the anchor the server sends, and which the HUD's `player_daytime_ui` reads. So it is the time of day the player sees.
Read-only: nothing is sent to the server, and a client cannot change the server's clock.
```csharp
// a [ClientOnly] mod part (a Radiance-style "lights from dusk to dawn")
if (ClientTime.TryGetState(out ClientDayTime c))
{
    var dark = !c.IsDay;                  // or c.Hours >= c.NightStart || c.Hours < c.DayStart
    Log.Info($"client clock {c}");        // "19:30 (night, day 30 min, night 12 min, scale 1.00)"
}
else Log.Info($"no client clock: {ClientTime.WhyNot()}");   // main menu, loading, a dedicated server ...
```
- `ClientDayTime`: `Hours` (0..24, the client's time-of-day field), `IsDay`, `DayStart`, `NightStart` (hours),
  `DayLength`, `NightLength` (the server's settings, as the client has them), `TimeScale` (faster while the server's
  players sleep), `ChangeCounter`, `Step` (the client-world step at whose end it was read), `Clock` ("HH:mm").
- **When.** A clock is there once a client world runs and its clock has a day phase: a joined client, and a game that
  hosts its own world (its client world keeps a copy of the host's clock). No clock before that first valid step or
  after leaving the world, and never on a dedicated server (read `Time.State` there). This is clock readiness, not the
  client's gameplay/area-loaded latch: a clock can become valid during loading. A copy is taken at the end of each
  client step on the game's main thread; readers get one coherent, mutex-protected snapshot on any thread.
  `world.lifecycle` must resolve so leaving the world invalidates that copy; otherwise only this client read is off.
- **Capability** `time.client` (Kiln.Time's managed row): available while there is a clock; pending on a game client
  without one (the reason says which: no client world, no day phase yet); unavailable on a dedicated server (wrong side),
  with a kiln.time older than v4, and without `world.lifecycle`. `ClientTime.Available` means there is a readable clock
  **now**, not merely that kiln.time v4 is installed. It is an analyzer-recognized guard for `time.client`; use
  `TryGetState` when the availability check and read should be one operation.
- **Errors.** `ClientTime.State` throws `KilnUnavailableException` naming `time.client` when there is no clock now, with
  `WhyNot()`'s text; `TryGetState` and `WhyNot()` never throw. A Daytime that is not a clock yet (all zeros before the
  first step or the first sync, a day phase that does not start before it ends, no day and night lengths, a time of day
  outside 0..24, a non-boolean day flag or an invalid speed) is refused, never guessed; the previous good read of the
  same client world stays, with its original `Step`. Starting or leaving a client world clears it.
- C: `KilnTimeApi.client_get(KilnTimeClientState*)` (v4: check `header.size >= offsetof(KilnTimeApi, client_get) +
  sizeof(void*)`; set `out->size = sizeof *out` first). `KILN_ERR_UNAVAILABLE` with `out->detail` saying why and
  `out->game_client` 0 on a dedicated server; any thread.
- Offsets: sigdb's `time/daytime.*` constants (feature `time.read`), which every client build in sigdb resolves to the
  same places as the server's; no new sigdb names. Evidence: [docs/re/time.md](../../re/time.md#the-clients-clock-since-020-dev3212-dis-data).
- Port note: Greeneye's Radiance (MIT, Copyright (c) 2026 Greeneye0) reads the client's Daytime through the game
  client's pointer to it and fixed offsets (sunrise +0x28, sunset +0x30, now +0x48: sigdb's `time/daytime.day_start`,
  `night_start`, `tod`); Kiln reads it per build through the client world's singleton instead. Its "dusk to dawn" window (sunset - 45 game
  minutes to sunrise + 45) is mod logic, left to the mod: `c.NightStart - 0.75 <= c.Hours || c.Hours < c.DayStart + 0.75`.

## On a game client: the weather where you are

`Time.Weather` is the server's weather table. A mod on a client that joined someone else's server (a vanilla one too)
reads what its own game shows where the player stands with `ClientWeather`, since 1.0.

```csharp
using Kiln;

uint seen = 0;
// call this from any client tick
void Watch()
{
    if (!ClientWeather.TryGetState(out var weather) || weather.Revision == seen) return;
    seen = weather.Revision;
    Console.WriteLine($"{weather.Kind}, {weather.Strength:P0}; rain {weather.Rain:P0}");
}
```

- `LocalWeather`: `Clear`, `Rain`, `Snow`, `Blizzard` (shares of 0 to 1 that add up to 1), `Kind` (the largest), `Strength`
  (its share) and `Revision`, which goes up when the kind changes, a share moves by 0.01 or more, or the read starts or
  stops. Compare the revision instead of waiting for an event.
- **What the game knows.** Its weather sample at a place has these four and nothing else: clouds and fog are not in it,
  and cold places turn rain into snow. It is taken a few times a second at the local player, from the weather the server
  sends and the client's own place (docs/re/time.md "The weather at a place"). Only while a mod that uses `ClientWeather`
  is installed: without one Kiln samples nothing.
- **When.** A joined client and a game that hosts its own world, while the local player is in the world. Not in the main
  menu, not while loading, never on a dedicated server. A mod on the server sees nothing new, and a server with 1.0 and a
  client with an older Kiln work as before.
- **Capability** `time.client_weather`: available while there is a read; pending on a game client without one (the reason
  says why, "no mod reads it yet" too); unavailable on a dedicated server, with a kiln.time older than v6 and on a game build without the features
  `time.weather`, `weather.sample` and `world.lifecycle`. `ClientWeather.State` throws `KilnUnavailableException` then;
  `TryGetState` and `WhyNot()` never throw.
- C: `KilnTimeApi.client_weather(KilnTimeClientWeather*)` (v6: check `header.size >= offsetof(KilnTimeApi,
  client_weather) + sizeof(void*)`; zero the record and set `out->size = sizeof *out` first). A native mod calls it once at
  its start: that begins the sampling. `look_only = 1` asks how it stands without beginning it.

## The contract (dev.27)

`Time` follows [the API contract](../modding/contract.md). Server side (`[ServerOnly]`).

- **Capabilities.** `kiln.time` and its sigdb features (`time.read`, `set`, `scale`, `sync_probe`, `weather`,
  `weather_choose`), lowered when the service is not loaded; `time.speed` (managed, session: pending until the server
  world's clock is there, available then; the clock's speed can be
  held). Reported at Kiln.Time's start, the first service tick (`TimeStartup`).
- **Errors.** Without the service `State`, `Set`, `ResetWeather` (and the properties that read `State`) throw
  `KilnUnavailableException` naming `kiln.time`; `SetSpeed` and `SetCycle` on a kiln.time without the scale functions
  name `time.speed` (both `NotSupportedException`s, as before). **Not changed:** the native "unavailable" (no server
  world yet) keeps its `InvalidOperationException`.
- **Threads.** Reads are `[AnyThread]` (`State`, `TryGetState`, `Ready`, `IsDay`, `DayLength`, `NightLength`,
  `CanSetSpeed`, `HeldSpeed`, `SpeedHolder`, `Cycle`, the `OfDay` getter); changes are `[TickThreadOnly]` (`Set`,
  `ResetWeather`, `SetSpeed`, `SetCycle`, `ReleaseAllSpeed`, the `OfDay` setter; `OwnSpeed` reads the calling mod's own). The weather calls carry their own attributes (dev.27's weather choice).
- **Events.** `TimeSetEvent` for `Set`, `WeatherChangedEvent` for every weather change, `TimeSpeedChangedEvent` (new)
  for `SetSpeed`, `SetCycle`, `ReleaseAllSpeed` and (since 1.0) the unload of the mod that held it, when the held speed changed
  (`Before`, `After`: null = the game decides; `By`), through
  the contract's change notices ([contract](../modding/contract.md#3-change-events)).
- Tested offline: `managed/tests/Kiln.Contract.Tests/Group9ContractTests.cs` and the conformance rules.

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `CreativeTools.SetTime(...)` → `Time.OfDay`; `CreativeTools.SetCycle(...)` → `Time.Cycle`.

## Time on one screen (since 1.0)

`Time.SetLocal` holds a time of day on this client, including while joined to a
vanilla server. Use hours from midnight up to, but excluding, 24. It returns
null if there is no running client clock or the game cannot show that hour.
The server's clock, saved time and other players' displays keep running.

```csharp
using var noon = Time.SetLocal(12);
if (noon is null) return;
await Task.Delay(2000);
if (Time.Local is { } clock)
    Log.Info($"Here {clock.ShownHours:F2} h, on the server {clock.TrueHours:F2} h");
```

Keep the lease for as long as you want the view. Each mod has one hold. Its
newest lease replaces its previous one, and the latest mod's request wins.
Dispose it or unload the mod to reveal the earlier hold. When the last one
ends, the display advances to the next matching time over at most one game
cycle of extra movement. `CatchingUp` tells you when this is happening.
The local clock keeps accepting syncs throughout. Leaving the world ends all holds.
