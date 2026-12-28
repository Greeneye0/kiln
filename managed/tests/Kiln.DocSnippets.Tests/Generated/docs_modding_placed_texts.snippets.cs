// Made by tools/docs-site/snippets.py from docs/kiln/modding/placed-texts.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_placed_texts_1
{
    using System.Numerics;
    using Kiln;
#line 13 "docs/kiln/modding/placed-texts.md"



public sealed class SignMod : Mod
{
    public override void OnLoad() => Blocks.Define("hanging-sign", new PropBlock
    {
        Name = "Hanging Sign",
        Visual = new VisualBlock { Like = "Prop_Decoration_T4_Banner_Wall" },
        Placement = new PlacementBlock { On = Surface.Wall },
        Recipe = new RecipeBlock { Needs = { ["Material_T1_Twigs"] = 4 } },
        Texts = [new TextPlace { At = new Vector3(0, 0.3f, 0.04f), Width = 0.8f, Height = 0.35f }],
        OnInteract = new InteractBlock { Prompt = "Write", Write = "text" },
    });
}
#line default
}

namespace DocSnippets.docs_modding_placed_texts_2
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 78 "docs/kiln/modding/placed-texts.md"


TextPlace[] sides =
[
    new TextPlace { Name = "front", At = new Vector3(0, 0.3f, 0.04f), Width = 0.8f, Height = 0.35f, Lines = 2 },
    new TextPlace { Name = "back", At = new Vector3(0, 0.3f, -0.04f), Width = 0.8f, Height = 0.35f, Lines = 2, Facing = new Vector3(0, 0, -1) },
];
// Texts = sides, in the PropBlock
#line default
        }
    }
}

namespace DocSnippets.docs_modding_placed_texts_3
{
    public sealed partial class Snippet : Mod
    {
#line 106 "docs/kiln/modding/placed-texts.md"
public void WriteMenu(EntityId board)
{
    PlacedTexts.Set(board, "[center][b]The Copper Kettle[/b]\n• Bread and cheese\n• [color=#aa3311]Honey cake[/color]\n[right][i]open until dusk[/i]");

    string? typed = PlacedTexts.Get(board);       // with its tags, as it was written
    string? words = PlacedTexts.GetPlain(board);  // "The Copper Kettle\n• Bread and cheese\n..." for a log or a search
}
#line default
    }
}

namespace DocSnippets.docs_modding_placed_texts_4
{
    public sealed partial class Snippet : Mod
    {
#line 126 "docs/kiln/modding/placed-texts.md"
public void Examples(Player player, EntityId sign)
{
    PlacedTextChange set = PlacedTexts.Set(sign, "Smithy\nopen until dusk");
    if (!set.Ok) Log.Info($"not written: {set.Outcome.DisplayName()} ({set.Message})");

    string? text = PlacedTexts.Get(sign);                  // null: nothing stands there
    PlacedTexts.Clear(sign);
    foreach (PlacedText t in PlacedTexts.All()) Log.Info($"{t.Entity} {t.Place}: {t.Plain}");

    // Replace the block's Writers rule so only admins can edit this sign.
    PlacedTexts.Ask(player.Entity, sign, "text", new TextWriteOptions { Title = "Your shop", MayWrite = p => p.IsAdmin });
}
#line default
    }
}

namespace DocSnippets.docs_modding_placed_texts_5
{
    public sealed partial class Snippet : Mod
    {
#line 143 "docs/kiln/modding/placed-texts.md"
[Subscribe]
public void OnWriting(PlacedTextChangingEvent e)
{
    // Plain: the words without the tags, so that "ht[b][/b]tp" is found too
    if (e.Plain.Contains("http", StringComparison.OrdinalIgnoreCase))
    {
        e.Reason = "No links on signs.";
        e.Cancel();
    }
}

[Subscribe]
public void OnWritten(PlacedTextChangedEvent e) => Log.Info($"{e.Player} wrote \"{e.Plain}\" on {e.Entity} (it said \"{e.Old}\")");
#line default
    }
}
