# Creature pictures for EMF mods

Kiln prepares EMF's `portraits` manifest entries when the enabled mods load. Its separate GPL `kiln-eml`
component reads the player's game archives and draws PNG frames with a CPU renderer. It needs no game window or
GPU. The early startup asset writer has already finished, so installed creature packs are included. This step
reads game data; it writes only `emf/cache/portraits`.

```json
"portraits": [
  {"key": "my_mod.wolf", "template": "478381c5-585f-4264-b373-dbb1ea596eca", "frames": 24, "size": 192}
]
```

Use `emf.image("portrait:my_mod.wolf")` in Lua, or `image_load("portrait:my_mod.wolf")` in C. A window picture row
with `fps` turns through the frames. A `model` GUID can replace `template`. Frame counts are 1–64; sizes are 8–512.
Keys follow EMF's existing image key rules. The active profile and drop-in policy select the mods; switched-off or
rejected mods do not request pictures. A dedicated server prepares no pictures.
When ShroudForge starts through its own external bootstrap, automatic generation is skipped because that writer's
completion is outside Kiln's ready ordering. Existing cached pictures remain usable. Kiln-hosted ShroudForge and
kiln-eml finish their asset preparation before portrait generation.

Only missing or changed pictures are redrawn. An index records their model, texture and record inputs. When the
manifests, game files and renderer are unchanged and every picture is still in the cache, Kiln does not call the
renderer at all. Otherwise only the pictures that are missing or changed go to the renderer, on its own thread, so the
game's start does not wait for it: in requests of at most 32 pictures and 32 Mi output pixels each, one after another
in the same start (a mod with 59 pictures has them all after its first start). A mod that calls
`image_load("portrait:<key>")` while its DLL loads waits until the request with that picture is done (at most 120 s
for all the requests of a start together). Any other thread (a tick, a window callback) gets a handle at once while that picture is being drawn. The
handle draws nothing until the drawing finishes, then shows the picture; no retry is needed. If the picture cannot be
loaded after drawing, the log says so once and the handle stays empty. Handles fill in as each request finishes.
The pictures of every EMF mod share EMF's 64 MB of pixels (18 portraits of 24 frames at 192 x 192) and `kiln.ui`'s 960
pictures. A picture that does not fit lets go of the pictures used longest ago instead of being refused (kiln#498): never
one drawn in the last 2 seconds or 30 frames, nor one on a map marker or canvas. A picture that was let go keeps its handle,
draws nothing for a moment and loads again when it is drawn, so a mod with 59 portraits can show them a window at a time. A failed picture is remembered until the manifest, game archive or renderer changes. A full cache (over
128 folders or 512 MiB) or an entry the renderer refuses is remembered while the folders in `emf/cache/portraits`
stay as they are: the log says so once, with how many pictures that start leaves undrawn; delete unused folders there
and the next start draws again. Cache contention (another generator holds the cache) and an I/O error on the cache (a
file in use, a drive briefly gone) are retried at the next start. Either way the rest of that start's requests is not
sent, and what the requests before it drew is kept: the next start asks only for what is still missing. Old cached pictures remain usable when the renderer is unavailable. There are at most 128 pictures per
start, from 4096 entries in 128 `mod.json` files (8 MiB in all), with 128 cached portrait folders and a 512 MiB
generation budget; the log says how many entries a limit leaves out. Symlinks and reparse points in cache paths are refused; whole-folder replacement
keeps the previous drawing when a write fails.

The renderer comes from [EMF 0.6.0](https://github.com/matenm/emf-enshrouded/tree/v0.6.0/src/content/src/portraits).
It stays in `gpl/kiln-eml`; its copyright, license and source pin are in that component's notice. Mod packages and
Kiln releases contain no pictures extracted from the game. The offline tool `kiln-portraits request.json` and its
tests are described in `gpl/kiln-eml/README.md`.

Read-only archive checks through the actual Windows DLL drew textured wolf frames and reused the cache on Wine C:
and mounted Z: paths. Only synthetic nonredirecting Wine volume ancestors are accepted; symbolic links, junctions and
redirecting parents are refused, and cache paths must remain regular. These checks observed no external mutation.
Dedicated-server archives omit render models, including creature-pack models. Automatic startup and drawing custom-pack
client pictures in Beastmaster's window still need the corresponding client archive and an in-game check.
