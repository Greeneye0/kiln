// Made by tools/docs-site/snippets.py from docs/kiln/services/render-textures.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_render_textures_2
{
    using System.IO;
    using System.Numerics;
    using System.Threading.Tasks;
    using Kiln;
    public sealed partial class Snippet : Mod
    {
#line 102 "docs/kiln/services/render-textures.md"





RenderTexture? poster;
SurfaceDraw? onTheWall;

// up is (0, 1, 0) on an upright wall; right points to the right as the player looks at it
async Task HangPoster(string file, WorldPosition center, Vector3 right)
{
    if (!Render.TexturesUploadAvailable) return;          // Capabilities.Why(Render.TextureUploadCapability) says why not
    // on a worker: reading a big PNG takes a part of a second, and the game goes on meanwhile
    var picture = await Task.Run(() => Render.CreateTextureFromPng(File.ReadAllBytes(file), "Poster"));
    poster = picture;
    onTheWall = Render.DrawSurface(new SceneSurface(center, right, Vector3.UnitY, 2, 1, picture, "Poster"), SurfacePass.Default);
}
#line default
    }
}

namespace DocSnippets.docs_services_render_textures_3
{
    public sealed partial class Snippet : Mod
    {
#line 127 "docs/kiln/services/render-textures.md"
void Next(RenderTexture slides, byte[] nextPng)
{
    var refused = slides.SetPng(nextPng);                 // on a worker for big pictures
    if (refused != RenderTextureReason.None) Log.Warn($"the next slide did not go up: {refused.DisplayName()} {slides.Detail}");
}
#line default
    }
}
