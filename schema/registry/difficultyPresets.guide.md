## Edit it from a data pack

A preset is a complete block of world settings that the host chooses when it starts a named-preset world. This registry has
four entries: `game:default`, `game:relaxed`, `game:hard` and `game:survival`. Each holds the same 38 settings; its display name
is Default, Relaxed, Hard or Survival. Entries are named by their read-only `presetId`, **not their position in an array**.
A preset cannot be added, removed or renamed.

Select the named preset whose settings you want to change. For example, `"registry": "difficultyPresets"`,
`"select": "game:hard"`, `"field": "playerHealthFactor"`, `"op": 2.5` gives Hard a player-health factor of 2.5. The full JSON
example is [below](#worked-example). A relative operation such as `"op": {"mul": 2}` multiplies the value below this mod, as
in any registry.

Every setting applies after a **restart**, and may be authored only at `GameStart`: it does not change a running world's
active settings. Choose that named preset in the server or world configuration for its settings to be used; existing worlds
using that preset also take its values at the next start. `Custom` is not a fifth preset entry: it uses the world's saved or
configured settings, with bounds from the separate [difficulty](difficulty.md) registry.

Duration fields (`fromHungerToStarving`, `dayTimeDuration`, `nightTimeDuration`) use **seconds** in JSON. They are not the
minute-valued slider steps in the menu. Enum values use the camelCase names in the field table, such as `noTombstone`.
The schema uses the storage types' full numeric ranges, not the game's stock difficulty caps.

## Edit it from C#

```csharp
[RegistryEntryPoints(RegistryEntryPoint.GameStart)]
public sealed class HardPresetEditor : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            var hard = stage.DifficultyPresets["game:hard"];
            hard.PlayerHealthFactor = 2.5;
            hard.TombstoneMode = DifficultyPresetTombstoneMode.NoTombstone;
            hard.DayTimeDuration = TimeSpan.FromSeconds(1234.5);
        });
    }
}
```

`RegistryStage.DifficultyPresets` holds `DifficultyPresetEntry` values, keyed by the four preset ids. The settings are typed:
float factors use `double`, durations use `TimeSpan`, and enum fields use the generated `DifficultyPreset...` enums.
`PresetId` is read-only (`DifficultyPresetIdentity`). A later entry point (`WorldLoad`, `ModLoad`, `HotReload` or
`Registries.Change`) cannot apply these restart fields: it is refused `RestartRequired`.

## Views

`RegistryViews.Find("difficultyPresets")` is the stable view of the four preset definitions and their composed values. It is
not the running world's active settings and not the settings menu's copies. An edit here changes the preset definition the
host will choose after a restart, not whichever settings a currently running world holds.

## Worked example

Give Hard a player-health factor of 2.5, no tombstone, and a day lasting 1,234.5 seconds (20 minutes 34.5 seconds). This is the
same combination as the C# example and the native boot-writer test:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "difficultyPresets", "select": "game:hard", "field": "playerHealthFactor", "op": 2.5 },
      { "registry": "difficultyPresets", "select": "game:hard", "field": "tombstoneMode", "op": "noTombstone" },
      { "registry": "difficultyPresets", "select": "game:hard", "field": "dayTimeDuration", "op": 1234.5 }
    ]
  }
}
```

For a pack containing only these registry edits, use `"side": "both"` and `"clients": "none"` in its `kiln.mod.json`.
Install it on the dedicated server or on the client that hosts the world. `side: both` lets the same pack work on either
kind of host; it does **not** require joining players to install it. Select Hard and restart the host to use these values.

## In multiplayer

The dedicated server or hosting client chooses the preset and **sends the actual settings block to joining clients**. A
joining player does not select a preset from their own local table, so **joining players need neither this mod nor Kiln**
merely to receive these settings. These fields are `joinedClient: serverOnly`: there is no client-held preset copy that must
match at join. Other features in a mixed mod can still require Kiln or the mod on clients; the advice above is for these
registry edits alone.

This also works for single-player worlds: the local client is the host and needs the mod itself. A mod installed only on a
joining, non-hosting client cannot change the host's settings.

## Known limits

- The settings menu holds **its own copies** of the presets, separate from these authoritative definitions, so it can show
  the old preset numbers and comparisons even when the host uses the edited settings. Editing this registry does not update
  those menu copies or its slider choices. The sliders' steps are the separate [`difficultyUi`](difficultyUi.md) registry
  (since 0.2.0-dev.32.2, edited on each player's own game); the menu's preset descriptions and comparisons are in neither.
- `fishingDifficulty` applies only on game builds before 1313305. The game then took it out of the world's settings: it is each
  player's own setting now, so a preset has no place for it and an edit of it is refused with that reason. To change the
  fishing fight itself, edit [`balance.fishing`](balance.md), one set per difficulty.
- All writes need a host restart. Reloading a pack, changing worlds without restarting the process, or rejoining alone is
  not a live update of these definitions.
- Editing a named preset does not edit Custom settings, the separate difficulty bounds, or an already-running world's
  active settings. It cannot create a fifth preset or change `presetId`.
- Full storage-type ranges are not a guarantee that every value makes sense in gameplay; no extra gameplay caps are imposed
  by this registry.
- `fishingDifficulty` was removed from the game's settings block in game build 1313305 (27054986/27054636) and later; edits
  of it are refused as unmapped on those builds.
- Native byte-backed tests cover reordered preset identities, float/enum/time writes and read-only refusal. A real host
  using the edited preset after a restart, and a joined player receiving its settings, have not yet been checked in game.
