// SPDX-License-Identifier: MIT
// 1.0 late calls of Kiln.Items' server members: code of a mod that already unloaded (its own thread, a timer or an await that resumed after it) refills, writes water, gives, takes,
// scales gear, keeps stacks and sets tool wear: nothing happens, nothing is kept for the gone mod and nothing throws. The
// retired instance's own call makes 0.2.0-dev.33.23's checks and throws, then does nothing. Its gives, takes, water writes and
// saved gear values act, as in 33.23: a player's items are not lost. Kiln's own call with no mod on the thread stays Kiln's, also under a
// gone mod's flow. Over a made-up kiln.items table that records what reaches it.
using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

[Collection("items table")]
public sealed unsafe class ItemsLateCallTests : IDisposable
{
    private sealed class Backend(Thread tick) : IKilnBackend
    {
        public readonly List<string> Logged = [];
        public string Version => "test";
        public bool IsTickThread => Thread.CurrentThread == tick;
        public bool HasFeature(string name) => true;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (Logged) Logged.Add(text);
        }
    }

    private sealed class Keeper : IGearKeeper
    {
        public readonly Dictionary<ItemInstanceRef, GearKept> Kept = [];
        public GearKept? Of(ItemInstanceRef item) => Kept.GetValueOrDefault(item);

        public bool Store(ItemInstanceRef item, GearKept? kept)
        {
            if (kept is null) Kept.Remove(item);
            else Kept[item] = kept;
            return true;
        }
    }

    private static readonly List<string> Calls = [];
    private static ulong _nextHandle;

    private static void Call(string what)
    {
        lock (Calls) Calls.Add(what);
    }

    // The gives, takes and water writes kiln.items has accepted and not yet answered.
    private static readonly List<(nint Done, nint User)> Waiting = [];
    private static readonly List<(nint Done, nint User)> WaitingWater = [];

    private static void Accept(delegate* unmanaged[Cdecl]<ItemsNative.Result*, void*, void> cb, void* user)
    {
        lock (Calls) Waiting.Add(((nint)cb, (nint)user));
    }

    private static void Complete()
    {
        (nint Done, nint User)[] all, water;
        lock (Calls)
        {
            all = [.. Waiting];
            water = [.. WaitingWater];
            Waiting.Clear();
            WaitingWater.Clear();
        }
        foreach (var (done, user) in water)
        {
            var result = new ItemsNative.FuelResult { Status = (int)ItemsStatus.Done };
            ((delegate* unmanaged[Cdecl]<ItemsNative.FuelResult*, void*, void>)done)(&result, (void*)user);
        }
        foreach (var (done, user) in all)
        {
            var result = new ItemsNative.Result { Status = (int)ItemsStatus.Done };
            ((delegate* unmanaged[Cdecl]<ItemsNative.Result*, void*, void>)done)(&result, (void*)user);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Give(ulong owner, ItemsNative.Request* r, delegate* unmanaged[Cdecl]<ItemsNative.Result*, void*, void> cb, void* user, ulong* ticket)
    {
        Call($"give {owner}");
        Accept(cb, user);
        *ticket = ++_nextHandle;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Take(ulong owner, ItemsNative.Request* r, delegate* unmanaged[Cdecl]<ItemsNative.Result*, void*, void> cb, void* user, ulong* ticket)
    {
        Call($"take {owner}");
        Accept(cb, user);
        *ticket = ++_nextHandle;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cancel(ulong ticket) => ItemsNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Fuel(ulong owner, ItemsNative.FuelRequest* r, delegate* unmanaged[Cdecl]<ItemsNative.FuelResult*, void*, void> cb, void* user, ulong* ticket)
    {
        Call($"fuel {owner} {r->Flags:x}");
        lock (Calls) WaitingWater.Add(((nint)cb, (nint)user));
        *ticket = ++_nextHandle;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FuelKeepAdd(ulong owner, ItemsNative.FuelRequest* r, delegate* unmanaged[Cdecl]<ulong, ItemsNative.FuelChange*, uint, void*, void> cb,
        void* user, ulong* handle)
    {
        Call($"keep {owner}");
        *handle = ++_nextHandle;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FuelKeepEnd(ulong handle)
    {
        Call("keep end");
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RuleAdd(ulong owner, ItemsNative.TransferRule* r, ulong* handle)
    {
        Call($"rule {owner}");
        *handle = ++_nextHandle;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RuleEnd(ulong handle)
    {
        Call("rule end");
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status2(ItemsNative.Status2* s)
    {
        s->TransferHooks = 1;
        s->Moves = 1;
        s->Reserved = ItemsNative.HasCheckedTake;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ScaleSet(ItemsNative.GearScale* s)
    {
        Call("scale");
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ScaleRead(uint entity, uint stamp, ItemsNative.GearScale* s)
    {
        s->Power = s->Armor = 1;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ItemCount() => 0;  // no catalog: a name is unknown

    private static readonly BindingFlags Statics = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private readonly List<(FieldInfo Field, object? Was)> _restore = [];
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly IGearKeeper? _keeperBefore = GearKeep.Keeper;
    private readonly ModContext? _modBefore = ModContext.CurrentMod;
    private readonly ItemsNative.TableV8* _table;
    private readonly Backend _backend = new(Thread.CurrentThread);
    private readonly Keeper _keeper = new();

    private static readonly EntityId Player = new(11), Can = new(17881);
    private static readonly ItemId Sword = new(0x1234);
    private static readonly ItemInstanceRef Blade = new(new EntityRef(new EntityId(5000), IdentitySources.Stamp(EntitySourceOrder.Items, 7)), Sword);
    private static readonly InventorySlot Plain = new(new SlotId(5), Sword, 1, EntityId.None, 0, null, InventoryCategory.Generic, 0, false, false, false, 0);

    public ItemsLateCallTests()
    {
        _table = (ItemsNative.TableV8*)NativeMemory.AllocZeroed((nuint)sizeof(ItemsNative.TableV8));
        var v3 = (ItemsNative.TableV3*)_table;
        v3->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ItemsNative.TableV8), Version = ItemsNative.Version };
        v3->V2.V1.Give = &Give;
        v3->V2.V1.Take = &Take;
        v3->V2.V1.Cancel = &Cancel;
        v3->V2.V1.ItemCount = &ItemCount;
        v3->V2.Fuel = &Fuel;
        v3->V2.FuelKeep = &FuelKeepAdd;
        v3->V2.FuelKeepEnd = &FuelKeepEnd;
        // never called here: a table with no Move has no transfer functions at all
        v3->Move = (delegate* unmanaged[Cdecl]<ulong, ItemsNative.MoveRequest*,
            delegate* unmanaged[Cdecl]<ItemsNative.MoveResult*, void*, void>, void*, ulong*, int>)(nint)1;
        v3->TransferRuleAdd = &RuleAdd;
        v3->TransferEnd = &RuleEnd;
        v3->GetStatus2 = &Status2;
        _table->GearScaleSet = &ScaleSet;
        _table->GearScaleRead = &ScaleRead;
        Swap("_table", Pointer.Box(_table, typeof(ItemsNative.Table*)));
        Swap("_v2", null);
        Swap("_v3", null);
        Swap("_v8", null);
        Kiln.Backend.Current = _backend;
        GearKeep.Keeper = _keeper;
        ModContext.CurrentMod = null;
        lock (Calls)
        {
            Calls.Clear();
            Waiting.Clear();
            WaitingWater.Clear();
        }
    }

    private void Swap(string field, object? value)
    {
        var f = typeof(Items).GetField(field, Statics)!;
        _restore.Add((f, f.GetValue(null)));
        f.SetValue(null, value);
    }

    public void Dispose()
    {
        Complete();  // what a test left open would stay in the service's static tables, for the counts of the next test
        ModContext.CurrentMod = _modBefore;
        GearKeep.Keeper = _keeperBefore;
        Kiln.Backend.Current = _was;
        foreach (var (f, was) in Enumerable.Reverse(_restore)) f.SetValue(null, was);
        NativeMemory.Free(_table);
    }

    private static ModContext Mod(string id, ulong owner) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), owner, ".");

    // What the calls could change: what reached kiln.items, and what the service keeps (per static table, its count).
    private static string State()
    {
        lock (Calls)
            return $"{string.Join(";", Calls)} | items {Count(typeof(Items), "InFlight")} watched {Count(typeof(Items), "Watched")}" +
                   $" | fuel {Count(typeof(Items.Fuel), "InFlight")} watched {Count(typeof(Items.Fuel), "Watched")} keeps {Count(typeof(Items.Fuel), "Keeps")}";
    }

    private static int Count(Type owner, string field)
    {
        var value = owner.GetField(field, Statics)!.GetValue(null)!;
        return (int)value.GetType().GetProperty("Count")!.GetValue(value)!;
    }

    /// <summary>The four shapes of a late call: the dead instance on the tick and on a worker, and no mod under its flow on a
    /// worker and on the tick (an await resumed there). <paramref name="late"/>: the answers with no mod on the thread;
    /// <paramref name="retiredOnTick"/>: the dead instance's own call on the tick; on a worker it throws 33.23's tick refusal
    /// when <paramref name="tickOnly"/>.</summary>
    private void Late(ModContext mod, Func<string> call, string late, string retiredOnTick, bool tickOnly = true)
    {
        mod.Retire();
        var before = State();
        Assert.Equal(retiredOnTick, Under(mod, mod, call));
        Assert.Equal(before, State());
        Assert.Equal(late, Under(mod, null, call));  // an await resumed inside a tick: no mod on it
        Assert.Equal(before, State());
        string? onWorker = null;
        LateCalls.LateCall(mod, () => onWorker = Try(call), State, LateCallShapes.NullUnderFlow);
        Assert.Equal(late, onWorker);
        LateCalls.LateCall(mod, () => onWorker = Try(call), State, LateCallShapes.DeadOnWorker);
        Assert.Equal(tickOnly ? Thrown : retiredOnTick, onWorker);
    }

    private const string Thrown = "throws tick thread";

    [Fact]
    public void Late_contents_subscriptions_stop_before_validation_on_any_thread()
    {
        Late(Mod("late-contents", 811), () =>
        {
            using var sub = Items.OnContentsChanged(Guid.Empty, static _ => { });
            return Assert.IsType<EventSubscription>(sub).Active ? "active" : "inert";
        }, "inert", "inert", tickOnly: false);
    }

    private static string Try(Func<string> call)
    {
        try { return call(); }
        catch (InvalidOperationException e) when (e.Message.Contains("tick thread", StringComparison.Ordinal)) { return Thrown; }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    private static string Under(ModContext? flow, ModContext? mod, Func<string> call)
    {
        var outer = ModContext.CurrentMod;
        var previous = ModAttribution.Enter(flow);
        ModContext.CurrentMod = mod;
        try { return Try(call); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    // a faulted task throws here what it holds (33.23's tick refusal of an async member)
    private static string Answer(Task<ItemsResult> t) =>
        !t.IsCompleted ? "pending" : Answer(t.GetAwaiter().GetResult().Status, t.GetAwaiter().GetResult().Message);

    private static string Answer(Task<FuelResult> t) =>
        !t.IsCompleted ? "pending" : Answer(t.GetAwaiter().GetResult().Status, t.GetAwaiter().GetResult().Message);

    private static string Answer(ItemsStatus status, string message) =>
        status == ItemsStatus.Unavailable ? $"{status} unloaded {message.Contains("unloaded")}" : $"{status}";

    private static string Dropped(Task<GiveOrDropResult> t) =>
        !t.IsCompleted ? "pending" : $"dropped {t.GetAwaiter().GetResult().Dropped} ok {t.GetAwaiter().GetResult().Ok}";

    private const string Nothing = "Unavailable unloaded True";

    // The late shapes (no mod on the thread, under the gone mod's flow: an await resumed inside a tick, its own thread) and
    // the dead instance on a worker (33.23's tick refusal), where the dead instance's own call on the tick still acts.
    private void LateOnly(ModContext mod, Func<string> call, string late)
    {
        mod.Retire();
        var before = State();
        Assert.Equal(late, Under(mod, null, call));
        Assert.Equal(before, State());
        string? onWorker = null;
        LateCalls.LateCall(mod, () => onWorker = Try(call), State, LateCallShapes.NullUnderFlow);
        Assert.Equal(late, onWorker);
        LateCalls.LateCall(mod, () => onWorker = Try(call), State, LateCallShapes.DeadOnWorker);
        Assert.Equal(Thrown, onWorker);
    }

    // ---- water ----

    [Fact]
    public void A_late_refill_is_an_inert_keep_and_no_native_refill()
    {
        Func<string> Keep(Func<FuelKeep> make) => () =>
        {
            var keep = make();
            keep.Refilled += _ => { };
            keep.Dispose();
            return $"keep active {keep.Active}";
        };
        Late(Mod("late-refill", 81), Keep(() => Items.Fuel.Refill(Player, FuelRefill.Full)), "keep active False", "keep active False");
        Late(Mod("late-keepfull", 82), Keep(() => Items.Fuel.KeepFull(Player)), "keep active False", "keep active False");
    }

    [Fact]
    public void The_retired_refill_keeps_its_argument_checks()
    {
        var mod = Mod("retired-refill", 83);
        mod.Retire();
        Assert.StartsWith("ArgumentNullException", Under(mod, mod, () => Items.Fuel.Refill(Player, null!).ToString()!));
        Assert.StartsWith("ArgumentException: no entity", Under(mod, mod, () => Items.Fuel.Refill(EntityId.None, FuelRefill.Full).ToString()!));
        Assert.Equal("", State().Split('|')[0].Trim());
    }

    private static (string Name, Func<Task<FuelResult>> Call)[] WaterWrites() =>
    [
        ("set", () => Items.Fuel.Set(Can, 10)), ("add", () => Items.Fuel.Add(Can, 10)), ("fill", () => Items.Fuel.Fill(Can)),
        ("fillall", () => Items.Fuel.FillAll(Player)), ("setall", () => Items.Fuel.SetAll(Player, 10)),
        ("filleach", () => Items.Fuel.FillAll(Player, [Sword])),
    ];

    [Fact]
    public void A_late_water_write_reaches_nothing_and_answers_unavailable()
    {
        ulong owner = 90;
        foreach (var (name, call) in WaterWrites())
            LateOnly(Mod("late-water-" + name, ++owner), () => Answer(call()), Nothing);
    }

    [Fact]
    public void The_retired_water_write_keeps_its_argument_checks()
    {
        var mod = Mod("retired-water", 98);
        mod.Retire();
        Assert.Equal("Invalid", Under(mod, mod, () => Answer(Items.Fuel.Fill(EntityId.None))));
        Assert.Equal("", State().Split('|')[0].Trim());
    }

    // The water a mod puts back as it unloads reaches kiln.items, as in 33.23 and as its gives do: Kiln's revoke does not
    // redo it. Nothing here keeps the unloaded mod for it.
    [Fact]
    public void The_retired_instances_water_writes_act_as_before()
    {
        var mod = Mod("retired-water-acts", 99);
        mod.Retire();
        foreach (var (name, call) in WaterWrites())
            Assert.Equal((name, "pending"), (name, Under(mod, mod, () => Answer(call()))));
        lock (Calls) Assert.Equal(6, Calls.Count(c => c.StartsWith("fuel 99 ", StringComparison.Ordinal)));
        Assert.Equal(0, Count(typeof(Items.Fuel), "Watched"));
        Complete();
        Assert.Equal(0, Count(typeof(Items.Fuel), "InFlight"));
    }

    // One FillAll over several items asks once per item. A mod that unloads between two of them fills no more.
    [Fact]
    public void A_fill_of_several_items_stops_at_the_unload()
    {
        var mod = Mod("half-filled", 100);
        Task<FuelResult>? all = null;
        Under(mod, mod, () => { all = Items.Fuel.FillAll(Player, [Sword, new ItemId(0x5678)]); return ""; });
        mod.Retire();
        Assert.Equal(Nothing, Under(mod, null, () => Answer(Items.Fuel.FillFor(mod, Player, new ItemId(0x5678), false, first: false))));
        lock (Calls) Assert.Single(Calls, c => c.StartsWith("fuel ", StringComparison.Ordinal));
        Assert.False(all!.IsCompletedSuccessfully);
    }

    [Fact]
    public void A_live_mods_refill_goes_with_the_mod_and_a_kiln_one_stays_kilns()
    {
        var mod = Mod("live-refill", 84);
        var keep = (FuelKeep?)null;
        Under(mod, mod, () => { keep = Items.Fuel.Refill(Player, FuelRefill.Full); return ""; });
        Assert.True(keep!.Active);
        Assert.Equal("live-refill", keep.Origin);
        mod.Retire();
        Assert.False(keep.Active);
        Assert.Equal(0, Count(typeof(Items.Fuel), "Keeps"));

        // Kiln's own call (Kiln.Rules' water rule) with no mod on the thread and no gone flow is Kiln's.
        using var kiln = Items.Fuel.Refill(Player, FuelRefill.Full);
        Assert.True(kiln.Active);
        Assert.Equal("kiln", kiln.Origin);
    }

    // A member called from a method of its own service's module, so that its calling assembly is a Kiln service's.
    private static object? AsKilns(Type service, string member, params object?[] args)
    {
        var method = service.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == member && m.GetParameters().Length == args.Length);
        var call = new DynamicMethod("kiln" + member, typeof(object), [typeof(object[])], service.Module, skipVisibility: true);
        var il = call.GetILGenerator();
        var parameters = method.GetParameters();
        for (var i = 0; i < parameters.Length; i++)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Unbox_Any, parameters[i].ParameterType);  // for a reference type: a cast
        }
        il.Emit(OpCodes.Call, method);
        if (method.ReturnType.IsValueType) il.Emit(OpCodes.Box, method.ReturnType);
        il.Emit(OpCodes.Ret);
        return call.CreateDelegate<Func<object?[], object?>>()(args);
    }

    // Kiln's own call with no mod on the thread stays Kiln's, also under a gone mod's flow (a Kiln service's work that started
    // in a mod's flow).
    [Fact]
    public void A_kiln_services_call_under_a_gone_mods_flow_is_kilns()
    {
        var gone = Mod("late-trap", 170);
        gone.Retire();
        FuelKeep? keep = null;
        TransferRule? rule = null;
        Assert.Equal("pending", Under(gone, null, () => Answer((Task<FuelResult>)AsKilns(typeof(Items.Fuel), "Fill", Can, false)!)));
        Assert.Equal("", Under(gone, null, () =>
        {
            keep = (FuelKeep)AsKilns(typeof(Items.Fuel), "Refill", Player, FuelRefill.Full, ItemId.None, true)!;
            rule = (TransferRule)AsKilns(typeof(Items.Transfers), "Keep", SlotId.Of(Can, 1), TransferKinds.Any)!;
            return "";
        }));
        Assert.True(keep!.Active);
        Assert.True(rule!.IsActive);
        Assert.Contains("fuel 0", State());
        Assert.Contains("keep 0", State());
        Assert.Contains("rule 0", State());
        keep.Dispose();
        rule.Dispose();
    }

    // ---- give and take ----

    private static (string Name, Func<Task<ItemsResult>> Call)[] Transactions() =>
    [
        ("give", () => Items.Give(Player, Sword, 1)), ("recipe", () => Items.GiveRecipeResult(Player, 7)),
        ("take", () => Items.Take(Player, Sword, 1)), ("takeslot", () => Items.TakeSlot(Player, Plain)),
        ("takechecked", () => Items.TakeChecked(Player, Plain)),
    ];

    [Fact]
    public void A_late_give_or_take_reaches_nothing_and_answers_unavailable()
    {
        ulong owner = 100;
        foreach (var (name, call) in Transactions())
            LateOnly(Mod("late-" + name, ++owner), () => Answer(call()), Nothing);
        LateOnly(Mod("late-giveordrop", ++owner), () => Dropped(Items.GiveOrDrop(Player, Sword, 3)), "dropped 0 ok False");
        // a name no item has: the late shapes answer before the lookup
        var named = Mod("late-named", ++owner);
        named.Retire();
        Assert.Equal(Nothing, Under(named, null, () => Answer(Items.Give(Player, "no_such_item"))));
        // the lookup, reached: with no item list read it cannot say that the name does not exist (33.35, GiveByNameTests)
        Assert.Equal("Unavailable unloaded False", Under(named, named, () => Answer(Items.Give(Player, "no_such_item"))));
        // Replace: the late shapes answer before any check
        var replaced = Mod("late-replace", ++owner);
        replaced.Retire();
        Assert.Equal(Nothing, Under(replaced, null, () => Answer(Items.Replace(Player, Blade, Sword))));
        Assert.Equal(Nothing, Under(replaced, null, () => Answer(Items.ReplaceStack(Player, Plain, Sword))));
    }

    [Fact]
    public void The_retired_give_keeps_its_argument_checks()
    {
        var mod = Mod("retired-give", 110);
        mod.Retire();
        Assert.Equal("Invalid", Under(mod, mod, () => Answer(Items.Give(Player, Sword, 0))));
        Assert.Equal("Invalid", Under(mod, mod, () => Answer(Items.Give(EntityId.None, Sword))));
        Assert.StartsWith("ArgumentOutOfRangeException",
            Under(mod, mod, () => Items.GiveOrDrop(Player, Sword, 0).GetAwaiter().GetResult().ToString()));
    }

    // What a mod hands back or takes back as it unloads reaches kiln.items under its own owner, as in 33.23: Kiln's revoke
    // does not redo it, so refusing it could lose a player's items.
    [Fact]
    public void The_retired_instances_give_and_take_act_as_before()
    {
        var mod = Mod("retired-acts", 115);
        mod.Retire();
        foreach (var (name, call) in Transactions())
            Assert.Equal((name, "pending"), (name, Under(mod, mod, () => Answer(call()))));
        Assert.Equal("pending", Under(mod, mod, () => Dropped(Items.GiveOrDrop(Player, Sword, 3))));
        lock (Calls) Assert.Equal(6, Calls.Count(c => c.EndsWith(" 115", StringComparison.Ordinal)));
        Assert.Equal(0, Count(typeof(Items), "Watched"));
        Complete();
        Assert.Equal(0, Count(typeof(Items), "InFlight"));
    }

    [Fact]
    public void A_live_mods_transaction_is_tracked_under_it_and_goes_with_it()
    {
        var mod = Mod("live-give", 111);
        var pending = Under(mod, mod, () => Answer(Items.Give(Player, Sword)));
        Assert.Equal("pending", pending);
        Assert.Equal(1, Count(typeof(Items), "InFlight"));
        mod.Retire();
        Assert.Equal(0, Count(typeof(Items), "InFlight"));
        Assert.Equal(0, Count(typeof(Items), "Watched"));
    }

    // ---- gear multipliers (saved) ----

    [Fact]
    public void A_late_gear_scale_writes_nothing_and_answers_ModUnloaded()
    {
        var mod = Mod("late-scale", 120);
        mod.Retire();
        foreach (var call in new Func<GearValuesResult>[] { () => Items.SetPower(Blade, 1.5), () => Items.SetArmor(Blade, 0.5) })
        {
            Assert.Equal("ModUnloaded", Under(mod, null, () => call().Status.ToString()));
            string? onWorker = null;
            LateCalls.LateCall(mod, () => onWorker = Try(() => call().Status.ToString()), State, LateCallShapes.NullUnderFlow);
            Assert.Equal("ModUnloaded", onWorker);
        }
        Assert.Empty(_keeper.Kept);
        Assert.DoesNotContain("scale", State());
    }

    // the retired instance's write is a save of a player's item: it acts, as in 33.23, unless a reload of the mod runs
    [Fact]
    public void The_retired_gear_scale_is_saved_as_before_unless_the_mod_runs_again()
    {
        var mod = Mod("retired-scale", 121);
        mod.Retire();
        Assert.Equal("Done", Under(mod, mod, () => Items.SetPower(Blade, 1.5).Status.ToString()));
        Assert.Equal(1.5, _keeper.Kept[Blade].Power);
        var next = Mod("retired-scale", 122);
        ModContext.TrackLive(next);
        Assert.Equal("ModUnloaded", Under(mod, mod, () => Items.SetPower(Blade, 2).Status.ToString()));
        Assert.Equal(1.5, _keeper.Kept[Blade].Power);
        next.Retire();
    }

    // ---- transfer rules ----

    [Fact]
    public void A_late_area_deposit_does_not_queue_a_request()
    {
        Late(Mod("late-deposit", 129), () =>
            Items.DepositArea(Can, DepositTarget.ForBase(0)).GetAwaiter().GetResult().Outcome.ToString(),
            "NotRun", "NotRun", tickOnly: false);
    }

    [Fact]
    public void A_late_transfer_rule_is_an_inert_rule_and_no_native_rule()
    {
        ulong owner = 130;
        foreach (var (name, make) in new (string, Func<TransferRule>)[]
                 {
                     ("keep", () => Items.Transfers.Keep(SlotId.Of(Can, 1))), ("keepitem", () => Items.Transfers.KeepItem(Sword)),
                     ("keepamount", () => Items.Transfers.KeepAmount(Sword, 4)),
                     ("deny", () => Items.Transfers.Deny(Can)),
                 })
            Late(Mod("late-rule-" + name, ++owner), () =>
            {
                var rule = make();
                rule.Dispose();
                return $"active {rule.IsActive}";
            }, "active False", "active False", tickOnly: false);
    }

    [Fact]
    public void A_live_mods_own_thread_rule_is_the_mods_and_goes_with_it()
    {
        var mod = Mod("own-thread-rule", 140);
        TransferRule? rule = null;
        Exception? failed = null;
        var previous = ModAttribution.Enter(mod);
        try
        {
            var worker = new Thread(() =>
            {
                try { rule = Items.Transfers.Deny(Can); }
                catch (Exception e) { failed = e; }
            });
            worker.Start();
            worker.Join();
        }
        finally { ModAttribution.Restore(previous); }
        Assert.Null(failed);
        Assert.True(rule!.IsActive);
        Assert.Contains("rule 140", State());
        mod.Retire();
        Assert.False(rule.IsActive);
    }

    // ---- tool wear ----

    private sealed class Wear : Items.IToolWearTable
    {
        public readonly List<(ulong Owner, string Mod, uint Item)> Defined = [];

        public int Define(ulong owner, string modId, uint item, uint perDebit, out ulong handle)
        {
            Defined.Add((owner, modId, item));
            handle = (ulong)Defined.Count;
            return 0;
        }

        public int Remove(ulong owner, ulong handle) => 0;
        public int Changes(Span<ToolWearNative.Change> into) => 0;

        public bool Status(uint item, out ToolWearNative.State state)
        {
            state = default;
            return true;
        }
    }

    [Fact]
    public void A_late_tool_wear_rule_sets_nothing_and_the_retired_throw_stays()
    {
        var table = new Wear();
        var (before, available) = (Items.ToolWear.Table, Items.ToolWear.Available);
        Items.ToolWear.Table = table;
        Items.ToolWear.Available = () => true;
        try
        {
            var mod = Mod("late-wear", 150);
            mod.Retire();
            Func<string> call = () => $"ok {Items.SetToolWearPerDebit(Sword, 0).Ok}";
            Assert.Equal("InvalidOperationException: the mod is unloading", Under(mod, mod, call));
            Assert.Equal("ok False", Under(mod, null, call));
            string? onWorker = null;
            LateCalls.LateCall(mod, () => onWorker = Try(call), () => table.Defined.Count, LateCallShapes.NullUnderFlow);
            Assert.Equal("ok False", onWorker);
            Assert.Empty(table.Defined);
        }
        finally
        {
            Items.ToolWear.Table = before;
            Items.ToolWear.Available = available;
        }
    }

    // A live mod's rule set with no mod on the tick (the rest of an await) is the mod's since 1.0 and was Kiln's in 33.23. Its
    // Dispose from the same place worked there, so it must here, also after the mod went. Whose rule it is still counts.
    [Fact]
    public void A_tool_wear_rule_set_with_no_mod_on_the_tick_is_taken_away_from_there()
    {
        var (before, available) = (Items.ToolWear.Table, Items.ToolWear.Available);
        Items.ToolWear.Table = new Wear();
        Items.ToolWear.Available = () => true;
        var context = new System.Runtime.Loader.AssemblyLoadContext("await-wear", isCollectible: true);
        try
        {
            var (mod, other) = (Mod("await-wear", 151), Mod("other-wear", 152));
            var copy = context.LoadFromAssemblyPath(typeof(ModCode).Assembly.Location);
            ModContext.Remember(copy, mod);
            var set = copy.GetType(typeof(ModCode).FullName!)!.GetMethod(nameof(ModCode.Wear))!;
            ToolWearRule Rule(uint item) => (ToolWearRule)set.Invoke(null, [item])!;
            string Drop(ToolWearRule rule, ModContext? thread) => Under(null, thread, () => { rule.Dispose(); return $"gone {rule.Gone}"; });

            var rule = Rule(0x10);
            Assert.Same(mod, rule.Mod);
            Assert.StartsWith("InvalidOperationException", Drop(rule, other));
            Assert.Equal("gone True", Drop(rule, null));
            Assert.Equal("gone True", Drop(Rule(0x11), mod));

            // set from the mod's tick and then again from its await: 33.23 kept two rules, 1.0 has one
            Under(mod, mod, () => $"{Items.SetToolWearPerDebit(new ItemId(0x12), 3).Ok}");
            Assert.Equal("gone True", Drop(Rule(0x12), null));

            // set from the mod's tick alone: 33.23 refused it elsewhere, and still
            var own = (ToolWearRule?)null;
            Under(mod, mod, () => { own = Items.SetToolWearPerDebit(new ItemId(0x13), 3).Rule; return ""; });
            Assert.StartsWith("InvalidOperationException", Drop(own!, null));

            var late = Rule(0x14);
            mod.Retire();
            Assert.True(late.Gone);
            Assert.Equal("gone True", Drop(late, null));
        }
        finally
        {
            Items.ToolWear.Table = before;
            Items.ToolWear.Available = available;
            context.Unload();
        }
    }

    // ---- nothing keeps the old mod ----

    // Run as a gone mod's code, from a copy of this assembly in its load context (LateCalls.FromModCode).
    private static class ModCode
    {
        public static void Use()
        {
            var keep = Items.Fuel.Refill(new EntityId(11), FuelRefill.Full);
            keep.Refilled += static _ => { };
            _ = Items.Fuel.Fill(new EntityId(17881));
            _ = Items.Give(new EntityId(11), new ItemId(0x1234));
            _ = Items.Take(new EntityId(11), new ItemId(0x1234));
            _ = Items.Transfers.Keep(SlotId.Of(new EntityId(17881), 1));
        }

        public static ToolWearRule? Wear(uint item) => Items.SetToolWearPerDebit(new ItemId(item), 0).Rule;
    }

    [Fact]
    public void Late_calls_from_a_gone_mods_code_keep_nothing_of_it()
    {
        ulong owner = 160;
        var left = LateCalls.FromModCode(() => Mod("late-collected", ++owner), typeof(ModCode), nameof(ModCode.Use),
            LateCallShapes.OnTick | LateCallShapes.NullUnderFlow);
        Complete();  // the dead instance's give, take and water write acted: kiln.items answers them
        Assert.True(LateCalls.Collected(left), "something keeps the gone mod or its load context");
        Assert.Equal(0, Count(typeof(Items), "InFlight"));
        Assert.Equal(0, Count(typeof(Items.Fuel), "InFlight"));
        Assert.Equal(0, Count(typeof(Items.Fuel), "Watched"));
        Assert.Equal(0, Count(typeof(Items), "Watched"));
    }
}
