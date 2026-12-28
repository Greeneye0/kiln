# Materials

## Folder and package installs

Material JSON and its PNG texture paths are relative to the mod root in both folder and `.kiln` installs. Kiln gives native material readers a read-only content cache, so texture paths do not point inside a zip.

For your own file reads, use [`Context.Files`](mod-files.md) (`Open`, `ReadAllBytes`, `Exists`, `Enumerate`). Use `Context.DataDirectory` (`kiln/data/<id>/`) for writable state; settings stay under `kiln/config/`. Kiln’s `.kiln-content/<sha256>/` subtree is host-owned and replaced on package updates, not a place for mod writes.

A material is a surface for a model: its colour, how metal and rough it is, what glows. You write one from PNGs and numbers, in `blocks/*.json` or C#. There is no game material to start from, no GUID to type and no compiler to install. It draws with the game's own shaders.

**Status:** the bytes pass every check below, and the game's own G-buffer shader reads them correctly on real GPUs, offscreen. Seen in the game with 0.2.0-dev.33.39, single player: a prop with a cooked model and a material from `blocks/materials.json` shows its own PNG. The other kinds, the glow and joined players have not been seen in the game yet.

```jsonc
{ "format": 1,
  "materials": {
    "frost_steel": {
      "kind": "metal",
      "albedo": "textures/steel.png",
      "normal": "textures/steel_n.png",
      "metallicRoughness": "textures/steel_mr.png",
      "tint": "#dff2ff",
      "emissive": { "map": "textures/runes.png", "color": "#7fd4ff", "strength": 8 }
    } } }
```
```csharp
var steel = Blocks.Define("frost_steel", new MaterialBlock
{
    Kind = MaterialKind.Metal,
    Albedo = "textures/steel.png",
    Normal = "textures/steel_n.png",
    MetallicRoughness = "textures/steel_mr.png",
    Tint = "#dff2ff",
    Emissive = new EmissiveBlock { Map = "textures/runes.png", Color = "#7fd4ff", Strength = 8 },
});
```

**Use the data file for anything a model names.** The game lists the textures of every material once at start, before mod code runs. So a block in `blocks/*.json` is there at once, and one from C# is kept and is there from the next start: `handle.Status` says which, and a toast tells you. A mod built with Kiln.Sdk has its C# materials at the first start too: the build bakes them into `blocks/generated/<mod>.json` ([baked.md](baked.md)). Until then a model that names it doesn't draw.

A mod with a material needs `"clients": "mod"`: every player has to have the textures. `kiln lint` says so (KL211).

**Which PNGs the build packs.** Every PNG a material names, in `blocks/*.json` or in C# that the build bakes, whatever folder of the mod it lies in
(since 0.2.0-dev.33.40), and all PNGs under `textures/`. Before, only the folders of `KilnModFolders` were packed, and `textures/` is not one of
them: with an older SDK add `<None Update="textures/**" CopyToOutputDirectory="PreserveNewest" />` to the project. A name with no file behind it
is warning `KILN049` of the build (the game refuses that one material), and `kiln lint` says it too (`KL501`). The whole list: [packages.md](packages.md#which-files-are-packed).

## Kinds
A kind says what the surface is, and where the other fields start from. A field you write always wins.

| `kind` | What | Starts with | The game's pipelines |
|---|---|---|---|
| `opaque` (default) | Solid | roughness 0.7, metallic 0 | `Model_{Visibility,GBuffer,Shadow}` |
| `metal` | Solid metal | metallic 1, roughness 0.35 | the same |
| `cutout` | Holes where the albedo's alpha is under 0.5: chain mail, lace | `alphaTest` | `_Discard` for visibility and shadows |
| `foliage` | Leaves: a cutout seen from both sides, light comes through | `alphaTest`, `doubleSided`, `translucent` 1, roughness 0.8 | `_Discard_DoubleSided` |
| `cloth` | Thin and rough, seen from both sides | `doubleSided`, roughness 0.85 | `_DoubleSided` |
| `emissive` | Glows: with its own `emissive`, or else with its surface | emissive strength 4 | as opaque |
| `dithered` | Soft edges from a dither pattern: hair, fur, thin things | hashed alpha test | `_HashedAlpha` |

`transparent` isn't a kind yet: the game has no way to draw a transparent model from a material's data alone. It comes with surface shaders. Until then `dithered` is the nearest thing.

## Fields
| Field | Value | Default |
|---|---|---|
| `albedo` | PNG, sRGB. Its alpha is what a cutout cuts by | white |
| `tint` | `#rrggbb`. Multiplies the albedo, built into the texture; without one it is the colour | white |
| `tintMask` | PNG, linear: R, G and B say where the wearer's colours 0, 1 and 2 multiply the albedo. See [Skin and dyes](#skin-and-dyes). Since 0.2.0-dev.33.42 | none |
| `gradient` | Takes the wearer's hair or beard colour. See [Hair](#hair). Since 0.2.0-dev.33.42 | false |
| `anisotropy` | The shine along the strands: 0 to 1, a direction PNG, or `{"map", "strength", "rotation"}`. See [Hair](#hair). Since 0.2.0-dev.33.42 | none |
| `height` | PNG, linear, in R: where rain collects. Black gets wet first, white never. Since 0.2.0-dev.33.42 | none |
| `normal` | PNG, tangent space, green up as in glTF and Blender; or `{"map", "strength", "yDown"}`, `yDown` for DirectX maps | flat |
| `metallicRoughness` | PNG in glTF's layout: G roughness, B metallic | |
| `occlusion` | PNG, in R | none |
| `params` | PNG in the game's layout: R metallic, G roughness, B occlusion. Instead of the two above | |
| `roughness`, `metallic` | 0 to 1. The value without a map, a factor with one | by kind |
| `reflectance` | Non-metal specular (warns above 1); or `"params"`, read from the alpha of `params` | 0.503 |
| `emissive` | PNG, `#rrggbb`, or `{"map", "color", "strength", "exposure"}`. `exposure` (warns outside 0 to 1) is how much it follows the camera | none; 0.75 |
| `alphaTest` | `true` or the alpha to cut under. The game's shaders cut at 0.5, so another value rescales the albedo's alpha | by kind |
| `doubleSided` | Draw both faces, turning the normal on the back | by kind |
| `flipBackNormals` | With `doubleSided`: `false` leaves the normal on the back as it is, so both faces are lit alike. Since 0.2.0-dev.33.42 | true |
| `shadows`, `contactShadows` | Default true | true |
| `frost`, `snow`, `wetness` | Whether the weather shows on it | true |
| `vertexColor` | Multiply the albedo by the model's vertex colour | false |
| `vertexAlpha` | Multiply the albedo's alpha by the model's vertex alpha. For a material that cuts by alpha. Since 0.2.0-dev.33.42 | false |
| `translucent` | Light through from behind (warns above 1) | by kind |
| `dissolve` | `true` or `{"color", "width", "noiseTiling", "noiseBlend"}`: the game can fade it in and out with an edge glow | off |
| `uvScale` | Repeats of every map: a number or `[u, v]`. Textures always wrap | 1 |
| `shader` | Reserved for surface shaders. Naming one is an error for now | |
| `was` | The old name after a rename: the id stays | |
| [`subsurface`](#light-under-the-skin) | `true` for skin, `false` or an object | off |
| [`edits`](#change-one-of-the-games-own-materials) | GUID of a game material to give `subsurface` | |

PNGs are relative to your mod's folder, a power of two on both sides, 4 to 16384 (sizes above 4096 warn because of memory and cook time). What's missing is a small constant texture Kiln makes, shared by every material that needs the same one. Textures are compressed the first time and cached in `kiln/data/vfx/cache`: BC7 for colour, BC5 for normals, BC4 for tint masks, height and the subsurface map, BC7 for the direction of the shine, BC1 for the rest. Since 0.2.0-dev.27 `kiln/data/vfx/cache/index.json` also remembers which cached textures each material was made of: a later start whose material definition and PNGs are byte for byte the same takes them from the cache without decoding a PNG (kiln.log: "vfx: N material(s) taken as the last start built them, M built from their textures"). A changed PNG or definition, or a cache entry that is gone, builds that material again; so does a material no start has used for eight starts. Since 0.2.0-dev.33.31 a Kiln or game update alone builds nothing again: only a Kiln that makes textures differently starts over, and the index of 0.2.0-dev.27 to 33.30 is taken over. What has to be built is built on all processor cores but two (at least four where there are four), and `kiln.log` says how far it is about every five seconds ("vfx: materials 80 of 200"). Deleting the folder is always safe: the next start builds everything. The index is only a hint, checked against this start's files; the cache folder itself, like the cooked files, is trusted as part of the player's own data and is no barrier against code running under the player's account.

A mistake names the block and the field: `frost-fx: blocks/m.json: materials.steel.roughness: 2 is more than 1`. A wrong block registers nothing, and the file's other blocks still load. Schema: `schema/kiln-vfx.schema.json`.

## Skin and dyes
Since 0.2.0-dev.33.42. With `tintMask` a material of your own takes the colours of who wears it: a mod's own body gets the player's skin, eyebrow and eye colour, and armour gets dyes. Tested on the built files and the shader's formula; not yet seen in the game.

```jsonc
{ "format": 1,
  "materials": {
    "skin": { "albedo": "textures/skin.png", "normal": "textures/skin_n.png", "roughness": 0.6, "tintMask": "textures/skin_mask.png" },
    "coat-cloth": { "kind": "cloth", "albedo": "textures/coat.png", "tintMask": "textures/coat_mask.png" } },
  "bodyParts": {
    "chest": { "name": "Chest", "part": "chest", "look": { "model": "models/chest.glb", "materials": { "*": "skin" } } } },
  "cosmetics": {
    "coat": { "name": "Coat", "slot": "upperBody", "dyes": true, "look": { "model": "models/coat.glb", "materials": { "*": "coat-cloth" } } } } }
```
```csharp
Blocks.Define("coat-cloth", new MaterialBlock { Kind = MaterialKind.Cloth, Albedo = "textures/coat.png", TintMask = "textures/coat_mask.png" });
Blocks.Define("coat", new CosmeticBlock
{
    Name = "Coat", Slot = CosmeticSlot.UpperBody, Dyes = true,
    Look = new WornLook { Model = "models/coat.glb", Materials = { ["*"] = "coat-cloth" } },
});
```

The PNG has the same UVs as the albedo. White takes the colour fully, black not at all, and grey in between:

| Channel | A body or a [part in a place of your own](cosmetics.md#parts-in-places-of-your-own-since-020-dev3334) | Armour and vanity |
|---|---|---|
| R: colour 0 | Skin | The dye's or the item's first colour, usually the main cloth |
| G: colour 1 | Eyebrows. On a face: G where the brows are, R everywhere else | The second colour |
| B: colour 2 | Iris of the eye | The third colour |

- **Paint the albedo pale and almost grey where the mask is white.** The colour multiplies it, so it can only get darker. Keep the shading and the pores, and leave the skin's own colour out. An albedo of `#ece4e0` under the skin colour (178, 140, 120) becomes `#c9aea0`. An albedo that is brown already comes out too dark on every player.
- **Leave black what keeps its own colour:** lips, nails, scars, buckles.
- **Don't let two channels overlap at full strength.** The game adds them up, so the place gets brighter than either colour. For a soft edge let one fade out as the other fades in.
- **A PNG that is grey in every pixel is one mask, for colour 0.** Three equal channels would give up to three times the colour.
- **What is see-through counts as black.** A PNG with nothing painted warns, and the material takes no colour.
- **Each painted channel is one streamed texture** ([limits](#limits)), an empty one costs nothing. The mask can be smaller than the albedo, as some of the game's own are. Keep it large where an edge has to be sharp, around brows and eyes.
- `tint` is something else: one fixed colour, built into the albedo.
- **What else sets the colours works too:** `PartColors` on a part and a mod's [colour blocks](../services/appearance.md#mod-looks). A vanity piece needs `"dyes": true`.
- **The mod needs Kiln 0.2.0-dev.33.42**: put `"kiln": ">=0.2.0-dev.33.42"` in the manifest's `dependencies`. An older Kiln doesn't know the field and refuses the material.

## Hair
Since 0.2.0-dev.33.42. A mod's own hair or beard can take the hair colour its player chose, on strands you painted, and shine along those strands as the game's hair does. Tested on the built files and with the game's own shader on a graphics card; not yet seen in the game.

```jsonc
{ "format": 1,
  "materials": {
    "strands": { "kind": "dithered", "albedo": "textures/strands.png", "normal": "textures/strands_n.png", "roughness": 0.45,
                 "gradient": true, "anisotropy": { "map": "textures/strands_d.png", "strength": 0.5 },
                 "doubleSided": true, "flipBackNormals": false } },
  "hair": {
    "long-braid": { "name": "Long Braid", "look": { "model": "models/braid.glb", "materials": { "*": "strands" } } } } }
```
```csharp
Blocks.Define("strands", new MaterialBlock
{
    Kind = MaterialKind.Dithered, Albedo = "textures/strands.png", Normal = "textures/strands_n.png", Roughness = 0.45f,
    Gradient = true, Anisotropy = new() { Map = "textures/strands_d.png", Strength = 0.5f },
    DoubleSided = true, FlipBackNormals = false,
});
Blocks.Define("long-braid", new HairBlock { Name = "Long Braid", Look = new WornLook { Model = "models/braid.glb", Materials = { ["*"] = "strands" } } });
```

**The colour.** Every hair colour of the game is a gradient, from the shade at the roots to the shade at the tips. With `gradient` the albedo no longer says a colour, it says a place on that gradient:

- **Only red counts, in linear light.** Green and blue do nothing, so paint in grey:

| Grey in the PNG | 0 | 64 | 128 | 188 | 225 | 255 |
|---|---|---|---|---|---|---|
| Place on the gradient | 0 (its start) | 0.05 | 0.22 | 0.50 | 0.75 | 1 (its end) |

- **Paint most strands between 180 and 250,** as the game's own are, some lighter and some darker. A sheet around 128 takes nearly all its colour from the first quarter.
- **Alpha is the shape of the strands,** as on any `dithered` or `cutout` material.
- **Leave `tint`, `tintMask` and `vertexColor` out.** They multiply the albedo first and only then does its red pick the place, so they move it towards the start and their own hue is lost. A `tintMask` beside `gradient` warns.

**Who gets the colour:**

| Where the material is | What it takes |
|---|---|
| A `hair` or `beards` block, or a body part in the hair or beard slot | The hair or beard colour the player chose. A free colour or another mod's is drawn with the closest of the game's gradients, as on the game's hair |
| A [part in a place of your own](cosmetics.md#parts-in-places-of-your-own-since-020-dev3334) | The one its `"gradient": "hair"` or `"beard"` names. Without it none, with a warning |
| The barber and the character creator | The same for the game's own colours. A free colour doesn't show there, on the game's hair either |
| Armour, a vanity piece, any other body part, an item, a prop | None: the albedo is drawn as painted, so mostly grey. A look that is worn there warns |

**The shine.** On `anisotropy` the light of the sun and of lamps is drawn out across the strands into a band, instead of a round spot:

- **A number is enough** when the strands run along the texture's V, up and down the picture. The game's hair has 0.29 to 1, its furs 0.05 to 0.5.
- **A map** is for strands that bend or cross in the picture. It means what glTF's `KHR_materials_anisotropy` says: R and G are the direction the shine stretches in, which is **across** the strands, and B is how strong it is there. (255, 128, 255) is a strand along V, (128, 255, 255) one along U.
- **A map of the strands themselves** (a flow or direction map from a hair tool) holds the direction along them: give `"rotation": 90`. A map with the opposite sign means the same.
- **Such a surface can't glow.** The game keeps the direction where the glow would stand, so `emissive` on it does nothing and warns.

The other fields the game's hair uses: `flipBackNormals: false` lights both sides of a strip alike, `vertexAlpha` thins out roots and tips by the model's vertex alpha, `height` says where rain wets it first, and `occlusion` or `params` darken the depth between the strands.

- `gradient` costs nothing. `anisotropy` is one more streamed texture, the same one for every material without a map of its own, and `height` one more ([limits](#limits)).
- **The mod needs Kiln 0.2.0-dev.33.42**: put `"kiln": ">=0.2.0-dev.33.42"` in the manifest's `dependencies`. An older Kiln doesn't know the fields and refuses the material.
- A glTF's own material brings none of this along: write a block and name it in `materials`.

## Light under the skin

On skin, wax or other soft surfaces, sunlight should spread a little across the edge of a shadow while highlights stay sharp.
On thin parts such as ears, light from behind should show through.

Since 0.2.0-dev.33.42. **Not yet seen in a real game.** Older versions of Kiln refuse a block with a field they don't
know. For either `subsurface` or `edits`, put `"kiln": ">=0.2.0-dev.33.42"` in the manifest's `dependencies`.

Start with `"subsurface": true` for skin. To control where light comes through, give it a thickness map.

```json
{
  "format": 1,
  "materials": {
    "skin": {
      "albedo": "textures/skin.png",
      "subsurface": {
        "color": "#ff6e40",
        "radius": 6,
        "strength": 1,
        "thickness": "textures/skin_t.png",
        "mask": "textures/skin_m.png"
      }
    }
  }
}
```

| Field | What to write | Default |
|---|---|---|
| `color` | `#rrggbb`. How far each colour travels as a fraction of the radius. Kiln reads the numbers directly, without gamma correction. All three may be below `ff`. | `#ff6e40` |
| `radius` | Distance in millimetres, 0.5 to 64 | 6 |
| `strength` | How much of the light spreads, 0 to 1 | 1 |
| `thickness` | PNG, red channel. White is thick, black lets light through, as in glTF. | Thick everywhere unless `translucent` says otherwise |
| `mask` | PNG, red channel. White gives the full effect, grey reduces it, black keeps the game's light. Use full white where light should come through. | White everywhere |
| `comment` | A note to yourself | Empty |

How to paint `thickness`: black is half a radius thick or less, white is six radii or more, and the greys between
are even steps. For skin with a radius of 6 mm:

| The part is | Grey (0 to 255) | Light that comes through |
|---|---|---|
| 3 mm or thinner, the rim of an ear | 0 | most |
| 10 mm, the side of a nose or a finger | 54 | a little under half of that |
| 20 mm | 131 | about an eighth |
| 36 mm or thicker, a skull, an arm, a body | 255 | none |

For another radius: grey = 255 × (thickness / radius − 0.5) / 5.5. The light starts at nothing next to white, so a
white that becomes 254 in the compressed texture doesn't show. Paint soft steps on purpose, and keep everything white
that has bone behind it.

The default `color` was chosen on light skin. The light is multiplied by the albedo, so dark skin shows less of it.
Check both the darkest and lightest skin colours in the character creator.

Omit `subsurface` or set it to `false` to keep the game's light. Zero radius, zero strength or black also turn it off,
with a warning. Kiln warns and uses the nearest end of the range for other numbers outside it. The material stores
32 levels for each number, so a very small strength can round to zero.

On a new material, `translucent` sets how thin the whole surface is. A thickness map takes its place, with a warning
if you wrote both. The two PNGs share one BC4 texture at the larger width and height. Identical textures count once.
Without either PNG there is no extra texture. Kiln takes thickness only where the mask is white. Texture
filtering blends nearby values, so light can still come through at a mask edge. Check the edge from a distance too.

The effect covers characters, items and props drawn by the game's four supported model shaders. Terrain, walls,
particles, glowing pixels, brushed metal and surfaces using the game's old translucency keep their usual light.
So does hair with [`anisotropy`](#hair): a material that has both warns.
Torches and lamps soften the turn from light to dark as a surface curves away from them. Only sunlight spreads
across the edge of a cast shadow. Ambient light stays the same.

**Light under the skin** is on by default. Players can turn it off in settings or set `"ui": {"subsurface": false}`
in `kiln.json`. `KILN_SUBSURFACE=0` or `1` takes precedence. Changes take effect at the next start. The capability
`vfx.subsurface` says whether the lighting shader is active. Check `Capabilities.Why("vfx.subsurface")` and
`kiln.log` if it isn't. Without a mod asking for the effect Kiln leaves the shaders alone for this feature.

## Change one of the game's own materials

Use `edits` to keep a game material and add light under the skin wherever that material is used. For example,
`char_player_female_face_01_tint` covers the skin of one head. Eyes and lashes have separate materials.

```json
{
  "format": 1,
  "materials": {
    "face_light": {
      "edits": "d1555d61-2ed6-41cb-a540-6311cc651983",
      "subsurface": true
    }
  }
}
```

```csharp
Blocks.Define("face_light", new MaterialBlock
{
    Edits = "d1555d61-2ed6-41cb-a540-6311cc651983",
    Subsurface = new SubsurfaceBlock { Color = "#ff6e40", Radius = 6, Strength = 1 },
});
```

Only `subsurface` and an optional `comment` go with `edits`. The original textures and settings stay in place,
except that a mask or thickness map replaces the game's translucency map and strength for the whole material.
A black mask or the player's switch turns off the effect without restoring the old translucency. Omit both PNGs
to keep it. To change the surface itself, use [`replaces`](#in-place-of-one-of-the-games-materials).
Both use the game's GUID and take no new material slot.
The [same ownership rules](#it-belongs-to-your-mod) apply to either kind of change. The first mod in load order
wins and the next stands by. Restart to see the change on a model the game already loaded.

`kiln-vfxcook check` checks the fields and PNGs. At startup Kiln reads the material the asset service has for that
GUID, before applying any material blocks for it. This can include a whole replacement already supplied through
`assets.json`. If Kiln can't read it, the shader isn't PBR or the layout can't carry the edit safely, Kiln leaves the edit out and says why
in `kiln.log`. When a material has parts that keep the game's light, Kiln warns and the other parts can still use it.

## On a model
In a model step of `assets/cook.json`, `material` and `materialMap` take a block's name as well as a game material ([models.md](models.md)):
```json
{ "op": "model", "gltf": "src/frost_sword.gltf", "guid": "<a fixed GUID>", "mode": "new", "name": "frost_sword", "stem": "frost_sword",
  "materialMap": { "blade": "frost_steel", "grip": "frost_grip" } }
```
Rigid and skinned models work the same way. The model needs no `base`. The step reads the block for its flags, so changing the block's `kind` means cooking again; `modelcook.py recipe --check` notices.

### From a glTF's own materials
`"materials": "gltf"` makes a block of every glTF material the step doesn't otherwise map:
```json
{ "op": "model", "gltf": "src/ember_sword.gltf", "guid": "<a fixed GUID>", "mode": "new", "stem": "ember_sword", "materials": "gltf" }
```
It writes `blocks/<stem>.materials.json`, with blocks named `<stem>.<glTF material>`, and any PNGs embedded in the glTF to `<out>/materials/<stem>/`. A PNG beside the glTF stays where it is, and has to be inside the mod. Copy a block into your own file and name it in `materialMap` when you want to change it.

That blocks file is the one thing a model's cook writes outside `assets/cooked`. It is made from your glTF alone (no game data), so it is the same bytes on a server and in every player's game, and a cook only writes it when it differs. Ship it with the mod (cook before you pack): then a cook changes nothing of your mod on any machine ([models.md](models.md), "What a cook writes").

| glTF | Block |
|---|---|
| `baseColorTexture`, `baseColorFactor` | `albedo`, `tint` |
| `metallicRoughnessTexture`, `metallicFactor`, `roughnessFactor` | `metallicRoughness`, `metallic`, `roughness` |
| `normalTexture`, its `scale` | `normal`, `strength` |
| `occlusionTexture` | `occlusion`. Its `strength` isn't kept: a warning |
| `emissiveTexture`, `emissiveFactor`, `KHR_materials_emissive_strength` | `emissive` |
| `alphaMode` `MASK`, `alphaCutoff` | `kind: cutout`, `alphaTest` |
| `alphaMode` `BLEND` | `kind: dithered`, with a warning |
| `doubleSided` | `doubleSided` |
| `KHR_texture_transform` scale | `uvScale`. An offset or rotation is dropped, with a warning |
| `COLOR_0` that isn't all white | `vertexColor` |

The cook refuses by name what can't work: an image that isn't a PNG, a size that isn't a power of two, a second UV set. A sampler that doesn't repeat, and `KHR_materials_unlit`, warn.

## On a particle
A sprite draws with the game's transparent shaders, not a surface's, so a particle takes what fits: `"material": "frost_steel"` gives it the albedo as its texture, the tint in its colour, and `lit`. What the particle says itself wins. It names a material of its own mod.

## In place of one of the game's materials
`"replaces": "<GUID>"` draws the block wherever the game draws that material: every item, prop or creature model that uses it, with no model
cooked. The block gets the game material's id, so it takes no new material slot (its textures still count).
```jsonc
"materials": { "workbench_frost": { "replaces": "39745562-5d58-4749-bc64-582e5630324a", "kind": "opaque",
                                    "albedo": "textures/steel.png", "tint": "#bfe0ff", "normal": "textures/steel_n.png" } }
```
- Find a GUID with `kfc.py decode <model GUID> keen::RenderModel` (its `materials[].material`) or `kfc.py list --type keen::RenderMaterialResource`;
  the material's `debugName` says what it is (`npc_props_workbench00` above).
- **Keep the original's kind.** Models carry their materials' cutout, double-sided and shadow flags, so a replacement that changes them is drawn
  by the wrong shader variant: never fatal, but holes may fill or the back faces vanish.
- **Without a `tintMask` the colours end there.** If the original takes dyes or a skin colour, your material needs a [`tintMask`](#skin-and-dyes) to take them too (since 0.2.0-dev.33.42). With one, the colours stay as they are chosen. In place of a hair or beard material it needs [`gradient`](#hair).
- It is a client-side look: a mod that only replaces materials may be `"side": "client"`.
- `"was"` has no meaning on a replacement (its id is the game's), and one mod can replace a material once.

### It belongs to your mod
The replacement is built at start, like every material, and kiln.assets serves it as an override owned by **your mod** (an owner named
`vfx-reskin:<mod>`), never by kiln.vfx. When Kiln.Blocks compiles the block as your mod loads, kiln.vfx ties the override to your mod's own
lifetime:

| What happens | What Kiln does | In kiln.log |
|---|---|---|
| The game starts | Serves the override | `vfx: <mod>: material <name> draws in place of the game material <GUID>` |
| Your mod unloads (`kiln mods unload`, a failed reload, a dependency unloading) | Takes the override off within a second. If another mod replaces the same material, the next one in the load order is served | `vfx: <mod>: material <name> no longer replaces <GUID> (the mod unloaded): the game draws its own material again from the next start` |
| Your mod loads again | Serves it again (the first in the load order wins back its place) | `vfx: <mod>: material <name> replaces <GUID> again (the mod loaded again)` |
| Two mods replace one material | The first in the load order draws; the second stands by and draws if the first unloads | `vfx: <second>: material <name>: another mod earlier in the load order replaces <GUID> already: that one draws (this one stands by, ...)` |
| A mod replaces the same material whole in its `assets.json` or with `Assets.Override` | Kiln serves one of the two, by the rule for two mods' copies: a mod built for the Gate over one that is not, else the later one (before 0.2.0-dev.33.33 the reskin always lost to a mod built for the Gate) | `assets: two mods replace the whole resource ...` |
| The GUID is not a material of this game | Refused against the original game material keys; mod-defined targets are also refused | `materials.<name>.replaces: not a material of this game build (mod-defined materials cannot be replaced)` |

**What only changes at the next start.** The game reads every material once, when it starts, and keeps it. Taking the override off means
kiln.assets no longer serves it, so the next start (with your mod disabled) draws the game's own material; models already on screen keep the
replaced look until then. Kiln does not change any of the game's material state at run time, so there is nothing else to restore. A replacement
that is new or changed since the start (from code, or an edited file) is kept for the next start, like any new material.

Once Kiln.Blocks' data pass is running, data-only mods and mods that fail before their blocks compile are released explicitly when their state becomes unloaded, disabled, failed or skipped. Pending mods keep their boot replacements while waiting to load. Reload clears the old data cache and recompiles once; a revoked code owner is not reused by that data pass.

The data pass currently starts only when some loaded mod has a `blocks/` folder (or code calls `Blocks.Define`). If no mod starts it, a boot replacement from a mod that fails before attaching its owner has no unload watcher and stays served until restart. This startup limitation remains; the normal attached-owner watcher is independent of the data pass.

## Limits
| What | Room | Over it |
|---|---|---|
| Materials | 4,096 alive at once, and the game has 3,403: 693 for all mods | Warns; a model whose material gets no slot doesn't draw, whichever mod it is from |
| Streamed textures | 16,384 slots, and the game uses 13,930: 2,453 for all mods. A texture shared by materials counts once. A material has three, one more each with an emissive map, with `height`, with `anisotropy` and with a PNG in `subsurface`, and one more for each painted channel of its `tintMask` | The whole mod is refused, by name |

In the log: `vfx: built 4 Kiln material(s): materials 3403+4 of 4096, streamed textures 13930+12 of 16383`, and `vfx: <mod>: over the game's limits, ...` for a refusal. Without the refusal the textures would stop the game at boot. A game update that changes a material's layout turns new materials off with a line naming the type, and models that name one don't draw until Kiln is updated.

**Walls, floors and terrain aren't materials like these.** They are slots in tables of their own, drawn by other shaders (`docs/re/building.md`). A `MaterialBlock` draws on models: items, props, creatures.

## Not yet
- Two blended layers and overlay normals. The writer carries them, since the game's own materials use them; a block can't say them yet.
- Surface shaders. `shader` is the place for them. Transparent ones come next, then opaque.
- A particle that draws a model with a material needs a particle module of its own.

The sample is `mods/samples/MaterialSample`. Format research: `docs/re/vfx.md` section 5.
