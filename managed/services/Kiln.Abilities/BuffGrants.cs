// SPDX-License-Identifier: MIT
// Source-owned buff grants (since 0.2.0-dev.31.35, mod API 0.2.32; Living Legends #31, Marshall): a mod's share of a buff
// on an entity, which it ends without ending anyone else's.
//
// What the game allows (docs/re/abilities.md "Buffs"; applyBuffCore S 0x15e130, 26430253): an entity has at most one buff
// entity per buff id (its BuffContainer slot), with one end time. Applying an id it has renews or replaces that one entity
// (the type's applyType), and removeBuff takes it off whoever applied it. So two sources of one id share one buff, and the
// game keeps no record of who gave it. Kiln cannot split the buff; it counts the shares it knows of:
//  - every grant of every mod on (target, id) is a share with its own end;
//  - a buff that was already on when the first live grant came, or whose end moved past every end Kiln gave it (the game,
//    or a mod with plain ApplyBuff/RenewBuff, renewed it), is a foreign share with the end Kiln saw (permanent when the game
//    gives no time left);
//  - the game's buff gets the latest end of the live shares; when the last share ends, Kiln takes the buff off.
// So ending a grant takes the buff off only when no other grant and no foreign share is left; it shortens the buff to the
// latest remaining share otherwise. Limits: a plain RemoveBuff of the id (any mod's, or the game's own cleanse) still takes
// the one buff off for everyone, and Kiln's grants on it then end; a foreign source that applies the id while Kiln's end is
// the later one is not seen (the game keeps the later end, so nothing is lost while a grant lasts, but its end is Kiln's
// after that). Grants live on the tick thread, are never saved, and end with their mod (unload), their target (gone from the
// world: a player who leaves, a creature that despawns) and the world (stop, a new session).
//
// Ending at the next join (since 0.2.0-dev.32.3, GrantOptions.EndAtRejoin; Living Legends, PR #47 review): a buff type the game
// saves with the character (BuffType.isSaved, 45 of 274) goes back to the player's own game with the character (the server
// sends it every 30 s and at the leave, docs/re/characters.md section 4; the server keeps no character between sessions), so
// it comes back at the next join with the time it had left. A grant with the option is noted when its player leaves (or the
// world ends) while it holds; the note (the character, the buff, what the other shares still had) is kept in
// kiln/data/abilities/buff-rejoins.json, so a restart keeps it too; at that character's next join here Kiln takes the
// leftover off, or down to the other shares' time, and a grant made at the join before Kiln's look counts the leftover as no
// share.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>What source-owned buff grants need of the game. <see cref="GameBuffGrants"/> is the real one.</summary>
internal interface IBuffGrantGame
{
    /// <summary>Milliseconds of game time (the game's 60 Hz tick clock: it stands still while a solo world is paused, as
    /// the game's buff times do).</summary>
    long NowMs { get; }
    long Session { get; }
    bool InWorld(EntityId entity);
    /// <summary>Whether the entity has the buff, and its time left when the game gives one.</summary>
    (bool Has, TimeSpan? Remaining) Buff(EntityId target, uint buffId);
    /// <summary>The game's buff gets <paramref name="duration"/> from now (RenewBuff: applied when it is not on).</summary>
    Task<EntityId> Renew(EntityId target, uint buffId, TimeSpan duration, EntityId source);
    /// <summary>The game's removeBuff (RemoveBuff).</summary>
    Task<BuffRemoveResult> Remove(EntityId target, uint buffId);
    /// <summary>Calls <paramref name="retired"/> once when <paramref name="mod"/> unloads.</summary>
    bool TryWhenRetired(ModContext mod, Action retired);
    void Warn(string text);
    /// <summary>Throws <see cref="InvalidOperationException"/> off the tick thread (Game.AssertTickThread).</summary>
    void AssertTickThread();
    /// <summary>Whether the game's buff table (kiln.gamedata's buffs: the game's buff types and the buff clones registered
    /// in this world) has <paramref name="buffId"/>; null when the table cannot say (kiln.gamedata not loaded or not ready).
    /// Since 0.2.0-dev.32.3.</summary>
    bool? KnownBuff(uint buffId);
    /// <summary>Whether the game saves buffs of this type with a character (BuffType.isSaved); null when the table cannot
    /// say or has no such id. Since 0.2.0-dev.32.3.</summary>
    bool? SavedBuff(uint buffId);
    /// <summary>The character of the player <paramref name="target"/> is: null when it is no player in game,
    /// <see cref="Guid.Empty"/> for a player whose character kiln.characters cannot read. Since 0.2.0-dev.32.3.</summary>
    Guid? CharacterOf(EntityId target);
    /// <summary>The players in the running server world, with their character (those whose character is known). Since
    /// 0.2.0-dev.32.3.</summary>
    IReadOnlyList<(EntityId Player, Guid Character)> PlayersInWorld();
    /// <summary>The notes kept from before (kiln/data/abilities/buff-rejoins.json). Since 0.2.0-dev.32.3.</summary>
    IReadOnlyList<RejoinNote> LoadRejoins();
    /// <summary>Keeps the notes (none: the file goes). Since 0.2.0-dev.32.3.</summary>
    void SaveRejoins(IReadOnlyList<RejoinNote> notes);
}

/// <summary>A grant that ends at the next join, noted when its player left (or the world ended) while it held: at that
/// character's next join the buff keeps at most <paramref name="KeepMs"/> (what the other shares still had; 0: it goes).
/// Since 0.2.0-dev.32.3.</summary>
internal sealed record RejoinNote(Guid Character, uint BuffId, long KeepMs, string? Mod, DateTime Noted);

/// <summary>One mod's share of a buff on an entity (<see cref="Abilities.GrantBuff"/>): ending it ends only this share. The
/// game keeps one buff per id on an entity; Kiln gives it the latest end of the shares it knows of and takes it off when the
/// last one ends (<see cref="Remove"/>). A grant ends on <see cref="Remove"/>, when its time runs out, when its mod unloads,
/// when its target leaves the world (a player disconnects, a creature despawns), when the world stops, and when a plain
/// <see cref="Abilities.RemoveBuff(EntityId, uint)"/> or the game takes the buff off; <see cref="Ended"/> completes then,
/// with why (since 0.2.0-dev.32.3). Never saved. Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
[ServerOnly]
public sealed class BuffGrant
{
    private readonly BuffGrants _ledger;
    internal long EndMs;
    internal bool Over;  // ended: End set it, and Ended says why
    // its continuations never run inside the ledger's code (a sweep, a Remove, the world's stop): they go to the awaiting
    // context (a mod's scheduler on the tick thread), else to the thread pool
    private readonly TaskCompletionSource<BuffGrantEnd> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly long Session;
    internal readonly EntityId Source;
    internal readonly ModContext? Mod;
    internal readonly Guid Rejoin;  // the player's character when the grant ends at the next join (GrantOptions.EndAtRejoin)

    internal BuffGrant(BuffGrants ledger, EntityId target, uint buffId, EntityId source, ModContext? mod, long endMs, long session,
        Guid rejoin = default)
    {
        _ledger = ledger;
        Rejoin = rejoin;
        Target = target;
        BuffId = buffId;
        Source = source;
        Mod = mod;
        Owner = mod?.Info;
        EndMs = endMs;
        Session = session;
    }

    /// <summary>The entity that has the buff.</summary>
    public EntityId Target { get; }

    /// <summary>The game's buff id (<c>GameBuffs.Ids.X</c>, <see cref="EntityBuff.Id"/>).</summary>
    public uint BuffId { get; }

    /// <summary>The mod whose grant it is (null: Kiln's own or a test's).</summary>
    public ModInfo? Owner { get; }

    /// <summary>The grant still holds: not removed, its time not out, its mod, its target and its world still there.</summary>
    [TickThreadOnly]
    public bool Active => _ledger.IsActive(this);

    /// <summary>This grant's own time left (<see cref="TimeSpan.Zero"/> once it has ended). The buff itself can last longer,
    /// for another share (<see cref="Abilities.BuffsOf"/> says what the entity has).</summary>
    [TickThreadOnly]
    public TimeSpan Remaining => _ledger.RemainingOf(this);

    /// <summary>This grant gets <paramref name="duration"/> from now, with no gap (as <see cref="Abilities.RenewBuff"/>): the
    /// buff's end becomes the latest end of the shares. A grant that has ended is not renewed (the task faults with an
    /// <see cref="InvalidOperationException"/>: grant again). The task gives the short-lived impact entity when Kiln had to
    /// write the buff, <see cref="EntityId.None"/> when a later share already covers it. Off the tick thread the task faults
    /// with an <see cref="InvalidOperationException"/> and nothing changes.</summary>
    [TickThreadOnly]
    public Task<EntityId> Renew(TimeSpan duration)
    {
        try { _ledger.AssertTickThread(); }
        catch (InvalidOperationException e) { return Task.FromException<EntityId>(e); }
        return _ledger.Renew(this, duration);
    }

    /// <summary>Ends this grant. The buff goes only when no other share is left (another grant of any mod, or the buff the
    /// game or a plain ApplyBuff gave); otherwise its end becomes the latest one left. Ok when nothing of this grant is left
    /// on the target (also for a grant that had ended already); not Ok only when the game's removal did not run (the
    /// reason says why). Removing twice is harmless. Off the tick thread the task faults with an
    /// <see cref="InvalidOperationException"/> and nothing changes.</summary>
    [TickThreadOnly]
    public Task<BuffRemoveResult> Remove()
    {
        try { _ledger.AssertTickThread(); }
        catch (InvalidOperationException e) { return Task.FromException<BuffRemoveResult>(e); }
        return _ledger.Remove(this);
    }

    /// <summary>Completes once, when the grant ends, with why (Living Legends, PR #47 review): a mod awaits it instead of
    /// reading <see cref="Active"/> each tick. Kiln completes it where it sees the end: at once for <see cref="Remove"/> and
    /// for its mod's unload (<see cref="BuffGrantEnd.Removed"/>, <see cref="BuffGrantEnd.OwnerUnloaded"/>); at its next look,
    /// about once a second, for a grant whose time ran out, whose target left the world or whose buff someone else took off
    /// (<see cref="BuffGrantEnd.Expired"/>, <see cref="BuffGrantEnd.TargetGone"/>, <see cref="BuffGrantEnd.TakenOff"/>; a
    /// grant's own <see cref="Renew"/> or <see cref="Remove"/>, or another grant of the same buff, can see it sooner); at the
    /// world's stop or the first look in the next world (<see cref="BuffGrantEnd.WorldEnded"/>). The reason is the first
    /// end Kiln saw. The task never faults and is never canceled, and its continuations never run inside Kiln's step: an
    /// <c>await</c> resumes on the caller's synchronization context (the mod's scheduler on the tick thread); without one, or
    /// with <c>ConfigureAwait(false)</c>, on a thread-pool thread, which is not the tick thread. Any thread. Since
    /// 0.2.0-dev.32.3.</summary>
    /// <example><code>
    /// var aura = await Abilities.GrantBuff(player, AuraId, TimeSpan.FromMinutes(10), player);
    /// var why = await aura.Ended;                              // no look at aura.Active each tick
    /// if (why == BuffGrantEnd.TakenOff) Log.Info("cleansed"); // a cleanse, a plain RemoveBuff, a death
    /// </code></example>
    [AnyThread]
    public Task<BuffGrantEnd> Ended => _ended.Task;

    /// <summary>The grant is over (<paramref name="why"/>, the first time only): <see cref="Ended"/> completes.</summary>
    internal void End(BuffGrantEnd why)
    {
        if (Over) return;
        Over = true;
        _ended.TrySetResult(why);
    }

    /// <summary>"buff 0x… on …, mod …".</summary>
    public override string ToString() => $"buff grant 0x{BuffId:x8} on {Target} ({Owner?.Id ?? "kiln"})";
}

/// <summary>How <see cref="Abilities.GrantBuffWith"/> grants a buff: <see cref="Abilities.GrantBuff"/>'s source, and options
/// of its own. The defaults are GrantBuff's. Since 0.2.0-dev.32.3.</summary>
[ServerOnly]
public sealed record GrantOptions
{
    /// <summary>The impact's root (credit, faction checks), as GrantBuff's <c>source</c>; none: the target.</summary>
    public EntityId Source { get; init; }

    /// <summary>The buff also goes at the player's next join (Living Legends, PR #47 review). A buff type the game saves with
    /// the character (<see cref="Abilities.IsBuffSaved"/>, 45 of the game's 274) goes back to the player's own game with the
    /// character and comes back at the next join with the time it had left; a grant does not (grants are never saved). With
    /// this on, when the player leaves (or the world stops) while the grant still holds, Kiln notes it, and at that
    /// character's next join here (a later session, also after a restart: the note is kept in
    /// <c>kiln/data/abilities/buff-rejoins.json</c>) takes the buff off again, or shortens it to what another share (another
    /// mod's grant without the option, the game's own buff) still had at the leave. So a mod can grant a saved buff type for
    /// hours instead of a short grant renewed every few seconds. A grant made at the join before Kiln's look (about once a
    /// second) counts the leftover as no share. Kiln cannot reach a join to another server or a world without Kiln: there
    /// the buff runs out as the game counts it. A buff type the game does not save is not noted. Only for a player's
    /// character: another target faults the grant with an <see cref="ArgumentException"/>, and without kiln.characters
    /// (the character id) it faults with a <see cref="KilnUnavailableException"/>. Default false: GrantBuff's behaviour.</summary>
    public bool EndAtRejoin { get; init; }
}

/// <summary>Why a <see cref="BuffGrant"/> ended (<see cref="BuffGrant.Ended"/>). Since 0.2.0-dev.32.3.</summary>
[ServerOnly]
public enum BuffGrantEnd
{
    /// <summary>Its own time ran out.</summary>
    Expired = 0,
    /// <summary>Its own <see cref="BuffGrant.Remove"/> ended it.</summary>
    Removed = 1,
    /// <summary>Someone else took the buff off, or put another in its place: a plain
    /// <see cref="Abilities.RemoveBuff(EntityId, uint)"/> of the id (any mod's), the game's cleanse or a death, another buff
    /// that replaced it in its slot. The game keeps one buff per id, so every grant on it ends; Kiln sees the buff missing at
    /// its look and cannot tell these apart.</summary>
    TakenOff = 2,
    /// <summary>Its mod (<see cref="BuffGrant.Owner"/>) unloaded.</summary>
    OwnerUnloaded = 3,
    /// <summary>Its target left the world: a player who disconnected, a creature that despawned.</summary>
    TargetGone = 4,
    /// <summary>The world stopped, or a new world started (a restart, another world a game hosts).</summary>
    WorldEnded = 5,
}

/// <summary>The grants of the running world, by target and buff id (tick thread).</summary>
internal sealed class BuffGrants
{
    /// <summary>How far apart two ends may be and still be the same end (buff times are read a step late; a step is
    /// 17 ms at best, 41 ms on an empty dedicated server).</summary>
    internal const long ToleranceMs = 1000;

    /// <summary>How much earlier than the shares' latest end the game's end may read and still need no write: the end is read
    /// a step late (17 to 41 ms on a dedicated server), so a few steps, never the second of <see cref="ToleranceMs"/> (the buff
    /// would end up to a second before the grant, and a short grant renewed often would have a gap).</summary>
    internal const long ShortMs = 250;

    /// <summary>How long after Kiln wrote the buff its absence is not yet read as "taken off" (the impact applies it a step
    /// or two later).</summary>
    internal const long SettleMs = 3000;

    internal const long Forever = long.MaxValue;

    /// <summary>How long after a noted character is back in the world Kiln waits for its buff to come back before the note
    /// goes (the buffs come with the character's entity at the join; a buff that ran out elsewhere never comes).</summary>
    internal const long RejoinWindowMs = 30_000;

    /// <summary>The most notes kept: the oldest go first.</summary>
    internal const int MaxRejoinNotes = 4096;

    private sealed class Share
    {
        public readonly List<BuffGrant> Grants = [];
        public long ForeignEndMs = -1;  // the end of the buff someone else gave (Forever: no time left given), -1 none
        public long KnownEndMs = -1;    // the game's end as Kiln last set or read it, -1 not on
        public long PriorEndMs = -1;    // latest previous end still visible while a shortening impact is pending
        public Task<BuffRemoveResult>? Removal;
        public long WroteMs = -1;       // when Kiln last wrote the buff
    }

    private sealed class Rejoin(RejoinNote note)
    {
        public readonly RejoinNote Note = note;
        public long SeenMs = -1;  // when the character was first seen in the world since the note
        public Task? Cleaning;    // Kiln's removal or shortening of the leftover, staged and not done yet
    }

    private readonly Dictionary<(EntityId Target, uint Id), Share> _shares = [];
    private readonly HashSet<ModContext> _hooked = [];
    private readonly IBuffGrantGame _game;
    private long _session = -1;
    private readonly Dictionary<(Guid Character, uint Id), Rejoin> _rejoins = [];
    private bool _rejoinsRead;

    internal BuffGrants(IBuffGrantGame game) => _game = game;

    internal int Count => _shares.Values.Sum(s => s.Grants.Count);

    internal static Exception? Refusal(EntityId target, uint buffId, TimeSpan duration) =>
        Abilities.BuffRenewal.Refusal(target, buffId, duration);

    /// <summary>The refusal of a buff id the game's buff table does not have (since 0.2.0-dev.32.3).</summary>
    internal static ArgumentException UnknownBuff(uint buffId) =>
        new($"buff 0x{buffId:x8} is not in the game's buff table: no buff type of the game and no buff clone registered in this world has that id (a typo, or a clone that is not registered yet)", nameof(buffId));

    // ---- reads ----

    internal void AssertTickThread() => _game.AssertTickThread();

    // A read only (Active, Remaining): it changes nothing, so a read in the wrong place cannot touch the ledger
    internal bool IsActive(BuffGrant g) => !g.Over && g.Session == _game.Session && g.EndMs > _game.NowMs;

    internal TimeSpan RemainingOf(BuffGrant g) =>
        IsActive(g) ? TimeSpan.FromMilliseconds(g.EndMs - _game.NowMs) : TimeSpan.Zero;

    internal IReadOnlyList<BuffGrant> Of(EntityId target)
    {
        Sync();
        var now = _game.NowMs;
        return _shares.Where(kv => kv.Key.Target.Equals(target)).SelectMany(kv => kv.Value.Grants)
            .Where(g => !g.Over && g.EndMs > now).ToList();
    }

    // ---- grants ----

    internal async Task<BuffGrant> Grant(EntityId target, uint buffId, TimeSpan duration, EntityId source, ModContext? mod, bool endAtRejoin = false)
    {
        if (Refusal(target, buffId, duration) is { } bad) throw bad;
        Sync();
        // an id the game's buff table lacks: the game would log "Unknown Buff", apply nothing, and the grant would end at the
        // next look (Living Legends, PR #47 review). A table that cannot say refuses nothing.
        if (_game.KnownBuff(buffId) == false) throw UnknownBuff(buffId);
        if (!_game.InWorld(target)) throw new ArgumentException($"entity {target} is not in the world (no position)", nameof(target));
        var character = endAtRejoin ? CharacterFor(target) : Guid.Empty;
        var key = (target, buffId);
        _shares.TryGetValue(key, out var s);
        if (s?.Removal is { IsCompleted: false })
            throw new InvalidOperationException($"the previous removal of buff 0x{buffId:x8} on {target} is still running; retry after it completes");
        if (s == null || s.Removal != null) _shares[key] = s = new Share();
        var now = _game.NowMs;
        Prune(s, now);
        var game = Observe(key, s, now);
        var leftover = CapLeftover(key, s, now);
        Watch(mod);
        var g = new BuffGrant(this, target, buffId, source, mod, now + Ms(duration), _session, character);
        s.Grants.Add(g);
        try
        {
            var applied = Apply(key, s, now, game, source);
            await applied;
            // the shares' end is written (or covered): the note this join brought is done with, unless Kiln's own
            // cleaning of it is still under way (it goes when that is done)
            if (leftover is { } done) Forget(done);
        }
        catch
        {
            g.End(BuffGrantEnd.Removed);  // never handed out: nobody awaits it
            s.Grants.Remove(g);
            Drop(key, s);
            throw;
        }
        return g;
    }

    internal async Task<EntityId> Renew(BuffGrant g, TimeSpan duration)
    {
        if (Refusal(g.Target, g.BuffId, duration) is { } bad) throw bad;
        Sync();
        if (!IsActive(g)) throw new InvalidOperationException($"{g}: the grant has ended; grant the buff again");
        var key = (g.Target, g.BuffId);
        var s = _shares[key];
        var now = _game.NowMs;
        Prune(s, now);
        var game = Observe(key, s, now);
        if (g.Over) throw new InvalidOperationException($"{g}: the buff was removed; grant it again");
        var oldEnd = g.EndMs;
        g.EndMs = now + Ms(duration);
        try { return await Apply(key, s, now, game, g.Source); }
        catch
        {
            g.EndMs = oldEnd;
            throw;
        }
    }

    internal Task<BuffRemoveResult> Remove(BuffGrant g, BuffGrantEnd reason = BuffGrantEnd.Removed)
    {
        Sync();
        var key = (g.Target, g.BuffId);
        var ok = Task.FromResult(new BuffRemoveResult(g.Target, g.BuffId, true, null));
        // its time ran out before the look that would have said so: that is its end, not this call
        var over = g.EndMs <= _game.NowMs ? BuffGrantEnd.Expired : reason;
        if (g.Over || g.Session != _session || !_shares.TryGetValue(key, out var s) || !s.Grants.Contains(g))
        {
            g.End(g.Session != _session ? BuffGrantEnd.WorldEnded : over);
            return ok;
        }
        if (!_game.InWorld(g.Target))
        {
            // gone (the sweep has not seen it yet): its buff went with the character, this grant still counted
            if (NoteRejoin(key, s, _game.NowMs)) SaveRejoins();
            Prune(s, _game.NowMs);
            Drop(key, s, BuffGrantEnd.TargetGone);
            return ok;
        }
        var now = _game.NowMs;
        Prune(s, now);
        var game = Observe(key, s, now); // a cleanse seen here ended every share before this Remove
        g.End(over);
        s.Grants.Remove(g);
        var want = Wanted(s, now);
        if (want > now)
        {
            // another share holds it: never off; shorter when this grant was the latest end (a foreign end above every end
            // Kiln gave was taken into the shares by Observe, so it is never cut short)
            if (game is { } end && end != Forever && want != Forever && end > want + ToleranceMs)
            {
                var write = Write(s, g.Target, g.BuffId, want - now, now, g.Source);
                if (!write.IsCompletedSuccessfully)
                {
                    var why = $"the buff could not be shortened to the shares left ({write.Exception?.GetBaseException().Message ?? "renewal canceled"})";
                    _game.Warn($"{g}: {why}");
                    return Task.FromResult(new BuffRemoveResult(g.Target, g.BuffId, false, why));
                }
            }
            return ok;
        }
        var removal = game is null ? ok : _game.Remove(g.Target, g.BuffId);
        s.Removal = removal;
        Drop(key, s);
        return removal;
    }

    // ---- the shares ----

    private static long Ms(TimeSpan t) => (long)Math.Ceiling(t.TotalMilliseconds);

    // The game's end now (null: not on), and a foreign share when the buff is on beyond what Kiln gave it
    private long? Observe((EntityId Target, uint Id) key, Share s, long now)
    {
        var (has, remaining) = _game.Buff(key.Target, key.Id);
        if (!has)
        {
            // Kiln's write of a moment ago is not on yet (its impact applies it a step or two later): as written
            if (s.WroteMs >= 0 && now - s.WroteMs < SettleMs && s.KnownEndMs > now) return s.KnownEndMs;
            foreach (var grant in s.Grants) grant.End(BuffGrantEnd.TakenOff);
            s.Grants.Clear();
            s.ForeignEndMs = -1;
            s.KnownEndMs = -1;
            return null;
        }
        var end = remaining is { } r ? now + Ms(r) : Forever;
        // A renewal is staged now and applied in a later game step. An earlier or later end from before
        // the impact cannot replace its pending deadline. A new end beyond both can still be foreign.
        if (end != Forever && s.WroteMs >= 0 && now - s.WroteMs < SettleMs)
        {
            if (Math.Abs(end - s.KnownEndMs) <= ShortMs) s.PriorEndMs = -1; // the latest write is visible
            else if (end < s.KnownEndMs || (s.PriorEndMs >= 0 && Math.Abs(end - s.PriorEndMs) <= ToleranceMs))
                return s.KnownEndMs;
        }
        if (end == Forever) s.ForeignEndMs = Forever;
        else if (s.KnownEndMs < 0 || end > s.KnownEndMs + ToleranceMs) s.ForeignEndMs = Math.Max(s.ForeignEndMs, end);
        if (s.ForeignEndMs != Forever && s.ForeignEndMs <= now) s.ForeignEndMs = -1;
        s.KnownEndMs = end;
        return end;
    }

    // The latest end of the shares left (Forever for a foreign buff with no time; <= now: none)
    private static long Wanted(Share s, long now)
    {
        var want = s.ForeignEndMs > now ? s.ForeignEndMs : -1;
        foreach (var g in s.Grants)
            if (!g.Over && g.EndMs > now) want = Math.Max(want, g.EndMs);
        return want;
    }

    // The game's buff gets the latest end of the shares, when it has less
    private Task<EntityId> Apply((EntityId Target, uint Id) key, Share s, long now, long? game, EntityId source)
    {
        var want = Wanted(s, now);
        if (want <= now || want == Forever) return Task.FromResult(EntityId.None);
        if (game is { } end && (end == Forever || (end >= want - ShortMs && end <= want + ToleranceMs))) return Task.FromResult(EntityId.None);
        // a foreign end above every share is in Wanted already: a write never cuts it short
        return Write(s, key.Target, key.Id, want - now, now, source);
    }

    private Task<EntityId> Write(Share s, EntityId target, uint id, long ms, long now, EntityId source)
    {
        var t = _game.Renew(target, id, TimeSpan.FromMilliseconds(ms), source);
        if (!t.IsCompletedSuccessfully) return t;
        s.PriorEndMs = s.WroteMs >= 0 && now - s.WroteMs < SettleMs ? Math.Max(s.PriorEndMs, s.KnownEndMs) : s.KnownEndMs;
        s.KnownEndMs = now + ms;
        s.WroteMs = now;
        return t;
    }

    // grants whose time ran out go (the game's buff ran out with the last of them)
    private static void Prune(Share s, long now)
    {
        foreach (var g in s.Grants.Where(g => g.EndMs <= now).ToList())
        {
            g.End(BuffGrantEnd.Expired);
            s.Grants.Remove(g);
        }
    }

    // all (a reason): every grant left on it ends with that reason, and the share goes
    private void Drop((EntityId, uint) key, Share s, BuffGrantEnd? all = null)
    {
        if (all is { } why)
            foreach (var g in s.Grants) g.End(why);
        if (all is not null || (s.Grants.Count == 0 && s.Removal is not { IsCompleted: false })) _shares.Remove(key);
    }

    private void Watch(ModContext? mod)
    {
        if (mod == null) return;
        if (mod.Gone || !_hooked.Contains(mod) && !_game.TryWhenRetired(mod, Retire))
            throw new InvalidOperationException("the mod has unloaded");
        _hooked.Add(mod);

        void Retire()
        {
            _hooked.Remove(mod);
            if (_session != _game.Session) return;
            foreach (var g in _shares.Values.SelectMany(s => s.Grants).Where(g => ReferenceEquals(g.Mod, mod)).ToList())
                _ = Remove(g, BuffGrantEnd.OwnerUnloaded);
        }
    }

    // ---- the world ----

    // A new server world: the last one's grants are gone with it (entity ids repeat across worlds)
    private void Sync()
    {
        var s = _game.Session;
        if (s == _session) return;
        EndAll();
        _session = s;
    }

    /// <summary>The world stops: every grant ends (the world's buffs go with it; a saved type's with its player's character,
    /// noted for a grant that ends at the next join).</summary>
    internal void EndAll()
    {
        var now = _game.NowMs;
        var noted = false;
        foreach (var (key, s) in _shares) noted |= NoteRejoin(key, s, now);
        foreach (var g in _shares.Values.SelectMany(s => s.Grants)) g.End(BuffGrantEnd.WorldEnded);
        _shares.Clear();
        if (noted) SaveRejoins();
    }

    /// <summary>About once a second: grants whose target left the world end, and so do grants whose buff someone took off.</summary>
    internal void Sweep()
    {
        Sync();
        var now = _game.NowMs;
        var noted = false;
        foreach (var (key, s) in _shares.ToList())
        {
            Prune(s, now);
            if (!_game.InWorld(key.Target))
            {
                noted |= NoteRejoin(key, s, now);
                Drop(key, s, BuffGrantEnd.TargetGone);
                continue;
            }
            if (s.Grants.Count > 0 && (s.WroteMs < 0 || now - s.WroteMs >= SettleMs) && !_game.Buff(key.Target, key.Id).Has)
            {
                Drop(key, s, BuffGrantEnd.TakenOff);  // a plain RemoveBuff or the game took the one buff off: Kiln's grants on it are over
                continue;
            }
            Drop(key, s);
        }
        if (noted) SaveRejoins();
        LookForRejoins(now);
    }

    // ---- ending at the next join (GrantOptions.EndAtRejoin, since 0.2.0-dev.32.3) ----

    // The character of a grant that ends at the next join: a player's in game, with a character Kiln can read
    private Guid CharacterFor(EntityId target) => _game.CharacterOf(target) switch
    {
        null => throw new ArgumentException($"EndAtRejoin is for a player's character: entity {target} is no player in game", nameof(target)),
        { } c when c == Guid.Empty => throw new KilnUnavailableException("kiln.characters",
            $"EndAtRejoin needs the character of the player at entity {target}, which kiln.characters cannot read here"),
        { } c => c,
    };

    // A grant on a noted character's buff: the leftover the join brought back (Observe took it for a foreign share) is no share
    // beyond what the note keeps. Keep the exact note until the grant's write completes.
    private Rejoin? CapLeftover((EntityId Target, uint Id) key, Share s, long now)
    {
        ReadRejoins();
        if (_rejoins.Count == 0 || _game.CharacterOf(key.Target) is not { } c || c == Guid.Empty) return null;
        if (!_rejoins.TryGetValue((c, key.Id), out var r)) return null;
        // removeBuff is staged and takes a few steps. A grant written before it runs would be removed with the
        // leftover: the same retry contract as a pending BuffGrant.Remove, before adding any new share.
        if (r.Cleaning is Task<BuffRemoveResult> { IsCompleted: false })
            throw new InvalidOperationException($"the previous rejoin removal of buff 0x{key.Id:x8} on {key.Target} is still running; retry after it completes");
        var cap = r.Note.KeepMs > 0 ? now + r.Note.KeepMs : -1;
        if (s.ForeignEndMs != Forever && s.ForeignEndMs > cap) s.ForeignEndMs = cap;
        return r.Cleaning is null ? r : null;
    }

    private void Forget(Rejoin expected)
    {
        // A delayed write may finish after another departure created a note for this same character and buff.
        var key = (expected.Note.Character, expected.Note.BuffId);
        if (_rejoins.TryGetValue(key, out var current) && ReferenceEquals(current, expected) &&
            current.Cleaning is null && _rejoins.Remove(key)) SaveRejoins();
    }

    // The target leaves (or the world ends) while grants that end at the next join still hold: the buff goes with the
    // character to the player's game, so his next join here takes it off again, down to what the other shares still had.
    // True when a note was made.
    private bool NoteRejoin((EntityId Target, uint Id) key, Share s, long now)
    {
        var character = Guid.Empty;
        string? mod = null;
        long ours = -1, others = s.ForeignEndMs == Forever ? Forever : s.ForeignEndMs > now ? s.ForeignEndMs : -1;
        foreach (var g in s.Grants)
        {
            if (g.Over || g.EndMs <= now) continue;
            if (g.Rejoin == Guid.Empty) others = Math.Max(others, g.EndMs);
            else if (g.EndMs > ours)
            {
                ours = g.EndMs;
                character = g.Rejoin;
                mod = g.Owner?.Id;
            }
        }
        if (character == Guid.Empty || others == Forever || ours <= others + ToleranceMs) return false;
        if (_game.SavedBuff(key.Id) == false) return false;  // the game does not keep it with the character: nothing comes back
        ReadRejoins();
        _rejoins[(character, key.Id)] = new Rejoin(new RejoinNote(character, key.Id, others > now ? others - now : 0, mod, DateTime.UtcNow));
        while (_rejoins.Count > MaxRejoinNotes)
            _rejoins.Remove(_rejoins.MinBy(kv => kv.Value.Note.Noted).Key);
        return true;
    }

    private void ReadRejoins()
    {
        if (_rejoinsRead) return;
        _rejoinsRead = true;
        try
        {
            foreach (var n in _game.LoadRejoins())
                if (n.Character != Guid.Empty && n.BuffId != 0 && n.KeepMs >= 0) _rejoins[(n.Character, n.BuffId)] = new Rejoin(n);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            _game.Warn($"the notes of grants that end at the next join could not be read: {e.Message}");
        }
    }

    private void SaveRejoins()
    {
        try { _game.SaveRejoins([.. _rejoins.Values.Select(r => r.Note)]); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            _game.Warn($"the notes of grants that end at the next join could not be kept: {e.Message}");
        }
    }

    // Each look: a noted character back in the world gets the leftover his join brought back taken off (or shortened to the
    // note's keep); a note whose buff does not come back within RejoinWindowMs goes
    private void LookForRejoins(long now)
    {
        ReadRejoins();
        if (_rejoins.Count == 0) return;
        IReadOnlyList<(EntityId Player, Guid Character)> here;
        try { here = _game.PlayersInWorld(); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            return;
        }
        var changed = false;
        foreach (var (player, character) in here)
            foreach (var (k, r) in _rejoins.Where(kv => kv.Key.Character == character).ToList())
            {
                if (r.Cleaning is { } c)
                {
                    if (!c.IsCompleted) continue;
                    r.Cleaning = null;
                    if (Cleaned(r, c)) changed |= _rejoins.Remove(k);
                    continue;
                }
                if (r.SeenMs < 0) r.SeenMs = now;
                var (has, remaining) = _game.Buff(player, k.Id);
                if (!has)
                {
                    if (now - r.SeenMs > RejoinWindowMs) changed |= _rejoins.Remove(k);
                    continue;
                }
                var end = remaining is { } t ? now + Ms(t) : Forever;
                var cap = r.Note.KeepMs > 0 ? now + r.Note.KeepMs : -1;
                Task? cleaning = null;
                if (_shares.TryGetValue((player, k.Id), out var s) && s.Grants.Count > 0)
                {
                    // a grant since the join, made before the note was read: the leftover is no share there either
                    if (s.ForeignEndMs != Forever && s.ForeignEndMs > cap) s.ForeignEndMs = cap;
                    var want = Wanted(s, now);
                    if (end != Forever && want > now && want != Forever && end > want + ToleranceMs)
                        cleaning = Write(s, player, k.Id, want - now, now, player);
                }
                // a buff with no time left given is not what a grant left behind
                else if (end != Forever && cap < 0) cleaning = _game.Remove(player, k.Id);
                else if (end != Forever && end > cap + ToleranceMs) cleaning = _game.Renew(player, k.Id, TimeSpan.FromMilliseconds(r.Note.KeepMs), player);
                if (cleaning is { IsCompleted: false })
                {
                    r.Cleaning = cleaning;
                    continue;
                }
                if (cleaning is null || Cleaned(r, cleaning)) changed |= _rejoins.Remove(k);
            }
        if (changed) SaveRejoins();
    }

    private bool Cleaned(Rejoin r, Task cleaning)
    {
        string? why = cleaning.IsFaulted || cleaning.IsCanceled
            ? cleaning.Exception?.GetBaseException().Message ?? "canceled"
            : cleaning is Task<BuffRemoveResult> removed && !removed.Result.Ok ? removed.Result.Reason ?? "removal refused" : null;
        if (why is null) return true;
        _game.Warn($"buff 0x{r.Note.BuffId:x8} that came back with character {r.Note.Character} at the join (a grant of " +
                   $"{r.Note.Mod ?? "kiln"} that ends at the next join) was not taken off; the note is kept for another try: {why}");
        return false;
    }
}

/// <summary>The game's buff table as kiln.gamedata reads it (Content.Buffs: the game's BuffTypeCollectionResource records and the
/// buff clones registered in the running world, by <c>0x</c> id). Tick thread. Since 0.2.0-dev.32.3.</summary>
internal static class GameBuffTypes
{
    /// <summary>What the table says of an id: it has it, and the type's isSaved.</summary>
    internal readonly record struct Facts(bool Known, bool Saved);

    /// <summary>Tests: the table to answer from (a null answer: it cannot say); null: kiln.gamedata.</summary>
    internal static Func<uint, Facts?>? Override;

    /// <summary>Whether the table has <paramref name="buffId"/>; null when it cannot say: kiln.gamedata is not loaded, its
    /// world data is not ready (a buffs section that is not ready or off counts no entry), or this is not the tick thread.</summary>
    internal static bool? Known(uint buffId)
    {
        if (Override is { } o) return o(buffId)?.Known;
        if (buffId == 0) return null;
        try
        {
            if (!Content.GameDataAvailable) return null;
            if (Content.Buffs.Get(buffId) is not null) return true;
            return Content.Buffs.Count > 0 ? false : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Whether the buff saves with a character (for a game buff, its live <c>BuffType.isSaved</c> /
    /// <c>buffs.saved</c>; for a buff clone, true only when its own definition or a later edit sets <c>isSaved</c> to true—an
    /// inherited flag alone does not save); null when the table cannot say or has no such id.</summary>
    internal static bool? SavedOrNull(uint buffId)
    {
        if (Override is { } o) return o(buffId) is { Known: true } f ? f.Saved : null;
        return BuffSaveability.EffectiveSaved(buffId);
    }

    /// <summary><see cref="Abilities.IsBuffSaved"/>: the error rule's shapes.</summary>
    internal static bool Saved(uint buffId)
    {
        var known = Known(buffId) ?? throw ServiceCaps.Unavailable("kiln.gamedata",
            "the game's buff table cannot be read here (kiln.gamedata is not loaded, or its world data is not ready yet)");
        if (!known) throw BuffGrants.UnknownBuff(buffId);
        return SavedOrNull(buffId) ?? throw ServiceCaps.Unavailable("kiln.gamedata",
            $"buff 0x{buffId:x8}: the buff type's isSaved cannot be read on this build");
    }
}

/// <summary>Where the notes of grants that end at the next join are kept (kiln/data/abilities/buff-rejoins.json). Since
/// 0.2.0-dev.32.3.</summary>
internal static class RejoinFile
{
    internal static string PathOf(string root) => Path.Combine(root, "data", "abilities", "buff-rejoins.json");

    private sealed record Dto(
        [property: JsonPropertyName("character")] Guid Character,
        [property: JsonPropertyName("buff")] string Buff,
        [property: JsonPropertyName("keepMs")] long KeepMs,
        [property: JsonPropertyName("mod")] string? Mod,
        [property: JsonPropertyName("noted")] DateTime Noted);

    private sealed record FileDto(
        [property: JsonPropertyName("format")] int Format,
        [property: JsonPropertyName("notes")] List<Dto?> Notes);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    internal static IReadOnlyList<RejoinNote> Load(string path)
    {
        if (!File.Exists(path)) return [];
        var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path), Options);
        if (dto is not { Format: 1, Notes: { } notes }) return [];
        var list = new List<RejoinNote>(notes.Count);
        foreach (var n in notes)
            if (n is { Character: var character, KeepMs: >= 0, Buff: { Length: 10 } b } && character != Guid.Empty &&
                b.StartsWith("0x", StringComparison.Ordinal) &&
                uint.TryParse(b.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var id) && id != 0)
                list.Add(new RejoinNote(n.Character, id, n.KeepMs, n.Mod, n.Noted));
        return list.OrderByDescending(n => n.Noted).DistinctBy(n => (n.Character, n.BuffId)).Take(BuffGrants.MaxRejoinNotes).ToList();
    }

    internal static void Save(string path, IReadOnlyList<RejoinNote> notes)
    {
        if (notes.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var dto = new FileDto(1, [.. notes.Select(n => new Dto(n.Character, $"0x{n.BuffId:x8}", n.KeepMs, n.Mod, n.Noted))]);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(dto, Options));
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>The game side of <see cref="BuffGrants"/>.</summary>
internal sealed class GameBuffGrants : IBuffGrantGame
{
    private long _ticks;  // 60 Hz game ticks seen
    private long _sweepAt;
    private IDisposable? _tick;
    private int _hooked;

    public long NowMs => _ticks * 1000 / 60;
    public long Session => Lifecycle.ServerSession;
    public bool InWorld(EntityId e) => World.Position(e) is not null;

    public (bool Has, TimeSpan? Remaining) Buff(EntityId target, uint id)
    {
        foreach (var b in Abilities.BuffsOf(target))
            if (b.Id == id) return (true, b.Remaining);
        return (false, null);
    }

    public Task<EntityId> Renew(EntityId target, uint id, TimeSpan duration, EntityId source) =>
        Abilities.Renewal.Renew(target, id, duration, source);

    public Task<BuffRemoveResult> Remove(EntityId target, uint id)
    {
        try { return Abilities.RemoveBuff(target, id); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return Task.FromResult(new BuffRemoveResult(target, id, false, e.Message));
        }
    }

    public bool TryWhenRetired(ModContext mod, Action retired) => mod.TryOnRetiring(retired);

    public void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "Kiln.Abilities: buff grants: " + text);

    public void AssertTickThread() => Game.AssertTickThread();

    public bool? KnownBuff(uint buffId) => GameBuffTypes.Known(buffId);

    public bool? SavedBuff(uint buffId) => GameBuffTypes.SavedOrNull(buffId);

    public Guid? CharacterOf(EntityId target)
    {
        try
        {
            return Players.Find(target) is { InGame: true } p ? p.CharacterId : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            return Guid.Empty;  // kiln.players cannot say: no character Kiln can read
        }
    }

    public IReadOnlyList<(EntityId Player, Guid Character)> PlayersInWorld()
    {
        if (Lifecycle.Phase is not (ServerPhase.Starting or ServerPhase.Running)) return [];
        try
        {
            return [.. Players.All.Where(p => p.InGame).Select(p => (p.Entity, p.CharacterId)).Where(x => x.CharacterId != Guid.Empty)];
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            return [];
        }
    }

    internal static string RejoinPath => RejoinFile.PathOf(KilnPaths.Root);

    public IReadOnlyList<RejoinNote> LoadRejoins() => RejoinFile.Load(RejoinPath);

    public void SaveRejoins(IReadOnlyList<RejoinNote> notes) => RejoinFile.Save(RejoinPath, notes);

    /// <summary>Kiln's own tick and stop handler (not the calling mod's, which would end with it), at the first grant.</summary>
    internal void Start(BuffGrants ledger)
    {
        if (Interlocked.Exchange(ref _hooked, 1) == 1) return;
        var outer = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;
        try
        {
            Events.On<ServerStoppingEvent>(_ => ledger.EndAll());
            _tick = ServiceTick.Add("kiln.abilities buff grants", (in TickInfo t) =>
            {
                _ticks += t.ClockDelta;
                if (_ticks < _sweepAt) return;
                _sweepAt = _ticks + 60;
                try { ledger.Sweep(); }
                catch (Exception e) { Warn(e.Message); }
            });
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }
}

public static partial class Abilities
{
    private static readonly GameBuffGrants GrantGame = new();
    internal static BuffGrants Grants = new(GrantGame);

    /// <summary>Gives <paramref name="target"/> the buff <paramref name="buffId"/> for <paramref name="duration"/> as a share
    /// of the calling mod's own (Living Legends #31): the task gives a <see cref="BuffGrant"/>, whose
    /// <see cref="BuffGrant.Remove"/> ends this share only. The game keeps one buff per id on an entity, so Kiln gives that
    /// buff the latest end of the shares it knows of (every mod's grants, and the buff as the game or a plain
    /// <see cref="ApplyBuffById"/> gave it) and takes it off when the last one ends; a grant never cuts another share's
    /// time short. The buff is written as <see cref="RenewBuff"/> writes it (no gap: applied when it is not on, its end moved
    /// when it is). <paramref name="source"/> becomes the impact's root. Grants end with their mod (unload), their target
    /// (a player who disconnects, a creature that despawns) and the world; they are never saved. A buff type the game saves
    /// with a character (<see cref="IsBuffSaved"/>, 45 of its 274) can come back with the player at the next join with the
    /// time it had left: Kiln does not take that one off, unless the grant was made with
    /// <see cref="GrantOptions.EndAtRejoin"/> (<see cref="GrantBuffWith"/>, since 0.2.0-dev.32.3). A plain <see cref="RemoveBuff(EntityId, uint)"/> of the id still takes the one buff off for
    /// everyone. A bad argument faults the task with an <see cref="ArgumentException"/>: buff id 0, no target, a target not
    /// in the world, a duration of zero or less or over 7 days, and (since 0.2.0-dev.32.3) a buff id the game's buff table
    /// does not have (no buff type of the game and no buff clone registered in this world: the message names the id; while
    /// kiln.gamedata cannot say, not loaded or not ready, the grant is made as before). Tick thread, server: a dedicated
    /// server, and a game that hosts its world (a solo world too).
    /// If the last grant's <see cref="BuffGrant.Remove"/> or a previous grant's rejoin removal is still running, the task faults with an
    /// <see cref="InvalidOperationException"/>. Retry after the game has finished that removal.
    /// Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
    /// <example><code>
    /// var aura = await Abilities.GrantBuff(player.Entity, AuraId, TimeSpan.FromMinutes(10), player.Entity);
    /// await aura.Renew(TimeSpan.FromMinutes(10));   // later: no gap
    /// await aura.Remove();                          // ours ends; another mod's or the game's own share stays
    /// </code></example>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    public static Task<BuffGrant> GrantBuff(EntityId target, uint buffId, TimeSpan duration, EntityId source = default) =>
        StartGrant(target, buffId, duration, source, endAtRejoin: false);

    /// <summary><see cref="GrantBuff"/> with options (<see cref="GrantOptions"/>): its source, and
    /// <see cref="GrantOptions.EndAtRejoin"/>, so a buff type the game saves with the character is taken off again at the
    /// player's next join (Living Legends, PR #47 review). Everything else is GrantBuff's: the same <see cref="BuffGrant"/>,
    /// shares, refusals and threads. A name of its own, not a GrantBuff overload: a method group that shipped takes no new
    /// overload. Null <paramref name="options"/> faults the task with an <see cref="ArgumentNullException"/>; with
    /// <c>EndAtRejoin</c>, a target that is no player in game faults it with an <see cref="ArgumentException"/>, and a player
    /// whose character kiln.characters cannot read with a <see cref="KilnUnavailableException"/>. Since 0.2.0-dev.32.3.</summary>
    /// <example><code>
    /// // a role buff for as long as the sidekick follows: no 30 s renewals, and nothing left over at the next join
    /// if (Abilities.IsBuffSaved(RoleBuff))
    ///     role = await Abilities.GrantBuffWith(player.Entity, RoleBuff, TimeSpan.FromHours(6),
    ///         new GrantOptions { Source = player.Entity, EndAtRejoin = true });
    /// </code></example>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Buffs)]
    [RequiresCapability(AbilitiesCaps.BuffList)]
    public static Task<BuffGrant> GrantBuffWith(EntityId target, uint buffId, TimeSpan duration, GrantOptions options)
    {
        if (options is null) return Task.FromException<BuffGrant>(new ArgumentNullException(nameof(options)));
        return StartGrant(target, buffId, duration, options.Source, options.EndAtRejoin);
    }

    private static Task<BuffGrant> StartGrant(EntityId target, uint buffId, TimeSpan duration, EntityId source, bool endAtRejoin)
    {
        if (BuffGrants.Refusal(target, buffId, duration) is { } bad) return Task.FromException<BuffGrant>(bad);
        try
        {
            Game.AssertTickThread();
            AbilitiesCaps.Require(AbilitiesCaps.Buffs);
            AbilitiesCaps.Require(AbilitiesCaps.BuffList);
            GrantGame.Start(Grants);
            return Grants.Grant(target, buffId, duration, source, ModContext.CurrentMod, endAtRejoin);
        }
        catch (Exception e)
        {
            return Task.FromException<BuffGrant>(e);
        }
    }

    /// <summary>Whether this type is eligible for capture before the group limit. For a game buff this reads its live
    /// <c>isSaved</c> flag (<c>buffs.saved</c>, edits in both directions count). For a buff clone this returns <c>true</c>
    /// only when the capture table includes it. Since 33.39 this requires <c>gamedata.buff_clone_save</c> and an explicit
    /// <c>isSaved</c> of <c>true</c> in the definition or a later edit (a clone that only inherits
    /// its base's flag stays unsaved, and placeholders/orphans never save). The character file still caps each group at its
    /// own limit (16 for Buff and Debuff). A saved effect can return at the next join with the time it had left, so a long
    /// grant of such a type wants <see cref="GrantOptions.EndAtRejoin"/> (<see cref="GrantBuffWith"/>). Throws
    /// <see cref="ArgumentException"/> for buff id 0 and for an id the game's buff table does not have, and
    /// <see cref="KilnUnavailableException"/> (<c>kiln.gamedata</c>) while the table cannot be read (not loaded, its world
    /// data not ready yet). Tick thread; a dedicated server and a game client alike. Since 0.2.0-dev.32.3.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static bool IsBuffSaved(uint buffId)
    {
        if (buffId == 0) throw new ArgumentException("buff id 0 names no buff", nameof(buffId));
        Game.AssertTickThread();
        return GameBuffTypes.Saved(buffId);
    }

    /// <summary>Kiln.Abilities' start: notes of grants that end at the next join, kept from an earlier run, are looked after
    /// from the first tick, before any mod grants a buff.</summary>
    internal static void StartRejoinWatch()
    {
        try
        {
            if (File.Exists(GameBuffGrants.RejoinPath)) GrantGame.Start(Grants);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Backend.Current.Log(0, LogLevel.Warn, "Kiln.Abilities: buff grants: the notes of grants that end at the next join: " + e.Message);
        }
    }

    /// <summary>The grants on an entity that still hold (every mod's; <see cref="GrantBuff"/>). Tick thread. Since
    /// 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static IReadOnlyList<BuffGrant> GrantsOf(EntityId target)
    {
        Game.AssertTickThread();
        return Grants.Of(target);
    }
}

/// <summary>Removes restored placeholder buffs on player join so a previously saved buff clone from a removed mod
/// cannot linger as an endless or slot-occupying junk effect on worlds where <c>GameDataMissing</c> registered a
/// placeholder. Runs only at join, and reads the player's effects only when a placeholder exists.</summary>
internal static class PlaceholderBuffCleanup
{
    private static int _started;

    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        var outer = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;
        try
        {
            Events.On<PlayerJoinedEvent>(static e =>
            {
                if (Lifecycle.Phase is not (ServerPhase.Starting or ServerPhase.Running)) return;
                if (e.Player.Entity.IsNone) return;
                _ = OnJoin(e.Player.Entity);
            });
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static async Task OnJoin(EntityId player)
    {
        try
        {
            var placeholders = BuffSaveability.PlaceholderBuffIds();
            if (placeholders.Count == 0) return;
            var results = await Clean(player, placeholders, Abilities.BuffsOf, Abilities.RemoveBuff);
            var removed = 0;
            foreach (var result in results)
                if (result.Ok) removed++;
                else Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Abilities: placeholder buff cleanup failed: {result}");
            if (removed > 0)
                Backend.Current.Log(0, LogLevel.Info,
                    $"Kiln.Abilities: removed {removed} restored placeholder buff(s) from player {player}");
        }
        catch (Exception ex)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Abilities: placeholder buff cleanup skipped: {ex.Message}");
        }
    }

    internal static Task<IReadOnlyList<BuffRemoveResult>> Clean(EntityId player, IReadOnlySet<uint> placeholders,
        Func<EntityId, IReadOnlyList<EntityBuff>> buffsOf, Func<EntityId, uint, Task<BuffRemoveResult>> remove)
    {
        if (player.IsNone || placeholders.Count == 0) return Task.FromResult<IReadOnlyList<BuffRemoveResult>>([]);
        return Abilities.RemoveAll(player, buffsOf(player), BuffSlots.All, remove, b => placeholders.Contains(b.Id));
    }
}
