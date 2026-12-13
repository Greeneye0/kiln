// SPDX-License-Identifier: MIT
// Villager instances (0.2.0-dev.33 K): independent villagers placed from one survivor's look and behaviour, kept per world by
// their own permanent id. The surface is here so mods can code against it and test for it; capability npcs.instances says
// whether this Kiln and game build can do it. Today it cannot: the game keeps one villager per NPC template (its survivor id
// is its template's), and templates load once per process, so a live copy would share its source's id and the game would
// remove one of them. Every call refuses before anything is written. Guide: docs/kiln/modding/registry-and-world-identities.md;
// design and evidence: docs/kiln/services/registry-and-world-identities.md. Mods never name a game function, field or offset.
namespace Kiln;

/// <summary>One independent villager placed from a survivor (<see cref="VillagerInstances.Place"/>). Since 0.2.0-dev.33.</summary>
/// <param name="Id">Its permanent id in the world (store this; never an entity id).</param>
/// <param name="Source">The survivor whose look and behaviour it has.</param>
/// <param name="Entity">The live villager; <see cref="EntityId.None"/> while its world area is not loaded.</param>
/// <param name="Home">The point it lives around.</param>
/// <param name="RoamingRange">How far from <paramref name="Home"/> it wanders, in metres.</param>
/// <param name="DisplayName">A name for players; null or empty gives "Villager instance" and its id.</param>
public sealed record VillagerInstance(Guid Id, SurvivorId Source, EntityId Entity, WorldPosition Home, double RoamingRange, string DisplayName)
{
    private readonly string _displayName = VillagerInstances.NameOr(DisplayName, Id);

    /// <summary>A name for players, never null or empty.</summary>
    public string DisplayName { get => _displayName; init => _displayName = VillagerInstances.NameOr(value, Id); }
}

/// <summary>The end of a <see cref="VillagerInstances.Place"/> or <see cref="VillagerInstances.Remove"/>. Since 0.2.0-dev.33.</summary>
/// <param name="Ok">It happened and was read back.</param>
/// <param name="Reason">"Code: words" when not Ok; null when Ok.</param>
/// <param name="Instance">The instance placed or removed; null when there was none.</param>
/// <param name="DisplayName">A line for players; null or empty gives one from Ok and Reason.</param>
public sealed record VillagerInstanceResult(bool Ok, string? Reason, VillagerInstance? Instance, string DisplayName) : IKilnResult
{
    private readonly string _displayName = VillagerInstances.ResultNameOr(DisplayName, Ok, Instance);

    /// <summary>A line for players, never null or empty.</summary>
    public string DisplayName { get => _displayName; init => _displayName = VillagerInstances.ResultNameOr(value, Ok, Instance); }
}

/// <summary>Independent villagers placed from one survivor's look and behaviour: each its own villager with its own home,
/// roaming range, interaction and save record, enumerated and removed by its permanent id, and the survivor itself left as it
/// was (its roster state, bed and progress). Server side, tick thread. Since 0.2.0-dev.33.</summary>
/// <remarks>Needs <see cref="Capability"/>. While it is off every call throws <see cref="KilnUnavailableException"/> with the
/// row's reason before anything is written. In this release it is off on every game build: the game keeps one villager per
/// NPC template and Kiln has no qualified way to give a live copy an identity of its own. Kiln sets no count, quota or list of
/// allowed survivors; one call places one copy.</remarks>
[ServerOnly]
public static class VillagerInstances
{
    /// <summary>The capability of every call.</summary>
    public const string Capability = "npcs.instances";

    /// <summary>A name for players of this feature, never null or empty.</summary>
    public static string DisplayName => "Villager instances";

    /// <summary>Places one new instance of <paramref name="source"/> at <paramref name="home"/>: its own villager, which lives
    /// around that point within <paramref name="roamingRange"/> metres and keeps its own save record.</summary>
    /// <param name="source">The survivor to copy (from <see cref="Survivors.List"/>).</param>
    /// <param name="home">Where it stands and lives.</param>
    /// <param name="roamingRange">How far it wanders from home, in metres; finite and above 0.</param>
    /// <param name="yawDegrees">Facing, about the up axis.</param>
    /// <exception cref="ArgumentException">source 0, a home or yaw that is not finite, or a range that is not finite and above 0.</exception>
    /// <exception cref="KilnUnavailableException"><c>npcs.instances</c> is off.</exception>
    [TickThreadOnly, RequiresCapability(Capability)]
    public static Task<VillagerInstanceResult> Place(SurvivorId source, WorldPosition home, double roamingRange, float yawDegrees = 0)
    {
        if (source.Value == 0) throw new ArgumentException("survivor 0 names no survivor", nameof(source));
        if (!double.IsFinite(home.X) || !double.IsFinite(home.Y) || !double.IsFinite(home.Z))
            throw new ArgumentException("the home is not finite", nameof(home));
        if (!double.IsFinite(roamingRange) || roamingRange <= 0)
            throw new ArgumentException("the roaming range is a finite number of metres above 0", nameof(roamingRange));
        if (!float.IsFinite(yawDegrees)) throw new ArgumentException("the yaw is not finite", nameof(yawDegrees));
        throw Unavailable();
    }

    /// <summary>Every instance of this world, in the order they were placed.</summary>
    /// <exception cref="KilnUnavailableException"><c>npcs.instances</c> is off.</exception>
    [TickThreadOnly, RequiresCapability(Capability)]
    public static IReadOnlyList<VillagerInstance> List() => throw Unavailable();

    /// <summary>Removes the instance <paramref name="id"/> for good: its villager goes and its record is retired, so it never
    /// comes back. The survivor it was copied from is not touched.</summary>
    /// <param name="id">The instance's permanent id (<see cref="VillagerInstance.Id"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty.</exception>
    /// <exception cref="KilnUnavailableException"><c>npcs.instances</c> is off.</exception>
    [TickThreadOnly, RequiresCapability(Capability)]
    public static Task<VillagerInstanceResult> Remove(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("an empty id names no instance", nameof(id));
        throw Unavailable();
    }

    // The row's own reason while it is off; a row that says available here still has no instance table in this Kiln.
    internal static KilnUnavailableException Unavailable() =>
        !Capabilities.Is(Capability)
            ? new KilnUnavailableException(Capability, Capabilities.Why(Capability))
            : new KilnUnavailableException(Capability, "this kiln.quests has no villager instance table (update Kiln)");

    internal static string NameOr(string? name, Guid id) =>
        string.IsNullOrWhiteSpace(name) ? $"Villager instance {id.ToString("N")[..8]}" : name;

    internal static string ResultNameOr(string? name, bool ok, VillagerInstance? instance) =>
        !string.IsNullOrWhiteSpace(name) ? name
        : ok ? (instance is null ? "Done" : $"{instance.DisplayName}: done")
        : instance is null ? "Refused" : $"{instance.DisplayName}: refused";
}
