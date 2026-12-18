// SPDX-License-Identifier: MIT
// Character looks: a character's look read, changed by name, tinted, customized with body parts and watched
// (docs/kiln/services/appearance.md).
//   /look                              your look by name: preset, body, skin, hairstyle, custom parts and colours
//   /look preset <name>                one of the game's presets ("Preset 07" or "7"), applied as the creator's tile does
//   /look part [slot] [name|none|default]
//                                      list parts, equip a mod or game body part, hide a slot ("none"), or revert ("default")
//   /look skin <#rrggbb>               a skin tint of any colour, over the game's skin colour; /look skin off ends it
//   /look hair <#rrggbb>               a hair and beard colour of any colour; /look hair off ends it
//   /look lock                         the barber's changes to your look are undone until /look lock again
// What to take from it: Appearance.Of and Appearance.Set read and write the look every player sees, and CharacterCatalog
// turns names into the game's and mods' ids. BodyPartBlock declares custom humanoid body parts on the existing player rig
// (here reusing game models, no new art) and puts them in CharacterCatalog; Appearance.Set carries them in Kiln's look
// overlay while keeping the game's 38 bytes vanilla-valid for players without Kiln. A tint of any colour is a visual
// override (VisualSlot.Skin, VisualSlot.Hair) that lasts while the mod holds it. Every change of a look comes through
// CharacterLookChangingEvent first, the barber's too: a handler can edit it or cancel it.
using System.Globalization;
using Kiln;

namespace CharacterLooks;

public sealed class CharacterLooksMod : Mod
{
    // Players who asked for their look to be locked. Kept for the session: a lock of the mod's, not saved.
    private readonly HashSet<EntityId> _locked = [];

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
    }

    [Command("look", Description = "your look: no argument shows it; preset <name>, part [slot] [name|none|default], skin <#rrggbb|off>, hair <#rrggbb|off>, or lock")]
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
                if (look.Parts.Count > 0)
                    c.Reply("  parts: " + string.Join(", ", look.Parts.Select(kv => $"{kv.Key}={(kv.Value.IsNone ? "hidden" : kv.Value.DisplayName)}")));
                break;
            case "preset":
                // FindPreset takes the name, the creator's number or the id. An unknown name is answered with the choices.
                var preset = CharacterCatalog.FindPreset(value ?? "") ?? throw new CommandException(
                    $"no preset named '{value}': one of {string.Join(", ", CharacterCatalog.Presets.Where(p => p.Offered).Select(p => p.Number))}");
                // Set says no when a handler of CharacterLookChangingEvent (another mod's, or this one's lock) canceled it.
                c.Reply(Appearance.Set(me, look.WithPreset(preset.Id)) ? $"you are now {preset.DisplayName} ({preset.Body})" : "the change was refused");
                break;
            case "part":
                Part(c, me, look, value);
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
                throw new CommandException("/look, /look preset <name>, /look part [slot] [name|none|default], /look skin <#rrggbb|off>, /look hair <#rrggbb|off> or /look lock");
        }
    }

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
