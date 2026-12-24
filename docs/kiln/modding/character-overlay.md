# Character overlays

Since 1.0, `Kiln.Visuals` lets a mod lay its own image over a whole character: the body, the armour and everything worn and held. Blood after a fight, mud after a swamp, ash, snow. The server sets the layers and every Kiln client draws them.

- **One layer runs across everything.** The image is projected onto the character's bind pose (three axes, blended by the surface normal), so it has no seam between body and armour, and it sticks to them through every animation. On a character of another size the pattern grows or shrinks with the body.
- **Your own image**, a PNG shipped in the mod's folder. No cooking and no art pipeline. Without an image, a layer is a plain colour.
- **It comes in by strength.** A blood layer can start with a few splashes and end drenched, from one image.
- **Every mod's layers are drawn**, ordered by priority. There is no limit on layers.
- **Players and creatures.** Players, humanoid NPCs and villagers with what they wear and hold; creatures with their own model.
- **Nothing is saved.** Layers live in Kiln only; saves and the game's components are not touched.

## A first layer

```csharp
if (Visuals.OverlayAvailable)
{
    Visuals.SetOverlay(player, new OverlayLayer
    {
        Key = "blood", Texture = "overlays/blood.png", Strength = 0.6f, FadeTime = 2, Cover = 0.85f, Roughness = 0.25f,
    });
    // later: wash it off over four seconds
    Visuals.ClearOverlay(player, "blood", fadeTime: 4);
}
```

Setting a layer with the same `Key` replaces this mod's layer, fading from the strength shown now. Setting the same layer twice does nothing, so a mod can call `SetOverlay` as often as its own state changes.

## From one strength to the next

Set the same `Key` again with the new `Strength` and a `FadeTime`. The layer goes there from the strength it shows at that moment, also in the middle of a fade, so it never jumps. More of the same image fills in; what is already there stays where it is.

```csharp
if (!Visuals.OverlayAvailable) return;
float[] stages = [0f, 0.25f, 0.6f, 1f];  // clean, scratched, bloodied, drenched
if (stage == 0)
    Visuals.ClearOverlay(player, "blood", fadeTime: 4);
else
    Visuals.SetOverlay(player, new OverlayLayer
    {
        Key = "blood", Texture = "overlays/blood.png", Strength = stages[stage], FadeTime = 1.5f,
    });
```

- Keep `FadeTime` above 0: with 0 the layer jumps to the new strength.
- Only the strength fades. A new image, `Color`, `Opacity`, `Cover` or `TileSize` shows at once.
- The server sends one small message for each change of `Strength`, nothing while a fade runs. Every client draws the steps in between itself.

The sample [mods/samples/OverlaySample](../../../mods/samples/OverlaySample/) has blood that builds up as a player is hurt, mud, plain-colour ash and `/overlay clean`, with its two images made by `make_overlays.py`.

## The layer

| Field | Default | Meaning |
|---|---|---|
| `Texture` | null | PNG path inside the mod's folder. Null: the plain `Color` (it then grows as `Fade`) |
| `Key` | `""` | Tells this mod's layers apart on one character (up to 256 bytes) |
| `Strength` | 1 | 0 to 1: how far the layer has come in |
| `FadeTime` | 0 | Seconds to reach `Strength` from the strength shown now (from 0 for a new layer) |
| `Growth` | `Spread` | `Spread`: the image's alpha is the order it fills in. `Fade`: the whole image fades in evenly |
| `Softness` | 0.15 | `Spread` only: the width of the filled part's edge, 0 to 1 |
| `TileSize` | 1 | Metres one image covers, on a character of normal size |
| `Color` | white | Tint over the image (alpha ignored) |
| `Opacity` | 1 | The most the layer ever hides |
| `Cover` | 1 | 0 stains what is under it (multiplies), 1 paints over it |
| `Roughness` | null | 0 mirror to 1 matt, such as low for wet blood; null keeps the surface's own |
| `Priority` | 0 | Higher is on top, across all mods (then by mod id, then key) |

Values that aren't finite or are out of range, `EntityId.None`, and a missing file or a non-PNG throw, naming the field.

## Images

- **PNG** (RGB or RGBA), up to 16,384 × 16,384 and 64 MiB (tested up to 4,096 × 4,096; larger warns once, [limits](limits.md#known-to-work-and-above-it)). **512 or 1024 square is plenty**: at the default `TileSize` of 1, a 512 image is 2 mm per pixel. Kiln makes the mip chain. `FadeTime` above 86,400 s warns once and works up to the wire's 4,294,967 s (`uint32` ms) limit.
- **Make it tile** in both directions, or the repeat shows as a line.
- **Alpha** (with `Spread`) is the fill order: high alpha shows first, low alpha last, **alpha 0 never**. At strength 1 every pixel with an alpha of 8 or more (of 255) is covered, so leave alpha 0 where the character should stay clean however high the strength goes.
- **Without an alpha channel** every pixel is alpha 255: use `Fade` for such an image.
- **Memory** on each client: about 1.4 MB of video memory for 512², 5.6 MB for 1024². One image is loaded once however many characters and layers use it.
- A new image in a hot reload is picked up without a game restart.

## Who sees it

- **Every player needs the mod.** Kiln does not send images over the network: a client draws a layer from its own copy of the mod's file. Declare `"clients": "mod"` (`<KilnClients>mod</KilnClients>`), so joining players get the mod from the server's modpack. A client without the mod or the file sees nothing of that layer. Its `kiln.log` says so once for each server, with the mod to install and whether the game has to be restarted (next section).
- **Different files.** If a client's copy of the image differs from the server's, the client's is drawn and Kiln logs it once.
- **Players without Kiln** see the character as the game draws it.
- **Late joiners** and players coming into range get the layers as they are, fades included.

## When a restart is needed

The overlay is a small block Kiln adds to the game's character shaders, and it adds it **only when an installed mod uses overlays**, so players without such a mod have the game's shaders unchanged. Kiln finds that out from your assembly (it names `OverlayLayer`) before the game makes its shaders.

- A mod that is **enabled while the game runs**, in a game that started without any overlay mod: `OverlayAvailable` is false on that client and the capability row says `restart the game: no mod used overlays when it started`.
- A **player who joins a server** whose mods use overlays, without such a mod of their own, sees none until the game is restarted, with the server's mods installed.
- A mod that Kiln **cannot recognise before it runs** (a native mod, or one that names `OverlayLayer` only through reflection or in a library it loads later) is noticed at its first `SetOverlay`; reading `OverlayAvailable` doesn't count. If that is too late for this start, Kiln remembers it, and the overlays are there after a restart.
- `"ui": { "overlayPatch": true }` in `kiln.json` (or `KILN_OVERLAY_PATCH=1`) adds the block at every start, which saves a mod developer that restart. `false` (or `0`) turns overlays off.
- A **dedicated server** draws nothing and needs none of this: `SetOverlay` works there.

## Lifetime

A layer belongs to an entity id and to the mod instance that set it. It goes when:

- the mod clears it, or the fade of a `Clear…` with a fade time ends,
- the mod unloads or reloads,
- the entity goes (a respawned player or creature has a new id: set the layer again),
- the world closes or the client disconnects.

## Preview and read back

On a client, `SetLocalOverlayPreview(layer)` puts a layer on your own character that only you see, for a settings window or a wardrobe; `LocalOverlayPreview(key)` reads it back and `ClearLocalOverlayPreview(key)` takes it off. A preview sits above the server's layers of the same priority.

`OverlayOf(entity, key)` answers this mod's layer with its current strength and the fade time left, `OverlaysOf(entity)` every mod's layers from bottom to top. Each is an `OverlayState`: `Mod` (the id of the mod that set it), `Mine`, `Key`, `Layer`, `CurrentStrength`, `FadeRemaining` and a `DisplayName` to show ("Blood and Mud: blood"). A layer that is being cleared reads with `Strength` 0 and the clear's fade time until it is gone. `OverlaysChanged` fires when the layers on an entity change (not for each step of a fade). These work on the server and on a Kiln client.

## API summary

| Member | Thread / side | Purpose |
|---|---|---|
| `Visuals.OverlayCapability` (`"visuals.overlay"`) | Any | Capability name |
| `Visuals.OverlayAvailable` | Any | `true` on a server, and on a client that can draw them |
| `Visuals.SetOverlay(entity, layer)` | Server, tick | Adds or replaces this mod's layer with `layer.Key` |
| `Visuals.ClearOverlay(entity, key, fadeTime)` | Server, tick | Takes one layer off; `true` if this mod had it |
| `Visuals.ClearOverlays(entity, fadeTime)` | Server, tick | Takes all of this mod's layers off |
| `Visuals.OverlayOf(entity, key)` | Any | This mod's layer, or null |
| `Visuals.OverlaysOf(entity)` | Any | Every mod's layers, bottom to top |
| `Visuals.OverlaysChanged` | Server tick; on a client its main thread, as changes arrive | The layers on an entity changed |
| `Visuals.SetLocalOverlayPreview(layer)` / `LocalOverlayPreview(key)` / `ClearLocalOverlayPreview(key)` | Client, any | Preview on your own character only |

## What it does not cover

- The character previews of the inventory and the character editor.
- See-through materials, and emissive parts: glowing runes glow through mud.
- Held items and hats are covered in their own space at the same scale, so the pattern does not run on from the hand into the weapon.

## If nothing shows

`kiln/logs/kiln.log` says why, once per mod and reason. Look for `character overlays are off:` (the switch, the game's graphics driver or an unknown shader), `this server's character overlays are not drawn:`, `is not installed on this client`, `is not drawn:` (the file), and `the game's bindless table is full`. The `visuals.overlay` capability row carries the same reason.
