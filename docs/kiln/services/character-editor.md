# Character editor: native tabs, 3D draft preview and lifecycle hooks

Since 0.2.0-dev.33.18, `Kiln.Visuals` (`<KilnServices>Visuals</KilnServices>`) lets client mods hook into the game's
main-menu character creator and in-game barber: watch when they open and finish, preview looks or body-slot overrides on
the 3D model before committing, update the live draft, and add native tabs and controls inside the game's own
customization screen. The API is experimental (`KILNX037`): opt in with `<NoWarn>$(NoWarn);KILNX037</NoWarn>`
([analyzers.md](../modding/analyzers.md#kilnx037)).

| Part | Where | What |
|---|---|---|
| `CharacterEditor` | `managed/services/Kiln.Visuals/Editor/CharacterEditor.cs` | Capabilities (`Available`, `NativeTabsAvailable`, `PreviewAvailable`), live state (`IsOpen`, `CurrentMode`, `CurrentCharacter`, `CurrentName`, `CurrentLook`), `SetTab` / `RemoveTab` / `ClearTabs`, `SetPreview` / `ClearPreview`, `SetDraft`; since 0.2.0-dev.33.42 `SetPreviewShape`, `PreviewShape`, `PreviewShapeAvailable`, `KeepsWholeDraft`, `PresetTiles`, `PresetTilesAvailable` |
| Whole drafts on a joined server | `Editor/CharacterEditorDraftNet.cs`, `CharacterEditorOpenNet.cs` | `KeepsWholeDraft`; the optional channel `kiln:character_editor` v1 ([below](#a-draft-on-a-server-the-player-joined)) |
| Mods' presets as tiles | `Editor/CharacterEditorPresets.cs`, `native/services/characters/preset_tiles.h` | `inCreator` of a `characterPresets` block ([below](#mods-presets-in-the-games-own-list-since-020-dev3342)); on a joined server the same channel says which it has |
| Tabs & controls | `Editor/CharacterEditorTypes.cs` | `EditorTab`, `EditorImage`, `EditorLabelRow`, `EditorSwatchesRow`, `EditorTilesRow`, `EditorSliderRow`, `EditorToggleRow`, `EditorButtonRow`, `EditorSwatch`, `EditorTile`, `CharacterEditorShow`, `CharacterEditorCamera`, `CharacterEditorTabIcon` |
| Events | same file | `CharacterEditorOpenedEvent`, `CharacterEditorFinishedEvent`, `CharacterEditorTabChangedEvent`, `CharacterEditorMode` |
| Native service | `native/core/abi/services/kiln_character_editor.h` | `kiln.character_editor` v2 (hosted in `kiln-characters.dll`, client only); v2 (0.2.0-dev.33.42) adds `set_presets`, `mark_preset`, `draft_preset` and `supply_png` (`open` and `cancel_open` answer "not available" in this release) |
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
| `ui.character_editor.presets` (since 0.2.0-dev.33.42) | `CharacterEditor.PresetTilesAvailable` | Mods' presets as tiles in the first tab of the game's creator and barber |
| `visuals.body_preview` (since 0.2.0-dev.33.42) | `CharacterEditor.PreviewShapeAvailable` | A body shape on the figure in the game's previews |
| `visuals.preview_parts` (since 0.2.0-dev.33.42) | `CharacterEditor.PreviewPartsAvailable` | Mods' body parts and hidden regions on that figure |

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
- **Automatic cleanup**: every `CharacterEditor.SetPreview` and `SetPreviewShape` entry clears automatically as soon as the creator or barber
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
    A server the player only joined takes the whole draft too, since 0.2.0-dev.33.42
    ([below](#a-draft-on-a-server-the-player-joined)). The figure wears the draft's parts, also those of a
    preset ([since 0.2.0-dev.33.42](#body-parts-in-the-preview-since-020-dev3342)).

### Body shape in the preview (since 0.2.0-dev.33.42)

[Tests only; not yet seen in the game]

The figure takes the staged draft's [`CharacterLook.Shape`](appearance.md#body-shape) at once: height, width and proportions.
So a slider needs no more than `SetDraft`:

```csharp
void SetLegs(float length)
{
    if (!CharacterEditor.Available || CharacterEditor.CurrentLook is not { } look) return;
    var parts = look.Shape.Proportions ?? new BodyProportions();
    CharacterEditor.SetDraft(look with { Shape = look.Shape with { Proportions = parts with { Legs = new(length, 1f) } } });
}
```

- **Which call does what:** `SetDraft` stages a shape and shows it. `SetPreviewShape(shape)` only shows one, on the inventory and
  character pages too, and stages nothing. `SetPreview(look)` shows a whole look with the shape that look was given.
- **Who wins:** `SetPreviewShape`, then `SetPreview`, then the draft, then the character's own shape. Of two mods, the one that
  called last.
- **Where a slider starts.** At the barber, `CurrentLook.Shape` shows the last known size or the game's size until it arrives.
  Copying the look keeps the size. Setting `Shape = BodyShape.Normal` resets it, even while the client is still waiting.
- **When it goes.** Finishing or cancelling clears the preview. Leaving the inventory pages or the world clears it too.
  A call to `SetPreviewShape` after the screen closes does nothing. Pass null to remove your own preview.
  Unloading a mod clears its preview and keeps the player's draft. Switching body type keeps the shape.
- **The inventory, character and tinting pages** show the player's own shape, also when a server's mod set it. The journal
  doesn't: its figure can be somebody else.
- **Not covered:** the character select screen in the main menu, and `Ui.CreateCharacterPreview`. The game's camera doesn't
  move back for a tall figure.
- Kiln accepts every positive finite factor. The preview tests cover ordinary sizes around 0.5 to 2 times the game's.
  Beyond that, the figure can leave the picture or its joints can look wrong. Kiln logs a warning. The bone renderer
  skips factors above 1,000 and the preview uses the game's height above 1,000. These drawing limits leave the saved size intact.

### Body parts in the preview (since 0.2.0-dev.33.42)

[Tests only; not yet seen in the game]

The figure wears the parts of the staged draft: the body's slots, [parts in places](../modding/cosmetics.md) and hidden
regions. A slider that swaps a part needs only `SetDraft`. To show one without staging it, preview a look:

```csharp
void Hover(LookItemRef? chest)
{
    if (!CharacterEditor.PreviewAvailable || CharacterEditor.CurrentLook is not { } look) return;
    if (!CharacterEditor.PreviewPartsAvailable) return;  // the figure keeps the game's body here
    if (chest is { } part) CharacterEditor.SetPreview(look.WithPart(BodyPartSlot.Chest, part));
    else CharacterEditor.ClearPreview();
}
```

- The figure shows `SetPreview(look)` or the draft over what the character wears now. A staged preset or another body
  picked in the game's list replaces the character's own parts. After Apply, the inventory shows the accepted look.
- **With nothing staged** the barber shows the parts the character has. The inventory, character and tinting pages always do.
- **Same rules as in the world:** a worn helmet or chestpiece hides what it hides there, and sizes, fits, materials and skin
  colours apply. Until a model is loaded, the game's own part shows. A model made for
  another skeleton is turned away as in the world.
- Reloading a mod clears its temporary preview and keeps the player's draft. Closing the screen ends the preview.
- **It is a picture on this player's screen.** Nothing is sent, and Kiln has no rule about what may be shown. The server
  decides on Apply, as before.
- **Not covered:** parts bound to bones of a mod's own, the journal's figure and the character list of the main menu. A free
  hair colour shows the game's nearest one. On client 26430625 `PreviewPartsAvailable` is `false`.
- On an older Kiln the figure keeps the game's body; the parts show in the world once applied.

### A draft on a server the player joined

[Tests only; not yet seen in the game]

With Kiln 0.2.0-dev.33.42 or newer on both sides, the server gets the whole draft when the barber is applied: the shape,
custom parts, and a mod's preset, styles and colours. It is one `Barber` change, asked of the same handlers as on a hosted
world.

```csharp
if (!CharacterEditor.KeepsWholeDraft)
    Log.Info("This server keeps only what the game itself has at the barber.");
```

| Server | What it keeps | `KeepsWholeDraft` |
|---|---|---|
| hosted world, or the creator | everything | true |
| joined, Kiln 0.2.0-dev.33.42 or newer | everything it knows and its mods allow | true |
| joined, an older Kiln or no Kiln | the game's own fields | false |

- **The server decides.** It asks each mod content's unlock rule, also for one the drafting mod set itself: a client's word
  is no grant. A refused field stays as it was and the rest applies. To give a locked style, let the rule allow that player.
- **What it leaves out:** contents of mods it doesn't have, the game's own contents named in Kiln's half (the game's barber sends
  those), and hidden body regions.
- The server accepts one draft of up to 32 KiB per announced visit, at most once a second, for the sender's own living character.
  The game gives the server no way to confirm that the player is standing at a barber.
- A zero, negative or non-finite size factor leaves the previous shape in place. The server logs it and keeps the other choices.
- **Timing:** the game's half can come first. The server then waits up to three seconds for the rest, so there is one change.
  If the connection is lost before the draft arrives, the character keeps the look it had, or gets the game's half alone.

### Choosing size limits in a server mod

The [`CharacterLookChangingEvent`](appearance.md#events) handler sees the requested shape before Kiln saves or sends it.
This example keeps the player's height between two values your mod picks. Other choices, including hair and colours, stay.
Set `e.Canceled = true` instead to refuse the entire change.

```csharp
Events.On<CharacterLookChangingEvent>(e =>
{
    if (e.Source != LookChangeSource.Barber) return;
    var shape = e.Look.Shape;
    var height = Math.Clamp(shape.Height, 0.75f, 1.5f);
    e.Look = e.Look with { Shape = shape with { Height = height } };
});
```

## Mods' presets in the game's own list (since 0.2.0-dev.33.42)

[Tests only; not yet seen in the game]

A [`characterPresets`](appearance.md#mod-looks) block with `"inCreator": true` is also a tile in the first tab of the game's
character creator and barber, after the game's own. Nothing else is needed: no code, no tab of your own. An example with a head
of its own is in [cosmetics.md](../modding/cosmetics.md#a-face-in-the-games-own-list-since-020-dev3342).

- **Picking it** does what one of the game's tiles does, with the values of the preset's `base`, and the block's own fields over
  them: body type, voice, hair, beard, colours, `parts` and `places`. The figure shows it at once. The tile is marked as chosen, also
  when the character comes back to the barber, and stays marked after a change of hair or colour. Cancelling, resetting and going back work as with the
  game's tiles.
- **The picture** is the block's `preview`: upright, 2 wide to 3 high, best at 512 x 768 (at most 1024 x 1024). Kiln cuts
  another shape to 2:3 around its middle. Without one, the tile shows the base's picture with the preset's name on it.
- **The order** is the same every time: by mod, then by the order in the block file.
- **The tab holds 64 tiles** with the game's own. What doesn't fit has no tile and is named in one warning in the log. Mods'
  own pickers still have it.
- **Reloading or removing a mod** while the screen is open changes the list. If the chosen tile goes, the base's is marked.

**What is saved.** The game's own bytes always hold the base: the page, the change it sends, the character and the save
never contain an id of a mod's. The preset itself is in Kiln's layer, like every [mod look](appearance.md#mod-looks). A character that visits a world
without the mod shows the base there and has its face back in a world with it.

| Where | Tile | Kept |
|---|---|---|
| creator | yes | with the new character, for every Kiln world |
| barber, hosted world | yes | yes |
| barber, joined server with Kiln 0.2.0-dev.33.42 or newer | the presets that server has too | yes |
| barber, joined server with an older Kiln or none | no | - |
| client build 26430625, a build Kiln hasn't checked, a client with an older Kiln | no | - |

A player without Kiln sees the base's face. One with Kiln but without the mod's files sees the colours and styles they can draw, and the
game's part where a model is missing.

**Locked tiles.** A preset whose [`unlock`](appearance.md#mod-looks) says no is drawn with the game's lock and can't be picked. The page has no room for a reason.

- In the creator there is no character to ask about yet: every rule but `always` locks the tile.
- At the barber the server's rule decides, in a hosted world and on a joined server. It is asked again every ten
  seconds, so a fresh unlock can take that long to show. The server asks again when the choice arrives.
- An allowed preset brings the styles and colours it names, also those with `"unlock": "mods"`. Picked alone they stay locked.

`CharacterEditor.PresetTiles` lists the presets that have a tile now, and `CharacterPresetInfo.InCreator` says whether a preset asks for
one:

```csharp
void LogTiles()
{
    if (!CharacterEditor.PresetTilesAvailable) return;
    foreach (var preset in CharacterEditor.PresetTiles) Log.Info($"{preset.DisplayName} is in the game's own list");
}
```

`CharacterEditor.CurrentLook` names the picked preset, and the server's `CharacterLookChangingEvent` handlers can refuse it, as with any
choice at the barber. The main menu's character list and the journal draw the base's face.

If no preset asks for a tile, Kiln leaves the game's list alone and sends nothing.

## Not proven yet

This service is built from static reverse engineering of the game (`docs/re/character-editor-creator.md`) and unit
tests; it has not yet run in a live client. Until it has:

- The tab bar, option grid and camera framing of Kiln tabs, how the game redraws a page after `SetDraft`, and the
  3D preview overrides are unverified on screen.
- The close detection is a heuristic: the barber counts as closed after 3 UI frames without its page and the creator
  after 60 frames without its page (when the game's finish or cancel was not seen).
- The body shape on the preview: its look on the figure, the hands and feet at the edge of the picture, and how fast it
  follows a slider.
- Body parts on the preview: how soon a part's model is there, the seams beside the game's own parts, and the change
  between the creator's characters.
- A whole draft on a joined server, with a real connection between the two.
- Mods' presets as tiles: their pictures and names on screen, scrolling to the chosen one, and picking with a controller.
- It is qualified on client builds 27054636 to 27410447; on 26430625 and any unmeasured build the service is off
  (`Available`, `NativeTabsAvailable` and `PreviewAvailable` stay `false`).
