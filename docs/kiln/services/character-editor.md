# Character editor: native tabs, 3D draft preview and lifecycle hooks

Since 0.2.0-dev.33.18, `Kiln.Visuals` (`<KilnServices>Visuals</KilnServices>`) lets client mods hook into the game's
main-menu character creator and in-game barber: watch when they open and finish, preview looks or body-slot overrides on
the 3D model before committing, update the live draft, and add native tabs and controls inside the game's own
customization screen. The API is experimental (`KILNX037`): opt in with `<NoWarn>$(NoWarn);KILNX037</NoWarn>`
([analyzers.md](../modding/analyzers.md#kilnx037)).

| Part | Where | What |
|---|---|---|
| `CharacterEditor` | `managed/services/Kiln.Visuals/Editor/CharacterEditor.cs` | Capabilities (`Available`, `NativeTabsAvailable`, `PreviewAvailable`), live state (`IsOpen`, `CurrentMode`, `CurrentCharacter`, `CurrentName`, `CurrentLook`), `SetTab` / `RemoveTab` / `ClearTabs`, `SetPreview` / `ClearPreview`, `SetDraft` |
| Tabs & controls | `Editor/CharacterEditorTypes.cs` | `EditorTab`, `EditorImage`, `EditorLabelRow`, `EditorSwatchesRow`, `EditorTilesRow`, `EditorSliderRow`, `EditorToggleRow`, `EditorButtonRow`, `EditorSwatch`, `EditorTile`, `CharacterEditorShow`, `CharacterEditorCamera`, `CharacterEditorTabIcon` |
| Events | same file | `CharacterEditorOpenedEvent`, `CharacterEditorFinishedEvent`, `CharacterEditorTabChangedEvent`, `CharacterEditorMode` |
| Native service | `native/core/abi/services/kiln_character_editor.h` | `kiln.character_editor` v1 (hosted in `kiln-characters.dll`, client only) |
| Server looks | [appearance.md](appearance.md) | `Appearance`, `CharacterLook`, `CharacterCatalog`, `CharacterLookChangingEvent` / `CharacterLookChangedEvent` |
| Sample | [mods/samples/CharacterLooks](../../../mods/samples/CharacterLooks/) | Adds a native "Looks" tab with colour swatches, preset tiles, tint strength slider, proportions toggle and preview reset |

## Capabilities and side

`CharacterEditor` is **client-only**. On a dedicated server, `Available`, `NativeTabsAvailable`, `PreviewAvailable` and
`IsOpen` return `false`, and mutating calls throw `InvalidOperationException`.

| Capability | Property | What it gates |
|---|---|---|
| `ui.character_editor` | `CharacterEditor.Available` | Creator/barber open, finish and cancel lifecycle events and `SetDraft` |
| `ui.character_editor.native` | `CharacterEditor.NativeTabsAvailable` | Native custom tabs and control rows inside the creator and barber |
| `ui.character_editor.preview` | `CharacterEditor.PreviewAvailable` | 3D draft preview overrides on the creator and barber model |

## Lifecycle events

Subscribe to `CharacterEditorOpenedEvent`, `CharacterEditorFinishedEvent` and `CharacterEditorTabChangedEvent` through
`Events` or `[Subscribe]`:

```csharp
[Subscribe]
void OnEditorOpened(CharacterEditorOpenedEvent e)
{
    Log.Info($"{e.Mode} opened for {e.Character}: {e.Look.DisplayName}");
}

[Subscribe]
void OnEditorFinished(CharacterEditorFinishedEvent e)
{
    Log.Info($"{e.Mode} {(e.Applied ? "finished" : "cancelled")}: {e.Look.DisplayName}");
}
```

- **Character Creator**: `Opened` fires when the creator opens with the new character's `CharacterKey` (its GUID),
  initial name and look. `Finished` fires with `Applied == true` when the player finishes creating the character, or
  `Applied == false` when cancelled.
- **Barber**: `Opened` fires when the in-game barber page opens. `Finished` fires with `Applied == true` when the
  player applies changes, or `Applied == false` when they cancel or close the menu. These client UI lifecycle events
  never duplicate the server-side `CharacterLookChangingEvent` / `CharacterLookChangedEvent` ([appearance.md](appearance.md#events)).

## Adding native tabs and controls

Mods add tabs with `CharacterEditor.SetTab`. When no mod registers a tab, the game's creator and barber UI are
untouched. When tabs are registered, they appear in the game's own tab bar (up to 6 direct custom tab buttons; any
additional tabs automatically fold into a native "More" pager slot so there is no fixed tab limit). Every control is
drawn with the game's own UI primitives and visual pickers (labels, colour swatches, visual tiles with optional custom
RGBA8 images, stepped sliders, toggles and buttons — no free-text inputs):

```csharp
if (CharacterEditor.NativeTabsAvailable)
{
    var icon = EditorImage.FromSolid(24, 24, Color.Orange);
    var handle = CharacterEditor.SetTab(new EditorTab(
        Id: "my-mod.looks",
        Title: "Looks",
        Modes: CharacterEditorShow.Both,
        Order: 10,
        Icon: CharacterEditorTabIcon.HairColor,
        IconImage: icon,
        Camera: CharacterEditorCamera.Head,
        Rows:
        [
            new EditorLabelRow("hdr", "Custom Colours"),
            new EditorSwatchesRow("tints", "Skin Tint",
                [new EditorSwatch(Color.Cyan, "Frost"), new EditorSwatch(Color.Orange, "Ember")],
                SelectedIndex: 0,
                OnSelect: idx => Log.Info($"picked swatch {idx}")),
            new EditorToggleRow("prop", "New Proportions", true,
                OnToggle: on => Log.Info($"proportions: {on}")),
            new EditorButtonRow("clear", "Reset Preview",
                OnClick: () => CharacterEditor.ClearPreview()),
        ]));
}
```

- Calling `SetTab` again with the same `Id` updates the tab in place (e.g. to update `SelectedIndex`, `Value` or
  `Checked` after a callback).
- Disposing the returned `IDisposable` handle, calling `RemoveTab` / `ClearTabs`, or unloading the mod automatically
  removes the mod's tabs and releases its uploaded `EditorImage` assets.
- `EditorTab.Camera` frames the 3D preview (`FullBody`, `Head`, or `Eyes`) while that tab is selected.
- Grid sizes: `EditorSwatchesRow.Columns` is clamped to 1..16 (default 8), `EditorTilesRow.Columns` to 1..10 (default 4)
  and `EditorTilesRow.TileAspect` (tile height, 1 = 72 px) to 0.4..2.5.
- `EditorTile.Image` and `EditorTab.IconImage` upload RGBA8 pixels lazily through the native UI image pool; while an
  image is uploading or unavailable, the game falls back cleanly to `EditorTile.Color` or `EditorTab.Icon`.

## 3D draft preview and live draft edits

Use `CharacterEditor.SetPreview` to show a look or body-slot override on the 3D preview model without mutating the
saved draft, and `CharacterEditor.SetDraft` to commit an edit into the open screen's live draft:

```csharp
if (CharacterEditor.PreviewAvailable)
{
    CharacterEditor.SetPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Color.Cyan)));
}

if (CharacterEditor.Available && CharacterEditor.CurrentLook is { } cur)
{
    var hair = CharacterCatalog.HairColors[0].Id;
    CharacterEditor.SetDraft(cur with { HairColor = hair, BeardColor = hair });
}
```

- **Preview layering**: body-slot `Visuals.SetLocalPreview` overrides (`Skin`, `EyeBrows`, `Eyes`, `Hair`, `Beard`)
  also render on the creator and barber 3D preview model (layer 0). `CharacterEditor.SetPreview` (layer 1) wins over
  `Visuals.SetLocalPreview`.
- **Creator layer 0 starts empty**: the creator's model never shows previews set before it opened, and layer-0
  previews set while it is open end when it closes, so a new character never picks up an in-world preview. The barber's
  model shows the in-world `Visuals.SetLocalPreview` entries of the current world (not ones from an earlier world).
- **Automatic cleanup**: every `CharacterEditor.SetPreview` entry clears automatically as soon as the creator or barber
  closes (applied or cancelled), while in-world `Visuals.SetLocalPreview` entries remain untouched.
- **Vanilla compatibility on `SetDraft`**: `SetDraft` runs the same split as `Appearance.Set` ([appearance.md](appearance.md#changing-a-look)).
  Vanilla fields write directly into the game's live customization draft (the 44-byte `CharacterSetup`) so saves and
  non-Kiln clients stay valid. `SetDraft` throws `InvalidOperationException` when no creator or barber is open.
  Every non-vanilla field is staged in Kiln's look overlay. A mod's hairstyle, beard, skin, eyebrow or eye colour is
  previewed live on the 3D model (a mod's hair or beard colour shows as the game colour it is based on):
  - When a **new character** finishes in the Character Creator, Kiln persists the overlay to that character's client
    sidecar (`kiln/data/characters/<id>.json`, owner `kiln-looks`, key `look`) so it travels with the character into any
    Kiln world.
  - When the **barber** applies on a hosted world, Kiln lays the staged overlay over the character's look on the server
    tick and writes it as `Appearance.Set` does, with Source `Barber` (a handler that refuses barber changes refuses it
    too). Only the fields the draft sets change: the character's mod hairstyle, colours, custom body parts and size
    that the draft doesn't name stay. Drafting a mod preset, even the same one again, replaces the stored looks and
    body parts and keeps the size. A later vanilla pick that changes a field in the draft bytes wins for that
    field. On the host, Kiln checks the local player, connection, character key and world before applying a queued draft.
    A hairstyle or beard tile the player picks requires its unlock in every draft, also when the mod copies
    it from `CurrentLook`. If the unlock refuses it, the character keeps the style it had and the rest of the
    draft still applies. A mod grants a style by setting it in its draft (`look with { Hair = style }`).
    A handler decides every staged draft once, as one `Barber` change when the editor finishes: a preset,
    parts, a mod's colour or style, or a copied tile, even if the game sends the preset before the
    styles and colours. Until the editor finishes, `Appearance.Of` keeps the previous look for a matching
    update and `Appearance.GameLook` exposes the game component. With nothing staged, the game's own
    update is the player's pick, as without `SetDraft`.
    If the character's saved data can't be read right now, the draft waits for the next successful read for that player.
    A newer applied choice takes its place. If the game applies a preset after the host decides the draft,
    matching changes keep the approved parts, even after a failed write, or restore the prior look on
    cancellation. A different change or the next barber opening ends this matching.
    On a joined server, only the vanilla draft fields apply. The editor's 3D preview omits custom body parts,
    including those supplied by a preset.

## Not proven yet

This service is built from static reverse engineering of the game (`docs/re/character-editor-creator.md`) and unit
tests; it has not yet run in a live client. Until it has:

- The tab bar, option grid and camera framing of Kiln tabs, how the game redraws a page after `SetDraft`, and the
  3D preview overrides are unverified on screen.
- The close detection is a heuristic: the barber counts as closed after 3 UI frames without its page and the creator
  after 60 frames without its page (when the game's finish or cancel was not seen).
- It is qualified on client builds 27054636 to 27410447; on 26430625 and any unmeasured build the service is off
  (`Available`, `NativeTabsAvailable` and `PreviewAvailable` stay `false`).
