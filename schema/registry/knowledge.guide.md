## Edit it from a data pack

Use `registry.alter` with registry `knowledge`, field `skillPoints`, and a flag id such as `game:knowledge_00ec3c3e`.
The ids are enumerated from this game build, not a fixed list. The read-only `kind` is derived from the game's named knowledge queries, independent of the reward amount. `*` selects every skill-point reward. Numeric operations
(`set`, `add`, `mul`, `min`, `max`) use the ordinary registry composition rules.

## Edit it from C#

Use the existing registry transport and the generated knowledge reward entries at GameStart. These are restart fields.

## Views

The `knowledge` view lists this build's reward flags and their effective `skillPoints`.

## Worked example

`mods/samples/SkillPointRewards` uses `balance.skillPoints.shroudRoot = 2`, `balance.skillPoints.elixirWell = 4`, and `balance.skillPointsPerLevel = 3`. A per-entry `knowledge.skillPoints` edit always wins over these family controls, regardless of pack order. Several per-entry edits retain normal registry layering.

## In multiplayer

Install the same data pack on the server and clients, then restart the game. The join check and every award use the
world's captured resource, including when a recorded recipe makes Kiln serve a knowledge override.

Another mod may write the same amounts at run time, such as a ShroudForge Lua mod like Unified Tweaks Live or a native
DLL. Such a mod writes the game's own copy of the table. Since 0.2.0-dev.32.14 Kiln keeps the copy the game reads in step
with it (kiln.assets, `KILN_ASSET_PUT_GAME_LAYOUT`, [assets.md](../../services/assets.md)):
- An amount your pack sets (`knowledge.skillPoints` or a family control) keeps your pack's value. kiln.log says "keeps
  Kiln's value" once per amount.
- An amount your pack leaves alone follows the other mod.
- An edit to the game's own value sets nothing, so that amount also follows the other mod.

## Known limits

Each reward is a byte (0–255); Kiln widens their total to 32 bits. Point grants can only unlock whole unowned reward flags;
a request that cannot be represented exactly applies the greatest fitting amount and reports that amount.

The current registry writes `skillPoints[].amount` and leaves `playerKnowledge.values[].unlockedSkillPoints` unchanged. The
latter field's purpose remains unverified.
