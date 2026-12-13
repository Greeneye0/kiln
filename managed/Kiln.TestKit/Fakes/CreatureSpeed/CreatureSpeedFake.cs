// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

/// <summary>One harness's creature attack speed (KilnHarness.CreatureAttackSpeed): the bodies the lifetime ledger knows,
/// the rates kiln.combat.speed holds, the attacks the test plays and the instances a client was told to play. Guarded by
/// its own lock: Kiln.CreatureAttackSpeed.Get reads from any thread.</summary>
internal sealed class CreatureSpeedFakeState
{
    internal readonly object Lock = new();
    internal readonly Dictionary<uint, uint> Bodies = new();                       // entity -> incarnation
    internal readonly Dictionary<uint, (uint Incarnation, float Rate)> Rows = new();  // set_creature_rates' table
    internal readonly Dictionary<uint, (uint Sequence, long Trigger)> Attacks = new(); // the attack each creature plays
    internal readonly List<CreatureSpeedAbi.Instance> Remote = [];                 // set_remote_creature_instances'
    internal uint NextIncarnation = 1;
    internal long NextTrigger = 1000;
    internal int Pushes;
    internal bool Busy;

    /// <summary>The attacks the authority plays at a rate now: a creature's attack whose body has a row. Under Lock.</summary>
    internal List<CreatureSpeedAbi.Instance> InstancesLocked()
    {
        var list = new List<CreatureSpeedAbi.Instance>();
        foreach (var (e, a) in Attacks.OrderBy(kv => kv.Key))
            if (Rows.TryGetValue(e, out var row) && Bodies.TryGetValue(e, out var inc) && inc == row.Incarnation)
                list.Add(new CreatureSpeedAbi.Instance { Entity = e, Sequence = a.Sequence, TriggerTime = a.Trigger, Rate = row.Rate });
        return list;
    }
}

/// <summary>The kit's fake of kiln.combat.speed (native/core/abi/services/kiln_action_speed.h): the creature members
/// answer as action_speed.cpp does, from what the test scripts (bodies, attacks); the players' members answer unavailable
/// (Kiln.ActionSpeed reads as with no table). Since 0.2.0-dev.33.</summary>
internal sealed class CreatureSpeedFake : IKitFake
{
    public string Service => CreatureSpeedAbi.Service;

    public void Register() => KitBackend.Instance.RegisterTable(Service, CreatureSpeedTable.Create());

    public void Start(KilnHarness harness) { }

    public void BeforeStep(KilnHarness harness, ulong step) { }

    public void End(KilnHarness harness) { }

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new("Creature attack speed (since 0.2.0-dev.33)", CoverageKind.RecordingFake,
        [Service, CreatureSpeedAbi.Capability, CreatureSpeedAbi.ClientCapability],
        "Kiln.CreatureAttackSpeed's own code (each mod's value, their product, a body's lifetime, unload, worlds, the kiln:speed " +
        "instances) on the kit's kiln.combat.speed: the bodies are the ones the test places (KilnHarness.CreatureAttackSpeed.Place, " +
        "Respawn, Remove: the lifetime ledger's incarnation), Rate reads the table Kiln gave the native service, Attack plays an " +
        "attack the authority lists while its body has a rate. Not modelled: the game's clocks and animation graphs (no swing is " +
        "timed), which sequences are a creature's attacks (an Attack is one), a game client's playback of the relayed instances " +
        "(the kit has no kiln.client), the players' action speed (Kiln.ActionSpeed: unavailable)."));
}
