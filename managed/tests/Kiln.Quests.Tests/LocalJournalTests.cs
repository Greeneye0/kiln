// SPDX-License-Identifier: MIT
// The joined client's journal (0.2.0-dev.33.17, kiln#329): LocalJournal / LocalJournalWatch over kiln_knowledge.h
// local_watch / local_read / local_unwatch, against a synthetic table. Capacity: no refusal of its own past the former
// limits (MaxQueries keeps its value), and an older kiln.knowledge's refusals still explain themselves.
#pragma warning disable KILNX002
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.QuestTests;

[Collection("Flame service")]   // KnowledgeNative's table is static
public sealed unsafe class LocalJournalTests
{
    // what the synthetic kiln.knowledge holds: any number of watches (ids from 41); the last one's queries and states
    private static KnowledgeNative.Query[] _queries = [];
    private static uint _mode, _status = 3, _why, _version = 7, _lastCount;
    private static ulong _revision = 1, _nextId = 40;
    private static readonly HashSet<ulong> _live = [];
    private static int _watchRc, _unwatches;
    private static byte[] _states = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Watch(ulong owner, KnowledgeNative.Query* q, uint count, uint mode, ulong* id)
    {
        *id = 0;
        _lastCount = count;
        if (_watchRc != KnowledgeNative.Ok) return _watchRc;
        _queries = new ReadOnlySpan<KnowledgeNative.Query>(q, (int)count).ToArray();
        _mode = mode;
        _states = new byte[count];
        *id = ++_nextId;
        _live.Add(*id);
        return KnowledgeNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong id, byte* states, uint cap, KnowledgeNative.LocalInfo* info)
    {
        if (id == 0 || !_live.Contains(id)) return KnowledgeNative.NotFound;
        if (info->Size < 40) return KnowledgeNative.InvalidArgument;
        var n = Math.Min(cap, (uint)_states.Length);
        for (var i = 0; i < n; i++) states[i] = _states[i];
        *info = new KnowledgeNative.LocalInfo
        {
            Size = 40, Status = _status, Why = _why, Count = (uint)_states.Length, Mode = _mode, KnowledgeVersion = _version,
            Revision = _revision, Passes = _status == 3 ? 1u : 0u,
        };
        return cap < _states.Length && cap != 0 ? KnowledgeNative.BufferTooSmall : KnowledgeNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unwatch(ulong id)
    {
        if (!_live.Remove(id)) return KnowledgeNative.NotFound;
        _unwatches++;
        return KnowledgeNative.Ok;
    }

    private static T With<T>(uint tableSize, Func<T> body)
    {
        var field = typeof(KnowledgeNative).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
        var saved = field.GetValue(null);
        var t = (KnowledgeNative.LocalTable*)NativeMemory.AllocZeroed((nuint)sizeof(KnowledgeNative.LocalTable));
        try
        {
            t->V3214.V3214.V3213.V29.V1.Header.Size = tableSize;
            t->LocalWatch = &Watch;
            t->LocalRead = &Read;
            t->LocalUnwatch = &Unwatch;
            field.SetValue(null, Pointer.Box(t, typeof(KnowledgeNative.Table*)));
            return body();
        }
        finally
        {
            field.SetValue(null, saved);
            NativeMemory.Free(t);
        }
    }

    private static void Reset(int watchRc = KnowledgeNative.Ok, uint status = 3, uint why = 0)
    {
        (_watchRc, _status, _why, _revision, _version, _unwatches, _nextId, _lastCount) = (watchRc, status, why, 1, 7, 0, 40, 0);
        _live.Clear();
    }

    private static readonly uint Full = (uint)sizeof(KnowledgeNative.LocalTable);
    private static readonly KnowledgeQuery[] Lore = [KnowledgeQuery.IsSet(0x1001), KnowledgeQuery.IsSet(0x1002),
        new(0x2001, KnowledgeQueryType.SimpleCount, KnowledgeCompare.GreaterThan, 2, PlayerOnly: true)];

    [Fact]
    public void The_layouts_match_kiln_knowledge_h()
    {
        Assert.Equal(40, sizeof(KnowledgeNative.LocalInfo));
        KnowledgeNative.LocalInfo i = default;
        Assert.Equal(24, (int)((byte*)&i.Revision - (byte*)&i));
        Assert.Equal(32, (int)((byte*)&i.Passes - (byte*)&i));
        Assert.Equal(360, sizeof(KnowledgeNative.LocalTable));
        KnowledgeNative.LocalTable t = default;
        Assert.Equal(336, (int)((byte*)&t.LocalWatch - (byte*)&t));
        Assert.Equal(344, (int)((byte*)&t.LocalRead - (byte*)&t));
        Assert.Equal(352, (int)((byte*)&t.LocalUnwatch - (byte*)&t));
    }

    [Fact]
    public void A_watch_hands_the_queries_over_and_reads_one_state_each()
    {
        Reset();
        With(Full, () =>
        {
            Assert.True(LocalJournal.Available);
            using var w = LocalJournal.Watch(Lore, KnowledgeMode.Personal, "Embervale lore");
            Assert.Equal("Embervale lore", w.DisplayName);
            Assert.Equal(KnowledgeMode.Personal, w.Mode);
            Assert.Equal(2u, _mode);
            Assert.Equal(3, _queries.Length);
            Assert.Equal(0x1001u, _queries[0].Id);
            Assert.Equal((byte)KnowledgeQueryType.SimpleBool, _queries[0].Type);
            Assert.Equal((byte)KnowledgeCompare.Equals, _queries[0].Compare);
            Assert.Equal(1u, _queries[0].CompareValue);
            Assert.Equal(1, _queries[2].PlayerOnly);
            Assert.Equal(2u, _queries[2].CompareValue);

            _states = [2, 1, 0];
            _revision = 5;
            var r = w.Read();
            Assert.Equal(LocalJournalStatus.Ready, r.Status);
            Assert.Null(r.Reason);
            Assert.Equal(5ul, r.Revision);
            Assert.Equal(7u, r.KnowledgeVersion);
            Assert.Equal([LocalJournalState.Met, LocalJournalState.Unmet, LocalJournalState.Unknown], r.States);
            Assert.True(r.IsMet(0));
            Assert.False(r.IsMet(1));
            Assert.Equal(1, r.MetCount);
            Assert.Same(w.Queries, r.Queries);
            Assert.Equal("Embervale lore", r.DisplayName);
            Assert.Equal(5ul, w.Revision);
            Assert.Equal(LocalJournalStatus.Ready, w.Status);
            Assert.Contains("1/3 met", r.ToString());
            return 0;
        });
    }

    [Fact]
    public void Not_ready_reads_say_why_and_hold_no_states()
    {
        Reset(status: 1);
        With(Full, () =>
        {
            using var w = LocalJournal.Watch(Lore);
            Assert.Equal("Journal watch (3 queries)", w.DisplayName);
            Assert.Equal(KnowledgeMode.Shared, w.Mode);
            _states = [2, 2, 2];
            var r = w.Read();
            Assert.Equal(LocalJournalStatus.NoWorld, r.Status);
            Assert.Contains("main menu", r.Reason);
            Assert.All(r.States, s => Assert.Equal(LocalJournalState.Unknown, s));
            Assert.Equal(0, r.MetCount);
            _status = 2;
            Assert.Contains("first read", w.Read().Reason);
            (_status, _why) = (0, 1);
            Assert.Contains("dedicated server", w.Read().Reason);
            _why = 2;
            Assert.Contains("quests.local_journal", w.Read().Reason);
            _why = 4;
            Assert.Contains("faulted", w.Read().Reason);
            return 0;
        });
    }

    [Fact]
    public void A_partial_read_makes_no_deadline_promise_and_queries_stay_paired_with_the_native_copy()
    {
        Reset(status: 2);
        With(Full, () =>
        {
            var input = Enumerable.Repeat(KnowledgeQuery.IsSet(1), LocalJournal.MaxQueries + 1).ToArray();
            using var watch = LocalJournal.Watch(input);
            input[^1] = KnowledgeQuery.IsSet(2);
            var read = watch.Read();
            Assert.Equal(LocalJournalStatus.Reading, read.Status);
            Assert.DoesNotContain("next client step", read.Reason);
            Assert.All(read.States, state => Assert.Equal(LocalJournalState.Unknown, state));
            Assert.Equal(_queries[^1].Id, read.Queries[^1].Id);
            if (read.Queries is IList<KnowledgeQuery> list)
                Assert.Throws<NotSupportedException>(() => list[^1] = input[^1]);
            Assert.Equal(_queries[^1].Id, watch.Queries[^1].Id);
            return 0;
        });
    }

    [Fact]
    public void Dispose_ends_the_watch_once()
    {
        Reset();
        With(Full, () =>
        {
            var w = LocalJournal.Watch(Lore);
            w.Dispose();
            w.Dispose();
            Assert.Equal(1, _unwatches);
            Assert.True(w.IsDisposed);
            var r = w.Read();
            Assert.Equal(LocalJournalStatus.Off, r.Status);
            Assert.Contains("ended", r.Reason);
            Assert.Equal(0ul, w.Revision);
            // a watch its mod's unload ended natively reads the same
            var v = LocalJournal.Watch(Lore);
            _live.Clear();
            Assert.Contains("ended", v.Read().Reason);
            v.Dispose();
            return 0;
        });
    }

    [Fact]
    public void Bad_queries_throw_before_reaching_the_game()
    {
        Reset();
        With(Full, () =>
        {
            Assert.Throws<ArgumentException>(() => LocalJournal.Watch([]));
            Assert.Throws<ArgumentException>(() => LocalJournal.Watch([new KnowledgeQuery(0, KnowledgeQueryType.SimpleBool,
                KnowledgeCompare.Equals, 1)]));
            Assert.Throws<ArgumentException>(() => LocalJournal.Watch([new KnowledgeQuery(5, (KnowledgeQueryType)9,
                KnowledgeCompare.Equals, 1)]));
            Assert.Throws<ArgumentException>(() => LocalJournal.Watch([new KnowledgeQuery(5, KnowledgeQueryType.SimpleBool,
                (KnowledgeCompare)7, 1)]));
            Assert.Throws<ArgumentException>(() => LocalJournal.Watch(Lore, (KnowledgeMode)3));
            // a bad query past the former 4096 is still found before the game is asked
            Assert.Throws<ArgumentException>(() => LocalJournal.Watch(Enumerable.Repeat(KnowledgeQuery.IsSet(1),
                LocalJournal.MaxQueries + 1).Append(new KnowledgeQuery(0, KnowledgeQueryType.SimpleBool, KnowledgeCompare.Equals, 1))));
            Assert.Throws<ArgumentNullException>(() => LocalJournal.Watch(null!));
            Assert.Empty(_live);
            Assert.Equal(0u, _lastCount);
            return 0;
        });
    }

    [Fact]
    public void Refusals_have_their_own_exceptions()
    {
        Reset(watchRc: KnowledgeNative.BufferTooSmall);
        var e = With(Full, () => Record.Exception(() => LocalJournal.Watch(Lore)));
        Assert.Contains("64 watches", Assert.IsType<InvalidOperationException>(e).Message);
        Reset(watchRc: KnowledgeNative.Revoked);
        e = With(Full, () => Record.Exception(() => LocalJournal.Watch(Lore)));
        Assert.Contains("unloading", Assert.IsType<InvalidOperationException>(e).Message);
        Reset(watchRc: KnowledgeNative.Unavailable);
        e = With(Full, () => Record.Exception(() => LocalJournal.Watch(Lore)));
        Assert.IsType<KilnUnavailableException>(e);
        // an older kiln.knowledge (336 bytes, 0.2.0-dev.32.14): not available
        Reset();
        Assert.False(With(336, () => LocalJournal.Available));
        e = With(336, () => Record.Exception(() => LocalJournal.Watch(Lore)));
        Assert.Contains("0.2.0-dev.33.17", Assert.IsType<KilnUnavailableException>(e).Message);
    }

    [Fact]
    public void MaxQueries_keeps_its_value_and_no_longer_limits_a_watch()
    {
        Assert.Equal(4096, LocalJournal.MaxQueries);  // the former most a watch held; still the reads per client step
        Reset();
        With(Full, () =>
        {
            var many = Enumerable.Range(1, LocalJournal.MaxQueries + 1).Select(i => KnowledgeQuery.IsSet((uint)i)).ToArray();
            using var w = LocalJournal.Watch(many);
            Assert.Equal(LocalJournal.MaxQueries + 1, _queries.Length);
            Assert.Equal((uint)(LocalJournal.MaxQueries + 1), _queries[^1].Id);
            Assert.Equal(LocalJournal.MaxQueries + 1, w.Queries.Count);
            Assert.Equal($"Journal watch ({LocalJournal.MaxQueries + 1} queries)", w.DisplayName);
            _states[^1] = 2;
            var r = w.Read();
            Assert.Equal(LocalJournal.MaxQueries + 1, r.States.Count);
            Assert.Equal(LocalJournalState.Met, r[LocalJournal.MaxQueries]);
            Assert.Equal(1, r.MetCount);
            // past the former 65536 for all mods together, in one watch
            using var big = LocalJournal.Watch(Enumerable.Repeat(KnowledgeQuery.IsSet(1), 65537), displayName: "Big");
            Assert.Equal(65537u, _lastCount);
            Assert.Equal(65537, big.Read().States.Count);
            return 0;
        });
    }

    [Fact]
    public void A_mod_may_hold_more_than_64_watches()
    {
        Reset();
        With(Full, () =>
        {
            var watches = Enumerable.Range(0, 100).Select(i => LocalJournal.Watch(Lore, displayName: $"Watch {i}")).ToList();
            Assert.Equal(100, watches.Select(w => w.Revision).Count());
            Assert.All(watches, w => Assert.Equal(LocalJournalStatus.Ready, w.Status));
            Assert.Equal(100, _live.Count);
            foreach (var w in watches) w.Dispose();
            Assert.Equal(100, _unwatches);
            Assert.Empty(_live);
            return 0;
        });
    }

    [Fact]
    public void Refusals_of_an_older_kiln_knowledge_or_no_memory_still_explain_themselves()
    {
        // an older kiln.knowledge refused a 65th watch or a 65537th query in all
        Reset(watchRc: KnowledgeNative.BufferTooSmall);
        var e = With(Full, () => Record.Exception(() => LocalJournal.Watch(Lore)));
        var m = Assert.IsType<InvalidOperationException>(e).Message;
        Assert.Contains("older kiln.knowledge", m);
        Assert.Contains("64 watches", m);
        // and a watch past 4096 queries: the queries reach it, its refusal says why
        Reset(watchRc: KnowledgeNative.InvalidArgument);
        e = With(Full, () => Record.Exception(() => LocalJournal.Watch(Enumerable.Repeat(KnowledgeQuery.IsSet(1),
            LocalJournal.MaxQueries + 1))));
        m = Assert.IsType<ArgumentException>(e).Message;
        Assert.Equal((uint)LocalJournal.MaxQueries + 1, _lastCount);
        Assert.Contains("older kiln.knowledge", m);
        Assert.Contains("4096", m);
        // INTERNAL can also mean the native side could not register for mod unloads.
        Reset(watchRc: KnowledgeNative.Internal);
        e = With(Full, () => Record.Exception(() => LocalJournal.Watch(Lore)));
        m = Assert.IsType<InvalidOperationException>(e).Message;
        Assert.Contains("out of memory", m);
        Assert.Contains("mod unload", m);
        Assert.Empty(_live);
    }
}
