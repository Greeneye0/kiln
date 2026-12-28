// Made by tools/docs-site/snippets.py from docs/kiln/modding/materials.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_materials_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 103 "docs/kiln/modding/materials.md"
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
