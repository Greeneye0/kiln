// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

/// <summary>One harness's creature attack speed (KilnHarness.CreatureAttackSpeed): the bodies the lifetime ledger knows
/// and the rates kiln.combat.speed holds. Guarded by its own lock: Kiln.CreatureAttackSpeed.Get reads from any
/// thread.</summary>
internal sealed class CreatureSpeedFakeState
{
    internal readonly object Lock = new();
    internal readonly Dictionary<uint, uint> Bodies = new();                       // entity -> incarnation
    internal readonly Dictionary<uint, (uint Incarnation, float Rate)> Rows = new();  // set_creature_rates' table
    internal uint NextIncarnation = 1;
    internal int Pushes;
    internal bool Busy;
}

/// <summary>The kit's fake of kiln.combat.speed (native/core/abi/services/kiln_action_speed.h): the creature members
/// answer as action_speed.cpp does, from what the test scripts (bodies, attacks); the players' members answer unavailable
/// (Kiln.ActionSpeed reads as with no table). Since 0.2.0-dev.33.3.</summary>
internal sealed class CreatureSpeedFake : IKitFake
{
    public string Service => CreatureSpeedAbi.Service;

    public void Register() => KitBackend.Instance.RegisterTable(Service, CreatureSpeedTable.Create());

    public void Start(KilnHarness harness) { }

    public void BeforeStep(KilnHarness harness, ulong step) { }

    public void End(KilnHarness harness) { }

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new("Creature attack speed (since 0.2.0-dev.33.3)", CoverageKind.RecordingFake,
        [Service, CreatureSpeedAbi.Capability, CreatureSpeedAbi.ClientCapability],
        "Kiln.CreatureAttackSpeed's own code (each mod's value, their product, a body's lifetime, unload, worlds and " +
        "bodies) on the kit's kiln.combat.speed: the bodies are the ones the test places (KilnHarness.CreatureAttackSpeed.Place, " +
        "Respawn, Remove: the lifetime ledger's incarnation), Rate reads the table Kiln gave the native service. Not modelled: " +
        "the game's clocks and animation graphs (no swing is timed and no attack instance is listed), which sequences are a " +
        "creature's attacks, host presentation (the kit has no kiln.client), the players' action speed (Kiln.ActionSpeed: " +
        "unavailable)."));
}
