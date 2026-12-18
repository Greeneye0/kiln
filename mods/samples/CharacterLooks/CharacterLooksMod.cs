// SPDX-License-Identifier: MIT
// Character looks: a character's look read, changed by name, tinted, watched, and previewed in a native creator/barber
// tab (docs/kiln/services/appearance.md, docs/kiln/services/character-editor.md).
//   /look                    your look by name: preset, body, skin, hairstyle and the colours
//   /look preset <name>      one of the game's presets ("Preset 07" or "7"), applied as the creator's preset tile applies it
//   /look skin <#rrggbb>     a skin tint of any colour, over the game's skin colour; /look skin off ends it
//   /look hair <#rrggbb>     a hair and beard colour of any colour; /look hair off ends it
//   /look lock               the barber's changes to your look are undone until /look lock again
// Client creator & barber: adds a native "Looks" tab with colour swatches, quick preset tiles, a tint strength slider,
// a new-proportions toggle, and a reset button driving 3D draft preview and live draft edits.
// What to take from it: Appearance.Of and Appearance.Set read and write the look every player sees, and CharacterCatalog
// turns names into the game's ids. A tint of any colour is not part of the look: it is a visual override (VisualSlot.Skin,
// VisualSlot.Hair) that lasts while the mod holds it, here until the player leaves or the server stops. Every change of a
// look comes through CharacterLookChangingEvent first, the barber's too: a handler can edit it or cancel it. In the
// creator and barber, CharacterEditor.SetPreview only shows a look on the model, while CharacterEditor.SetDraft changes
// the draft the player will apply; the tab is set again after each callback to show the new selection.
using System.Globalization;
using Kiln;

namespace CharacterLooks;

public sealed class CharacterLooksMod : Mod
{
    private const string EditorTabId = "character-looks.studio";

    private static readonly (string Name, Color Color)[] SkinTints =
    [
        ("Ember", Color.FromRgba(0xd96b43ff)),
        ("Frost", Color.FromRgba(0x7cb8d9ff)),
        ("Moss", Color.FromRgba(0x7ca66cff)),
        ("Moon", Color.FromRgba(0xc8bed9ff)),
        ("Gold", Color.FromRgba(0xe6b45eff)),
        ("Ash", Color.FromRgba(0x8a8a92ff)),
    ];

    // Players who asked for their look to be locked. Kept for the session: a lock of the mod's, not saved.
    private readonly HashSet<EntityId> _locked = [];

    // Client-side UI state for the native creator/barber tab.
    private int _selectedTint = -1;
    private int _selectedHair = -1;
    private int _selectedPreset = -1;
    private float _tintStrength = 100f;
    private bool _newProportions = true;
    private EditorImage? _tabIcon;
    private IDisposable? _tabHandle;

    public override void OnLoad()
    {
        Log.Info($"character-looks: tints {(Visuals.ColorsAvailable ? "available" : $"not available ({Capabilities.Why(Visuals.ColorsCapability)})")}");
        if (CharacterEditor.NativeTabsAvailable)
        {
            _tabIcon = EditorImage.FromSolid(24, 24, Color.FromRgba(0xe6b45eff));
            PublishEditorTab();
            Log.Info("character-looks: registered native creator/barber tab");
        }
    }

    public override void OnUnload()
    {
        _tabHandle?.Dispose();
        _tabHandle = null;
    }

    // ---- Native creator & barber tab (client) ----

    [Subscribe]
    private void OnEditorOpened(CharacterEditorOpenedEvent e)
    {
        _selectedTint = -1;
        _selectedHair = -1;
        _selectedPreset = -1;
        _tintStrength = 100f;
        _newProportions = e.Look.NewProportions;
        if (CharacterEditor.NativeTabsAvailable) PublishEditorTab();
        Log.Info($"character-looks: {e.Mode} opened ({e.Look.DisplayName})");
    }

    [Subscribe]
    private void OnEditorFinished(CharacterEditorFinishedEvent e) =>
        Log.Info($"character-looks: {e.Mode} {(e.Applied ? "finished" : "cancelled")} ({e.Look.DisplayName})");

    private void PublishEditorTab()
    {
        var hairSwatches = CharacterCatalog.HairColors.Take(8)
            .Select(c => new EditorSwatch(c.Swatch, c.DisplayName))
            .ToArray();
        var presetTiles = CharacterCatalog.Presets.Where(p => p.Offered).Take(4)
            .Select(p => new EditorTile(p.DisplayName, CharacterCatalog.Color(p.Skin)?.Swatch ?? Color.Gray))
            .ToArray();

        var tab = new EditorTab(
            Id: EditorTabId,
            Title: "Looks",
            Modes: CharacterEditorShow.Both,
            Order: 10,
            Icon: CharacterEditorTabIcon.HairColor,
            IconImage: _tabIcon,
            Camera: CharacterEditorCamera.Head,
            Rows:
            [
                new EditorLabelRow("header", "Character Looks Studio"),
                new EditorSwatchesRow(
                    Id: "skin-tints",
                    Label: "Preview Skin Tint",
                    Swatches: SkinTints.Select(t => new EditorSwatch(t.Color, t.Name)).ToArray(),
                    SelectedIndex: _selectedTint,
                    Columns: 6,
                    OnSelect: OnSelectSkinTint),
                new EditorSliderRow(
                    Id: "tint-strength",
                    Label: "Tint Strength (%)",
                    Min: 10f,
                    Max: 100f,
                    Value: _tintStrength,
                    Step: 10f,
                    Color: Color.Orange,
                    OnChange: OnTintStrengthChanged),
                new EditorSwatchesRow(
                    Id: "hair-colors",
                    Label: "Hair Colour",
                    Swatches: hairSwatches,
                    SelectedIndex: _selectedHair,
                    Columns: 8,
                    OnSelect: OnSelectHairColor),
                new EditorTilesRow(
                    Id: "quick-presets",
                    Label: "Quick Presets",
                    Tiles: presetTiles,
                    SelectedIndex: _selectedPreset,
                    Columns: 4,
                    TileAspect: 1.0f,
                    OnSelect: OnSelectPreset),
                new EditorToggleRow(
                    Id: "new-proportions",
                    Label: "New Proportions",
                    Checked: _newProportions,
                    OnToggle: OnToggleProportions),
                new EditorButtonRow(
                    Id: "reset-preview",
                    Label: "Clear 3D Preview",
                    OnClick: OnResetPreview),
            ]);

        _tabHandle = CharacterEditor.SetTab(tab);
    }

    private void OnSelectSkinTint(int index)
    {
        if (index < 0 || index >= SkinTints.Length) return;
        _selectedTint = index;
        ApplySkinTintPreview();
        PublishEditorTab();
    }

    private void OnTintStrengthChanged(float value)
    {
        _tintStrength = value;
        if (_selectedTint >= 0) ApplySkinTintPreview();
        PublishEditorTab();
    }

    private void ApplySkinTintPreview()
    {
        if (!CharacterEditor.PreviewAvailable || _selectedTint < 0 || _selectedTint >= SkinTints.Length) return;
        var baseColor = SkinTints[_selectedTint].Color;
        var t = Math.Clamp(_tintStrength / 100f, 0f, 1f);
        var blended = new Color(
            (byte)Math.Clamp(255 - (int)((255 - baseColor.R) * t), 0, 255),
            (byte)Math.Clamp(255 - (int)((255 - baseColor.G) * t), 0, 255),
            (byte)Math.Clamp(255 - (int)((255 - baseColor.B) * t), 0, 255));
        CharacterEditor.SetPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(blended)));
    }

    private void OnSelectHairColor(int index)
    {
        var list = CharacterCatalog.HairColors;
        if (index < 0 || index >= list.Count) return;
        _selectedHair = index;
        if (CharacterEditor.CurrentLook is { } cur)
            CharacterEditor.SetDraft(cur with { HairColor = list[index].Id, BeardColor = list[index].Id });
        PublishEditorTab();
    }

    private void OnSelectPreset(int index)
    {
        var presets = CharacterCatalog.Presets.Where(p => p.Offered).Take(4).ToArray();
        if (index < 0 || index >= presets.Length) return;
        _selectedPreset = index;
        if (CharacterEditor.CurrentLook is { } cur)
            CharacterEditor.SetDraft(cur.WithPreset(presets[index].Id));
        PublishEditorTab();
    }

    private void OnToggleProportions(bool enabled)
    {
        _newProportions = enabled;
        if (CharacterEditor.CurrentLook is { } cur)
            CharacterEditor.SetDraft(cur with { NewProportions = enabled });
        PublishEditorTab();
    }

    private void OnResetPreview()
    {
        _selectedTint = -1;
        CharacterEditor.ClearPreview();
        PublishEditorTab();
    }

    // ---- Server chat commands & barber look events ----

    [Command("look", Description = "your look: no argument shows it; preset <name>, skin <#rrggbb|off>, hair <#rrggbb|off>, or lock")]
    private void Look(CommandContext c, string? what = null, [Greedy] string? value = null)
    {
        if (!c.Source.IsPlayer) throw new CommandException("/look changes the look of the player who types it");
        var me = c.Source.Player;
        // Null until the player's character is in the world (a moment after they join).
        var look = Appearance.Of(me) ?? throw new CommandException("your look can't be read yet: try again in a moment");
        switch (what?.ToLowerInvariant())
        {
            case null:
                c.Reply(look.DisplayName);
                c.Reply($"  {look.Voice.DisplayName}; beard {look.Beard.DisplayName} ({look.BeardColor.DisplayName}); " +
                        $"{look.Eyes.DisplayName}; {look.EyeBrows.DisplayName}");
                break;
            case "preset":
                // FindPreset takes the name, the creator's number or the id. An unknown name is answered with the choices.
                var preset = CharacterCatalog.FindPreset(value ?? "") ?? throw new CommandException(
                    $"no preset named '{value}': one of {string.Join(", ", CharacterCatalog.Presets.Where(p => p.Offered).Select(p => p.Number))}");
                // Set says no when a handler of CharacterLookChangingEvent (another mod's, or this one's lock) canceled it.
                c.Reply(Appearance.Set(me, look.WithPreset(preset.Id)) ? $"you are now {preset.DisplayName} ({preset.Body})" : "the change was refused");
                break;
            case "skin":
                Tint(c, me, value, VisualSlot.Skin);
                break;
            case "hair":
                // The game draws hair through a colour gradient. Kiln draws a free hair colour with the gradient of the
                // game's hair colour nearest to it (CharacterCatalog.Nearest), so very bright or dark picks come out close.
                Tint(c, me, value, VisualSlot.Hair, VisualSlot.Beard);
                break;
            case "lock":
                var locked = _locked.Add(me);
                if (!locked) _locked.Remove(me);
                c.Reply(locked ? "your look is locked: the barber's changes are undone" : "your look is unlocked");
                break;
            default:
                throw new CommandException("/look, /look preset <name>, /look skin <#rrggbb|off>, /look hair <#rrggbb|off> or /look lock");
        }
    }

    private static void Tint(CommandContext c, EntityId me, string? value, params VisualSlot[] slots)
    {
        // Two switches: visual overrides at all, and their colours. Without them the look still works; only tints are
        // off. (Kiln clients draw body colours when their game build has the taps, visuals.body_colors there.)
        if (!Visuals.Available || !Visuals.ColorsAvailable)
            throw new CommandException($"tints are off on this server ({Capabilities.Why(Visuals.ColorsCapability)})");
        if (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var slot in slots) Visuals.Clear(me, slot);
            c.Reply("the game's colour again");
            return;
        }
        if (Parse(value) is not { } color) throw new CommandException("a colour as #rrggbb, for example #3c7dd9");
        // Every Kiln player sees the override; a player without Kiln sees the game's colour.
        foreach (var slot in slots) Visuals.Set(me, VisualOverride.Recolor(slot, VisualColors.All(color)));
        c.Reply(slots[0] == VisualSlot.Skin
            ? $"skin tinted {value}"
            : $"hair coloured {value} (drawn with the gradient of {CharacterCatalog.Nearest(CharacterColorKind.Hair, color)?.DisplayName})");
    }

    private static Color? Parse(string? text)
    {
        var hex = text?.Trim().TrimStart('#');
        return hex is { Length: 6 } && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)
            ? Color.FromRgba((rgb << 8) | 0xff)
            : null;
    }

    // Before any change: a locked player's barber visit is canceled (the old look goes back). Tick thread.
    [Subscribe]
    private void OnLookChanging(CharacterLookChangingEvent e)
    {
        if (e.Source != LookChangeSource.Barber || !_locked.Contains(e.Character)) return;
        e.Cancel();
        Chat.Tell(e.Character, "your look is locked (/look lock to unlock): the barber's change was undone");
    }

    // After a change: the barber's is told to the player, part by part. A player who joins starts unlocked (entity ids
    // are reused after a player leaves).
    [Subscribe]
    private void OnLookChanged(CharacterLookChangedEvent e)
    {
        if (e.Source == LookChangeSource.Join) _locked.Remove(e.Character);
        if (e.Source != LookChangeSource.Barber || e.Old is not { } old) return;
        var changes = Changes(old, e.Look).ToList();
        if (changes.Count > 0) Chat.Tell(e.Character, $"the barber gave you {string.Join(", ", changes)}");
    }

    private static IEnumerable<string> Changes(CharacterLook old, CharacterLook now)
    {
        if (now.Preset != old.Preset) yield return now.Preset.DisplayName;
        if (now.Hair != old.Hair) yield return now.Hair.DisplayName;
        if (now.Beard != old.Beard) yield return $"beard {now.Beard.DisplayName}";
        if (now.HairColor != old.HairColor) yield return now.HairColor.DisplayName;
        if (now.BeardColor != old.BeardColor) yield return $"beard {now.BeardColor.DisplayName}";
        if (now.Skin != old.Skin) yield return now.Skin.DisplayName;
        if (now.Eyes != old.Eyes) yield return now.Eyes.DisplayName;
        if (now.EyeBrows != old.EyeBrows) yield return now.EyeBrows.DisplayName;
    }
}
