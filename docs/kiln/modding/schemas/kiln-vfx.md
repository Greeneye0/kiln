# Kiln VFX blocks: the "vfx" section of blocks/*.json

<!-- Generated from schema/kiln-vfx.schema.json by kiln_manage::lint::docs (cargo test -p kiln-manage --test lint with KILN_LINT_WRITE=1). Do not edit. -->

Effects written from nothing: particles, a light. The same shape as the C# records. No compiler, no game data.

## Top level

## block

One effect. It needs particles, a light, or both.

| Key | Type | Required | Notes |
|---|---|---|---|
| `cullDistance` | number or [positiveRange](#positiverange) |  | Metres. Beyond this nothing is simulated or drawn. A number is the far distance; [near, far] gives both. Default [50, 75]. |
| `gameSpriteModule` | boolean |  | A diagnostic: draw the particles with one of the game's own sprite modules, to tell a problem in the data from one in Kiln's module. It takes the first colour and size, the texture and the mesh; the rest is baked into that module. |
| `light` | [light](#light) |  |  |
| `particles` | array of [particle](#particle) |  | What spawns and how it looks. At most 32, or 31 with a light: each particle takes two entries and a light one, and an effect with more than 64 ends the game. Warns above 55 entries, the game's largest. The parameter data must fit in 64 KiB. max items 32 |
| `sound` | string |  | A sound's name. Not played yet: counted in the budget of 10 new sounds in VFX. min length 1 |
| `was` | string |  | The block's old name: the id stays the old one, so nothing that names this effect notices the rename. min length 1 |

## colour

Pattern `^#?([0-9a-fA-F]{3}\|[0-9a-fA-F]{6})$`.

Type: string

## curve

A number; {"linear": [start, end]}; a list of evenly spaced values; or {"keys": [[t, value], ...]}. Sampled to 8 values.

Type: number or array of number or object or object

## gradient

One colour; a list of evenly spaced colours; or {"keys": [[t, "#rrggbb"], ...]}.

Type: [colour](#colour) or array of [colour](#colour) or object

## keys

min items 1

Type: array of array

## light

One point light for the life of the effect.

| Key | Type | Required | Notes |
|---|---|---|---|
| `brightness` | number |  | Default 1. min 0 |
| `color` | [colour](#colour) |  | sRGB. Default white. |
| `fadeIn` | number |  | Seconds. min 0 |
| `fadeOut` | number |  | Seconds, at the end of the lifetime or after the effect stops. min 0 |
| `flicker` | number |  | Flicker depth. Warns above 1. min 0 |
| `fog` | number |  | 0 to 1: how much the light lights the game's volumetric fog. Default 1 (as every game light); 0: no glow in fog or mist. Surfaces are lit the same. Needs Kiln's fog patch, which is on by default. min 0 max 1 |
| `lifetime` | number |  | Seconds. Default 0: until the effect is stopped. min 0 |
| `offset` | [vec3](#vec3) |  | Metres, in the effect's space. |
| `radius` | number |  | Metres. Default 6. Above 64 is clamped. |

## material

A surface on the game's own shaders. Everything has a default: a material with no maps at all is a flat colour.

| Key | Type | Required | Notes |
|---|---|---|---|
| `albedo` | [materialPng](#materialpng) |  | Colour, sRGB. Its alpha is what a cutout cuts by. |
| `alphaTest` | boolean or number |  | Cut where the albedo's alpha is under this. true is 0.5. The game's shaders cut at 0.5, so another value rescales the alpha. |
| `anisotropy` | [unit](#unit) or [materialPng](#materialpng) or object |  | The shine along the strands, as on the game's hair: a strength (strands along the texture's V), a direction map, or both. A surface that has it can't glow. Default none. Since 0.2.0-dev.33.42. |
| `contactShadows` | boolean |  | Default true. |
| `dissolve` | boolean or object |  | The game can fade it in and out with an edge glow, as it does to creatures and placed objects. |
| `doubleSided` | boolean |  | Draw both faces, with the normal turned on the back. |
| `edits` | string |  | Add subsurface lighting to a game material by GUID. Keeps its textures and settings. Only subsurface and comment go with edits. |
| `emissive` | [materialPng](#materialpng) or [colour](#colour) or object |  | What glows: a PNG, a colour, or both with a strength. |
| `flipBackNormals` | boolean |  | With doubleSided: false leaves the normal on the back as it is, so that both faces are lit alike, as most of the game's hair does. Default true. Since 0.2.0-dev.33.42. |
| `frost` | boolean |  | Takes frost in the cold. Default true. |
| `gradient` | boolean |  | Takes the hair or beard colour of who wears it, on a hair, a beard or a part in a place with "gradient". The albedo's red, in linear light, is the place on that colour's gradient; green and blue do nothing. Elsewhere the albedo is drawn as painted. Default false. Since 0.2.0-dev.33.42. |
| `height` | [materialPng](#materialpng) |  | Linear, in R: where rain collects. Black gets wet first, white never. Default none. Since 0.2.0-dev.33.42. |
| `kind` | `"opaque"` \| `"metal"` \| `"cutout"` \| `"foliage"` \| `"cloth"` \| `"emissive"` \| `"dithered"` |  | What it is, and where every other field starts from. Default opaque. metal: metallic 1, roughness 0.35. cutout: holes where alpha is under 0.5. foliage: cutout, double sided, light comes through. cloth: double sided, rough. emissive: glows, strength 4. dithered: soft edges from a dither pattern. |
| `metallic` | [unit](#unit) |  | The value without a map, a factor with one. Default by kind, 0 for opaque. |
| `metallicRoughness` | [materialPng](#materialpng) |  | glTF's layout, linear: G roughness, B metallic. |
| `normal` | [materialPng](#materialpng) or object |  | A tangent-space normal map, green up as in glTF and Blender. |
| `occlusion` | [materialPng](#materialpng) |  | Linear, in R. |
| `params` | [materialPng](#materialpng) |  | The game's own layout, linear: R metallic, G roughness, B occlusion, A reflectance if reflectance says "params". |
| `reflectance` | number or `"params"` |  | Non-metal specular, a number (warns above 1). "params" reads it from the alpha of the params map. Default 0.503, what nearly all of the game's materials use. |
| `replaces` | string |  | The GUID of one of the game's materials: this block draws in its place on every model that uses it (items, props, creatures). Keep its kind: the models carry the original's cutout and double-sided flags. Client-side only; a mod that only replaces may be side client. It belongs to this mod: unloading the mod takes it off (the game draws its own again from the next start); with two mods replacing one material the first in the load order draws. |
| `roughness` | [unit](#unit) |  | The value without a map, a factor with one. Default by kind, 0.7 for opaque. |
| `shader` | string |  | Reserved for surface shaders, which aren't built yet: Kiln refuses a material that names one. min length 1 |
| `shadows` | boolean |  | Casts a shadow. Default true. |
| `snow` | boolean |  | Takes snow. Default true. |
| `subsurface` | [subsurface](#subsurface) |  |  |
| `tint` | [colour](#colour) |  | sRGB. Multiplies the albedo; without one it is the colour. Built into the texture: the game's block has no tint of its own. |
| `tintMask` | [materialPng](#materialpng) |  | Linear. R, G and B: where the colours 0, 1 and 2 of who wears it multiply the albedo (skin, eyebrow and eye colour on a body, the dye's or the item's three on armour). Grey everywhere is one mask, for colour 0. An empty channel costs no texture. May be smaller than the albedo. Since 0.2.0-dev.33.42. |
| `translucent` | number |  | How much light comes through from behind. Default 0, 1 for kind foliage. Warns above 1. min 0 |
| `uvScale` | number or array of number |  | Repeats of every map: a number, or [u, v]. Default 1. |
| `vertexAlpha` | boolean |  | Multiply the albedo's alpha by the model's vertex alpha: strands thin out where the model says. For a material that cuts by alpha. Default false. Since 0.2.0-dev.33.42. |
| `vertexColor` | boolean |  | Multiply the albedo by the model's vertex colour. |
| `was` | string |  | The block's old name: the id stays the old one, so a model that names it doesn't notice the rename. min length 1 |
| `wetness` | boolean |  | Darkens in the rain. Default true. |

## materialPng

Relative to your mod's folder. A power of two on both sides, 4 to 16384 (warns above 4096). Pattern `\.[pP][nN][gG]$`. A file that must exist.

Type: string

## materialSection

Surfaces for models, by name. Each becomes one material with an id from your mod id and its name. Name one in a model step of assets/cook.json.

Type: object

## name

The block's name. Ids come from your mod id and this: keep it. A rename says "was". Pattern `^[A-Za-z0-9_.-]+$`.

Type: string

## particle

A particle emitter. It needs a burst or a rate.

| Key | Type | Required | Notes |
|---|---|---|---|
| `acceleration` | [vec3](#vec3) |  | Metres per second squared in world space, added to gravity. |
| `align` | `"camera"` \| `"velocity"` \| `"ground"` \| `"across"` |  | velocity: a camera-facing quad turns to point the way it moves (sparks, rain, streaks). ground (since 0.2.0-dev.33.28): the quad lies flat, whatever the camera and the effect's tilt, its picture's top where the effect points. across (since 0.2.0-dev.33.28): the quad stands across alignAxis, or across the way the particle moves. ground and across take no mesh, faceCamera or spinAxis; spin turns them about their own direction. Default camera. |
| `alignAxis` | [vec3](#vec3) |  | With align across: the direction the quad stands across, in the effect's space. Without it: the way the particle moves, or the effect's forward while it doesn't move. Since 0.2.0-dev.33.28. |
| `alpha` | [unitCurve](#unitcurve) |  | 0 to 1 over the particle's life. Default 1. |
| `blend` | `"alpha"` \| `"additive"` |  | Default alpha. |
| `burst` | integer |  | Particles at the start, and at each loop. At most 64 spawn per tick, so a large burst takes a while. Warns above 65535; a burst ends at 1048576. min 0 |
| `color` | [gradient](#gradient) |  | sRGB over the particle's life. Default white. |
| `delay` | number |  | Seconds before the first spawn. min 0 |
| `depthFade` | number |  | Metres of soft fade against the scene. min 0 |
| `drag` | number |  | Per second: velocity *= exp(-drag * dt). min 0 |
| `duration` | number |  | Seconds of emission. Without it a rate runs until the effect is stopped; a burst alone needs none. min 0 |
| `emissive` | number |  | How much the colour follows the camera's exposure correction. min 0 max 1 |
| `faceCamera` | boolean |  | Turn the mesh to the camera. Default: true for quad, false for others. |
| `fallbackTexture` | [texture](#particle) |  | With model, a PNG on a camera-facing quad until this client has learned a rigid model and restarted. Defaults to the soft round glow. |
| `flipbook` | object |  | The texture is a grid of frames. |
| `gravity` | number |  | Metres per second squared on world y: negative falls. |
| `intensity` | number |  | Multiplies the colour, which may then exceed 1. Default 1. min 0 |
| `lifetime` | [positiveValue](#positivevalue) |  | Seconds a particle lives: a number or [min, max]. Default 1. |
| `lit` | boolean |  | Take ambient and sun light through the fog volume. Default false. |
| `loop` | boolean |  | Start again after the duration, which must be above 0. |
| `material` | [name](#name) |  | A material of this mod: its albedo as the texture, its tint in the colour, and lit, as far as the particle says nothing itself. A sprite draws with the game's transparent shaders, so the rest of a material doesn't apply. |
| `maxCount` | integer |  | Particles alive at once. Derived when left out (held to 4096 unless set explicitly). Explicit values above 4096 warn. 798914 is the end: more never fits the 64 MiB the game keeps for the particles of all effects, and far above that its size calculation wraps round. min 1 max 798914 |
| `mesh` | `"quad"` \| `"quad-xz"` |  | quad faces the camera; quad-xz lies flat. Default quad. |
| `model` | string |  | Draw a game model instead of a quad: Kiln.GameModelRef's key, an item (item:0x1234abcd, the model the game draws for it) or a template by name (prop:Prop_Lantern_01). The game's own materials draw it, so texture, sampler, flipbook, mesh, material, shader, blend, lit, faceCamera, align, stretch, depthFade and emissive are refused with it. Rigid models only. Your mod's own template or item with a model your mod ships draws it from the first start (0.2.0-dev.33.35). Kiln learns any other model while a world runs: one it has not seen yet draws from the next start. |
| `orbit` | object |  | With model: the model circles where the particle is, without turning. The circle starts at the effect's +x made perpendicular to the axis (+z when the axis is x). |
| `rate` | number |  | Particles per second. At most 64 spawn per tick, about 3840 a second: more warns. min 0 |
| `roll` | [value](#value) |  | Degrees at spawn: a number or [min, max]. |
| `sampler` | `"wrap"` \| `"mirror"` \| `"clamp"` \| `"clampToZero"` |  | How the texture repeats. Default wrap. |
| `shader` | string or object |  | Advanced: this mod's own particle hooks, a hook module (.spv) built with kiln-vfxcook shader build and linked into Kiln's sprite at start (docs/kiln/modding/shaders.md). If it can't be used, Kiln's own sprite draws the particle. |
| `shape` | `"point"` or object or object or object or object or object or object or object |  | Where particles start, in the effect's space (its scale and rotation apply). Sizes in metres. Default: the effect's position. |
| `size` | [curve](#curve) |  | Metres over the particle's life. Default 0.25. Above 64 is clamped. |
| `spawnRadius` | number |  | Metres: start inside a sphere this big. Default 0, at the effect's position. The same as shape {"sphere": r}: say one or the other. min 0 |
| `speed` | [value](#value) |  | Metres per second at spawn: a number or [min, max]. Default 1. |
| `spin` | [value](#value) |  | Degrees per second: a number or [min, max]. |
| `spinAxis` | [vec3](#vec3) |  | The axis spin and roll turn the particle about, in the effect's space (right-hand rule: a positive angle about [0, 1, 0] turns +x towards -z). With model: default [0, 1, 0]. Since 0.2.0-dev.33.28 also for a quad that doesn't face the camera (mesh quad-xz, or faceCamera false): [0, 1, 0] turns a circle on the ground like a wheel; without it such a quad turns about its own z, as before. A camera-facing quad refuses it. |
| `spread` | `"up"` \| `"sphere"` \| `"outward"` or object |  | Direction at spawn, around the effect's up. outward: away from the centre of the shape. Default up. |
| `stretch` | number |  | With align velocity: extra length in metres per metre per second of speed. Warns above 100. min 0 |
| `texture` | [png](#png) or object |  | A PNG in your mod, power of two on both sides, 4 to 16384 (warns above 2048). Without one (and without a material, flipbook, shader or mesh) the particle is the game's soft round glow (since 0.2.0-dev.32.37; before, a white square). |

## png

Relative to your mod's folder. Pattern `\.[pP][nN][gG]$`. A file that must exist.

Type: string

## positiveRange

min items 2 max items 2

Type: array of number

## positiveValue

Type: number or [positiveRange](#positiverange)

## section

Effects by name. Each becomes one VFX with an id from your mod id and its name.

Type: object

## subsurface

Light under the skin. True uses the defaults, false leaves the game's light.

Type: boolean or object

## unit

min 0 max 1

Type: number

## unitCurve

A curve from 0 to 1.

Type: number or array of number or object or object

## value

Type: number or array of number

## vec3

min items 3 max items 3

Type: array of number

