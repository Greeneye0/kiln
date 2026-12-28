# UI preview: the Kiln menu as PNGs, without the game

Renders the mod manager (`managed/services/Kiln.Ui/ModManager.cs`) on Linux with no game, GPU or Wine, so its layout can
be judged and iterated.

```sh
tools/ui-preview/preview.sh                                  # every scene at 1920x1080, 2560x1440 and 1920x1080 at UI scale 1.5;
                                                             # the game-page scenes also at 3440x1440 and 1920x1200
tools/ui-preview/preview.sh --scene problems --size 2560x1440 --scale 1.25
tools/ui-preview/preview.sh --font ~/fonts/Some.ttf          # another TTF for the game look
tools/ui-preview/preview.sh --check-z                        # a window opened over the page (SET's tools) stays in front
                                                             # when the page is clicked, and the menu opened over a mod's
                                                             # full-screen screen is in front of it; exit 1 otherwise
tools/ui-preview/preview.sh --check-nav                      # the shell and Tools with keyboard and gamepad, always offline
tools/ui-preview/preview.sh --check-text                     # types 3 KB into a ShroudForge text and text-area setting;
                                                             # exit 1 when ImGui is given a buffer size its own copy of the
                                                             # active text does not have (it would write past it)
```
Output: `$KILN_OUT/preview/<scene>-<size>[@scale].png` (and a text summary of the mod list for some scenes);
`KILN_OUT` defaults to `<repo>/.out`. Needs g++, zlib, binutils (nm and readelf), python3 and the .NET SDK.

Run `tools/ui-preview/preview.sh --check-nav` for a standalone regression check at 1920×1080. Each input
device gets a fresh process, scratch catalog and placeholder art. The check reports where Right and Down
lead on a two-mod list. It sends Enter or A only after verifying that the Tools rail item has live, visible
focus and no popup or active control. It then checks focus on the tabs, level filter and log rows with an
empty log and as entries arrive. When rotation removes the focused row, focus follows the last remaining
row or returns to the filter if the log is empty or fully filtered. Last, it opens a setting that holds items
(`[ItemPicker]`), removes them one by one and leaves the page with Back and with Done. A missing widget service, wrong
controller button state, failed focus check or ImGui assertion fails the run.

How it works:
- `shim.cpp` is kiln.ui without the game: a shared library that hands Kiln.Ui the same `KilnUiApi` table the game does.
  The drawing slots are the game's own (`native/services/ui/draw_slots.h`), and so are the looks and the font loading
  (`style.cpp`). A headless Dear ImGui context runs the frames; a small software rasteriser turns its draw lists into
  pixels over a painted stand-in for the game's picture.
- `Kiln.Ui.Preview` (C#) loads the shim, points Kiln.Ui at it and runs Kiln.Ui's real frame code with the Kiln menu
  open. Each scene writes sample state files and a profile into `$KILN_OUT/preview/work/<scene>/kiln/`, and the real
  `ModCatalog` reads them, so the preview also exercises the reader.
- The game's UI font: `game_font.py` picks it as `style.cpp` does (keen::UiFontResource, the default language group's
  regular font, and its bold face for the game page's title) and reads them from the local game with `tools/kfc` into
`$KILN_OUT/ui-preview/game-ui-font.ttf` and `game-ui-font-bold.ttf`. It is
  never copied into the tree. Without the game the preview uses a system TTF (DejaVu Sans / Noto Sans) or ImGui's own font.

- The game's UI colours: `game_colors.py` reads the local game's `keen::FbUiBundle` and the reflection layout of the
  colour fields kiln.ui reads (with `tools/kfc`) into `$KILN_OUT/ui-preview/game-ui-bundle.bin` and `.layout.txt`; the shim
  fakes `kiln.types` from that layout, so `style.cpp`'s real reader runs. Never copied into the tree. Without the game (or
  with `--no-game-font`) the game look is its neutral stand-in, as on a build where the read fails.

- Which characters the game's fonts can draw: `game_glyphs.py` merges the fonts `game_fonts.py` reads as kiln.ui does and writes
  `game_glyphs.json` (`--write`; `--check` says whether it still matches the game; `--locales runtime/locales` checks the
  Kiln texts exactly). `KilnTextKeysTests` (Kiln.Ui.Tests) reads the file, so a text with a character the font lacks (it would
  draw as `?`) fails without the game (docs/kiln/translating-game.md "Characters the font has").

- Kiln's texts in another language: `--language zh-CN --locales DIR` (a folder with `zh-CN.json`, e.g. a stub translation
  kept outside the tree) sets kiln.json's `ui.language` for every scene. Unless `--font` is given, `game_fonts.py` reads
  the game's own `keen::UiFontResource` and the font files kiln.ui takes from it (the default group's Latin source and bold,
  its Cyrillic and Thai fonts, and for a Chinese, Japanese or Korean language that language's group) from the local game
  with `tools/kfc` into `$KILN_OUT/ui-preview/game-fonts/` (never copied into the tree), and the shim serves them to
  style.cpp's real readers (`kiln_preview_font_resource`), so the preview loads them as the game would: a CJK or Cyrillic
  language's texts stay English until its fonts joined the atlas. Each scene prints when the glyphs were ready, the
  first frame's time in the language and the font atlas (`kiln_preview_atlas`: texture size, glyphs made, font sources);
  the PNG is `<scene>-<language>-<size>.png`.

Scenes (`Kiln.Ui.Preview/Program.cs`, `Scenes`): `typical` (25 mods over Kiln, EMF, EML, SET and ShroudForge, one failed,
one switched off), `typical-emf` (one engine), `typical-search`, `typical-config` (a mod's settings inline),
`typical-keys` (three Down presses: the selection follows the focus), `problems` (failed mods in several engines, a
missing folder, ShroudForge not installed, Ember, a stale and a cut-off report), `problems-ember`, `empty`, `network`,
`keys`, `overlay`, the looks of Kiln's UI (0.2.0-dev.29.16: `look-settings` (Kiln settings > Look), `look-translucent`,
`look-translucent-settings`, `look-kiln` (ember), `look-theme` (a sample mod's theme the player picked), `look-scale` (size 125 %,
opacity 85 %), `look-game-page-translucent`, and `look-windows-game` / `-translucent` / `-kiln` / `-theme`: the Kiln menu
closed, a sample mod's window in its own theme beside a Kiln window, a HUD line and a toast), and `game-page` / `game-page-bright` / `game-page-problems`: the page inside the game's main menu
(`GamePageHost`), with the rectangle and scale the game would publish at that size, over a stand-in for the close-up
shot and its vignette (dark, or bright and busy to test readability). Add one by writing its files in a new method and listing it in `Scenes.All`.
`--scene checks` (only when named) draws the guided check runner's screen and HUD line (`managed/Kiln.Testing/CheckUi.cs`)
from the sample states in `CheckSamples.cs`: `checks-list` (a check running), `checks-confirm` (a Confirm text waiting for
its yes), `checks-note` (the fail note being typed, with a guard warning).

Limits: the backdrop is not the game's picture; ImGui is rasterised on the CPU (close to the GPU result, not equal); the
game's own menu entries and transitions are absent. `--check-nav` injects digital gamepad and keyboard events.
It does not exercise physical devices, analog sticks or triggers.

## Plates: the visual gate of the in-game UI redesign

One scene per plate of the approved design (the private mock, `/mnt/Dongus/kiln-wave/dev32/out/kiln-ui-mock/renders`,
plates 01-18), drawn by Kiln.Ui's real code with the real `kiln.ui.theme` and `kiln.ui.widgets`, then scored against the
plates region by region. Every lane of the redesign runs it:

```sh
tools/ui-preview/gate.sh                                      # this tree: every plate (about 3 minutes), the report
tools/ui-preview/gate.sh --plate 13                           # one plate (its id, number or scene)
tools/ui-preview/gate.sh --no-game                            # the placeholders even when the game is installed
tools/ui-preview/gate.sh --report-only                        # exit 0 even when a region is over its limit
tools/ui-preview/gate.sh --require C2                         # a C2 region the scene leaves not implemented fails too (plates
                                                              # without a C2 region require nothing: one run can name every lane;
                                                              # an owner no region of plates.json has, a typo, fails)
tools/ui-preview/gate.sh --branch dev32/ui-b1                 # another branch, untouched: a temporary worktree of it
tools/ui-preview/gate.sh --branch dev32/ui-b1 --branch dev32/ui-b2   # ... or a merge of several (and the gate)
tools/ui-preview/gate.sh --plate 12 --glyphs playstation      # the input the widgets see (default: plates.json's per plate)
tools/ui-preview/preview.sh --build-only                      # does the shim link on this tree? (a missing symbol by name)
tools/ui-preview/selftest.sh                                  # the gate's own self-test (seconds; no build, no game)
tools/ui-preview/preview.sh --shell-scene all                 # the shell's scenes that are no plate, drawn like the plates,
                                                              # not scored: $KILN_OUT/preview/shell/<scene>.png
```
`server-windows-2`, `-7`, `-12`, `-64` (and `-4k` at `--size 3840x2160`, Kiln size 80 %), `-large`, `-max`: the Server page with
that many offered windows (kiln#409); `--check-nav` walks its list too.
Shell scenes (`Kiln.Ui.Preview/ShellScenes.cs`): what came after the plates, in the shell with the review profile and the
theme's game data (or placeholders), at 1920x1080 (`--size` for a scene of another size; `--glyphs` as for the plates).
Today a mod's own sections in the rail (`Ui.AddMenuSection`, 0.2.0-dev.32.3): `menu-sections` (Flame Altars' two and
Hearth & Home's one under the Mods caption, open on the first), `menu-sections-list` (a list page, controller glyphs, the
mod's own hint), `menu-sections-many` (sixteen: the rail scrolls, the section shown brought into view),
`menu-sections-large` (Kiln size 150 %: the rows give way, then the rail scrolls) and `menu-sections-none` (no section:
the rail as on plate 01). The plates have no mod section, so the gate shows the rail did not move.
The creative menu (Kiln.Rules' `CreativeMenu`, `Kiln.Ui.Preview/CreativeScenes.cs`): its real screen fed the state and the
catalogue a server sends (Kiln's shipped item list as a 0.2.0-dev.32.8 server lists it), at 2560x1440 (`--size 2560x1440`):
`creative-off` (Jace's report: creative mode off, the Items page), `creative-off-max` and `creative-on-max` (Kiln size
150 %, text 140 %), `creative-on` (an item picked), `creative-controller`, `creative-powers` (`-max`, `-off`),
`creative-world` (`-max`), `creative-empty`, `creative-place` (the backpack picker), `creative-player` (no admin),
`creative-powers-old` (a server older than the switches); `creative-1080`, `creative-1080-max` and
`creative-world-1080-max` (Kiln size 150 %, text 140 %) at 1920x1080; `creative-4k` at 3840x2160.
Signs players write on (Kiln.Blocks' placed texts, `Kiln.Ui.Preview/SignScenes.cs`): `sign-window` and `sign-window-refused` (the
window a player types in), `sign-boards` (Kiln's own letters, layout and pictures on boards the preview paints; the boards and their
light are a stand-in, not the game's picture).
Formatted signs: `sign-board-window` (`-marked`, `-paints`, `-dark`, `-plain`, `-large` at 1920x1080; `-800`, `-800-large` at
1280x800; `-4k` at 3840x2160) is the window with its buttons and its view of the sign,
`sign-board-window-click` presses them with the mouse and fails when the text is not what it should be; `sign-formatted` and `sign-paints` are boards
by day, at dusk and at night, left to right.
(`gate.sh` = `preview.sh --plates` plus `--branch`.) Output in `$KILN_OUT/preview/plates/` (`$KILN_OUT/gate/<branches>/...`
with `--branch`): `report.md` (the result first; per plate: state, data source, per region colour, structure and coverage
scores, limits, verdict and a reading such as "darker by 6 L, much less detail"), `report.json`, and per plate `<id>.png`
(the render), `<id>.status.json` (what the scene could draw), `<id>.diff.png` (the colour difference as a heat map over
the render, the regions outlined with their scores) and `<id>.side.png` (plate | preview | difference). Exit 1 when a
region the scene drew is over its limits, a scene failed or did not render (no picture, no status.json, a picture of
another size, or a picture an earlier run left: every status.json carries its run's id), a plate is missing, a required
region is not implemented, or the shim or the preview app did not build (the previous build is never used); exit 2 when
plates.json is not valid (plate ids and files must be plain names: they name the work folder the run deletes and
rewrites), 3 when `--branch` meets a merge conflict. A pass says how many regions it judged; a run in which every region
is not implemented reads **NOTHING GATED**, never "pass". A region plates.json marks `"accept": "<reason>"` (a difference
from the plate the owner decided to keep) reads **ACCEPTED** with its scores and the reason, listed in the report's head
and counted apart in the result line: never a pass, never a failure, and `--require` counts it as implemented;
`"accept_placeholders": "<reason>"` does the same only in a run with the placeholders (a difference the stand-in font or
art makes; with the game's data the region is judged as usual). One run
at a time per `KILN_OUT` (a second waits). The
app builds with `-m:4 -p:UseSharedCompilation=false --disable-build-servers` (no shared compiler servers outside the
caller's slot) and `LP_NUM_THREADS` defaults to 4.
`--branch` merges into a temporary detached worktree of the first branch (its own `mktemp` folder, removed on every exit,
Ctrl-C included): the other branches, then your worktree's HEAD (which carries the gate, and with it your branch) unless
the first branch already has it; no branch, index or other worktree is touched, no hook runs. Needs g++, zlib, binutils'
nm, the .NET SDK, python3 with numpy and Pillow.

How it works:
- `preview.sh` compiles the drawing code directly from `native/services/ui`. It links `style.cpp`, `theme.cpp`,
  `game_art.cpp`, `ui_scale.cpp`, `render.cpp` (styled text), `window_skin.cpp` (window chrome) and every
  `widgets*.cpp` present. The renderer headers use the bundled Vulkan declarations with `VK_NO_PROTOTYPES`.
  The build checks that the shared library has no Vulkan runtime dependency. It leaves out game hooks, device
  implementations and Win32 input. `shim.cpp` supplies the UI table. `theme_shim.cpp` supplies typed stand-ins
  for GPU-only operations referenced by the renderer table and builds the widget input snapshot with
  `input_device.h`. Missing definitions fail the link (`-Wl,--no-undefined`). Use `preview.sh --no-game --build-only`
  to check the link and the managed app. The shim serves the real theme, widget and chrome tables.
  Their game comes from the offline render harness
  (`native/services/ui/tests/render_harness`, used as is): `fake_game.h` serves kiln.types, kiln.assets (with
  `texture_rgba`) and kiln.audio from what the harness's `game_ui_data.py` read from the local game into
  `$KILN_OUT/ui-preview/game/` (never the tree), or from its `placeholders.h` (grey art, the system's serif faces) when
  the game is not installed: the gate runs without it. The game UI system's canvas for the window size is fed before
  every frame (the one UI scale). Behind the plates the shim paints a dark, soft stand-in for the dimmed game.
  `kui::widgets_table()` is asked for weakly (a tree without the widget set still links): status.json and the report
  then say `widgets: false` / **kiln.ui.widgets: NOT LINKED** and its regions are not implemented; a tree that has
  `widgets*.cpp` but no definition of it stops the build instead.
- Input: keyboard and mouse unless the plate's `input` in plates.json says `xbox`, `playstation` or `switch` (a pad with
  those glyphs; plate 12 is `xbox`); `--glyphs keyboard|xbox|playstation|switch` sets it for every plate (and for the
  non-plate scenes). status.json records it. The pointer and keys a scene drives are its own (`Plates.Mouse`, `Plates.Key`).
- `plates.json`: per plate its file, size, scene, pixels per unit (`ui_scale`, plate 13 is drawn at 1 px per unit) and
  the regions scored (`rect` in the plate's pixels, `owner` = the lane that draws it), with the limits.
- `Kiln.Ui.Preview/Plates*.cs`: the runner (`--plates`), the design's 46-mod review profile as the files the real
  ModCatalog reads (`PlatesFixture.cs`; the mock's icons copied into the work folder when the mock is there), the scenes
  (`PlatesScenes.cs`) and the preview's view of the `kiln.ui.widgets` table (`PlatesWidgets.cs`). A scene marks every
  region it cannot draw with code that exists as not implemented (reported with its score as a baseline, never failed):
  plate 13 asks the widgets table for each row's member (hover, pressed and focused cells are each drawn in their own
  frames with the pointer or focus on them, reduced motion on); plate 18 looks for the modicons lane's `ModIcons`; the
  shell plates draw today's Kiln menu as their baseline until C1's shell and the C pages exist.
- A lane's scenes live in its own file, `Kiln.Ui.Preview/Plates<Page>.cs` (e.g. `PlatesSettings.cs`, `PlatesMods.cs`),
  so no two lanes edit the same one: a `[ModuleInitializer]` there calls `PlateScenes.Use("settings", "C3", r => ...)`
  for each scene it draws, replacing the baseline. Two lanes giving the same scene, or a scene name no plate of
  plates.json has (a typo would leave the plate on its baseline), stop the run with the reason; each status.json and the
  report say who drew the plate (`drawn_by`: the lane, the baseline, or a file that set `PlateScenes.All[...]` directly,
  which still works but is not checked for clashes).
- Shell plates (the Kiln menu with a page in it): C1's `PlatesShell.cs` gives them with `PlateScenes.UseShell` (the shell
  with today's page, only C1's regions implemented); the page lane's `PlateScenes.Use` replaces that scene (either order,
  no clash) and opens the shell with `PlatesShell.Open(r, section, target)`, leaving no region not implemented, so one
  scene scores both lanes (C2: 01, 07, 12, 15; C3 does the same for 02, 08, 16, 17 and C4 for 03-06, 14).
- `compare.py`: per region a colour score (mean CIE76 delta E after a 2 px blur: the plate shifted 3 px scores 2, 15 %
  darker 4, another page of the design 10, today's menu 10-16; limit 6), a structure score (how far the edges differ
  after a 3 px blur, 0..1: a 3 px shift 0.25-0.4, today's menu 0.8-0.95; limit 0.55) and a coverage score (the share of
  the plate's edges the render has in the same place: a 3 px shift or softer anti-aliasing keeps 0.7-0.95, half the
  region's text gone or the text gone with its frames kept 0.25-0.65, an empty region under 0.2; minimum 0.6). Coverage
  is there because the other two forgive lost drawing: the mean colour of a region that is mostly background hardly
  moves when its text or one badge is missing, and the symmetric structure score of a region with two thirds of its
  edges gone is still about 0.5. With the placeholders the limits are 1.5 x, + 0.1 and - 0.1. The blur scales with the
  plate's pixels per unit. Renders and plates must be the plate's size (never resized to fit).
- `selftest.sh` / `selftest.py`: compare.py's verdicts on synthetic pairs made at run time (honest renders pass; flat,
  covered, half-empty, text-less, scaled, moved-down and wrong-size renders fail; the bookkeeping failures above) and
  gate.sh `--branch` in a throwaway repository (exit codes, cleanup on every exit, two runs at once, spaces in paths).

For a lane: when your widget or page lands, give your plates' scenes from your own `Plates<Page>.cs` (above), or for a
widget row replace the baseline in `PlatesScenes.cs` and drop its `NotImplemented` calls, and run the gate with `--require <your lane>` (plates.json's `owner`) so a
region you forgot to switch on fails instead of reading "not implemented"; add regions or tighten limits in
`plates.json` if a plate needs it (a looser per-region limit needs a reason in the lane's report). Limits: the backdrop
is a stand-in (regions are Kiln's surfaces only); CPU rasterised (close to the GPU, not equal); the placeholders' grey
art and serif faces score worse than the game's (hence the looser limits); a plate's own state (a hovered row, a focused
field, a connected server) needs the scene to drive it; the scores are per region, so a small element (an icon, a count
badge) in a large region can be missing or wrong and still pass, and a region moved sideways by up to about 20 px keeps
most of its horizontal edges and can pass too (a move up or down of 8 px fails): look at `<id>.side.png`, the scores
are a floor, not the review.
