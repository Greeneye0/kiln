# Native game-UI drawing (`kiln.ui.native` / `Ui.NativePanel`)

`kiln.ui.native` (`Ui.NativePanel` in `Kiln.Ui`, client only, capability `ui.native_pass`, since Kiln 1.0) lets mods
draw inside Enshrouded's own UI. This is local to the client. A 1.0 client can use it on a 33.x server.
A 33.x client sees its usual UI even when the server has 1.0. No messages cross the network.

**Zero cost when unused.** Registering `kiln.ui.native` installs no game hooks, reads no game memory and copies
nothing per frame. Each UI part's hook goes in lazily on the first `AddPass` or `AddList` for that part, and comes
back out when the last registration on that part is disposed or its owner unloads.

**Live rendering is still to be checked.** Host tests exercise the pass engine and managed bindings with fake
widgets. See [End-phase checks](#end-phase-checks) for what needs a live game.

## Threading

- **Registration, updates and queries are safe on any thread (`[AnyThread]`):** `Ui.NativePanel.Available`,
  `UnavailableReason`, `Status`, `AddPass`, `AddList`, `Passes`, `NativeUiPass.Dispose`, `NativeUiList.Update` and
  `NativeUiList.Dispose`.
- **Pass callbacks run on the game client's main (UI) thread (`[ClientMainThread]`):** NOT Kiln's overlay render
  thread (`[RenderThread]`) and NOT the server tick thread (`[TickThreadOnly]`).
- Every method on `NativeUiDraw` is marked `[ClientMainThread]` and enforces both thread identity and active-pass
  lifetime: calling `NativeUiDraw` from another thread or storing it and calling it after the callback returns throws
  `InvalidOperationException` (native C ABI returns `KILN_ERR_WRONG_THREAD` or `KILN_UI_NATIVE_ERR_OUTSIDE_PASS`).
  Never block, perform I/O or call server-world APIs inside a pass callback; read snapshots prepared off-thread.

## Choosing a UI part, phase and order

`NativeUiPart` selects where inside the game's UI frame your callback or recorded list runs:

| `NativeUiPart` | Game site | Typical use |
|---|---|---|
| `Play` | `ui.playStateUi` | In-game HUD panels, overlays, settings menus |
| `SpatialHud` | `ui.spatialHud` | World-space HUD icons and labels |
| `Map` | `ui.mapCanvasDraw` | Drawing on the world map canvas |
| `MapFilter` | `ui.mapFilterMenu` | Controls beside the world map's filter panel |
| `Skills` | `skills.treePage` | Additions to the skill-tree page |
| `TextDialog` | `ui.textInputDialog` | Highlights (`Before`) and hint/scroll chrome below the button row (`After`) |
| `MainMenu` | `ui.gameUiFrame` (pregame) | Main-menu panels |
| `Loading` | `ui.gameUiFrame` (loading) | Loading-screen overlays |
| `AirborneHints` | `ui.airborneHints#cancelHint` | Extra key hints beside the glider tooltip |

`NativeUiPhase.Before` runs before the game's content in that part; `NativeUiPhase.After` runs after it. Multiple
owners in the same `(part, phase)` run in ascending `order` (ties broken by registration order).

## Immediate callback with widgets

```csharp
using Kiln;

public sealed class NativePanelExample
{
    private NativeUiPass? _pass;
    private float _radius = 8f;
    private int _sliderState;
    private bool _enabled = true;
    private float _scrollOffset;

    public void Start()
    {
        if (!Ui.NativePanel.Available) return;

        _pass = Ui.NativePanel.AddPass(NativeUiPart.Play, Draw, NativeUiPhase.After, order: 0);
    }

    [ClientMainThread]
    private void Draw(NativeUiDraw ui)
    {
        if (!ui.BeginLayer("myModPanel", fullScreen: true, layerOrder: 0x16)) return;
        ui.BeginBox(480f, 220f, 960f, 520f, key: 1);
        ui.FancyBox(0f, 0f, 960f, 520f, style: 8, alpha: 1f);
        ui.Text(32f, 28f, 896f, 40f, "MY MOD PANEL", new NativeUiTextStyle { Align = NativeUiTextAlign.Center });

        ui.Slider(48f, 96f, 864f, 48f, "Search Radius", 1f, 30f, ref _radius, ref _sliderState);
        ui.Toggle(48f, 156f, 864f, 48f, "Enabled", ref _enabled);

        if (ui.BeginScroll(stateKey: 0x42, x: 48f, y: 220f, width: 864f, height: 180f, scrollSpeed: 40f, ref _scrollOffset))
        {
            const string row = "Scrollable item row";
            var style = new NativeUiTextStyle { Variant = 3 };
            var size = ui.MeasureText(row, 820f, style);
            ui.Text(0f, 0f, 820f, size.Y > 0 ? size.Y : 32f, row, style);
            ui.EndScroll();
        }

        if (ui.Button(370f, 424f, 220f, 52f, "Close"))
        {
            _pass?.Dispose();
        }

        ui.EndBox();
        ui.EndLayer();
    }

    public void Stop() => _pass?.Dispose();
}
```

### Measuring a wrapped row

Inside a pass, `MeasureText` asks the game's text layout for the width (X) and height (Y) in UI units.
Pass the same positive finite width and style to both calls. Add the height and any desired gap to the
next row's Y position. Measuring draws nothing. An empty string or an unavailable layout returns zero,
so keep a fallback height for older clients. In-game comparison with drawn labels is still pending.

`KilnHarness.DrawNativeText` runs a text-only callback in tests. It estimates wrapping and line breaks
with fixed character widths, accepts `Text` without drawing, and leaves other widgets unavailable.

### Text fields and keyboard clean-up

`NativeUiDraw.TextField` draws the game's modal text input dialog (or an inline field with `NativeUiTextFieldFlags.Inline`)
using the game's own keyboard and gamepad virtual-keyboard handling. Use `SetTextFieldValue` to replace live text
(for example Tab autocomplete). When the player confirms or cancels, when `NativeUiTextFieldFlags.ReleaseFocus` is
set, when the callback faults, or when the owning mod unloads mid-pass, Kiln automatically clears the edit-active
flag, closes any open virtual keyboard (`ui.closeKeyboard`), and clears the UI owner's text-input flag so keyboard
control always returns cleanly to the game.

### Draw order

Inside a pass (or recorded list), shift draw order with:

- `PushSubLayer(byte)` / `PopDrawOrder()` (`ui.subLayerPush` / `ui.subLayerPop`);
- `PushDrawKey(ushort)` / `PopDrawOrder()` (overrides the UI context and draw-list 16-bit sort key and resets the
  batch flag so a fresh draw batch starts);
- `PushUnderLayer(string targetLayer, uint windowId = 0)` / `PopDrawOrder()` (looks up a live named layer such as
  `"minimapHudLayer"` in the UI context's layer table and places draws just underneath it while that layer is active).

## Recorded draw lists (zero C# calls per frame)

For static or rarely changing panels, icons, highlights, or HUD chrome, use `Ui.NativePanel.AddList`. Kiln stores a
flat native command buffer and replays it directly in C++ on the UI thread with **zero C# callback per frame**.
Call `list.Update(...)` from any thread only when the contents actually change.

```csharp
using Kiln;

public static class RecordedBadgeExample
{
    public static NativeUiList? Attach()
    {
        if (!Ui.NativePanel.Available) return null;

        return Ui.NativePanel.AddList(NativeUiPart.SpatialHud, b => b
            .PushUnderLayer("minimapHudLayer")
            .BeginLayer("myModBadge", fullScreen: true, layerOrder: 0x16)
            .BeginBox(24f, 24f, 240f, 56f)
            .FancyBox(0f, 0f, 240f, 56f)
            .Text(12f, 12f, 216f, 32f, "Badge Ready", new NativeUiTextStyle { Align = NativeUiTextAlign.Center })
            .EndBox()
            .EndLayer()
            .PopDrawOrder(),
            NativeUiPhase.After,
            order: 0);
    }
}
```

### Measured callback vs recorded-list cost

Measured over 20,000 frames of an identical 8-command panel (layer + box + fancy box + rect + text + image + closes):

| Host fixture | Callback (ns/frame) | Recorded list (ns/frame) |
|---|---:|---:|
| C++ pass engine under ASan/UBSan, fake widgets | 2,015.5 | 2,256.9 |
| C# callback through the ABI and managed replay simulation | 1,746.3 | 535.5 |

Each row comes from a separate run with a different harness. Only the first runs the native replay engine.
The second measures the managed transitions that a recorded list avoids. Neither measures game or GPU time.

## Clean-up and fault safety ("the game's own frame wins")

Kiln enforces four invariants around every callback and every recorded list so one misbehaving mod cannot break the
game's own UI frame or other mods:

1. **Unclosed scopes:** Every `BeginLayer`, `BeginBox`, `BeginScroll` and `Push*` draw-order call is tracked on an
   unwind stack (max depth 64). Anything left open when a callback returns, throws, faults or unloads is closed in
   exact LIFO order and counted in `Ui.NativePanel.Status.AutoClosed`.
2. **16-entry key-hint guard:** Hovering Settings rows appends entries to the UI owner's 16-entry `SmallDynamicArray`,
   which stops the game on overflow. Kiln preserves existing hints, checks space before each addition and
   removes any hints added by a settings row before running the next row. A full bar returns false from
   `KeyHint`, `Slider` or `Toggle`. The final cleanup removes remaining additions (`Status.HintsRestored`).
3. **Fault isolation:** Managed exceptions are caught under mod attribution and native faults under SEH. A faulting
   managed pass is removed and a faulting native callback is disabled (`Ui.NativePanel.Status.Faults`); every remaining owner in the same part and the game's
   own frame continue untouched.
4. **Owner lifetime:** Disposing a handle or unloading a mod — even from inside its own callback — never deadlocks,
   unwinds what the running callback opened, releases held text-input focus, skips any further passes belonging to
   that owner in the same frame, and unhooks the part once its last registration leaves.

## Diagnostics and read-back

- `Ui.NativePanel.Passes(ownOnly: false)` returns every active pass and recorded list (or only the calling mod's).
- `Ui.NativePanel.Status` returns live availability flags, hooked state, active counts, cumulative callback/replay
  counts and nanoseconds, fault count, auto-closed scope count, and restored hint count.

## C ABI (`kiln.ui.native` v1)

Native plugins use `native/core/abi/services/kiln_ui_native.h` (`KILN_UI_NATIVE_SERVICE`, version `1`). The C table
exposes `status`, `subscribe`, `unsubscribe`, `list_passes`, `list_set`, `list_update`, `list_remove`, `list_count`,
and all UI-thread draw/widget functions (`begin_layer` .. `draw_key_hint`).

## End-phase checks

The following require a live game client and have not yet been verified in-game:

1. Visual rendering of `BeginLayer`, `BeginBox`, `FancyBox`, `NineSlice`, `Text`, `Image`, `Button`, `Slider`,
   `Toggle`, `TextField`, `BeginScroll` and `KeyHint` across `Play`, `SpatialHud`, `Map`, `Skills`, `TextDialog`,
   `MainMenu`, `Loading` and `AirborneHints`.
2. Hovering sliders and toggles in `Play` for > 16 consecutive frames without triggering the game's
   `SmallDynamicArray is out of elements` assert.
3. Opening and closing `TextField` (Enter / Escape / mod unload) and confirming keyboard movement returns to the game
   with no stuck caret or virtual keyboard.
4. `PushUnderLayer("minimapHudLayer")` drawing world markers cleanly underneath a live minimap layer and restoring
   the game's draw key afterwards.
5. `AddList` replaying a static HUD panel in a real client with zero C# callbacks per frame.

## Mod pictures since 1.0

Call `Ui.NativePanel.CreatePicture(width, height, rgba)` with tightly packed RGBA8 pixels.
Both dimensions must be between 1 and 4096. A missing owner or unavailable native image
service returns null. Keep the result and pass it to `Image` in a callback or list.
`picture.Update(rgba)` copies a new frame of the same dimensions. Multiple updates can
coalesce. The old game image stays visible until the next upload completes. The first
upload or a renderer change can leave the rectangle empty for a few frames.

The same picture's `Overlay` returns a Kiln `UiImage` on demand. Get it again after an
update. Dispose the picture to release both copies. A list keeps the handle and skips
a released image. Native callers check the table size for the picture tail and use
`picture_create`, `picture_update`, `draw_picture`, `picture_overlay` and `picture_release`.
Free a native overlay snapshot separately with `kiln.ui`'s `image_free`.

For the client’s game texture budget at startup, request a minimum through
[`limits.uiTextureBytes`](../modding/registries/limits.md). The default is 128 MiB.
The setting applies at restart and stays local to that client.

## Use the game's styles and measurements

In a draw callback, use a field name from the current game's `keen::FbUiBundle`. A missing
field, a different type or an older provider returns false. Read only what your panel needs.
The following callback uses the game’s menu heading and the border of its menu frame.

```csharp
using Kiln;

public static class MenuTitle
{
    public static void Draw(NativeUiDraw ui)
    {
        if (!ui.TryStyle("namedStyles.menu.header1", out var heading)) return;
        if (ui.TryColor("menu.basicWidgetColorHighlighted", out var tint))
            heading = heading with { Color = tint };
        if (!ui.TryMetric("menu.fancyBox.frame.border.left", out var pad)) pad = 8;
        if (!ui.TrySize("preGame.playSelectTopRowTileSize", out var tile)) return;
        ui.Text(pad, pad, tile.X, 40, GameLanguage.Current, heading);
        if (ui.TryImage("primitives.separatorLineHorizontal.image", out var line))
            ui.Image(pad, pad + 40, tile.X, 2, line);
    }
}
```

Other styles include `namedStyles.defaultStyle` and `namedStyles.defaultStyleOutline`.
Read the font size with `TryMetric("namedStyles.defaultStyle.fontSize", out var size)`.
Use `GameLanguage.Current` for the game’s language tag, or `Ui.Screens.Current.LanguageId`
for its numeric ID. These follow the client even if Kiln's own menus use another language.

You can keep a returned style or image reference in a recorded list. A style retains its
chosen game font and a copy of its colour. Read again after changing themes. C callers
check for a 296-byte table before using `read_bundle`. Pass the returned style token in
`KilnUiNativeTextStyle.flags` or the text command’s `image_id`. It is valid for this process.
Live rendering, language switching and the timing of the startup heap still need a client check.
