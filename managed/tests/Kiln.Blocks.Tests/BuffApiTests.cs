// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>The buff API of 0.2.0-dev.32.37 over a fake game: <see cref="BuffId"/> (one handle for a uint id, a GUID and
/// the registry's text), <see cref="BuffSlots"/> and the cleanse by slot (<see cref="Abilities.RemoveBuffs"/>), the buff
/// watch behind <see cref="BuffGainedEvent"/> and <see cref="BuffEndedEvent"/>, and immunities (the applyBuff refusal and
/// the take-off of a buff that came anyway). What the game's applyBuff and removeBuff do natively is the labs'.</summary>
public sealed class BuffApiTests
{
    private const uint Hemotoxin = 0x5ac4f364, ShroudFatigue = 0x51098401, Poisoned = 0xc1c49a48, Rested = 0xcdbe9c80;
    private static readonly EntityId P1 = new(3), P2 = new(4), Wolf = new(5000);
    private const long Sec = 1_000_000_000;

    // ------------------------------------------------------------------------------------------------ BuffId ----

    [Fact]
    public void BuffId_hashes_a_guid_as_the_game_and_Abilities_IdOf_do()
    {
        var heal = new Guid("be0e7626-e95f-4a14-844a-2af52501698e");  // the potion's heal over time (abilities.md)
        Assert.Equal(0x339519bdu, BuffId.Of(heal).Value);
        Assert.Equal(Abilities.IdOf(heal), BuffId.Of(heal).Value);
        Assert.Equal(BuffId.Of(heal), BuffId.FromGuidBytes(heal.ToByteArray()));
        BuffId implicitFromGuid = heal;
        Assert.Equal(0x339519bdu, implicitFromGuid.Value);
        Assert.True(BuffId.Of(Guid.Empty).IsNone);
        Assert.True(BuffId.FromGuidBytes(new byte[16]).IsNone);
        Assert.Throws<ArgumentException>(() => BuffId.FromGuidBytes(new byte[4]));
        // the 16 bytes Kiln passes for an id (RemoveBuff/ApplyBuffById by id) hash back to it
        Assert.Equal(Hemotoxin, BuffId.Of(Abilities.BuffRefOf(Hemotoxin)).Value);
    }

    [Theory]
    [InlineData("0x5ac4f364")]
    [InlineData("0X5AC4F364")]
    [InlineData("5ac4f364")]
    [InlineData("buff_5ac4f364")]
    [InlineData("game:buff_5ac4f364")]
    [InlineData(" Game:Buff_5AC4F364 ")]
    public void BuffId_parses_every_text_form_of_a_buff(string text)
    {
        Assert.Equal(Hemotoxin, BuffId.Parse(text).Value);
        Assert.True(BuffId.TryParse(text, out var id));
        Assert.Equal(new BuffId(Hemotoxin), id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0x0")]
    [InlineData("0x")]
    [InlineData("game:buff_")]
    [InlineData("0x123456789")]
    [InlineData("hemotoxin")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void BuffId_refuses_text_that_names_no_buff(string? text)
    {
        Assert.False(BuffId.TryParse(text, out var id));
        Assert.True(id.IsNone);
        if (text is not null) Assert.Throws<FormatException>(() => BuffId.Parse(text));
    }

    [Fact]
    public void BuffId_parses_a_guid_text_to_its_hash()
    {
        Assert.Equal(0x339519bdu, BuffId.Parse("be0e7626-e95f-4a14-844a-2af52501698e").Value);
    }

    [Fact]
    public void BuffId_converts_both_ways_with_uint_and_compares_with_one()
    {
        BuffId b = Hemotoxin;               // uint -> BuffId
        uint back = b;                      // BuffId -> uint: every uint buff API takes a BuffId
        Assert.Equal(Hemotoxin, back);
        Assert.True(b == Hemotoxin);
        Assert.True(Hemotoxin == b);
        Assert.False(b != Hemotoxin);
        Assert.True(b != ShroudFatigue);
        Assert.True(b == new BuffId(Hemotoxin));
        Assert.Equal("0x5ac4f364", b.ToString());
        Assert.Equal("0x0000000a", new BuffId(10).ToString());
        Assert.True(BuffId.None.IsNone);
        Assert.True(default(BuffId) == BuffId.None);
    }

    [Fact]
    public void BuffId_display_name_is_never_empty()
    {
        BuffId b = 0x0badf00d;  // no game text for it here: the name made from its id
        Assert.False(string.IsNullOrEmpty(b.DisplayName));
        Assert.Contains("0badf00d", b.DisplayName, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrEmpty(b.DisplayNameIn("de-de")));
        Assert.Equal("No buff", BuffId.None.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, BuffId.None.DisplayNameSource);
        Assert.Equal(new EntityBuff(Hemotoxin, "Debuff").DisplayName, new BuffId(Hemotoxin).DisplayName);
    }

    // Shapes a mod writes (compiled, never run: these need a server world). A uint id, a GameBuffs.Ids constant, a
    // BuffId and a GUID reach every buff API with no cast; nothing here may turn ambiguous.
    private static async Task Shapes(EntityId e, Guid guid, BuffId id, uint raw)
    {
        await Abilities.RemoveBuff(e, id);            // the shipped uint overload, through BuffId -> uint
        await Abilities.RemoveBuff(e, raw);
        await Abilities.RemoveBuff(e, guid);
        await Abilities.ApplyBuffById(e, id);
        await Abilities.ApplyBuffById(e, BuffId.Of(guid));
        await Abilities.RenewBuff(e, id, TimeSpan.FromMinutes(1));
        using var a = Abilities.GrantImmunity(e, raw);
        using var b = Abilities.GrantImmunity(e, guid);
        using var c = Abilities.GrantImmunityForAll(Hemotoxin);
        _ = Abilities.IsImmune(e, guid);
        _ = new EntityBuff(raw, "Debuff").Is(id);
        _ = new PlayerBuff(raw, "Debuff").Is(id);
        _ = id == raw || raw == id || id == guid;
        _ = await Abilities.RemoveBuffs(e, BuffSlots.Debuff | BuffSlots.TerrainDebuff);
    }

    [Fact]
    public void The_shapes_mods_write_compile()
    {
        Assert.NotNull((Func<EntityId, Guid, BuffId, uint, Task>)Shapes);
    }

    // ----------------------------------------------------------------------------------------------- slots ------

    [Fact]
    public void Slots_name_the_games_slot_names_and_numbers()
    {
        Assert.True(new EntityBuff(Hemotoxin, "Debuff").IsIn(BuffSlots.Debuff));
        Assert.True(new EntityBuff(Hemotoxin, "Debuff").IsIn(BuffSlots.Debuff | BuffSlots.Food));
        Assert.False(new EntityBuff(Hemotoxin, "Debuff").IsIn(BuffSlots.Buff | BuffSlots.TerrainDebuff));
        Assert.True(new PlayerBuff(Rested, "Rested").IsIn(BuffSlots.All));
        Assert.False(new PlayerBuff(Rested, "Rested").IsIn(BuffSlots.None));
        Assert.False(new EntityBuff(1, "").IsIn(BuffSlots.All));
        Assert.Equal(new BuffId(Hemotoxin), new EntityBuff(Hemotoxin, "Debuff").Buff);
        Assert.Equal(new BuffId(Rested), new PlayerBuff(Rested, "Rested").Buff);
        string[] names = ["Food", "Buff", "Debuff", "Rested", "TerrainDebuff"];
        for (var i = 0u; i < 5; i++) Assert.Equal(BuffSlotNames.Of(names[i]), BuffSlotNames.Of(i));
        Assert.Equal(BuffSlots.None, BuffSlotNames.Of(5u));
    }

    [Fact]
    public async Task A_cleanse_by_slot_removes_each_buff_of_those_slots_once()
    {
        EntityBuff[] buffs =
        [
            new(0x11, "Food"), new(Rested, "Rested"), new(Poisoned, "Debuff"), new(Hemotoxin, "Debuff"),
            new(0x22, "TerrainDebuff"), new(Poisoned, "Debuff"), new(0x33, "Buff"),
        ];
        var asked = new List<uint>();
        Task<BuffRemoveResult> Remove(EntityId t, uint id)
        {
            asked.Add(id);
            return Task.FromResult(new BuffRemoveResult(t, id, id != Hemotoxin, id != Hemotoxin ? null : "refused"));
        }

        var r = await Abilities.RemoveAll(P1, buffs, BuffSlots.Debuff | BuffSlots.TerrainDebuff, Remove);
        Assert.Equal([Poisoned, Hemotoxin, 0x22u], asked);
        Assert.Equal([Poisoned, Hemotoxin, 0x22u], r.Select(x => x.Buff));
        Assert.Equal([true, false, true], r.Select(x => x.Ok));

        // a removal that cannot start is a result that says why; the others still go
        Task<BuffRemoveResult> Throws(EntityId t, uint id) =>
            id == Poisoned ? throw new InvalidOperationException("the game's ImpactRegistry is not loaded yet") : Remove(t, id);
        asked.Clear();
        var partial = await Abilities.RemoveAll(P1, buffs, BuffSlots.Debuff | BuffSlots.TerrainDebuff, Throws);
        Assert.Equal([Poisoned, Hemotoxin, 0x22u], partial.Select(x => x.Buff));
        Assert.Equal([false, false, true], partial.Select(x => x.Ok));
        Assert.Contains("ImpactRegistry", partial[0].Reason);

        asked.Clear();
        Assert.Empty(await Abilities.RemoveAll(P1, buffs, BuffSlots.None, Remove));
        Assert.Empty(await Abilities.RemoveAll(P1, [], BuffSlots.All, Remove));
        Assert.Empty(asked);
    }

    // ----------------------------------------------------------------------------------------------- watch ------

    private sealed class Game : IBuffWatchGame
    {
        public bool Running { get; set; } = true;
        public long Session { get; set; } = 1;
        public ulong RosterVersion { get; set; } = 1;
        public readonly List<EntityId> Players = [P1, P2];
        public readonly Dictionary<EntityId, List<BuffSlotRead>> Slots = new() { [P1] = [], [P2] = [] };
        public readonly HashSet<EntityId> Unreadable = [];
        public long Now = 1000 * Sec;
        public bool WantGained { get; set; } = true;
        public bool WantEnded { get; set; } = true;
        public readonly List<KilnEvent> Posted = [];
        public readonly List<(EntityId, uint)> Removed = [];
        public readonly List<string> Warnings = [];
        public int Reads, RosterReads;
        public bool RosterFails, RosterIncomplete;

        public bool Roster(List<EntityId> into, out bool complete)
        {
            RosterReads++;
            into.Clear();
            complete = !RosterIncomplete;
            if (RosterFails) return false;
            foreach (var p in Players) into.Add(p);
            return true;
        }

        public int Read(EntityId entity, Span<BuffSlotRead> into)
        {
            Reads++;
            if (Unreadable.Contains(entity)) return -2;
            if (!Slots.TryGetValue(entity, out var list)) return -1;
            var n = Math.Min(list.Count, into.Length);
            for (var i = 0; i < n; i++) into[i] = list[i];
            return n;
        }

        public long NowNs(EntityId entity) => Now;
        public Action<KilnEvent>? OnPost;

        public void Post(KilnEvent e)
        {
            Posted.Add(e);
            OnPost?.Invoke(e);
        }
        public void Remove(EntityId target, uint buff) => Removed.Add((target, buff));
        public void Warn(string text) => Warnings.Add(text);

        public void Give(EntityId e, uint id, BuffSlots slot, long endNs, uint buffEntity = 900)
        {
            if (!Slots.TryGetValue(e, out var list)) Slots[e] = list = [];
            list.Add(new BuffSlotRead { Id = id, Entity = buffEntity, Slot = slot, EndNs = endNs, Level = 1 });
        }

        public void Take(EntityId e, uint id) => Slots[e].RemoveAll(b => b.Id == id);
    }

    private sealed class Natives : IImmunityNatives
    {
        public string? Refuse;
        public int Attaches, Detaches;
        public NativeWrapHandler? Handler;
        public readonly List<string> Logs = [];

        public IDisposable? Attach(NativeWrapHandler handler, out string? why)
        {
            Attaches++;
            why = Refuse;
            if (Refuse is not null) return null;
            Handler = handler;
            return new Detach(this);
        }

        public void Log(string text) => Logs.Add(text);

        private sealed class Detach(Natives n) : IDisposable
        {
            public void Dispose() => n.Detaches++;
        }
    }

    private static (Game G, BuffWatch W, BuffImmunities I, Natives N) Setup()
    {
        var g = new Game();
        var n = new Natives();
        var i = new BuffImmunities(n);
        return (g, new BuffWatch(g, i), i, n);
    }

    private static T Only<T>(Game g) where T : KilnEvent => Assert.IsType<T>(Assert.Single(g.Posted));

    [Fact]
    public void Buffs_there_at_the_first_look_are_no_gain_and_a_new_one_is()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Rested, BuffSlots.Rested, g.Now + 600 * Sec);  // the player's saved buff at the join
        w.Step();
        Assert.Empty(g.Posted);

        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec, buffEntity: 2558);
        w.Step();
        var e = Only<BuffGainedEvent>(g);
        Assert.Equal(P1, e.Target);
        Assert.Equal(Poisoned, e.Buff.Value);
        Assert.Equal(BuffSlots.Debuff, e.Slot);
        Assert.Equal(TimeSpan.FromSeconds(6), e.Remaining);
        Assert.Equal(1, e.Level);
        Assert.Equal(new EntityId(2558), e.BuffEntity);
        Assert.False(string.IsNullOrEmpty(e.ToString()));
    }

    [Fact]
    public void A_buff_gone_at_its_end_expired_and_one_gone_early_was_removed()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        g.Give(P2, Hemotoxin, BuffSlots.Debuff, g.Now + 356_400 * Sec);
        w.Step();
        g.Now += 6 * Sec;
        g.Take(P1, Poisoned);   // ran out
        g.Take(P2, Hemotoxin);  // the antidote, 99 hours early
        w.Step();
        var ends = g.Posted.Cast<BuffEndedEvent>().ToDictionary(e => e.Target);
        Assert.Equal(2, ends.Count);
        Assert.Equal((Poisoned, BuffEndReason.Expired, BuffSlots.Debuff), (ends[P1].Buff.Value, ends[P1].Reason, ends[P1].Slot));
        Assert.Equal((Hemotoxin, BuffEndReason.Removed), (ends[P2].Buff.Value, ends[P2].Reason));
        Assert.Null(ends[P2].Mod);
    }

    [Fact]
    public void A_buff_gone_within_the_slack_of_its_end_expired()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        w.Step();
        g.Now += 6 * Sec - BuffWatch.ExpirySlackNs / 2;
        g.Take(P1, Poisoned);
        w.Step();
        Assert.Equal(BuffEndReason.Expired, Only<BuffEndedEvent>(g).Reason);
    }

    // The game takes a buff's entity (its end is read there) a step before it empties the slot.
    [Theory]
    [InlineData(6, 900u, false, BuffEndReason.Expired)]
    [InlineData(6, 0u, false, BuffEndReason.Expired)]    // the slot names no entity any more
    [InlineData(6, 900u, true, BuffEndReason.Expired)]   // another buff comes in that step
    [InlineData(2, 900u, false, BuffEndReason.Removed)]  // cured 4 s early
    [InlineData(6, 901u, false, BuffEndReason.Removed)]  // renewed: the new one's end was never read, the old one's is not its
    public void A_buff_whose_end_is_unreadable_in_its_last_step_ends_by_the_end_it_had(int after, uint entity, bool another, BuffEndReason reason)
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        w.Step();
        g.Now += after * Sec;
        g.Slots[P1][0] = g.Slots[P1][0] with { Entity = entity, EndNs = 0, Level = 0 };
        if (another) g.Give(P1, Rested, BuffSlots.Rested, g.Now + 600 * Sec, buffEntity: 77);
        w.Step();
        g.Posted.Clear();
        g.Take(P1, Poisoned);
        w.Step();
        Assert.Equal(reason, Only<BuffEndedEvent>(g).Reason);
    }

    [Fact]
    public void A_removal_by_a_mod_names_the_mod()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, ShroudFatigue, BuffSlots.Debuff, g.Now + 900 * Sec);
        w.Step();
        w.NoteRemoved(P1, ShroudFatigue, "living-legends");  // Kiln's RemoveBuff: the game answered removed
        w.Step();                                             // the slot still holds it a step after the answer
        Assert.Empty(g.Posted);
        g.Take(P1, ShroudFatigue);
        w.Step();
        var e = Only<BuffEndedEvent>(g);
        Assert.Equal((BuffEndReason.Removed, "living-legends"), (e.Reason, e.Mod));
    }

    [Fact]
    public void An_entity_that_leaves_ends_its_buffs_and_is_no_longer_watched()
    {
        var (g, w, _, _) = Setup();
        g.Give(P2, Rested, BuffSlots.Rested, g.Now + 600 * Sec);
        g.Give(P2, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);
        w.Step();
        g.Slots.Remove(P2);
        g.Players.Remove(P2);
        w.Step();
        Assert.Equal(2, g.Posted.Count);
        Assert.All(g.Posted.Cast<BuffEndedEvent>(), e => Assert.Equal((P2, BuffEndReason.TargetGone), (e.Target, e.Reason)));
        Assert.False(w.IsWatching(P2));
    }

    [Fact]
    public void A_player_who_leaves_the_roster_first_ends_its_buffs_too()
    {
        var (g, w, _, _) = Setup();
        g.Give(P2, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);
        w.Step();
        g.Players.Remove(P2);  // the leave event: the roster changes, the entity may linger for a step
        g.RosterVersion++;
        w.Step();
        var e = Only<BuffEndedEvent>(g);
        Assert.Equal((P2, Hemotoxin, BuffEndReason.TargetGone), (e.Target, e.Buff.Value, e.Reason));
        Assert.False(w.IsWatching(P2));
        g.WantEnded = false;  // nobody listens any more: players dropped from the watch end nothing
        g.Players.Add(P2);
        g.RosterVersion++;
        w.Step();
        g.WantGained = false;
        w.Step();
        Assert.Single(g.Posted);
    }

    [Fact]
    public void A_renewal_or_replacement_of_a_buff_kept_is_no_event_and_an_unreadable_step_changes_nothing()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec, buffEntity: 10);
        w.Step();
        g.Slots[P1][0] = new BuffSlotRead { Id = Poisoned, Entity = 11, Slot = BuffSlots.Debuff, EndNs = g.Now + 12 * Sec, Level = 2 };
        w.Step();
        g.Unreadable.Add(P1);
        g.Take(P1, Poisoned);
        w.Step();
        Assert.Empty(g.Posted);
        g.Unreadable.Clear();
        w.Step();  // read again: gone now, early (its end moved to +12 s by the renewal)
        Assert.Equal(BuffEndReason.Removed, Only<BuffEndedEvent>(g).Reason);
    }

    [Fact]
    public void Nothing_is_read_or_posted_while_nobody_listens()
    {
        var (g, w, _, _) = Setup();
        g.WantGained = g.WantEnded = false;
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        for (var i = 0; i < 10; i++) w.Step();
        Assert.Equal(0, g.Reads);
        Assert.Equal(0, w.WatchedCount);
        g.WantEnded = true;  // ended only: a buff gained meanwhile is read as there, not posted
        w.Step();
        g.Give(P1, Hemotoxin, BuffSlots.Debuff, g.Now + 60 * Sec);
        w.Step();
        Assert.Empty(g.Posted);
        g.Take(P1, Hemotoxin);
        w.Step();
        Assert.IsType<BuffEndedEvent>(Assert.Single(g.Posted));
    }

    [Fact]
    public void A_step_where_nothing_changed_allocates_nothing()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Rested, BuffSlots.Rested, g.Now + 600 * Sec);
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        g.Give(P2, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);
        for (var i = 0; i < 300; i++) w.Step();  // warm: the roster's list, the dictionaries
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) w.Step();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Empty(g.Posted);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void A_new_world_starts_over_and_a_stopped_one_is_not_read()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        w.Step();
        g.Running = false;
        var reads = g.Reads;
        w.Step();
        Assert.Equal(reads, g.Reads);
        Assert.Equal(0, w.WatchedCount);
        g.Running = true;
        g.Session = 2;
        g.Give(P1, Hemotoxin, BuffSlots.Debuff, g.Now + 60 * Sec);  // the next world's player, with its saved buffs
        w.Step();
        Assert.Empty(g.Posted);
    }

    [Fact]
    public void A_watched_creature_is_read_only_while_a_mod_asks()
    {
        var (g, w, _, _) = Setup();
        g.Give(Wolf, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        w.Step();
        Assert.False(w.IsWatching(Wolf));
        w.Ask(Wolf, true);
        w.Step();
        g.Give(Wolf, ShroudFatigue, BuffSlots.Debuff, g.Now + 900 * Sec);
        w.Step();
        Assert.Equal(Wolf, Only<BuffGainedEvent>(g).Target);
        w.Unask(Wolf, onTickThread: false);  // a handle disposed off the tick thread: let go at the next step
        Assert.True(w.IsWatching(Wolf));
        w.Step();
        Assert.False(w.IsWatching(Wolf));
    }

    [Fact]
    public void A_handler_that_asks_for_another_entity_changes_the_watched_set_at_the_next_step()
    {
        var (g, w, _, _) = Setup();
        w.Step();
        g.Slots[Wolf] = [];
        g.OnPost = _ => w.Ask(Wolf, true);  // events are delivered inside the step
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        w.Step();
        Assert.False(w.IsWatching(Wolf));
        g.OnPost = null;
        w.Step();
        Assert.True(w.IsWatching(Wolf));
    }

    // -------------------------------------------------------------------------------------------- immunities ----

    [Fact]
    public void An_immunity_refuses_the_games_applyBuff_for_its_target_only()
    {
        var (_, _, im, n) = Setup();
        var hemo = Abilities.BuffRefOf(Hemotoxin).ToByteArray();
        var immunity = im.Grant(P1, Hemotoxin, null);
        Assert.Equal(1, n.Attaches);
        Assert.True(immunity.BlocksApplication);
        Assert.True(BuffImmunities.Refuses(im.Table, hemo, P1.Value));
        Assert.False(BuffImmunities.Refuses(im.Table, hemo, P2.Value));
        Assert.False(BuffImmunities.Refuses(im.Table, Abilities.BuffRefOf(Poisoned).ToByteArray(), P1.Value));
        Assert.False(BuffImmunities.Refuses(im.Table, hemo.AsSpan(0, 4), P1.Value));
        Assert.False(BuffImmunities.Refuses(im.Table, hemo, 0));  // no target: the game's own answer stands
        Assert.True(im.IsImmune(P1.Value, Hemotoxin));

        immunity.Dispose();
        Assert.False(immunity.Active);
        Assert.Equal(BuffImmunityEnd.Disposed, immunity.EndedBy);
        Assert.False(immunity.BlocksApplication);
        Assert.False(BuffImmunities.Refuses(im.Table, hemo, P1.Value));
        im.Sync();
        Assert.Equal(1, n.Detaches);
    }

    [Fact]
    public void An_immunity_for_all_refuses_every_target_and_outlives_a_world()
    {
        var (g, w, im, _) = Setup();
        var all = im.Grant(EntityId.None, ShroudFatigue, null);
        var mine = im.Grant(P1, Hemotoxin, null);
        Assert.True(all.ForEveryEntity);
        Assert.True(BuffImmunities.Refuses(im.Table, Abilities.BuffRefOf(ShroudFatigue).ToByteArray(), Wolf.Value));
        w.Step();
        g.Session = 2;
        w.Step();
        Assert.True(all.Active);
        Assert.Equal(BuffImmunityEnd.WorldEnded, mine.EndedBy);
        Assert.False(im.IsImmune(P1.Value, Hemotoxin));
        Assert.True(im.IsImmune(P1.Value, ShroudFatigue));
    }

    [Fact]
    public void A_buff_an_immune_entity_gets_anyway_or_had_is_taken_off_once_per_retry()
    {
        var (g, w, im, _) = Setup();
        g.WantGained = g.WantEnded = false;  // immunities watch their targets with nobody listening
        g.Give(Wolf, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);  // it had it before
        im.Grant(Wolf, Hemotoxin, null);
        w.Step();
        Assert.Equal([(Wolf, Hemotoxin)], g.Removed);
        for (var i = 0; i < (int)BuffWatch.RemoveRetrySteps - 2; i++) w.Step();
        Assert.Single(g.Removed);  // the removal runs: not asked again
        g.Take(Wolf, Hemotoxin);
        w.Step();
        g.Give(Wolf, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);  // a food's or potion's path, past the attachment
        w.Step();
        Assert.Equal(2, g.Removed.Count);
        Assert.Equal(2, im.TakenOff);
        Assert.False(w.IsWatching(P1));  // nobody listens and no immunity for all: players are not read
    }

    // Ground such as tar gives its buff again at every step: the watch reads the same list each time, whether or not the
    // removal ran. Measured on 33.32: Tarred stayed for 272 steps after one ask.
    [Theory]
    [InlineData(false)]  // the removal did not take the buff off
    [InlineData(true)]   // it did, and the ground gave it again before the next read (a new buff entity, the same list)
    public void A_buff_an_immune_entity_still_has_is_asked_off_again_every_RemoveRetrySteps(bool givenAgain)
    {
        var (g, w, im, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.TerrainDebuff, g.Now + 9000 * Sec, buffEntity: 100);
        g.Give(P1, Rested, BuffSlots.Rested, g.Now + 600 * Sec);
        im.Grant(P1, Poisoned, null);
        var steps = 3 * (int)BuffWatch.RemoveRetrySteps;
        for (var i = 0; i < steps; i++)
        {
            w.Step();
            if (givenAgain) g.Slots[P1][0] = g.Slots[P1][0] with { Entity = (uint)(101 + i) };
        }
        Assert.Equal([(P1, Poisoned), (P1, Poisoned), (P1, Poisoned)], g.Removed);
    }

    // Another buff that comes and goes makes every read a different list; the one that stays is asked off all the same.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_buff_that_stays_is_asked_off_again_while_the_rest_of_the_list_changes_at_every_step(bool forAll)
    {
        var (g, w, im, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.TerrainDebuff, g.Now + 9000 * Sec);
        var immunity = im.Grant(forAll ? EntityId.None : P1, Poisoned, null);
        void Steps(int steps)
        {
            for (var i = 0; i < steps; i++)
            {
                if (i % 2 == 0) g.Give(P1, Rested, BuffSlots.Rested, g.Now + 600 * Sec);
                else g.Take(P1, Rested);
                w.Step();
            }
        }
        Steps(3 * (int)BuffWatch.RemoveRetrySteps);
        Assert.Equal([(P1, Poisoned), (P1, Poisoned), (P1, Poisoned)], g.Removed);
        immunity.Dispose();
        Steps(3 * (int)BuffWatch.RemoveRetrySteps);
        Assert.Equal(3, g.Removed.Count);
    }

    [Fact]
    public void An_immunity_for_all_asks_again_too_and_a_step_with_nothing_to_ask_allocates_nothing()
    {
        var (g, w, im, _) = Setup();
        g.Give(P1, ShroudFatigue, BuffSlots.Debuff, g.Now + 900 * Sec);
        g.Give(P2, Rested, BuffSlots.Rested, g.Now + 600 * Sec);
        im.Grant(EntityId.None, ShroudFatigue, null);
        im.Grant(P2, Hemotoxin, null);  // a target whose buffs are none it is immune to
        for (var i = 0; i < (int)BuffWatch.RemoveRetrySteps + 1; i++) w.Step();
        Assert.Equal([(P1, ShroudFatigue), (P1, ShroudFatigue)], g.Removed);

        g.Take(P1, ShroudFatigue);
        for (var i = 0; i < 300; i++) w.Step();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) w.Step();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void An_immunity_granted_later_takes_off_a_buff_already_watched()
    {
        var (g, w, im, _) = Setup();
        g.Give(P1, ShroudFatigue, BuffSlots.Debuff, g.Now + 900 * Sec);
        w.Step();
        Assert.Empty(g.Removed);
        im.Grant(EntityId.None, ShroudFatigue, null);
        w.Step();
        Assert.Equal([(P1, ShroudFatigue)], g.Removed);
    }

    [Fact]
    public void An_immune_targets_departure_ends_its_immunity()
    {
        var (g, w, im, _) = Setup();
        var i = im.Grant(Wolf, Poisoned, null);
        g.Slots[Wolf] = [];
        w.Step();
        Assert.True(w.IsWatching(Wolf));
        g.Slots.Remove(Wolf);
        w.Step();
        Assert.Equal(BuffImmunityEnd.TargetGone, i.EndedBy);
        Assert.False(w.IsWatching(Wolf));
    }

    [Fact]
    public void Where_the_attachment_is_refused_the_immunity_still_takes_buffs_off_and_says_so()
    {
        var (g, w, im, n) = Setup();
        n.Refuse = "kiln.abilities has no natives on this build";
        var i = im.Grant(P1, Hemotoxin, null);
        Assert.False(i.BlocksApplication);
        Assert.Equal(n.Refuse, im.WhyNotAttached);
        for (var k = 0; k < 5; k++) w.Step();
        Assert.Equal(1, n.Attaches);  // tried again only when the immunities change
        im.Grant(P2, Hemotoxin, null);
        Assert.Equal(2, n.Attaches);
        g.Give(P1, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);
        w.Step();
        Assert.Equal([(P1, Hemotoxin)], g.Removed);
    }

    [Fact]
    public void An_immunity_ends_with_the_mod_that_granted_it()
    {
        var (_, _, im, _) = Setup();
        var mod = HostAccess.CreateContext(new ModInfo("immune-mod", "immune-mod", "1.0.0", "no-such-folder"), 0, "no-such-folder");
        var i = im.Grant(P1, Hemotoxin, mod);
        Assert.Equal("immune-mod", i.Owner);
        mod.Retire();
        Assert.Equal(BuffImmunityEnd.OwnerUnloaded, i.EndedBy);
        Assert.Empty(im.Active);
    }

    // ------------------------------------------------------------------------------------ review 12-11: events ---

    [Fact]
    public void A_buff_swapped_for_another_within_one_step_ends_and_the_new_one_is_gained()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        w.Step();
        g.Slots[P1][0] = new BuffSlotRead { Id = Hemotoxin, Entity = 77, Slot = BuffSlots.Debuff, EndNs = g.Now + 9000 * Sec, Level = 1 };
        w.Step();
        Assert.Equal(2, g.Posted.Count);
        var ended = Assert.IsType<BuffEndedEvent>(g.Posted[0]);
        var gained = Assert.IsType<BuffGainedEvent>(g.Posted[1]);
        Assert.Equal((Poisoned, BuffEndReason.Removed), (ended.Buff.Value, ended.Reason));
        Assert.Equal(Hemotoxin, gained.Buff.Value);
    }

    [Fact]
    public void A_level_change_or_a_new_buff_entity_for_the_same_buff_is_no_event()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, ShroudFatigue, BuffSlots.Debuff, g.Now + 900 * Sec, buffEntity: 40);
        w.Step();
        g.Slots[P1][0] = g.Slots[P1][0] with { Level = 3 };
        w.Step();
        g.Slots[P1][0] = g.Slots[P1][0] with { Entity = 41, EndNs = g.Now + 1800 * Sec };
        w.Step();
        Assert.Empty(g.Posted);
    }

    [Fact]
    public void The_same_buff_twice_on_one_entity_counts_as_two()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, 0x77, BuffSlots.Food, g.Now + 600 * Sec, buffEntity: 1);
        w.Step();
        g.Give(P1, 0x77, BuffSlots.Food, g.Now + 900 * Sec, buffEntity: 2);  // a second slot with the same food
        w.Step();
        Assert.Equal(0x77u, Only<BuffGainedEvent>(g).Buff.Value);
        g.Posted.Clear();
        g.Slots[P1].RemoveAt(0);
        w.Step();
        Assert.Equal(0x77u, Only<BuffEndedEvent>(g).Buff.Value);
    }

    [Fact]
    public void A_death_that_clears_the_debuffs_ends_them_as_removed_and_the_respawn_gains_nothing()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
        g.Give(P1, Rested, BuffSlots.Rested, g.Now + 600 * Sec);
        w.Step();
        g.Slots[P1].Clear();  // the game clears what despawnOnDeath names; the player entity stays (slot + 1)
        w.Step();
        Assert.Equal(2, g.Posted.Count);
        Assert.All(g.Posted.Cast<BuffEndedEvent>(), e => Assert.Equal(BuffEndReason.Removed, e.Reason));
        g.Posted.Clear();
        w.Step();
        Assert.Empty(g.Posted);
    }

    [Fact]
    public void An_unreadable_player_list_keeps_the_players_watched()
    {
        var (g, w, _, _) = Setup();
        g.Give(P1, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);
        w.Step();
        g.RosterFails = true;
        g.RosterVersion++;
        for (var i = 0; i < (int)BuffWatch.RosterEvery * 2 + 2; i++) w.Step();
        Assert.Empty(g.Posted);  // no TargetGone for a list that could not be read
        Assert.True(w.IsWatching(P1));
        Assert.InRange(g.RosterReads, 2, 4);  // asked again every RosterEvery, not every step
        g.RosterFails = false;
        g.Take(P1, Hemotoxin);
        w.Step();
        Assert.Equal(BuffEndReason.Removed, Only<BuffEndedEvent>(g).Reason);
    }

    [Fact]
    public void The_players_are_listed_again_soon_only_while_one_has_no_entity()
    {
        var (g, w, _, _) = Setup();
        g.RosterIncomplete = true;
        w.Step();
        for (var i = 0; i < (int)BuffWatch.RosterEvery * 3; i++) w.Step();
        Assert.Equal(4, g.RosterReads);
        g.RosterIncomplete = false;
        g.RosterReads = 0;
        for (var i = 0; i < (int)(BuffWatch.RosterEvery + BuffWatch.RosterFallbackEvery); i++) w.Step();
        Assert.Equal(2, g.RosterReads);  // the one that saw it complete, then only the fallback
        g.RosterReads = 0;
        g.RosterVersion++;  // a join or a leave
        w.Step();
        Assert.Equal(1, g.RosterReads);
    }

    // -------------------------------------------------------------------------------- review 12-11: immunities ---

    [Fact]
    public void A_player_who_leaves_the_roster_loses_its_immunity_at_once()
    {
        var (g, w, im, _) = Setup();
        var i = im.Grant(P2, Hemotoxin, null);
        w.Step();
        g.Players.Remove(P2);  // left; the entity lingers a step (and the next player may get the same id)
        g.RosterVersion++;
        w.Step();
        Assert.Equal(BuffImmunityEnd.TargetGone, i.EndedBy);
        Assert.False(im.IsImmune(P2.Value, Hemotoxin));
        Assert.False(w.IsWatching(P2));
    }

    [Fact]
    public void The_world_stopping_ends_the_immunities_of_one_entity_only()
    {
        var (_, w, im, _) = Setup();
        var mine = im.Grant(P1, Hemotoxin, null);
        var all = im.Grant(EntityId.None, ShroudFatigue, null);
        w.WorldStopping();
        Assert.Equal(BuffImmunityEnd.WorldEnded, mine.EndedBy);
        Assert.True(all.Active);
        Assert.Same(all, Assert.Single(im.Active));
    }

    [Fact]
    public void Two_mods_immunities_to_one_buff_overlap()
    {
        var (g, w, im, n) = Setup();
        var a = HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1.0.0", "no-such-folder"), 0, "no-such-folder");
        var b = HostAccess.CreateContext(new ModInfo("mod-b", "mod-b", "1.0.0", "no-such-folder"), 0, "no-such-folder");
        var hemo = Abilities.BuffRefOf(Hemotoxin).ToByteArray();
        var ia = im.Grant(P1, Hemotoxin, a);
        var ib = im.Grant(P1, Hemotoxin, b);
        var forAll = im.Grant(EntityId.None, Hemotoxin, b);
        Assert.Equal(1, n.Attaches);
        ia.Dispose();
        Assert.True(BuffImmunities.Refuses(im.Table, hemo, P1.Value));
        forAll.Dispose();
        Assert.True(BuffImmunities.Refuses(im.Table, hemo, P1.Value));
        Assert.False(BuffImmunities.Refuses(im.Table, hemo, P2.Value));
        b.Retire();
        Assert.Equal(BuffImmunityEnd.OwnerUnloaded, ib.EndedBy);
        Assert.Equal(BuffImmunityEnd.Disposed, forAll.EndedBy);
        Assert.False(BuffImmunities.Refuses(im.Table, hemo, P1.Value));
        w.Step();  // the next step takes the attachment off: the game's applyBuff is as it was
        Assert.Equal(1, n.Detaches);
        g.Give(P1, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);
        w.Step();
        Assert.Empty(g.Removed);
        a.Retire();  // no test leaves a live mod behind (ModContext.TrackLive is process-wide)
        Assert.Equal(BuffImmunityEnd.Disposed, ia.EndedBy);
    }

    [Fact]
    public void An_ended_immunity_leaves_no_handler_on_its_mod()
    {
        var (_, _, im, _) = Setup();
        var mod = HostAccess.CreateContext(new ModInfo("many", "many", "1.0.0", "no-such-folder"), 0, "no-such-folder");
        var before = RetiringCount(mod);
        for (var k = 0; k < 50; k++) im.Grant(P1, Hemotoxin, mod).Dispose();
        Assert.Equal(before, RetiringCount(mod));
        var kept = im.Grant(P1, Hemotoxin, mod);
        Assert.Equal(before + 1, RetiringCount(mod));
        mod.Retire();
        Assert.Equal(BuffImmunityEnd.OwnerUnloaded, kept.EndedBy);
    }

    private static int RetiringCount(ModContext mod) =>
        (typeof(ModContext).GetField("Retiring", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(mod) as Delegate)?.GetInvocationList().Length ?? 0;

    [Fact]
    public void A_buff_that_bypasses_applyBuff_is_seen_gained_then_taken_off()
    {
        var (g, w, im, _) = Setup();
        im.Grant(P1, Hemotoxin, null);
        w.Step();
        g.Give(P1, Hemotoxin, BuffSlots.Debuff, g.Now + 9000 * Sec);  // a food's ApplyBuffEvent, a follow-up: applyBuffCore
        w.Step();
        Assert.Equal(Hemotoxin, Only<BuffGainedEvent>(g).Buff.Value);
        Assert.Equal([(P1, Hemotoxin)], g.Removed);
    }

    // --------------------------------------------------------------------------------------- review 12-11: cost ---

    [Theory]
    [InlineData(16, 8, 0)]
    [InlineData(64, 24, 0)]
    [InlineData(64, 24, 64)]
    public void The_per_step_diff_is_cheap_and_allocates_nothing(int players, int buffs, int creatures)
    {
        var (g, w, im, _) = Setup();
        g.Players.Clear();
        g.Slots.Clear();
        for (var p = 1; p <= players; p++)
        {
            var e = new EntityId((uint)p);
            g.Players.Add(e);
            for (var b = 0; b < buffs; b++)
                g.Give(e, 0x1000u + (uint)b, b < 4 ? BuffSlots.Food : b < 20 ? BuffSlots.Buff : BuffSlots.Debuff, g.Now + (600 + b) * Sec);
        }
        var handles = new List<EntityId>();
        for (var c = 0; c < creatures; c++)
        {
            var e = new EntityId(10_000u + (uint)c);
            g.Give(e, Poisoned, BuffSlots.Debuff, g.Now + 6 * Sec);
            w.Ask(e, true);
            handles.Add(e);
        }
        if (creatures > 0) im.Grant(EntityId.None, Hemotoxin, null);  // an immunity for all: players read with no subscriber too
        for (var i = 0; i < 700; i++) w.Step();  // warm: the roster, the dictionaries, the fallback re-read
        Assert.Empty(g.Posted);

        const int Steps = 2000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < Steps; i++) w.Step();
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(t0);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var perStepUs = elapsed.TotalMicroseconds / Steps;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"buff watch: {players} players x {buffs} buffs + {creatures} creatures: {perStepUs:F2} us/step (fake reads included), {allocated} B over {Steps} steps");
        Assert.Equal(0, allocated);
        Assert.Empty(g.Posted);
        // generous: the managed side of 128 entities x 24 slots is a few microseconds; a regression to lists or LINQ is not
        Assert.True(perStepUs < 2000, $"{perStepUs:F1} us per step");
    }

    // --------------------------------------------------------------------------------------- expanded buff room ---

    [Fact]
    public void BuffWatch_handles_150_rows_and_window_bank_reordering_posts_no_events_and_allocates_nothing()
    {
        var (g, w, im, _) = Setup();
        g.Players.Clear();
        g.Players.Add(P1);
        g.Slots.Clear();
        g.Slots[P1] = [];
        // 4 food + 128 buffs (16 window + 112 bank) + 16 debuffs + rested + terrain = 150 rows.
        for (var i = 0; i < 4; i++) g.Give(P1, 0x1000u + (uint)i, BuffSlots.Food, g.Now + 600 * Sec, 100 + (uint)i);
        for (var i = 0; i < 128; i++) g.Give(P1, 0x2000u + (uint)i, BuffSlots.Buff, g.Now + (600 + i) * Sec, 200 + (uint)i);
        for (var i = 0; i < 16; i++) g.Give(P1, 0x3000u + (uint)i, BuffSlots.Debuff, g.Now + 600 * Sec, 400 + (uint)i);
        g.Give(P1, Rested, BuffSlots.Rested, g.Now + 600 * Sec, 500);
        g.Give(P1, 0x5000u, BuffSlots.TerrainDebuff, g.Now + 600 * Sec, 501);
        Assert.Equal(BuffWatch.MaxSlots, g.Slots[P1].Count);

        w.Step();
        Assert.Empty(g.Posted);

        // Warm scratch dictionaries with one swap before measuring allocations.
        (g.Slots[P1][4], g.Slots[P1][131]) = (g.Slots[P1][131], g.Slots[P1][4]);
        w.Step();
        Assert.Empty(g.Posted);

        // Reorder window <-> bank entries repeatedly: zero events, zero allocations.
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var k = 0; k < 100; k++)
        {
            (g.Slots[P1][4 + (k % 16)], g.Slots[P1][20 + (k % 112)]) = (g.Slots[P1][20 + (k % 112)], g.Slots[P1][4 + (k % 16)]);
            w.Step();
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Empty(g.Posted);

        // Remove the 128th buff (row past index 40) and verify BuffEndedEvent fires accurately.
        var removedId = g.Slots[P1][131].Id;
        g.Slots[P1].RemoveAt(131);
        w.Step();
        var ended = Only<BuffEndedEvent>(g);
        Assert.Equal(removedId, ended.Buff.Value);
        Assert.Equal(BuffSlots.Buff, ended.Slot);
        Assert.Equal(BuffEndReason.Removed, ended.Reason);

        // Grant immunity to a buff sitting in the bank (past row 40) and verify enforcement removes it.
        g.Posted.Clear();
        var bankId = g.Slots[P1][100].Id;
        im.Grant(P1, bankId, null);
        w.Step();
        Assert.Equal([(P1, bankId)], g.Removed);
    }

    [Fact]
    public async Task RemoveAll_removes_buffs_past_row_40()
    {
        var buffs = Enumerable.Range(0, 128).Select(i => new EntityBuff(0x2000u + (uint)i, "Buff")).ToArray();
        var removed = new List<uint>();
        var res = await Abilities.RemoveAll(P1, buffs, BuffSlots.Buff, (t, id) =>
        {
            removed.Add(id);
            return Task.FromResult(new BuffRemoveResult(t, id, true, null));
        });
        Assert.Equal(128, res.Count);
        Assert.Equal(0x2000u + 127u, removed[^1]);
    }
}
