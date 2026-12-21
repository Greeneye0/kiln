// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Since 0.2.0-dev.32.37 (native-pool): Kiln's natives take no key of the game's native registry; their calls go
/// through Kiln's routers "kiln.Route&lt;argc&gt;" (natives_core.h). The counters' layout, the routers as Kiln-owned names
/// (no mod registers or declares one, nor a name with a router's hash) and <see cref="Abilities.Natives.Usage"/> over a fake
/// kiln.abilities table.</summary>
[Collection("raw gates")]
public sealed unsafe class NativeRoutingTests
{
    [Fact]
    public void The_routers_numbers_follow_the_counters_of_the_native_contract()
    {
        Assert.Equal(184, sizeof(AbilitiesNative.NativeCounters));
        Assert.Equal(128, (int)Marshal.OffsetOf<AbilitiesNative.NativeCounters>(nameof(AbilitiesNative.NativeCounters.RegistryKeys)));
        Assert.Equal(152, (int)Marshal.OffsetOf<AbilitiesNative.NativeCounters>(nameof(AbilitiesNative.NativeCounters.KilnNativeLimit)));
        Assert.Equal(160, (int)Marshal.OffsetOf<AbilitiesNative.NativeCounters>(nameof(AbilitiesNative.NativeCounters.RoutedCalls)));
        Assert.Equal(176, (int)Marshal.OffsetOf<AbilitiesNative.NativeCounters>(nameof(AbilitiesNative.NativeCounters.RouteArgcRefused)));
    }

    [Fact]
    public void The_routers_are_Kiln_owned_names_and_hashes()
    {
        Assert.Equal(37, Abilities.Natives.KilnOwned.Length);  // kiln.AimPoint, kiln.ZoneGround, kiln.Summon, kiln.ZoneLine, kiln.MaxHealthShare, 32 routers
        Assert.Throws<ArgumentException>(() => Abilities.Natives.RefuseKilnOwned("kiln.ZoneLine", "name"));
        Assert.Throws<ArgumentException>(() => Abilities.Natives.RefuseKilnOwned("kiln.ZoneGround", "name"));
        Assert.Equal(32, Abilities.Natives.Routers.Length);
        Assert.Equal(0xd3f59f27u, AbilitiesNative.Fnv("kiln.Route1"));  // natives_core.h router_hash(1)
        // an FNV-1a collision with kiln.Route1 (natives_core.h's test has the same): a program calling it would be routed
        Assert.Equal(AbilitiesNative.Fnv("kiln.Route1"), AbilitiesNative.Fnv("spoof.dFmadsX"));
        var e = Assert.Throws<ArgumentException>(() => Abilities.Natives.RefuseKilnOwned("spoof.dFmadsX", "name"));
        Assert.Contains("kiln.Route1", e.Message);
        Assert.Throws<ArgumentException>(() => Abilities.Natives.RefuseKilnOwned("kiln.Route31", "name"));
        Abilities.Natives.RefuseKilnOwned("mymod.Route1", "name");  // a name is fine; only the hash is Kiln's
    }

    // the fake core: 3 natives of mod "spells", 2 of "pool", Kiln's kiln.AimPoint and kiln.Summon, a router, a game native
    static readonly (uint Hash, string Name, uint Argc, uint Kind)[] Listed =
    [
        (1, "applyDamage", 25, 0),
        (2, "spells.Fire", 2, 4), (3, "spells.Ice", 2, 4), (4, "spells.Bolt", 3, 3),
        (5, "pool.A", 1, 4), (6, "pool.B", 0, 4),
        (7, "kiln.AimPoint", 4, 4),
        (8, "kiln.Route2", 2, 2),
        (9, "kiln.Summon", 4, 4),  // review: the merge with native-pool's routers counted it as a router (KilnOwned.Skip(1))
    ];

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    static uint FakeCount() => (uint)Listed.Length;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    static int FakeAt(uint i, AbilitiesNative.NativeInfo* o)
    {
        if (i >= Listed.Length) return AbilitiesNative.NotFound;
        var n = Listed[i];
        o->Hash = n.Hash;
        o->Argc = n.Argc;
        o->Kind = n.Kind;
        var bytes = Encoding.UTF8.GetBytes(n.Name);
        for (var k = 0; k < bytes.Length; k++) o->Name[k] = bytes[k];
        return AbilitiesNative.Ok;
    }

    static bool _older;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    static int FakeCounters(AbilitiesNative.NativeCounters* c)
    {
        if (_older) return AbilitiesNative.Ok;  // a core before 0.2.0-dev.32.37: the routers' fields stay 0
        c->RegistryKeys = 111;
        c->RegistryKeyLimit = 128;
        c->RegistryGameKeys = 107;
        c->Routers = 4;
        c->Routes = 40;
        c->KilnNatives = 6;
        c->KilnNativeLimit = 3936;
        c->RoutedCalls = 1234;
        c->RouteMisses = 2;
        c->RouteArgcRefused = 1;
        return AbilitiesNative.Ok;
    }

    [Fact]
    public void Usage_counts_natives_per_mod_and_says_what_keys_are_left()
    {
        var table = (AbilitiesNative.TableV2*)NativeMemory.AllocZeroed((nuint)sizeof(AbilitiesNative.TableV2));
        table->V1.Header.Size = (uint)sizeof(AbilitiesNative.TableV2);
        table->V1.NativeCount = &FakeCount;
        table->V1.NativeAt = &FakeAt;
        table->NativeCountersFn = &FakeCounters;
        var field = typeof(AbilitiesNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        try
        {
            field.SetValue(null, Pointer.Box(table, typeof(AbilitiesNative.Table*)));
            var u = Abilities.Natives.Usage;
            Assert.NotNull(u);
            Assert.Equal((6, 3936, 4, 40, 111, 128, 107), (u.KilnNatives, u.KilnNativeLimit, u.Routers, u.Routes, u.RegistryKeys, u.RegistryKeyLimit, u.GameKeys));
            Assert.Equal(17, u.RegistryKeysFree);
            Assert.Equal((1234L, 2L, 1L), (u.RoutedCalls, u.RouteMisses, u.RouteArgcRefused));
            // per mod id: the game's native and the router are no Kiln natives
            Assert.Equal(new Dictionary<string, int> { ["kiln"] = 2, ["pool"] = 2, ["spells"] = 3 }, u.PerMod);
            _older = true;
            Assert.Null(Abilities.Natives.Usage);
        }
        finally
        {
            _older = false;
            field.SetValue(null, previous);
            NativeMemory.Free(table);
        }
    }
}
