// Made by tools/docs-site/snippets.py from docs/kiln/services/camera.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_camera_6
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 642 "docs/kiln/services/camera.md"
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

namespace DocSnippets.docs_services_camera_7
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 664 "docs/kiln/services/camera.md"
var centre = new WorldPosition(100, 10, 170);
var eye = new WorldPosition(centre.X, centre.Y + 40, centre.Z);
var pose = CameraPose.LookAt(eye, centre, System.Numerics.Vector3.UnitZ);
var path = new CameraPath([new CameraKey(TimeSpan.Zero, pose)]);
var request = new CameraOverride(Path: path, Lens: new CameraLens(55))
{
    CutAbove = (float)centre.Y + 2.6f,
    CutSlope = new CameraCutSlope(centre.X, centre.Z, .15f, 0),
    DetailCentre = centre
};
if (Capabilities.Is("camera.local") && Capabilities.Is("camera.local_pose") && Capabilities.Is("camera.local_fov") &&
    Capabilities.Is("camera.local_cut") && Capabilities.Is("camera.local_detail"))
{
    var result = await Camera.SetLocal(request);
    if (!result.Ok) Log.Info($"Could not show the room. {result.Reason}");
}
#line default
        }
    }
}
