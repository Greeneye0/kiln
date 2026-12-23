# The numbered effects test (larger VFX table)

A test mod for Kiln's table of 4,096 VFX resources ([services/vfx.md](../../../docs/kiln/services/vfx.md#the-larger-table-since-020-dev3329)).
It has as many effects as you ask for, and nothing plays by itself. **No effect at index 2,048 or above has been seen in a
game until someone has done the steps below.**

The game's own 1,611 effects come first, so, with no other mod that has effects, mod effect N has index 1,610 + N:

| Mod effect | Index | Colour |
|---|---|---|
| 437 | 2,047, the last of the game's own table | red |
| 438 | 2,048, the first past it | green |
| 2,485 (and 2,486) | 4,095, the last of Kiln's | blue |
| every other | | grey |

## Make it

One of four cases, each into a new folder outside the worktree:

```sh
python3 mods/tests/vfx-cap-test/generate.py --case 2485 --output /path/to/fixtures/2485    # or 437, 438, 2486
dotnet build -c Release /path/to/fixtures/2485/VfxCapTest.csproj
```

Copy `VfxCapTest.dll`, `kiln.mod.json` and `blocks/` from the build output (`bin/Release/net10.0/`) into a `vfx-cap-test`
folder in the test profile's mods folder, one case at a time. The other DLLs there are Kiln's own: leave them. Use a test profile and a test world. For the exact counts, turn off other mods that have effects.

## Keys (rebind them in the Kiln menu)

| Key | Plays |
|---|---|
| Shift+F7 | effect 437, 5 m ahead |
| Shift+F8 | effect 438 |
| Shift+F9 | the last effect |
| Shift+F10 | the last effect 200 times, through the game's own path; only when the game was not given it |
| Shift+F11 | a game effect (the player's fireball explosion) |

Host the world: a joined player cannot place the effects. Each play also writes the budget and the `vfx.expanded_room`
line to kiln.log.

## Test in the real client

1. **Today's mods only** (without this mod). kiln.log says `vfx: the game's effect table holds 2048: …`. Everything plays
   as before.
2. **The edge.** Case 437: the log says 2048, and Shift+F7 shows red. Case 438: the log says `vfx: the game's effect table
   holds 4096 (2048 without Kiln): …`; Shift+F7 shows red and Shift+F8 green.
3. **Full table** (case 2485, so all mods together have exactly 2,485). The log says 4096. Shift+F7, F8 and F9 show red,
   green and blue.
4. **Second world in the same session.** Back to the menu, load another world, play the same three.
5. **Leave the game** from the menu with the full table. It closes without a crash report.
6. **One too many** (case 2486). One `vfx:` line refuses the whole mod, and each of its effects then repeats it with a
   `blocks:` line of its own. Other mods' effects and Shift+F11 play.
7. **The check fails on purpose.** Start case 2485 with the environment variable `KILN_VFX_TEST_LIVE_LIMIT=2048` (under
   Steam's launch options on Linux: `KILN_VFX_TEST_LIVE_LIMIT=2048 %command%`). The game starts, with one log line for each
   mod left out. Press Shift+F10 and wait for `… refused by the guard`. Then Shift+F11 and a sound of the game still work.
8. Steps 3 to 5 once on **Windows** and once under **Proton**.

If a step fails, keep that start's kiln.log and the crash report. To go back to the game's own table, set
`{"expandedRoom": false}` in `kiln/config/vfx.json`.
