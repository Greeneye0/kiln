// SPDX-License-Identifier: MIT
// Character looks: a character's look read, changed by name, tinted, customized with body parts, watched, and previewed
// in a native creator/barber tab (docs/kiln/services/appearance.md, docs/kiln/services/character-editor.md).
//   /look                    your look by name: preset, body, skin, hairstyle, custom parts and the colours
//   /look preset <name>      a preset: the game's ("Preset 07" or "7") or a mod's ("tiefling", "character-looks:elf"),
//                            applied as the creator's preset tile applies it
//   /look races              the mods' presets by group, with the sample's own data (blocks/races.json)
//   /look part [slot] [name|none|default]
//                            list parts, equip a mod or game body part, hide a slot ("none"), or revert ("default")
//   /look skin <#rrggbb>     a skin tint of any colour, over the game's skin colour; /look skin off ends it
//   /look hair <#rrggbb>     a hair and beard colour of any colour; /look hair off ends it
//   /look lock               the barber's changes to your look are undone until /look lock again
//   /look height 1.2         your body 1.2 times as tall (width, labels, colliders, step and camera follow unless set);
//                            /look width|labels|colliders|step|camera <factor|off> changes one part (width is kept but not
//                            drawn yet), /look size off resets all
// Client creator & barber: adds a native "Looks" tab with colour swatches, quick preset tiles, a tint strength slider,
// a new-proportions toggle, and a reset button driving 3D draft preview and live draft edits. The swatches and tiles list a
// few of the game's, then the mods' (blocks/races.json's hair colours and races): a mod's colour or race picked there goes
// into Kiln's look overlay when the player applies it, and the character keeps the rest of its look (parts, size).
// What to take from it: Appearance.Of and Appearance.Set read and write the look every player sees, and CharacterCatalog
// turns names into the game's and mods' ids. A tint of any colour is not part of the look: it is a visual override
// (VisualSlot.Skin, VisualSlot.Hair) that lasts while the mod holds it, here until the player leaves or the server stops.
// Every change of a look comes through CharacterLookChangingEvent first, the barber's too: a handler can edit it or cancel it.
// A mod's looks in data (blocks/races.json: colours, presets, a hairstyle) are listed by CharacterCatalog after the game's and
// named like them; Kiln keeps them in its look overlay, and players without Kiln see each one's vanilla base.
// BodyPartBlock declares custom humanoid body parts on the existing player rig (here reusing game models, no new art) and
// puts them in CharacterCatalog; Appearance.Set carries them in the same look overlay while the game's 38 bytes stay
// vanilla-valid for players without Kiln.
// A body shape (CharacterBody, BodyShape) is part of the look too, kept in Kiln's look layer: Kiln clients draw it with
// worn gear, held items, labels and the local 3C camera following; the server scales colliders and step height without
// writing the game's transform scale, so players without Kiln still draw the game's size.
// In the creator and barber, CharacterEditor.SetPreview only shows a look on the model, while CharacterEditor.SetDraft
// changes the draft the player will apply; the tab is set again after each callback to show the new selection.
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
        // Two sample custom body parts reusing game models (no new art). Registered in CharacterCatalog automatically.
        Blocks.Define("elder-chest", new BodyPartBlock
        {
            Name = "Elder Chest",
            Description = "Sample custom chest body part reusing the elder torso model.",
            Part = BodyPartSlot.Chest,
            Look = new WornLook { Like = "VC_Body_Chest_Male_04_elder" },
        });
        Blocks.Define("elder-hands", new BodyPartBlock
        {
            Name = "Elder Hands",
            Description = "Sample custom hands body part reusing the elder hands model.",
            Part = BodyPartSlot.Hands,
            Look = new WornLook { Like = "VC_Body_Hands_Male_04_elder" },
        });
        Log.Info($"character-looks: tints {(Visuals.ColorsAvailable ? "available" : $"not available ({Capabilities.Why(Visuals.ColorsCapability)})")}, " +
                 $"body parts {(Visuals.BodyPartsAvailable ? "available" : $"not available ({Capabilities.Why(Visuals.BodyPartsCapability)})")}");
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
        var hairSwatches = TabHairColors()
            .Select(c => new EditorSwatch(c.Swatch, c.DisplayName))
            .ToArray();
        var presetTiles = TabPresets()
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

    // The tab's hair swatches and preset tiles: a few of the game's, then the mods' (the sample's ash-blond, tiefling and
    // elf). A colour only mods may give (night-hair: unlock "mods") is left out, as Kiln's own pickers leave it out.
    private static CharacterColorInfo[] TabHairColors() =>
    [
        .. CharacterCatalog.HairColors.Where(c => !c.IsMod).Take(6),
        .. CharacterCatalog.HairColors.Where(c => c.IsMod && c.Unlock is not { IsModOnly: true }).Take(2),
    ];

    private static CharacterPresetInfo[] TabPresets() =>
    [
        .. CharacterCatalog.Presets.Where(p => p.Offered).Take(2),
        .. CharacterCatalog.Presets.Where(p => p.IsMod).Take(2),
    ];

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
        var list = TabHairColors();
        if (index < 0 || index >= list.Length) return;
        _selectedHair = index;
        if (CharacterEditor.CurrentLook is { } cur)
            CharacterEditor.SetDraft(cur with { HairColor = list[index].Id, BeardColor = list[index].Id });
        PublishEditorTab();
    }

    private void OnSelectPreset(int index)
    {
        var presets = TabPresets();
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

    [Command("look", Description = "your look: no argument shows it; preset <name>, races, part [slot] [name|none|default], " +
                                   "skin <#rrggbb|off>, hair <#rrggbb|off>, height|width|labels|colliders|step|camera <factor|off>, " +
                                   "size off, or lock")]
    private void Look(CommandContext c, string? what = null, [Greedy] string? value = null)
    {
        if (!c.Source.IsPlayer) throw new CommandException("/look changes the look of the player who types it");
        var me = c.Source.Player;
        // Null until the player's character is in the world (a moment after they join).
        var look = Appearance.Of(me) ?? throw new CommandException("your look can't be read yet: try again in a moment");
        var part = what?.ToLowerInvariant();
        switch (part)
        {
            case null:
                c.Reply(look.DisplayName);
                c.Reply($"  {look.Voice.DisplayName}; beard {look.Beard.DisplayName} ({look.BeardColor.DisplayName}); " +
                        $"{look.Eyes.DisplayName}; {look.EyeBrows.DisplayName}");
                if (look.Parts.Count > 0)
                    c.Reply("  parts: " + string.Join(", ", look.Parts.Select(kv => $"{kv.Key}={(kv.Value.IsNone ? "hidden" : kv.Value.DisplayName)}")));
                break;
            case "preset":
                // FindPreset takes the name, the creator's number, the id or a mod's block name. An unknown name is answered
                // with the choices.
                var preset = CharacterCatalog.FindPreset(value ?? "") ?? throw new CommandException(
                    $"no preset named '{value}': one of {string.Join(", ", CharacterCatalog.Presets.Where(p => p.Offered || p.IsMod).Select(p => p.IsMod ? p.Block! : p.Number.ToString(CultureInfo.InvariantCulture)))}");
                // Set says no when a handler of CharacterLookChangingEvent (another mod's, or this one's lock) canceled it.
                // A mod's preset gives the look its fields; Kiln splits off what the game's bytes can't hold.
                c.Reply(Appearance.Set(me, look.WithPreset(preset.Id)) ? $"you are now {preset.DisplayName} ({preset.Body}){Traits(preset)}" : "the change was refused");
                break;
            case "races":
                // The mods' presets, by the group each mod gives them ("Race" is this sample's word, not Kiln's).
                var groups = CharacterCatalog.Presets.Where(p => p.IsMod).GroupBy(p => p.Group ?? "(no group)").ToList();
                if (groups.Count == 0) c.Reply("no mod presets are loaded");
                foreach (var g in groups) c.Reply($"{g.Key}: {string.Join(", ", g.Select(p => $"{p.DisplayName} ({p.Block})"))}");
                break;
            case "part":
                Part(c, me, look, value);
                break;
            case "skin":
                Tint(c, me, value, VisualSlot.Skin);
                break;
            case "hair":
                // The game draws hair through a colour gradient image. A free hair colour is drawn with the gradient of the
                // game's hair colour nearest to it (CharacterCatalog.Nearest), so very bright or dark picks come out close.
                Tint(c, me, value, VisualSlot.Hair, VisualSlot.Beard);
                break;
            case "height" or "width" or "labels" or "colliders" or "step" or "camera":
                // Any factor above 0 (Kiln sets no range: a server that wants one edits CharacterLookChangingEvent's Look).
                // Width, labels, colliders, step and camera follow the height until set; "off" lets them follow it again.
                var off = part != "height" && string.Equals(value, "off", StringComparison.OrdinalIgnoreCase);
                var factor = Factor(value);
                if (!off && factor is null) throw new CommandException($"/look {part} <factor>, for example 1.2 (1 is the game's size)");
                var shape = part switch
                {
                    "height" => look.Shape with { Height = factor!.Value },
                    "width" => look.Shape with { Width = factor },
                    "labels" => look.Shape with { Labels = factor },
                    "colliders" => look.Shape with { Colliders = factor },
                    "step" => look.Shape with { Step = factor },
                    _ => look.Shape with { Camera = factor },
                };
                c.Reply(CharacterBody.Set(me, shape) ? $"your size: {shape.DisplayName}" : "the change was refused");
                break;
            case "size":
                if (!string.Equals(value, "off", StringComparison.OrdinalIgnoreCase)) throw new CommandException("/look size off");
                c.Reply(CharacterBody.Reset(me) ? "the game's size again" : "the change was refused");
                break;
            case "lock":
                var locked = _locked.Add(me);
                if (!locked) _locked.Remove(me);
                c.Reply(locked ? "your look is locked: the barber's changes are undone" : "your look is unlocked");
                break;
            default:
                throw new CommandException("/look, /look preset <name>, /look races, /look part [slot] [name|none|default], " +
                                           "/look skin <#rrggbb|off>, /look hair <#rrggbb|off>, " +
                                           "/look height|width|labels|colliders|step|camera <factor|off>, /look size off or /look lock");
        }
    }

    // A preset's own data (blocks/races.json "data"): the mod reads what it put there, here a darkvision range.
    private static string Traits(CharacterPresetInfo preset) =>
        preset.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } d && d.TryGetProperty("darkvision", out var dv)
            ? $"; darkvision {dv}" : "";

    private static void Part(CommandContext c, EntityId me, CharacterLook look, string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
        {
            var mods = CharacterCatalog.AllParts.Where(p => p.IsMod).ToList();
            c.Reply(mods.Count == 0
                ? "no mod body parts registered; use /look part <slot> <name|none|default>"
                : "mod parts: " + string.Join(", ", mods.Select(p => $"{p.Part}:{p.DisplayName} ({p.BlockKey})")));
            return;
        }
        var pieces = args.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (!pieces[0].All(char.IsAsciiLetter) || !Enum.TryParse<BodyPartSlot>(pieces[0], ignoreCase: true, out var slot) ||
            !Enum.IsDefined(slot))
            throw new CommandException($"unknown body part slot '{pieces[0]}': one of {string.Join(", ", Enum.GetNames<BodyPartSlot>())}");
        if (pieces.Length == 1)
        {
            var list = CharacterCatalog.Parts(slot);
            c.Reply($"{slot} ({list.Count}): " + string.Join(", ", list.Take(8).Select(p => p.DisplayName)));
            return;
        }
        var target = pieces[1].Trim();
        if (target.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            c.Reply(BodyParts.Clear(me, slot) ? $"{slot} restored to your preset's default" : "the change was refused");
            return;
        }
        if (target.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            c.Reply(Appearance.Set(me, look.WithPart(slot, LookItemRef.None)) ? $"{slot} hidden" : "the change was refused");
            return;
        }
        var found = CharacterCatalog.FindPart(slot, target)
            ?? throw new CommandException($"no {slot} part named '{target}': try /look part {slot}");
        c.Reply(Appearance.Set(me, look.WithPart(slot, found.Id))
            ? $"{slot} set to {found.DisplayName}"
            : "the change was refused");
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

    private static float? Factor(string? text) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && float.IsFinite(f) && f > 0f ? f : null;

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
