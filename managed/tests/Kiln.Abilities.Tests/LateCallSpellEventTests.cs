// SPDX-License-Identifier: MIT
// Kiln 1.0, late calls: a spell handler of a mod that already unloaded is not kept, and its mod is not held.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed unsafe class LateCallSpellEventTests : IDisposable
{
    private static readonly FieldInfo TableField = typeof(SpellsNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _previous = TableField.GetValue(null);
    private readonly SpellsNative.Table* _table = (SpellsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(SpellsNative.Table));
    private readonly LateTickBackend _backend = new();

    public LateCallSpellEventTests()
    {
        _table->Header = new ServiceHeader { Size = (uint)sizeof(SpellsNative.Table), Version = 1 };
        _table->SetReleaseDispatcher = &SetRelease;
        TableField.SetValue(null, Pointer.Box(_table, TableField.FieldType));
    }

    public void Dispose()
    {
        TableField.SetValue(null, _previous);
        NativeMemory.Free(_table);
        _backend.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRelease(delegate* unmanaged[Cdecl]<SpellsNative.Release*, void*, void> fn, void* user) => SpellsNative.Ok;

    private static string Kept() =>
        $"{SpellEvents.Casts.Items.Length} {SpellEvents.Casts.Watched.Count} {SpellEvents.Starts.Items.Length} {SpellEvents.Readies.Items.Length} {SpellEvents.Impacts.Items.Length}";

    [Fact]
    public void A_late_release_handler_is_not_kept_in_any_shape()
    {
        var old = LateMods.New("late-spell");
        IDisposable? late = null;
        LateCalls.LateCall(old, () => late = SpellEvents.OnCast(static (ref SpellCastEvent _) => { }), Kept);
        late!.Dispose();
        _backend.AssertRetiredSaid(old, "SpellEvents.OnCast");
    }

    [Fact]
    public void Late_start_ready_and_impact_handlers_are_not_kept()
    {
        var old = LateMods.New("late-spell-others");
        LateCalls.LateCall(old, () =>
        {
            SpellEvents.OnCastStart(static (ref SpellCastStartEvent _) => { }).Dispose();
            SpellEvents.OnCastReady(static (ref SpellCastReadyEvent _) => { }).Dispose();
            SpellEvents.OnImpact(static (ref SpellImpactEvent _) => { }).Dispose();
        }, Kept, LateCallShapes.NullUnderFlow);
    }

    [Fact]
    public void A_late_release_handler_keeps_nothing_of_the_unloaded_mod()
    {
        var left = LateCalls.FromModCode(() => LateMods.New("late-spell-gc"), typeof(LateSpell), nameof(LateSpell.Run));
        Assert.True(LateCalls.Collected(left));
    }

    [Fact]
    public void A_live_mods_release_handler_goes_when_it_unloads()
    {
        var mod = LateMods.New("late-spell-live");
        var before = SpellEvents.Casts.Items.Length;
        LateMods.As(mod, () => SpellEvents.OnCast(static (ref SpellCastEvent _) => { }));
        Assert.Equal(before + 1, SpellEvents.Casts.Items.Length);
        mod.Retire();
        Assert.Equal(before, SpellEvents.Casts.Items.Length);
    }
}

public static class LateSpell
{
    public static void Run() => SpellEvents.OnCast(static (ref SpellCastEvent _) => { });
}
