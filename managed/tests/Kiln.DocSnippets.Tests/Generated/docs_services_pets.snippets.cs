// Made by tools/docs-site/snippets.py from docs/kiln/services/pets.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_pets_2
{
    using Kiln;
    using static DocSnippets.docs_services_pets_2.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
        public static PetId pet => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 179 "docs/kiln/services/pets.md"


if (!Capabilities.Is(Pets.RecordsCapability)) return;   // records are kept on the server only
PetResult r = await Pets.SetMaxHealth(player, pet, 450, PetRequest.New());
if (!r.Ok) return;   // nothing changed
// r.Pet.OwnMaxHealth 450, r.Pet.HealthMax 450, r.Pet.Health: the share it had
r = await Pets.SetMaxHealth(player, pet, null, PetRequest.New());   // its creature's own again
if (!r.Ok) Log.Info($"still 450: {r.Reason}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_pets_3
{
    using static DocSnippets.docs_services_pets_3.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
        public static EntityRef horse => default!;
        public static EntityRef other => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 259 "docs/kiln/services/pets.md"
if (!Capabilities.Is(Pets.RecordsCapability)) return;
if (!Capabilities.Is(Pets.SummonCapability)) return;
// a wild horse the owner has just won over: it stays where it is and is theirs
PetResult r = await Pets.Adopt(player, "war:horse", horse, PetRequest.New(), new PetAdoptOptions { KeepBody = true });
if (!r.Ok) return;   // nothing changed: no record, and the horse is as it was
// with that pet put away, another horse can become its body
PetResult away = await Pets.Dismiss(player, r.Pet!.Id, PetRequest.New());
if (!away.Ok) return;
PetResult taken = await Pets.SummonInto(player, r.Pet.Id, other, PetRequest.New(), new PetSummonIntoOptions { KeepHealth = true });
if (!taken.Ok) Log.Info($"the other horse stays as it was: {taken.Reason}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_pets_4
{
    using static DocSnippets.docs_services_pets_4.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
        public static PetId pet => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 315 "docs/kiln/services/pets.md"
if (!Capabilities.Is(Pets.SummonCapability)) return;
PetResult r = await Pets.SetFree(player, pet, PetRequest.New());
if (!r.Ok) Log.Info($"not set free: {r.Reason}");
// PetReleasedEvent.FreedBody is the creature; a released pet with a removed body has none there
#line default
        }
    }
}

namespace DocSnippets.docs_services_pets_5
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 392 "docs/kiln/services/pets.md"
Events.On<PetOrderStateChangedEvent>(e =>
{
    if (e.Change.After.OrderState == PetOrderState.CarriedOut) Log.Info($"{e.Change.After.DisplayName} does what it was told");
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_pets_8
{
    public sealed partial class Snippet : Mod
    {
#line 852 "docs/kiln/services/pets.md"
[Subscribe]
private void OnRequest(GateRequestEvent e)
{
    if (e.Registry == "petState" && e.Kind == GateRequestKind.Action && e.Field == "summon" && e.TargetsSender)
        e.Accept();
}
#line default
    }
}
