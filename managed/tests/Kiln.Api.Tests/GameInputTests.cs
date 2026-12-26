// SPDX-License-Identifier: MIT
// Kiln.Client's game input (GameInput.cs) against a fake kiln.client.game_input v2 table: the binding is
// kiln_client_game_input.h byte for byte, the public surface is the settled one, the refusals (a dedicated server, the row
// off, no mod, bad arguments, the native answers) throw what the spec says, the reads never throw, a handler sees its
// sample and its Press/Release reach the native answer (the later call wins, only inside its own call), handlers end with
// their handle, their mod's unload or five faults, and Repeat sends the clamped interval, evaluates its condition (the
// action's own held bit by default) and ends when the world does. v2 (0.2.0-dev.32.16): Kiln.ToolInput's internal hold
// sends what it holds, refuses with the row's reason, and ends with its handle; a v1 table has no hold. 0.2.0-dev.32.17: the
// held item (GameInputSample.HeldItem, GameInput.HeldItem) is the sample's held_item, null for 0 and wherever reads are false.
// v3 (0.2.0-dev.33.18, kiln#351): GameAction.Special, the sample's gate, OnSample with GameInputOptions (subscribe2), and
// GameInputPlayer: each step reaches play_step byte for byte, its answer completes its task (queued, refused at once, the
// native errors), and Dispose, the mod's unload or the finalizer of a player dropped without Dispose ends the play and
// answers what is still open; a v2 table has no plays. v4 (0.2.0-dev.33.23): play.IsHeld reads play_held (a v3 table still
// plays, and reads false), and GameInput.HotbarSlot reads kiln.tools' hotbar_slot (null without it, past the bar or on error).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Api.Tests;

public sealed unsafe class GameInputTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly BuildingInputTests.FakeBackend _backend = new();
    private readonly ModContext _mod;
    private readonly ModContext? _outerMod = ModContext.CurrentMod;

    public GameInputTests()
    {
        Backend.Current = _backend;
        FakeBuildingTable.Reset();
        FakeGameInputTable.Reset();
        _backend.Tables["kiln.client"] = FakeBuildingTable.Create(80);
        _backend.Tables[GameInputNative.Service] = FakeGameInputTable.Create();
        _backend.Features.Add(GameInput.Capability);
        FakeKilnClient.Forget();  // Kiln.Client reads this kiln.client, not one an earlier test left it
        _mod = HostAccess.CreateContext(new ModInfo("gi-test", "gi-test", "1.0.0", Path.GetTempPath()), 4343, Path.GetTempPath());
        FakeBuildingTable.InGame(player: 17, session: 3);
        ModContext.CurrentMod = _mod;
    }

    public void Dispose()
    {
        FakeKilnClient.Forget();  // and no later test reads it (it has no SubscribeTick: a Client.Tick called address 0)
        ModContext.CurrentMod = _outerMod;
        Backend.Current = _previous;
    }

    // The binding looks the table up once per backend, and a thread an earlier test left may have done so for this test's: a
    // backend that never had the table.
    private void NoTable()
    {
        var without = new BuildingInputTests.FakeBackend();
        without.Tables["kiln.client"] = _backend.Tables["kiln.client"];
        without.Features.Add(GameInput.Capability);
        Backend.Current = without;
    }

    private static int Offset<T>(T* start, void* field) where T : unmanaged => (int)((byte*)field - (byte*)start);

    [Fact]
    public void Kiln_Client_keeps_no_table_of_this_class_after_it()
    {
        var mine = _backend.Tables["kiln.client"];
        Assert.True(Client.IsClient);  // Kiln.Client reads this class's kiln.client (and keeps it)
        Assert.Equal(mine, FakeKilnClient.Kept);
        Dispose();
        // that fake has no SubscribeTick: kept, a later test's Client.Tick (Network's channels hook it) called address 0
        Assert.Equal(0, FakeKilnClient.Kept);
    }

    [Fact]
    public void The_binding_is_kiln_client_game_input_h_byte_for_byte()
    {
        Assert.Equal(72, sizeof(GameInputNative.Sample));
        Assert.Equal(104, sizeof(GameInputNative.Table));
        Assert.Equal((24, 24), (sizeof(GameInputNative.Movement), sizeof(GameInputNative.TapHoldSpec)));
        Assert.Equal(16, sizeof(GameInputNative.HoldSpec));
        var s = default(GameInputNative.Sample);
        Assert.Equal(4, Offset(&s, &s.Player));
        Assert.Equal(8, Offset(&s, &s.ClientSession));
        Assert.Equal(12, Offset(&s, &s.Step));
        Assert.Equal(16, Offset(&s, &s.Held));
        Assert.Equal(20, Offset(&s, &s.Pressed));
        Assert.Equal(24, Offset(&s, &s.Press));
        Assert.Equal(28, Offset(&s, &s.Release));
        Assert.Equal(32, Offset(&s, &s.HeldKind));
        Assert.Equal(36, Offset(&s, &s.HeldItem));
        Assert.Equal(40, Offset(&s, &s.Flags));
        Assert.Equal(44, Offset(&s, &s.Gate));
        Assert.Equal(48, Offset(&s, &s.Digital));
        Assert.Equal(56, Offset(&s, &s.Sequence));
        Assert.Equal(64, Offset(&s, &s.AgeNs));
        var t = default(GameInputNative.Table);
        Assert.Equal(8, Offset(&t, &t.Last));
        Assert.Equal(16, Offset(&t, &t.Subscribe));
        Assert.Equal(24, Offset(&t, &t.Repeat));
        Assert.Equal(32, Offset(&t, &t.Unsubscribe));
        Assert.Equal(40, Offset(&t, &t.Hold));
        Assert.Equal(GameInputNative.V1Size, Offset(&t, &t.Hold));
        Assert.Equal((48, 56, 64), (Offset(&t, &t.Subscribe2), Offset(&t, &t.Play), Offset(&t, &t.PlayStep)));
        Assert.Equal(GameInputNative.V2Size, Offset(&t, &t.Subscribe2));
        Assert.Equal(72, Offset(&t, &t.PlayHeld));
        Assert.Equal(GameInputNative.V3Size, Offset(&t, &t.PlayHeld));
        Assert.Equal(80, Offset(&t, &t.HeldInGame));
        Assert.Equal(GameInputNative.V4Size, Offset(&t, &t.HeldInGame));
        Assert.Equal((88, 96), (Offset(&t, &t.ReadMovement), Offset(&t, &t.TapOrHold)));
        Assert.Equal((GameInputNative.V5Size, GameInputNative.MovementSize), (Offset(&t, &t.ReadMovement), Offset(&t, &t.TapOrHold)));
        Assert.Equal(GameInputNative.TapOrHoldSize, sizeof(GameInputNative.Table));
        var h = default(GameInputNative.HoldSpec);
        Assert.Equal((4, 8, 12), (Offset(&h, &h.Flags), Offset(&h, &h.Release), Offset(&h, &h.Reserved)));
        // kiln.tools (kiln_tools.h) up to hotbar_slot, the one member Kiln.Client reads
        Assert.Equal(72, sizeof(ToolsHotbarNative.Table));
        var k = default(ToolsHotbarNative.Table);
        Assert.Equal((56, 64), (Offset(&k, &k.PresentationStatus), Offset(&k, &k.HotbarSlot)));
        Assert.Equal(ToolsHotbarNative.HotbarSlotOffset, Offset(&k, &k.HotbarSlot));
        Assert.Equal(1u, GameInputNative.HoldActionbar);
        // KILN_GAME_ACTION_* and KILN_GAME_HELD_* (Kiln.ActionKind's numbers)
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, Enum.GetValues<GameAction>().Select(a => (int)a));
        Assert.Equal(new[] { "PrimaryAttack", "SecondaryAttack", "Block", "Dodge", "Jump", "Interact", "Sneak", "Sprint", "Special", "Glide",
                "SecondaryButton" },
            Enum.GetNames<GameAction>());
        Assert.Equal((0, 1, 2), ((int)ActionKind.Melee, (int)ActionKind.Bow, (int)ActionKind.Tool));
    }

    [Fact]
    public void Hold_sends_what_it_holds_and_ends_with_its_handle()
    {
        _backend.Features.Add(GameInput.ActionbarCapability);
        var hold = GameInput.Hold(_mod, true, [GameAction.PrimaryAttack, GameAction.SecondaryAttack], out var why);
        Assert.NotNull(hold);
        Assert.Null(why);
        Assert.Equal((4343ul, 16u, 1u, 0b11u, 0u), (FakeGameInputTable.LastOwner, FakeGameInputTable.LastHold.Size,
            FakeGameInputTable.LastHold.Flags, FakeGameInputTable.LastHold.Release, FakeGameInputTable.LastHold.Reserved));
        var handle = FakeGameInputTable.HandleOf(0);
        hold!.Dispose();
        hold.Dispose();
        Assert.Equal(new[] { handle }, FakeGameInputTable.Unsubscribed);
        Assert.Throws<ArgumentOutOfRangeException>(() => GameInput.Hold(_mod, false, [(GameAction)GameInputNative.ActionCount], out _));
    }

    [Fact]
    public void Hold_refuses_with_the_reason_of_the_row_it_needs()
    {
        // the action bar's own row off (sigdb client.actionbar_input missing on this build): only that hold is refused
        Assert.Null(GameInput.Hold(_mod, true, [], out var why));
        Assert.Contains(GameInput.ActionbarCapability, why);
        Assert.NotNull(GameInput.Hold(_mod, false, [GameAction.Block], out why));
        FakeGameInputTable.Rc = 3;  // UNAVAILABLE (a refused install)
        Assert.Null(GameInput.Hold(_mod, false, [GameAction.Block], out why));
        Assert.Contains("unavailable", why);
        FakeGameInputTable.Rc = 0;
        _backend.Features.Remove(GameInput.Capability);
        Assert.Null(GameInput.Hold(_mod, false, [GameAction.Block], out why));
        Assert.StartsWith(GameInput.Capability, why);
        // a v1 table (a Kiln before 0.2.0-dev.32.16): no hold, the v1 members stay
        _backend.Features.Add(GameInput.Capability);
        ((GameInputNative.Table*)_backend.Tables[GameInputNative.Service])->Header.Size = GameInputNative.V1Size;
        Assert.True(GameInputNative.Members != null);
        Assert.Null(GameInput.Hold(_mod, false, [GameAction.Block], out why));
        Assert.Contains("no hold", why);
    }

    [Fact]
    public void Tap_or_hold_sends_its_actions_and_times_and_ends_with_its_handle()
    {
        var open = true;
        var decisions = new List<GameTapOrHoldDecision>();
        var handle = GameInput.TapOrHold(new()
        {
            Source = [GameAction.Jump, GameAction.Glide],
            Tap = [GameAction.Jump],
            Hold = [GameAction.Glide],
            When = () => open,
            Decided = decisions.Add,
        });
        var sent = FakeGameInputTable.LastTapHold;
        Assert.Equal((24u, 1u << 4 | 1u << 9, 1u << 4, 1u << 9, 250u, 0u),
            (sent.Size, sent.Source, sent.Tap, sent.Hold, sent.HoldMs, sent.TapGapMs));
        Assert.Equal(_mod.Owner, FakeGameInputTable.LastOwner);
        var s = FakeGameInputTable.Sample(0, 0, 0);
        Assert.True(FakeGameInputTable.Ask(0, &s));
        open = false;
        Assert.False(FakeGameInputTable.Ask(0, &s));
        FakeGameInputTable.Decision(0, 1);
        FakeGameInputTable.Decision(0, 2);
        Assert.Equal(new[] { GameTapOrHoldDecision.Tap, GameTapOrHoldDecision.Hold }, decisions);
        handle.Dispose();
        handle.Dispose();
        Assert.Equal(new[] { FakeGameInputTable.HandleOf(0) }, FakeGameInputTable.Unsubscribed);
    }

    [Fact]
    public void Tap_or_hold_that_throws_leaves_the_input_and_goes_after_five()
    {
        var handle = GameInput.TapOrHold(new()
        {
            Source = [GameAction.Interact],
            Tap = [GameAction.Interact],
            HoldTime = TimeSpan.FromSeconds(1),
            TapGap = TimeSpan.FromMilliseconds(200),
            When = () => throw new InvalidOperationException("boom"),
            Decided = _ => throw new InvalidOperationException("boom"),
        });
        Assert.Equal((1000u, 200u), (FakeGameInputTable.LastTapHold.HoldMs, FakeGameInputTable.LastTapHold.TapGapMs));
        var s = FakeGameInputTable.Sample(0, 0, 0);
        FakeGameInputTable.Decision(0, 1);  // logged, nothing unwinds
        for (var i = 0; i < 4; i++) Assert.False(FakeGameInputTable.Ask(0, &s));
        Assert.Empty(FakeGameInputTable.Unsubscribed);
        Assert.False(FakeGameInputTable.Ask(0, &s));
        Assert.Single(FakeGameInputTable.Unsubscribed);  // When's fifth in a row removed it
        handle.Dispose();
        Assert.Single(FakeGameInputTable.Unsubscribed);
    }

    [Fact]
    public void Tap_or_hold_counts_the_throws_of_Decided_on_their_own()
    {
        var fail = true;
        using var handle = GameInput.TapOrHold(new()
        {
            Source = [GameAction.Interact],
            When = () => true,
            Decided = _ =>
            {
                if (fail) throw new InvalidOperationException("boom");
            },
        });
        static void Decide(int times)
        {
            var s = FakeGameInputTable.Sample(0, 0, 0);
            for (var i = 0; i < times; i++)
            {
                Assert.True(FakeGameInputTable.Ask(0, &s));  // When answers in between, as in the game
                FakeGameInputTable.Decision(0, 1);
            }
        }
        Decide(4);
        fail = false;
        Decide(1);  // one that went well starts the count over
        fail = true;
        Decide(4);
        Assert.Empty(FakeGameInputTable.Unsubscribed);
        Decide(1);
        Assert.Single(FakeGameInputTable.Unsubscribed);
    }

    [Fact]
    public void Tap_or_hold_ends_when_its_mod_unloads()
    {
        var other = HostAccess.CreateContext(new ModInfo("gi-tap", "gi-tap", "1.0.0", Path.GetTempPath()), 4646, Path.GetTempPath());
        ModContext.CurrentMod = other;
        _ = GameInput.TapOrHold(new() { Source = [GameAction.Jump], Hold = [GameAction.Glide] });
        ModContext.CurrentMod = _mod;
        Assert.Empty(FakeGameInputTable.Unsubscribed);
        other.Retire();
        Assert.Single(FakeGameInputTable.Unsubscribed);
    }

    [Fact]
    public void Tap_or_hold_refuses_bad_arguments_and_older_tables()
    {
        Assert.Throws<ArgumentException>(() => GameInput.TapOrHold(new() { Source = [], Tap = [GameAction.Jump] }));
        Assert.Throws<ArgumentException>(() => GameInput.TapOrHold(new() { Source = [GameAction.Jump] }));
        Assert.Throws<ArgumentException>(() => GameInput.TapOrHold(new() { Source = [GameAction.Jump], Tap = [GameAction.Jump], HoldTime = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => GameInput.TapOrHold(new() { Source = [GameAction.Jump], Tap = [GameAction.Jump], TapGap = TimeSpan.FromSeconds(11) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => GameInput.TapOrHold(new() { Source = [(GameAction)GameInputNative.ActionCount], Tap = [GameAction.Jump] }));
        var options = new GameTapOrHoldOptions { Source = [GameAction.Jump], Tap = [GameAction.Jump] };
        FakeGameInputTable.Rc = GameInputNative.Unavailable;
        Assert.Contains("no input on this game build", Assert.Throws<InvalidOperationException>(() => GameInput.TapOrHold(options)).Message);
        FakeGameInputTable.Rc = 0;
        ((GameInputNative.Table*)_backend.Tables[GameInputNative.Service])->Header.Size = GameInputNative.V5Size;
        Assert.Contains("needs Kiln 1.0", Assert.Throws<InvalidOperationException>(() => GameInput.TapOrHold(options)).Message);
        Assert.Null(GameInput.Movement);
    }

    [Fact]
    public void Movement_reads_the_players_and_the_games_stick()
    {
        FakeGameInputTable.MovementNow = new() { Size = 24, Flags = 1, PlayerX = 0.5f, PlayerY = 1, GameX = -1, GameY = 0 };
        Assert.Equal(new GameMovement(new Vector2(0.5f, 1), new Vector2(-1, 0), true), GameInput.Movement);
        FakeGameInputTable.Rc = GameInputNative.Unavailable;
        Assert.Null(GameInput.Movement);
    }

    [Fact]
    public void The_public_surface_is_the_settled_one()
    {
        var input = typeof(GameInput);
        Assert.True(input.IsAbstract && input.IsSealed);  // static
        Assert.Equal(new[] { "Available", "HeldItem", "HotbarSlot", "IsHeld", "IsHeldInGame", "Movement", "OnSample", "OnSampleWith", "Play", "Repeat", "TapOrHold", "WasPressed" },
            input.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
                .Where(m => m is not System.Reflection.MethodInfo { IsSpecialName: true }).Select(m => m.Name).Order());
        var sample = typeof(GameInputSample);
        Assert.True(sample.IsByRefLike);
        Assert.Equal(new[] { "BowFullyDrawn", "Gate", "HeldItem", "HeldKind", "IsHeld", "Player", "Press", "Release" },
            sample.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
                .Where(m => m is not System.Reflection.MethodInfo { IsSpecialName: true } && m is not System.Reflection.ConstructorInfo)
                .Select(m => m.Name).Order());
        Assert.Null(sample.GetProperty("Player")!.SetMethod);
        Assert.Equal(typeof(ActionKind?), sample.GetProperty("HeldKind")!.PropertyType);
        Assert.Equal(typeof(ItemId?), sample.GetProperty("HeldItem")!.PropertyType);
        Assert.Null(sample.GetProperty("HeldItem")!.SetMethod);
        Assert.Equal(typeof(ItemId?), input.GetProperty("HeldItem")!.PropertyType);
        Assert.Null(input.GetProperty("HeldItem")!.SetMethod);
        Assert.Equal(typeof(int?), input.GetProperty("HotbarSlot")!.PropertyType);  // since 0.2.0-dev.33.23
        Assert.Null(input.GetProperty("HotbarSlot")!.SetMethod);
        var invoke = typeof(GameInputHandler).GetMethod("Invoke")!;
        Assert.True(invoke.GetParameters()[0].ParameterType.IsByRef);
        var repeat = input.GetMethod("Repeat")!;
        Assert.Equal(typeof(IDisposable), repeat.ReturnType);
        Assert.True(repeat.GetParameters()[2].IsOptional);
    }

    [Fact]
    public void Available_needs_the_table_the_row_a_client_and_a_local_player()
    {
        Assert.True(GameInput.Available);
        _backend.Features.Remove(GameInput.Capability);
        Assert.False(GameInput.Available);
        _backend.Features.Add(GameInput.Capability);
        FakeBuildingTable.Server();
        Assert.False(GameInput.Available);
    }

    [Fact]
    public void A_dedicated_server_refuses_OnSample_and_Repeat()
    {
        FakeBuildingTable.Server();
        var e = Assert.Throws<InvalidOperationException>(() => GameInput.OnSample((ref GameInputSample s) => { }));
        Assert.Contains("dedicated server", e.Message);
        Assert.Throws<InvalidOperationException>(() => GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(0, FakeGameInputTable.Subscribes + FakeGameInputTable.Repeats);
        Assert.False(GameInput.IsHeld(GameAction.Jump));  // reads never throw
    }

    [Fact]
    public void The_row_off_refuses_and_reads_are_false()
    {
        _backend.Features.Remove(GameInput.Capability);
        Assert.Throws<InvalidOperationException>(() => GameInput.OnSample((ref GameInputSample s) => { }));
        Assert.False(GameInput.WasPressed(GameAction.PrimaryAttack));
        Assert.Equal(0, FakeGameInputTable.Subscribes);
    }

    [Fact]
    public void No_table_refuses_and_reads_are_false()
    {
        NoTable();
        Assert.False(GameInput.Available);
        var e = Assert.Throws<InvalidOperationException>(() => GameInput.Repeat(GameAction.Block, TimeSpan.FromSeconds(1)));
        Assert.Contains("kiln.client.game_input is not here", e.Message);
        Assert.False(GameInput.IsHeld(GameAction.PrimaryAttack));
    }

    [Fact]
    public void Arguments_and_native_refusals()
    {
        Assert.Throws<ArgumentNullException>(() => GameInput.OnSample(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => GameInput.Repeat((GameAction)GameInputNative.ActionCount, TimeSpan.FromMilliseconds(100)));
        FakeGameInputTable.Rc = 5;  // BUFFER_TOO_SMALL
        Assert.Contains("64 subscriptions", Assert.Throws<InvalidOperationException>(() => GameInput.OnSample((ref GameInputSample s) => { })).Message);
        FakeGameInputTable.Rc = 3;  // UNAVAILABLE (a refused install)
        Assert.Throws<InvalidOperationException>(() => GameInput.Repeat(GameAction.Jump, TimeSpan.FromMilliseconds(100)));
        FakeGameInputTable.Rc = 6;  // REVOKED
        Assert.Contains("unloading", Assert.Throws<InvalidOperationException>(() => GameInput.OnSample((ref GameInputSample s) => { })).Message);
        FakeGameInputTable.Rc = 0;
        ModContext.CurrentMod = null;
        Assert.Throws<InvalidOperationException>(() => GameInput.OnSample(StaticHandler));  // no mod in reach
    }

    private static void StaticHandler(ref GameInputSample sample) { }

    // a step's task once it is answered (the fake answers on the test's thread: never a wait)
    private static GameInputResult Done(Task<GameInputResult> t)
    {
        Assert.True(t.IsCompletedSuccessfully);
        return t.GetAwaiter().GetResult();
    }

    [Fact]
    public void IsHeld_and_WasPressed_read_the_last_fresh_sample()
    {
        FakeGameInputTable.Last = new GameInputNative.Sample { Size = 72, Held = 1u << 0 | 1u << 2, Pressed = 1u << 2, Sequence = 9, ClientSession = 3 };
        Assert.True(GameInput.IsHeld(GameAction.PrimaryAttack));
        Assert.True(GameInput.IsHeld(GameAction.Block));
        Assert.False(GameInput.IsHeld(GameAction.Jump));
        Assert.True(GameInput.WasPressed(GameAction.Block));
        Assert.False(GameInput.WasPressed(GameAction.PrimaryAttack));
        Assert.False(GameInput.IsHeld((GameAction)42));
        FakeGameInputTable.Reason = GameInputNative.ReasonStale;
        Assert.False(GameInput.IsHeld(GameAction.PrimaryAttack));
        FakeGameInputTable.Reason = GameInputNative.ReasonNoSample;
        Assert.False(GameInput.WasPressed(GameAction.Block));
        Assert.Equal(72u, FakeGameInputTable.LastSize);
    }

    [Fact]
    public void HeldItem_reads_the_last_fresh_samples_item_and_null_otherwise()
    {
        FakeGameInputTable.Last = new GameInputNative.Sample { Size = 72, HeldItem = 0xbe8b0750, HeldKind = -1, Sequence = 9, ClientSession = 3 };
        Assert.Equal(new ItemId(0xbe8b0750), GameInput.HeldItem);  // any item, also one HeldKind leaves null
        FakeGameInputTable.Last.HeldItem = 0;
        Assert.Null(GameInput.HeldItem);  // nothing in hand
        FakeGameInputTable.Last.HeldItem = 100;
        FakeGameInputTable.Reason = GameInputNative.ReasonStale;
        Assert.Null(GameInput.HeldItem);
        FakeGameInputTable.Reason = GameInputNative.ReasonNoSample;
        Assert.Null(GameInput.HeldItem);
        FakeGameInputTable.Reason = GameInputNative.ReasonNone;
        FakeGameInputTable.Last.Sequence = 0;  // no sample yet
        Assert.Null(GameInput.HeldItem);
        FakeGameInputTable.Last.Sequence = 10;
        Assert.Equal(new ItemId(100), GameInput.HeldItem);
        _backend.Features.Remove(GameInput.Capability);  // the row off: null, never a throw
        Assert.Null(GameInput.HeldItem);
    }

    [Fact]
    public void No_table_reads_no_HeldItem()
    {
        NoTable();
        FakeGameInputTable.Last = new GameInputNative.Sample { Size = 72, HeldItem = 100, Sequence = 9, ClientSession = 3 };
        Assert.Null(GameInput.HeldItem);
    }

    [Fact]
    public void A_handler_reads_its_samples_held_item()
    {
        var seen = new List<ItemId?>();
        using var h = GameInput.OnSample((ref GameInputSample s) => seen.Add(s.HeldItem));
        var sword = FakeGameInputTable.Sample(held: 0, kind: 0, flags: 0);
        sword.HeldItem = 0xbe8b0750;
        FakeGameInputTable.Raise(0, &sword);
        var empty = FakeGameInputTable.Sample(held: 0, kind: -1, flags: 0);
        FakeGameInputTable.Raise(0, &empty);
        Assert.Equal(new ItemId?[] { new ItemId(0xbe8b0750), null }, seen);
        Assert.Null(default(GameInputSample).HeldItem);
    }

    // 0.2.0-dev.33.4: character flight's sink and fast keys press the game's Sneak and Sprint (KILN_GAME_ACTION_SNEAK 6, _SPRINT 7)
    [Fact]
    public void Sneak_and_Sprint_are_actions_a_handler_can_press_and_release()
    {
        Assert.Equal((6, 7), ((int)GameAction.Sneak, (int)GameAction.Sprint));
        Assert.Equal((1u << 6, 1u << 7), (GameInputNative.Bit(GameAction.Sneak), GameInputNative.Bit(GameAction.Sprint)));
        Assert.Equal(0u, GameInputNative.Bit((GameAction)GameInputNative.ActionCount));  // the next number is no action yet
        var held = new List<(bool, bool)>();
        using var h = GameInput.OnSample((ref GameInputSample s) =>
        {
            held.Add((s.IsHeld(GameAction.Sneak), s.IsHeld(GameAction.Sprint)));
            s.Press(GameAction.Sneak);
            s.Press(GameAction.Sprint);
            s.Release(GameAction.Sneak);  // the later call wins
        });
        var sample = FakeGameInputTable.Sample(held: 1u << 7, kind: -1, flags: 0);
        FakeGameInputTable.Raise(0, &sample);
        Assert.Equal([(false, true)], held);
        Assert.Equal(1u << 7, sample.Press);
        Assert.Equal(1u << 6, sample.Release);
    }

    [Fact]
    public void A_handler_sees_its_sample_and_answers_with_Press_and_Release()
    {
        var seen = new List<(EntityId, ActionKind?, bool, bool, bool)>();
        ModContext? during = null;
        using var h = GameInput.OnSample((ref GameInputSample s) =>
        {
            seen.Add((s.Player, s.HeldKind, s.BowFullyDrawn, s.IsHeld(GameAction.PrimaryAttack), s.IsHeld(GameAction.Jump)));
            during = ModContext.CurrentMod;
            s.Press(GameAction.Jump);
            s.Release(GameAction.PrimaryAttack);
            s.Press(GameAction.PrimaryAttack);  // the later call wins
            s.Release(GameAction.Block);
        });
        Assert.Equal(1, FakeGameInputTable.Subscribes);
        Assert.Equal(4343ul, FakeGameInputTable.LastOwner);
        var sample = FakeGameInputTable.Sample(held: 1u << 0, kind: 1, flags: 1);
        FakeGameInputTable.Raise(0, &sample);
        Assert.Equal([(new EntityId(17), (ActionKind?)ActionKind.Bow, true, true, false)], seen);
        Assert.Same(_mod, during);
        Assert.Equal(1u << 4 | 1u << 0, sample.Press);
        Assert.Equal(1u << 2, sample.Release);
        var none = FakeGameInputTable.Sample(held: 0, kind: -1, flags: 0);
        FakeGameInputTable.Raise(0, &none);
        Assert.Null(seen[^1].Item2);
        Assert.False(seen[^1].Item3);
    }

    [Fact]
    public void Press_outside_its_handler_throws_and_a_default_sample_reads_nothing()
    {
        var s = default(GameInputSample);
        Assert.Equal(EntityId.None, s.Player);
        Assert.Null(s.HeldKind);
        Assert.False(s.BowFullyDrawn || s.IsHeld(GameAction.PrimaryAttack));
        try
        {
            s.Press(GameAction.PrimaryAttack);
            Assert.Fail("Press outside a handler did not throw");
        }
        catch (InvalidOperationException)
        {
        }
        Exception? inner = null;
        using var h = GameInput.OnSample((ref GameInputSample x) =>
        {
            try
            {
                x.Press((GameAction)GameInputNative.ActionCount);
            }
            catch (Exception e)
            {
                inner = e;
            }
        });
        var sample = FakeGameInputTable.Sample(held: 0, kind: -1, flags: 0);
        FakeGameInputTable.Raise(0, &sample);
        Assert.IsType<ArgumentOutOfRangeException>(inner);
        Assert.Equal(0u, sample.Press);
    }

    [Fact]
    public void A_handler_ends_with_its_handle_its_mods_unload_or_five_faults()
    {
        var calls = 0;
        var h = GameInput.OnSample((ref GameInputSample s) => calls++);
        var sample = FakeGameInputTable.Sample(held: 0, kind: -1, flags: 0);
        FakeGameInputTable.Raise(0, &sample);
        h.Dispose();
        h.Dispose();
        Assert.Equal([FakeGameInputTable.HandleOf(0)], FakeGameInputTable.Unsubscribed);
        FakeGameInputTable.RaiseStale(0, &sample);  // a call that raced the dispose: ignored, never a freed handle
        Assert.Equal(1, calls);

        var other = HostAccess.CreateContext(new ModInfo("gi-other", "gi-other", "1.0.0", Path.GetTempPath()), 4444, Path.GetTempPath());
        ModContext.CurrentMod = other;
        GameInput.OnSample((ref GameInputSample s) => calls++);
        GameInput.Repeat(GameAction.Jump, TimeSpan.FromMilliseconds(100));
        ModContext.CurrentMod = _mod;
        other.Retire();
        Assert.Equal(3, FakeGameInputTable.Unsubscribed.Count);

        var throws = 0;
        GameInput.OnSample((ref GameInputSample s) =>
        {
            throws++;
            throw new InvalidOperationException("a mod bug");
        });
        var index = FakeGameInputTable.Count - 1;
        for (var i = 0; i < 6; i++) FakeGameInputTable.Raise(index, &sample);
        Assert.Equal(5, throws);
        Assert.Contains(FakeGameInputTable.HandleOf(index), FakeGameInputTable.Unsubscribed);
    }

    [Fact]
    public void Repeat_sends_the_clamped_interval_and_the_action()
    {
        using var a = GameInput.Repeat(GameAction.Block, TimeSpan.FromMilliseconds(10));
        Assert.Equal((2u, 50u, 4343ul), (FakeGameInputTable.LastAction, FakeGameInputTable.LastInterval, FakeGameInputTable.LastOwner));
        using var b = GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromSeconds(2.5));
        Assert.Equal((0u, 2500u), (FakeGameInputTable.LastAction, FakeGameInputTable.LastInterval));
        using var c = GameInput.Repeat(GameAction.Jump, TimeSpan.FromMilliseconds(-5));
        Assert.Equal(50u, FakeGameInputTable.LastInterval);
        using var d = GameInput.Repeat(GameAction.Jump, TimeSpan.FromDays(100));
        Assert.Equal(uint.MaxValue, FakeGameInputTable.LastInterval);
        Assert.Equal(4, FakeGameInputTable.Repeats);
    }

    [Fact]
    public void Repeats_condition_is_the_action_held_by_default_or_whileHeld()
    {
        using var byDefault = GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromMilliseconds(100));
        var held = FakeGameInputTable.Sample(held: 1u << 0, kind: 0, flags: 0);
        var free = FakeGameInputTable.Sample(held: 1u << 4, kind: 0, flags: 0);
        Assert.True(FakeGameInputTable.Ask(0, &held));
        Assert.False(FakeGameInputTable.Ask(0, &free));

        var on = true;
        ModContext? during = null;
        using var custom = GameInput.Repeat(GameAction.Block, TimeSpan.FromMilliseconds(100), () =>
        {
            during = ModContext.CurrentMod;
            return on;
        });
        Assert.True(FakeGameInputTable.Ask(1, &free));
        Assert.Same(_mod, during);
        on = false;
        Assert.False(FakeGameInputTable.Ask(1, &held));

        var faults = 0;
        GameInput.Repeat(GameAction.Jump, TimeSpan.FromMilliseconds(100), () =>
        {
            faults++;
            throw new InvalidOperationException("a mod bug");
        });
        for (var i = 0; i < 5; i++) Assert.False(FakeGameInputTable.Ask(2, &held));
        Assert.Equal(5, faults);
        Assert.Contains(FakeGameInputTable.HandleOf(2), FakeGameInputTable.Unsubscribed);
    }

    [Fact]
    public void A_repeat_ends_with_the_world_of_its_first_sample()
    {
        GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromMilliseconds(100));
        var first = FakeGameInputTable.Sample(held: 1, kind: 0, flags: 0, session: 3);
        Assert.True(FakeGameInputTable.Ask(0, &first));
        Assert.Empty(FakeGameInputTable.Unsubscribed);
        var next = FakeGameInputTable.Sample(held: 1, kind: 0, flags: 0, session: 4);
        Assert.False(FakeGameInputTable.Ask(0, &next));
        Assert.Equal([FakeGameInputTable.HandleOf(0)], FakeGameInputTable.Unsubscribed);
    }

    // ---- v3 (0.2.0-dev.33.18, kiln#351) ----

    [Fact]
    public void The_v3_binding_is_kiln_client_game_input_h_byte_for_byte()
    {
        Assert.Equal(32, sizeof(GameInputNative.Step));
        Assert.Equal(48, sizeof(GameInputNative.Result));
        var st = default(GameInputNative.Step);
        Assert.Equal((4, 8, 12, 16, 20, 24, 28), (Offset(&st, &st.Kind), Offset(&st, &st.Action), Offset(&st, &st.Samples),
            Offset(&st, &st.Flags), Offset(&st, &st.Slot), Offset(&st, &st.StickX), Offset(&st, &st.StickY)));
        var r = default(GameInputNative.Result);
        Assert.Equal((4, 8, 12, 16, 20, 24, 28, 32, 40), (Offset(&r, &r.Status), Offset(&r, &r.Reason), Offset(&r, &r.Gate),
            Offset(&r, &r.Flags), Offset(&r, &r.Samples), Offset(&r, &r.FirstStep), Offset(&r, &r.LastStep),
            Offset(&r, &r.FirstSequence), Offset(&r, &r.LastSequence)));
        // KILN_GAME_STEP_*, KILN_GAME_RESULT_*, KILN_GAME_PLAY_MAX_*, KILN_GAME_INPUT_WHILE_UNFOCUSED, KILN_GAME_ACTION_SPECIAL
        Assert.Equal((1u, 2u, 3u, 4u, 5u, 1u, 2u), (GameInputNative.StepPress, GameInputNative.StepHold, GameInputNative.StepRelease,
            GameInputNative.StepSelect, GameInputNative.StepSelectAmmo, GameInputNative.StepStick, GameInputNative.StepRelative));
        Assert.Equal((1u, 2u, 3u, 1u), (GameInputNative.ResultQueued, GameInputNative.ResultAccepted, GameInputNative.ResultRefused,
            GameInputNative.ResultUnchecked));
        Assert.Equal((16, 36000u), (GameInputNative.MaxSteps, GameInputNative.MaxSamples));
        Assert.Equal((0, 1), ((int)GameInputOptions.None, (int)GameInputOptions.WhileUnfocused));
        Assert.Equal((8, 1u << 8), ((int)GameAction.Special, GameInputNative.Bit(GameAction.Special)));
        // KILN_GAME_INPUT_GATE_* and KILN_GAME_REFUSED_*
        Assert.Equal(new[] { "Open", "NotPlaying", "GameMenu", "KilnUi", "Unfocused", "Unknown" }, Enum.GetNames<GameInputGate>());
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, Enum.GetValues<GameInputGate>().Select(g => (int)g));
        // 0..11 are native's; 12 (NotListed) is Kiln.Ui's own answer, which native reserves and never gives
        Assert.Equal(new[] { "None", "Gate", "Skipped", "Changed", "NoPlayer", "WorldEnded", "Ended", "Unsupported", "Blocked",
            "Down", "NotDown", "Fault", "NotListed" }, Enum.GetNames<GameInputRefusal>());
        Assert.Equal(Enumerable.Range(0, 13), Enum.GetValues<GameInputRefusal>().Select(g => (int)g));
    }

    [Fact]
    public void The_v3_public_surface()
    {
        var player = typeof(GameInputPlayer);
        Assert.True(player.IsSealed && typeof(IDisposable).IsAssignableFrom(player));
        Assert.Empty(player.GetConstructors());
        Assert.Equal(new[] { "Dispose", "Hold", "Hold", "IsHeld", "Options", "Press", "Press", "Release", "SelectAmmo", "SelectSlot",
            "StepAmmo", "StepSlot" },
            player.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
                .Where(m => m is not System.Reflection.MethodInfo { IsSpecialName: true }).Select(m => m.Name).Order());
        Assert.All(player.GetMethods().Where(m => m.Name is "Press" or "Hold" or "Release" or "SelectSlot" or "StepSlot" or "SelectAmmo" or "StepAmmo"),
            m => Assert.Equal(typeof(Task<GameInputResult>), m.ReturnType));
        Assert.Equal(typeof(bool), player.GetMethod("IsHeld")!.ReturnType);  // since 0.2.0-dev.33.23
        var result = typeof(GameInputResult);
        Assert.True(result.IsSealed && typeof(IKilnResult).IsAssignableFrom(result));
        Assert.Empty(result.GetConstructors());
        Assert.All(new[] { "Ok", "Reason", "Refusal", "Gate", "Unchecked", "Samples" }, n => Assert.Null(result.GetProperty(n)!.SetMethod));
        Assert.True(typeof(GameInputOptions).IsDefined(typeof(FlagsAttribute), false));
        Assert.True(typeof(GameInput).GetMethod("Play")!.GetParameters()[0].IsOptional);
    }

    [Fact]
    public void OnSampleWith_WhileUnfocused_subscribes2_and_reads_the_samples_gate()
    {
        using var plain = GameInput.OnSampleWith((ref GameInputSample s) => { }, GameInputOptions.None);
        Assert.Equal((1, 0), (FakeGameInputTable.Subscribes, FakeGameInputTable.Subscribes2));  // None is OnSample itself
        var gates = new List<GameInputGate>();
        using var unfocused = GameInput.OnSampleWith((ref GameInputSample s) =>
        {
            gates.Add(s.Gate);
            s.Press(GameAction.Special);
        }, GameInputOptions.WhileUnfocused);
        Assert.Equal((1, 1u, 4343ul), (FakeGameInputTable.Subscribes2, FakeGameInputTable.LastFlags, FakeGameInputTable.LastOwner));
        var sample = FakeGameInputTable.Sample(held: 0, kind: -1, flags: 0);
        sample.Gate = 4;  // KILN_GAME_INPUT_GATE_UNFOCUSED
        FakeGameInputTable.Raise(1, &sample);
        Assert.Equal([GameInputGate.Unfocused], gates);
        Assert.Equal(1u << 8, sample.Press);
        Assert.Equal(GameInputGate.Unknown, default(GameInputSample).Gate);
        Assert.Throws<ArgumentOutOfRangeException>(() => GameInput.OnSampleWith((ref GameInputSample s) => { }, (GameInputOptions)2));
        Assert.Throws<ArgumentNullException>(() => GameInput.OnSampleWith(null!, GameInputOptions.WhileUnfocused));
        unfocused.Dispose();
        Assert.Equal([FakeGameInputTable.HandleOf(1)], FakeGameInputTable.Unsubscribed);
        // a v2 table (a Kiln before 0.2.0-dev.33.18): no subscribe2, no plays; None still subscribes
        ((GameInputNative.Table*)_backend.Tables[GameInputNative.Service])->Header.Size = GameInputNative.V2Size;
        Assert.Contains("no plays", Assert.Throws<InvalidOperationException>(
            () => GameInput.OnSampleWith((ref GameInputSample s) => { }, GameInputOptions.WhileUnfocused)).Message);
        Assert.Contains("no plays", Assert.Throws<InvalidOperationException>(() => GameInput.Play()).Message);
        using var stillPlain = GameInput.OnSampleWith((ref GameInputSample s) => { }, GameInputOptions.None);
        Assert.True(GameInputNative.HasHold(GameInputNative.Members));
    }

    [Fact]
    public void Play_steps_reach_play_step_byte_for_byte()
    {
        using var player = GameInput.Play(GameInputOptions.WhileUnfocused);
        Assert.Equal((1, 1u, 4343ul), (FakeGameInputTable.Plays, FakeGameInputTable.LastFlags, FakeGameInputTable.LastOwner));
        Assert.Equal(GameInputOptions.WhileUnfocused, player.Options);
        _ = player.Press(GameAction.PrimaryAttack, 3);
        _ = player.Press(GameAction.Dodge, new Vector2(0f, -1f));
        _ = player.Hold(GameAction.Special);
        _ = player.Hold(GameAction.Jump, new Vector2(0.5f, 1f));
        _ = player.Release(GameAction.Special);
        _ = player.SelectSlot(4);
        _ = player.StepSlot(-1);
        _ = player.SelectAmmo(0);
        _ = player.StepAmmo(-2);
        var steps = FakeGameInputTable.Steps.Select(x => x.Step).ToArray();
        Assert.All(steps, x => Assert.Equal(32u, x.Size));
        Assert.Equal((1u, 0u, 3u, 0u), (steps[0].Kind, steps[0].Action, steps[0].Samples, steps[0].Flags));
        Assert.Equal((1u, 3u, 1u, 1u, 0f, -1f), (steps[1].Kind, steps[1].Action, steps[1].Samples, steps[1].Flags, steps[1].StickX, steps[1].StickY));
        Assert.Equal((2u, 8u, 0u, 0u), (steps[2].Kind, steps[2].Action, steps[2].Samples, steps[2].Flags));
        Assert.Equal((2u, 4u, 1u, 0.5f, 1f), (steps[3].Kind, steps[3].Action, steps[3].Flags, steps[3].StickX, steps[3].StickY));
        Assert.Equal((3u, 8u, 0u), (steps[4].Kind, steps[4].Action, steps[4].Flags));
        Assert.Equal((4u, 0u, 0u, 4), (steps[5].Kind, steps[5].Action, steps[5].Flags, steps[5].Slot));
        Assert.Equal((4u, 2u, -1), (steps[6].Kind, steps[6].Flags, steps[6].Slot));
        Assert.Equal((5u, 0u, 0u, 0), (steps[7].Kind, steps[7].Action, steps[7].Flags, steps[7].Slot));
        Assert.Equal((5u, 2u, -2), (steps[8].Kind, steps[8].Flags, steps[8].Slot));
        Assert.All(FakeGameInputTable.Steps, x => Assert.Equal(FakeGameInputTable.HandleOf(0), x.Play));
        Assert.Equal(9, FakeGameInputTable.Steps.Select(x => x.User).Distinct().Count());  // each step its own answer
        // the arguments Kiln.Client checks before native does
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.Press((GameAction)GameInputNative.ActionCount); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.Press(GameAction.Jump, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.Press(GameAction.Jump, 36001); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.Press(GameAction.Dodge, new Vector2(1.5f, 0f)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.Hold(GameAction.Dodge, new Vector2(float.NaN, 0f)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.Release((GameAction)(-1)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.SelectSlot(128); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.SelectSlot(-1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.StepSlot(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.StepSlot(128); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.SelectAmmo(128); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.SelectAmmo(-1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.StepAmmo(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = player.StepAmmo(-129); });
        Assert.Equal(9, FakeGameInputTable.Steps.Count);
    }

    [Fact]
    public void HotbarSlot_is_kiln_tools_hotbar_slot_and_null_where_it_has_none()
    {
        Assert.Null(GameInput.HotbarSlot);  // no kiln.tools (a Kiln without kiln-tools): null, never a throw
        var t = FakeToolsTable.Create();
        _backend.Tables[ToolsHotbarNative.Service] = t;
        FakeToolsTable.Slot = 5;
        Assert.Equal(5, GameInput.HotbarSlot);
        FakeToolsTable.Slot = 15;  // the second bar's last slot
        Assert.Equal(15, GameInput.HotbarSlot);
        FakeToolsTable.Rc = 2;     // NOT_FOUND: no fresh read (no local player, a new world)
        Assert.Null(GameInput.HotbarSlot);
        FakeToolsTable.Rc = 3;     // UNAVAILABLE: no observer (a server, an unqualified client build)
        Assert.Null(GameInput.HotbarSlot);
        FakeToolsTable.Rc = 0;
        FakeToolsTable.Slot = 16;  // never a number past the bar, whatever native says
        Assert.Null(GameInput.HotbarSlot);
        // a kiln.tools before 0.2.0-dev.33.23 ends before hotbar_slot: null, and nothing past its end is read
        FakeToolsTable.Slot = 3;
        ((ToolsHotbarNative.Table*)t)->Header.Size = ToolsHotbarNative.HotbarSlotOffset;
        Assert.Null(GameInput.HotbarSlot);
        ((ToolsHotbarNative.Table*)t)->Header.Size = (uint)sizeof(ToolsHotbarNative.Table);
        Assert.Equal(3, GameInput.HotbarSlot);
        Assert.Equal(6, FakeToolsTable.Calls);  // five reads above and this one: the short table's was never called
    }

    [Fact]
    public void A_player_reads_back_the_actions_it_keeps_down()
    {
        var table = (GameInputNative.Table*)_backend.Tables[GameInputNative.Service];
        using var player = GameInput.Play();
        var other = GameInput.Play();
        Assert.False(player.IsHeld(GameAction.Block));  // a new play keeps nothing down
        FakeGameInputTable.Down[FakeGameInputTable.HandleOf(0)] = GameInputNative.Bit(GameAction.Block) | GameInputNative.Bit(GameAction.Jump);
        FakeGameInputTable.Down[FakeGameInputTable.HandleOf(1)] = GameInputNative.Bit(GameAction.PrimaryAttack);
        Assert.Equal((true, true, false), (player.IsHeld(GameAction.Block), player.IsHeld(GameAction.Jump),
            player.IsHeld(GameAction.PrimaryAttack)));  // another player's hold is not this one's
        Assert.True(other.IsHeld(GameAction.PrimaryAttack));
        Assert.False(player.IsHeld((GameAction)GameInputNative.ActionCount));  // not an action: false, never a throw
        Assert.False(player.IsHeld((GameAction)(-1)));
        // native errors read false: UNAVAILABLE (the row off), NOT_FOUND (the play ended: a revoked owner)
        FakeGameInputTable.HeldRc = 3;
        Assert.False(player.IsHeld(GameAction.Block));
        FakeGameInputTable.HeldRc = 2;
        Assert.False(player.IsHeld(GameAction.Block));
        FakeGameInputTable.HeldRc = 0;
        // a disposed player keeps nothing down
        other.Dispose();
        Assert.False(other.IsHeld(GameAction.PrimaryAttack));
        // a v3 kiln-core (before 0.2.0-dev.33.23): its plays still step, IsHeld reads false (no play_held to ask)
        table->Header.Size = GameInputNative.V3Size;
        Assert.True(GameInputNative.HasPlay(table));
        Assert.False(GameInputNative.HasPlayHeld(table));
        Assert.False(player.IsHeld(GameAction.Block));
        _ = player.Press(GameAction.Jump);
        Assert.Single(FakeGameInputTable.Steps);
        table->Header.Size = (uint)sizeof(GameInputNative.Table);
        Assert.True(GameInputNative.HasPlayHeld(table));
        Assert.True(player.IsHeld(GameAction.Block));
    }

    [Fact]
    public void The_game_s_own_input_reads_every_holder()
    {
        var table = (GameInputNative.Table*)_backend.Tables[GameInputNative.Service];
        FakeGameInputTable.InGame = GameInputNative.Bit(GameAction.Block) | GameInputNative.Bit(GameAction.Jump);
        Assert.Equal((true, true, false), (GameInput.IsHeldInGame(GameAction.Block), GameInput.IsHeldInGame(GameAction.Jump),
            GameInput.IsHeldInGame(GameAction.PrimaryAttack)));
        Assert.False(GameInput.IsHeldInGame((GameAction)31));  // not an action: false, never a throw
        FakeGameInputTable.HeldRc = 3;  // the row off
        Assert.False(GameInput.IsHeldInGame(GameAction.Block));
        FakeGameInputTable.HeldRc = 0;
        // a v4 kiln-core: its plays still answer play_held, held_in_game reads false
        table->Header.Size = GameInputNative.V4Size;
        Assert.True(GameInputNative.HasPlayHeld(table));
        Assert.False(GameInputNative.HasHeldInGame(table));
        Assert.False(GameInput.IsHeldInGame(GameAction.Block));
        table->Header.Size = (uint)sizeof(GameInputNative.Table);
        Assert.True(GameInput.IsHeldInGame(GameAction.Block));
    }

    [Fact]
    public void Each_step_is_answered_once_by_its_own_result()
    {
        using var player = GameInput.Play();
        Assert.Equal(0u, FakeGameInputTable.LastFlags);
        var press = player.Press(GameAction.PrimaryAttack);
        var hold = player.Hold(GameAction.Block);
        Assert.False(press.IsCompleted || hold.IsCompleted);
        FakeGameInputTable.Decide(0, new GameInputNative.Result { Size = 48, Status = 2, Gate = 0, Samples = 2, Flags = 1 });
        Assert.True(press.IsCompletedSuccessfully);
        Assert.Equal((true, (string?)null, GameInputRefusal.None, true, 2), (Done(press).Ok, Done(press).Reason, Done(press).Refusal,
            Done(press).Unchecked, Done(press).Samples));
        FakeGameInputTable.Decide(0, new GameInputNative.Result { Size = 48, Status = 3, Reason = 1 });  // a second answer: ignored
        FakeGameInputTable.Decide(1, new GameInputNative.Result { Size = 48, Status = 3, Reason = 1, Gate = 2, Samples = 30 });
        Assert.Equal((false, GameInputRefusal.Gate, GameInputGate.GameMenu, false, 30), (Done(hold).Ok, Done(hold).Refusal,
            Done(hold).Gate, Done(hold).Unchecked, Done(hold).Samples));
        Assert.Equal("a game screen has the input", Done(hold).Reason);
        IKilnResult r = Done(hold);
        Assert.False(r.Ok);
        // refused at once: no done comes, the task is already answered
        FakeGameInputTable.Now = new GameInputNative.Result { Size = 48, Status = 3, Reason = 7, Gate = 0 };
        var special = player.Press(GameAction.Special);
        Assert.True(special.IsCompletedSuccessfully);
        Assert.Equal((GameInputRefusal.Unsupported, "not on this game build"), (Done(special).Refusal, Done(special).Reason));
        FakeGameInputTable.Now = new GameInputNative.Result { Size = 48, Status = 3, Reason = 4, Gate = 1 };
        Assert.Equal((GameInputRefusal.NoPlayer, GameInputGate.NotPlaying), (Done(player.SelectSlot(0)).Refusal, Done(player.SelectSlot(0)).Gate));
        FakeGameInputTable.Now = default;
        // a reason this Kiln.Client does not know reads Fault, never an undefined value
        var odd = player.Release(GameAction.Block);
        FakeGameInputTable.Decide(FakeGameInputTable.Steps.Count - 1, new GameInputNative.Result { Size = 48, Status = 3, Reason = 99, Gate = 77 });
        Assert.Equal((GameInputRefusal.Fault, GameInputGate.Unknown), (Done(odd).Refusal, Done(odd).Gate));
        // the native errors
        FakeGameInputTable.StepRc = 5;  // BUFFER_TOO_SMALL: 16 unfinished steps
        Assert.Contains("16 unfinished steps", Assert.Throws<InvalidOperationException>(() => { _ = player.Press(GameAction.Jump); }).Message);
        FakeGameInputTable.StepRc = 2;  // NOT_FOUND: the play ended (the owner revoked)
        Assert.Equal(GameInputRefusal.Ended, Done(player.Press(GameAction.Jump)).Refusal);
        FakeGameInputTable.StepRc = 1;  // INVALID_ARGUMENT: a kiln-core older than the step does not know its kind
        Assert.Equal(GameInputRefusal.Unsupported, player.SelectAmmo(1).Result.Refusal);
        Assert.Equal(GameInputRefusal.Unsupported, player.StepAmmo(1).Result.Refusal);
        Assert.Throws<InvalidOperationException>(() => { _ = player.SelectSlot(1); });
        FakeGameInputTable.StepRc = 3;  // UNAVAILABLE
        Assert.Throws<InvalidOperationException>(() => { _ = player.Press(GameAction.Jump); });
        FakeGameInputTable.StepRc = 0;
    }

    [Fact]
    public void Dispose_or_the_mods_unload_ends_the_play_and_answers_what_is_open()
    {
        var player = GameInput.Play();
        var hold = player.Hold(GameAction.PrimaryAttack);
        player.Dispose();
        player.Dispose();
        Assert.Equal([FakeGameInputTable.HandleOf(0)], FakeGameInputTable.Unsubscribed);
        Assert.Equal(GameInputRefusal.Ended, Done(hold).Refusal);  // native answered it ENDED before unsubscribe returned
        Assert.Throws<ObjectDisposedException>(() => { _ = player.Press(GameAction.Jump); });

        // a revoked owner's play ends without answers: Kiln.Client answers what is still open
        FakeGameInputTable.AnswerOnUnsubscribe = false;
        var other = HostAccess.CreateContext(new ModInfo("gi-play", "gi-play", "1.0.0", Path.GetTempPath()), 4545, Path.GetTempPath());
        ModContext.CurrentMod = other;
        var theirs = GameInput.Play();
        ModContext.CurrentMod = _mod;
        var open = theirs.Hold(GameAction.Block);
        var mine = GameInput.Play();
        var kept = mine.Hold(GameAction.Jump);
        other.Retire();
        Assert.Equal(GameInputRefusal.Ended, Done(open).Refusal);
        Assert.Equal("the player ended first", Done(open).Reason);
        Assert.False(kept.IsCompleted);  // another mod's player is not touched
        Assert.Contains(FakeGameInputTable.HandleOf(1), FakeGameInputTable.Unsubscribed);
        Assert.DoesNotContain(FakeGameInputTable.HandleOf(2), FakeGameInputTable.Unsubscribed);
        Assert.Throws<ObjectDisposedException>(() => { _ = theirs.Press(GameAction.Jump); });
        mine.Dispose();
        Assert.Equal(GameInputRefusal.Ended, Done(kept).Refusal);
    }

    [Fact]
    public void A_player_dropped_without_Dispose_is_ended_by_its_finalizer()
    {
        // nothing Kiln.Client keeps (its list of players for the mod's unload, the steps waiting for their answer) holds
        // the player: the garbage collector finalizes it and the hold goes up, as Dispose does
        var hold = DroppedPlayersHold();
        for (var i = 0; i < 10 && !hold.IsCompleted; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.Equal([FakeGameInputTable.HandleOf(0)], FakeGameInputTable.Unsubscribed);
        Assert.Equal(GameInputRefusal.Ended, Done(hold).Refusal);
        // a disposed player ends once: a collection after Dispose unsubscribes nothing again
        var kept = GameInput.Play();
        kept.Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.Equal([FakeGameInputTable.HandleOf(0), FakeGameInputTable.HandleOf(1)], FakeGameInputTable.Unsubscribed);
    }

    // the player lives only in here: once this returns, only its step's answer is left
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<GameInputResult> DroppedPlayersHold() => GameInput.Play().Hold(GameAction.Block);

    [Fact]
    public void Play_refuses_as_OnSample_does()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => GameInput.Play((GameInputOptions)4));
        FakeGameInputTable.Rc = 5;
        Assert.Contains("64 subscriptions", Assert.Throws<InvalidOperationException>(() => GameInput.Play()).Message);
        FakeGameInputTable.Rc = 6;
        Assert.Contains("unloading", Assert.Throws<InvalidOperationException>(() => GameInput.Play()).Message);
        FakeGameInputTable.Rc = 3;
        Assert.Contains("unavailable", Assert.Throws<InvalidOperationException>(() => GameInput.Play()).Message);
        FakeGameInputTable.Rc = 0;
        _backend.Features.Remove(GameInput.Capability);
        Assert.Throws<InvalidOperationException>(() => GameInput.Play());
        _backend.Features.Add(GameInput.Capability);
        ModContext.CurrentMod = null;
        Assert.Contains("mod", Assert.Throws<InvalidOperationException>(() => GameInput.Play()).Message);
        ModContext.CurrentMod = _mod;
        FakeBuildingTable.Server();
        Assert.Contains("dedicated server", Assert.Throws<InvalidOperationException>(() => GameInput.Play()).Message);
        Assert.Equal(0, FakeGameInputTable.Plays);
    }
}

/// <summary>A fake kiln.client.game_input v4 table (kiln_client_game_input.h). Subscriptions are kept so a test can call
/// them as the native dispatch does (on the test's thread, which stands for the game's main thread).</summary>
internal static unsafe class FakeGameInputTable
{
    public static GameInputNative.Sample Last;
    public static uint Reason, LastSize, LastAction, LastInterval, LastFlags;
    public static GameInputNative.HoldSpec LastHold;
    public static ulong LastOwner;
    public static int Rc, Subscribes, Repeats, Subscribes2, Plays, StepRc, HeldRc;
    public static readonly Dictionary<ulong, uint> Down = [];  // play_held's answer, by play
    public static GameInputNative.Result Now;          // play_step's out_now: Status 0 = QUEUED
    public static bool AnswerOnUnsubscribe = true;     // unsubscribe of a play answers its open steps ENDED (native does)
    public static readonly List<(ulong Play, GameInputNative.Step Step, nint User)> Steps = [];
    private static readonly HashSet<int> Answered = [];
    public static readonly List<ulong> Unsubscribed = [];
    private static readonly List<(ulong Handle, nint Fn, nint Cond, nint User)> Subs = [];
    private static ulong _next;

    public static int Count => Subs.Count;
    public static ulong HandleOf(int index) => Subs[index].Handle;

    public static void Reset()
    {
        Last = default;
        Reason = LastSize = LastAction = LastInterval = 0;
        LastHold = default;
        LastOwner = 0;
        Rc = Subscribes = Repeats = Subscribes2 = Plays = StepRc = HeldRc = 0;
        Down.Clear();
        InGame = 0;
        LastFlags = 0;
        Now = default;
        AnswerOnUnsubscribe = true;
        Steps.Clear();
        Answered.Clear();
        Unsubscribed.Clear();
        Subs.Clear();
    }

    public static GameInputNative.Sample Sample(uint held, int kind, uint flags, uint session = 3) =>
        new() { Size = 72, Player = 17, ClientSession = session, Held = held, HeldKind = kind, Flags = flags, Sequence = 1 };

    public static nint Create()
    {
        var t = (GameInputNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(GameInputNative.Table));
        t->Header.Size = (uint)sizeof(GameInputNative.Table);
        t->Header.Version = 1;
        t->Last = &LastFn;
        t->Subscribe = &SubscribeFn;
        t->Repeat = &RepeatFn;
        t->Unsubscribe = &UnsubscribeFn;
        t->Hold = &HoldFn;
        t->Subscribe2 = &Subscribe2Fn;
        t->Play = &PlayFn;
        t->PlayStep = &PlayStepFn;
        t->PlayHeld = &PlayHeldFn;
        t->HeldInGame = &HeldInGameFn;
        t->ReadMovement = &MovementFn;
        t->TapOrHold = &TapOrHoldFn;
        return (nint)t;
    }

    // A play's step is decided: its done, as kiln.client.game_input calls it (once; a second call stands for a stray one).
    public static void Decide(int step, GameInputNative.Result r)
    {
        var (play, _, user) = Steps[step];
        Answered.Add(step);
        var done = (delegate* unmanaged[Cdecl]<GameInputNative.Result*, void*, void>)Subs.Find(s => s.Handle == play).Fn;
        done(&r, (void*)user);
    }

    // The native dispatch: a live subscription's fn, as kiln.client.game_input calls it.
    public static void Raise(int index, GameInputNative.Sample* s)
    {
        var sub = Subs[index];
        if (Unsubscribed.Contains(sub.Handle)) return;
        ((delegate* unmanaged[Cdecl]<GameInputNative.Sample*, void*, void>)sub.Fn)(s, (void*)sub.User);
    }

    // A call that was already on its way when the handle was disposed (the handle's GCHandle may be gone): the managed
    // side must ignore it without touching freed memory. The fake passes a null user, as a freed handle resolves to none.
    public static void RaiseStale(int index, GameInputNative.Sample* s) =>
        ((delegate* unmanaged[Cdecl]<GameInputNative.Sample*, void*, void>)Subs[index].Fn)(s, null);

    public static bool Ask(int index, GameInputNative.Sample* s)
    {
        var sub = Subs[index];
        if (Unsubscribed.Contains(sub.Handle)) return false;
        return ((delegate* unmanaged[Cdecl]<GameInputNative.Sample*, void*, byte>)sub.Cond)(s, (void*)sub.User) != 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int LastFn(GameInputNative.Sample* out_, uint* reason)
    {
        LastSize = out_->Size;
        if (out_->Size < 72) return 1;
        *out_ = Last;
        out_->Size = 72;
        if (reason != null) *reason = Reason;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeFn(ulong owner, delegate* unmanaged[Cdecl]<GameInputNative.Sample*, void*, void> fn, void* user, ulong* out_)
    {
        LastOwner = owner;
        *out_ = 0;
        if (Rc != 0) return Rc;
        Subscribes++;
        *out_ = ++_next;
        Subs.Add((*out_, (nint)fn, 0, (nint)user));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RepeatFn(ulong owner, uint action, uint interval, delegate* unmanaged[Cdecl]<GameInputNative.Sample*, void*, byte> cond,
                                void* user, ulong* out_)
    {
        LastOwner = owner;
        LastAction = action;
        LastInterval = interval;
        *out_ = 0;
        if (Rc != 0) return Rc;
        Repeats++;
        *out_ = ++_next;
        Subs.Add((*out_, 0, (nint)cond, (nint)user));
        return 0;
    }

    public static GameInputNative.TapHoldSpec LastTapHold;
    public static GameInputNative.Movement MovementNow;

    public static void Decision(int index, uint decision)
    {
        var sub = Subs[index];
        if (Unsubscribed.Contains(sub.Handle)) return;
        var s = new GameInputNative.Sample { Size = 72, ClientSession = 3, Sequence = 1 };
        ((delegate* unmanaged[Cdecl]<uint, GameInputNative.Sample*, void*, void>)sub.Fn)(decision, &s, (void*)sub.User);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TapOrHoldFn(ulong owner, GameInputNative.TapHoldSpec* cfg,
                                   delegate* unmanaged[Cdecl]<GameInputNative.Sample*, void*, byte> cond,
                                   delegate* unmanaged[Cdecl]<uint, GameInputNative.Sample*, void*, void> decided, void* user, ulong* out_)
    {
        LastOwner = owner;
        LastTapHold = *cfg;
        *out_ = 0;
        if (Rc != 0) return Rc;
        *out_ = ++_next;
        Subs.Add((*out_, (nint)decided, (nint)cond, (nint)user));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MovementFn(GameInputNative.Movement* out_)
    {
        if (Rc != 0) return Rc;
        *out_ = MovementNow;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HoldFn(ulong owner, GameInputNative.HoldSpec* hold, ulong* out_)
    {
        LastOwner = owner;
        LastHold = *hold;
        *out_ = 0;
        if (Rc != 0) return Rc;
        *out_ = ++_next;
        Subs.Add((*out_, 0, 0, 0));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int UnsubscribeFn(ulong handle)
    {
        if (Unsubscribed.Contains(handle) || !Subs.Exists(s => s.Handle == handle)) return 2;
        Unsubscribed.Add(handle);
        if (AnswerOnUnsubscribe)
            for (var i = 0; i < Steps.Count; i++)
                if (Steps[i].Play == handle && !Answered.Contains(i))
                    Decide(i, new GameInputNative.Result { Size = 48, Status = 3, Reason = 6 });  // ENDED
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe2Fn(ulong owner, uint flags, delegate* unmanaged[Cdecl]<GameInputNative.Sample*, void*, void> fn, void* user,
                                    ulong* out_)
    {
        LastOwner = owner;
        LastFlags = flags;
        *out_ = 0;
        if (Rc != 0) return Rc;
        Subscribes2++;
        *out_ = ++_next;
        Subs.Add((*out_, (nint)fn, 0, (nint)user));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayFn(ulong owner, uint flags, delegate* unmanaged[Cdecl]<GameInputNative.Result*, void*, void> done, ulong* out_)
    {
        LastOwner = owner;
        LastFlags = flags;
        *out_ = 0;
        if (Rc != 0) return Rc;
        Plays++;
        *out_ = ++_next;
        Subs.Add((*out_, (nint)done, 0, 0));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayStepFn(ulong play, GameInputNative.Step* step, void* user, GameInputNative.Result* now)
    {
        if (step->Size < 32 || now->Size < 48) return 1;
        if (StepRc != 0) return StepRc;
        if (Unsubscribed.Contains(play) || !Subs.Exists(s => s.Handle == play)) return 2;
        if (Now.Status != 0)
        {
            *now = Now;  // refused at once: no done for it
            return 0;
        }
        Steps.Add((play, *step, (nint)user));
        now->Status = 1;  // QUEUED
        return 0;
    }

    public static uint InGame;

    // held_in_game (v5): what the game gets, 0 on every error
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HeldInGameFn(uint* outHeld)
    {
        if (outHeld == null) return 1;
        *outHeld = 0;
        if (HeldRc != 0) return HeldRc;
        *outHeld = InGame;
        return 0;
    }

    // play_held (v4): what the play keeps down, 0 on every error, as native does
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayHeldFn(ulong play, uint* outDown)
    {
        if (outDown == null) return 1;
        *outDown = 0;
        if (HeldRc != 0) return HeldRc;
        if (Unsubscribed.Contains(play) || !Subs.Exists(s => s.Handle == play)) return 2;
        *outDown = Down.GetValueOrDefault(play);
        return 0;
    }
}

/// <summary>A fake kiln.tools (kiln_tools.h) with only hotbar_slot (since 0.2.0-dev.33.23): what Kiln.Client reads.</summary>
internal static unsafe class FakeToolsTable
{
    public static uint Slot;
    public static int Rc, Calls;

    public static nint Create()
    {
        Slot = 0;
        Rc = Calls = 0;
        var t = (ToolsHotbarNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ToolsHotbarNative.Table));
        t->Header.Size = (uint)sizeof(ToolsHotbarNative.Table);
        t->Header.Version = 1;
        t->HotbarSlot = &HotbarSlotFn;
        return (nint)t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HotbarSlotFn(uint* outSlot)
    {
        Calls++;
        if (outSlot == null) return 1;
        *outSlot = uint.MaxValue;
        if (Rc != 0) return Rc;
        *outSlot = Slot;
        return 0;
    }
}
