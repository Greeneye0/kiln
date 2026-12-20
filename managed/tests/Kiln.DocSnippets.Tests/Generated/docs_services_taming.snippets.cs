// Made by tools/docs-site/snippets.py from docs/kiln/services/taming.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_taming_1
{
    using static DocSnippets.docs_services_taming_1.Stubs;
    internal static class Stubs
    {
        public static ItemId meat => default!;
        public static ItemId whistle => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 28 "docs/kiln/services/taming.md"
var defined = Taming.Define(new TamingDefinition
{
    Id = "my-mod:wolf",
    Creatures = ["game:enemy_wildbeast_wolf_earlygame"],          // creatures registry ids; "game:animal_wildlife_dog_*" for a prefix
    Steps = [new WeakenStep(0.3), new FeedStep(meat, 2), new UseToolStep(whistle, Wear: 5)],
    Pet = "my-mod:wolf-pet",                             // a Kiln.Pets definition: a tame grants a record of it
    Refund = TamingRefundPolicy.Escrow,                  // the default is NonRefundable
});
if (!defined.Ok) Log.Warn($"{defined.Refusal}: {defined.Reason}");   // DefinitionInUse: attempts of the old one run
#line default
        }
    }
}

namespace DocSnippets.docs_services_taming_2
{
    using static DocSnippets.docs_services_taming_2.Stubs;
    internal static class Stubs
    {
        public static bool MakeMyPet(PlayerRef who, EntityId creature) => false;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 286 "docs/kiln/services/taming.md"
NativeTaming.Hook("my-mod:fox", new NativeTamingHook
{
    Progress = e => Log.Info($"{e.By} petted {e.Creature}: {e.After}/{e.Required}"),
    Tamed = e => e.TamedBy is { } who && MakeMyPet(who, e.Creature) ? NativeTamedOutcome.Remove : NativeTamedOutcome.Keep,
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_taming_3
{
    using static DocSnippets.docs_services_taming_3.Stubs;
    internal static class Stubs
    {
        public static int SurvivorsIn(BaseId b) => 0;
    }
    public sealed partial class Snippet : Mod
    {
#line 319 "docs/kiln/services/taming.md"
// "Farm animals produce 2 % faster per survivor", per base (Bases is Kiln.Blocks'). A new cycle shows as a time left that
// went up since your last look: divide it by your factor once, and keep what you wrote so you never divide twice.
readonly Dictionary<EntityId, TimeSpan> lastLeft = new();
void Look()   // from a tick handler, every few steps (every step for cycles of a few seconds)
{
    if (!AnimalProduce.Available || !Bases.Available) return;   // a server world
    foreach (var a in AnimalProduce.All())
    {
        var last = lastLeft.GetValueOrDefault(a.Entity, TimeSpan.MaxValue);
        if (a.TimeLeft > last && Bases.Of(a.Entity) is { } b)
            AnimalProduce.SetTimeLeft(a.Entity, a.TimeLeft / (1 + 0.02 * SurvivorsIn(b.Id)));
        lastLeft[a.Entity] = AnimalProduce.Read(a.Entity)?.TimeLeft ?? a.TimeLeft;
    }
}
#line default
    }
}

namespace DocSnippets.docs_services_taming_4
{
    using static DocSnippets.docs_services_taming_4.Stubs;
    internal static class Stubs
    {
        public static EntityId goat => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
            if (!AnimalProduce.Available || !Animals.CanRead) return;
#line 344 "docs/kiln/services/taming.md"
// why does this goat give no milk?
if (AnimalProduce.Read(goat) is { Paused: true })
    Log.Info($"unhappy: {Animals.Find(goat)?.Needs}");   // Kiln.Creatures: Shelter, Sleep, Food
#line default
        }
    }
}
