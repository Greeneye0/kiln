// SPDX-License-Identifier: MIT
// Travel and jobs of villager routines (since 1.0; docs/kiln/services/routines.md "Travel and jobs"): the places goTo and job
// windows name (kiln.routines' set_place), the job settle (settle_job), and the stations a mod defines for its job windows.
// kiln.routines walks the villager the game's own way and judges the arrival itself from where the server has him; nothing
// here completes a task. RoutineTravelDriver.cs keeps what these calls set up from step to step.
using System.Text;

namespace Kiln;

public static unsafe partial class Routines
{
    private const string Anchors = BlockCapabilities.RoutineAnchors, Jobs = BlockCapabilities.RoutineJobs;

    /// <summary>Sets the place <paramref name="name"/> of <paramref name="npc"/> for the calling mod's routine: its
    /// <see cref="GoToTask"/> windows that name it as their place, and its <see cref="JobTask"/> windows that name it as
    /// their station when the mod defined no station of that name (<see cref="DefineStation"/>). Since 1.0.</summary>
    /// <remarks>A walk under way to the place turns to the new point at the next step; a villager who had arrived there, or
    /// works there, walks to it again. Setting the same point again changes nothing. The place stays until
    /// <see cref="ClearPlace"/>, until the mod unloads, or until the world stops. A call of a mod that already unloaded
    /// (its own thread, a timer, or an await that resumes after the unload) does nothing, here and in the other calls of
    /// travel and jobs: the same mod loaded again keeps its own places and stations.</remarks>
    /// <param name="npc">The villager.</param>
    /// <param name="name">The place's name, a local name (letters, digits, '-', '_', '.').</param>
    /// <param name="at">The point. Finite, and not (0, 0, 0): the game reads that as no point.</param>
    /// <exception cref="ArgumentException">Not a local name, or a point the game cannot walk to.</exception>
    /// <exception cref="KilnUnavailableException"><c>routines.anchors</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <seealso cref="PlaceOf"/>
    /// <seealso cref="Places"/>
    [TickThreadOnly, RequiresCapability(Anchors)]
    public static void SetPlace(Villager npc, string name, WorldPosition at)
    {
        ArgumentNullException.ThrowIfNull(npc);
        if (Travel("Routines.SetPlace", Anchors, RoutineNative.TravelGoTo) is not { } mod) return;
        CheckName(name);
        if (!RoutineTravelDriver.Walkable(at))
            throw new ArgumentException($"{at} is not a point a villager walks to: not finite, or (0, 0, 0), which the game reads as no point", nameof(at));
        RoutineTravelDriver.Unfollow(mod.Info.Id, npc.NpcId, name);
        CheckPlace(RoutineTravelDriver.Send(mod.Owner, npc.NpcId, name, at), "Routines.SetPlace");
        RoutineTravelDriver.Placed(mod, npc, name, at);
    }

    /// <summary>Sets the place <paramref name="name"/> of <paramref name="npc"/> to follow an entity: a player, a creature,
    /// another villager. Since 1.0.</summary>
    /// <remarks>Kiln captures an <see cref="EntityRef"/> and the server generation and session. At a distance, horizontal
    /// movement up to half the smallest applicable radius is batched. Near arrival or when height changes, the point
    /// updates immediately. An unreadable target or changed identity gives <c>TargetGone</c>. Set the place again
    /// for a new spawn or if the initial capture failed.</remarks>
    /// <param name="npc">The villager.</param>
    /// <param name="name">The place's name, a local name.</param>
    /// <param name="target">The entity the place follows.</param>
    /// <exception cref="ArgumentException">Not a local name, or <paramref name="target"/> is none.</exception>
    /// <exception cref="KilnUnavailableException"><c>routines.anchors</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <seealso cref="PlaceOf"/>
    /// <seealso cref="Places"/>
    [TickThreadOnly, RequiresCapability(Anchors)]
    public static void SetPlace(Villager npc, string name, EntityId target)
    {
        ArgumentNullException.ThrowIfNull(npc);
        if (target.IsNone) throw new ArgumentException("a place follows an entity: target is none", nameof(target));
        if (Travel("Routines.SetPlace", Anchors, RoutineNative.TravelGoTo) is not { } mod) return;
        CheckName(name);
        RoutineTravelDriver.Follow(mod, npc, name, target);
    }

    /// <summary>Takes the place <paramref name="name"/> of <paramref name="npc"/> away: a task that names it is refused
    /// <c>PlaceMissing</c> until it is set again, and a walk to it or a stay at it ends (<c>PlaceMissing</c>). Nothing
    /// happens when it was not set. Since 1.0.</summary>
    /// <exception cref="ArgumentException">Not a local name.</exception>
    /// <exception cref="KilnUnavailableException"><c>routines.anchors</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <seealso cref="PlaceOf"/>
    /// <seealso cref="Places"/>
    [TickThreadOnly, RequiresCapability(Anchors)]
    public static void ClearPlace(Villager npc, string name)
    {
        ArgumentNullException.ThrowIfNull(npc);
        if (Travel("Routines.ClearPlace", Anchors, RoutineNative.TravelGoTo) is not { } mod) return;
        CheckName(name);
        RoutineTravelDriver.Unfollow(mod.Info.Id, npc.NpcId, name);
        CheckPlace(RoutineTravelDriver.Send(mod.Owner, npc.NpcId, name, null), "Routines.ClearPlace");
        RoutineTravelDriver.Placed(mod, npc, name, null);
    }

    /// <summary>Settles the job a villager of the calling mod's routine works at: the job task <paramref name="invocation"/>
    /// (<see cref="RoutineTaskChangedEvent.Invocation"/> of its change to <see cref="RoutineTaskState.Working"/>) completes
    /// (<see cref="RoutineJobOutcome.Done"/>) or is refused with the outcome's reason at the next step. Since 1.0.</summary>
    /// <remarks>For job windows whose station the mod did not define (it set the place with <see cref="SetPlace(Villager, string, WorldPosition)"/>
    /// and does the work itself). A job of a defined station settles itself after its work; settling it here first ends it
    /// without its effect, and the station's reservations for it go to the villager's next job.</remarks>
    /// <returns>True when it was taken; false when the villager is not at work under that invocation now (it was
    /// interrupted, the window ended, or the job was settled already: one result per job), its routine is not the
    /// calling mod's, or the calling mod already unloaded.</returns>
    /// <param name="npc">The villager.</param>
    /// <param name="invocation">The job task's invocation, from its task event.</param>
    /// <param name="outcome">How the job ends.</param>
    /// <exception cref="ArgumentNullException"><paramref name="npc"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="outcome"/> is no outcome.</exception>
    /// <exception cref="KilnUnavailableException"><c>routines.jobs</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [TickThreadOnly, RequiresCapability(Jobs)]
    public static bool SettleJob(Villager npc, ulong invocation, RoutineJobOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(npc);
        if (!Enum.IsDefined(outcome)) throw new ArgumentOutOfRangeException(nameof(outcome));
        if (Travel("Routines.SettleJob", Jobs, RoutineNative.TravelJob) is not { } mod) return false;
        return RoutineTravelDriver.SettleNative(mod.Owner, npc.NpcId, invocation, outcome) == RoutineNative.Ok;
    }

    /// <summary>Defines the calling mod's station <paramref name="name"/> for its routines' <see cref="JobTask"/> windows
    /// that name it, or replaces it. Since 1.0.</summary>
    /// <remarks>
    /// <para>While such a window is a villager's (and his routine is not suspended by a manual command), Kiln gives him one of
    /// the station's <see cref="RoutineStation.Spots"/> nobody else holds (the first free one; while all are held he waits
    /// <c>StationBusy</c>, the first to wait the first served), and for each job reserves the station's
    /// <see cref="RoutineStation.Needs"/> and <see cref="RoutineStation.Room"/> against what the other jobs reserved
    /// (<c>NoIngredients</c>, <c>NoOutputSpace</c> while they are not there). Then the spot becomes his place of that name:
    /// he walks there, and once kiln.routines has him there the job is <see cref="RoutineTaskState.Working"/>.</para>
    /// <para>After the window's <see cref="JobTask.Minutes"/> of game time at work Kiln calls
    /// <see cref="RoutineStation.Work"/> once for the job and settles it with its outcome. A job interrupted before that
    /// (a manual command, a teleport, leaving the spot, the window's end, the world stopping, a crash) has no effect: its
    /// reservations go to his next job. A reservation holds nothing in the game: it only keeps two jobs from counting the
    /// same items or slots, and a player can still take them; the effect finds out (<see cref="RoutineJobOutcome.NoIngredients"/>).</para>
    /// <para>On recovery Kiln calls <see cref="RoutineStation.Work"/> again for unfinished jobs in the restored save
    /// with the same <see cref="RoutineJob.Id"/> and <see cref="RoutineJob.Replay"/> set. Make the effect idempotent.
    /// <c>ItemCosts.Take(selection, count, job.Id)</c> deduplicates the same cost. Other mutations need their own durable
    /// receipt. A failed outcome does not undo inventory or external changes the callback already made.</para>
    /// <para>The station's pace, cost and yield are the mod's: Kiln adds none.</para>
    /// </remarks>
    /// <exception cref="ArgumentException">Not a local name, no spot, a spot a villager cannot walk to, or a need or room of
    /// no inventory or a count under 1.</exception>
    /// <exception cref="KilnUnavailableException"><c>routines.jobs</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <seealso cref="Station"/>
    /// <seealso cref="Stations"/>
    [TickThreadOnly, RequiresCapability(Jobs)]
    public static void DefineStation(string name, RoutineStation station)
    {
        ArgumentNullException.ThrowIfNull(station);
        if (Travel("Routines.DefineStation", Jobs, RoutineNative.TravelJob) is not { } mod) return;
        CheckName(name);
        ArgumentNullException.ThrowIfNull(station.Spots);
        ArgumentNullException.ThrowIfNull(station.Needs);
        ArgumentNullException.ThrowIfNull(station.Room);
        station = station with { Spots = station.Spots.ToArray(), Needs = station.Needs.ToArray(), Room = station.Room.ToArray() };
        if (station.Spots is not { Count: > 0 }) throw new ArgumentException("a station has a spot or more", nameof(station));
        if (station.Spots.Any(s => !RoutineTravelDriver.Walkable(s)))
            throw new ArgumentException("a spot is not a point a villager walks to: not finite, or (0, 0, 0)", nameof(station));
        if (station.Needs.Any(n => n.Inventory.IsNone || n.Item.IsNone || n.Count < 1))
            throw new ArgumentException("a need names an inventory, an item and a count of 1 or more", nameof(station));
        if (station.Room.Any(r => r.Inventory.IsNone || r.Slots < 1 || !Enum.IsDefined(r.Category) || r.Category is InventoryCategory.None or InventoryCategory.Virtual))
            throw new ArgumentException("a room names an inventory and 1 slot or more", nameof(station));
        ArgumentNullException.ThrowIfNull(station.Work);
        RoutineTravelDriver.Define(mod, name, station);
    }

    /// <summary>Takes the calling mod's station <paramref name="name"/> away: its villagers' jobs end without their effect
    /// (a job whose effect has begun ends it), and its places are taken away. False when it had none of that name, or
    /// the calling mod already unloaded. Since 1.0.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="KilnUnavailableException"><c>routines.jobs</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    /// <seealso cref="Station"/>
    /// <seealso cref="Stations"/>
    [TickThreadOnly, RequiresCapability(Jobs)]
    public static bool RemoveStation(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Travel("Routines.RemoveStation", Jobs, RoutineNative.TravelJob) is not { } mod) return false;
        return RoutineTravelDriver.Undefine(mod.Info.Id, name);
    }

    // ---- read back ----------------------------------------------------------------------------------------------------

    /// <summary>The place <paramref name="name"/> of <paramref name="npc"/> as the calling mod set it
    /// (<see cref="SetPlace(Villager, string, WorldPosition)"/> or <see cref="SetPlace(Villager, string, EntityId)"/>): its
    /// point, or the entity it follows. Null when the mod has no place of that name on him: never set, taken away
    /// (<see cref="ClearPlace"/>), its mod unloaded, or the world stopped. Since 1.0.</summary>
    /// <remarks>
    /// <para>Each mod reads its own places: another mod's place of the same name is not this one.</para>
    /// <para>It answers what was set, not where he walks now: a place that follows an entity still names it while the
    /// entity is gone (kiln.routines has the place as <c>TargetGone</c> then), and while a station of the same name
    /// (<see cref="DefineStation"/>) seats him, his spot stands in for the place and this still answers the place.
    /// A villager who left the world keeps his places until one of the above.</para>
    /// <para>No world running (before one loads, after it stopped): null. It needs no capability: without
    /// <c>routines.anchors</c> nothing could be set, and it answers null.</para>
    /// </remarks>
    /// <param name="npc">The villager.</param>
    /// <param name="name">The place's name, as SetPlace took it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="npc"/> or <paramref name="name"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [TickThreadOnly]
    public static RoutinePlace? PlaceOf(Villager npc, string name)
    {
        ArgumentNullException.ThrowIfNull(npc);
        ArgumentNullException.ThrowIfNull(name);
        return Reader("Routines.PlaceOf") is { } mod ? RoutineTravelDriver.PlaceOf(mod, npc.NpcId, name) : null;
    }

    /// <summary>Every place the calling mod set on <paramref name="npc"/>, by name (as <see cref="PlaceOf"/> reads each).
    /// Empty when it set none, or no world runs. A new dictionary each call. Since 1.0.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="npc"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [TickThreadOnly]
    public static IReadOnlyDictionary<string, RoutinePlace> Places(Villager npc)
    {
        ArgumentNullException.ThrowIfNull(npc);
        return Reader("Routines.Places") is { } mod ? RoutineTravelDriver.PlacesOf(mod, npc.NpcId) : new Dictionary<string, RoutinePlace>();
    }

    /// <summary>The calling mod's station <paramref name="name"/> as <see cref="DefineStation"/> took it (the same spots,
    /// needs, room and <see cref="RoutineStation.Work"/>), or null: none of that name, removed
    /// (<see cref="RemoveStation"/>), its mod unloaded, or the world stopped (stations last one world: define them again in
    /// the next). Since 1.0.</summary>
    /// <remarks>A copy: changing its lists changes nothing in Kiln. Another mod's station of the same name is not this
    /// one. Needs no capability (null without <c>routines.jobs</c>).</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [TickThreadOnly]
    public static RoutineStation? Station(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Reader("Routines.Station") is { } mod ? RoutineTravelDriver.StationOf(mod, name) : null;
    }

    /// <summary>Every station of the calling mod, by name (as <see cref="Station"/> reads each). Empty when it defined
    /// none, or no world runs. A new dictionary each call. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from mod code.</exception>
    [TickThreadOnly]
    public static IReadOnlyDictionary<string, RoutineStation> Stations =>
        Reader("Routines.Stations") is { } mod ? RoutineTravelDriver.StationsOf(mod) : new Dictionary<string, RoutineStation>();

    // The calling mod's id for a read: the do's thread rule, nothing claimed or started. Null for a mod that already
    // unloaded (a late await): its places and stations went with it, and the same mod loaded again has its own.
    private static string? Reader(string api)
    {
        Services.RequireTickThread(api);
        if (!ModContext.TryCaller(api, out var mod)) return null;
        return (mod ?? throw new InvalidOperationException($"{api} must be called from mod code")).Info.Id;
    }

    // The calling mod, when travel serves `bit` at this moment (else the exception naming the capability); its owner is
    // named to kiln.routines (claim_mod), so its places are its own. Null for a mod that already unloaded (an await that
    // resumes after it): its call does nothing. Its places and stations went with it, and they are keyed by the mod's id,
    // so a late call would set or take away what the same mod loaded again holds, and claim_mod would name its gone
    // owner for the mod again.
    private static ModContext? Travel(string api, string capability, uint bit)
    {
        var t = RoutineNative.T;
        if (t == null) throw ServiceCaps.Unavailable(capability, "kiln.routines is not loaded");
        if ((RoutineNative.Travel(t) & bit) == 0)
            throw ServiceCaps.Unavailable(capability, RoutineNative.HasTravel(t) ? "kiln.routines does not serve travel on this build (kiln.log says why)" : "this kiln.routines is older than 1.0");
        Services.RequireTickThread(api);
        if (Mod(api) is not { } mod) return null;
        RoutineTravelDriver.CheckSession();
        RoutineNative.Claim(t, mod.Owner, mod.Info.Id);
        return mod;
    }

    // A plan with goTo or job windows, when travel does not serve them now: the exception that names the capability.
    private static void RequireTravel(RoutineNative.Table* t, RoutinePlan plan)
    {
        uint needs = 0;
        foreach (var w in plan.Windows)
            needs |= w.Task switch { RoutineKind.GoTo => RoutineNative.TravelGoTo, RoutineKind.Job => RoutineNative.TravelJob, _ => 0u };
        var missing = needs & ~RoutineNative.Travel(t);
        if (missing == 0) return;
        var capability = (missing & RoutineNative.TravelGoTo) != 0 ? Anchors : Jobs;
        throw ServiceCaps.Unavailable(capability, RoutineNative.HasTravel(t)
            ? $"the plan {plan.Key} has goTo or job windows, and kiln.routines does not serve them on this build (kiln.log says why)"
            : $"the plan {plan.Key} has goTo or job windows, and this kiln.routines is older than 1.0");
    }

    private static void CheckName(string name)
    {
        if (name == null || !RoutineIdentity.IsLocal(name))
            throw new ArgumentException($"\"{name}\" is not a local name (letters, digits, '-', '_', '.')", nameof(name));
    }

    private static void CheckPlace(int rc, string api)
    {
        if (rc == RoutineNative.InvalidArgument) throw new ArgumentException($"{api}: kiln.routines refused the place (kiln.log says why)");
        Check(rc, api);
    }

    internal static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}

/// <summary>A place of a villager as <see cref="Routines.SetPlace(Villager, string, WorldPosition)"/> or
/// <see cref="Routines.SetPlace(Villager, string, EntityId)"/> set it (<see cref="Routines.PlaceOf"/>): a point, or the
/// entity it follows. Since 1.0.</summary>
public sealed record RoutinePlace
{
    /// <summary>The point it was set to; null when it follows an entity.</summary>
    public WorldPosition? At { get; init; }
    /// <summary>The entity it follows, as SetPlace took it; <see cref="EntityId.None"/> for a point.</summary>
    public EntityId Target { get; init; }
    /// <summary>"Point (10.0, 0.0, 5.0)" or "Follows entity 42". Never null or empty.</summary>
    public string DisplayName => At is { } p ? $"Point {p}" : $"Follows entity {Target.Value}";
}

/// <summary>A station of a mod's routines (<see cref="Routines.DefineStation"/>): where its workers stand, what each job
/// reserves, and the one effect of a job. Since 1.0. Every value is the mod's choice: Kiln adds no cost, rate or cap.</summary>
public sealed record RoutineStation
{
    /// <summary>Where workers stand, one worker per spot: as many workers work at once as there are spots.</summary>
    public required IReadOnlyList<WorldPosition> Spots { get; init; }

    /// <summary>What each job reserves in an inventory before he walks there: a job waits (<c>NoIngredients</c>) while an
    /// inventory has fewer than the jobs at work reserved plus this one's. Empty: none.</summary>
    public IReadOnlyList<RoutineStock> Needs { get; init; } = [];

    /// <summary>The empty slots each job reserves in an inventory: a job waits (<c>NoOutputSpace</c>) while an inventory has
    /// fewer than the jobs at work reserved plus this one's. Empty: none.</summary>
    public IReadOnlyList<RoutineRoom> Room { get; init; } = [];

    /// <summary>The job's effect, called once per job on the tick thread when its work time is over (and once more with
    /// <see cref="RoutineJob.Replay"/> after a restart that came between its start and its end). Its outcome settles the job;
    /// an exception settles it <see cref="RoutineJobOutcome.Failed"/>. Make the effect with existing calls: ItemCosts.Take
    /// with <see cref="RoutineJob.Id"/> as its request id, Items.Give, Stations.Fill or Collect.</summary>
    public required Func<RoutineJob, Task<RoutineJobOutcome>> Work { get; init; }

    /// <summary>"Station of 2 spots". Never null or empty.</summary>
    public string DisplayName => $"Station of {Spots?.Count ?? 0} spot{(Spots?.Count == 1 ? "" : "s")}";
}

/// <summary>Items a station's job reserves (<see cref="RoutineStation.Needs"/>). Since 1.0.</summary>
/// <param name="Inventory">The inventory's owner: a chest, a station, a villager.</param>
/// <param name="Item">The item.</param>
/// <param name="Count">How many, 1 or more.</param>
public readonly record struct RoutineStock(EntityId Inventory, ItemId Item, int Count)
{
    /// <summary>"3 of item 1234 in entity 42". Never null or empty.</summary>
    public string DisplayName => $"{Count} of item {Item.Value} in entity {Inventory.Value}";
}

/// <summary>Empty slots a station's job reserves (<see cref="RoutineStation.Room"/>). Since 1.0.</summary>
/// <param name="Inventory">The inventory's owner.</param>
/// <param name="Slots">How many empty slots, 1 or more.</param>
/// <param name="Category">Which of its inventories (the generic one by default).</param>
public readonly record struct RoutineRoom(EntityId Inventory, int Slots, InventoryCategory Category = InventoryCategory.Generic)
{
    /// <summary>"2 empty slots in entity 42". Never null or empty.</summary>
    public string DisplayName => $"{Slots} empty slot{(Slots == 1 ? "" : "s")} in entity {Inventory.Value}";
}

/// <summary>One job of a station, as its <see cref="RoutineStation.Work"/> gets it. Since 1.0.</summary>
public sealed record RoutineJob
{
    /// <summary>The job's id: the same for its replay after a restart. Use it as the request id of the effect.</summary>
    public required Guid Id { get; init; }
    /// <summary>The villager.</summary>
    public required uint NpcId { get; init; }
    /// <summary>The station's name.</summary>
    public required string Station { get; init; }
    /// <summary>The index in <see cref="RoutineStation.Spots"/> of the spot he worked at.</summary>
    public int Spot { get; init; }
    /// <summary>The job task's invocation (<see cref="RoutineTaskChangedEvent.Invocation"/>); 0 on a replay (that task was
    /// the earlier session's).</summary>
    public ulong Invocation { get; init; }
    /// <summary>The effect began before a restart (or the station's mod's reload) and did not end: it may already be in the
    /// world.</summary>
    public bool Replay { get; init; }
    /// <summary>"Job at mill". Never null or empty.</summary>
    public string DisplayName => $"Job at {(string.IsNullOrEmpty(Station) ? "a station" : Station)}";
}

/// <summary>How a job ends (<see cref="RoutineStation.Work"/>, <see cref="Routines.SettleJob"/>). Since 1.0.</summary>
public enum RoutineJobOutcome
{
    /// <summary>Done: the job task completes.</summary>
    Done,
    /// <summary>Failed: the task is refused <c>JobFailed</c>.</summary>
    Failed,
    /// <summary>The ingredients were not there: refused <c>NoIngredients</c>.</summary>
    NoIngredients,
    /// <summary>The output had no room: refused <c>NoOutputSpace</c>.</summary>
    NoOutputSpace,
}
