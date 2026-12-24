// SPDX-License-Identifier: MIT
// A villager's bed and work radius (since 0.2.0-dev.31.33, mod API 0.2.30; Living Legends' #2): its ActiveNpcState's
// searchTargetSetup.bedRadius (how far from home its bed may be: the game's bed upkeep frees a bed farther than this from
// home, and Survivors.AssignBed refuses one, BedOutOfHomeRange) and .targetRadius (how far it looks for a place to work,
// sit or look at). Written as the calling mod's layer on the villager's private ActiveNpcState copy (kiln.creatures'
// CreatureRef.Ai: the engine reads template data through a per-entity slot, so only this villager reads it; the bed
// upkeep, Kiln's AssignBed check and the FSM's way home all read through that slot). Not saved: the copy lives as long as
// the entity, and goes with the mod's unload. Evidence: docs/re/creatures.md §14 (the bed upkeep), §16 (the way home).
namespace Kiln;

/// <summary>A villager's ranges, in metres. The game also brings a villager home (it teleports it there) once it is
/// farther from home than the larger of the two + 1 m. Since mod API 0.2.30.</summary>
/// <param name="Bed">How far from its home its bed may be: the game's bed upkeep frees a bed farther away, and
/// <c>Survivors.AssignBed</c> refuses one (<c>BedOutOfHomeRange</c>).</param>
/// <param name="Work">How far it looks for a place to work, sit or look at.</param>
public sealed record VillagerRanges(double Bed, double Work);

public sealed partial class Villager
{
    internal const string BedPath = "ActiveNpcState.searchTargetSetup.bedRadius", WorkPath = "ActiveNpcState.searchTargetSetup.targetRadius";

    /// <summary>The upper bound of the tested range for <see cref="SetRanges"/>: values past 256 m warn once and are still applied,
    /// though the game's path grid around a player may not reach farther.</summary>
    public const double MaxRange = 256;

    /// <summary>Its bed and work radius now, as it reads them (its template's, with the layers on its private copy:
    /// every mod's <see cref="SetRanges"/>, and Kiln's own widening while a Follow, a Stay or a HoldAt takes it far from
    /// home); null when it is gone or kiln.creatures does not read here. Tick thread, server. Since mod API 0.2.30.</summary>
    [TickThreadOnly]
    public VillagerRanges? Ranges
    {
        get
        {
            try
            {
                var ai = Creatures.Of(Entity).Ai;
                return new VillagerRanges(ai.GetNumber(BedPath), ai.GetNumber(WorkPath));
            }
            catch (Exception x) when (x is KeyNotFoundException or ArgumentException or KilnUnavailableException or InvalidOperationException
                                          or NotSupportedException or FormatException) { return null; }
        }
    }

    /// <summary>Sets its bed radius and/or work radius (metres, finite and above 0; tested 1 to <see cref="MaxRange"/>; null keeps that one) over
    /// its template's (the vanilla villagers have 50 m and 8 m). Only this villager changes: it is the calling mod's layer
    /// on its private copy of the template's ActiveNpcState (kiln.creatures), which the engine reads for this entity
    /// alone. The game reads it at once: the bed upkeep keeps a bed within the new radius of home,
    /// <c>Survivors.AssignBed</c> takes one, the villager looks for work that far, and the game's way home (it teleports a
    /// villager home past its larger radius + 1 m) moves with it. Not saved: it lasts as long as the villager's entity (a
    /// world load makes a new one) and comes off when the mod unloads; set it again when the villager is in the world
    /// (keep your list in <c>WorldData</c>: docs/kiln/services/npcs.md, "A villager's ranges"); a world loaded again in the
    /// same game starts without it too. Two mods: the last one's value shows; each one's goes with it. While a Follow, a
    /// Stay or a HoldAt has widened the villager's leash, Kiln's wider bed radius stays the one read (it is at least
    /// <see cref="MaxRange"/>), and yours shows again when that ends. Server side (a dedicated server, or a game that hosts
    /// its world). Since mod API 0.2.30.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A radius is non-finite or not above 0 m.</exception>
    /// <exception cref="KeyNotFoundException">The villager is gone.</exception>
    /// <exception cref="NotSupportedException">kiln.creatures cannot give this villager a private copy of the template
    /// component on this build (kiln.log says why).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.creatures</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void SetRanges(double? bed = null, double? work = null)
    {
        Check(bed, nameof(bed));
        Check(work, nameof(work));
        // a late call: nothing (the retired instance's own call: the tick check 33.23's first write made, then nothing)
        if (!Creatures.TryOwner(Creatures.OwnerKey.Caller("Villager.SetRanges", retiredChecks: true), "Villager.SetRanges", out var owner, () =>
            {
                if (bed is not null || work is not null) Creatures.RequireTick("Ai.Set");
            }))
            return;
        var ai = new AiAccess(Entity, owner);
        Villagers.RangeLayers.Wrote(Entity, owner);  // an older world's ranges of this mod on this entity id come off first
        try
        {
            if (bed is { } b) ai.Set(BedPath, b);
            if (work is { } w) ai.Set(WorkPath, w);
        }
        finally
        {
            Villagers.RangesChanged(Entity);  // Kiln's own leash layer (Follow, Stay, HoldAt) goes back on top
        }
    }

    /// <summary>Takes the calling mod's <see cref="SetRanges"/> off: the template's values (or another mod's) again.
    /// Since mod API 0.2.30.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.creatures</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void ResetRanges()
    {
        if (!Creatures.TryOwner(Creatures.OwnerKey.Caller("Villager.ResetRanges", retiredChecks: true), "Villager.ResetRanges", out var owner,
                static () => Creatures.RequireTick("Ai.Reset")))
            return;
        var ai = new AiAccess(Entity, owner);
        ai.Reset(BedPath);
        ai.Reset(WorkPath);
        Villagers.RangeLayers.Reset(Entity, owner);
        Villagers.RangesChanged(Entity);  // a Follow, Stay or HoldAt widens Kiln's leash again if he needs more now
    }

    internal static void Check(double? v, string name)
    {
        if (v is not { } x) return;
        if (!double.IsFinite(x) || x <= 0)
            throw new ArgumentOutOfRangeException(name, x, "a range must be finite and above 0 m");
        if (x < 1 || x > MaxRange)
            SoftLimits.WarnOnce($"Villager.SetRanges.{name}",
                () => $"Villager.SetRanges: {name} range {x:G} m is outside the tested 1..{MaxRange} m range; values under 1 m may prevent reaching targets, and values past {MaxRange} m reach farther than the game's path grid around a player");
    }
}

public static partial class Villagers
{
    /// <summary>The mods' <see cref="Villager.SetRanges"/> layers, by server world.</summary>
    internal static readonly VillagerRangeLayers RangeLayers = new();

    // A mod's SetRanges or ResetRanges: Kiln's leash layers follow (VillagerFollows, VillagerHolds)
    internal static void RangesChanged(EntityId e)
    {
        Follows.RangesChanged(e);
        Holds.RangesChanged(e);
    }
}

/// <summary>Which mod gave which villager entity its ranges, in which server world (tick thread). kiln.creatures keeps a
/// layer as long as the entity it was written for, and an entity of the next world with the same id and template (a
/// hosted world loaded again in the same game) reads it again: so an older world's ranges come off at the next world's
/// first creature pump, or at that mod's first SetRanges on the entity id there, whichever comes first, as Kiln's own leash
/// layers do (VillagerFollows). Seams for the tests.</summary>
internal sealed class VillagerRangeLayers
{
    internal Func<long> Session = static () => Lifecycle.ServerSession;
    /// <summary>Takes one mod's two range layers off one entity.</summary>
    internal Action<EntityId, Creatures.OwnerKey> ResetLayers = static (e, owner) =>
    {
        var ai = new AiAccess(e, owner);
        ai.Reset(Villager.BedPath);
        ai.Reset(Villager.WorkPath);
    };

    private readonly Dictionary<(EntityId Entity, ulong Owner), (Creatures.OwnerKey Owner, long Session)> _set = [];
    private long _seen = long.MinValue;

    internal int Count => _set.Count;

    /// <summary>The calling mod is about to write its ranges on the entity.</summary>
    public void Wrote(EntityId e, Creatures.OwnerKey owner)
    {
        var session = Session();
        if (_set.TryGetValue((e, owner.Native), out var was) && was.Session != session) Drop(e, was.Owner);
        _set[(e, owner.Native)] = (owner, session);
    }

    /// <summary>The mod took its ranges off the entity.</summary>
    public void Reset(EntityId e, Creatures.OwnerKey owner) => _set.Remove((e, owner.Native));

    // The creature pump (tick thread, Pre): a new server world drops the older worlds' layers.
    public void Pump()
    {
        if (_set.Count == 0) return;
        var session = Session();
        if (session == _seen) return;
        _seen = session;
        foreach (var (key, v) in _set.Where(x => x.Value.Session != session).ToList())
        {
            _set.Remove(key);
            Drop(key.Entity, v.Owner);
        }
    }

    private void Drop(EntityId e, Creatures.OwnerKey owner)
    {
        try { ResetLayers(e, owner); }
        catch (Exception x) when (x is InvalidOperationException or KilnUnavailableException or KeyNotFoundException or NotSupportedException
                                      or ArgumentException) { }
    }
}
