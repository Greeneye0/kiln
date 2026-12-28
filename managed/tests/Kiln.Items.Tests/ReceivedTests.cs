// SPDX-License-Identifier: MIT
// Items received and moves like a pickup (0.2.0-dev.32.11) offline, over made-up kiln.items tables: the layouts the
// managed mirrors share with the C headers, what MoveOptions.AsPickup hands kiln.items (and refuses itself on an older
// one), and the event built from a native row. The hook and the arming are native/services/items/tests/move_test.cpp
// ("received"), the rule received_test.cpp; the game's side is the lane's lab. 0.2.0-dev.32.12: the v3 rows' source origin
// (who made a World row's source) and Items.SourceOriginsAvailable; the record and its check are kiln.spawn's
// native/services/spawn/tests/origin_test.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

// swaps Items' table for a made-up one: never at the same time as another test that does
[Collection("items table")]
public sealed unsafe class ReceivedTests : IDisposable
{
    private sealed class Backend(params string[] features) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => features.Contains(name);
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private static int _calls;
    private static int _listenVersion;
    private static uint _listenSize;
    private static ItemsNative.MoveRequest _last;
    private static uint _reserved;
    private static byte _available;
    private static uint _reserved2;
    private static string _detail = "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Move(ulong owner, ItemsNative.MoveRequest* request,
        delegate* unmanaged[Cdecl]<ItemsNative.MoveResult*, void*, void> callback, void* user, ulong* ticket)
    {
        _calls++;
        _last = *request;
        return ItemsNative.InvalidArgument;  // completes at once: the request is what these tests look at
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status2(ItemsNative.Status2* s)
    {
        s->Moves = 1;
        s->Reserved = _reserved;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReceivedStatus(ReceivedNative.Status* s)
    {
        s->Available = _available;
        s->Reserved2 = _reserved2;
        var bytes = System.Text.Encoding.UTF8.GetBytes(_detail);
        for (var i = 0; i < bytes.Length && i < 159; i++) s->Detail[i] = bytes[i];
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Listen(ulong owner, delegate* unmanaged[Cdecl]<ReceivedNative.Row*, uint, void*, void> fn, void* user, ulong* handle)
    {
        _listenVersion = 1;
        _listenSize = (uint)sizeof(ReceivedNative.Row);
        *handle = 1;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int End(ulong handle) => ItemsNative.Ok;

    private static readonly BindingFlags Statics = BindingFlags.Static | BindingFlags.NonPublic;
    private readonly FieldInfo[] _fields = new[] { "_table", "_v3" }.Select(n => typeof(Items).GetField(n, Statics)!).ToArray();
    private readonly object?[] _previous;
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ItemsNative.TableV3* _t;
    private readonly ReceivedNative.Table* _r;

    private static readonly EntityId Chest = new(5000), Player = new(3);
    private static readonly SlotId ChestSlot = SlotId.Of(new EntityId(5001), 2);

    public ReceivedTests()
    {
        _previous = _fields.Select(f => f.GetValue(null)).ToArray();
        _t = (ItemsNative.TableV3*)NativeMemory.AllocZeroed((nuint)sizeof(ItemsNative.TableV3));
        _t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ItemsNative.TableV3), Version = 3 };
        _t->Move = &Move;
        _t->GetStatus2 = &Status2;
        _fields[0].SetValue(null, Pointer.Box(_t, typeof(ItemsNative.Table*)));
        _fields[1].SetValue(null, null);
        _r = (ReceivedNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ReceivedNative.Table));
        _r->Header = new ServiceHeader { Size = (uint)sizeof(ReceivedNative.Table), Version = 1 };
        _r->Listen = &Listen;
        _r->End = &End;
        _r->GetStatus = &ReceivedStatus;
        ReceivedNative.UseForTests(_r);
        Kiln.Backend.Current = new Backend("items.move", "items.move.pickup", "items.received", "items.instances");
        (_calls, _reserved, _available, _detail, _last) = (0, ItemsNative.HasCheckedMove | ItemsNative.HasPickupMove, 1, "", default);
        _reserved2 = 0;
    }

    public void Dispose()
    {
        Kiln.Backend.Current = _was;
        for (var i = 0; i < _fields.Length; i++) _fields[i].SetValue(null, _previous[i]);
        ReceivedNative.ResetForTests();
        NativeMemory.Free(_t);
        NativeMemory.Free(_r);
    }

    [Fact]
    public void The_mirrors_have_the_headers_layouts()
    {
        // kiln_items_received.h: KilnItemsReceived 72 bytes, KilnItemsReceivedStatus 216, the table 32 on x64;
        // kiln_items.h: KILN_ITEMS_MOVE_AS_PICKUP 0x20, KILN_ITEMS_HAS_PICKUP_MOVE 0x04
        Assert.Equal((72, 216, 32), (sizeof(ReceivedNative.Row), sizeof(ReceivedNative.Status), sizeof(ReceivedNative.Table)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ReceivedNative.Row>(nameof(ReceivedNative.Row.Slot)));
        Assert.Equal(32, (int)Marshal.OffsetOf<ReceivedNative.Row>(nameof(ReceivedNative.Row.Source)));
        Assert.Equal(40, (int)Marshal.OffsetOf<ReceivedNative.Row>(nameof(ReceivedNative.Row.Level)));
        Assert.Equal(48, (int)Marshal.OffsetOf<ReceivedNative.Row>(nameof(ReceivedNative.Row.Owner)));
        Assert.Equal(64, (int)Marshal.OffsetOf<ReceivedNative.Row>(nameof(ReceivedNative.Row.Step)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ReceivedNative.Status>(nameof(ReceivedNative.Status.Commits)));
        Assert.Equal(56, (int)Marshal.OffsetOf<ReceivedNative.Status>("Detail"));
        Assert.Equal((0x20u, 0x04u, 16), (ItemsNative.MoveAsPickup, ItemsNative.HasPickupMove, (int)MoveOptions.AsPickup));
    }

    [Fact]
    public void AsPickup_sends_the_flag_and_a_plain_move_does_not()
    {
        Assert.True(Items.PickupMovesAvailable);
        _ = Items.Move(Chest, ChestSlot, Player, 3, MoveOptions.AsPickup).Result;
        Assert.Equal(1, _calls);
        Assert.Equal(ItemsNative.MoveAsPickup, _last.Flags & ItemsNative.MoveAsPickup);
        Assert.Equal((3u, Chest.Value, Player.Value), (_last.Count, _last.From, _last.To));
        _ = Items.Move(Chest, ChestSlot, Player).Result;
        Assert.Equal(2, _calls);
        Assert.Equal(0u, _last.Flags & ItemsNative.MoveAsPickup);
        _ = Items.MoveAll(Chest, Player, MoveOptions.AsPickup | MoveOptions.ActionBar).Result;
        Assert.Equal(ItemsNative.MoveAsPickup | ItemsNative.MoveActionBar, _last.Flags);
    }

    [Fact]
    public void AsPickup_on_an_older_kiln_items_is_unavailable_and_never_sent()
    {
        _reserved = ItemsNative.HasCheckedMove;  // kiln.items before 0.2.0-dev.32.11: no pickup bit, and its move refuses the flag
        Assert.True(Items.MovesAvailable);
        Assert.False(Items.PickupMovesAvailable);
        var r = Items.Move(Chest, ChestSlot, Player, 0, MoveOptions.AsPickup).Result;
        Assert.Equal(ItemsStatus.Unavailable, r.Status);
        Assert.Contains("update Kiln", r.Message);
        Assert.Equal(0, _calls);
        // the capability row off (this game build): the same, never sent
        _reserved = ItemsNative.HasPickupMove;
        Kiln.Backend.Current = new Backend("items.move");
        Assert.False(Items.PickupMovesAvailable);
        Assert.Equal(ItemsStatus.Unavailable, Items.QuickStack(Chest, Player, MoveOptions.AsPickup).Result.Status);
        Assert.Equal(0, _calls);
    }

    [Fact]
    public void ReceivedEventsAvailable_follows_the_capability_and_kiln_items_received()
    {
        Assert.True(Items.ReceivedEventsAvailable);
        _available = 0;
        Assert.False(Items.ReceivedEventsAvailable);
        _available = 1;
        ReceivedNative.UseForTests(null);  // an older kiln-items.dll: no table
        Assert.False(Items.ReceivedEventsAvailable);
        ReceivedNative.UseForTests(_r);
        Kiln.Backend.Current = new Backend("items.move");
        Assert.False(Items.ReceivedEventsAvailable);
    }

    private static ReceivedNative.Row Row(uint kind, uint flags, uint pide = 0, ulong owner = 0, ushort level = 0, byte rarity = 0xFF) => new()
    {
        Player = 3, Item = 0x43108313, Count = 1, Kind = kind, Slot = SlotId.Of(new EntityId(3), 4).Value, Pide = pide,
        Source = kind == ReceivedNative.KindCreated ? 0u : 5000u, Flags = flags, Level = level, Rarity = rarity, Owner = owner, Step = 77,
    };

    [Fact]
    public void A_gear_row_becomes_an_event_with_its_item_entity_level_and_rarity()
    {
        var mods = new ItemsReceived.ModNames();
        var e = ItemsReceived.Of(Row(ReceivedNative.KindInventory, ReceivedNative.FlagGear | ReceivedNative.FlagLevel | ReceivedNative.FlagPickup,
            pide: 2543, level: 20, rarity: 3), mods);
        Assert.Equal((Player, new ItemId(0x43108313), 1, ReceivedKind.Inventory, new EntityId(5000)), (e.Player, e.Item, e.Count, e.Kind, e.Source));
        Assert.Equal(new EntityId(2543), e.ItemEntity);
        Assert.Equal(ItemInstanceRef.None, e.Ref);  // stamp 0: items.instances off for this row
        Assert.Equal((20, ItemRarity.Epic), (e.Level, e.Rarity));
        Assert.True(e.Pickup);
        Assert.Null(e.Mod);  // the game did it (no BY_KILN)
        Assert.Equal(SlotId.Of(new EntityId(3), 4), e.Slot);
        Assert.Equal(77ul, e.Step);
        // the name: this test's made-up table has no catalog functions, so ask without a kiln.items table (Kiln's shipped
        // names, else one made from the id): never null or empty
        _fields[0].SetValue(null, null);
        _fields[1].SetValue(null, null);
        Assert.False(string.IsNullOrEmpty(e.DisplayName));
        Assert.Contains("received 1 x", e.ToString());
    }

    [Fact]
    public void A_plain_row_has_no_item_entity_level_or_rarity_and_Kiln_rows_name_kiln()
    {
        var mods = new ItemsReceived.ModNames();
        var plain = ItemsReceived.Of(Row(ReceivedNative.KindCreated, ReceivedNative.FlagByKiln | ReceivedNative.FlagLevel, level: 9, rarity: 1), mods);
        Assert.Equal(EntityId.None, plain.ItemEntity);
        Assert.Null(plain.Level);
        Assert.Null(plain.Rarity);
        Assert.Equal(ReceivedKind.Created, plain.Kind);
        Assert.Equal(EntityId.None, plain.Source);
        Assert.Equal("kiln", plain.Mod);  // owner 0: Kiln's own work
        Assert.Equal("kiln", mods.Of(0xDEAD));  // an owner no loaded mod has (a native plugin)
        var odd = ItemsReceived.Of(Row(9, ReceivedNative.FlagGear, pide: 7, rarity: 9), mods);
        Assert.Equal(ReceivedKind.Unknown, odd.Kind);  // a code this Kiln does not know
        Assert.Null(odd.Level);  // no LEVEL flag: not read
        Assert.Null(odd.Rarity);
    }

    // ---- v3 (0.2.0-dev.32.12): who made a World row's source ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListenV3(ulong owner, uint size, delegate* unmanaged[Cdecl]<ReceivedNative.RowV3*, uint, void*, void> fn, void* user,
        ulong* handle)
    {
        _listenVersion = 3;
        _listenSize = size;
        *handle = 3;
        return size == (uint)sizeof(ReceivedNative.RowV3) ? ItemsNative.Ok : ItemsNative.InvalidArgument;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListenV2(ulong owner, uint size, delegate* unmanaged[Cdecl]<ReceivedNative.RowV2*, uint, void*, void> fn,
        void* user, ulong* handle)
    {
        _listenVersion = 2;
        _listenSize = size;
        *handle = 2;
        return size == (uint)sizeof(ReceivedNative.RowV2) ? ItemsNative.Ok : ItemsNative.InvalidArgument;
    }

    [Fact]
    public void The_event_has_no_shipped_public_constructor_to_break()
    {
        Assert.Empty(typeof(ItemsReceivedEvent).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Single(typeof(ItemsReceivedEvent).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public void Subscription_uses_v3_or_falls_back_to_the_shipped_v2_and_v1_signatures()
    {
        var table = new ReceivedNative.TableV3
        {
            V2 = new ReceivedNative.TableV2 { V1 = *_r, ListenV2 = &ListenV2 },
            ListenV3 = &ListenV3,
        };
        var type = typeof(ItemsReceived);
        var listener = type.GetField("_listener", Statics)!;
        var failed = type.GetField("_failed", Statics)!;
        var sync = type.GetMethod("Sync", Statics)!;
        var wasListener = listener.GetValue(null);
        var wasFailed = failed.GetValue(null);
        using var sub = Events.On<ItemsReceivedEvent>(_ => { });
        try
        {
            ReceivedNative.UseForTests(&table.V2.V1);
            foreach (var version in new[] { 3, 2, 1 })
            {
                table.V2.V1.Header = new ServiceHeader
                {
                    Size = version == 3 ? (uint)sizeof(ReceivedNative.TableV3)
                        : version == 2 ? (uint)sizeof(ReceivedNative.TableV2) : (uint)sizeof(ReceivedNative.Table),
                    Version = (uint)version,
                };
                listener.SetValue(null, 0UL);
                failed.SetValue(null, false);
                _listenVersion = 0;
                sync.Invoke(null, new object[] { 1UL });
                Assert.Equal(version, _listenVersion);
                Assert.Equal(version == 3 ? 184u : version == 2 ? 96u : 72u, _listenSize);
                Assert.Equal((ulong)version, listener.GetValue(null));
                Assert.False((bool)failed.GetValue(null)!);
            }
            table.V2.V1.Header.Size = (uint)sizeof(ReceivedNative.TableV3);
            table.ListenV3 = null;  // large enough, but no v3 function: v2 is still usable
            listener.SetValue(null, 0UL);
            sync.Invoke(null, new object[] { 1UL });
            Assert.Equal(2, _listenVersion);
        }
        finally
        {
            listener.SetValue(null, wasListener);
            failed.SetValue(null, wasFailed);
            ReceivedNative.UseForTests(_r);
        }
    }

    private static ReceivedNative.RowV3 RowV3(uint kind, uint origin, string mod, ulong owner = 0)
    {
        var r = new ReceivedNative.RowV3
        {
            V2 = new ReceivedNative.RowV2 { Row = Row(kind, ReceivedNative.FlagPickup) },
            SourceOrigin = origin, SourceOwner = owner, SourceStamp = (3ul << 60) | 1_000_000_000_042ul,
        };
        var bytes = System.Text.Encoding.UTF8.GetBytes(mod);
        for (var i = 0; i < bytes.Length && i < 64; i++) r.SourceMod[i] = bytes[i];
        return r;
    }

    [Fact]
    public void The_v3_mirrors_have_the_headers_layouts()
    {
        // kiln_items_received.h v3: KilnItemsReceivedV3 184 bytes (source_origin 96, source_owner 104, source_stamp 112,
        // source_mod 120), the table 48 (listen_v3 at 40); KILN_RECEIVED_ORIGIN_* 0/1/2, KILN_RECEIVED_HAS_SOURCE_ORIGIN 0x1
        Assert.Equal((184, 48), (sizeof(ReceivedNative.RowV3), sizeof(ReceivedNative.TableV3)));
        Assert.Equal(96, (int)Marshal.OffsetOf<ReceivedNative.RowV3>(nameof(ReceivedNative.RowV3.SourceOrigin)));
        Assert.Equal(104, (int)Marshal.OffsetOf<ReceivedNative.RowV3>(nameof(ReceivedNative.RowV3.SourceOwner)));
        Assert.Equal(112, (int)Marshal.OffsetOf<ReceivedNative.RowV3>(nameof(ReceivedNative.RowV3.SourceStamp)));
        Assert.Equal(120, (int)Marshal.OffsetOf<ReceivedNative.RowV3>("SourceMod"));
        Assert.Equal(40, (int)Marshal.OffsetOf<ReceivedNative.TableV3>(nameof(ReceivedNative.TableV3.ListenV3)));
        Assert.Equal((0u, 1u, 2u, 1u), (ReceivedNative.OriginUnknown, ReceivedNative.OriginGame, ReceivedNative.OriginMod,
            ReceivedNative.StatusHasSourceOrigin));
        Assert.Equal((0, 1, 2), ((int)SourceOrigin.Unknown, (int)SourceOrigin.Game, (int)SourceOrigin.Mod));
    }

    [Fact]
    public void A_v3_World_row_names_the_mod_whose_spawn_made_its_source_and_anything_else_is_Unknown()
    {
        var mods = new ItemsReceived.ModNames();
        var picked = ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginMod, "auto.loot.test"), mods);
        Assert.Equal((ReceivedKind.World, new EntityId(5000), true), (picked.Kind, picked.Source, picked.Pickup));
        Assert.Equal((SourceOrigin.Mod, "auto.loot.test"), (picked.SourceOrigin, picked.SourceMod));
        Assert.Null(picked.Mod);  // the game's pickup moved it (no BY_KILN): Mod is whose Kiln call moved it, not the spawn's
        Assert.Equal("emf:loot_rain", ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginMod, "emf:loot_rain", 91), mods).SourceMod);
        // the spawn named no mod: its owner's mod, else "kiln" (an owner no loaded mod has, or none)
        Assert.Equal("kiln", ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginMod, "", 0xDEAD), mods).SourceMod);
        Assert.Equal("kiln", ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginMod, ""), mods).SourceMod);
        // a mod id that fills the 64 bytes without its NUL: read up to 64, never past
        Assert.Equal(new string('m', 64), ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginMod, new string('m', 70)), mods).SourceMod);
        // Game is reserved (this Kiln never says it); a later one may: it reads as Game, with no mod
        var game = ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginGame, "x"), mods);
        Assert.Equal((SourceOrigin.Game, (string?)null), (game.SourceOrigin, game.SourceMod));
        // Unknown, and a code this Kiln does not know
        foreach (var code in new[] { ReceivedNative.OriginUnknown, 9u })
        {
            var e = ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, code, "x"), mods);
            Assert.Equal((SourceOrigin.Unknown, (string?)null), (e.SourceOrigin, e.SourceMod));
        }
        // a row that is not World never carries one
        foreach (var kind in new[] { ReceivedNative.KindInventory, ReceivedNative.KindCreated, ReceivedNative.KindUnknown, 9u })
        {
            var e = ItemsReceived.Of(RowV3(kind, ReceivedNative.OriginMod, "x"), mods);
            Assert.Equal((SourceOrigin.Unknown, (string?)null), (e.SourceOrigin, e.SourceMod));
        }
        // v2 and v1 rows (an older kiln-items.dll): Unknown
        Assert.Equal(SourceOrigin.Unknown, ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginMod, "x").V2, mods).SourceOrigin);
        Assert.Equal(SourceOrigin.Unknown, ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginMod, "x").V2.Row, mods).SourceOrigin);
        // the text for logs (the name without a kiln.items table: Kiln's shipped names, else one made from the id)
        _fields[0].SetValue(null, null);
        _fields[1].SetValue(null, null);
        Assert.Contains("source spawned by auto.loot.test", picked.ToString());
        Assert.DoesNotContain("source", ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginUnknown, ""), mods).ToString());
    }

    [Fact]
    public void SourceOriginsAvailable_needs_the_v3_table_and_its_status_bit()
    {
        var r = (ReceivedNative.TableV3*)NativeMemory.AllocZeroed((nuint)sizeof(ReceivedNative.TableV3));
        try
        {
            r->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ReceivedNative.TableV3), Version = 3 };
            r->V2.V1.Listen = &Listen;
            r->V2.V1.End = &End;
            r->V2.V1.GetStatus = &ReceivedStatus;
            r->ListenV3 = &ListenV3;
            ReceivedNative.UseForTests(&r->V2.V1);
            Assert.True(ReceivedNative.V3 == r);
            Assert.True(Items.ReceivedEventsAvailable);
            Assert.False(Items.SourceOriginsAvailable);  // no bit: no kiln.spawn with origin, or it cannot check entities here
            _reserved2 = ReceivedNative.StatusHasSourceOrigin;
            Assert.True(Items.SourceOriginsAvailable);
            _available = 0;
            Assert.False(Items.SourceOriginsAvailable);  // received events off
            _available = 1;
            r->V2.V1.Header.Size = (uint)sizeof(ReceivedNative.TableV2);  // a 32.11 kiln-items.dll: no listen_v3
            Assert.True(ReceivedNative.V3 == null);
            Assert.False(Items.SourceOriginsAvailable);
            ReceivedNative.UseForTests(_r);  // a v1 table
            Assert.True(ReceivedNative.V3 == null);
            Assert.False(Items.SourceOriginsAvailable);
        }
        finally
        {
            ReceivedNative.UseForTests(_r);
            NativeMemory.Free(r);
        }
    }

    // ---- v5 (1.0.0): the fresh reward an item is ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ListenV5(ulong owner, uint size, delegate* unmanaged[Cdecl]<ReceivedNative.RowV5*, uint, void*, void> fn, void* user,
        ulong* handle)
    {
        _listenVersion = 5;
        _listenSize = size;
        *handle = 5;
        return size == (uint)sizeof(ReceivedNative.RowV5) ? ItemsNative.Ok : ItemsNative.InvalidArgument;
    }

    private static ReceivedNative.RowV5 RowV5(uint kind, ulong reward, uint source, uint flags) =>
        new() { V3 = RowV3(kind, ReceivedNative.OriginUnknown, ""), Reward = reward, RewardSource = source, RewardFlags = flags };

    [Fact]
    public void The_v5_mirrors_have_the_headers_layouts()
    {
        // kiln_items_received.h v5: KilnItemsReceivedV5 200 bytes (reward 184, reward_source 192, reward_flags 196), the table 64
        Assert.Equal((200, 64), (sizeof(ReceivedNative.RowV5), sizeof(ReceivedNative.TableV5)));
        Assert.Equal(184, (int)Marshal.OffsetOf<ReceivedNative.RowV5>(nameof(ReceivedNative.RowV5.Reward)));
        Assert.Equal(192, (int)Marshal.OffsetOf<ReceivedNative.RowV5>(nameof(ReceivedNative.RowV5.RewardSource)));
        Assert.Equal(196, (int)Marshal.OffsetOf<ReceivedNative.RowV5>(nameof(ReceivedNative.RowV5.RewardFlags)));
        Assert.Equal((4u, 1u), (ReceivedNative.StatusHasRewards, ReceivedNative.RewardGround));
    }

    [Fact]
    public void A_fresh_reward_is_told_from_a_pick_up()
    {
        var mods = new ItemsReceived.ModNames();
        var crop = ItemsReceived.Of(RowV5(ReceivedNative.KindWorld, 42, (uint)GatherSource.Plant, 0), mods);
        Assert.Equal((true, 42ul, GatherSource.Plant, false), (crop.Fresh, crop.RewardId, crop.RewardSource, crop.RewardFromGround));
        var log = ItemsReceived.Of(RowV5(ReceivedNative.KindWorld, 43, (uint)GatherSource.Node, ReceivedNative.RewardGround), mods);
        Assert.Equal((true, 43ul, GatherSource.Node, true), (log.Fresh, log.RewardId, log.RewardSource, log.RewardFromGround));
        var dug = ItemsReceived.Of(RowV5(ReceivedNative.KindCreated, 44, (uint)GatherSource.Terrain, 0), mods);
        Assert.Equal((ReceivedKind.Created, true, GatherSource.Terrain), (dug.Kind, dug.Fresh, dug.RewardSource));
        // dropped and picked up again: a row without a reward, whatever else it says
        var again = ItemsReceived.Of(RowV5(ReceivedNative.KindWorld, 0, (uint)GatherSource.Node, ReceivedNative.RewardGround), mods);
        Assert.Equal((false, 0ul, GatherSource.None, false), (again.Fresh, again.RewardId, again.RewardSource, again.RewardFromGround));
        // a source this Kiln does not know: still a fresh reward
        var later = ItemsReceived.Of(RowV5(ReceivedNative.KindWorld, 45, 99, 0), mods);
        Assert.Equal((true, GatherSource.None), (later.Fresh, later.RewardSource));
        // an older kiln-items.dll's row
        Assert.False(ItemsReceived.Of(RowV3(ReceivedNative.KindWorld, ReceivedNative.OriginUnknown, ""), mods).Fresh);
        _fields[0].SetValue(null, null);  // names without this test's table
        _fields[1].SetValue(null, null);
        Assert.Contains("fresh from Node (reward 43, off the ground)", log.ToString());
        Assert.DoesNotContain("fresh", again.ToString());
    }

    [Fact]
    public void The_v5_table_is_preferred_and_its_bit_says_whether_rewards_are_named()
    {
        var table = new ReceivedNative.TableV5();
        table.V4.V3.V2 = new ReceivedNative.TableV2 { V1 = *_r, ListenV2 = &ListenV2 };
        table.V4.V3.ListenV3 = &ListenV3;
        table.ListenV5 = &ListenV5;
        table.V4.V3.V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ReceivedNative.TableV5), Version = 5 };
        var listener = typeof(ItemsReceived).GetField("_listener", Statics)!;
        var failed = typeof(ItemsReceived).GetField("_failed", Statics)!;
        var (wasListener, wasFailed) = (listener.GetValue(null), failed.GetValue(null));
        using var sub = Events.On<ItemsReceivedEvent>(_ => { });
        try
        {
            ReceivedNative.UseForTests(&table.V4.V3.V2.V1);
            listener.SetValue(null, 0UL);
            failed.SetValue(null, false);
            typeof(ItemsReceived).GetMethod("Sync", Statics)!.Invoke(null, new object[] { 1UL });
            Assert.Equal((5, 200u, 5ul), (_listenVersion, _listenSize, (ulong)listener.GetValue(null)!));

            Assert.False(Items.FreshRewardsAvailable);  // items.gathering is off on this build
            _reserved2 = ReceivedNative.StatusHasRewards;
            Assert.True(Items.FreshRewardsAvailable);
            table.V4.V3.V2.V1.Header.Size = (uint)sizeof(ReceivedNative.TableV4);  // an older kiln-items.dll
            Assert.False(Items.FreshRewardsAvailable);
        }
        finally
        {
            listener.SetValue(null, wasListener);
            failed.SetValue(null, wasFailed);
            ReceivedNative.UseForTests(_r);
        }
    }
}
