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
handle stays empty until the request finishes and the frames load. A picture that fails to decode is named in the log.

All EMF mods together can have 128 picture handles and 64 MiB of loaded pixels. That fits 18 portraits of 24 frames
at 192 × 192. Each frame also takes one of the 960 overlay slots shared by all mods. When space runs short, Kiln
should let go of the pictures used longest ago (kiln#498; seen on 0.2.0-dev.33.41: 59 portraits in a window, paged
forwards and back, none refused). It keeps pictures drawn in
the last two seconds and, while a window is open, in the last 30 overlay frames. A local marker keeps its picture
until the mod replaces or removes the marker, clears its markers or leaves the world. A canvas can keep a copy of
the first frame's handle, so a picture handed to a canvas stays loaded until shutdown, even after the canvas goes.

Use a window for a gallery. In one test a canvas reached the limit at 18 pictures and prevented a window
from loading more until restart. Opening a window needs a running world. A first `emf.image` call can decode
the picture immediately, so request only the current page. In this client mod example, load a world and run
`my_mod.portraits` in the console. Replace `my_mod` with your mod id and use keys from your manifest.

```lua
local keys = { "my_mod.wolf", "my_mod.bear" }  -- add your other manifest keys here
emf.command("portraits", "Show creature portraits", function(world)
    local page = 0
    local function rows()
        local list = {}
        for i = page * 6 + 1, math.min(#keys, page * 6 + 6) do
            local pic = emf.image("portrait:" .. keys[i])
            list[#list + 1] = { image = pic, height = 6, fps = 12, key = keys[i] }
        end
        list[#list + 1] = { button = "back", text = "Back", disabled = page == 0 }
        list[#list + 1] = { button = "next", text = "Next", same_line = true, disabled = (page + 1) * 6 >= #keys }
        return { title = "Portraits", world = "client", rows = list }
    end
    emf.window("portraits", rows(), function(w, ev)
        if ev.kind ~= "click" then return end
        if ev.key == "next" and (page + 1) * 6 < #keys then
            page = page + 1
        elseif ev.key == "back" and page > 0 then
            page = page - 1
        else
            return
        end
        emf.window_update("portraits", rows())
    end)
end)
```

A picture that was let go keeps its EMF handle. Drawing it or asking for it on a marker or canvas starts a reload on
the disk thread. It can be blank briefly. If too few pictures can go, a new `image_load` over the pixel limit returns
0. A portrait that already has a handle waits for room and tries again when drawn. If the overlay refuses a frame,
Kiln retries on demand at most every 100 ms for about three seconds, then logs once and waits for another
`image_load`. If the disk thread cannot start, Kiln keeps loaded pictures and refuses those that do not fit.

The disk cache has separate limits. A failed picture is remembered until the manifest, game archive or renderer changes. A full cache (over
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
client pictures in a mod window still need the corresponding client archive and an in-game check.
