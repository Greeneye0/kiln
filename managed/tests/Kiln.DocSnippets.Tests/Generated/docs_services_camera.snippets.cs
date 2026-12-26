// Made by tools/docs-site/snippets.py from docs/kiln/services/camera.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_camera_6
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 639 "docs/kiln/services/camera.md"
var key = GateKey.World;
var near = Gate.Read(LocalCamera.Near, key);
var far = Gate.Read(LocalCamera.Far, key);
if (near < 2 && far > 2)
{
    var result = await Gate.Act(LocalCamera.Clip(key, 2, far, 5000, fov: 55)).ResultWithReceipt();
    if (!result.Ok) Log.Info($"Could not set clip planes. {result.Reason}");
}
#line default
        }
    }
}
