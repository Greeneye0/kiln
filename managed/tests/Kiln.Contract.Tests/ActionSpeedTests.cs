// SPDX-License-Identifier: MIT
// Kiln.ActionSpeed (kiln.combat.speed, mod API 0.2.28): the kinds' numbers, per-mod values and their product, clamping,
// authority, unload, the wire.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class ActionKindTests
{
    [Fact]
    public void The_kinds_keep_the_native_and_wire_numbers()
    {
        // kiln_action_speed.h KILN_ACTION_MELEE/BOW/TOOL and the kiln:speed wire carry these numbers; append only.
        Assert.Equal(0, (int)ActionKind.Melee);
        Assert.Equal(1, (int)ActionKind.Bow);
        Assert.Equal(2, (int)ActionKind.Tool);
        Assert.Equal(3, (int)ActionKind.Staff);  // since 0.2.0-dev.32.37 (KILN_ACTION_STAFF)
        Assert.Equal(4, (int)ActionKind.Wand);   // KILN_ACTION_WAND
        Assert.Equal(["Melee", "Bow", "Tool", "Staff", "Wand"], Enum.GetNames<ActionKind>());
        // the native table's fixed three (KILN_ACTION_KINDS sizes shipped structs) and every kind (set_rates_n)
        Assert.Equal(3, SpeedNative.Kinds);
        Assert.Equal(Enum.GetValues<ActionKind>().Length, SpeedNative.AllKinds);
        Assert.Equal(SpeedNative.AllKinds, ActionSpeedState.Kinds);
    }

    [Fact]
    public unsafe void The_native_mirror_matches_kiln_action_speed_h()
    {
        // KilnActionSpeedStatus: 328 bytes up to detail (KILN_ACTION_SPEED_STATUS_V1_SIZE), 344 with the 32.37 fields
        Assert.Equal(344, sizeof(SpeedNative.Status));
        Assert.Equal(328, (int)Marshal.OffsetOf<SpeedNative.Status>(nameof(SpeedNative.Status.KindsKnown)));
        Assert.Equal(16, sizeof(SpeedNative.Rate));  // three rates: shipped
        // set_rates_n is the ninth member after the header, then set_item_rates and registry_item_rates
        Assert.Equal(sizeof(ServiceHeader) + 11 * sizeof(nint), sizeof(SpeedNative.Table));
        var tb = default(SpeedNative.Table);
        Assert.Equal(sizeof(ServiceHeader) + 8 * sizeof(nint), (int)((byte*)&tb.SetRatesN - (byte*)&tb));
        Assert.Equal(sizeof(ServiceHeader) + 9 * sizeof(nint), (int)((byte*)&tb.SetItemRates - (byte*)&tb));
    }
}

/// <summary>Kiln.ActionSpeed's state on a fake kiln.combat.speed table: each mod's values and their product, the range,
/// players only, authority, a mod's unload, a player's departure, Changed, and the kiln:speed payload.</summary>
[Collection("action speed")]
public sealed unsafe class ActionSpeedStateTests : FakeTableTest
{
    private static readonly List<(float[] Defaults, (uint Entity, float[] Rates)[] Players)> Pushed = [];
    // set_rates_n's calls: every kind (Pushed gets their first three too, as set_rates' would)
    private static readonly List<(uint Kinds, float[] Defaults, (uint Entity, float[] Rates)[] Players)> PushedN = [];
    private static uint _parts = SpeedNative.Sequence | SpeedNative.Graph | SpeedNative.Bow | SpeedNative.Wraps;
    private static string _detail = "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetRates(float* defaults, SpeedNative.Rate* players, uint count)
    {
        var d = new[] { defaults[0], defaults[1], defaults[2] };
        var p = new (uint, float[])[count];
        for (var i = 0; i < count; i++) p[i] = (players[i].Entity, [players[i].Rates[0], players[i].Rates[1], players[i].Rates[2]]);
        Pushed.Add((d, p));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetRatesN(uint kinds, float* defaults, uint* entities, float* rates, uint count)
    {
        var d = new float[kinds];
        for (var k = 0; k < kinds; k++) d[k] = defaults[k];
        var p = new (uint, float[])[count];
        for (var i = 0; i < count; i++)
        {
            var r = new float[kinds];
            for (var k = 0; k < kinds; k++) r[k] = rates[i * kinds + k];
            p[i] = (entities[i], r);
        }
        PushedN.Add((kinds, d, p));
        Pushed.Add((d[..3], p.Select(x => (x.Item1, x.Item2[..3])).ToArray()));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(SpeedNative.Status* s)
    {
        s->Parts = _parts;
        var text = System.Text.Encoding.UTF8.GetBytes(_detail);
        for (var i = 0; i < text.Length && i < 255; i++) s->Detail[i] = text[i];
        return 0;
    }

    private static readonly List<(uint Item, byte Kind)> SetItems = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetItemKinds(SpeedNative.ItemKind* items, uint count)
    {
        for (var i = 0; i < count; i++) SetItems.Add((items[i].Item, items[i].Kind));
        return 0;
    }

    private readonly ModContext _other;
    private readonly SpeedNative.Table* _table;
    private bool _joined, _hosting;

    public ActionSpeedStateTests()
    {
        Pushed.Clear();
        PushedN.Clear();
        _parts = SpeedNative.Sequence | SpeedNative.Graph | SpeedNative.Bow | SpeedNative.Sampling | SpeedNative.Wraps;
        _detail = "";
        var t = Alloc<SpeedNative.Table>();
        _table = t;
        t->Header = new ServiceHeader { Size = (uint)sizeof(SpeedNative.Table), Version = 1 };
        t->SetRates = &FakeSetRates;
        t->SetRatesN = &FakeSetRatesN;
        t->GetStatus = &FakeStatus;
        t->SetItemKinds = &FakeSetItemKinds;
        SetItems.Clear();
        Serve("kiln.combat.speed", t, typeof(SpeedNative), "_t");
        ActionSpeedState.Reset();
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsJoinedClient), (Func<bool>)(() => _joined));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsHosting), (Func<bool>)(() => _hosting));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.Roster), (Func<IEnumerable<uint>>)(() => [1, 2]));
        _other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", "."), 78, ".");
    }

    public override void Dispose()
    {
        ActionSpeedState.Reset();
        base.Dispose();
    }

    private void As(ModContext mod) => HostAccess.Current = mod;
    private static readonly EntityId P1 = new(1), P2 = new(2);

    [Fact]
    public void Nothing_set_is_the_game_s_timing_everywhere()
    {
        foreach (var k in Enum.GetValues<ActionKind>())
            Assert.Equal(1.0, ActionSpeed.Get(P1, k));
        Assert.Empty(Pushed);  // nothing pushed, nothing hooked
    }

    [Fact]
    public void A_mod_s_default_applies_to_every_player_and_its_own_value_overrides_it()
    {
        Assert.Equal(1.0, ActionSpeed.GetDefault(ActionKind.Melee));
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        Assert.Equal(2.0, ActionSpeed.GetDefault(ActionKind.Melee));  // the default reads back (33.23)
        Assert.Equal(1.0, ActionSpeed.GetDefault(ActionKind.Bow));
        Assert.Equal(1.0, ActionSpeed.GetDefault((ActionKind)7));
        Assert.Equal(2.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Equal(2.0, ActionSpeed.Get(new EntityId(900), ActionKind.Melee));  // a later join too
        Assert.Equal(1.0, ActionSpeed.Get(P1, ActionKind.Bow));
        ActionSpeed.Set(P1, ActionKind.Melee, 3.0);
        Assert.Equal(3.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Equal(2.0, ActionSpeed.GetDefault(ActionKind.Melee));  // a player's own value is not the default
        Assert.Equal(2.0, ActionSpeed.Get(P2, ActionKind.Melee));
        ActionSpeed.Clear(P1, ActionKind.Melee);
        Assert.Equal(2.0, ActionSpeed.Get(P1, ActionKind.Melee));  // the mod's default again
        ActionSpeed.ClearDefault(ActionKind.Melee);
        Assert.Equal(1.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Equal(1.0, ActionSpeed.GetDefault(ActionKind.Melee));
        // the native table got each effective view, and the last one is the identity again
        var last = Pushed[^1];
        Assert.Equal([1f, 1f, 1f], last.Defaults);
        Assert.Empty(last.Players);
    }

    [Fact]
    public void Mods_multiply_each_keeping_its_own_values_and_the_product_is_clamped()
    {
        As(Mod);
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        ActionSpeed.Set(P1, ActionKind.Melee, 4.0);
        As(_other);
        ActionSpeed.SetDefault(ActionKind.Melee, 3.0);
        ActionSpeed.SetDefault(ActionKind.Tool, 0.5);
        Assert.Equal(6.0, ActionSpeed.Get(P2, ActionKind.Melee));     // 2 x 3
        Assert.Equal(10.0, ActionSpeed.Get(P1, ActionKind.Melee));    // 4 (writer's own for P1) x 3 = 12, clamped
        Assert.Equal(0.5, ActionSpeed.Get(P1, ActionKind.Tool));
        ActionSpeed.SetDefault(ActionKind.Tool, 0.5);
        As(Mod);
        ActionSpeed.SetDefault(ActionKind.Tool, 0.5);
        Assert.Equal(0.5, ActionSpeed.Get(P2, ActionKind.Tool));      // 0.25, clamped to Min
        // the other mod's Clear touches only its own values
        As(_other);
        ActionSpeed.Clear(P1);
        Assert.Equal(10.0, ActionSpeed.Get(P1, ActionKind.Melee));
        var last = Pushed[^1];
        Assert.Equal([6f, 1f, 0.5f], last.Defaults);
        var p1 = Assert.Single(last.Players);
        Assert.Equal(1u, p1.Entity);
        Assert.Equal([10f, 1f, 0.5f], p1.Rates);
    }

    [Theory]
    [InlineData(0.49)]
    [InlineData(10.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(0.0)]
    public void A_multiplier_outside_the_range_throws_and_changes_nothing(double bad)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ActionSpeed.SetDefault(ActionKind.Melee, bad));
        Assert.Throws<ArgumentOutOfRangeException>(() => ActionSpeed.Set(P1, ActionKind.Bow, bad));
        Assert.Equal(1.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Empty(Pushed);
        ActionSpeed.SetDefault(ActionKind.Melee, ActionSpeed.Min);
        ActionSpeed.SetDefault(ActionKind.Bow, ActionSpeed.Max);
        Assert.Equal((0.5, 10.0), (ActionSpeed.Get(P1, ActionKind.Melee), ActionSpeed.Get(P1, ActionKind.Bow)));
    }

    [Fact]
    public void Players_only()
    {
        var npc = Assert.Throws<ArgumentException>(() => ActionSpeed.Set(new EntityId(5000), ActionKind.Melee, 2.0));
        Assert.Contains("not a player", npc.Message);
        Assert.Throws<ArgumentException>(() => ActionSpeed.Set(EntityId.None, ActionKind.Melee, 2.0));
        Assert.Equal(1.0, ActionSpeed.Get(new EntityId(5000), ActionKind.Melee));
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        Assert.Equal(1.0, ActionSpeed.Get(new EntityId(5000), ActionKind.Melee));  // a default is for players too
        Assert.Throws<ArgumentOutOfRangeException>(() => ActionSpeed.SetDefault((ActionKind)7, 2.0));
    }

    [Fact]
    public void A_joined_client_cannot_write_and_reads_the_server_s_values()
    {
        _joined = true;
        foreach (var call in new Action[]
                 {
                     () => ActionSpeed.SetDefault(ActionKind.Melee, 2.0), () => ActionSpeed.ClearDefault(ActionKind.Melee),
                     () => ActionSpeed.Set(P1, ActionKind.Melee, 2.0), () => ActionSpeed.Clear(P1, ActionKind.Melee),
                     () => ActionSpeed.Clear(P1),
                 })
            Assert.Contains("joined client", Assert.Throws<InvalidOperationException>(call).Message);
        // the server's rates arrive over kiln:speed: Get reads them and the native table applies them here
        var seen = new List<ActionSpeedChanged>();
        ActionSpeed.Changed += seen.Add;
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [2f, 1f, 1f], [(1u, [5f, 1.5f, 1f])]));
        Assert.Equal(5.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Equal(1.5, ActionSpeed.Get(P1, ActionKind.Bow));
        Assert.Equal(2.0, ActionSpeed.Get(P2, ActionKind.Melee));
        Assert.Equal([2f, 1f, 1f], Pushed[^1].Defaults);
        Assert.Equal(1u, Pushed[^1].Players.Single().Entity);
        Assert.Equal([new(P1, ActionKind.Melee, 5.0), new(P1, ActionKind.Bow, 1.5), new(P2, ActionKind.Melee, 2.0)], seen);
        ActionSpeed.Changed -= seen.Add;
    }

    [Fact]
    public void What_the_server_sends_while_the_client_is_still_loading_applies_once_it_is_in_game()
    {
        // the server sends its rates and items when the Kiln handshake is done, and a joining client does that on its
        // loading screen (ClientState.Menu, not Remote yet); until 0.2.0-dev.31.32 both were dropped as "a host's own
        // copy", and the server never sent them again (p0nx77: speeds not taking effect for a joined player)
        _joined = false;
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [3f, 2f, 1f], [(1u, [4f, 2f, 1f])]));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ItemsMsg([(42u, (byte)0), (77u, (byte)2)]));
        Assert.Equal([(42u, (byte)0), (77u, (byte)2)], SetItems);  // native keeps it (it ignores it where a catalog is)
        Assert.Equal(1.0, ActionSpeed.Get(P2, ActionKind.Melee));  // not in game yet: nothing applies here
        _joined = true;
        ActionSpeedState.CheckSide();                              // Kiln's service tick, once the client is in game
        Assert.Equal(3.0, ActionSpeed.Get(P2, ActionKind.Melee));
        Assert.Equal(4.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Equal([3f, 2f, 1f], Pushed[^1].Defaults);
        Assert.Equal(1u, Pushed[^1].Players.Single().Entity);
    }

    [Fact]
    public void A_client_logs_the_server_s_rates_when_they_change_not_on_every_message()
    {
        // the server sends the whole view on every change a mod makes (a mod that sets its values each tick sends one
        // a tick), and once or twice per join; kiln.log gets a line when what arrived differs from the last
        Swap(typeof(ActionSpeedRelay), "_lastRates", null);
        _joined = true;
        for (var i = 0; i < 5; i++) ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [2.5f, 1f, 1f], []));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [3.5f, 1f, 1f], []));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [3.5f, 1f, 1f], []));
        var lines = Backend.Lines.Where(l => l.Contains("action speed: the server sent the rates")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains($"melee {2.5:0.##},", lines[0]);  // the culture the line is written in (invariant in the game)
        Assert.Contains($"melee {3.5:0.##},", lines[1]);
        Assert.Equal(3.5, ActionSpeedState.Current.Defaults[0]);  // every message is still applied (the view is the last)
    }

    [Fact]
    public void A_host_drops_its_own_copies()
    {
        _hosting = true;
        ActionSpeed.SetDefault(ActionKind.Bow, 1.5);
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [5f, 5f, 5f], []));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ItemsMsg([(42u, (byte)0)]));
        ActionSpeedState.CheckSide();
        Assert.Equal(1.5, ActionSpeed.Get(P1, ActionKind.Bow));
        Assert.Equal(1.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Empty(SetItems);
    }

    [Fact]
    public void The_server_serves_each_kiln_client_again_once_it_has_a_player()
    {
        var served = new Dictionary<uint, uint>();
        // peer 1 shares kiln:speed but is still loading (no player yet); peer 2 lacks the channel (vanilla, or an old Kiln)
        Assert.Empty(ActionSpeedRelay.Due([(1u, 0u, true), (2u, 9u, false)], served));
        // in game: served once
        Assert.Equal([1u], ActionSpeedRelay.Due([(1u, 5u, true), (2u, 9u, false)], served));
        Assert.Empty(ActionSpeedRelay.Due([(1u, 5u, true), (2u, 9u, false)], served));
        // a client whose channel came later (announced again after its handshake) is served then
        Assert.Equal([2u], ActionSpeedRelay.Due([(1u, 5u, true), (2u, 9u, true)], served));
        // a peer that left is forgotten; the same peer id with another player is a new join
        Assert.Empty(ActionSpeedRelay.Due([(2u, 9u, true)], served));
        Assert.Equal([1u], ActionSpeedRelay.Due([(1u, 6u, true), (2u, 9u, true)], served));
    }

    [Fact]
    public void A_mod_s_unload_takes_its_values_and_handlers_and_keeps_the_others()
    {
        As(Mod);
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        var writerSaw = 0;
        ActionSpeed.Changed += _ => writerSaw++;
        As(_other);
        ActionSpeed.SetDefault(ActionKind.Melee, 3.0);
        ActionSpeed.Set(P2, ActionKind.Bow, 4.0);
        var seen = new List<ActionSpeedChanged>();
        ActionSpeed.Changed += seen.Add;
        writerSaw = 0;
        HostAccess.Current = null;
        _other.Retire();
        Assert.Equal(2.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Equal(1.0, ActionSpeed.Get(P2, ActionKind.Bow));
        Assert.Empty(seen);           // the unloaded mod's handler went with it
        Assert.Equal(3, writerSaw);   // P1 melee 6 -> 2, P2 melee 6 -> 2, P2 bow 4 -> 1
        Assert.Equal([2f, 1f, 1f], Pushed[^1].Defaults);
        Assert.Empty(Pushed[^1].Players);
        Mod.Retire();
        Assert.Equal(1.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Equal([1f, 1f, 1f], Pushed[^1].Defaults);
    }

    private static (double, double, double, double) Speeds() =>
        (ActionSpeed.GetDefault(ActionKind.Melee), ActionSpeed.Get(P1, ActionKind.Bow), ActionSpeed.GetItem(new ItemId(123)),
            ActionSpeed.GetCategoryDefault(new WeaponCategory("GreatSword")));

    [Fact]
    public void A_mod_that_unloaded_sets_and_clears_no_action_speed_and_adds_no_Changed_handler()
    {
        ActionSpeed.SetDefault(ActionKind.Melee, 1.5);  // a live mod's value: a late clear leaves it
        var old = HostAccess.CreateContext(new ModInfo("late-speed", "late-speed", "1.0.0", "."), 0x9200, ".");
        HostAccess.Current = null;
        var seen = 0;
        void OnChanged(ActionSpeedChanged _) => seen++;
        LateCalls.LateCall(old, () =>
        {
            ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
            ActionSpeed.ClearDefault(ActionKind.Melee);
            ActionSpeed.Set(P1, ActionKind.Bow, 2.0);
            ActionSpeed.Clear(P1, ActionKind.Bow);
            ActionSpeed.Clear(P1);
            ActionSpeed.SetCategoryDefault(new WeaponCategory("GreatSword"), 2.0);
            ActionSpeed.SetCategory(P1, new WeaponCategory("GreatSword"), 2.0);
            ActionSpeed.ClearCategoryDefault(new WeaponCategory("GreatSword"));
            ActionSpeed.ClearCategory(P1, new WeaponCategory("GreatSword"));
            ActionSpeed.SetItem(new ItemId(123), 2.0);
            ActionSpeed.ClearItem(new ItemId(123));
            ActionSpeed.Changed += OnChanged;
        }, Speeds);
        Assert.Equal((1.5, 1.0, 1.0, 1.0), Speeds());
        Backend.AssertRetiredSaid(old, "ActionSpeed.SetDefault", "ActionSpeed.Set", "ActionSpeed.SetCategoryDefault",
            "ActionSpeed.SetCategory", "ActionSpeed.SetItem", "ActionSpeed.Clear");
        // Clear(entity) shares its line with Clear(entity, kind), so it says it on a mod of its own
        var other = HostAccess.CreateContext(new ModInfo("late-clear", "late-clear", "1.0.0", "."), 0x9202, ".");
        LateCalls.LateCall(other, () => ActionSpeed.Clear(P1), LateCallShapes.OnTick);
        Backend.AssertRetiredSaid(other, "ActionSpeed.Clear");
        ActionSpeed.SetDefault(ActionKind.Tool, 2.0);
        Assert.Equal(0, seen);
    }

    [Fact]
    public void Speeds_a_live_mod_sets_with_no_mod_on_the_thread_go_when_it_unloads()
    {
        var mod = HostAccess.CreateContext(new ModInfo("own-speed", "own-speed", "1.0.0", "."), 0x9201, ".");
        HostAccess.Current = null;
        var context = new System.Runtime.Loader.AssemblyLoadContext("own speed code", isCollectible: true);
        var copy = context.LoadFromAssemblyPath(typeof(OwnSpeeds).Assembly.Location);
        ModContext.Remember(copy, mod);
        copy.GetType(typeof(OwnSpeeds).FullName!, throwOnError: true)!.GetMethod(nameof(OwnSpeeds.Set))!.Invoke(null, null);
        Assert.Equal(2.0, ActionSpeed.Get(P1, ActionKind.Melee));
        mod.Retire();
        Assert.Equal(1.0, ActionSpeed.Get(P1, ActionKind.Melee));
    }

    [Fact]
    public void A_player_who_leaves_is_forgotten_after_the_first_setting_mod_unloaded()
    {
        As(_other);  // the first to set a speed: Kiln's watch of leaving players starts here
        ActionSpeed.SetDefault(ActionKind.Bow, 1.25);
        As(Mod);
        ActionSpeed.Set(P2, ActionKind.Tool, 3.0);
        _other.Retire();
        Events.Post(new PlayerLeftEvent(new PlayerEvent(1, false, 1, new Player { Entity = P2, State = PlayerState.InGame, Handle = 64 })));
        Assert.Equal(1.0, ActionSpeed.Get(P2, ActionKind.Tool));
    }

    [Fact]
    public void A_player_who_leaves_loses_every_mod_s_values_for_that_id()
    {
        ActionSpeed.Set(P2, ActionKind.Tool, 3.0);
        As(_other);
        ActionSpeed.Set(P2, ActionKind.Tool, 2.0);
        Assert.Equal(6.0, ActionSpeed.Get(P2, ActionKind.Tool));
        ActionSpeedState.Departed(2);
        Assert.Equal(1.0, ActionSpeed.Get(P2, ActionKind.Tool));  // a later player with id 2 starts fresh
        Assert.Empty(Pushed[^1].Players);
    }

    [Fact]
    public void Changed_fires_once_per_effective_change_and_not_for_a_repeat()
    {
        var seen = new List<ActionSpeedChanged>();
        ActionSpeed.Changed += seen.Add;
        ActionSpeed.SetDefault(ActionKind.Bow, 1.5);
        ActionSpeed.SetDefault(ActionKind.Bow, 1.5);  // the same again
        Assert.Equal([new(P1, ActionKind.Bow, 1.5), new(P2, ActionKind.Bow, 1.5)], seen);
        seen.Clear();
        ActionSpeed.Set(P1, ActionKind.Bow, 1.5);    // the effective value stays
        Assert.Empty(seen);
        ActionSpeed.Changed -= seen.Add;
        ActionSpeed.SetDefault(ActionKind.Bow, 2.0);
        Assert.Empty(seen);
    }

    [Fact]
    public void Status_names_each_part_and_melee_sampling_follows_the_native_part()
    {
        var s = ActionSpeed.Status;
        Assert.True(s.Sequence && s.Graph && s.BowTiming && s.MeleeSampling);
        Assert.True(ActionSpeed.Available);
        // the server admin's kill switch (kiln/config/combat.json): the native part is gone and the detail says why
        _parts = SpeedNative.Sequence | SpeedNative.Graph | SpeedNative.Bow | SpeedNative.Wraps;
        _detail = "melee sampling: off by kiln/config/combat.json (meleeSampling: false); ";
        s = ActionSpeed.Status;
        Assert.False(s.MeleeSampling);
        Assert.True(ActionSpeed.Available);  // speed itself keeps working
        Assert.Contains("meleeSampling: false", s.Reason);
        _parts = SpeedNative.Sequence | SpeedNative.Graph | SpeedNative.Bow | SpeedNative.Sampling;  // no kiln.world wraps
        Assert.False(ActionSpeed.Status.MeleeSampling);
        _detail = "";
        _parts = SpeedNative.Bow | SpeedNative.Wraps;  // the sequence sites did not resolve
        Assert.False(ActionSpeed.Available);
        Assert.False(ActionSpeed.Status.Sequence);
        Assert.False(ActionSpeed.Status.MeleeSampling);
        _parts = SpeedNative.Sequence | SpeedNative.Graph | SpeedNative.Bow;  // no kiln.world wraps: the runs cannot be told apart
        Assert.False(ActionSpeed.Available);
        Assert.False(ActionSpeed.Status.BowTiming);
    }

    [Fact]
    public void Status_says_when_no_item_is_classified_yet()
    {
        // every part resolved, but no item list: kiln.items' catalog is read when a world loads, a joined client gets the
        // server's; until then nothing is classified and nothing scales, and the reason says so
        Assert.Contains("no items are classified yet", ActionSpeed.Status.Reason ?? "");
        Assert.True(ActionSpeed.Available);  // the sites work; the routes wait for the list
        _parts |= SpeedNative.Items;
        Assert.DoesNotContain("no items are classified", ActionSpeed.Status.Reason ?? "");
    }

    [Fact]
    public void The_payload_carries_the_whole_view_byte_for_byte()
    {
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        ActionSpeed.Set(P2, ActionKind.Bow, 1.25);
        var m = ActionSpeedRelay.ToMsg(ActionSpeedState.Compute());
        var w = new NetWriter();
        ActionSpeedRelay.EncodeRates(w, m);
        var bytes = w.WrittenSpan.ToArray();
        // version, 3 defaults, count, then entity + 3 rates per player
        Assert.Equal(1 + 12 + 2 + (4 + 12), bytes.Length);
        Assert.Equal(1, bytes[0]);
        Assert.Equal(2f, BitConverter.ToSingle(bytes, 1));
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 13));
        Assert.Equal(2u, BitConverter.ToUInt32(bytes, 15));
        Assert.Equal([2f, 1.25f, 1f], [BitConverter.ToSingle(bytes, 19), BitConverter.ToSingle(bytes, 23), BitConverter.ToSingle(bytes, 27)]);
        var r = new NetReader(bytes);
        var back = ActionSpeedRelay.FromMsg(ActionSpeedRelay.DecodeRates(ref r));
        Assert.Equal(2.0, back.Rate(2, 0));
        Assert.Equal(1.25, back.Rate(2, 1));
        Assert.Equal(2.0, back.Rate(9, 0));
    }

    // ---- staffs and wands (since 0.2.0-dev.32.37) ----

    [Fact]
    public void Staff_and_wand_are_kinds_of_their_own_set_per_player_and_pushed_with_every_kind()
    {
        // a mod's "haste" attribute: one line per kind
        As(Mod);
        ActionSpeed.Set(P1, ActionKind.Staff, 1 + 0.25);
        ActionSpeed.SetDefault(ActionKind.Wand, 2.0);
        Assert.Equal(1.25, ActionSpeed.Get(P1, ActionKind.Staff));
        Assert.Equal(1.0, ActionSpeed.Get(P2, ActionKind.Staff));
        Assert.Equal(2.0, ActionSpeed.Get(P2, ActionKind.Wand));
        Assert.Equal(1.0, ActionSpeed.Get(P1, ActionKind.Bow));  // never the bow's
        var last = PushedN[^1];
        Assert.Equal(5u, last.Kinds);
        Assert.Equal([1f, 1f, 1f, 1f, 2f], last.Defaults);
        Assert.Equal(1u, last.Players.Single().Entity);
        Assert.Equal([1f, 1f, 1f, 1.25f, 2f], last.Players.Single().Rates);
        // across mods they multiply and clamp like the others
        As(_other);
        ActionSpeed.Set(P1, ActionKind.Staff, 10.0);
        Assert.Equal(ActionSpeed.Max, ActionSpeed.Get(P1, ActionKind.Staff));
        ActionSpeedState.Retire(_other);
        Assert.Equal(1.25, ActionSpeed.Get(P1, ActionKind.Staff));
        As(Mod);
        ActionSpeed.Clear(P1, ActionKind.Staff);
        ActionSpeed.ClearDefault(ActionKind.Wand);
        Assert.Equal([1f, 1f, 1f, 1f, 1f], PushedN[^1].Defaults);
        Assert.Empty(PushedN[^1].Players);
    }

    [Fact]
    public void An_older_kiln_combat_dll_gets_the_first_three_kinds_and_the_status_says_why()
    {
        Assert.True(SpeedNative.T == _table);  // looked up while whole (Services.Get wants the full table)
        _table->SetRatesN = null;
        _table->Header.Size = (uint)(sizeof(ServiceHeader) + 8 * sizeof(nint));  // a table up to combo_speed: no set_rates_n
        Assert.False(SpeedNative.HasRatesN(_table));
        Assert.True(SpeedNative.HasCombo(_table) && SpeedNative.HasClasses(_table));
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        ActionSpeed.SetDefault(ActionKind.Staff, 3.0);
        Assert.Empty(PushedN);
        Assert.Equal([2f, 1f, 1f], Pushed[^1].Defaults);
        Assert.Equal(3.0, ActionSpeed.Get(P1, ActionKind.Staff));  // kept: what the mod asked for
        var s = ActionSpeed.Status;
        Assert.True(s.BowTiming);
        Assert.False(s.CastTiming);
        Assert.Contains("no staff and wand speeds (update Kiln)", s.Reason);
    }

    [Fact]
    public void Cast_timing_follows_the_native_part()
    {
        Assert.False(ActionSpeed.Status.CastTiming);  // the build's reflection did not name Staff and Wand
        Assert.Contains("WeaponType Staff and Wand", ActionSpeed.Status.Reason);
        _parts |= SpeedNative.Cast;
        Assert.True(ActionSpeed.Status.CastTiming);
        Assert.DoesNotContain("Staff and Wand", ActionSpeed.Status.Reason ?? "");
        _parts &= ~SpeedNative.Wraps;  // no kiln.world wraps: nothing can be told apart
        Assert.False(ActionSpeed.Status.CastTiming);
    }

    [Fact]
    public void Kind_rates_carry_staff_and_wand_and_rates_keep_their_v1_bytes()
    {
        ActionSpeed.SetDefault(ActionKind.Staff, 1.5);
        ActionSpeed.Set(P2, ActionKind.Wand, 4.0);
        var view = ActionSpeedState.Compute();
        // Rates: still version, 3 defaults, count, entity + 3 rates (an older Kiln client reads it as before)
        var rw = new NetWriter();
        ActionSpeedRelay.EncodeRates(rw, ActionSpeedRelay.ToMsg(view));
        Assert.Equal(1 + 12 + 2 + (4 + 12), rw.WrittenSpan.Length);
        // KindRates: version, first kind 3, count 2, defaults, count, entity + 2 rates
        var m = ActionSpeedRelay.ToKindMsg(view);
        var w = new NetWriter();
        ActionSpeedRelay.EncodeKindRates(w, m);
        var bytes = w.WrittenSpan.ToArray();
        Assert.Equal(3 + 8 + 2 + (4 + 8), bytes.Length);
        Assert.Equal([1, 3, 2], bytes[..3]);
        Assert.Equal(1.5f, BitConverter.ToSingle(bytes, 3));
        Assert.Equal(1f, BitConverter.ToSingle(bytes, 7));
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 11));
        Assert.Equal(2u, BitConverter.ToUInt32(bytes, 13));
        Assert.Equal([1.5f, 4f], [BitConverter.ToSingle(bytes, 17), BitConverter.ToSingle(bytes, 21)]);
        var r = new NetReader(bytes);
        var back = ActionSpeedRelay.DecodeKindRates(ref r);
        var v = ActionSpeedRelay.FromKindMsg(back);
        Assert.Equal(1.5, v.Rate(9, (int)ActionKind.Staff));
        Assert.Equal(4.0, v.Rate(2, (int)ActionKind.Wand));
        Assert.Equal(1.0, v.Rate(2, (int)ActionKind.Melee));
        // refused: another version, kinds that belong to Rates, too many kinds
        foreach (var bad in new[] { new byte[] { 2, 3, 0, 0, 0 }, [1, 2, 1, 0, 0, 0x80, 0x3f, 0, 0], [1, 3, 200] })
            Assert.Throws<NetFormatException>(() =>
            {
                var br = new NetReader(bad);
                ActionSpeedRelay.DecodeKindRates(ref br);
            });
        // a later server's extra kind is ignored, non-finite rates are 1, non-players dropped
        var wide = ActionSpeedRelay.FromKindMsg(new ActionSpeedRelay.KindRatesMsg(1, 3, [2f, float.NaN, 7f], [(5000u, [3f, 3f, 3f])]));
        Assert.Equal([1.0, 1.0, 1.0, 2.0, 1.0], wide.Defaults);
        Assert.Empty(wide.Players);
    }

    [Fact]
    public void A_joined_client_merges_rates_and_kind_rates_in_either_order()
    {
        _joined = true;
        var seen = new List<ActionSpeedChanged>();
        ActionSpeed.Changed += seen.Add;
        // KindRates first, then Rates: neither undoes the other
        ActionSpeedRelay.Receive(new ActionSpeedRelay.KindRatesMsg(1, 3, [1.5f, 1f], [(1u, [2f, 3f])]));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [2f, 1f, 1f], []));
        Assert.Equal(2.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Equal(2.0, ActionSpeed.Get(P1, ActionKind.Staff));
        Assert.Equal(3.0, ActionSpeed.Get(P1, ActionKind.Wand));
        Assert.Equal(1.5, ActionSpeed.Get(P2, ActionKind.Staff));
        Assert.Equal(5u, PushedN[^1].Kinds);
        Assert.Equal([2f, 1f, 1f, 1.5f, 1f], PushedN[^1].Defaults);
        Assert.Equal([2f, 1f, 1f, 2f, 3f], PushedN[^1].Players.Single().Rates);
        Assert.Contains(new ActionSpeedChanged(P1, ActionKind.Wand, 3.0), seen);
        // the server cleared player 1's staff and wand values: the player's row goes, the defaults stay
        ActionSpeedRelay.Receive(new ActionSpeedRelay.KindRatesMsg(1, 3, [1.5f, 1f], []));
        Assert.Equal(1.5, ActionSpeed.Get(P1, ActionKind.Staff));
        Assert.Equal(2.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Empty(PushedN[^1].Players);
        // Rates again: staffs and wands stay as the last KindRates said
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [1f, 1f, 1f], [(2u, [3f, 1f, 1f])]));
        Assert.Equal(1.5, ActionSpeed.Get(P1, ActionKind.Staff));
        Assert.Equal(1.5, ActionSpeed.Get(P2, ActionKind.Staff));
        Assert.Equal(3.0, ActionSpeed.Get(P2, ActionKind.Melee));
        // leaving the server: everything goes
        ActionSpeedState.ClearRemote();
        Assert.Equal(1.0, ActionSpeed.Get(P2, ActionKind.Staff));
        ActionSpeed.Changed -= seen.Add;
    }

    [Fact]
    public void A_bad_payload_is_refused_or_cleaned()
    {
        var w = new NetWriter();
        ActionSpeedRelay.EncodeRates(w, new ActionSpeedRelay.RatesMsg(2, [1f, 1f, 1f], []));
        var bytes = w.WrittenSpan.ToArray();
        Assert.Throws<NetFormatException>(() =>
        {
            var r = new NetReader(bytes);
            ActionSpeedRelay.DecodeRates(ref r);
        });
        // out of range and non-finite rates are clamped or dropped to 1; non-player ids are dropped
        var v = ActionSpeedRelay.FromMsg(new ActionSpeedRelay.RatesMsg(1, [50f, float.NaN, 0.1f], [(5000u, [3f, 3f, 3f]), (4u, [2f, 2f, 2f])]));
        Assert.Equal([10.0, 1.0, 0.5], v.Defaults);
        Assert.Equal([4u], v.Players.Keys);
        // the item list round-trips and is bounded
        var iw = new NetWriter();
        ActionSpeedRelay.EncodeItems(iw, new ActionSpeedRelay.ItemsMsg([(42u, (byte)0), (77u, (byte)1)]));
        var ir = new NetReader(iw.WrittenSpan);
        Assert.Equal([(42u, (byte)0), (77u, (byte)1)], ActionSpeedRelay.DecodeItems(ref ir).Items);
        var big = new NetWriter().UInt32(9000);
        Assert.Throws<NetFormatException>(() =>
        {
            var br = new NetReader(big.WrittenSpan);
            ActionSpeedRelay.DecodeItems(ref br);
        });
    }
}

/// <summary>Kiln.ActionSpeed's weapon class layers (since 0.2.0-dev.32.9, kiln#172) on a fake kiln.combat.speed table: the
/// game's classes as the table reports them, each mod's class values and their product, names the game does not have,
/// classes that become known later, a joined client's copy from the server, and the kiln:speed messages.</summary>
[Collection("action speed")]
public sealed unsafe class ActionSpeedClassTests : FakeTableTest
{
    private static readonly List<(uint Entity, byte Class, float Rate)[]> ClassPushes = [];
    private static readonly List<(uint Item, byte Kind, byte Class)> SetItems = [];
    private static readonly List<(byte Id, string Name)> SetClasses = [];
    private static (byte Id, uint Category, string Name)[] _classes = [];
    private static (uint Item, byte Kind, byte Class)[] _items = [];
    private static uint _parts;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetRates(float* defaults, SpeedNative.Rate* players, uint count) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(SpeedNative.Status* s)
    {
        s->Parts = _parts;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetClassRates(SpeedNative.ClassRate* rows, uint count)
    {
        var a = new (uint, byte, float)[count];
        for (var i = 0; i < count; i++) a[i] = (rows[i].Entity, rows[i].WeaponClass, rows[i].Rate);
        ClassPushes.Add(a);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWeaponClasses(SpeedNative.WeaponClassInfo* out_, uint capacity, uint* count)
    {
        if (_classes.Length == 0) return SpeedNative.ErrUnavailable;
        *count = (uint)_classes.Length;
        for (var i = 0; i < Math.Min(capacity, (uint)_classes.Length); i++)
        {
            out_[i].Id = _classes[i].Id;
            out_[i].Category = _classes[i].Category;
            var b = System.Text.Encoding.UTF8.GetBytes(_classes[i].Name);
            for (var k = 0; k < b.Length; k++) out_[i].Name[k] = b[k];
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeItemKinds(SpeedNative.ItemKind* out_, uint capacity, uint* count)
    {
        if (_items.Length == 0) return SpeedNative.ErrUnavailable;
        *count = (uint)_items.Length;
        for (var i = 0; i < Math.Min(capacity, (uint)_items.Length); i++)
            out_[i] = new SpeedNative.ItemKind { Item = _items[i].Item, Kind = _items[i].Kind, WeaponClass = _items[i].Class };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetItemKinds(SpeedNative.ItemKind* items, uint count)
    {
        for (var i = 0; i < count; i++) SetItems.Add((items[i].Item, items[i].Kind, items[i].WeaponClass));
        return 0;
    }

    private static readonly List<(uint Item, uint[] Nodes)> ComboAsked = [];

    // the game's combo data of one weapon, as kiln.combat.speed answers for it (greatsword 0x52: Heavy Hitter's numbers)
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeComboSpeed(uint item, uint* nodes, uint count, SpeedNative.ComboSpeed* out_)
    {
        var given = new uint[count];
        for (var i = 0; i < count; i++) given[i] = nodes[i];
        ComboAsked.Add((item, given));
        if (item != 0x52) return 6;  // KILN_ERR_NOT_FOUND: no light-attack combo
        var hh = given.Contains(0xC9513401u);
        out_->Links = 3;
        out_->DefaultLinks = 3;
        out_->DefaultNs = 3_032_000_000;
        out_->ChainNs = hh ? 2_732_000_000 : 3_032_000_000;
        out_->Factor = hh ? 3032.0 / 2732.0 : 1.0;
        out_->SkillCount = hh ? 1u : 0u;
        out_->Skills[0] = hh ? 0xC9513401u : 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetWeaponClasses(SpeedNative.WeaponClassInfo* c, uint count)
    {
        for (var i = 0; i < count; i++) SetClasses.Add((c[i].Id, SpeedNative.NameOf(&c[i])));
        return 0;
    }

    private readonly ModContext _other;
    private SpeedNative.Table* _table;
    private bool _joined, _hosting;
    private static readonly EntityId P1 = new(1), P2 = new(2);
    private static readonly WeaponCategory OneHand = new("OneHandSword"), Great = new("GreatSword"), Bow = new("RangedBow");

    // the game's classes on server 27054986 (1 + keen::WeaponCategoryType; categories from the item registry), test data
    private static readonly (byte, uint, string)[] GameClasses =
        [(3, 0x53b27f39u, "OneHandSword"), (5, 0x526639cfu, "RangedBow"), (11, 0x1573ffb0u, "GreatSword"), (14, 0x06df410fu, "Dagger")];

    public ActionSpeedClassTests()
    {
        ClassPushes.Clear();
        SetItems.Clear();
        SetClasses.Clear();
        _classes = GameClasses;
        _items = [(0x51, 0, 3), (0x52, 0, 11), (0x53, 1, 5), (0x54, 2, 0)];
        _parts = SpeedNative.Sequence | SpeedNative.Graph | SpeedNative.Bow | SpeedNative.Wraps | SpeedNative.Items | SpeedNative.Classes;
        var t = Alloc<SpeedNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(SpeedNative.Table), Version = 1 };
        t->SetRates = &FakeSetRates;
        t->GetStatus = &FakeStatus;
        t->ItemKinds = &FakeItemKinds;
        t->SetItemKinds = &FakeSetItemKinds;
        t->SetClassRates = &FakeSetClassRates;
        t->WeaponClasses = &FakeWeaponClasses;
        t->SetWeaponClasses = &FakeSetWeaponClasses;
        t->ComboSpeed = &FakeComboSpeed;
        ComboAsked.Clear();
        _table = t;
        Serve("kiln.combat.speed", t, typeof(SpeedNative), "_t");
        ActionSpeedState.Reset();
        ActionSpeedClasses.Reset();
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsJoinedClient), (Func<bool>)(() => _joined));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsHosting), (Func<bool>)(() => _hosting));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.Roster), (Func<IEnumerable<uint>>)(() => [1, 2]));
        Swap(typeof(ActionSpeedClasses), nameof(ActionSpeedClasses.UseRemote), (Func<bool>)(() => _joined));
        _other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", "."), 79, ".");
    }

    public override void Dispose()
    {
        ActionSpeedState.Reset();
        ActionSpeedClasses.Reset();
        base.Dispose();
    }

    private void As(ModContext mod) => HostAccess.Current = mod;

    [Fact]
    public void The_classes_are_the_game_s_as_the_native_table_read_them()
    {
        Assert.Equal(["OneHandSword", "RangedBow", "GreatSword", "Dagger"], ActionSpeed.WeaponCategories.Select(c => c.Name));
        Assert.Equal(OneHand, ActionSpeed.WeaponCategoryOf(new ItemId(0x51)));
        Assert.Equal(Great, ActionSpeed.WeaponCategoryOf(new ItemId(0x52)));
        Assert.Null(ActionSpeed.WeaponCategoryOf(new ItemId(0x54)));  // a tool without a weapon category
        Assert.Null(ActionSpeed.WeaponCategoryOf(new ItemId(0x99)));
        Assert.Equal(0x1573ffb0u, Great.Id);
        Assert.True(Great.IsKnown);
        Assert.False(new WeaponCategory("Halberd").IsKnown);
        Assert.Equal(0u, new WeaponCategory("Halberd").Id);
        Assert.True(ActionSpeed.Status.WeaponCategories);
    }

    [Fact]
    public void A_class_names_compares_without_case_and_always_has_names()
    {
        Assert.Equal(new WeaponCategory("greatsword"), Great);
        Assert.Equal(Great.GetHashCode(), new WeaponCategory("GREATSWORD").GetHashCode());
        Assert.NotEqual(OneHand, Great);
        Assert.Equal("", default(WeaponCategory).Name);
        Assert.Equal("Unnamed", default(WeaponCategory).DisplayName);
        Assert.Equal("Great Sword", Great.DisplayName);
        Assert.Equal("One Hand Sword", OneHand.DisplayName);
        Assert.Equal("GreatSword", Great.ToString());
        Assert.Throws<ArgumentException>(() => ActionSpeed.SetCategoryDefault(default(WeaponCategory), 1.5));
    }

    [Fact]
    public void A_one_handed_layer_multiplies_one_handed_items_and_leaves_the_greatsword_alone()
    {
        ActionSpeed.SetCategoryDefault(OneHand, 1.15);
        Assert.Equal(1.15, ActionSpeed.GetCategory(P1, OneHand));
        Assert.Equal(1.0, ActionSpeed.GetCategory(P1, Great));
        Assert.Equal(1.15, ActionSpeed.GetEffective(P1, ActionKind.Melee, OneHand));
        Assert.Equal(1.0, ActionSpeed.GetEffective(P1, ActionKind.Melee, Great));
        Assert.Equal(1.0, ActionSpeed.Get(P1, ActionKind.Melee));  // the kind alone is untouched
        // the native table got one row: every player, the game's id of OneHandSword
        Assert.Equal([(0u, (byte)3, 1.15f)], ClassPushes[^1]);
        // with a kind multiplier: the product, clamped
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        Assert.Equal(2.3, ActionSpeed.GetEffective(P1, ActionKind.Melee, OneHand), 6);
        ActionSpeed.SetCategoryDefault(OneHand, 8.0);
        Assert.Equal(10.0, ActionSpeed.GetEffective(P1, ActionKind.Melee, OneHand));
    }

    [Fact]
    public void Class_values_multiply_across_mods_and_a_player_s_own_wins_over_that_mod_s_default()
    {
        As(Mod);
        ActionSpeed.SetCategoryDefault(Great, 1.1);
        ActionSpeed.SetCategory(P1, Great, 1.5);
        As(_other);
        ActionSpeed.SetCategoryDefault(Great, 1.2);
        Assert.Equal(1.32, ActionSpeed.GetCategory(P2, Great), 6);   // 1.1 x 1.2
        Assert.Equal(1.32, ActionSpeed.GetCategoryDefault(Great), 6);  // the default reads back without P1's own (33.23)
        Assert.Equal(1.0, ActionSpeed.GetCategoryDefault(OneHand));
        Assert.Equal(1.0, ActionSpeed.GetCategoryDefault(default));
        Assert.Equal(1.8, ActionSpeed.GetCategory(P1, Great), 6);    // 1.5 (the writer's own for P1) x 1.2
        var rows = ClassPushes[^1];
        Assert.Contains((0u, (byte)11, (float)1.32), rows);
        Assert.Contains((1u, (byte)11, (float)1.8), rows);
        // Clear(player, class) takes only that mod's own value; Clear(player) every value of that mod for the player
        As(Mod);
        ActionSpeed.ClearCategory(P1, Great);
        Assert.Equal(1.32, ActionSpeed.GetCategory(P1, Great), 6);
        ActionSpeed.SetCategory(P1, Great, 2.0);
        ActionSpeed.Clear(P1);
        Assert.Equal(1.32, ActionSpeed.GetCategory(P1, Great), 6);
        ActionSpeed.ClearCategoryDefault(Great);
        Assert.Equal(1.2, ActionSpeed.GetCategory(P1, Great), 6);
        // a mod's unload takes its class values; a departed player's go too
        As(_other);
        ActionSpeed.SetCategory(P2, Great, 1.5);
        HostAccess.Current = null;
        ActionSpeedState.Departed(2);
        Assert.Equal(1.2, ActionSpeed.GetCategory(P2, Great), 6);
        _other.Retire();
        Assert.Equal(1.0, ActionSpeed.GetCategory(P2, Great));
        Assert.Empty(ClassPushes[^1]);
    }

    [Theory]
    [InlineData(0.49)]
    [InlineData(10.01)]
    [InlineData(double.NaN)]
    public void A_class_multiplier_outside_the_range_throws(double bad)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ActionSpeed.SetCategoryDefault(Great, bad));
        Assert.Throws<ArgumentOutOfRangeException>(() => ActionSpeed.SetCategory(P1, Great, bad));
        Assert.Throws<ArgumentException>(() => ActionSpeed.SetCategory(new EntityId(5000), Great, 1.5));
        Assert.Equal(1.0, ActionSpeed.GetCategory(P1, Great));
    }

    [Fact]
    public void A_name_the_game_does_not_have_changes_nothing_and_is_logged_once()
    {
        ActionSpeed.SetCategoryDefault(new WeaponCategory("Halberd"), 2.0);
        ActionSpeed.SetCategoryDefault(new WeaponCategory("Halberd"), 2.5);
        ActionSpeed.SetCategoryDefault(Great, 1.1);
        Assert.Equal([(0u, (byte)11, 1.1f)], ClassPushes[^1]);
        Assert.Single(Backend.Lines.Where(l => l.Contains("weapon class \"Halberd\" is not one of this game's")));
        Assert.Equal(2.5, ActionSpeed.GetCategory(P1, new WeaponCategory("Halberd")));  // the value is kept (another game may have it)
    }

    [Fact]
    public void Classes_set_before_the_game_s_are_known_go_to_the_native_table_once_they_are()
    {
        _classes = [];
        _parts &= ~SpeedNative.Classes;
        ActionSpeed.SetCategoryDefault(OneHand, 1.15);  // OnLoad: before the world (and the item catalog) loaded
        Assert.True(ClassPushes.Count == 0 || ClassPushes[^1].Length == 0);
        Assert.False(ActionSpeed.Status.WeaponCategories);
        Assert.Contains("weapon classes are not known yet", ActionSpeed.Status.Reason ?? "");
        _classes = GameClasses;
        _parts |= SpeedNative.Classes;
        ActionSpeedState.CheckSide();  // Kiln's service tick
        Assert.Equal([(0u, (byte)3, 1.15f)], ClassPushes[^1]);
        var n = ClassPushes.Count;
        ActionSpeedState.CheckSide();
        Assert.Equal(n, ClassPushes.Count);  // pushed once
    }

    [Fact]
    public void A_joined_client_gets_the_server_s_classes_items_and_class_layers()
    {
        _joined = true;
        Assert.Throws<InvalidOperationException>(() => ActionSpeed.SetCategoryDefault(Great, 1.1));
        // the item kinds and their classes may arrive in either order: the native table gets both together
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ClassesMsg([(3, 0x53b27f39u, "OneHandSword"), (11, 0x1573ffb0u, "GreatSword")],
            [(0x51u, (byte)3), (0x52u, (byte)11)]));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ItemsMsg([(0x51u, (byte)0), (0x52u, (byte)0), (0x54u, (byte)2)]));
        Assert.Equal([(byte)3, (byte)11], SetClasses.Select(c => c.Id));
        Assert.Equal([(0x51u, (byte)0, (byte)3), (0x52u, (byte)0, (byte)11), (0x54u, (byte)2, (byte)0)], SetItems.TakeLast(3));
        Assert.Equal(["OneHandSword", "GreatSword"], ActionSpeed.WeaponCategories.Select(c => c.Name));
        Assert.Equal(Great, ActionSpeed.WeaponCategoryOf(new ItemId(0x52)));
        // the server's class layers: read here and pushed to this client's table; its kinds stay
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [2f, 1f, 1f], []));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ClassRatesMsg([("GreatSword", 1.1f)], [(1u, [("OneHandSword", 1.5f)])]));
        Assert.Equal(1.1, ActionSpeed.GetCategory(P2, Great), 6);
        Assert.Equal(1.5, ActionSpeed.GetCategory(P1, OneHand), 6);
        Assert.Equal(2.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Contains((0u, (byte)11, 1.1f), ClassPushes[^1]);
        Assert.Contains((1u, (byte)3, 1.5f), ClassPushes[^1]);
        // a later Rates keeps the class layers, a ClassRates keeps the kinds
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [3f, 1f, 1f], []));
        Assert.Equal(1.1, ActionSpeed.GetCategory(P2, Great), 6);
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ClassRatesMsg([], []));
        Assert.Equal(1.0, ActionSpeed.GetCategory(P2, Great));
        Assert.Equal(3.0, ActionSpeed.Get(P2, ActionKind.Melee));
    }

    [Fact]
    public void The_class_messages_round_trip_and_bad_ones_are_refused_or_cleaned()
    {
        ActionSpeed.SetCategoryDefault(Great, 1.1);
        ActionSpeed.SetCategory(P2, OneHand, 1.25);
        var m = ActionSpeedRelay.ToClassMsg(ActionSpeedState.Compute());
        var w = new NetWriter();
        ActionSpeedRelay.EncodeClassRates(w, m);
        var r = new NetReader(w.WrittenSpan);
        var back = ActionSpeedRelay.FromClassMsg(ActionSpeedRelay.DecodeClassRates(ref r));
        Assert.Equal(1.1, back.ClassRate(9, "GreatSword"), 6);
        Assert.Equal(1.25, back.ClassRate(2, "onehandsword"), 6);
        Assert.Equal(1.0, back.ClassRate(9, "OneHandSword"));
        var cw = new NetWriter();
        ActionSpeedRelay.EncodeClasses(cw, new ActionSpeedRelay.ClassesMsg([(11, 0x1573ffb0u, "GreatSword")], [(0x52u, (byte)11)]));
        var cr = new NetReader(cw.WrittenSpan);
        var classes = ActionSpeedRelay.DecodeClasses(ref cr);
        Assert.Equal((11, 0x1573ffb0u, "GreatSword"), classes.Classes.Single());
        Assert.Equal((0x52u, (byte)11), classes.Items.Single());
        // out of range rates are clamped, non-finite ones are 1, non-player ids dropped
        var v = ActionSpeedRelay.FromClassMsg(new ActionSpeedRelay.ClassRatesMsg([("GreatSword", 50f), ("Dagger", float.NaN)],
            [(5000u, [("GreatSword", 2f)]), (4u, [("GreatSword", 0.1f)])]));
        Assert.Equal(10.0, v.ClassRate(9, "GreatSword"));
        Assert.Equal(1.0, v.ClassRate(9, "Dagger"));
        Assert.Equal(0.5, v.ClassRate(4, "GreatSword"));
        Assert.Equal([4u], v.ClassPlayers.Keys);
        // a wrong version and too many classes are refused
        var bad = new NetWriter().Byte(2).UInt16(0).UInt16(0);
        Assert.Throws<NetFormatException>(() =>
        {
            var br = new NetReader(bad.WrittenSpan);
            ActionSpeedRelay.DecodeClassRates(ref br);
        });
        var many = new NetWriter().Byte(33);
        Assert.Throws<NetFormatException>(() =>
        {
            var br = new NetReader(many.WrittenSpan);
            ActionSpeedRelay.DecodeClasses(ref br);
        });
    }

    [Fact]
    public void The_game_s_combo_speed_is_read_for_a_player_s_nodes_or_any_nodes()
    {
        // what the native read answers, passed on: Heavy Hitter's earlier hand-overs on the greatsword
        var with = ActionSpeed.GameComboSpeedWith(new ItemId(0x52), [0xC9513401u, 0xC9513401u, 0u]);
        Assert.NotNull(with);
        Assert.Equal(3032.0 / 2732.0, with!.Factor, 9);
        Assert.Equal((3, 3), (with.Links, with.DefaultLinks));
        Assert.Equal(TimeSpan.FromSeconds(3.032), with.DefaultCombo);
        Assert.Equal(TimeSpan.FromSeconds(2.732), with.Combo);
        Assert.Equal([0xC9513401u], with.SkillNodes);
        Assert.Single(with.SkillNames);
        Assert.False(string.IsNullOrEmpty(with.SkillNames[0]));
        Assert.Equal([0xC9513401u], ComboAsked[^1].Nodes);  // 0 and repeats are not passed
        Assert.Equal(1.0, ActionSpeed.GameComboSpeedWith(new ItemId(0x52), [])!.Factor);
        // a player's own unlocked nodes (Kiln.Players' progression)
        Swap(typeof(ActionSpeedCombo), nameof(ActionSpeedCombo.UnlockedNodes), (Func<EntityId, IReadOnlyList<uint>>)(p => p == P1 ? [0x958028F4u, 0xC9513401u] : []));
        Assert.Equal(3032.0 / 2732.0, ActionSpeed.GameComboSpeedOf(P1, new ItemId(0x52))!.Factor, 9);
        Assert.Equal(1.0, ActionSpeed.GameComboSpeedOf(P2, new ItemId(0x52))!.Factor);
        Assert.Throws<ArgumentException>(() => ActionSpeed.GameComboSpeedOf(new EntityId(5000), new ItemId(0x52)));
        // no light-attack combo (a tool, a bow), or a kiln-combat.dll without the read: null
        Assert.Null(ActionSpeed.GameComboSpeedWith(new ItemId(0x54), []));
        _table->Header.Size = (uint)(sizeof(ServiceHeader) + 7 * sizeof(nint));  // a 0.2.0-dev.32.9 table without combo_speed
        Assert.Null(ActionSpeed.GameComboSpeedWith(new ItemId(0x52), []));
        Assert.True(SpeedNative.HasClasses(_table));  // the class members are there still
        Assert.False(SpeedNative.HasItemRates(_table));
    }

    [Fact]
    public void Disconnect_forgets_the_server_s_categories_before_joining_an_older_server()
    {
        _joined = true;
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ClassesMsg([(11, 0x1573ffb0u, "GreatSword")], [(0x52u, (byte)11)]));
        Assert.True(Great.IsKnown);
        ActionSpeedState.ClearRemote();
        // An older server sends Items and Rates only; its categories must not be the previous server's.
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ItemsMsg([(0x52u, (byte)0)]));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [1f, 1f, 1f], []));
        Assert.Empty(ActionSpeed.WeaponCategories);
        Assert.Null(ActionSpeed.WeaponCategoryOf(new ItemId(0x52)));
        Assert.False(Great.IsKnown);
        Assert.Equal(0u, Great.Id);
        Assert.Equal((byte)0, SetItems[^1].Class);
    }

    [Fact]
    public void Unknown_category_names_cannot_make_the_server_s_class_message_unreadable()
    {
        ActionSpeed.SetCategoryDefault(Great, 1.1);
        for (var i = 0; i <= SpeedNative.MaxClasses; i++)
        {
            var unknown = new WeaponCategory("FutureCategory" + i + new string('x', 70));
            ActionSpeed.SetCategoryDefault(unknown, 2.0);
            ActionSpeed.SetCategory(P1, unknown, 2.0);
        }
        var m = ActionSpeedRelay.ToClassMsg(ActionSpeedState.Compute());
        var w = new NetWriter();
        ActionSpeedRelay.EncodeClassRates(w, m);
        var r = new NetReader(w.WrittenSpan);
        var back = ActionSpeedRelay.FromClassMsg(ActionSpeedRelay.DecodeClassRates(ref r));
        Assert.Equal(1.1, back.ClassRate(1, "GreatSword"), 6);
        Assert.Single(back.ClassDefaults);
        Assert.All(back.ClassPlayers.Values, own => Assert.Empty(own));
    }

    [Fact]
    public void A_combo_result_is_a_sealed_class_without_public_construction()
    {
        var type = typeof(GameComboSpeed);
        Assert.True(type.IsClass);
        Assert.True(type.IsSealed);
        Assert.Empty(type.GetConstructors());
    }

    [Fact]
    public void A_combo_result_has_no_positional_deconstruction()
    {
        Assert.Null(typeof(GameComboSpeed).GetMethod("Deconstruct"));
    }

    [Fact]
    public void A_combo_result_has_a_non_null_display_name()
    {
        var result = ActionSpeed.GameComboSpeedWith(new ItemId(0x52), []);
        var property = typeof(GameComboSpeed).GetProperty("DisplayName");
        Assert.NotNull(property);
        Assert.False(string.IsNullOrWhiteSpace(property!.GetValue(result) as string));
    }

    [Fact]
    public void A_host_drops_the_server_s_class_copies()
    {
        _hosting = true;
        ActionSpeed.SetCategoryDefault(Great, 1.1);
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ClassRatesMsg([("GreatSword", 5f)], []));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ClassesMsg([(11, 1u, "GreatSword")], [(0x52u, (byte)11)]));
        Assert.Equal(1.1, ActionSpeed.GetCategory(P1, Great), 6);
        Assert.Empty(SetClasses);
    }
}

/// <summary>Kiln.ActionSpeed's item factors (since 0.2.0-dev.32.37) on a fake kiln.combat.speed table: each mod's item
/// values and their product, the items registry's factor multiplying them, the native push (the mods' layer only on the
/// authority), clamping, unload, a joined client's refusal and the server's effective copy, kind x class x item, the
/// kiln:speed ItemRates message, and an older kiln-combat.dll.</summary>
[Collection("action speed")]
public sealed unsafe class ActionSpeedItemTests : FakeTableTest
{
    private static readonly List<(uint Item, float Rate)[]> ItemPushes = [];
    private static (uint Item, float Rate)[] _registry = [];
    private static uint _registryGen;
    private static (byte Id, uint Category, string Name)[] _classes = [];
    private static (uint Item, byte Kind, byte Class)[] _items = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetRates(float* defaults, SpeedNative.Rate* players, uint count) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(SpeedNative.Status* s)
    {
        s->Parts = SpeedNative.Sequence | SpeedNative.Graph | SpeedNative.Bow | SpeedNative.Wraps | SpeedNative.Items | SpeedNative.Classes;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetClassRates(SpeedNative.ClassRate* rows, uint count) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWeaponClasses(SpeedNative.WeaponClassInfo* out_, uint capacity, uint* count)
    {
        *count = (uint)_classes.Length;
        for (var i = 0; i < Math.Min(capacity, (uint)_classes.Length); i++)
        {
            out_[i].Id = _classes[i].Id;
            out_[i].Category = _classes[i].Category;
            var b = System.Text.Encoding.UTF8.GetBytes(_classes[i].Name);
            for (var k = 0; k < b.Length; k++) out_[i].Name[k] = b[k];
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeItemKinds(SpeedNative.ItemKind* out_, uint capacity, uint* count)
    {
        *count = (uint)_items.Length;
        for (var i = 0; i < Math.Min(capacity, (uint)_items.Length); i++)
            out_[i] = new SpeedNative.ItemKind { Item = _items[i].Item, Kind = _items[i].Kind, WeaponClass = _items[i].Class };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetItemRates(SpeedNative.ItemRate* rows, uint count)
    {
        var a = new (uint, float)[count];
        for (var i = 0; i < count; i++) a[i] = (rows[i].Item, rows[i].Rate);
        ItemPushes.Add(a);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRegistryItemRates(SpeedNative.ItemRate* out_, uint capacity, uint* count, uint* generation)
    {
        *count = (uint)_registry.Length;
        if (generation != null) *generation = _registryGen;
        for (var i = 0; i < Math.Min(capacity, (uint)_registry.Length); i++)
            out_[i] = new SpeedNative.ItemRate { Item = _registry[i].Item, Rate = _registry[i].Rate };
        return 0;
    }

    private readonly ModContext _other;
    private SpeedNative.Table* _table;
    private bool _joined, _hosting;
    private static readonly EntityId P1 = new(1), P2 = new(2);
    private static readonly ItemId Sword = new(0x51), Great = new(0x52), BowItem = new(0x53), Pick = new(0x54);

    public ActionSpeedItemTests()
    {
        ItemPushes.Clear();
        _registry = [];
        _registryGen = 1;
        _classes = [(3, 0x53b27f39u, "OneHandSword"), (5, 0x526639cfu, "RangedBow"), (11, 0x1573ffb0u, "GreatSword")];
        _items = [(0x51, 0, 3), (0x52, 0, 11), (0x53, 1, 5), (0x54, 2, 0)];
        var t = Alloc<SpeedNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(SpeedNative.Table), Version = 1 };
        t->SetRates = &FakeSetRates;
        t->GetStatus = &FakeStatus;
        t->ItemKinds = &FakeItemKinds;
        t->SetClassRates = &FakeSetClassRates;
        t->WeaponClasses = &FakeWeaponClasses;
        t->SetItemRates = &FakeSetItemRates;
        t->RegistryItemRates = &FakeRegistryItemRates;
        _table = t;
        Serve("kiln.combat.speed", t, typeof(SpeedNative), "_t");
        ActionSpeedState.Reset();
        ActionSpeedClasses.Reset();
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsJoinedClient), (Func<bool>)(() => _joined));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsHosting), (Func<bool>)(() => _hosting));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.Roster), (Func<IEnumerable<uint>>)(() => [1, 2]));
        Swap(typeof(ActionSpeedClasses), nameof(ActionSpeedClasses.UseRemote), (Func<bool>)(() => _joined));
        _other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", "."), 80, ".");
    }

    public override void Dispose()
    {
        ActionSpeedState.Reset();
        ActionSpeedClasses.Reset();
        base.Dispose();
    }

    private void As(ModContext mod) => HostAccess.Current = mod;

    [Fact]
    public void No_item_factor_is_one_and_nothing_is_pushed()
    {
        Assert.Equal(1.0, ActionSpeed.GetItem(Sword));
        Assert.Equal(1.0, ActionSpeed.GetItem(ItemId.None));
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        Assert.Empty(ItemPushes);  // a table without item factors is never touched
        Assert.Equal(2.0, ActionSpeed.GetEffectiveForItem(P1, ActionKind.Melee, Sword));
    }

    [Fact]
    public void Item_values_multiply_across_mods_clamp_and_go_with_their_mod()
    {
        ActionSpeed.SetItem(Great, 1.2);
        Assert.Equal(1.2, ActionSpeed.GetItem(Great), 6);
        Assert.Equal(1.0, ActionSpeed.GetItem(Sword));
        Assert.Equal([(0x52u, 1.2f)], ItemPushes[^1]);
        As(_other);
        ActionSpeed.SetItem(Great, 1.5);
        Assert.Equal(1.8, ActionSpeed.GetItem(Great), 6);
        ActionSpeed.SetItem(Sword, 8.0);
        As(Mod);
        ActionSpeed.SetItem(Sword, 4.0);
        Assert.Equal(ActionSpeed.Max, ActionSpeed.GetItem(Sword));  // 32, clamped
        Assert.Contains((0x51u, 10f), ItemPushes[^1]);
        ActionSpeed.ClearItem(Great);
        Assert.Equal(1.5, ActionSpeed.GetItem(Great), 6);  // the other mod's value stays
        ActionSpeed.ClearItem(Great);                       // nothing of this mod's left: no change
        ActionSpeedState.Retire(_other);
        Assert.Equal(1.0, ActionSpeed.GetItem(Great));
        Assert.Equal(4.0, ActionSpeed.GetItem(Sword));
        Assert.Equal([(0x51u, 4f)], ItemPushes[^1]);
        ActionSpeed.ClearItem(Sword);
        Assert.Empty(ItemPushes[^1]);  // the native layer is emptied once
    }

    [Theory]
    [InlineData(0.49)]
    [InlineData(10.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void An_item_multiplier_outside_the_range_throws_and_changes_nothing(double bad)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ActionSpeed.SetItem(Sword, bad));
        Assert.Throws<ArgumentException>(() => ActionSpeed.SetItem(ItemId.None, 1.5));
        Assert.Throws<ArgumentException>(() => ActionSpeed.ClearItem(ItemId.None));
        Assert.Equal(1.0, ActionSpeed.GetItem(Sword));
        Assert.Empty(ItemPushes);
    }

    [Fact]
    public void Kind_class_and_item_multiply_for_an_action_with_the_item()
    {
        ActionSpeed.SetDefault(ActionKind.Melee, 2.0);
        ActionSpeed.SetCategoryDefault(new WeaponCategory("OneHandSword"), 1.5);
        ActionSpeed.SetItem(Sword, 1.2);
        Assert.Equal(3.6, ActionSpeed.GetEffectiveForItem(P1, ActionKind.Melee, Sword), 6);
        Assert.Equal(2.0, ActionSpeed.GetEffectiveForItem(P1, ActionKind.Melee, Great), 6);   // another class, no factor
        Assert.Equal(1.8, ActionSpeed.GetEffectiveForItem(P1, ActionKind.Tool, Sword), 6);    // the tool kind is 1: class x item
        Assert.Equal(1.0, ActionSpeed.GetEffectiveForItem(new EntityId(5000), ActionKind.Melee, Sword));
        ActionSpeed.SetItem(Pick, 9.0);
        ActionSpeed.SetDefault(ActionKind.Tool, 3.0);
        Assert.Equal(ActionSpeed.Max, ActionSpeed.GetEffectiveForItem(P2, ActionKind.Tool, Pick));
    }

    [Fact]
    public void The_items_registry_s_factor_multiplies_reads_and_the_relay_but_not_the_native_push()
    {
        _registry = [(0x52, 1.25f), (0x53, 0.8f)];
        _registryGen = 2;
        ActionSpeed.SetItem(Great, 1.2);
        Assert.Equal(1.5, ActionSpeed.GetItem(Great), 5);   // 1.2 x 1.25
        Assert.Equal(0.8, ActionSpeed.GetItem(BowItem), 5); // the registry alone
        Assert.Equal([(0x52u, 1.2f)], ItemPushes[^1]);      // kiln.combat.speed multiplies the registry's itself
        var msg = ActionSpeedRelay.ToItemMsg(ActionSpeedState.Compute());
        Assert.Equal([0x52u, 0x53u], msg.Items.Select(i => i.Item));
        Assert.Equal(1.5f, msg.Items[0].Rate, 5);
        // the registry changes (a registry layer came or went): the service tick picks it up
        _registry = [(0x52, 2f)];
        _registryGen = 3;
        ActionSpeedState.CheckRegistry();
        Assert.Equal(2.4, ActionSpeed.GetItem(Great), 5);
        Assert.Equal(1.0, ActionSpeed.GetItem(BowItem));
        var n = ItemPushes.Count;
        ActionSpeedState.CheckRegistry();  // same generation: nothing to do
        Assert.Equal(n, ItemPushes.Count);
    }

    [Fact]
    public void A_joined_client_cannot_write_and_runs_the_server_s_effective_factors()
    {
        _joined = true;
        _registry = [(0x52, 3f)];  // this client's own registry: never applied over the server's
        Assert.Throws<InvalidOperationException>(() => ActionSpeed.SetItem(Great, 1.1));
        Assert.Throws<InvalidOperationException>(() => ActionSpeed.ClearItem(Great));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [2f, 1f, 1f], []));
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ItemRatesMsg(1, [(0x52u, 1.5f)]));
        Assert.Equal(1.5, ActionSpeed.GetItem(Great), 6);
        Assert.Equal([(0x52u, 1.5f)], ItemPushes[^1]);  // to the native layer as they came (the registry's included)
        // a later Rates keeps the item factors, ItemRates keeps the kinds
        ActionSpeedRelay.Receive(new ActionSpeedRelay.RatesMsg(1, [3f, 1f, 1f], []));
        Assert.Equal(1.5, ActionSpeed.GetItem(Great), 6);
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ItemRatesMsg(1, []));
        Assert.Equal(1.0, ActionSpeed.GetItem(Great));
        Assert.Equal(3.0, ActionSpeed.Get(P1, ActionKind.Melee));
        Assert.Empty(ItemPushes[^1]);
        // a disconnect forgets the server's factors
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ItemRatesMsg(1, [(0x52u, 1.5f)]));
        ActionSpeedState.ClearRemote();
        Assert.Equal(1.0, ActionSpeed.GetItem(Great));
    }

    [Fact]
    public void A_host_drops_the_server_s_item_copies()
    {
        _hosting = true;
        ActionSpeed.SetItem(Great, 1.1);
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ItemRatesMsg(1, [(0x52u, 5f)]));
        Assert.Equal(1.1, ActionSpeed.GetItem(Great), 6);
    }

    [Fact]
    public void The_item_message_round_trips_and_bad_ones_are_refused_or_cleaned()
    {
        ActionSpeed.SetItem(Great, 1.2);
        ActionSpeed.SetItem(Sword, 0.75);
        var w = new NetWriter();
        ActionSpeedRelay.EncodeItemRates(w, ActionSpeedRelay.ToItemMsg(ActionSpeedState.Compute()));
        var r = new NetReader(w.WrittenSpan);
        var back = ActionSpeedRelay.FromItemMsg(ActionSpeedRelay.DecodeItemRates(ref r));
        Assert.Equal(1.2, back.ItemRate(0x52), 6);
        Assert.Equal(0.75, back.ItemRate(0x51), 6);
        Assert.Equal(1.0, back.ItemRate(0x53));
        var v = ActionSpeedRelay.FromItemMsg(new ActionSpeedRelay.ItemRatesMsg(1, [(0u, 2f), (0x51u, 50f), (0x52u, float.NaN), (0x53u, 0.1f), (0x54u, 1f)]));
        Assert.Equal([0x51u, 0x53u], v.ItemRates.Keys.Order());
        Assert.Equal(10.0, v.ItemRate(0x51));
        Assert.Equal(0.5, v.ItemRate(0x53));
        var bad = new NetWriter().Byte(2).UInt32(0);
        Assert.Throws<NetFormatException>(() =>
        {
            var br = new NetReader(bad.WrittenSpan);
            ActionSpeedRelay.DecodeItemRates(ref br);
        });
        var many = new NetWriter().Byte(1).UInt32(8193);
        Assert.Throws<NetFormatException>(() =>
        {
            var br = new NetReader(many.WrittenSpan);
            ActionSpeedRelay.DecodeItemRates(ref br);
        });
    }

    [Fact]
    public void An_older_kiln_combat_dll_keeps_the_values_and_says_why_nothing_scales()
    {
        Assert.True(SpeedNative.HasItemRates(SpeedNative.T));  // the wrapper caches the table first
        _table->Header.Size = (uint)(sizeof(ServiceHeader) + 8 * sizeof(nint));  // then it reads as 0.2.0-dev.32.9's
        ActionSpeed.SetItem(Great, 1.2);
        Assert.Equal(1.2, ActionSpeed.GetItem(Great), 6);
        Assert.Empty(ItemPushes);
        Assert.Contains("no item factors", ActionSpeed.Status.Reason ?? "");
    }
}

public static class OwnSpeeds
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Set() => ActionSpeed.Set(new EntityId(1), ActionKind.Melee, 2.0);
}
