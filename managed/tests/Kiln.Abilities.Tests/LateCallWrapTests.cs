// SPDX-License-Identifier: MIT
// Kiln 1.0, late calls: a native wrap, a damage hook or a program hold of a mod that already unloaded is not kept, and what
// a live mod adds with no mod on the thread goes when it unloads.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed unsafe class LateCallWrapTests : IDisposable
{
    private const uint Program = 0x1a7e0051;
    private static readonly HashSet<uint> Routed = [];  // the natives kiln.abilities routes to the managed side

    private static readonly FieldInfo TableField = typeof(AbilitiesNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo InstalledField = typeof(AbilitiesDispatch).GetField("_installed", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _previous = TableField.GetValue(null);
    private readonly object? _installed = InstalledField.GetValue(null);
    private readonly AbilitiesNative.Table* _table = (AbilitiesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AbilitiesNative.Table));
    private readonly LateTickBackend _backend = new();

    public LateCallWrapTests()
    {
        _table->Header = new ServiceHeader { Size = (uint)sizeof(AbilitiesNative.Table), Version = 1 };
        _table->GetStatus = &GetStatus;
        _table->SetListener = &SetListener;
        _table->SetWrapDispatcher = &SetWrapDispatcher;
        _table->NativeWrap = &NativeWrap;
        _table->NativeFind = &NativeFind;
        _table->NativeCount = &NativeCount;
        _table->HoldFilter = &HoldFilter;
        _table->ReleaseOwner = &ReleaseOwner;
        TableField.SetValue(null, Pointer.Box(_table, TableField.FieldType));
        Routed.Clear();
    }

    public void Dispose()
    {
        TableField.SetValue(null, _previous);
        InstalledField.SetValue(null, _installed);
        NativeMemory.Free(_table);
        _backend.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetStatus(AbilitiesNative.Status* status) => AbilitiesNative.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetListener(delegate* unmanaged[Cdecl]<AbilitiesNative.Event*, uint, void*, uint> fn, void* user) => AbilitiesNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetWrapDispatcher(delegate* unmanaged[Cdecl]<AbilitiesNative.NativeCall*, void*, void> fn, void* user) => AbilitiesNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeWrap(uint hash, uint on)
    {
        if (on != 0) Routed.Add(hash);
        else Routed.Remove(hash);
        return AbilitiesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeFind(uint hash, AbilitiesNative.NativeInfo* info) => AbilitiesNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NativeCount() => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HoldFilter(uint* ids, uint count) => AbilitiesNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseOwner(ulong owner) => AbilitiesNative.Ok;

    private static string Kept() => $"{Routed.Count} {Abilities.HeldPrograms.Contains(Program)}";

    [Fact]
    public void Late_wraps_hooks_and_holds_are_not_kept()
    {
        var old = LateMods.New("late-wrap");
        LateCalls.LateCall(old, () =>
        {
            Abilities.Natives.Wrap("ApplyBuff", static (ref NativeCall _) => { }).Dispose();
            Abilities.Natives.Wrap("ApplyBuff", static (ref NativeCall _) => { });
            Abilities.OnDamage(static (ref DamageCall _) => { });
            Abilities.HoldPrograms(Program);
        }, Kept);
        Assert.Equal("0 False", Kept());
        _backend.AssertRetiredSaid(old, "Abilities.Natives.Wrap", "Abilities.OnDamage", "Abilities.HoldPrograms");
    }

    [Fact]
    public void A_live_mods_wraps_and_holds_go_when_it_unloads_also_added_with_no_mod_on_the_thread()
    {
        var mod = LateMods.New("live-wrap");
        LateMods.OwnCode(mod, typeof(OwnWraps), nameof(OwnWraps.Add), Program);
        Assert.Equal("2 True", Kept());
        mod.Retire();
        Assert.Equal("0 False", Kept());
    }
}

public static class OwnWraps
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Add(uint program)
    {
        Abilities.Natives.Wrap("ApplyBuff", static (ref NativeCall _) => { });
        Abilities.OnDamage(static (ref DamageCall _) => { });
        Abilities.HoldPrograms(program);
    }
}
