// SPDX-License-Identifier: MIT
// Gathering.OnReward offline, over a made-up kiln.gather table that runs its listeners as gather_core.h does: the layouts the
// managed records share with kiln_gather.h, what a handler sees, what it hands back, several handlers, one that throws, late
// calls, and a mod that goes. The game's places are native/services/items/tests/gather_runtime_test.cpp (the real gather.cpp
// over a made-up game), the rules of set() gather_core_test.cpp.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

// swaps the backend: never at the same time as another test that does
[Collection("items table")]
public sealed unsafe class GatheringTests : IDisposable
{
    private sealed class Backend : IKilnBackend
    {
        public bool Feature = true;
        public readonly List<(ulong Owner, LogLevel Level, string Text)> Logs = [];
        public string Version => "test";
        public bool IsTickThread => false;  // rewards are made on job threads
        public bool HasFeature(string name) => Feature && name == "items.gathering";
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { lock (Logs) Logs.Add((owner, level, text)); }
    }

    private sealed record Listener(ulong Handle, ulong Owner, int Priority, nint Fn, nint User);

    private static readonly List<Listener> Listeners = [];
    private static ulong _next;
    private static byte _available;
    private static string _reason = "";
    [ThreadStatic] private static List<GatherNative.Line>? _set;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Listen(ulong owner, int priority, delegate* unmanaged[Cdecl]<GatherNative.Reward*, void*, void> fn, void* user, ulong* handle)
    {
        lock (Listeners)
        {
            var at = Listeners.FindIndex(l => l.Priority < priority);
            Listeners.Insert(at < 0 ? Listeners.Count : at, new Listener(*handle = ++_next, owner, priority, (nint)fn, (nint)user));
        }
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unlisten(ulong handle)
    {
        lock (Listeners) return Listeners.RemoveAll(l => l.Handle == handle) > 0 ? ItemsNative.Ok : ItemsNative.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(GatherNative.Status* s)
    {
        s->Available = _available;
        var bytes = System.Text.Encoding.UTF8.GetBytes(_reason);
        for (var i = 0; i < bytes.Length && i < 127; i++) s->Reason[i] = bytes[i];
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(GatherNative.Reward* reward, GatherNative.Line* lines, uint count)
    {
        _set = [.. new ReadOnlySpan<GatherNative.Line>(lines, (int)count)];
        return ItemsNative.Ok;
    }

    private static readonly ItemId Wheat = new(0x11), Wood = new(0x22), Resin = new(0x33);
    private static readonly Guid Tree = new("3a1b2c4d-0000-4000-8000-000000000001"), Loose = new("3a1b2c4d-0000-4000-8000-000000000002"),
        Flame = new("3a1b2c4d-0000-4000-8000-000000000003");

    private readonly Backend _backend = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ModContext? _caller = HostAccess.Current;
    private readonly ModContext _a = HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1", ""), 11, "");
    private readonly ModContext _b = HostAccess.CreateContext(new ModInfo("mod-b", "mod-b", "1", ""), 22, "");
    private readonly Func<Guid, (ItemId, int, byte, byte)> _templateItem = Gathering.TemplateItem;
    private readonly GatherNative.Table* _table;

    public GatheringTests()
    {
        _table = (GatherNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(GatherNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(GatherNative.Table), Version = 1 };
        _table->Listen = &Listen;
        _table->Unlisten = &Unlisten;
        _table->GetStatus = &Status;
        Kiln.Backend.Current = _backend;
        GatherNative.T = _table;
        Gathering.TemplateItem = t => t == Loose ? (Wood, 3, (byte)0, (byte)0) : default;
        Listeners.Clear();
        (_available, _reason) = (1, "");
        HostAccess.Current = _a;
    }

    public void Dispose()
    {
        _a.Retire();
        _b.Retire();
        Gathering.TemplateItem = _templateItem;
        GatherNative.T = null;
        HostAccess.Current = _caller;
        Kiln.Backend.Current = _was;
        NativeMemory.Free(_table);
    }

    private static GatherNative.Line GameLine(ItemId item, uint amount, int origin) => new() { Item = item.Value, Amount = amount, Origin = origin };

    private static GatherNative.Line TemplateLine(Guid template, int origin)
    {
        var l = new GatherNative.Line { Origin = origin };
        template.TryWriteBytes(new Span<byte>(l.Template, 16));
        return l;
    }

    // One reward through every listener, as kiln.gather runs them: each sees the lines the one before left.
    private static List<GatherNative.Line> Run(GatherNative.Line[] game, GatherSource source = GatherSource.Plant, uint flags = 0, uint causer = 3,
        uint root = 0, Guid template = default)
    {
        List<GatherNative.Line> lines = [.. game];
        Listener[] all;
        lock (Listeners) all = Listeners.ToArray();
        fixed (GatherNative.Line* g = game)
            foreach (var l in all)
            {
                _set = null;
                var now = lines.ToArray();
                fixed (GatherNative.Line* p = now)
                {
                    var r = new GatherNative.Reward
                    {
                        Size = (uint)sizeof(GatherNative.Reward), Source = (uint)source, Id = 42, Causer = causer, Root = root, Entity = 5000,
                        Flags = flags, Lines = p, Count = (uint)now.Length, HasPosition = 1, Set = &Set, Game = g, GameCount = (uint)game.Length,
                    };
                    template.TryWriteBytes(new Span<byte>(r.Template, 16));
                    (r.Position[0], r.Position[1], r.Position[2]) = (1.5, 2.5, 3.5);
                    ((delegate* unmanaged[Cdecl]<GatherNative.Reward*, void*, void>)l.Fn)(&r, (void*)l.User);
                }
                // as set_lines does in gather_core.h: an untouched line is the game's own again, whatever else its record says
                if (_set is { } set) lines = set.ConvertAll(l => l.Change == GatherNative.ChangeKeep ? game[l.Origin] : l);
            }
        return lines;
    }

    private static (uint Item, uint Amount, int Origin, uint Change)[] Short(List<GatherNative.Line> lines) =>
        lines.Select(l => (l.Item, l.Amount, l.Origin, l.Change)).ToArray();

    [Fact]
    public void The_records_are_the_headers()
    {
        // kiln_gather.h: KilnGatherLine 40, KilnGatherReward 112, KilnGatherStatus 168, KilnGatherApi 32 bytes on x64
        Assert.Equal((40, 112, 168, 32), (sizeof(GatherNative.Line), sizeof(GatherNative.Reward), sizeof(GatherNative.Status), sizeof(GatherNative.Table)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GatherNative.Line>(nameof(GatherNative.Line.Item)));
        Assert.Equal(32, (int)Marshal.OffsetOf<GatherNative.Line>(nameof(GatherNative.Line.Level)));
        Assert.Equal(36, (int)Marshal.OffsetOf<GatherNative.Line>(nameof(GatherNative.Line.PickupLevel)));
        Assert.Equal(37, (int)Marshal.OffsetOf<GatherNative.Line>(nameof(GatherNative.Line.PickupRarity)));
        var reward = default(GatherNative.Reward);
        var r = (nint)(&reward);
        Assert.Equal((8, 16, 32, 48), ((int)((nint)(&reward.Id) - r), (int)((nint)(&reward.Causer) - r), (int)((nint)reward.Template - r),
            (int)((nint)reward.Position - r)));
        Assert.Equal((72, 80, 88, 96, 104), ((int)((nint)(&reward.Lines) - r), (int)((nint)(&reward.Count) - r), (int)((nint)(&reward.Set) - r),
            (int)((nint)(&reward.Game) - r), (int)((nint)(&reward.GameCount) - r)));
        var s = default(GatherNative.Status);
        Assert.Equal((16L, 40L), ((byte*)&s.Rewards - (byte*)&s, s.Reason - (byte*)&s));
        Assert.Equal((0, 1, 2, 3, 4, 5, 6), ((int)GatherSource.None, (int)GatherSource.Plant, (int)GatherSource.Node, (int)GatherSource.Terrain,
            (int)GatherSource.Breakable, (int)GatherSource.Regrowth, (int)GatherSource.Fishing));
    }

    [Fact]
    public void Twice_as_much_from_what_a_player_planted()
    {
        using var sub = Gathering.OnReward(reward =>
        {
            if (reward.Source != GatherSource.Plant || reward.Planted != true) return;
            foreach (var line in reward.Lines) line.Amount *= 2;
        });
        const uint known = GatherNative.PlantedKnown, planted = known | GatherNative.Planted;
        Assert.Equal([(Wheat.Value, 6u, 0, GatherNative.ChangeAmount)], Short(Run([GameLine(Wheat, 3, 0)], flags: planted)));
        Assert.Equal([(Wheat.Value, 3u, 0, GatherNative.ChangeKeep)], Short(Run([GameLine(Wheat, 3, 0)], flags: known)));  // wild
        Assert.Equal([(Wheat.Value, 3u, 0, GatherNative.ChangeKeep)], Short(Run([GameLine(Wheat, 3, 0)])));  // not known
    }

    [Fact]
    public void A_tree_gives_resin_besides_on_its_last_blow()
    {
        using var sub = Gathering.OnReward(reward =>
        {
            if (reward.Source == GatherSource.Node && reward.Template == Tree && reward.Last) reward.Add(Resin, 2);
        });
        var game = new[] { GameLine(Wood, 1, 0), GameLine(Wood, 1, 1) };
        Assert.Equal([(Wood.Value, 1u, 0, 0u), (Wood.Value, 1u, 1, 0u), (Resin.Value, 2u, -1, GatherNative.ChangeItem)],
            Short(Run(game, GatherSource.Node, GatherNative.Last, template: Tree)));
        Assert.Equal(2, Run(game, GatherSource.Node, 0, template: Tree).Count);
    }

    [Fact]
    public void Two_mods_compose_and_each_sees_the_games_own_amount()
    {
        List<(int, int)> seen = [];
        using var late = Gathering.OnReward(r => { seen.Add((r.Lines[0].Amount, r.Lines[0].GameAmount)); r.Lines[0].Amount *= 2; });
        HostAccess.Current = _b;
        using var early = Gathering.OnReward(r => { seen.Add((r.Lines[0].Amount, r.Lines[0].GameAmount)); r.Lines[0].Amount += 1; }, priority: 5);
        Assert.Equal([(22ul, 5), (11ul, 0)], Listeners.Select(l => (l.Owner, l.Priority)));
        Assert.Equal([(Wheat.Value, 8u, 0, GatherNative.ChangeAmount)], Short(Run([GameLine(Wheat, 3, 0)])));
        Assert.Equal([(3, 3), (4, 3)], seen);
    }

    [Fact]
    public void A_handler_that_throws_changes_nothing_and_is_named_once()
    {
        using var bad = Gathering.OnReward(r => { r.Lines[0].Amount = 900; r.Add(Resin, 5); throw new InvalidOperationException("boom"); }, 1);
        HostAccess.Current = _b;
        using var good = Gathering.OnReward(r => r.Lines[0].Amount += 1);
        for (var i = 0; i < 3; i++) Assert.Equal([(Wheat.Value, 4u, 0, GatherNative.ChangeAmount)], Short(Run([GameLine(Wheat, 3, 0)])));
        var log = Assert.Single(_backend.Logs, l => l.Text.Contains("boom"));
        Assert.Equal((11ul, LogLevel.Error), (log.Owner, log.Level));
    }

    [Fact]
    public void Nothing_another_item_and_back_to_the_games_own()
    {
        Action<GatherReward> what = _ => { };
        using var sub = Gathering.OnReward(r => what(r));
        GatherNative.Line[] game = [GameLine(Wheat, 3, 0), GameLine(Wood, 1, 1)];
        List<GatherNative.Line> With(Action<GatherReward> w) { what = w; return Run(game); }

        Assert.Empty(With(r => r.Clear()));
        Assert.Equal([(Wood.Value, 1u, 1, 0u)], Short(With(r => r.Lines[0].Amount = 0)));
        Assert.Equal([(Wood.Value, 1u, 1, 0u)], Short(With(r => r.Lines[0].Amount = -7)));
        Assert.Equal([(Wheat.Value, 3u, 0, 0u)], Short(With(r => Assert.True(r.Remove(r.Lines[1])))));
        Assert.Equal((Resin.Value, 3u, 0, GatherNative.ChangeItem), Short(With(r => r.Lines[0].Item = Resin))[0]);
        Assert.Equal((Wheat.Value, (uint)int.MaxValue, 0, GatherNative.ChangeAmount), Short(With(r => r.Lines[0].Amount = int.MaxValue))[0]);
        With(r => { r.Lines[0].Amount = 9; r.Lines[0].Amount = 3; });
        Assert.Null(_set);  // as it was: kiln.gather is not asked for anything

        // what another mod did is undone by naming the game's own again
        using var before = Gathering.OnReward(r => { r.Lines[0].Item = Resin; r.Lines[0].Amount = 50; }, 9);
        Assert.Equal((Wheat.Value, 3u, 0, GatherNative.ChangeKeep), Short(With(r =>
        {
            Assert.Equal((Resin, 50, Wheat, 3), (r.Lines[0].Item, r.Lines[0].Amount, r.Lines[0].GameItem, r.Lines[0].GameAmount));
            r.Lines[0].Item = r.Lines[0].GameItem;
            r.Lines[0].Amount = r.Lines[0].GameAmount;
        }))[0]);
        Assert.Throws<ArgumentException>(() => new GatherReward(1, GatherSource.Plant, default, default, default, 0, default, null).Add(ItemId.None, 1));
    }

    [Fact]
    public void A_line_the_game_names_by_a_template_shows_its_item_and_one_without_an_item_is_left_alone()
    {
        using var sub = Gathering.OnReward(r =>
        {
            Assert.Equal((Wood, 3), (r.Lines[0].Item, r.Lines[0].Amount));
            Assert.Equal((ItemId.None, 0, "Nothing"), (r.Lines[1].Item, r.Lines[1].Amount, r.Lines[1].DisplayName));
            foreach (var line in r.Lines) line.Amount *= 2;
        });
        var lines = Run([TemplateLine(Loose, 0), TemplateLine(Flame, 1)], GatherSource.Node);
        Assert.Equal([(Wood.Value, 6u, 0, GatherNative.ChangeAmount), (0u, 0u, 1, GatherNative.ChangeKeep)], Short(lines));
        var flame = lines[1];
        Assert.Equal(Flame, new Guid(new ReadOnlySpan<byte>(flame.Template, 16)));
    }

    [Fact]
    public void Setting_the_amount_of_a_line_that_is_no_item_does_not_take_it_away()
    {
        Action<GatherLine> what = _ => { };
        using var sub = Gathering.OnReward(r => { foreach (var line in r.Lines) what(line); });
        (uint, uint, int, uint)[] With(Action<GatherLine> w) { what = w; return Short(Run([TemplateLine(Loose, 0), TemplateLine(Flame, 1)], GatherSource.Node)); }

        Assert.Equal([(Wood.Value, 4u, 0, GatherNative.ChangeAmount), (0u, 0u, 1, GatherNative.ChangeKeep)], With(l => l.Amount += 1));  // one more of each
        Assert.Equal([(Wood.Value, 1u, 0, GatherNative.ChangeAmount), (0u, 0u, 1, GatherNative.ChangeKeep)], With(l => l.Amount = 1));
        Assert.Equal([(0u, 0u, 1, GatherNative.ChangeKeep)], With(l => l.Amount = -1));
        Assert.Equal([(Resin.Value, 2u, 0, GatherNative.ChangeItem), (Resin.Value, 2u, 1, GatherNative.ChangeItem)],
            With(l => (l.Item, l.Amount) = (Resin, 2)));  // an item in its place is still what the mod asked for

        // the game's own again after another mod put an item there
        using var before = Gathering.OnReward(r => (r.Lines[1].Item, r.Lines[1].Amount) = (Resin, 2), 9);
        Assert.Equal((0u, 0u, 1, GatherNative.ChangeKeep), With(l => { if (l.GameItem.IsNone) l.Item = l.GameItem; })[1]);
        Assert.Single(With(l => { if (l.GameItem.IsNone) l.Amount = 0; }));
    }

    [Fact]
    public void One_blow_with_many_drops_of_a_kind_reads_their_template_once()
    {
        var reads = 0;
        Gathering.TemplateItem = t => { reads++; return t == Loose ? (Wood, 3, (byte)0, (byte)0) : default; };
        using var sub = Gathering.OnReward(r => { foreach (var line in r.Lines) line.Amount *= 2; });
        var lines = Run([TemplateLine(Loose, 0), TemplateLine(Flame, 1), TemplateLine(Loose, 2), TemplateLine(Loose, 3)], GatherSource.Node);
        Assert.Equal([6u, 0u, 6u, 6u], lines.Select(l => l.Amount));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Who_did_it_what_it_was_and_where()
    {
        GatherReward? seen = null;
        using var sub = Gathering.OnReward(r => seen = r);
        Run([GameLine(Wood, 1, 0)], GatherSource.Node, GatherNative.Last, causer: 90000, root: 7, template: Tree);  // a bomb player 7 threw
        Assert.Equal((new EntityId(7), new EntityId(90000), new EntityId(5000), Tree, 42ul), (seen!.Player, seen.Causer, seen.Entity, seen.Template, seen.Id));
        Assert.Equal((true, false, (bool?)null, new WorldPosition(1.5, 2.5, 3.5)), (seen.Last, seen.ToBag, seen.Planted, seen.Position));
        Run([GameLine(Wood, 1, 0)], GatherSource.Terrain, GatherNative.ToBag, causer: 3);
        Assert.Equal((new EntityId(3), true, "Ground"), (seen.Player, seen.ToBag, seen.DisplayName));
        Run([GameLine(Wood, 1, 0)], GatherSource.Breakable, causer: 90000);  // a creature broke it
        Assert.Equal(EntityId.None, seen.Player);
        Assert.NotEmpty(seen.DisplayName);
        Assert.Contains("nobody", seen.ToString());
        Run([GameLine(Wood, 1, 0)], (GatherSource)77);  // a later Kiln's source
        Assert.Equal(GatherSource.None, seen.Source);
    }

    [Fact]
    public void Template_uses_the_game_pickup_fields_and_keeps_the_full_unsigned_amount()
    {
        Gathering.TemplateItem = _ => Gathering.ReadPickup(2, path => path switch
        {
            "components[2].data.itemId" => Wood.Value,
            "components[2].data.pickupAmount" => ushort.MaxValue,
            "components[2].data.level" => 19,
            "components[2].data.rarity" => 3,
            _ => throw new KeyNotFoundException(path)
        });
        using var sub = Gathering.OnReward(r => r.Lines[0].Amount *= 2);
        var result = Run([TemplateLine(Loose, 0)], GatherSource.Node);
        Assert.Equal([(Wood.Value, 131070u, 0, GatherNative.ChangeAmount)], Short(result));
        Assert.Equal((19, 3), ((int)result[0].PickupLevel, (int)result[0].PickupRarity));
    }

    [Fact]
    public void Unloading_and_retired_calls_are_inert_even_with_bad_arguments_or_an_offline_service()
    {
        _a.BeginUnload();
        _available = 0;
        Gathering.OnReward(_ => { }).Dispose();
        Gathering.OnReward(null!).Dispose();
        _a.Retire();
        Gathering.OnReward(null!).Dispose();
        Assert.Empty(Listeners);
    }

    [Fact]
    public void A_handler_can_end_itself_and_register_its_successor_for_the_next_reward()
    {
        IDisposable? self = null;
        self = Gathering.OnReward(r =>
        {
            self!.Dispose();
            Gathering.OnReward(next => next.Lines[0].Amount += 4);
            r.Lines[0].Amount++;
        });
        Assert.Equal(2u, Assert.Single(Run([GameLine(Wood, 1, 0)])).Amount);
        Assert.Equal(5u, Assert.Single(Run([GameLine(Wood, 1, 0)])).Amount);
        Assert.Single(Listeners);
    }

    [Fact]
    public void Unload_closes_admission_and_waits_for_a_handler_already_inside()
    {
        string? waiting = null;
        var calls = 0;
        Gathering.OnReward(r =>
        {
            ++calls;
            waiting = _a.BeginUnload();
            r.Lines[0].Amount++;
        });
        Assert.Equal(2u, Assert.Single(Run([GameLine(Wood, 1, 0)])).Amount);
        Assert.NotNull(waiting);
        Assert.Null(_a.UnloadWaitsFor());
        Assert.Equal(1u, Assert.Single(Run([GameLine(Wood, 1, 0)])).Amount);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Changing_it_after_the_handler_returned_does_nothing()
    {
        GatherReward? kept = null;
        using var sub = Gathering.OnReward(r => kept = r);
        Run([GameLine(Wood, 1, 0)]);
        kept!.Lines[0].Amount = 50;
        kept.Lines[0].Item = Resin;
        kept.Add(Resin, 5);
        kept.Add(ItemId.None, 5);
        kept.Clear();
        Assert.False(kept.Remove(kept.Lines[0]));
        Assert.Equal((Wood, 1), (Assert.Single(kept.Lines).Item, kept.Lines[0].Amount));
    }

    [Fact]
    public void Disposed_or_unloaded_it_hears_nothing_more()
    {
        var calls = 0;
        var sub = Gathering.OnReward(_ => calls++);
        var stale = Listeners[0];
        sub.Dispose();
        sub.Dispose();  // twice is once
        Assert.Empty(Listeners);
        Listeners.Add(stale);  // kiln.gather was already inside its call on another thread
        Run([GameLine(Wood, 1, 0)]);
        Assert.Equal(0, calls);
        Listeners.Clear();

        Gathering.OnReward(_ => calls++);
        HostAccess.Current = _b;
        Gathering.OnReward(_ => { });
        _a.Retire();
        Assert.Equal(22ul, Assert.Single(Listeners).Owner);
        HostAccess.Current = _a;
        Gathering.OnReward(_ => calls++).Dispose();  // a mod that is gone: nothing is subscribed, nothing thrown
        Assert.Equal(22ul, Assert.Single(Listeners).Owner);
    }

    [Fact]
    public void Off_it_says_why()
    {
        Assert.True(Gathering.Available);
        (_available, _reason) = (0, "the game's code moved");
        Assert.False(Gathering.Available);
        Assert.Contains("the game's code moved", Assert.Throws<KilnUnavailableException>(() => Gathering.OnReward(_ => { })).Message);
        _available = 1;
        _backend.Feature = false;
        Assert.False(Gathering.Available);
        _backend.Feature = true;
        GatherNative.T = null;  // an older kiln-items.dll
        Assert.Throws<KilnUnavailableException>(() => Gathering.OnReward(_ => { }));
        Assert.Throws<ArgumentNullException>(() => Gathering.OnReward(null!));
        Assert.Empty(Listeners);
    }

    [Fact]
    public void Twenty_trees_at_once_keep_their_rewards_apart()
    {
        var total = 0;
        using var sub = Gathering.OnReward(r => { r.Lines[0].Amount += (int)r.Causer.Value; Interlocked.Increment(ref total); });
        Parallel.For(0, 2000, i =>
        {
            var causer = (uint)(i % 20 + 1);
            Assert.Equal([(Wood.Value, 10 + causer, 0, GatherNative.ChangeAmount)], Short(Run([GameLine(Wood, 10, 0)], causer: causer)));
        });
        Assert.Equal(2000, total);
    }
}
