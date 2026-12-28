// Made by tools/docs-site/snippets.py from docs/kiln/modding/placed-texts.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_placed_texts_1
{
    using System.Numerics;
    using Kiln;
#line 12 "docs/kiln/modding/placed-texts.md"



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
#line 75 "docs/kiln/modding/placed-texts.md"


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
#line 93 "docs/kiln/modding/placed-texts.md"
public void Examples(Player player, EntityId sign)
{
    PlacedTextChange set = PlacedTexts.Set(sign, "Smithy\nopen until dusk");
    if (!set.Ok) Log.Info($"not written: {set.Outcome.DisplayName()} ({set.Message})");

    string? text = PlacedTexts.Get(sign);                  // null: nothing stands there
    PlacedTexts.Clear(sign);
    foreach (PlacedText t in PlacedTexts.All()) Log.Info($"{t.Entity} {t.Place}: {t.Text}");

    // Replace the block's Writers rule so only admins can edit this sign.
    PlacedTexts.Ask(player.Entity, sign, "text", new TextWriteOptions { Title = "Your shop", MayWrite = p => p.IsAdmin });
}
#line default
    }
}

namespace DocSnippets.docs_modding_placed_texts_4
{
    public sealed partial class Snippet : Mod
    {
#line 110 "docs/kiln/modding/placed-texts.md"
[Subscribe]
public void OnWriting(PlacedTextChangingEvent e)
{
    if (e.Text.Contains("http", StringComparison.OrdinalIgnoreCase))
    {
        e.Reason = "No links on signs.";
        e.Cancel();
    }
}

[Subscribe]
public void OnWritten(PlacedTextChangedEvent e) => Log.Info($"{e.Player} wrote \"{e.Text}\" on {e.Entity} (it said \"{e.Old}\")");
#line default
    }
}
