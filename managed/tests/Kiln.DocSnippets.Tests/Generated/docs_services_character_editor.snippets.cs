// Made by tools/docs-site/snippets.py from docs/kiln/services/character-editor.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_character_editor_1
{
    public sealed partial class Snippet : Mod
    {
#line 43 "docs/kiln/services/character-editor.md"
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
#line default
    }
}

namespace DocSnippets.docs_services_character_editor_2
{
    public sealed partial class Snippet : Mod
    {
#line 73 "docs/kiln/services/character-editor.md"
[Command("mirrors", Description = "makes the mirrors around you work as a barber")]
void Mirrors(CommandContext c)
{
    if (!Capabilities.Is("spawn.entities") || !World.TryGetPosition(c.Source.Player, out var here)) return;
    foreach (var mirror in Spawn.FindByName("Furniture_Castle_Mirror", here, radius: 30))
        Offers.TryAdd(mirror, "Change your looks", 0, a => _ = OpenFor(a.Player), out _);
}

async Task OpenFor(EntityId player)
{
    var result = await CharacterEditor.Open(player);
    if (!result.Opened) Log.Info($"{player}: {result.Reason}");
}
#line default
    }
}

namespace DocSnippets.docs_services_character_editor_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 93 "docs/kiln/services/character-editor.md"
var mine = await CharacterEditor.Open();
if (!mine.Opened) Log.Info(mine.Reason ?? "");
#line default
        }
    }
}

namespace DocSnippets.docs_services_character_editor_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 146 "docs/kiln/services/character-editor.md"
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
#line default
        }
    }
}

namespace DocSnippets.docs_services_character_editor_5
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 188 "docs/kiln/services/character-editor.md"
if (CharacterEditor.PreviewAvailable)
{
    CharacterEditor.SetPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Color.Cyan)));
}

if (CharacterEditor.Available && CharacterEditor.CurrentLook is { } cur)
{
    var hair = CharacterCatalog.HairColors[0].Id;
    CharacterEditor.SetDraft(cur with { HairColor = hair, BeardColor = hair });
}
#line default
        }
    }
}

namespace DocSnippets.docs_services_character_editor_6
{
    public sealed partial class Snippet : Mod
    {
#line 246 "docs/kiln/services/character-editor.md"
void SetLegs(float length)
{
    if (!CharacterEditor.Available || CharacterEditor.CurrentLook is not { } look) return;
    var parts = look.Shape.Proportions ?? new BodyProportions();
    CharacterEditor.SetDraft(look with { Shape = look.Shape with { Proportions = parts with { Legs = new(length, 1f) } } });
}
#line default
    }
}

namespace DocSnippets.docs_services_character_editor_7
{
    public sealed partial class Snippet : Mod
    {
#line 279 "docs/kiln/services/character-editor.md"
void Hover(LookItemRef? chest)
{
    if (!CharacterEditor.PreviewAvailable || CharacterEditor.CurrentLook is not { } look) return;
    if (!CharacterEditor.PreviewPartsAvailable) return;  // the figure keeps the game's body here
    if (chest is { } part) CharacterEditor.SetPreview(look.WithPart(BodyPartSlot.Chest, part));
    else CharacterEditor.ClearPreview();
}
#line default
    }
}

namespace DocSnippets.docs_services_character_editor_8
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 309 "docs/kiln/services/character-editor.md"
if (!CharacterEditor.KeepsWholeDraft)
    Log.Info("This server keeps only what the game itself has at the barber.");
#line default
        }
    }
}

namespace DocSnippets.docs_services_character_editor_9
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 336 "docs/kiln/services/character-editor.md"
Events.On<CharacterLookChangingEvent>(e =>
{
    if (e.Source != LookChangeSource.Barber) return;
    var shape = e.Look.Shape;
    var height = Math.Clamp(shape.Height, 0.75f, 1.5f);
    e.Look = e.Look with { Shape = shape with { Height = height } };
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_character_editor_10
{
    public sealed partial class Snippet : Mod
    {
#line 390 "docs/kiln/services/character-editor.md"
void LogTiles()
{
    if (!CharacterEditor.PresetTilesAvailable) return;
    foreach (var preset in CharacterEditor.PresetTiles) Log.Info($"{preset.DisplayName} is in the game's own list");
}
#line default
    }
}
