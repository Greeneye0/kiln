// SPDX-License-Identifier: MIT
// Kiln.ComboHandover (since 0.2.0-dev.33.42, kiln.combat.speed): native mirror layout, trigger masks, per-mod multiplication,
// defaults/player/category/item layering, no balance floor or cap, authority, unload, departures, Changed, and kiln:speed
// message 7.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class ComboHandoverLayoutTests
{
    [Fact]
    public void Trigger_flags_match_kiln_action_speed_h()
    {
        Assert.Equal(0, (int)ComboHandoverTrigger.None);
        Assert.Equal(1, (int)ComboHandoverTrigger.Primary);
        Assert.Equal(2, (int)ComboHandoverTrigger.Heavy);
        Assert.Equal(4, (int)ComboHandoverTrigger.Special);
        Assert.Equal(8, (int)ComboHandoverTrigger.Other);
        Assert.Equal(3, (int)ComboHandoverTrigger.Attacks);
        Assert.Equal(15, (int)ComboHandoverTrigger.All);
        Assert.Equal(ComboHandoverNative.TriggerPrimary, (byte)ComboHandoverTrigger.Primary);
        Assert.Equal(ComboHandoverNative.TriggerHeavy, (byte)ComboHandoverTrigger.Heavy);
        Assert.Equal(ComboHandoverNative.TriggerSpecial, (byte)ComboHandoverTrigger.Special);
        Assert.Equal(ComboHandoverNative.TriggerOther, (byte)ComboHandoverTrigger.Other);
        Assert.Equal(ComboHandoverNative.TriggerAll, (byte)ComboHandoverTrigger.All);
    }

    [Fact]
    public unsafe void Native_mirror_matches_kiln_action_speed_h()
    {
        Assert.Equal(16, sizeof(ComboHandoverNative.Rule));
        Assert.Equal(296, sizeof(ComboHandoverNative.Status));
        Assert.Equal(16, ComboHandoverNative.PriorMembers);
        Assert.Equal(2 * sizeof(nint), sizeof(ComboHandoverNative.Members));
        Assert.Equal(0x400u, SpeedNative.ComboHandover);
    }
}

[Collection("action speed")]
public sealed unsafe class ComboHandoverStateTests : FakeTableTest
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FullSpeedTable
    {
        public SpeedNative.Table Players;
        public CreatureSpeedNative.Members Creatures;
        public ComboHandoverNative.Members Combo;
    }

    private static readonly List<ComboHandoverNative.Rule[]> Pushed = [];
    private static uint _parts = SpeedNative.ComboHandover | SpeedNative.Wraps | SpeedNative.Classes | SpeedNative.Prediction;
    private static string _detail = "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetComboHandover(ComboHandoverNative.Rule* rules, uint count)
    {
        var copy = new ComboHandoverNative.Rule[count];
        for (var i = 0; i < count; i++) copy[i] = rules[i];
        Pushed.Add(copy);
        return ComboHandoverNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeComboStatus(ComboHandoverNative.Status* s)
    {
        s->Parts = _parts;
        var text = System.Text.Encoding.UTF8.GetBytes(_detail);
        for (var i = 0; i < text.Length && i < 255; i++) s->Detail[i] = text[i];
        return ComboHandoverNative.Ok;
    }

    private readonly ModContext _other;
    private bool _joined, _hosting;

    public ComboHandoverStateTests()
    {
        Pushed.Clear();
        _parts = SpeedNative.ComboHandover | SpeedNative.Wraps | SpeedNative.Classes | SpeedNative.Prediction;
        _detail = "";
        var t = Alloc<FullSpeedTable>();
        t->Players.Header = new ServiceHeader { Size = (uint)sizeof(FullSpeedTable), Version = 1 };
        t->Combo.SetComboHandover = &FakeSetComboHandover;
        t->Combo.ComboHandoverStatus = &FakeComboStatus;
        Serve("kiln.combat.speed", (SpeedNative.Table*)t, typeof(SpeedNative), "_t");
        ComboHandoverState.Reset();
        ActionSpeedState.Reset();
        ActionSpeedClasses.Reset();
        Swap(typeof(ActionSpeedClasses), nameof(ActionSpeedClasses.UseRemote), (Func<bool>)(() => true));
        ActionSpeedClasses.SetRemote(
        [
            new ActionSpeedClasses.Info(1, "OneHandSword", 0x53B27F39u, 2),
            new ActionSpeedClasses.Info(2, "GreatSword", 0x1573FFB0u, 1),
        ],
        new Dictionary<uint, byte> { [0x1001u] = 1, [0x2002u] = 2 });
        Swap(typeof(ComboHandoverState), nameof(ComboHandoverState.IsJoinedClient), (Func<bool>)(() => _joined));
        Swap(typeof(ComboHandoverState), nameof(ComboHandoverState.Roster), (Func<IEnumerable<uint>>)(() => [1, 2]));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsJoinedClient), (Func<bool>)(() => _joined));
        Swap(typeof(ActionSpeedState), nameof(ActionSpeedState.IsHosting), (Func<bool>)(() => _hosting));
        _other = HostAccess.CreateContext(new ModInfo("other-combo", "Other Combo", "1.0.0", "."), 79, ".");
    }

    public override void Dispose()
    {
        ComboHandoverState.Reset();
        ActionSpeedState.Reset();
        ActionSpeedClasses.Reset();
        base.Dispose();
    }

    private void As(ModContext mod) => HostAccess.Current = mod;
    private static readonly EntityId P1 = new(1), P2 = new(2);
    private static readonly WeaponCategory Sword = new("OneHandSword");
    private static readonly WeaponCategory GreatSword = new("GreatSword");
    private static readonly ItemId SwordItem = new(0x1001u);

    [Fact]
    public void Nothing_set_is_one_everywhere_and_pushes_nothing()
    {
        Assert.True(ComboHandover.Available);
        Assert.True(ComboHandover.Status.Authority);
        Assert.True(ComboHandover.Status.WeaponCategories);
        foreach (var trig in new[] { ComboHandoverTrigger.Primary, ComboHandoverTrigger.Heavy, ComboHandoverTrigger.Special, ComboHandoverTrigger.Other })
        {
            Assert.Equal(1.0, ComboHandover.GetDefault(trig));
            Assert.Equal(1.0, ComboHandover.Get(P1, trig));
            Assert.Equal(1.0, ComboHandover.GetCategoryDefault(Sword, trig));
            Assert.Equal(1.0, ComboHandover.GetCategory(P1, Sword, trig));
            Assert.Equal(1.0, ComboHandover.GetItem(SwordItem, trig));
            Assert.Equal(1.0, ComboHandover.GetEffective(P1, Sword, trig));
            Assert.Equal(1.0, ComboHandover.GetEffectiveForItem(P1, SwordItem, trig));
        }
        Assert.Empty(Pushed);
    }

    [Fact]
    public void Defaults_player_override_including_back_to_one_and_trigger_isolation()
    {
        ComboHandover.SetDefault(0.75);  // default triggers = Attacks (Primary | Heavy)
        Assert.Equal(0.75, ComboHandover.GetDefault(ComboHandoverTrigger.Primary));
        Assert.Equal(0.75, ComboHandover.GetDefault(ComboHandoverTrigger.Heavy));
        Assert.Equal(1.0, ComboHandover.GetDefault(ComboHandoverTrigger.Special));
        Assert.Equal(1.0, ComboHandover.GetDefault(ComboHandoverTrigger.Other));
        Assert.Equal(0.75, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));
        Assert.Equal(0.75, ComboHandover.Get(P2, ComboHandoverTrigger.Heavy));

        // Per-player override back to 1.0 must override this mod's 0.75 default and push an explicit player rule!
        ComboHandover.Set(P1, 1.0, ComboHandoverTrigger.Primary);
        Assert.Equal(1.0, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));
        Assert.Equal(0.75, ComboHandover.Get(P1, ComboHandoverTrigger.Heavy));
        Assert.Equal(0.75, ComboHandover.Get(P2, ComboHandoverTrigger.Primary));
        Assert.Contains(Pushed[^1], r => r.RuleKind == ComboHandoverNative.RulePlayer && r.Entity == 1u &&
                                         r.TriggerMask == ComboHandoverNative.TriggerPrimary && r.Factor == 1.0f);

        ComboHandover.Clear(P1, ComboHandoverTrigger.Primary);
        Assert.Equal(0.75, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));

        ComboHandover.ClearDefault();
        Assert.Equal(1.0, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));
        Assert.Empty(Pushed[^1]);
    }

    [Fact]
    public void Categories_items_and_multiple_mods_multiply_cleanly()
    {
        As(Mod);
        ComboHandover.SetDefault(0.8, ComboHandoverTrigger.Primary);
        ComboHandover.SetCategoryDefault(Sword, 0.9, ComboHandoverTrigger.Primary);
        ComboHandover.SetCategory(P1, Sword, 0.5, ComboHandoverTrigger.Primary);
        ComboHandover.SetItem(SwordItem, 0.75, ComboHandoverTrigger.Primary);

        As(_other);
        ComboHandover.Set(P1, 0.5, ComboHandoverTrigger.Primary);
        ComboHandover.SetCategoryDefault(Sword, 0.8, ComboHandoverTrigger.Primary);
        ComboHandover.SetItem(SwordItem, 0.5, ComboHandoverTrigger.Primary);

        // Player layer: P1 = 0.8 * 0.5 = 0.4; P2 = 0.8 * 1.0 = 0.8
        Assert.Equal(0.4, ComboHandover.Get(P1, ComboHandoverTrigger.Primary), 6);
        Assert.Equal(0.8, ComboHandover.Get(P2, ComboHandoverTrigger.Primary), 6);
        // Category layer: default = 0.9 * 0.8 = 0.72; P1 = 0.5 * 0.8 = 0.4
        Assert.Equal(0.72, ComboHandover.GetCategoryDefault(Sword, ComboHandoverTrigger.Primary), 6);
        Assert.Equal(0.4, ComboHandover.GetCategory(P1, Sword, ComboHandoverTrigger.Primary), 6);
        Assert.Equal(0.72, ComboHandover.GetCategory(P2, Sword, ComboHandoverTrigger.Primary), 6);
        // Item layer: 0.75 * 0.5 = 0.375
        Assert.Equal(0.375, ComboHandover.GetItem(SwordItem, ComboHandoverTrigger.Primary), 6);
        // Effective: P1 with Sword = 0.4 * 0.4 = 0.16; with SwordItem = 0.4 * 0.4 * 0.375 = 0.06
        Assert.Equal(0.16, ComboHandover.GetEffective(P1, Sword, ComboHandoverTrigger.Primary), 6);
        Assert.Equal(0.06, ComboHandover.GetEffectiveForItem(P1, SwordItem, ComboHandoverTrigger.Primary), 6);
        // Heavy unaffected
        Assert.Equal(1.0, ComboHandover.GetEffectiveForItem(P1, SwordItem, ComboHandoverTrigger.Heavy), 6);

        // Native table got rules for player, class, and item
        var last = Pushed[^1];
        Assert.Contains(last, r => r.RuleKind == ComboHandoverNative.RulePlayer && r.Entity == 1u);
        Assert.Contains(last, r => r.RuleKind == ComboHandoverNative.RuleClass && r.Entity == 1u && r.WeaponClass == 1);
        Assert.Contains(last, r => r.RuleKind == ComboHandoverNative.RuleItem && r.Item == SwordItem.Value);

        // Other mod unloads: only Mod's layers remain
        ComboHandoverState.Retire(_other);
        Assert.Equal(0.8, ComboHandover.Get(P1, ComboHandoverTrigger.Primary), 6);
        Assert.Equal(0.5, ComboHandover.GetCategory(P1, Sword, ComboHandoverTrigger.Primary), 6);
        Assert.Equal(0.75, ComboHandover.GetItem(SwordItem, ComboHandoverTrigger.Primary), 6);
        Assert.Equal(0.3, ComboHandover.GetEffectiveForItem(P1, SwordItem, ComboHandoverTrigger.Primary), 6);
    }

    [Fact]
    public void No_balance_floor_or_cap_zero_small_and_large_factors_are_accepted()
    {
        ComboHandover.Set(P1, 0.0, ComboHandoverTrigger.Primary);
        Assert.Equal(0.0, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));

        ComboHandover.Set(P1, 0.05, ComboHandoverTrigger.Heavy);
        Assert.Equal(0.05, ComboHandover.Get(P1, ComboHandoverTrigger.Heavy), 6);

        ComboHandover.Set(P1, 25.0, ComboHandoverTrigger.Special);
        Assert.Equal(25.0, ComboHandover.Get(P1, ComboHandoverTrigger.Special), 6);

        foreach (var bad in new[] { -0.01, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.SetDefault(bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.Set(P1, bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.SetCategoryDefault(Sword, bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.SetCategory(P1, Sword, bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.SetItem(SwordItem, bad));
        }
    }

    [Fact]
    public void Invalid_triggers_entities_items_and_categories_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.SetDefault(0.5, ComboHandoverTrigger.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.SetDefault(0.5, (ComboHandoverTrigger)0x20));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.GetDefault(ComboHandoverTrigger.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.GetDefault(ComboHandoverTrigger.Attacks));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComboHandover.Get(P1, ComboHandoverTrigger.All));
        Assert.Throws<ArgumentException>(() => ComboHandover.Set(new EntityId(5000), 0.5));
        Assert.Throws<ArgumentException>(() => ComboHandover.Set(EntityId.None, 0.5));
        Assert.Throws<ArgumentException>(() => ComboHandover.SetItem(ItemId.None, 0.5));
        Assert.Throws<ArgumentException>(() => ComboHandover.SetCategoryDefault(new WeaponCategory(""), 0.5));
    }

    [Fact]
    public void Departure_and_changed_events_work()
    {
        var seen = new List<ComboHandoverChanged>();
        ComboHandover.Changed += seen.Add;
        ComboHandover.Set(P1, 0.6, ComboHandoverTrigger.Primary);
        ComboHandover.SetCategory(P1, GreatSword, 0.8, ComboHandoverTrigger.Primary);
        Assert.Equal([new ComboHandoverChanged(P1, ComboHandoverTrigger.Primary, 0.6)], seen);

        seen.Clear();
        ComboHandoverState.Departed(P1.Value);
        Assert.Equal(1.0, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));
        Assert.Equal(1.0, ComboHandover.GetCategory(P1, GreatSword, ComboHandoverTrigger.Primary));
        Assert.Equal([new ComboHandoverChanged(P1, ComboHandoverTrigger.Primary, 1.0)], seen);
        ComboHandover.Changed -= seen.Add;
    }

    [Fact]
    public void Joined_client_cannot_write_and_wire_message_7_round_trips()
    {
        // Build a view on server side first and round-trip encode/decode
        ComboHandover.SetDefault(0.85, ComboHandoverTrigger.Primary);
        ComboHandover.Set(P1, 0.5, ComboHandoverTrigger.Primary | ComboHandoverTrigger.Heavy);
        ComboHandover.SetCategoryDefault(Sword, 0.9, ComboHandoverTrigger.Primary);
        ComboHandover.SetCategory(P1, GreatSword, 0.7, ComboHandoverTrigger.Heavy);
        ComboHandover.SetItem(SwordItem, 0.6, ComboHandoverTrigger.Special);
        var msg = ActionSpeedRelay.ToComboMsg(ComboHandoverState.Compute());
        var w = new NetWriter();
        ActionSpeedRelay.EncodeComboHandover(w, msg);
        var reader = new NetReader(w.ToArray());
        var decoded = ActionSpeedRelay.DecodeComboHandover(ref reader);
        Assert.Equal(0, reader.Remaining);

        ComboHandoverState.Reset();
        Pushed.Clear();
        _joined = true;

        foreach (var call in new Action[]
                 {
                     () => ComboHandover.SetDefault(0.5),
                     () => ComboHandover.ClearDefault(),
                     () => ComboHandover.Set(P1, 0.5),
                     () => ComboHandover.Clear(P1),
                     () => ComboHandover.SetCategoryDefault(Sword, 0.5),
                     () => ComboHandover.ClearCategoryDefault(Sword),
                     () => ComboHandover.SetCategory(P1, Sword, 0.5),
                     () => ComboHandover.ClearCategory(P1, Sword),
                     () => ComboHandover.SetItem(SwordItem, 0.5),
                     () => ComboHandover.ClearItem(SwordItem),
                 })
            Assert.Contains("joined client", Assert.Throws<InvalidOperationException>(call).Message);

        var seen = new List<ComboHandoverChanged>();
        ComboHandover.Changed += seen.Add;
        ActionSpeedRelay.Receive(decoded);

        Assert.Equal(0.85, ComboHandover.GetDefault(ComboHandoverTrigger.Primary), 5);
        Assert.Equal(0.5, ComboHandover.Get(P1, ComboHandoverTrigger.Primary), 5);
        Assert.Equal(0.5, ComboHandover.Get(P1, ComboHandoverTrigger.Heavy), 5);
        Assert.Equal(0.85, ComboHandover.Get(P2, ComboHandoverTrigger.Primary), 5);
        Assert.Equal(0.9, ComboHandover.GetCategoryDefault(Sword, ComboHandoverTrigger.Primary), 5);
        Assert.Equal(0.7, ComboHandover.GetCategory(P1, GreatSword, ComboHandoverTrigger.Heavy), 5);
        Assert.Equal(0.6, ComboHandover.GetItem(SwordItem, ComboHandoverTrigger.Special), 5);
        Assert.NotEmpty(Pushed);
        Assert.Contains(seen, e => e.Player == P1 && e.Trigger == ComboHandoverTrigger.Primary && Math.Abs(e.Factor - 0.5) < 1e-5);

        // Disconnect clears remote
        ComboHandoverState.ClearRemote();
        Assert.Equal(1.0, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));
        Assert.Equal(1.0, ComboHandover.GetItem(SwordItem, ComboHandoverTrigger.Special));

        // Host drops its own received copy
        _joined = false;
        _hosting = true;
        ActionSpeedRelay.Receive(decoded);
        Assert.Equal(1.0, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));
        ComboHandover.Changed -= seen.Add;
    }

    [Fact]
    public void An_unloaded_mod_takes_its_values_and_handler_along_and_a_late_call_changes_nothing()
    {
        As(_other);
        var seen = new List<ComboHandoverChanged>();
        ComboHandover.Changed += seen.Add;
        ComboHandover.SetDefault(0.5, ComboHandoverTrigger.Primary);
        ComboHandover.SetItem(SwordItem, 0.5, ComboHandoverTrigger.Primary);
        Assert.Equal(2, seen.Count);  // both players of the roster

        As(Mod);
        _other.Retire();
        Assert.Equal(1.0, ComboHandover.GetDefault(ComboHandoverTrigger.Primary));
        Assert.Equal(1.0, ComboHandover.GetItem(SwordItem, ComboHandoverTrigger.Primary));
        Assert.Empty(Pushed[^1]);

        As(_other);
        var pushes = Pushed.Count;
        ComboHandover.SetDefault(0.5);
        ComboHandover.Set(P1, 0.5);
        ComboHandover.SetCategoryDefault(Sword, 0.5);
        ComboHandover.SetItem(SwordItem, 0.5);
        ComboHandover.Clear(P1);
        ComboHandover.Changed += seen.Add;
        Assert.Equal(pushes, Pushed.Count);
        Assert.Equal(1.0, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));

        As(Mod);
        ComboHandover.SetDefault(0.5, ComboHandoverTrigger.Primary);
        Assert.Equal(0.5, ComboHandover.Get(P1, ComboHandoverTrigger.Primary));
        Assert.Equal(2, seen.Count);  // the gone mod's handler hears nothing
    }

    [Fact]
    public void A_client_that_leaves_a_server_pushes_nothing_when_no_factor_was_ever_set()
    {
        ComboHandoverState.ClearRemote();
        ComboHandoverState.RepushClasses();
        Assert.Empty(Pushed);
    }

    [Fact]
    public void A_retired_listener_already_in_the_dispatch_snapshot_is_skipped()
    {
        var calls = 0;
        ComboHandover.Changed += _ => _other.Retire();
        As(_other);
        ComboHandover.Changed += _ => calls++;
        As(Mod);
        ComboHandover.Set(P1, 0.5, ComboHandoverTrigger.Primary);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void A_finished_boot_author_cannot_leave_rules_or_listeners_behind()
    {
        var calls = 0;
        _other.EndBoot();
        As(_other);
        ComboHandover.Changed += _ => calls++;
        ComboHandover.SetDefault(0.5);
        ComboHandover.SetCategory(P1, Sword, 0.5);
        ComboHandover.SetItem(SwordItem, 0.5);
        As(Mod);
        ComboHandover.Set(P1, 0.75);
        Assert.Equal(0, calls);
        Assert.Equal(0.75, ComboHandover.GetEffectiveForItem(P1, SwordItem));
    }

    [Fact]
    public void Work_from_a_retired_mod_is_inert_even_off_tick_or_after_a_join()
    {
        _other.Retire();
        HostAccess.Current = null;
        var previous = ModAttribution.Enter(_other);
        try
        {
            Backend.TickThread = false;
            ComboHandover.Set(P1, 0.5);
            _joined = true;
            ComboHandover.SetCategoryDefault(Sword, 0.5);
            ComboHandover.SetItem(SwordItem, 0.5);
            ComboHandover.Clear(P1);
            Assert.Empty(Pushed);
        }
        finally
        {
            Backend.TickThread = true;
            ModAttribution.Restore(previous);
        }
    }

    [Fact]
    public void A_late_unsubscribe_cannot_remove_the_reloaded_instance_s_handler()
    {
        var seen = new List<ComboHandoverChanged>();
        As(_other);
        ComboHandover.Changed += seen.Add;
        _other.Retire();
        var reload = HostAccess.CreateContext(_other.Info, 80, ".");
        As(reload);
        ComboHandover.Changed += seen.Add;
        As(_other);
        ComboHandover.Changed -= seen.Add;
        As(reload);
        ComboHandover.Set(P1, 0.75, ComboHandoverTrigger.Primary);
        Assert.Equal(0.75, Assert.Single(seen).Factor);
    }

    [Fact]
    public void A_changed_handler_replacing_a_rule_leaves_the_latest_factor_on_the_wire()
    {
        var sent = new List<float>();
        var ch = new NetChannel(ActionSpeedRelay.ChannelName, "1", false, null, 256 * 1024);
        ch.Register<ActionSpeedRelay.ComboHandoverMsg>(7, (m, w) =>
        {
            sent.Add(m.Defaults[0]);
            ActionSpeedRelay.EncodeComboHandover(w, m);
        }, static (ref NetReader r) => ActionSpeedRelay.DecodeComboHandover(ref r));
        Swap(typeof(ActionSpeedRelay), "_channel", ch);
        ComboHandover.Changed += e =>
        {
            if (e.Player == P1 && e.Factor == 0.5) ComboHandover.SetDefault(0.75, ComboHandoverTrigger.Primary);
        };
        ComboHandover.SetDefault(0.5, ComboHandoverTrigger.Primary);
        Assert.Equal(0.75, ComboHandover.GetDefault());
        Assert.Equal(0.75f, Assert.Single(Pushed[^1]).Factor);
        Assert.Equal(0.75f, sent[^1]);
    }

    [Fact]
    public void A_loading_client_switches_on_join_and_forgets_the_old_server_on_leave()
    {
        ComboHandover.SetDefault(0.75);
        ActionSpeedRelay.Receive(new ActionSpeedRelay.ComboHandoverMsg(1, [0.5f, 1, 1, 1], [], [], [], []));
        Assert.Equal(0.75, ComboHandover.GetDefault());
        _joined = true;
        Step();
        Assert.Equal(0.5, ComboHandover.GetDefault());
        _joined = false;
        Step();
        Assert.Equal(0.75, ComboHandover.GetDefault());
        _joined = true;  // a server with no message 7
        Step();
        Assert.Equal(1.0, ComboHandover.GetDefault());
        Assert.Empty(Pushed[^1]);
    }

    [Fact]
    public void The_last_unload_stops_side_checks_and_a_new_rule_starts_them_again()
    {
        As(_other);
        ComboHandover.Set(P1, 0.5);
        As(Mod);
        _other.Retire();
        var calls = 0;
        Swap(typeof(ComboHandoverState), nameof(ComboHandoverState.IsJoinedClient), (Func<bool>)(() => { calls++; return _joined; }));
        Step(25);
        Assert.Equal(0, calls);
        ComboHandover.Set(P1, 0.25);
        _joined = true;
        Step();
        Assert.Equal(1.0, ComboHandover.Get(P1));
        Assert.Empty(Pushed[^1]);
    }

    [Fact]
    public void Older_native_table_without_combo_members_reports_unavailable_cleanly()
    {
        var oldTable = Alloc<SpeedNative.Table>();
        oldTable->Header = new ServiceHeader { Size = (uint)sizeof(SpeedNative.Table), Version = 1 };
        Serve("kiln.combat.speed", oldTable, typeof(SpeedNative), "_t");
        Assert.False(ComboHandover.Available);
        var st = ComboHandover.Status;
        Assert.False(st.Authority);
        Assert.False(st.Prediction);
        Assert.Contains("no combo hand-over support", st.Reason);
    }
}
