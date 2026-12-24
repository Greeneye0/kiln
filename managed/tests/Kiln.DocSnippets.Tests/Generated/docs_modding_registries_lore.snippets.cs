// Made by tools/docs-site/snippets.py from docs/kiln/modding/registries/lore.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_registries_lore_1
{
    using static DocSnippets.docs_modding_registries_lore_1.Stubs;
    internal static class Stubs
    {
        public static Kiln.Registry.RegistryStage stage => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 57 "docs/kiln/modding/registries/lore.md"
stage.Lore.SetTexts(RegistryId.Game("lore_1a2b3c4d"), new RegistryTexts
{
    Name = new() { ["en"] = "A new title", ["de"] = "Ein neuer Titel" },
    Description = "The new text.\nIt may be as long as you like.",
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_registries_lore_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 67 "docs/kiln/modding/registries/lore.md"
if (!Capabilities.Is("kiln.registry.live")) return;   // changes while running need it
var change = Registries.Change(stage => stage.Lore.SetTexts(RegistryId.Game("lore_1a2b3c4d"),
    new RegistryTexts { Description = "The door is open now." }));
if (!change.Result.Ok) Log.Warn($"lore: {change.Result.Reason}");
// later
var back = change.Revert();
if (!back.Ok) Log.Warn($"lore: {back.Reason}");
#line default
        }
    }
}

namespace DocSnippets.docs_modding_registries_lore_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 86 "docs/kiln/modding/registries/lore.md"
await LoreNotes.LoadAsync();                          // the game's texts, in the player's language
foreach (var note in LoreNotes.Find("Flame"))         // or LoreNotes.All()
    Log.Info($"{note.Id} | {note.Collection} | {note.DisplayName}");

var one = LoreNotes.Get(RegistryId.Game("lore_1a2b3c4d"));
Log.Info($"{one.Title} (the game's: {one.OriginalTitle}; changed by: {one.TitleChangedBy ?? "nobody"})");
#line default
        }
    }
}

namespace DocSnippets.docs_modding_registries_lore_4
{
    using Kiln;
    using Kiln.Registry;
#line 103 "docs/kiln/modding/registries/lore.md"



public sealed class MyLoreMod : Mod
{
    public override void OnLoad()
    {
        _ = LoreNotes.LoadAsync();                    // reads the game's texts in the background
        Commands.Register("notes", command =>
        {
            foreach (var note in LoreNotes.All())
                Log.Info($"{note.Id} | {note.Collection} | {note.DisplayName}");
            command.Reply("The list is in kiln.log.");
        });
    }

    public override void OnRegistry(RegistryContext context)
    {
        if (!Registries.Available || context.EntryPoint != RegistryEntryPoint.GameStart) return;
        Registries.For(context).Alter(stage => stage.Lore.SetTexts(RegistryId.Game("lore_1a2b3c4d"),
            new RegistryTexts { Name = "A new title", Description = "The new text." }));
    }
}
#line default
}
