// SPDX-License-Identifier: MIT
// Kiln 1.0, contract section 5 ("every do has a get"): KnowledgeScope.WithheldExperience reads back the ids
// WithholdExperience / TryWithholdExperience set for the player, the calling mod's own, and drops them when the guard does
// (a release, the player's leave, the world's stop, a fault, the mod's unload). Against a synthetic kiln.knowledge that
// keeps the guard's sets as kiln.knowledge does (per owner and player; GuardedIds = the union's size).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.QuestTests;

[Collection("Flame service")]   // KnowledgeNative's table is static
public sealed unsafe class WithheldExperienceTests
{
    private static bool _guard = true, _inGame = true;
    private static readonly Dictionary<(ulong Owner, uint Player), uint[]> Guarded = new();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(KnowledgeNative.ShareStatus* st)
    {
        var size = Math.Min(st->Size, 232u);
        var full = new KnowledgeNative.ShareStatus
        {
            Size = 232, Guard = _guard ? (byte)1 : (byte)0, QuestGuard = _guard ? (byte)1 : (byte)0, GuardReady = _guard ? (byte)1 : (byte)0,
            GuardedIds = (uint)Guarded.GroupBy(g => g.Key.Player).Sum(p => p.SelectMany(g => g.Value).Distinct().Count()),
        };
        Buffer.MemoryCopy(&full, st, size, size);
        st->Size = size;
        return KnowledgeNative.Ok;
    }

    // experience_guard_ex as kiln.knowledge answers it: a release always; else the guard, then the player
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GuardEx(ulong owner, uint player, uint* ids, uint count, uint* why)
    {
        *why = KnowledgeNative.GuardOk;
        if (count == 0) { Guarded.Remove((owner, player)); return KnowledgeNative.Ok; }
        if (!_guard) { *why = KnowledgeNative.GuardUnavailable; return KnowledgeNative.Unavailable; }
        if (!_inGame) { *why = KnowledgeNative.GuardNotInGame; return KnowledgeNative.Unavailable; }
        Guarded[(owner, player)] = new ReadOnlySpan<uint>(ids, (int)count).ToArray().Distinct().Order().ToArray();
        return KnowledgeNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GuardOld(ulong owner, uint player, uint* ids, uint count) => KnowledgeNative.Unavailable;

    // experience_guard_get (kiln.knowledge 1.0): the guard's ids of (owner, player), the first cap of them
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GuardGet(ulong owner, uint player, uint* dst, uint cap, uint* count)
    {
        var ids = Guarded.TryGetValue((owner, player), out var held) ? held : [];
        *count = (uint)ids.Length;
        var n = Math.Min(cap, (uint)ids.Length);
        for (var i = 0; i < n; i++) dst[i] = ids[i];
        return n < ids.Length ? KnowledgeNative.BufferTooSmall : KnowledgeNative.Ok;
    }

    // read: a kiln.knowledge 1.0 with experience_guard_get; else an older one, which Kiln keeps a copy for
    private static void With(Action body, Func<EntityId, ulong?>? stamps = null, bool read = false)
    {
        var field = typeof(KnowledgeNative).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
        var saved = field.GetValue(null);
        var size = read ? sizeof(KnowledgeNative.GuardGetTable) : sizeof(KnowledgeNative.GuardTable);
        var g = (KnowledgeNative.GuardGetTable*)NativeMemory.AllocZeroed((nuint)size);
        var t = &g->V3317.V3214;
        (_guard, _inGame) = (true, true);
        Guarded.Clear();
        WithheldIds.Clear();
        WithheldIds.StampSeam = stamps ?? (_ => 0);
        try
        {
            t->V3214.V3213.V29.V1.Header.Size = (uint)size;
            t->V3214.V3213.ShareStatusFn = &Status;
            t->V3214.V3213.ExperienceGuard = &GuardOld;
            t->ExperienceGuardEx = &GuardEx;
            if (read) g->ExperienceGuardGet = &GuardGet;
            field.SetValue(null, Pointer.Box(t, typeof(KnowledgeNative.Table*)));
            body();
        }
        finally
        {
            field.SetValue(null, saved);
            NativeMemory.Free(g);
            WithheldIds.StampSeam = null;
            WithheldIds.Clear();
        }
    }

    private static KnowledgeScope Player => Knowledge.For(new EntityId(1));

    [Fact]
    public void Reads_back_the_ids_as_the_guard_keeps_them_and_a_refusal_changes_nothing()
    {
        With(() =>
        {
            Assert.Empty(Player.WithheldExperience);   // nothing set

            Player.WithholdExperience([0x30u, 0x10u, 0x30u, 0x20u]);
            Assert.Equal([0x10u, 0x20u, 0x30u], Player.WithheldExperience);   // sorted, each once
            Assert.Empty(Knowledge.For(new EntityId(2)).WithheldExperience);   // another player

            // a set replaces this mod's ids for the player
            Assert.True(Player.TryWithholdExperience([0x77u]).Ok);
            Assert.Equal([0x77u], Player.WithheldExperience);

            // refused: nothing changed
            _inGame = false;
            Assert.Equal(KnowledgeGuardOutcome.PlayerNotInGame, Player.TryWithholdExperience([0x99u]).Outcome);
            Assert.Equal([0x77u], Player.WithheldExperience);
            _inGame = true;

            // a release
            Player.WithholdExperience([]);
            Assert.Empty(Player.WithheldExperience);
            Assert.Equal(0, WithheldIds.Count);

            // the world scope: XP is per player, nothing to read
            Assert.Empty(Knowledge.World.WithheldExperience);
        });
    }

    [Fact]
    public void A_leave_a_stopped_world_or_a_fault_drops_the_ids_as_the_guard_does()
    {
        ulong? session = 7;
        With(() =>
        {
            Player.WithholdExperience([0x10u]);
            Assert.Equal([0x10u], Player.WithheldExperience);

            // the player left: the slot is empty, then the next session in it; the ids do not come back
            session = null;
            Guarded.Clear();   // kiln.knowledge dropped them at the leave (other players' ids may still be held)
            Guarded[(99, 2)] = [0x55u];
            Assert.Empty(Player.WithheldExperience);
            session = 8;
            Assert.Empty(Player.WithheldExperience);
            Assert.Equal(0, WithheldIds.Count);

            // the same session reads them; the world stopped (the guard holds no id at all): gone
            Player.WithholdExperience([0x20u]);
            Assert.Equal([0x20u], Player.WithheldExperience);
            Guarded.Clear();
            Assert.Empty(Player.WithheldExperience);

            // a fault turned the guard off: every id went
            Player.WithholdExperience([0x30u]);
            Assert.Equal([0x30u], Player.WithheldExperience);
            _guard = false;
            Assert.Empty(Player.WithheldExperience);
        }, _ => session);
    }

    [Fact]
    public void Each_mod_reads_its_own_ids_and_an_unload_drops_them()
    {
        var a = new ModContext(new ModInfo("withheld-probe-a", "A", "1.0.0", ""), new Logger(201), "") { Owner = 201 };
        var b = new ModContext(new ModInfo("withheld-probe-b", "B", "1.0.0", ""), new Logger(202), "") { Owner = 202 };
        With(() =>
        {
            As(a, () => Player.WithholdExperience([0x10u, 0x11u]));
            As(b, () => Player.WithholdExperience([0x20u]));
            Assert.Equal([0x10u, 0x11u], As(a, () => Player.WithheldExperience));
            Assert.Equal([0x20u], As(b, () => Player.WithheldExperience));
            Assert.Empty(Player.WithheldExperience);   // Kiln's own code (no mod) set none
            Assert.Equal(2, WithheldIds.Count);

            a.Retire();   // the unload: kiln.knowledge drops the owner's ids, and so does the copy
            Assert.Equal(1, WithheldIds.Count);
            Assert.Equal([0x20u], As(b, () => Player.WithheldExperience));
        });
    }

    [Fact]
    public void The_guard_read_sits_where_kiln_knowledge_appends_it()
    {
        Assert.Equal(368, sizeof(KnowledgeNative.GuardGetTable));   // kiln_knowledge.h: 368 bytes since 1.0
        KnowledgeNative.GuardGetTable t = default;
        Assert.Equal(360, (int)((byte*)&t.ExperienceGuardGet - (byte*)&t));
    }

    [Fact]
    public void Kiln_knowledge_answers_from_its_guard_also_when_kiln_players_could_not_tell_the_player()
    {
        // the ids were set while kiln.players had no stamp for the player (not in game for it yet, or off): a copy cannot see
        // the leave while another player's ids stay guarded; kiln.knowledge's own read of its guard can
        With(() =>
        {
            Player.WithholdExperience([0x10u, 0x10u]);
            Assert.Equal([0x10u], Player.WithheldExperience);
            Assert.Equal(0, WithheldIds.Count);   // nothing kept: kiln.knowledge answers

            Guarded.Remove((0, 1));        // the player left: kiln.knowledge dropped their ids
            Guarded[(99, 2)] = [0x55u];    // another player's stay
            Assert.Empty(Player.WithheldExperience);

            // more ids than the first ask has room for
            var many = Enumerable.Range(1, 40).Select(i => (uint)(41 - i)).ToArray();
            Player.WithholdExperience(many);
            Assert.Equal(many.Order().ToArray(), Player.WithheldExperience);

            Assert.Empty(Knowledge.World.WithheldExperience);
            Assert.Empty(Knowledge.For(new EntityId(2)).WithheldExperience);   // only this mod's (Kiln's own code here)
        }, read: true);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_keeps_no_copy()
    {
        var a = new ModContext(new ModInfo("withheld-probe-late", "Late", "1.0.0", ""), new Logger(203), "") { Owner = 203 };
        With(() =>
        {
            As(a, () => Player.WithholdExperience([0x10u]));
            a.Retire();
            Assert.Equal(0, WithheldIds.Count);

            // an await of the unloaded mod resumes after its unload, and this kiln.knowledge takes the set (its owner's
            // retirement has not reached it yet): the copy keeps nothing, and the retired mod is not watched for good
            As(a, () => Player.WithholdExperience([0x20u]));
            Assert.Equal(0, WithheldIds.Count);
            Assert.Empty(As(a, () => Player.WithheldExperience));
        });
    }

    private static T As<T>(ModContext mod, Func<T> body)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return body(); }
        finally { ModContext.CurrentMod = outer; }
    }

    private static void As(ModContext mod, Action body) => As(mod, () => { body(); return 0; });
}
