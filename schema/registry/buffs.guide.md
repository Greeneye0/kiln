## Edit it from a data pack

`buffs` is [kiln.gamedata](../../services/gamedata.md)'s buff data under Kiln names. A game buff has no debug name: its id is `game:buff_<its 32-bit id as 8 hex digits>`
(`game:buff_5f425faf` is the Poisoned debuff, the id kiln.gamedata shows). Fields: `duration` (seconds), `stacking` (what applying it again does),
`magnitude` (its one amount) and `tick.interval` (a ticking buff's wait between ticks, seconds; both buffs 0.1.1), the raw map
`configs` (every config the buff carries by the game's id; buffs 0.1.2), and the read-only `kind` and `saved`.

- `"field": "duration", "op": 20`; `"field": "stacking", "op": "refresh"`.
- `magnitude` is the buff's one amount, whatever it changes (a slow's share of movement speed below 0, a burn's fire damage per
  tick, a regeneration's points). Only a buff that carries exactly one amount has it (56 of the game's 274 on this build); a buff
  with none or with several (the food buffs) reads `null` and refuses an edit for that buff alone, so a relative op needs a
  selection of buffs that have one. A whole-number amount refuses a fraction (`not_exact`).
- An item that applies a buff with an amount of its own replaces the buff's amount every time it applies it: the bandages', the
  health and fog potions', a bad food's slow and the bleed and burn gems' buffs are edited through the item's field
  ([items](items.md) `restore.*`, `bonus.*`, `gem.*`), not `magnitude` (an edit of such a buff's magnitude is applied and reported
  applied, but changes nothing where its item applies it).
- `tick.interval` is the config the buff's program waits on between two ticks (a burn, a shock, a poison that spawns its damage);
  Kiln maps the programs it has read, so a buff of another program, or one whose record leaves the time to its program, reads
  `null`.
- `magnitude` and `tick.interval` are read when the buff starts: the next application takes an edit, a running buff keeps what it
  started with.
- `configs` is **raw** (at your own risk): `"field": "configs.0xf76e2e08", "op": {"mul": 2}` edits one config by the game's id,
  in the kind it has on that buff (whole numbers refuse a fraction, `enum` takes the config's own value names, `reference`,
  `scaled` and `other` are read-only). Kiln proves the edit is read, written and taken back, never what a key does; a key that is
  the buff's magnitude or tick interval is that field (one value, two names: the later edit wins, Conflicts shows both). A buff
  without the key refuses the edit; the raw map adds no config ([the raw map](README.md#raw-configs-buffsconfigs-the-raw-tier)).
- A buff **applied with a time of its own** (an item, an ability or a program that gives one) keeps it: `duration` is the time
  of an application that gives none. A food buff's time is also scaled by the world's food buff duration setting.
- No raw paths and no entry remove. **Entry add** (0.2.0-dev.32, GameStart only): `{"registry": "buffs", "entry": "add", "id":
  "<mod>:<name>", "like": "game:buff_5f425faf"}` (C# `Buffs.AddLike`) is a kiln.gamedata buff clone of the like buff (one record of
  the process's buff room); the fields given are its own. A buff clone a mod makes through kiln.gamedata or a status block is an
  entry of its mod too (`<mod>:<its name without "<mod>.">`): registry.json lists it, other mods' edits reach it. The old `buffs`
  data-pack section (the game's own paths) keeps working; a registry edit is the later layer and wins (reported).

## Edit it from C#

```csharp
[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad | RegistryEntryPoint.HotReload)]
public sealed class Poison : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;                      // kiln.registry: the host's registry transport
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            var poisoned = stage.Buffs["game:buff_5f425faf"];
            poisoned.Duration = TimeSpan.FromSeconds(20);
            Log.Info($"Poisoned: {poisoned.Duration.TotalSeconds:0} s, {poisoned.Kind}, applied again: {poisoned.Stacking}");
        });
    }
}
```

`stage.Buffs` is a `RegistryEntries<BuffEntry>` (`Duration` a `TimeSpan`, `Stacking` a `BuffStacking`, `Magnitude` a `double`,
`Tick.Interval` a `TimeSpan`, `Configs` a `RegistryRawMap`, `Kind` and `Saved` read-only; a buff without a value reads 0: tell such
buffs by id, never by a 0). `burn.Configs[0xf76e2e08]` is one config (`Kind`, `Value`, `Values`) or null, `burn.Configs.Set(key, value)`
sets it. The complete mod: [SpellRegistry sample](../../../../mods/samples/SpellRegistry/SpellRegistryMod.cs).

## Views

`RegistryViews.Find("buffs")` is the stable view; `abilities.timing.buff` moves *when* an ability applies a buff, this
registry says how long it lasts ([abilities](abilities.md), [views.md](views.md)).

## Worked example

Poisoned lasts 20 seconds and a second application restarts it:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "buffs", "select": { "id": "game:buff_5f425faf" }, "field": "duration", "op": 20 },
      { "registry": "buffs", "select": { "id": "game:buff_5f425faf" }, "field": "stacking", "op": "refresh" }
    ]
  }
}
```

The next new application takes the time; a buff already running keeps its end.

## In multiplayer

Buff fields are the server's alone (`serverOnly`): the server applies the buff and a client shows the time the server gave it.
`magnitude` is the exception (`now`): a buff's tooltip row that shows its amount follows on Kiln clients through the content sync.
A pack of buff edits is `clients: none`, or `kiln` for `magnitude`'s tooltip ([choosing clients](README.md#registry-only-packs-choosing-clients)).

## Known limits

- `replaceAtEnd` is applied by the game as `replace` on this build. A buff in the same place as another (a food slot) always
  replaces it, whatever `stacking` says.
- A running buff keeps its end; refresh restarts it with the length it started with.
- A food buff's amounts are its food's (the buff reads `null`); see the items fields above for the buffs items fill.
- `tick.interval` covers only the programs Kiln has read; a game update that changes a mapped program under the same id is checked
  by `regmap_check.py --exe`, not by the proof.
- Seen on a joined client (a mod author's report, 2026-12-26: client 27410447, 0.2.0-dev.33.36): buff clones made with kiln.gamedata,
  with their own values and icons, work on enemies with their effects, timing and icons.
- Not yet seen in a real game: a registry edit's changed magnitude or tick rate in play.
