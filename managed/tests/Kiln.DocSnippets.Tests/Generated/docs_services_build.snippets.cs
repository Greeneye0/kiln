// Made by tools/docs-site/snippets.py from docs/kiln/services/build.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_build_5
{
    using static DocSnippets.docs_services_build_5.Stubs;
    internal static class Stubs
    {
        public static bool freshLoot => default!;
        public static WorldPosition at => default!;
        public static void Warn(string why) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 599 "docs/kiln/services/build.md"
// A pasted chest stays empty unless the server owner turns fresh loot on.
if (!Capabilities.Is("kiln.build")) return;
var loot = freshLoot ? PropLoot.Fresh : PropLoot.None;
var chest = Build.PlaceProp("LootChest_Random_wood", at, options: new BuildOptions { Loot = loot });
if (freshLoot && Build.LootOf(chest) is { Node: 0 })
    Warn("no loot area near: this chest may give nothing");
#line default
        }
    }
}

namespace DocSnippets.docs_services_build_6
{
    using static DocSnippets.docs_services_build_6.Stubs;
    internal static class Stubs
    {
        public static CellBox walls => default!;
        public static Voxel[] wallCells => default!;
        public static CellBox roof => default!;
        public static Voxel[] roofCells => default!;
        public static void Warn(string? why) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 814 "docs/kiln/services/build.md"
if (!Capabilities.Is("kiln.build")) return;
if (!Capabilities.Is("build.transactions")) return;
var group = Build.BeginTransaction(new BuildOptions { Label = "gatehouse" });
try
{
    BuildResult done = Build.Write(walls, wallCells, group.Options);
    if (done.Ok) done = Build.Write(roof, roofCells, group.Options);
    if (done.Ok) { group.Commit(); return; }
    Warn(done.Reason);
}
catch (BuildException e) { Warn(e.Message); }
var taken = await group.Rollback();
if (taken is { Complete: false }) Warn(taken.Reason);
group.Dispose();   // what a refused or canceled rollback left is kept, as one history entry
#line default
        }
    }
}

namespace DocSnippets.docs_services_build_11
{
    using static DocSnippets.docs_services_build_11.Stubs;
    internal static class Stubs
    {
        public static WorldPosition at => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1107 "docs/kiln/services/build.md"
if (!Capabilities.Is("build.placement")) return;
var spot = Build.CheckAltarPlacement(at);
if (spot.Allowed == false) Log.Info($"No altar here: {spot.DisplayName}");
else if (spot.Allowed is null) Log.Info($"Could not check: {AltarRefusals.DisplayName(spot.Unknown)}");
else if (spot.OverlappingBases is { Count: > 0 }) Log.Info("An altar here would join a base that is there already");
#line default
        }
    }
}
