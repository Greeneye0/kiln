# Air currents for gliders (Kiln.Rules)

Since mod API 0.2.80 (0.2.0-dev.33.37).

A server mod can put a column of rising air above a fire. An open glider gains height as it flies
through the column. Closing the glider, sitting down, dying or flying out stops the lift. A player
with an older game client or no Kiln glides as usual. The server waits for that player's game to
confirm its movement stage before applying any lift.

Call this on a server tick with the fire's position. Keep the returned handle if the fire can go
out early. This column runs for ten seconds and lifts up to 60 metres above the fire. The glider
still sinks and can leave the column, so reaching that height depends on the flight.

```csharp
private static AirCurrent? AboveFire(WorldPosition fire)
{
    if (!Capabilities.Is(AirCurrents.Capability)) return null;
    var air = new AirColumn(fire, fire.Y + 60, 5, 18, 10)
    {
        SoftEdge = 2, SoftTop = 7, RampIn = 0.5, RampOut = 1
    };
    return AirCurrents.Create(air);
}
```

## Set the shape and time

- `Foot` is the centre at ground level. `Ceiling` is an absolute world Y. For a round column set
  `Radius`. For a box set `Radius` to the half-width along X and `HalfDepth` to half the length along Z.
  Inside the side wall the speed rises linearly over `SoftEdge` metres. Right on the wall it is zero.
- `SoftTop` and `SoftBottom` do the same below the ceiling and above the foot. Both are zero unless you
  set them, which gives the full speed from end to end with a hard stop at the ceiling. With a soft top a
  glider comes to rest where the air is as strong as its own sink. In 18 m/s of air with a ceiling at 45 m
  and `SoftTop = 7`, a glider that sinks at 3 m/s settles at about 43.8 m. The end factor (the weaker one
  where both reach), the side and the ramps are multiplied.
- `Speed` is in metres per second. A negative value pushes down to the foot. Where currents overlap,
  the greatest absolute speed after edges and ramps wins. The oldest handle wins ties. This keeps two
  mods sharing a fire from doubling the lift and gives both sides the same answer in any arrival order.
- `Delay`, `Duration`, `RampIn` and `RampOut` are seconds. Times round up to whole 60 Hz clocks.
  Start is inclusive, end exclusive. Both ramps are linear within the duration. Where they overlap
  the smaller factor applies.
- `AirCurrents.Notice` is the time every player's game needs to hear of a change, 0.75 seconds. `Delay`
  counts from your call, and a start sooner than the notice waits for it. So `Delay = 1.6` starts 1.6
  seconds after the call, and no delay starts after 0.75. `handle.Info.StartClock` says which clock that is.
  A player who joins while air blows is lifted once their own notice has passed.
- `handle.Update(air)` schedules a replacement on the same handle. What blows goes on until the new version
  starts. World close clears everything. Nothing is saved.
- Omit the second argument for everyone, including future arrivals. Pass a list of `EntityId` values
  for just those current connections. A player taking over an old slot gets no previous grant.
- A nonfinite number, zero or negative dimension or duration, a ceiling at or below the foot,
  or a negative edge (any of the three), delay or ramp is an error. Values beyond these offline examples log one warning
  per world and still run. The position must fit the game's signed 32.32 coordinate.

| Offline examples | Largest value |
|---|---|
| Absolute speed | 24 m/s |
| Height, radius or half-width, half-depth | 60, 15, 15 m |
| Soft edge, soft top, soft bottom | 10 m each |
| Duration, delay, either ramp | 60, 10, 3 s |

## Call it off

`handle.Dispose()` or the mod's unload withdraws a current. It leaves `All` and `Own` at once, and
`handle.Info` then says `Withdrawn` with the real `EndClock`.

- **It hasn't started yet:** it never does. The server lifts nobody, however late you call.
- **It blows:** it goes on for the notice, or to its own end when that comes first, so that both sides stop
  at the same clock. The same goes for an update that is waiting: it never comes.

The player's own game may not have heard in time. A game runs ahead of the server by the way there plus a
few clocks, so its glider reaches the start before the server does. Counted for a player 150 ms away from
the server in each direction, with 18 m/s of air:

| Called off before the start | What that pilot sees |
|---|---|
| 0.35 s or more | nothing |
| 0.1 s, `RampIn = 0.5` | up to 1.1 m too high, put back after 0.35 s |
| 0.1 s, no ramp | up to 4.5 m too high, put back after 0.35 s |
| the last moment, `RampIn = 0.5` | up to 1.9 m too high, put back after 0.35 s |
| the last moment, no ramp | up to 6 m too high, put back after 0.35 s |

A shorter way shrinks both numbers, and a ramp shrinks the height. Other players see the server's glider,
which never rose. If you can tell early that a fire won't come, call it off early.

## Show it where it blows

A mod on the player's machine reads what that game was told, for embers, a shimmer or a sound:

```csharp
private static void DrawAir(Action<AirCurrentInfo, double> embers)
{
    var clock = AirCurrents.Clock;
    foreach (var air in AirCurrents.AnnouncedTo(Client.LocalPlayer))
    {
        if (clock < air.StartClock) continue;                 // told, but not blowing yet
        var strength = Math.Min(1, (clock - air.StartClock) / 60.0 / Math.Max(air.Column.RampIn, 0.01));
        embers(air, strength);
    }
}
```

- Each row has the place and size (`Column`), `StartClock`, the real `EndClock`, `Withdrawn`, the `Owner` mod
  and an `Id`. `AirCurrents.Clock` is the time on the same scale. On a joined game it is the clock its own
  glider is at, so what you draw fits what lifts. Divide clocks by 60 for seconds.
- An air that is over leaves the list. One that was called off before its start leaves at once. During an
  update there are two rows with the same `Id`, the first ending where the second starts.
- A current you created for certain players is never sent to the others, so it isn't in their list. A named
  player sees only their own entity in `Players`.
- A joined game knows only its own player and answers an empty list for anybody else. The server and a host
  can ask for any player and see what that player was told. A game that can't follow currents is told nothing.
- Both reads work on any thread.

## Read back and check a flight

`AirCurrents.All` and `Own` list scheduled orders on the server, including future starts.
`AirCurrents.For(player)` reports the last step. On a joined client only that player's prediction is known.

| `AirReading` | Unit |
|---|---|
| `Clock` | the step's last input clock, 60ths of a second |
| `Ticks` | how long the step was, 60ths of a second. One to three, zero without a reading |
| `Lift` | metres added over all of `Ticks`, before collision, signed |
| `LiftRate` | metres per second over the step, `Lift * 60 / Ticks` |
| `Speed` | metres per second of the winning air at its last clock in the step, signed |
| `CurrentId` | the winning current, zero outside |

Use `LiftRate` to ask whether a glider climbs. The server can group up to three clocks into one step, and air
can end or start inside it. A 6 m/s edge that gives 0.10 m in its last clock has the same `Lift` and `Speed`
in a step of one clock and in a step of three. At a sink of 3 m/s the first glider climbs at 3 m/s and the
second goes down at 1 m/s. Their `LiftRate` is 6 and 2.

There is no reading (`Ticks` is zero) before the first step and while the wing is closed. `Support` is `Pending` while waiting for the peer or its stage, `Unavailable`
without the matching service, and `Ready` when supported and any required stage has confirmed.
The local capability is `rules.air_currents`. A game older than 0.2.0-dev.33.37 never says it can follow
currents, and an older server never announces any. Players need no mod of their own for this.

On the server, `PredictedLift` is null until the corresponding report arrives. `Disagreements`
counts matching clocks with a different first predicted contribution or winning current for that
connection. A replay cannot inflate the count. Missing reports do not count as matches. An admin
reads it in server chat with `/unlimitedflight status` once a mod has used air currents, and the admin `rules` operation with `entity`
includes `airDisagreements`.

## How it moves

The server sends timed edits on the rules channel. The [prediction storage](systems.md) and server
sample by the movement job's clock, using the accepted packet clock when the server just applied
remote input. The server keeps a player's input until its own clock reaches the input's, so both sides
count the same clock for a step unless the input came late. An older replay uses the earlier shape and speed. Kiln retains up to 256 clocks
of replay history. Delivery later than the advance notice or a correction older than that window
can still cause a correction on screen.

Kiln adds only a vertical distance to the step after velocity integration and before the game's
collision sweep. A rock ceiling can stop the movement. [GlideSink, GlideBoost and GlideSteer](rules.md)
still govern the glider. The server's `maxGlideSpeed` limits its own speed.
The air adds height without adding speed or changing landing or fall-damage rules.

**What has been checked offline.** The game programs and both builds' layouts were inspected.
`KilnHarness.AirStep` exercises the schedule, eligibility and comparison without simulating collisions.
The numbers for a late withdrawal come from a calculation with both sides' real schedules, not from a flight.
A real flight, collision with rock, replay under real network conditions, and what the pilot and a
second player see on a dedicated server or a host still need a game test.
