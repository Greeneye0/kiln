// Made by tools/docs-site/snippets.py from docs/kiln/modding/packages.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_packages_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 219 "docs/kiln/modding/packages.md"
using var data = Context.Files.Open("assets/terrain.bin");
var buffer = new byte[64 * 1024];
long occupied = 0;
for (int count; (count = data.Read(buffer)) != 0;)
    for (int i = 0; i < count; i++)
        if (buffer[i] != 0) occupied++;
Context.Log.Info($"Nonzero terrain bytes {occupied}");
#line default
        }
    }
}
