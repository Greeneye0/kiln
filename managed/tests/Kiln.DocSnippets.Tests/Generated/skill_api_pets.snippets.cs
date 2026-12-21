// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/api-pets.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_api_pets_1
{
    public sealed partial class Snippet : Mod
    {
#line 27 "agent/skills/kiln-modding/references/api-pets.md"
public override void OnLoad()
{
    // a game creature by its creatures-registry id: asks nothing of players' games
    Blocks.Define("hound", new PetBlock { Creature = "game:enemy_wildbeast_wolf_earlygame", Name = "Hound" });   // "my-mod:hound"

    // every choice spelled out, no Kiln.Blocks
    if (!Capabilities.Is(Pets.DefinitionsCapability)) return;
    var def = Pets.Define(new PetDefinition
    {
        Id = "my-mod:duelist",
        Creature = "game:enemy_vukah_melee",
        Name = "Duelist",
        Level = new PetLevelPolicy { Mode = PetLevelMode.OwnerAtSummon },
        Movement = new PetMovementPolicy { FollowDistance = 4, RunDistance = 12 },
        Targets = new PetTargetPolicy { Pvp = PetPvpMode.ByModRule },
        Downed = new PetDownedPolicy { Outcome = PetDownedOutcome.Absent },
        Revive = new PetRevivePolicy { ChannelDuration = TimeSpan.FromSeconds(5), Cost = new PetCostDefinition(Items.Lookup("Material_T1_Twigs")!.Id, 3) },
        Limits = new PetLimits { LivePerCharacter = 2 },
        Hud = new PetHudPolicy { RecoveryMarker = false },
    });
    if (!def.Ok) Log.Warn($"pet not defined: {def.Reason}");   // DefinitionInUse, CreatureUnknown, CreatureUnsupported, ...
}
#line default
    }
}

namespace DocSnippets.skill_api_pets_2
{
    using static DocSnippets.skill_api_pets_2.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static EntityId enemy => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 86 "agent/skills/kiln-modding/references/api-pets.md"
if (!Capabilities.Is(Pets.RecordsCapability) || !Capabilities.Is(Pets.SummonCapability)) return;   // ask the rows you call
var key = CharacterData.KeyOf(player);                  // the character (never account-only)
var given = await Pets.Grant(key, "my-mod:hound", PetRequest.New());       // a Ready record, no body yet
if (!given.Ok) { Log.Info($"not given: {given.Refusal}"); return; }
var who = PlayerRef.Of(player);
var pet = given.Pet!.Id;
var r = await Pets.Summon(who, pet, PetRequest.New());  // a protected body 2 to 4 m away, following
if (!r.Ok) Log.Info($"not out: {r.Refusal}");           // every request answers a PetResult: check it
if (Capabilities.Is(Pets.FollowCapability))
{
    r = await Pets.Command(who, pet, PetOrder.Stay, EntityRef.None, PetRequest.New());
    r = await Pets.Command(who, pet, PetOrder.Attack, EntityRef.Of(enemy), PetRequest.New());   // your rule says when; Kiln checks the target
    if (r.Refusal == PetRefusal.TargetProtected) Log.Info("its rule protects that target");
}
if (Capabilities.Is(Pets.DownedCapability))
{
    r = await Pets.Revive(who, pet, PetRequest.New());  // stand at its recovery anchor; summon the anchor first
    if (!r.Ok) Log.Info($"no revive: {r.Refusal}");
}
r = await Pets.Release(who, pet, PetRequest.New());     // for good: a tombstone until a save holds it
if (!r.Ok) Log.Info($"not released: {r.Refusal}");
foreach (var p in Pets.Of(key)) Log.Info($"{p.DisplayName}: {p.Life} {p.Presence} {p.Health}/{p.HealthMax}");   // never empty, never an id
#line default
        }
    }
}

namespace DocSnippets.skill_api_pets_3
{
    using static DocSnippets.skill_api_pets_3.Stubs;
    internal static class Stubs
    {
        public static bool FarFromOwner(PetSnapshot pet) => false;
        public static bool OnCooldown(CharacterKey owner) => false;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 139 "agent/skills/kiln-modding/references/api-pets.md"
Events.On<PetDowningEvent>(e =>                         // a down is coming: choose what it becomes (it cannot be refused)
{
    if (e.Pet.Definition == "my-mod:hound" && FarFromOwner(e.Pet)) e.Outcome = PetDownedOutcome.Release;
});
Events.On<PetRevivingEvent>(e => { if (OnCooldown(e.Owner)) e.Cancel(); });    // nothing was taken yet
Events.On<PetRevivedEvent>(e => Log.Info($"{e.Change.After.DisplayName} is back"));
#line default
        }
    }
}

namespace DocSnippets.skill_api_pets_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 216 "agent/skills/kiln-modding/references/api-pets.md"
if (!Animals.CanRead) return;                           // capability rows animals.read and animals.write
if (!Animals.CanWrite) return;
foreach (var a in Animals.List())                       // AnimalInfo: Kind, Needs, Hungry, Feeders, FeederSearch, Bed, Home...
{
    if (a.Hungry && a.FeederSearch == AnimalSearch.Running)
    {
        var reset = await Animals.Reset(a.Entity);      // what picking it up and putting it down does to its searches and links
        if (!reset.Ok) Log.Info($"{a.Entity} not reset: {reset.Reason}");
    }
    if (!a.HasBed && Animals.BedsFor(a.Entity).FirstOrDefault() is { } bed)
    {
        var given = await Animals.AssignBed(a.Entity, bed.Entity);  // both ends of the link; a sleeper the bed had is displaced
        if (!given.Ok) Log.Info($"{a.Entity} no bed: {given.Reason}");
    }
}
Events.On<AnimalBedLostEvent>(e => Log.Info($"{e.Animal} lost bed {e.Bed}"));  // also AnimalHungryChangedEvent: no polling
using var repair = Animals.AutoRepair();                // opt-in: Kiln resets animals whose feeder search is stuck 60 s
#line default
        }
    }
}
