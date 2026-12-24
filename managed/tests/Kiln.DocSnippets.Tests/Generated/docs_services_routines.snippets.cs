// Made by tools/docs-site/snippets.py from docs/kiln/services/routines.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_routines_1
{
    using static DocSnippets.docs_services_routines_1.Stubs;
    internal static class Stubs
    {
        public static Villager villager => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#pragma warning disable KILN121
#line 44 "docs/kiln/services/routines.md"
var day = Blocks.Define("day", new RoutineBlock
{
    Version = 1,
    Windows =
    [
        new RoutineWindow(6 * 60, 12 * 60, new InspectTask()),
        new RoutineWindow(12 * 60, 14 * 60, new SitTask()),
        new RoutineWindow(14 * 60, 21 * 60, new RoamTask()),
        new RoutineWindow(21 * 60, 6 * 60, new SleepTask(), Priority: 5),  // over midnight
    ],
    Fallback = new IdleTask(),
});
var result = await Routines.Assign(villager, day);
if (!result.Ok) Log.Warn($"no routine: {result.Reason}");
#line default
#pragma warning restore KILN121
        }
    }
}

namespace DocSnippets.docs_services_routines_2
{
    using static DocSnippets.docs_services_routines_2.Stubs;
    internal static class Stubs
    {
        public static Villager miller => default!;
        public static WorldPosition market => default!;
        public static WorldPosition millstone => default!;
        public static EntityId chest => default!;
        public static EntityId shelf => default!;
        public static ItemId grain => default!;
        public static Task<RoutineJobOutcome> Grind(RoutineJob job) => Task.FromResult(RoutineJobOutcome.Done);
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 134 "docs/kiln/services/routines.md"
// once, in OnLoad: the miller works by day and walks to the market in the evening
var day = Blocks.Define("millers-day", new RoutineBlock
{
    Windows =
    [
        new RoutineWindow(6 * 60, 18 * 60, new JobTask { Station = "mill", Radius = 2, Height = 1.5, Minutes = 30 }),
        new RoutineWindow(18 * 60, 21 * 60, new GoToTask { Place = "market", Radius = 3, Height = 1.5 }),
    ],
});

// in every world, on the tick thread
if (!Capabilities.Is("routines.decisions") || !Capabilities.Is("routines.anchors") || !Capabilities.Is("routines.jobs")) return;
Routines.SetPlace(miller, "market", market);
Routines.DefineStation("mill", new RoutineStation
{
    Spots = [millstone],
    Needs = [new RoutineStock(chest, grain, 5)],
    Room = [new RoutineRoom(shelf, 1)],
    Work = Grind,  // Task<RoutineJobOutcome> Grind(RoutineJob job): the one effect of a job, with job.Id as its request id
});
var result = await Routines.Assign(miller, day);
if (!result.Ok) Log.Warn($"no routine for the miller: {result.Reason}");
#line default
        }
    }
}
