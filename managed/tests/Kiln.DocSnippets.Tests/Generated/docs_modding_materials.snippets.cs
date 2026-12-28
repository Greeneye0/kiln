// Made by tools/docs-site/snippets.py from docs/kiln/modding/materials.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_materials_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 108 "docs/kiln/modding/materials.md"
Blocks.Define("coat-cloth", new MaterialBlock { Kind = MaterialKind.Cloth, Albedo = "textures/coat.png", TintMask = "textures/coat_mask.png" });
Blocks.Define("coat", new CosmeticBlock
{
    Name = "Coat", Slot = CosmeticSlot.UpperBody, Dyes = true,
    Look = new WornLook { Model = "models/coat.glb", Materials = { ["*"] = "coat-cloth" } },
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_materials_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 147 "docs/kiln/modding/materials.md"
Blocks.Define("strands", new MaterialBlock
{
    Kind = MaterialKind.Dithered, Albedo = "textures/strands.png", Normal = "textures/strands_n.png", Roughness = 0.45f,
    Gradient = true, Anisotropy = new() { Map = "textures/strands_d.png", Strength = 0.5f },
    DoubleSided = true, FlipBackNormals = false,
});
Blocks.Define("long-braid", new HairBlock { Name = "Long Braid", Look = new WornLook { Model = "models/braid.glb", Materials = { ["*"] = "strands" } } });
#line default
        }
    }
}
