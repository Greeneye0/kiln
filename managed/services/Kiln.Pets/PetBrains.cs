// SPDX-License-Identifier: MIT
// A mod's own creature as a pet, with its own brain (PETS-2 item 3; PetMovementMode.Brain): a creature block whose
// behaviour names a brain (Kiln.Blocks' NpcBrain) keeps that brain as a pet. Kiln makes and guards the body as for every
// pet and holds its base lease (PetFollow: the game's AI held off by the broker, the SteeringAgent removed); the brain writes
// the body's input under that lease (never its own), reads the pet (its owner, order and target) and chooses how it
// follows, stays and fights. Orders are not leases for such a pet; the native hit rule still decides every hit. Kiln.Pets
// never references Kiln.Blocks: Kiln.Blocks fills IPetBrains when its first creature with a brain registers.
namespace Kiln;

/// <summary>Kiln.Blocks' side of brain pets (internal).</summary>
internal interface IPetBrains
{
    /// <summary>True when the creature block of kiln.creatures variant <paramref name="variant"/> has a brain.</summary>
    bool HasBrain(string variant);
    /// <summary>A brain pet's body is live (its base lease final and Active): its brain starts and writes under
    /// <paramref name="lease"/>. Tick thread.</summary>
    void Start(EntityId body, string variant, ControlLeaseId lease);
    /// <summary>The body is being retired (a down, a dismiss, a logout, an unload): the brain stops and writes nothing from
    /// now; the lease stays Kiln.Pets' to end. Tick thread.</summary>
    void Stop(EntityId body);
}

internal static partial class PetsRuntime
{
    /// <summary>Set by Kiln.Blocks; null: no creature block with a brain is registered (no brain pet can be defined).</summary>
    internal static IPetBrains? Brains { get; set; }

    // the entities of every pet body made and not yet retired in this server world (tick thread): a brain host never takes
    // one of them over on its own (Kiln.Blocks' poll), and a brain reads its pet by its body. The marks are the world's: an
    // ended world's bodies went with it unretired (the roster forgets them), and the next world's entities reuse their ids
    private static readonly HashSet<uint> BodyEntities = [];
    private static ulong _bodiesWorld;

    /// <summary>The running server world's session, as GamePetWorld.WorldEpoch (0: none); tests set it.</summary>
    internal static Func<ulong> WorldEpochNow { get; set; } = () => Lifecycle.IsServerRunning ? (ulong)Lifecycle.ServerSession : 0;

    // the marks of another world are dropped before they are read or added to
    private static void ThisWorld()
    {
        var now = WorldEpochNow();
        if (now == _bodiesWorld) return;
        BodyEntities.Clear();
        _bodiesWorld = now;
    }

    internal static void BodyMade(EntityId e)
    {
        ThisWorld();
        BodyEntities.Add(e.Value);
        OwnedEntityRuntime.PetBody ??= IsPetBody;
    }

    internal static void BodyGone(EntityId e)
    {
        ThisWorld();
        BodyEntities.Remove(e.Value);
    }

    /// <summary>True when <paramref name="e"/> is a pet's body in this server world (tick thread).</summary>
    internal static bool IsPetBody(EntityId e)
    {
        ThisWorld();
        return BodyEntities.Contains(e.Value);
    }

    /// <summary>The pet whose live body <paramref name="e"/> is, with its owner's player entity (none offline); null when it
    /// is no pet's (tick thread).</summary>
    internal static (PetSnapshot Pet, EntityId Owner)? PetOfBody(EntityId e)
    {
        if (Roster is not { } r || !IsPetBody(e)) return null;
        foreach (var p in r.AllStates)
            if (p.Body is { } b && b.Entity.Id == e)
                return (r.Get(p.Id)!, r.World.OnlineOwner(p.Owner)?.Entity.Id ?? EntityId.None);
        return null;
    }
}
