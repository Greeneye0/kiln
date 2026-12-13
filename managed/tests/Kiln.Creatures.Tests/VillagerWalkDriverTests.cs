// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.CreaturesTests;

// Exercise the real table-size check, layer arguments and release, even with an older ABI or a refused queue.
// The assembly disables parallel tests because native service tables are process globals.
public sealed unsafe class VillagerWalkDriverTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Str { public byte* Ptr; public nuint Len; }

    private static readonly List<(ulong Owner, string Call)> Calls = [];
    private static int _rc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Get(uint entity, uint field, uint index, CreaturesNative.Value* home)
    {
        home->Vec.X = 18;
        return field == CreaturesNative.Home && entity == 41 ? CreaturesNative.Ok : 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(ulong owner, uint entity, uint field, uint index, CreaturesNative.Value* home)
    {
        Calls.Add((owner, $"home {home->Vec.X}"));
        return field == CreaturesNative.Home && entity == 41 ? CreaturesNative.Ok : 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AiSet(ulong owner, uint entity, Str component, Str path, Str value)
    {
        static string Read(Str s) => Encoding.UTF8.GetString(s.Ptr, (int)s.Len);
        Calls.Add((owner, $"{Read(component)}.{Read(path)}={Read(value)}"));
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Send(ulong owner, uint entity, CreaturesNative.Vec3* post)
    {
        Calls.Add((owner, post == null ? "clear" : $"queue {post->X}"));
        return _rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Release(ulong owner)
    {
        Calls.Add((owner, "release"));
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Inspect(uint entity, CreaturesNative.Info* info) => CreaturesNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Template(CreaturesNative.GuidBytes* id, CreaturesNative.Template* template) => CreaturesNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Switch(uint entity, uint* enabled) => CreaturesNative.NotFound;

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Only_an_available_queue_gets_layers_and_the_private_owner_always_releases_them(int rc)
    {
        var field = typeof(CreaturesNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = field.GetValue(null);
        var table = new VillagerPostNative.Table();
        var t = (CreaturesNative.Table*)&table;
        t->Get = &Get;
        t->Set = &Set;
        t->ReleaseOwner = &Release;
        *(nint*)&t->AiSet = (nint)(delegate* unmanaged[Cdecl]<ulong, uint, Str, Str, Str, int>)&AiSet;
        table.VillagerReturnToPost = &Send;
        _rc = rc;
        Calls.Clear();
        try
        {
            field.SetValue(null, Pointer.Box(t, typeof(CreaturesNative.Table*)));
            var w = new VillagerWalk(new VillagerWalks(), new Villager(new EntityId(41), 42),
                new WorldPosition(40, 10, 0), 1, null, 1);
            *(uint*)t = (uint)sizeof(VillagerPostNative.Table) - 8;
            Assert.False(VillagerWalkDriver.Queue(w));
            Assert.Empty(Calls);
            *(uint*)t = (uint)sizeof(VillagerPostNative.Table);
            // Full length alone does not make a fighter safe to inspect, drive and restore.
            Assert.False(VillagerWalkDriver.Queue(w));
            Assert.Empty(Calls);
            t->Inspect = &Inspect;
            t->TemplateGet = &Template;
            t->AiSwitchGet = &Switch;
            w.Order = new VillagerFightOrder.Hold(new WorldPosition(8, 0, 0));
            Assert.False(VillagerWalkDriver.Queue(w));
            Assert.Empty(Calls); // another owner has changed the effective home
            w.Order = new VillagerFightOrder.Hold(new WorldPosition(18, 0, 0));
            Assert.Equal(rc == 0, VillagerWalkDriver.Queue(w));
            VillagerWalkDriver.Release(w, sameOrder: false);
            Assert.All(Calls, call => Assert.Equal(w.NativeOwner.Native, call.Owner));
            Assert.Equal(["home 18", "Enemy01BehaviorState.homeZoneSetup.radius=0.75", "queue 40", "release"],
                Calls.Select(c => c.Call));
        }
        finally { field.SetValue(null, original); }
    }
}
