// Made by tools/docs-site/snippets.py from docs/kiln/modding/character-bones.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_character_bones_1
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 175 "docs/kiln/modding/character-bones.md"
Blocks.Define("braid", new BoneSetBlock
{
    Model = "models/braid.glb",
    Swing = [new ModelChainBlock { RootJoint = "braid_1", TipJoint = "braid_4", BendStiffness = 60 }],
});
Blocks.Define("frill", new BoneSetBlock { Model = "models/frill.glb" });
Blocks.Define("tucked", new BoneClipBlock
{
    Gltf = "models/tucked.glb",
    Bones = new Dictionary<string, float> { ["Legs"] = 1, ["Hips"] = 0.5f },
    While = PlayerStateId.Sneaking,
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_character_bones_2
{
    using static DocSnippets.docs_modding_character_bones_2.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 198 "docs/kiln/modding/character-bones.md"
CharacterBones.Play(player, "open");                                    // the block's weight, speed and fade
CharacterBones.Play(player, "open", new() { Weight = 0.8f, Fade = 0.3f });
CharacterBones.SetPlace(player, "open", 0.5f);                          // held half way: one number, sent only when it changes
CharacterBones.Stop(player, "open");                                    // fades out
foreach (var clip in CharacterBones.Playing(player))
    Log.Info($"{clip.DisplayName} {clip.Weight}");
#line default
        }
    }
}

namespace DocSnippets.docs_modding_character_bones_3
{
    using static DocSnippets.docs_modding_character_bones_3.Stubs;
    internal static class Stubs
    {
        public static EntityId me => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 216 "docs/kiln/modding/character-bones.md"
CharacterBones.Set(me, "j17_Head", BoneTurn.Euler(0, 0, 10));           // degrees, added to the pose
CharacterBones.Set(me, "frill/frill_l", new BoneTurn { Rotation = BoneTurn.Euler(0, 25, 0).Rotation, Weight = 0.5f });
CharacterBones.Set(me, "Head", new BoneTurn { Scale = new(1.2f, 1.2f, 1.2f) });
var turns = CharacterBones.Of(me, "j17_Head");                          // every mod's, in the order they apply
if (CharacterBones.Drawn(me, "frill/frill_l") is { } drawn)             // null while it isn't drawn
    Log.Info($"{drawn.Position}");
CharacterBones.Clear(me, "j17_Head");
CharacterBones.ClearAll(me);                                            // all of this mod's on the character
#line default
        }
    }
}

namespace DocSnippets.docs_modding_character_bones_4
{
    public sealed partial class Snippet : Mod
    {
#line 238 "docs/kiln/modding/character-bones.md"
[Subscribe]
private void Opened(BoneClipStartedEvent e)
{
    if (e.Clip == "my-mod:open") Log.Info($"{e.Character} opens");
}
#line default
    }
}
