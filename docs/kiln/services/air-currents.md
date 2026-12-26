# Air currents for gliders (Kiln.Rules, since 1.0)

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
        SoftEdge = 2, RampIn = 0.5, RampOut = 1
    };
    return AirCurrents.Create(air);
}
```

## Set the shape and time

- `Foot` is the centre at ground level. `Ceiling` is an absolute world Y. For a round column set
  `Radius`. For a box set `Radius` to the half-width along X and `HalfDepth` to half the length along Z.
  Inside the side wall the speed rises linearly over `SoftEdge` metres. Right on the wall it is zero.
- `Speed` is in metres per second. A negative value pushes down to the foot. Where currents overlap,
  the greatest absolute speed after edge and ramps wins. The oldest handle wins ties. This keeps two
  mods sharing a fire from doubling the lift and gives both sides the same answer in any arrival order.
- `Delay`, `Duration`, `RampIn` and `RampOut` are seconds. Times round up to whole 60 Hz clocks.
  Start is inclusive, end exclusive. Both ramps are linear within the duration. Where they overlap
  the smaller factor applies. `handle.Info.StartClock` and `EndClock` include the 45-clock (750 ms)
  notice Kiln gives the two sides. A newly joined player can start later.
- `handle.Update(air)` schedules a replacement on the same handle. `Dispose()` or mod unload withdraws
  it with the same notice. An order leaves the lists immediately on withdrawal. Its last announced
  steps can still lift the player until the stop clock. Natural expiry needs no extra notice.
  World close clears everything. Nothing is saved.
- Omit the second argument for everyone, including future arrivals. Pass a list of `EntityId` values
  for just those current connections. A player taking over an old slot gets no previous grant.
- A nonfinite number, zero or negative dimension or duration, a ceiling at or below the foot,
  or a negative edge, delay or ramp is an error. Values beyond these offline examples log one warning
  per world and still run. The position must fit the game's signed 32.32 coordinate.

| Offline examples | Largest value |
|---|---|
| Absolute speed | 24 m/s |
| Height, radius or half-width, half-depth, soft edge | 60, 5, 6, 2 m |
| Duration, delay, either ramp | 10, 1, 1 s |

## Read back and check a flight

`AirCurrents.All` and `Own` list scheduled orders on the server, including future starts.
`AirCurrents.For(player)` reports the last step's input clock, winning `CurrentId` (zero outside),
signed `Speed` and signed `Lift` in metres before collision. On a joined client only that player's
prediction is known. `Support` is `Pending` while waiting for the peer or its stage, `Unavailable`
without the matching service, and `Ready` when supported and any required stage has confirmed.
The local capability is `rules.air_currents`. A 33.x client never advertises the feature and a
33.x server never announces it. Neither side needs a mod installed on the player's machine.

On the server, `PredictedLift` is null until the corresponding report arrives. `Disagreements`
counts matching clocks with a different first predicted contribution or winning current for that
connection. A replay cannot inflate the count. Missing reports do not count as matches. Check it
in server chat with `/kiln rules` or `/unlimitedflight status`. The admin `rules` operation with
`entity` includes `airDisagreements`.

## How it moves

The server sends timed edits on the rules channel. The [prediction storage](systems.md) and server
sample by the movement job's clock, using the accepted packet clock when the server just applied
remote input. An older replay uses the earlier shape and speed. Kiln retains up to 256 clocks
of replay history. Delivery later than the advance notice or a correction older than that window
can still cause a correction on screen.

Kiln adds only a vertical distance to the step after velocity integration and before the game's
collision sweep. A rock ceiling can stop the movement. [GlideSink, GlideBoost, GlideSteer and
GlideTurn](rules.md) still govern the glider. The server's `maxGlideSpeed` limits its own speed.
The air adds height without adding speed or changing landing or fall-damage rules.

**What has been checked offline.** The game programs and both builds' layouts were inspected.
`KilnHarness.AirStep` exercises the schedule, eligibility and comparison without simulating collisions.
A real flight, collision with rock, replay under real network conditions, and what the pilot and a
second player see on a dedicated server or a host still need a game test.
