# Night light and exposure (client)

Build 27410447, static reading; not checked in the running game. Kiln's night light ([services/nightlight.md](../kiln/services/nightlight.md))
is built on this.

`0x121e10 (out, renderer, LightSetup*, overcast)` computes the sun and moon light once per view. `LightSetup`: `+0` sun yaw, `+4` sun pitch, `+8` moon yaw, `+0xc` moon pitch, `+0x10` colour (mode 2), `+0x1c` mode (0 none, 1 world, 2 fixed light). Sun = `2^(6 - 3*smoothstep(overcast))`, white. Moon = `0.125 * (0.25301, 0.39476, 1.0)`, a constant. Sun fade = `clamp(elevation / 3 deg)`, moon fade = `clamp(-elevation / 3 deg)`, both from the sun's elevation.

Output (0x90 bytes): `+0x00` active direction, `+0x0c` active colour with fade, `+0x1c`/`+0x28` sun direction/colour, `+0x34`/`+0x40` moon direction/colour, `+0x4c`/`+0x58` blended direction/colour for clouds, `+0x70` sun fade, `+0x80` moon fade. The fog and sky pass `0x1c0b30` takes `skyColor0` (sun) and `skyColor1` (moon) from it for the sky and for the sky cube.

`0x1265d0` fills the light factors. As used for bounced light (`0x99d30`): `+0x14` sun, `+0x18` point lights, `+0x1c` GI, `+0x20` emissive, `+0x24..+0x2c` sky.

`0xa61e80` is the automatic exposure. 256 bins at `+0x60`; bin n = log2 luminance `(n-1)/255*24 - 12`, bin 0 counts as 0. The average `a` leaves out the darkest 28 % and the brightest 1 %. `f(a)` = -3 for a <= -10; `0.11042a - 1.8958` to -5.2; `0.52323a + 0.25081` to -0.25; then 0.12. `EV = clamp(clamp(a, -9, 4) - f(a), -10, 10)`, exposure = `0.18 / 2^EV`. Output `+0x3c` main, `+0x40` second (average clamped to -7..4, so at most 0.18 * 2^4.33125 = 3.623; main reaches 12.4 at -9), `+0x44` = 1/main (1 below 1e-6). `+0x54` and `+0x58` keep the last picture's main and second: the frame function reads all four after it (`0xa61c90`, `0xa61cb0`), so a value changed at the end is what the next picture calls the previous one. The frame function skips the call when there is no exposure object. What the second one is used for was not followed. No reader of `nightAdaptationStrength` was found; the shipped value is 0.

## The fog's own glow

`0x1bded0` builds the height fog's parameters from the fog object's `+0xe4..+0xec` (the glow colour). The game's fog update
(`fog/client.FogUpdate`) stores it there on every update, after copying it from the blended situation, so a factor applied right after
the store holds for that update and nothing has to be put back.

## Where Kiln changes it

Five places, all inside the game's functions, after the store and before the first reader (`sigdb/symbols/client.d/night-light.json`;
`native/services/nightlight/tests/nightlight_sigdb_test.py` checks each on every archived client build):

| Name | In | After | Register |
|---|---|---|---|
| `night/client.LightDone` | `night/client.SunMoonLight` (`0x121e10`), the world's path (light mode 1) only | the output block's two fades are stored; `0x122735`, 17 bytes before `0x122746`, where the other modes come in | `rdi` = the output block |
| `night/client.SkyLightDone` | `night/client.LightFactors` (`0x1265d0`) | the sky colour is stored | `rdx` = the factors |
| `night/client.EyeHistogram` | `night/client.EyeExposure` (`0xa61e80`), where new data is averaged | before the bins are summed | `rdi` = the exposure object |
| `night/client.EyeDone` | the same function | the exposure and its inverse are stored | `rdi` = the exposure object |
| `night/client.FogGlowStored` | `fog/client.FogUpdate` | the glow is stored | `r14` = the fog object |

The offsets inside the blocks are captured from each build's own instructions (the constants `night/*`). The first four run on the
thread that draws the frame, one after another within one picture; the last where the fog is updated. The three functions have one
caller each, the frame function `0x12dd40`, which also draws the icon scenes (light mode 2). A hook can take 14 bytes: at every site
they hold no place another branch jumps to.

Kiln's default at full night is `max(min(E, limit), E * s)` for the game's exposure `E`, with `s` the lowest of the moon's, the sky's and the bounced
light's strength (1 at most). No point of the picture was brighter than `1/s` times what it is now, and `E` never falls faster than the
average rises (the slope of `EV` over the average is 0.48 to 1), so without the night light it was at least `E * s`. `s` stands for the
part of the light that is left; a limit named by a mod is `min(E, limit)`.

### Overhead shelter since 1.0

In [kiln#459](https://github.com/frostdev-ops/kiln/issues/459), the starting vault requested 10.4 to 11.1
at midnight. The old fixed default of 3.62 darkened it even though taking out the moon barely moved its measured
brightness. Outdoors the change was larger, but the readings overlapped. A brightness threshold cannot tell them apart.

On client 27410447 the reflected `indoorsSkyNormalized` and `outdoorsSkyNormalized` belong to
`keen::AmbientParameterResource` at +0x40 and +0x44. These are sound settings. The client instead takes the last
rendered camera position and casts five lines through the client world's loaded terrain and building blocks.
All rise 32 metres, one vertically and four offset 24 metres in the cardinal directions. The fraction that miss
is sampled at most every 125 ms and smoothed over 250 ms. The default limit goes from the main eye's maximum
of 12.4 under a roof to the second eye's maximum of 3.62 outside. The same fraction controls the correction of
the black bin. No sample for half a second means easing back towards the outdoor rule. A mod's own limit keeps
the former histogram rule and needs no sample. See `native/services/nightlight/sky.h`.

## Open

Only the running game can show: the brightness and exposure of an ordinary night (whether 3.62 suits it), how dark 0.5, 0.25 and 0
look, whether torches stay as bright, the stars and the moon's disc, the glow of a rainy night, caves, the Shroud and under water,
dusk and dawn, the inventory and map, and a second player without Kiln.
