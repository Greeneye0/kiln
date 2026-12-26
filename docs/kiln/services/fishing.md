# Fishing

Since mod API 1.0.0. The game hands out one item for each catch, a number fixed in its code. Kiln lets a mod change that
number, and the [`fishing` registry](../modding/registries/fishing.md) holds the data around it: how long a bite takes, how
many tries a fish makes, what each fishing spot can roll.

Server world only: a dedicated server, or the game of the player who hosts. Players need no mod, and 33.x or unmodified
game clients work against a 1.0 server that uses it.

## What you can do

| You want | Use |
|---|---|
| more fish per catch, for everyone | `Fishing.SetCatchRule`, or `fishing.catchCountFactor` in data |
| more for one player, or for one item | `SetCatchRule` with `Player` or `Item` |
| to decide each catch as it happens, or stop it | `FishCaughtEvent` |
| to see the rules in effect | `Fishing.CatchRules()` |
| bite waits, attempts, spots, spawn tables | the [`fishing` registry](../modding/registries/fishing.md) |

Check `Fishing.Available` first. It is false where Kiln did not find the game's catch handout on this build or cannot tell
fish from boots and treasure there (capability `fishing.catch_count`, which gives the reason), and on a player who only joined
someone else's game.

## Three fish per catch, not for boots and treasure

```csharp
public sealed class MoreFish : Mod
{
    public override void OnLoad()
    {
        if (!Fishing.Available) return;
        // a rule is for fish unless it says otherwise, so boots and treasure stay at one
        Fishing.SetCatchRule(new FishingRule(Factor: 3, Catches: FishingCatches.Fish));
    }
}
```

The rule is yours until you dispose it or your mod unloads.

## How the number is worked out

For each catch Kiln starts at the game's 1, then:

1. multiplies by the catch template's `catchCountFactor` from the registry;
2. applies each matching rule, in the order the rules were set: a rule with `Count` sets the number, any other rule
   multiplies by `Factor` and then adds `Add`;
3. rounds to the nearest whole number (never below 0);
4. posts `FishCaughtEvent`, where a handler can change the number or cancel.

0 items means nothing is handed out. Kiln puts no upper limit on the number. Above 100 it writes one warning to kiln.log
for each mod.

## The catch event

```csharp
public sealed class LuckyAnglers : Mod
{
    public override void OnLoad() => Events.On<FishCaughtEvent>(e =>
    {
        if (e.Kind != FishingCatch.Fish) return;
        Log.Info($"{e.Player} caught {e.Count} x {e.DisplayName}");
        e.Count += 1;          // one more than the rules gave
        // e.Canceled = true;  // or nothing at all
    });
}
```

While a handler is subscribed the game holds the catch for one step, so the handler runs on the tick thread. Without a
handler nothing is held. If a handler fails, or its mod unloads meanwhile, the player gets the number the rules gave.

## Data

Set `catchCountFactor` on the `fish` entries from a data pack or from C#; see the
[`fishing` registry](../modding/registries/fishing.md) for both.

## Known limits

- The fishing, rod and bait fields are enabled on client 27410447 and server 27410843. Their effects still need a
  check in a game. Catch rules and `FishCaughtEvent` work independently of these fields.
- Not yet tried in a running game: the handout with a changed number, telling fish from boots and treasure, the one-step hold
  for an event handler, and a canceled catch.
- A catch that does not fit the player's inventory: the game's code takes the whole catch back, as it does with one fish and a
  full inventory. What the player then sees with a larger number was not tried either.
