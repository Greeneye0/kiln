// SPDX-License-Identifier: MIT
// Lab only (0.2.0-dev.33.30, lore note texts). Three notes of the game are overwritten:
//  - the journal page game:lore_3fdff011 at the start, from C# (English and German title, a long English text);
//  - game:lore_loresingle_02_grassland_plains_huntressclue_01, a note only an object in the world holds, at the start, from
//    content/lore.json;
//  - the journal page game:lore_8563d047 while the world runs: "/lorelab on", undone by "/lorelab off".
// "/lorelab" answers what LoreNotes reads back for the three. What this cannot show by itself: the note's window in the world
// and the journal page on a game client; a person opens them.
using Kiln;
using Kiln.Registry;

namespace LoreTextsTest;

public sealed class LoreTextsTestMod : Mod
{
    private static readonly RegistryId Page = RegistryId.Game("lore_3fdff011"), Live = RegistryId.Game("lore_8563d047"),
        InWorld = RegistryId.Game("lore_loresingle_02_grassland_plains_huntressclue_01");

    private RegistryChange? _change;

    public override void OnLoad() =>
        Commands.Register("lorelab", Answer, CommandPermission.Everyone, description: "lore-texts-test (lab): /lorelab [on|off]");

    public override void OnRegistry(RegistryContext context)
    {
        if (context.EntryPoint != RegistryEntryPoint.GameStart) return;
        var long20000 = string.Concat(Enumerable.Repeat("A long line of a rewritten note. ", 610)) + "THE END";
        Registries.For(context).Alter(stage => stage.Lore.SetTexts(Page, new RegistryTexts
        {
            Name = new() { ["en"] = "Kiln rewrote this page", ["de"] = "Kiln hat diese Seite neu geschrieben" },
            Description = new() { ["en"] = long20000 },
        }));
    }

    private void Answer(CommandContext context)
    {
        var word = context.ArgText.Trim();
        if (word == "on" && _change is null)
        {
            _change = Registries.Change(stage => stage.Lore.SetTexts(Live, new RegistryTexts
            {
                Name = "Rewritten while playing",
                Description = "This page changed while the world ran.",
            }));
            context.Reply($"lorelab: change {_change.Result.Outcome} {_change.Result.Reason}");
        }
        else if (word == "off" && _change is not null)
        {
            var result = _change.Revert();
            _change = null;
            context.Reply($"lorelab: reverted {result.Outcome} {result.Reason}");
        }
        foreach (var id in new[] { Page, Live, InWorld })
        {
            var line = LoreNotes.TryGet(id, out var note)
                ? $"{id}: \"{note.DisplayName}\" title by {note.TitleChangedBy ?? "game"}, text by {note.TextChangedBy ?? "game"} ({note.Text.Length} characters)"
                : $"{id}: not read ({LoreNotes.UnavailableReason ?? "no such note"})";
            context.Reply(line);
            Log.Info("lore-texts-test: " + line);
        }
    }
}
