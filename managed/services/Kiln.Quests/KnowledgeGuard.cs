// SPDX-License-Identifier: MIT
// The experience guard's refusals (0.2.0-dev.32.14, kf-api-fixes): which one a refusal is (kiln_knowledge.h
// experience_guard_ex), "not ready yet" apart from "unavailable on this build", and a ready signal to wait for
// (docs/kiln/services/knowledge.md "Shared progression").
using System.Diagnostics;

namespace Kiln;

/// <summary>What <see cref="KnowledgeScope.TryWithholdExperience"/> did. Since 0.2.0-dev.32.14.</summary>
public enum KnowledgeGuardOutcome
{
    /// <summary>The ids are held for the player (an empty list: this mod's ids for the player were released).</summary>
    Held = 0,
    /// <summary>Not yet, nothing changed: quest rewards cannot be withheld on this build, so Kiln must read the journal to
    /// tell a quest's entry id from other ids, and it is not read yet (it is, in the world's first steps). Try again once
    /// <see cref="KnowledgeShareStatus.GuardReady"/> is true (<see cref="Knowledge.WhenGuardReady"/> waits for it).</summary>
    NotReady = 1,
    /// <summary>The player is not in game (not joined yet, left, or there is no world), nothing changed: set the ids again
    /// when they join.</summary>
    PlayerNotInGame = 2,
    /// <summary>The guard does not work on this build, or a fault turned it off (capability <c>quests.experience_guard</c>);
    /// nothing changed.</summary>
    Unavailable = 3,
    /// <summary>An id is a quest's entry id, and quest-reward XP cannot be withheld on this build (capability
    /// <c>quests.quest_reward_guard</c>); nothing changed.</summary>
    QuestRewardsUnavailable = 4,
}

/// <summary>What <see cref="KnowledgeScope.TryWithholdExperience"/> did: the ids are held (<see cref="Ok"/>), or which
/// refusal it was and why. Since 0.2.0-dev.32.14.</summary>
/// <param name="Player">The player.</param>
/// <param name="Outcome">Held, or which refusal.</param>
/// <param name="Reason">Why it was refused, in words; empty when held.</param>
public sealed record KnowledgeGuardResult(EntityId Player, KnowledgeGuardOutcome Outcome, string Reason) : IKilnResult
{
    /// <summary>True when the ids are held (<see cref="KnowledgeGuardOutcome.Held"/>).</summary>
    public bool Ok => Outcome == KnowledgeGuardOutcome.Held;

    string? IKilnResult.Reason => Ok ? null : Reason;

    /// <summary>The player and the outcome, with the reason of a refusal.</summary>
    public override string ToString() => Ok ? $"experience guard of player {Player}: held" : $"experience guard of player {Player}: {Outcome}: {Reason}";
}

public sealed partial class KnowledgeScope
{
    /// <summary><see cref="WithholdExperience"/> with its refusals as a result instead of exceptions: the ids are held for
    /// the player, or <see cref="KnowledgeGuardResult.Outcome"/> says which refusal it was: not ready yet (the journal is not
    /// read: try again once <see cref="KnowledgeShareStatus.GuardReady"/>, <see cref="Knowledge.WhenGuardReady"/>), the
    /// player is not in game, the guard does not work here, or quest rewards cannot be withheld here. Nothing changes on a
    /// refusal. An empty list (a release) is always held. Tick thread, a player scope. Since 0.2.0-dev.32.14.</summary>
    /// <param name="ids">The knowledge ids.</param>
    /// <exception cref="InvalidOperationException">The world scope, not the tick thread, or this mod's access is revoked.</exception>
    /// <exception cref="ArgumentException">More than 65,536 ids, or the entity is no player slot.</exception>
    /// <seealso cref="WithheldExperience"/>
    [TickThreadOnly]
    public KnowledgeGuardResult TryWithholdExperience(IReadOnlyCollection<uint> ids) => Withhold(ids, nameof(TryWithholdExperience));

    private unsafe KnowledgeGuardResult Withhold(IReadOnlyCollection<uint> ids, string api)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (IsWorld) throw new InvalidOperationException($"Knowledge.World.{api}: XP is per player; use Knowledge.For(player)");
        Services.RequireTickThread($"Knowledge.{api}");
        var t = KnowledgeNative.T;
        if (t == null) return Refused(KnowledgeGuardOutcome.Unavailable, "kiln.knowledge is not loaded on this server");
        var s = KnowledgeNative.Share(t);
        if (s == null) return Refused(KnowledgeGuardOutcome.Unavailable, "this kiln.knowledge is older than 0.2.0-dev.32.13");
        var ex = KnowledgeNative.GuardEx(t);
        var a = ids.ToArray();
        int rc;
        uint why = KnowledgeNative.GuardOk;
        fixed (uint* p = a)
            rc = ex != null && ex->ExperienceGuardEx != null
                ? ex->ExperienceGuardEx(Services.CallerOwner, Target.Value, p, (uint)a.Length, &why)
                : s->ExperienceGuard(Services.CallerOwner, Target.Value, p, (uint)a.Length);
        if (rc == KnowledgeNative.Ok)
        {
            WithheldIds.Set(Services.CallerOwner, Target, a);
            return new KnowledgeGuardResult(Target, KnowledgeGuardOutcome.Held, "");
        }
        if (rc != KnowledgeNative.Unavailable) KnowledgeNative.Check(rc, api);   // the wrong thread, bad arguments, a revoked mod
        var st = Knowledge.ShareStatus;
        var detail = st is { Reason.Length: > 0 } ? st.Reason : "see Knowledge.ShareStatus";
        if (ex == null || ex->ExperienceGuardEx == null)
        {
            // a kiln.knowledge before 0.2.0-dev.32.14 does not say which refusal it was: the status says what it can
            if (st is not { ExperienceGuard: true }) why = KnowledgeNative.GuardUnavailable;
            else if (!st.QuestRewardGuard && a.Length > 0)
                return Refused(KnowledgeGuardOutcome.QuestRewardsUnavailable, "an id is a quest's entry id (or the journal is not read yet: " +
                    "this kiln.knowledge is older than 0.2.0-dev.32.14 and does not say which), and quest-reward XP cannot be withheld on this build: " + detail);
            else why = KnowledgeNative.GuardNotInGame;
        }
        return why switch
        {
            KnowledgeNative.GuardNotReady => Refused(KnowledgeGuardOutcome.NotReady,
                "not ready yet: quest rewards cannot be withheld on this build, so Kiln reads the journal first to tell a quest's entry id " +
                "from other ids, and it is not read yet (the world's first steps). Nothing changed: try again once Knowledge.ShareStatus.GuardReady " +
                "is true (await Knowledge.WhenGuardReady())"),
            KnowledgeNative.GuardNotInGame => Refused(KnowledgeGuardOutcome.PlayerNotInGame,
                $"player {Target} is not in game (their knowledge is not loaded, or there is no world); nothing changed: set the ids again when they join"),
            KnowledgeNative.GuardQuestReward => Refused(KnowledgeGuardOutcome.QuestRewardsUnavailable,
                "an id is a quest's entry id, and quest-reward XP cannot be withheld on this build: " + detail),
            _ => Refused(KnowledgeGuardOutcome.Unavailable, "the experience guard does not work on this build: " + detail),
        };

        KnowledgeGuardResult Refused(KnowledgeGuardOutcome outcome, string reason) => new(Target, outcome, reason);
    }

    /// <summary>The ids this mod withholds the XP of for this player: what <see cref="WithholdExperience"/> or
    /// <see cref="TryWithholdExperience"/> last set for the player and the guard still holds, sorted, each once. Empty: this
    /// mod holds none for the player: it set none, released them (an empty list), or the guard dropped them: the player
    /// left (the ids do not come back at the next join), the world stopped, or a fault turned the guard off
    /// (<see cref="KnowledgeShareStatus.ExperienceGuard"/> false). A refused call changes nothing, so this still answers the
    /// ids of before. Only this mod's ids: other mods' ids for the player count for the guard too, and
    /// <see cref="KnowledgeShareStatus.GuardedIds"/> counts every mod's. Empty for <see cref="Knowledge.World"/> (XP is per
    /// player), without kiln.knowledge, and on a client. Tick thread, a player scope. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not the tick thread.</exception>
    /// <seealso cref="WithholdExperience"/>
    /// <seealso cref="TryWithholdExperience"/>
    [TickThreadOnly]
    public IReadOnlyCollection<uint> WithheldExperience
    {
        get
        {
            Services.RequireTickThread("Knowledge.WithheldExperience");
            return IsWorld ? [] : WithheldIds.Get(Services.CallerOwner, Target);
        }
    }
}

/// <summary>What the experience guard holds for each (mod, player), as the mod set it (KnowledgeScope.WithheldExperience).
/// kiln.knowledge 1.0 answers from its guard (experience_guard_get): exact, whatever kiln.players can tell, and nothing is
/// kept here. An older kiln.knowledge has no read for the ids, so then Kiln keeps a copy of each accepted set, keyed as the
/// guard keys them (the mod's owner, the player), and drops it as the guard does: an empty set, the mod's unload, and at the
/// read the player's leave (the player's identity stamp now differs from the one the set saw), the world's stop and a fault
/// (the guard holds no id at all, or is off). That copy misses a leave when the set saw no identity stamp (kiln.players
/// could not tell the player then) while some id stays guarded. Tick thread, but locked: a mod's retirement may come from
/// elsewhere.</summary>
internal static class WithheldIds
{
    private sealed record Held(uint[] Ids, ulong Stamp);

    private static readonly object Gate = new();
    private static readonly Dictionary<(ulong Owner, EntityId Player), Held> Sets = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    /// <summary>The guard took <paramref name="ids"/> for (owner, player): kept sorted and distinct, as kiln.knowledge keeps
    /// them; an empty list drops the entry. Nothing is kept when kiln.knowledge reads its guard itself.</summary>
    internal static unsafe void Set(ulong owner, EntityId player, uint[] ids)
    {
        if (GuardRead() != null) return;
        if (ids.Length == 0)
        {
            lock (Gate) Sets.Remove((owner, player));
            return;
        }
        var held = new Held([.. ids.Distinct().Order()], StampOf(player) ?? 0);
        var mod = QuestsInternals.CurrentMod;
        lock (Gate)
        {
            // a late call of a mod that already unloaded (an await resuming after its unload): its ids went with it, and
            // a copy kept now would never be dropped. The watch subscribes under this lock and refuses a gone mod, so a
            // mod that unloads meanwhile has its Retire take the lock after the entry is in.
            if (mod is { Gone: true }) return;
            if (mod is not null && !Watched.Contains(mod))
            {
                if (!QuestsInternals.OnRetiring(mod, () => Retire(mod, owner))) return;
                Watched.Add(mod);
            }
            Sets[(owner, player)] = held;
        }
    }

    // kiln.knowledge's experience_guard_get (since 1.0), or null on an older kiln.knowledge or without it.
    private static unsafe KnowledgeNative.GuardGetTable* GuardRead()
    {
        var t = KnowledgeNative.T;
        var g = t == null ? null : KnowledgeNative.GuardGet(t);
        return g != null && g->ExperienceGuardGet != null ? g : null;
    }

    // The ids as kiln.knowledge's guard holds them now (sorted, each once); null on a kiln.knowledge without the read.
    private static unsafe IReadOnlyCollection<uint>? FromGuard(ulong owner, EntityId player)
    {
        var g = GuardRead();
        if (g == null) return null;
        Span<uint> room = stackalloc uint[16];
        uint count;
        int rc;
        fixed (uint* p = room) rc = g->ExperienceGuardGet(owner, player.Value, p, (uint)room.Length, &count);
        if (rc == KnowledgeNative.Ok)
        {
            if (count == 0) return [];
            return Array.AsReadOnly(room[..(int)count].ToArray());
        }
        // more than fit: again with room for all of them (another thread's unload can change the guard in between)
        for (var tries = 0; rc == KnowledgeNative.BufferTooSmall && tries < 4; tries++)
        {
            var all = new uint[count];
            fixed (uint* p = all) rc = g->ExperienceGuardGet(owner, player.Value, p, (uint)all.Length, &count);
            if (rc == KnowledgeNative.Ok) return Array.AsReadOnly(count == all.Length ? all : all[..(int)count]);
        }
        if (rc == KnowledgeNative.InvalidArgument) return [];   // no player slot: nothing can be withheld there
        KnowledgeNative.Check(rc, "WithheldExperience");
        return [];
    }

    /// <summary>The ids the guard still holds for (owner, player); empty when none.</summary>
    internal static IReadOnlyCollection<uint> Get(ulong owner, EntityId player)
    {
        if (FromGuard(owner, player) is { } exact) return exact;
        Held? held;
        lock (Gate)
            if (!Sets.TryGetValue((owner, player), out held)) return [];
        if (Current(player, held)) return Array.AsReadOnly(held.Ids);
        lock (Gate)
            if (Sets.TryGetValue((owner, player), out var now) && ReferenceEquals(now, held)) Sets.Remove((owner, player));
        return [];
    }

    // Whether the guard still holds this set: kiln.knowledge is there with the guard on and some id held (a stop of the world
    // and a fault drop every id), and the player is the session the set saw (a leave drops the player's ids; the next
    // player in the slot, or the same person joining again, is another session). Without a stamp (no identity source when
    // the set was taken) only the first part can tell.
    private static bool Current(EntityId player, Held held)
    {
        if (Knowledge.ShareStatus is not { ExperienceGuard: true, GuardedIds: > 0 }) return false;
        if (held.Stamp == 0) return true;
        return StampOf(player) == held.Stamp;
    }

    /// <summary>Tests: the player's identity stamp in place of the identity sources'.</summary>
    internal static Func<EntityId, ulong?>? StampSeam;

    // The player's identity stamp now (Kiln.Players: per session); null when the slot is empty, 0 when it has none, and
    // null when no source can tell (no world runs).
    private static ulong? StampOf(EntityId player)
    {
        if (StampSeam is { } seam) return seam(player);
        try
        {
            return IdentitySources.TryGetSerial(player, out var serial) ? serial : null;
        }
        catch (KilnUnavailableException)
        {
            return null;
        }
    }

    private static void Retire(ModContext mod, ulong owner)
    {
        lock (Gate)
        {
            Watched.Remove(mod);
            foreach (var key in Sets.Keys.Where(k => k.Owner == owner).ToArray()) Sets.Remove(key);
        }
    }

    /// <summary>Forgets every set (tests).</summary>
    internal static void Clear()
    {
        lock (Gate) Sets.Clear();
    }

    /// <summary>The sets kept, every mod's and player's (tests).</summary>
    internal static int Count
    {
        get { lock (Gate) return Sets.Count; }
    }
}

public static partial class Knowledge
{
    private static readonly object GuardLock = new();
    private static readonly List<(TaskCompletionSource<KnowledgeShareStatus?> Tcs, long Until)> GuardWaiters = [];
    private static IDisposable? _guardPump;

    /// <summary>Completes when the experience guard takes ids (<see cref="KnowledgeShareStatus.GuardReady"/>), when it cannot
    /// (<see cref="KnowledgeShareStatus.ExperienceGuard"/> false; null: no kiln.knowledge of 0.2.0-dev.32.13 or later), or
    /// after <paramref name="timeout"/> (default 10 minutes; <see cref="TimeSpan.Zero"/>: the status now) with the status of
    /// then. Any thread; checked at each service tick, so it completes on the tick thread (at once when it is settled
    /// already). A timeout ends only this wait; there is no cancellation token (<c>WaitAsync(token)</c> on the task ends
    /// the caller's wait, the entry then ends at the timeout). Since 0.2.0-dev.32.14.</summary>
    /// <param name="timeout">How long to wait at most.</param>
    /// <exception cref="ArgumentOutOfRangeException">A negative timeout.</exception>
    public static Task<KnowledgeShareStatus?> WhenGuardReady(TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromMinutes(10);
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero, nameof(timeout));
        var now = ShareStatus;
        if (GuardSettled(now) || wait == TimeSpan.Zero) return Task.FromResult(now);
        var tcs = new TaskCompletionSource<KnowledgeShareStatus?>(TaskCreationOptions.None);  // continuations: tick thread
        var ticks = wait.TotalSeconds * Stopwatch.Frequency;
        var until = ticks >= long.MaxValue / 2 ? long.MaxValue : Stopwatch.GetTimestamp() + (long)ticks;
        lock (GuardLock)
        {
            GuardWaiters.Add((tcs, until));
            _guardPump ??= ServiceTick.Add("kiln.knowledge guard ready", (in TickInfo _) => PumpGuardWaiters());
        }
        return tcs.Task;
    }

    private static bool GuardSettled(KnowledgeShareStatus? s) => s is null || !s.ExperienceGuard || s.GuardReady;

    /// <summary>Completes the waits of <see cref="WhenGuardReady"/> that are settled or timed out (the service tick; tests).</summary>
    internal static void PumpGuardWaiters()
    {
        (TaskCompletionSource<KnowledgeShareStatus?> Tcs, long Until)[] now;
        lock (GuardLock)
        {
            if (GuardWaiters.Count == 0) return;
            now = [.. GuardWaiters];
        }
        var status = ShareStatus;
        var settled = GuardSettled(status);
        var clock = Stopwatch.GetTimestamp();
        foreach (var w in now)
        {
            if (!settled && clock < w.Until) continue;
            lock (GuardLock) GuardWaiters.Remove(w);
            w.Tcs.TrySetResult(status);
        }
    }
}
