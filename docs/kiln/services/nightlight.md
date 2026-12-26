# kiln.nightlight / NightLight: how dark the night is drawn

A mod can make the game's nights darker (or brighter) while torches, lanterns, spells and the HUD keep their own light. A server mod
holds it for everyone or for one player; a client mod for its own player. Since 0.2.0-dev.33.34.

**Experimental.** Built by reading the game client's code. Seen in a real game on 2026-12-25 (Windows, a player's own world): the sky
and the trees get darker, dusk and dawn stay smooth, a client mod's hold goes before the server's and gives way to it again. Still
open: caves, a base with many torches, foggy nights, the stars and the moon's disc, one player's night beside another player's
([docs/re/night-light.md](../../re/night-light.md)).

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_nightlight.h` (`kiln.nightlight` v1) |
| Native | `native/services/nightlight/` → `kiln/services/kiln-nightlight.dll`. Client only |
| Managed | `managed/services/Kiln.Vfx/` (`NightLight`, `ClientNightLight`, `NightLightOptions`, `NightLightState`, `NightLightDrawn`, `NightLightEye`) |
| Network | Kiln channel `kiln:nightlight` v1, `required: false` |
| Signatures | `sigdb/symbols/client.d/night-light.json` (features `render.night_light`, `render.night_fog_glow`) |
| Tests | `native/services/nightlight/tests/run.sh`, `managed/tests/Kiln.Contract.Tests/NightLightContractTests.cs` |

## C#
```csharp
NightLight.Hold(0.25f);                                        // server mod: a dark night for everyone
NightLight.HoldFor(player, NightLightOptions.Of(0f));          // near black for one player
NightLight.Hold(new NightLightOptions { Moon = 0.2f, Sky = 0.3f, Fade = TimeSpan.FromSeconds(30) });
NightLight.ReleaseFor(player);
NightLight.Release();                                          // this mod's hold for everyone

ClientNightLight.Hold(0.25f);                                  // client mod: this screen only
NightLightState now = ClientNightLight.State;                  // what is in force here, and whose it is
NightLightDrawn drawn = ClientNightLight.Drawn;                // what this screen draws right now
NightLightEye eye = ClientNightLight.Eye;                      // the game's automatic exposure in the last picture
```

| `NightLightOptions` | Default | What |
|---|---|---|
| `Moon` | 1 | the moon's light on the ground and the clouds |
| `Sky` | 1 | the moon's light in the visible sky and the sky cube (the bounced light follows it) |
| `Ambient` | 1 | a factor of its own on the bounced sky light |
| `FogGlow` | 1 | the light the fog gives off by itself (rain and fog at night) |
| `EyeLimit` | null | the highest exposure the game's automatic exposure may reach at night; null: Kiln's default (below) |
| `Fade` | 2 s | the way there, and back again when the hold ends (at most 1 hour) |

Every strength: 1 is the game's own night, 0 is none of that light, above 1 is brighter (Kiln warns once). `NightLightOptions.Of(x)`
and `Hold(x)` set `Moon`, `Sky` and `FogGlow` to x and leave `Ambient` at 1, because a darker sky already lowers the bounced light.
A negative or not-a-number strength, an `EyeLimit` of 0 or less and a negative `Fade` throw `ArgumentException`.

### Holds
- One hold per mod and target (everyone, or one player). The newest wins; when it ends, the one beneath comes back.
- A hold for one player goes before every hold for everyone, however new.
- On a player's screen a client mod's hold goes before the server's.
- A mod's holds end when it unloads. A player's holds end when that player leaves. Holds for everyone outlive a hosted world.
- A mod that has unloaded can't hold or release anything: the call does nothing, said once in the log.
- `NightLight.State` is what is in force for a player without a hold of their own, `StateFor(player)` for that player;
  `ClientNightLight.State` is what is in force here. Each has `Held`, the values asked for, `EyeLimit`, `HeldBy` (the mod id, or
  empty), `DisplayName` (the mod's name, or "The game's night"), `FromServer` and `OwnHold` (the calling mod's own hold).
- `ClientNightLight.Drawn` is what the screen has got to: the strengths after the fade so far, and 1 wherever the game's own light is
  drawn (nothing held, the night light off here, its hooks not placed yet, a lost connection, the main menu).
- A hold's `Fade` is the way to it and, when it ends, the way back, also to the hold beneath. The same night held again with a
  shorter fade gets there sooner; with a longer one it stays on its way.
- Any thread.

## Who sees what
- The server side (a dedicated server, or a hosting client) sends each Kiln client what is in force for its player, when that
  changes, on `kiln:nightlight`. The message carries the values, so a player needs Kiln and not the mod. A player who joins gets it
  within about a second. A client drops it at once when it leaves the server, and a hosting client when it leaves its world.
- **A player without Kiln, or with an older Kiln, sees the game's night.**
- **Enemies see as well as before.** Only what is drawn changes; `sight.nightFactor` is the server's own value.
- `NightLight` called in a game that joined a server changes nothing there (one warning, and `NightLight.Available` is false); use
  `ClientNightLight`.

## What changes in the picture
- Night only. The strengths are weighted by the game's own fade of the moon, which begins as the sun goes under the horizon, so
  dusk and dawn stay the game's soft change and the day is untouched: by day nothing is written.
- One value for the whole picture. A dark valley seen from a bright hill is not possible this way.
- Torches, lanterns, spells and glowing materials have lights and factors of their own, which are not touched. The HUD is drawn
  over the picture.
- **The automatic exposure.** The game brightens a dark picture, which would take most of the darkening back and make torches
  glare. While a night is darkened Kiln limits the exposure at night and counts pure black as dark, by as much as the night is
  darkened.
- **Kiln's default limit** is 3.62, the exposure where the game stops the second one it computes (at an average brightness of 1/128
  in the game's measure, `Eye.Brightness` -7). An exposure of 3.62 or less stays the game's. A higher one becomes 3.62, but never less
  than the game's times the lowest strength: a hold at 0.9 takes a tenth from it at most, so a hold near 1 changes the picture little.
- The limit applies to the whole picture wherever the player is, so **a very dark cave or windowless room can look darker at night
  than in the game**, although its own lights are untouched: by the same rule, and at the darkest the exposure is 29 % of the game's.
- To choose a limit of your own, read `ClientNightLight.Eye.Exposure` on an ordinary night (a hold with every strength 1 starts the
  reading without changing anything) and set `EyeLimit` to it. A limit you name applies in full, in a cave too.
- Above 1 the exposure may take much of the brightening back.
- Not checked: the map, under water, the Shroud (its own fog colour probably stays).

## Where it is off
`ClientNightLight.Available` is false and `ClientNightLight.Reason` (also in `kiln.log`) says why:
- a game build Kiln has not read the places on (they are read on the client builds listed in the features' `qualification`);
- `render.night_light` did not resolve, or hooks are off;
- a value in the game's memory that can't be right, or a failed read or write: off until the game restarts.

The fog's glow is a part of its own (`FogGlowAvailable`, `render.night_fog_glow`): the rest works without it, and a rainy night can
then still glow. A dedicated server has no `kiln-nightlight.dll` running and draws nothing.

## How it draws (native)
No hook is placed until the first hold. Then five `kiln.hooks` mid links inside the game's own functions, each after the game has
stored a value and before anything reads it:

| Link | What | Thread |
|---|---|---|
| `night/client.LightDone` | the moon's colour (sky), and at night the active light and the clouds' light; world pictures only | draws the frame |
| `night/client.SkyLightDone` | the bounced sky light (`Ambient`) | draws the frame |
| `night/client.EyeHistogram` | the black part of the exposure's histogram | draws the frame |
| `night/client.EyeDone` | the exposure limit, and the read behind `Eye` | draws the frame |
| `night/client.FogGlowStored` | the fog's own light (`FogGlow`) | updates the fog |

Every read and write is guarded and every value is checked for being what the offset says before anything is written. A released
night is written back to nothing: the game computes each of these values anew for every picture.
