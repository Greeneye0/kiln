// SPDX-License-Identifier: MIT
using System.Text;

namespace Kiln;

/// <summary>A buff on an entity: a player, a creature or an NPC (the game keeps them in the entity's BuffContainer, on
/// the server).</summary>
/// <param name="Id">The game's BuffTypeId: FNV-1a of the buff's GUID (<c>GameBuffs.Ids.X</c>, <see cref="Abilities.IdOf"/>).</param>
/// <param name="Slot">The game's BuffSlotType name: "Food", "Buff", "Debuff", "Rested", "TerrainDebuff".</param>
/// <param name="Remaining">Time left, when known.</param>
/// <param name="Level">Its level, when known.</param>
public sealed record EntityBuff(uint Id, string Slot, TimeSpan? Remaining = null, int Level = 0)
{
    /// <summary>The name players see for the buff, never null or empty (since 0.2.0-dev.31.35): the game's text of its
    /// name (in the game's text language on a game client; English from a Kiln catalog on a server), else one made from
    /// its id ("Buff 1a2b3c4d").</summary>
    /// <remarks>Any thread; never waits (the game's buff list is read in the background the first time).</remarks>
    public string DisplayName => DisplayNames.Buff(Id).Name;
    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.Buff(Id).Source;
    /// <summary>The buff's name in <paramref name="language"/> ("de-de"; null or "" for the game's text language), as
    /// <see cref="DisplayName"/>. Since 0.2.0-dev.31.35.</summary>
    public string DisplayNameIn(string? language) => DisplayNames.Buff(Id, language).Name;

    /// <summary>True for this buff id.</summary>
    public bool Is(uint id) => Id == id;

    /// <summary>True for this buff's GUID (its id is FNV-1a of the GUID).</summary>
    public bool Is(Guid buff) => Id == Abilities.IdOf(buff);

    /// <summary>The buff as a typed handle (<see cref="BuffId"/>: its <see cref="BuffId.DisplayName"/>, the same id as
    /// <see cref="Id"/>). Since 0.2.0-dev.32.37.</summary>
    public BuffId Buff => new(Id);

    /// <summary>True when the buff sits in one of <paramref name="slots"/> (<c>IsIn(BuffSlots.Debuff)</c>). Since
    /// 0.2.0-dev.32.37.</summary>
    public bool IsIn(BuffSlots slots) => (BuffSlotNames.Of(Slot) & slots) != 0;

    /// <summary>What kind of buff it is (<see cref="BuffTags.Of"/>): poison, fire, frost, slow, bleed, shroud, stun, wet, or a
    /// mod's own tag; empty when it has none. Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<BuffTag> Tags => BuffTags.Of(Id);

    /// <summary>True when the buff has <paramref name="tag"/> (<c>b.Has(BuffTag.Poison)</c>). Since 0.2.0-dev.32.37.</summary>
    public bool Has(BuffTag tag) => BuffTags.Has(Id, tag);
}

/// <summary>The answer to <see cref="Abilities.RemoveBuff(EntityId, Guid)"/>: whether the game's removeBuff took the
/// buff off. <see cref="Ok"/> is false with a <see cref="Reason"/> when the entity did not have it (the game's own
/// answer) or when the removal did not run.</summary>
[ServerOnly]
public sealed record BuffRemoveResult : IKilnResult
{
    internal BuffRemoveResult(EntityId target, uint buff, bool ok, string? reason)
    {
        Target = target;
        Buff = buff;
        Ok = ok;
        Reason = ok ? null : reason;
    }

    /// <summary>The entity the buff was taken from.</summary>
    public EntityId Target { get; }

    /// <summary>The buff's id (FNV-1a of its GUID).</summary>
    public uint Buff { get; }

    /// <summary>True when the game removed the buff.</summary>
    public bool Ok { get; }

    /// <summary>Why nothing was removed; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>"removed 0x… from …", or the reason.</summary>
    public override string ToString() => Ok ? $"removed buff 0x{Buff:x8} from {Target}" : $"buff 0x{Buff:x8} not removed from {Target}: {Reason}";
}

public static partial class Abilities
{
    /// <summary>The program behind <see cref="ApplyBuff"/>: applyBuff(Buff, Target, -, -, Duration), then DSELF. Built
    /// here (a keen::ImpactProgram blob) and registered at first use.</summary>
    internal static readonly Guid BuffProgram = new("6b696c6e-6275-4666-8000-000000000001");

    /// <summary>The program behind <see cref="RemoveBuff(EntityId, Guid)"/>: removeBuff(WasRemoved, Buff, Target), Done =
    /// 1, then it waits (<see cref="RemoveWaitSteps"/> steps at most) for Kiln to read its two variables and destroy its
    /// entity, and destroys itself if nobody came. Kiln polls the instance, so the answer does not depend on the native
    /// event queue (which drops events when it is full).</summary>
    internal static readonly Guid RemoveBuffProgram = new("6b696c6e-6275-4666-8000-000000000002");

    /// <summary>The remove program's variables: the buff reference, the target, the game's answer, and the done flag.</summary>
    internal const uint VarBuff = 0, VarTarget = 1, VarWasRemoved = 2, VarDone = 3;

    /// <summary>Steps a removal waits for its program's answer before it gives up (about 5 s on a dedicated server).</summary>
    internal const ulong RemoveTimeoutSteps = 120;

    /// <summary>Steps the remove program keeps its answer readable before it destroys itself. Kiln reads it at the next
    /// step; the rest is slack, and the end of it keeps an entity from waiting for good when Kiln's managed side is gone.</summary>
    internal const int RemoveWaitSteps = 30;

    internal const string NotRemovedText = "the entity has no such buff (the game's removeBuff removed nothing)";

    /// <summary>Applies a buff or debuff to an entity through the game's own applyBuff native (the path the game's
    /// programs use: the buff entity, its program, BuffNetworkData for clients). <paramref name="buff"/> is the
    /// BuffType's GUID (its id is FNV-1a of it: Abilities.IdOf(buff)); <paramref name="duration"/> null = the buff's
    /// default lifetime. <paramref name="source"/> becomes the impact's root (credit, faction checks). Returns the
    /// short-lived impact entity that applies it (it destroys itself). Tick thread.</summary>
    [TickThreadOnly]
    public static Task<EntityId> ApplyBuff(EntityId target, Guid buff, TimeSpan? duration = null, EntityId source = default)
    {
        try
        {
            Game.AssertTickThread();
            if (target.IsNone) throw new ArgumentException("no target", nameof(target));
            EnsureBuffProgram();
            var at = World.Position(target) ?? throw new ArgumentException($"entity {target} has no position", nameof(target));
            return RunTrackedBuffProgram(target, buff, at, duration, source);
        }
        catch (Exception e)
        {
            return Task.FromException<EntityId>(e);
        }
    }

    private static Task<EntityId> RunTrackedBuffProgram(EntityId target, Guid buff, WorldPosition at, TimeSpan? duration, EntityId source)
    {
        var opts = new ImpactOptions
        {
            Root = source.IsNone ? target : source,
            Configs = new ImpactConfigs { ["Buff"] = buff, ["Target"] = target, ["Duration"] = duration ?? TimeSpan.Zero },
            Tag = "abilities-buff",
        };
        if (!GemDamageTracker.HasActiveScope) return RunProgram(BuffProgram, at, opts);
        var entity = RunProgram(BuffProgram, at, opts).GetAwaiter().GetResult();
        GemDamageTracker.RecordModAppliedBuff(target, buff, entity);
        return Task.FromResult(entity);
    }

    /// <summary>Applies a buff or debuff by the game's buff id (<c>GameBuffs.Ids.X</c>, <see cref="EntityBuff.Id"/>; Rested
    /// is 0xcdbe9c80): the game's applyBuff only hashes the reference to the buff (FNV-1a of its 16 bytes), so Kiln passes
    /// 16 bytes with this id's hash, as <see cref="RemoveBuff(EntityId, uint)"/> does. Use it for a game buff whose GUID the
    /// catalog does not know (a name of its own, not an ApplyBuff overload: a method group of mod API 0.2.0-dev.26 takes no
    /// new overload); otherwise as <see cref="ApplyBuff(EntityId, Guid, TimeSpan?, EntityId)"/>: the game's own
    /// applyBuff, the buff's default lifetime when <paramref name="duration"/> is null, the impact's root
    /// <paramref name="source"/>, and the task gives the short-lived impact entity. A bad argument (buff id 0, no target, a
    /// target with no position) faults the task, as for the GUID overload. An id no BuffType of the game has is not
    /// checked here: the game's applyBuff finds no buff, logs "[apply buff] Unknown Buff" and applies nothing, and the task
    /// still gives the impact entity (read <see cref="BuffsOf"/> to see what the entity has). Tick thread, server: on a
    /// dedicated server, and in a game that hosts its world (a solo world too); a joined player's game sees the buff's
    /// icon as the game sends it. Since mod API 0.2.30.</summary>
    [TickThreadOnly]
    public static Task<EntityId> ApplyBuffById(EntityId target, uint buffId, TimeSpan? duration = null, EntityId source = default)
    {
        if (buffId == 0) return Task.FromException<EntityId>(new ArgumentException("buff id 0 names no buff", nameof(buffId)));
        return ApplyBuff(target, BuffRefOf(buffId), duration, source);
    }

    /// <summary>The longest time <see cref="RenewBuff"/> gives a buff (it stays finite).</summary>
    internal static readonly TimeSpan MaxRenewal = TimeSpan.FromDays(7);

    /// <summary>Sets a buff's time left to <paramref name="duration"/> from now, with no gap: the buff stays on, its
    /// effects with it, and its end moves (Living Legends #31: a remove and a new application left the player without it
    /// for about 2 s). Kiln gives the buff entity the new lifetime (its <c>LifeTime</c>) and then runs the game's own
    /// applyBuff, which for a buff the entity already has keeps the one buff entity and sets its end to now + that lifetime
    /// (a buff type of the game's <c>ResetTime</c> kind), or puts a new one of that lifetime in its place in the same step
    /// (<c>Replace</c>, <c>ReplaceAtEnd</c>); a joined player's game is sent the buff as the game sends its own renewals.
    /// A buff type of the game's <c>Invalid</c> kind is not renewed (the game refuses it, and its end stays). A buff the
    /// entity does not have is applied, as <see cref="ApplyBuffById"/>. <paramref name="buffId"/> is
    /// the game's buff id (<c>GameBuffs.Ids.X</c>, <see cref="EntityBuff.Id"/>); <paramref name="source"/> becomes the
    /// impact's root; the task gives the short-lived impact entity, as for <see cref="ApplyBuffById"/>. Read
    /// <see cref="BuffsOf"/> a step or two later to see the new <see cref="EntityBuff.Remaining"/>. A bad argument faults
    /// the task: buff id 0, no target, a <paramref name="duration"/> of zero or less, or over 7 days. Tick thread, server:
    /// a dedicated server, and a game that hosts its world (a solo world too). Since 0.2.0-dev.31.34 (mod API 0.2.31).</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    public static Task<EntityId> RenewBuff(EntityId target, uint buffId, TimeSpan duration, EntityId source = default)
    {
        if (BuffRenewal.Refusal(target, buffId, duration) is { } bad) return Task.FromException<EntityId>(bad);
        try
        {
            Game.AssertTickThread();
            AbilitiesCaps.Require(AbilitiesCaps.Buffs);
            AbilitiesCaps.Require(AbilitiesCaps.BuffList);
        }
        catch (Exception e)
        {
            return Task.FromException<EntityId>(e);
        }
        return Renewal.Renew(target, buffId, duration, source);
    }

    internal static readonly BuffRenewal Renewal = new();

    /// <summary>RenewBuff's steps over seams (tests).</summary>
    internal sealed class BuffRenewal
    {
        /// <summary>The buff entity of this id on the target (its BuffContainer slot), or none.</summary>
        internal Func<EntityId, uint, EntityId> FindBuff = static (target, id) => PlayerStates.BuffEntityOf(target, id);

        internal Func<EntityId, long?> ReadLifeTime = static buff =>
            World.TryRead<long>(buff, "LifeTime", out var lifetime) ? lifetime : null;

        /// <summary>The buff entity's lifetime, in the game's nanoseconds: LifeTime.lifeTime (+0). False when it has none.
        /// Not BuffNetworkData, the replicated copy: its one writer is the game's buff_network program, which copies it
        /// from LifeTime every step (server and client exes' program tables), through the game's write tracking.</summary>
        internal Func<EntityId, long, bool> SetLifeTime = static (buff, ns) => World.WriteRaw(buff, "LifeTime", 0, ns);

        /// <summary>The game's applyBuff of this id (ApplyBuffById).</summary>
        // ApplyBuff and RunProgram stage the impact synchronously on this tick and return a completed task.
        internal Func<EntityId, uint, TimeSpan, EntityId, EntityId> Apply = static (target, id, duration, source) =>
            ApplyBuff(target, BuffRefOf(id), duration, source).GetAwaiter().GetResult();

        /// <summary>What is wrong with the arguments, or null.</summary>
        internal static Exception? Refusal(EntityId target, uint buffId, TimeSpan duration) =>
            buffId == 0 ? new ArgumentException("buff id 0 names no buff", nameof(buffId))
            : target.IsNone ? new ArgumentException("no target", nameof(target))
            : !(duration > TimeSpan.Zero && duration <= MaxRenewal)
                ? new ArgumentOutOfRangeException(nameof(duration), duration, $"a renewal gives a buff more than 0 and at most {MaxRenewal.TotalDays:0} days")
                : null;

        internal Task<EntityId> Renew(EntityId target, uint buffId, TimeSpan duration, EntityId source)
        {
            if (Refusal(target, buffId, duration) is { } bad) return Task.FromException<EntityId>(bad);
            try
            {
                // The game's applyBuffCore (S 0x15e130, 26430253) for a buff the entity has in that slot reads the buff
                // type's applyType (+5): ResetTime sets the buff entity's LifeTime end to now + its lifetime (0x15e6af:
                // [+8] = now + [+0]), not to the new duration; Replace and ReplaceAtEnd destroy it and make a new one of
                // the new duration in the same call; Invalid refuses. So the lifetime goes first, and the game's own
                // renewal does the rest.
                var buff = FindBuff(target, buffId);
                if (buff.IsNone) return Task.FromResult(Apply(target, buffId, duration, source));
                if (ReadLifeTime(buff) is not { } previous || !SetLifeTime(buff, duration.Ticks * 100))
                    throw new InvalidOperationException($"RenewBuff: cannot update LifeTime on buff entity {buff}");
                if (GemDamageTracker.HasActiveScope) GemDamageTracker.RecordModExistingBuff(buff);
                try
                {
                    return Task.FromResult(Apply(target, buffId, duration, source));
                }
                catch (Exception e)
                {
                    if (!SetLifeTime(buff, previous))
                        throw new InvalidOperationException($"RenewBuff: could not restore LifeTime on buff entity {buff} after the impact failed", e);
                    throw;
                }
            }
            catch (Exception e)
            {
                return Task.FromException<EntityId>(e);
            }
        }
    }

    /// <summary>The 16 bytes Kiln passes for a buff id (<see cref="GuidWithId"/>), made once per id.</summary>
    internal static Guid BuffRefOf(uint buffId)
    {
        lock (GuidsById)
        {
            if (!GuidsById.TryGetValue(buffId, out var g)) GuidsById[buffId] = g = GuidWithId(buffId);
            return g;
        }
    }

    private static void EnsureBuffProgram() =>
        EnsureProgram(static () => Programs.Info(Programs.IdOf(BuffProgram)) is not null,
            static () => RegisterKilnProgram(BuildBuffProgram()), "ApplyBuff");

    // Kiln's program: not the gated mod call. True = it waits (the world's registry is not loaded yet).
    private static bool RegisterKilnProgram(byte[] blob)
    {
        Programs.RegisterCore(blob, out var waiting);
        return waiting;
    }

    /// <summary>Kiln's own programs (ApplyBuff's, RemoveBuff's) in the running world's ImpactRegistry. Asked of the live
    /// registry at every call and never remembered: a world change empties the registry, and the next world's may sit
    /// at the same address (#108). A registration after a world change puts the program back (kiln.abilities keeps
    /// it), so it succeeds; while the next world is still loading it waits and the call says so.</summary>
    internal static void EnsureProgram(Func<bool> inRegistry, Func<bool> register, string api)
    {
        if (inRegistry()) return;
        if (register()) throw new InvalidOperationException($"{api}: the game's ImpactRegistry is not loaded yet");
        if (!inRegistry())
            throw new InvalidOperationException($"{api}: Kiln's program was registered but this world's ImpactRegistry does not list it");
    }

    private static byte[] BuildBuffProgram()
    {
        const uint hBuff = 0xFFFF0000, hTarget = 0xFFFF0001, hDuration = 0xFFFF0002;
        uint[] code =
        [
            11, hDuration, 12, 12, 11, hTarget, 11, hBuff,  // args[4] Duration, [3] 0, [2] 0 (no damage), [1] Target, [0] Buff
            19, 0x6b696c01, 0x91f30b26,                      // ECALL applyBuff
            27, 29, 30,                                      // POP, DSELF, HALT
        ];
        // keen types: BuffTypeReference 0x305916d9 (16 B), ecs EntityId 0x737c8f86 (4 B), Time 0xdfe4e404 (8 B)
        (string Name, uint Type, int Size)[] vars = [("Buff::value", 0x305916d9, 16), ("Target::value", 0x737c8f86, 4),
            ("Duration::value", 0xdfe4e404, 8)];
        return ProgramBlob.Build(BuffProgram, code, [30], vars);
    }

    // ---------------------------------------------------------------------------------------------- remove ---------

    private sealed class Removal
    {
        public required EntityId Impact;
        public required EntityId Target;
        public required uint Buff;
        public required ulong Since;
        public required ModContext? Mod;
        public required TaskCompletionSource<BuffRemoveResult> Done;
    }

    // impact entity -> removal waiting for its program; polled by a service tick every step, and ended when the server
    // world closes (ServerStoppingEvent comes on the destroying thread on a client: hence the lock)
    private static readonly Dictionary<uint, Removal> Removals = new();
    private static int _closeHooked;
    private static bool _closed;  // the server world is closing: no step will read a removal's answer (under the Removals lock)

    /// <summary>The server world closed and no step has run since: a removal asked for now would never be answered.</summary>
    internal static bool RemovalsClosed
    {
        get { lock (Removals) return _closed; }
    }

    internal const string ClosingText = "the server world is closing: the removal was not started";

    private static readonly Dictionary<uint, Guid> GuidsById = new();
    private static IDisposable? _removalTick;
    private static ulong _removalStep;

    /// <summary>True while a removal waits for its program.</summary>
    internal static bool RemovalsPending
    {
        get { lock (Removals) return Removals.Count > 0; }
    }

    /// <summary>Takes a buff off an entity (a player, a creature, an NPC) through the game's own removeBuff native, the
    /// call the game's programs use: the buff entity goes, and with it the buff's effect and its icon on the clients.
    /// <paramref name="buff"/> is the BuffType's GUID (its id is FNV-1a of it). The removal runs in a small program Kiln
    /// builds and registers at first use; it waits one step, so the result comes about two steps later. The result is
    /// the game's own answer: <see cref="BuffRemoveResult.Ok"/> false when the entity did not have the buff. On success
    /// <see cref="BuffRemovedEvent"/> is posted. Tick thread, server.</summary>
    /// <exception cref="ArgumentException"><paramref name="target"/> is none or not in the world.</exception>
    /// <exception cref="KilnUnavailableException"><c>abilities.buffs</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the game's ImpactRegistry is not loaded yet.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    public static Task<BuffRemoveResult> RemoveBuff(EntityId target, Guid buff) => Remove(target, buff, IdOf(buff));

    /// <summary>Takes a buff off an entity by its id (<c>GameBuffs.Ids.X</c>, <see cref="EntityBuff.Id"/>): the game's
    /// removeBuff only hashes the GUID, so Kiln passes 16 bytes with this id's hash. Otherwise as
    /// <see cref="RemoveBuff(EntityId, Guid)"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="target"/> is none or not in the world, or
    /// <paramref name="buffId"/> is 0.</exception>
    /// <exception cref="KilnUnavailableException"><c>abilities.buffs</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the game's ImpactRegistry is not loaded yet.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    public static Task<BuffRemoveResult> RemoveBuff(EntityId target, uint buffId)
    {
        if (buffId == 0) throw new ArgumentException("buff id 0 names no buff", nameof(buffId));
        return Remove(target, BuffRefOf(buffId), buffId);
    }

    /// <summary>Cleanses an entity: takes off every buff it has in <paramref name="slots"/> (<c>BuffSlots.Debuff</c>: every
    /// debuff; <c>BuffSlots.Debuff | BuffSlots.TerrainDebuff</c>; <c>BuffSlots.All</c>), each through the game's own
    /// removeBuff as <see cref="RemoveBuff(EntityId, uint)"/> does (the HUD, the effect and the timers stay the game's; a
    /// <see cref="BuffRemovedEvent"/> for each). The task gives one <see cref="BuffRemoveResult"/> per buff it tried, in the
    /// order of <see cref="BuffsOf"/> (empty when the entity had none there), about two steps later. To take off some of them,
    /// read <see cref="BuffsOf"/> and call <see cref="RemoveBuff(EntityId, uint)"/> for those (<see cref="EntityBuff.IsIn"/>
    /// tells the slot). Tick thread, server. Since 0.2.0-dev.32.37.</summary>
    /// <example><code>
    /// var cured = await Abilities.RemoveBuffs(player.Entity, BuffSlots.Debuff);   // a cleansing tonic of your own
    /// Log.Info($"took off {cured.Count(r =&gt; r.Ok)} debuff(s)");
    /// </code></example>
    /// <remarks>A buff whose removal cannot start (the game's ImpactRegistry not loaded yet, the world closing) gets a
    /// result with <see cref="BuffRemoveResult.Ok"/> false and the reason; the others are still taken off.</remarks>
    /// <exception cref="ArgumentException"><paramref name="target"/> is none or not in the world, or
    /// <paramref name="slots"/> names no slot.</exception>
    /// <exception cref="KilnUnavailableException"><c>abilities.buffs</c> or <c>abilities.buff_list</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    public static Task<IReadOnlyList<BuffRemoveResult>> RemoveBuffs(EntityId target, BuffSlots slots)
    {
        Game.AssertTickThread();
        if ((slots & BuffSlots.All) == BuffSlots.None) throw new ArgumentException("no buff slot named", nameof(slots));
        if (target.IsNone) throw new ArgumentException("no target", nameof(target));
        AbilitiesCaps.Require(AbilitiesCaps.Buffs);
        if (World.Position(target) is null) throw new ArgumentException($"entity {target} is not in the world (no position)", nameof(target));
        return RemoveAll(target, BuffsOf(target), slots, static (t, id) => RemoveBuff(t, id));
    }

    /// <summary>Cleanses an entity of one kind of buff: takes off every buff it has in <paramref name="slots"/> (the debuffs
    /// unless told otherwise) that has <paramref name="tag"/> (<see cref="BuffTags.Of"/>: <c>BuffTag.Poison</c> takes off
    /// every Poisoned and Hemotoxin, <c>BuffTag.Fire</c> every burn), each through the game's own removeBuff as
    /// <see cref="RemoveBuffs"/> does. The task gives one <see cref="BuffRemoveResult"/> per buff it tried, in the order of
    /// <see cref="BuffsOf"/> (empty when it had none), about two steps later. Tick thread, server. Since 0.2.0-dev.32.37.</summary>
    /// <example><code>
    /// var cured = await Abilities.RemoveBuffsTagged(player.Entity, BuffTag.Poison);   // an antidote
    /// </code></example>
    /// <exception cref="ArgumentException"><paramref name="target"/> is none or not in the world, <paramref name="tag"/> is
    /// <c>default</c>, or <paramref name="slots"/> names no slot.</exception>
    /// <exception cref="KilnUnavailableException"><c>abilities.buffs</c> or <c>abilities.buff_list</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    public static Task<IReadOnlyList<BuffRemoveResult>> RemoveBuffsTagged(EntityId target, BuffTag tag, BuffSlots slots = BuffSlots.Debuff | BuffSlots.TerrainDebuff)
    {
        Game.AssertTickThread();
        if (tag.IsNone) throw new ArgumentException("no tag", nameof(tag));
        if ((slots & BuffSlots.All) == BuffSlots.None) throw new ArgumentException("no buff slot named", nameof(slots));
        if (target.IsNone) throw new ArgumentException("no target", nameof(target));
        AbilitiesCaps.Require(AbilitiesCaps.Buffs);
        if (World.Position(target) is null) throw new ArgumentException($"entity {target} is not in the world (no position)", nameof(target));
        return RemoveAll(target, BuffsOf(target), slots, static (t, id) => RemoveBuff(t, id), b => b.Has(tag));
    }

    /// <summary>RemoveBuffs over its seams (tests): the ids of <paramref name="buffs"/> in <paramref name="slots"/> (and that
    /// <paramref name="which"/> takes), each once, removed by <paramref name="remove"/>. A removal that throws is a result that
    /// says why (the others go on).</summary>
    internal static Task<IReadOnlyList<BuffRemoveResult>> RemoveAll(EntityId target, IReadOnlyList<EntityBuff> buffs,
        BuffSlots slots, Func<EntityId, uint, Task<BuffRemoveResult>> remove, Func<EntityBuff, bool>? which = null)
    {
        var tasks = new List<Task<BuffRemoveResult>>();
        var seen = new HashSet<uint>();
        foreach (var b in buffs)
        {
            if (b.Id == 0 || !b.IsIn(slots) || (which != null && !which(b)) || !seen.Add(b.Id)) continue;
            Task<BuffRemoveResult> t;
            try { t = remove(target, b.Id); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException or KilnUnavailableException)
            {
                t = Task.FromResult(new BuffRemoveResult(target, b.Id, false, e.Message));
            }
            tasks.Add(t);
        }
        if (tasks.Count == 0) return Task.FromResult<IReadOnlyList<BuffRemoveResult>>([]);
        return Collect(tasks);

        static async Task<IReadOnlyList<BuffRemoveResult>> Collect(List<Task<BuffRemoveResult>> tasks) =>
            await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>Every buff on an entity (a player, a creature, an NPC), from the game's buff slots. The game keeps them
    /// on the server only: on a joined client the list is empty. Tick thread.</summary>
    /// <exception cref="KilnUnavailableException"><c>abilities.buff_list</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    public static IReadOnlyList<EntityBuff> BuffsOf(EntityId entity)
    {
        Game.AssertTickThread();  // off the thread kiln.players answers "wrong thread", which would read as "no buffs"
        AbilitiesCaps.Require(AbilitiesCaps.BuffList);
        if (entity.IsNone) return [];
        var list = PlayerStates.BuffsOf(entity);  // kiln.players reads any entity's BuffContainer
        var r = new EntityBuff[list.Count];
        for (var i = 0; i < r.Length; i++) r[i] = new EntityBuff(list[i].Id, list[i].Slot, list[i].Remaining, list[i].Level);
        return r;
    }

    private static Task<BuffRemoveResult> Remove(EntityId target, Guid buff, uint id)
    {
        Game.AssertTickThread();
        if (target.IsNone) throw new ArgumentException("no target", nameof(target));
        AbilitiesCaps.Require(AbilitiesCaps.Buffs);
        var at = World.Position(target) ?? throw new ArgumentException($"entity {target} is not in the world (no position)", nameof(target));
        HookWorld();
        // Asked for while the server world closes (a handler of the stop, a mod's OnUnload): the world is still there
        // and would take the helper, but no step runs any more to read its answer. A result, not a task that never ends.
        if (!Admits(RemovalsClosed, Lifecycle.Phase)) return Task.FromResult(new BuffRemoveResult(target, id, false, ClosingText));
        EnsureRemoveProgram();
        EntityId e;
        try
        {
            e = RunProgram(RemoveBuffProgram, at, new ImpactOptions
            {
                Root = target,
                Configs = new ImpactConfigs { ["Buff"] = buff, ["Target"] = target },
                Tag = "abilities-unbuff",
            }).GetAwaiter().GetResult();
        }
        catch (SpawnException x)
        {
            // the game refused the removal's impact entity: a refusal, not a bad argument
            return Task.FromResult(new BuffRemoveResult(target, id, false, $"the game refused the removal's impact: {x.Message}"));
        }
        var r = new Removal
        {
            Impact = e, Target = target, Buff = id, Since = _removalStep, Mod = ModContext.CurrentMod,
            Done = new TaskCompletionSource<BuffRemoveResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        lock (Removals)
        {
            if (!_closed)
            {
                Removals[e.Value] = r;
                return r.Done.Task;
            }
        }
        // the world began to close between the check above and here
        try { Spawn.Destroy(e); }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or SpawnException) { }
        return Task.FromResult(new BuffRemoveResult(target, id, false, ClosingText));
    }

    // Kiln's own subscription (not the calling mod's, which would end with that mod): when the server world closes, no
    // step polls any more (a client is back in its menu), so the waiting removals end here.
    // The step that polls is set up with it, before anything can fail: it is also what opens removals again in the
    // next session (a first removal whose helper the game refused used to leave only the closing half behind).
    private static void HookWorld()
    {
        if (Interlocked.Exchange(ref _closeHooked, 1) == 1) return;
        var outer = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;
        try
        {
            Events.On<ServerStoppingEvent>(_ => CloseRemovals());
            _removalTick ??= ServiceTick.Add("kiln.abilities removals", static (in TickInfo t) => PollRemovals());
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>Whether a removal may start. Not while the world closes: Kiln's own handler of the stop says so
    /// (<paramref name="closed"/>), and so does the server's phase, which also covers the first removal ever asked for
    /// from inside a handler of that same stop (Kiln's handler is added too late to be called for it).</summary>
    internal static bool Admits(bool closed, ServerPhase phase) => !closed && phase != ServerPhase.Stopping;

    /// <summary>The server world closes: every waiting removal ends, not removed, with that reason.</summary>
    internal static void CloseRemovals()
    {
        List<Removal> open;
        lock (Removals)
        {
            _closed = true;
            open = Removals.Values.ToList();
            Removals.Clear();
        }
        foreach (var r in open) Finish(r, false, ReasonOf(RemovalState.WorldClosed));
        CloseRevives();
    }

    /// <summary>What a pending removal's program says now. Pure, for the tests.</summary>
    internal enum RemovalState { Waiting, Removed, NotRemoved, Gone, WorldClosed, TimedOut }

    /// <summary>The removal's state from what was read this step: a server world running, the impact entity there, its
    /// done flag and the game's answer (null: not readable yet), and its age in steps.</summary>
    internal static RemovalState Judge(bool worldRunning, bool impactExists, bool? done, bool wasRemoved, ulong age) =>
        !worldRunning ? RemovalState.WorldClosed
        : done == true ? (wasRemoved ? RemovalState.Removed : RemovalState.NotRemoved)
        : !impactExists ? RemovalState.Gone
        : age > RemoveTimeoutSteps ? RemovalState.TimedOut
        : RemovalState.Waiting;

    internal static string? ReasonOf(RemovalState s) => s switch
    {
        RemovalState.NotRemoved => NotRemovedText,
        RemovalState.Gone => "the removal's impact went away before its answer was read (canceled or destroyed)",
        RemovalState.WorldClosed => "the server world closed before the removal ran",
        RemovalState.TimedOut => $"the removal program did not answer within {RemoveTimeoutSteps} steps",
        _ => null,
    };

    // every step while removals wait: read each program's done flag and answer from its live instance
    internal static unsafe void PollRemovals()
    {
        _removalStep++;
        List<Removal> open;
        lock (Removals)
        {
            _closed = false;  // a step runs: answers are read again (a new session after a closed one)
        }
        PollRevives();  // Players.Revive's programs (Revive/PlayerRevives.cs, since 0.2.0-dev.33.23): the same step
        lock (Removals)
        {
            if (Removals.Count == 0) return;
            open = Removals.Values.ToList();
        }
        var running = Spawn.WorldRunning;
        foreach (var r in open)
        {
            bool exists = false, removed = false;
            bool? done = null;
            if (running && World.Available && World.TryRead<ImpactComponentRaw>(r.Impact, "Impact", out var c))
            {
                exists = true;
                var t = AbilitiesNative.T;
                byte d = 0, w = 0;
                uint len;
                if (t != null && c.ImpactId != 0 && t->InstanceRead(c.ImpactId, VarDone, &d, 1, &len) == AbilitiesNative.Ok)
                {
                    // done only counts with the answer beside it: a read that fails is asked again at the next step
                    if (d == 0) done = false;
                    else if (t->InstanceRead(c.ImpactId, VarWasRemoved, &w, 1, &len) == AbilitiesNative.Ok)
                    {
                        done = true;
                        removed = w != 0;
                    }
                }
            }
            var state = Judge(running, exists, done, removed, _removalStep - r.Since);
            if (state == RemovalState.Waiting) continue;
            lock (Removals)
                if (!Removals.Remove(r.Impact.Value)) continue;  // the world closed meanwhile and ended it
            if (exists)
            {
                try { Spawn.Destroy(r.Impact); }
                catch (Exception x) when (x is InvalidOperationException or NotSupportedException or SpawnException) { }
            }
            Finish(r, state == RemovalState.Removed, ReasonOf(state));
        }
    }

    private static void Finish(Removal r, bool removed, string? reason)
    {
        if (removed && Events.HasSubscribers<BuffRemovedEvent>())
        {
            try
            {
                Events.Post(new BuffRemovedEvent(r.Target, r.Buff, r.Mod?.Info.Id));
            }
            catch (Exception ex)
            {
                ModLog.Error($"abilities: BuffRemovedEvent: {ex.Message}");
            }
        }
        if (removed) BuffWatcher.NoteRemoved(r.Target, r.Buff, r.Mod?.Info.Id);
        r.Done.TrySetResult(new BuffRemoveResult(r.Target, r.Buff, removed, reason));
    }

    private static void EnsureRemoveProgram() =>
        EnsureProgram(static () => Programs.Info(Programs.IdOf(RemoveBuffProgram)) is not null,
            static () => RegisterKilnProgram(BuildRemoveProgram()), "RemoveBuff");

    internal static byte[] BuildRemoveProgram()
    {
        const uint hBuff = 0xFFFF0000 | VarBuff, hTarget = 0xFFFF0000 | VarTarget, hWas = 0xFFFF0000 | VarWasRemoved,
            hDone = 0xFFFF0000 | VarDone;
        uint[] code =
        [
            11, hTarget, 11, hBuff, 11, hWas,            // 0: args[2] entity, [1] buffType, [0] wasRemoved (out)
            19, 0x6b696c02, 0xca687904,                  // 6: ECALL removeBuff
            27,                                          // 9: POP
            13, 24, hDone,                               // 10: Done = 1 (ICONST1, GSTORE)
            .. Enumerable.Repeat(28u, RemoveWaitSteps),  // 13: RVM, one a step: Kiln reads the answer and destroys the entity
            29, 30,                                      // DSELF, HALT: nobody came
        ];
        // keen types: BuffTypeReference 0x305916d9 (16 B), ecs EntityId 0x737c8f86 (4 B), bool 0xc894953d (1 B)
        (string Name, uint Type, int Size)[] vars = [("Buff::value", 0x305916d9, 16), ("Target::value", 0x737c8f86, 4),
            ("WasRemoved::value", 0xc894953d, 1), ("Done::value", 0xc894953d, 1)];
        return ProgramBlob.Build(RemoveBuffProgram, code, [30], vars);
    }

    /// <summary>16 bytes whose FNV-1a is <paramref name="id"/> (the engine only hashes a buff reference). Each byte step
    /// of FNV-1a can be undone, so the last four bytes are found by meeting in the middle.</summary>
    internal static Guid GuidWithId(uint id)
    {
        const uint Prime = 0x01000193, Inverse = 0x359c449b;
        for (byte salt = 0; salt < 255; salt++)
        {
            var bytes = new byte[16];
            for (var i = 0; i < 12; i++) bytes[i] = (byte)(0x4b + i * 7 + salt);
            var a = 0x811c9dc5u;
            for (var i = 0; i < 12; i++) a = (a ^ bytes[i]) * Prime;
            var forward = new Dictionary<uint, ushort>(65536);
            for (var x = 0; x < 65536; x++)
                forward[(((a ^ (uint)(x & 0xff)) * Prime) ^ (uint)(x >> 8)) * Prime] = (ushort)x;
            for (var y = 0; y < 65536; y++)
            {
                var back = ((id * Inverse) ^ (uint)(y >> 8)) * Inverse ^ (uint)(y & 0xff);
                if (!forward.TryGetValue(back, out var x)) continue;
                bytes[12] = (byte)x; bytes[13] = (byte)(x >> 8); bytes[14] = (byte)y; bytes[15] = (byte)(y >> 8);
                var guid = new Guid(bytes);
                if (IdOf(guid) == id) return guid;
            }
        }
        throw new InvalidOperationException($"no 16 bytes with the hash 0x{id:x8}");
    }
}

/// <summary>Writes keen::ImpactProgram blobs (docs/kiln/services/abilities.md, "contract").</summary>
internal static class ProgramBlob
{
    public static byte[] Build(Guid guid, uint[] code, uint[] shutdown, (string Name, uint Type, int Size)[] vars)
    {
        var names = vars.Select(v => Encoding.UTF8.GetBytes(v.Name)).ToArray();
        var dataSize = vars.Sum(v => v.Size);
        var codeOff = 64;
        var shutOff = codeOff + code.Length * 4;
        var layoutOff = shutOff + shutdown.Length * 4;
        var namesOff = layoutOff + vars.Length * 24;
        var dataOff = namesOff + names.Sum(n => n.Length);
        var b = new byte[(dataOff + dataSize + 3) & ~3];
        var g = guid.ToByteArray();
        BitConverter.GetBytes(AbilitiesNative.Fnv(g)).CopyTo(b, 0);
        g.CopyTo(b, 4);
        BitConverter.GetBytes((ushort)256).CopyTo(b, 0x14);
        void Arr(int field, int target, int count)
        {
            BitConverter.GetBytes(count == 0 ? 0 : target - field).CopyTo(b, field);
            BitConverter.GetBytes(count).CopyTo(b, field + 4);
        }
        Arr(0x18, codeOff, code.Length);
        Arr(0x20, shutOff, shutdown.Length);
        Arr(0x28, layoutOff, vars.Length);
        Arr(0x30, dataOff, dataSize);
        for (var i = 0; i < code.Length; i++) BitConverter.GetBytes(code[i]).CopyTo(b, codeOff + i * 4);
        for (var i = 0; i < shutdown.Length; i++) BitConverter.GetBytes(shutdown[i]).CopyTo(b, shutOff + i * 4);
        int nameAt = namesOff, dataAt = 0;
        for (var i = 0; i < vars.Length; i++)
        {
            var e = layoutOff + i * 24;
            BitConverter.GetBytes(AbilitiesNative.Fnv(names[i])).CopyTo(b, e);
            BitConverter.GetBytes(vars[i].Type).CopyTo(b, e + 8);
            BitConverter.GetBytes((ushort)vars[i].Size).CopyTo(b, e + 12);
            BitConverter.GetBytes((ushort)dataAt).CopyTo(b, e + 14);
            BitConverter.GetBytes(nameAt - (e + 16)).CopyTo(b, e + 16);
            BitConverter.GetBytes(names[i].Length).CopyTo(b, e + 20);
            names[i].CopyTo(b, nameAt);
            nameAt += names[i].Length;
            dataAt += vars[i].Size;
        }
        return b;
    }
}
