// SPDX-License-Identifier: MIT
// Late calls into Kiln.Content (Kiln 1.0, the late-call plan's R2): its caller helper (Content.Owner / TryOwner) and its
// per-mod tracker (Content.Track). A late call is code of a mod that already unloaded (its thread, a timer, an await) that
// still calls Kiln: it changes nothing, keeps nothing of the mod and subscribes nothing on the retired mod.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ContentLateCallTests : FakeTableTest
{
    private static int _reverts;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ContentNative.Status* s)
    {
        s->Ready = 0;
        s->ReloadPending = 0;
        s->Generation = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLabel(ulong owner, NativeStr label) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeRevert(ulong owner)
    {
        Interlocked.Increment(ref _reverts);
        return 0;
    }

    public ContentLateCallTests()
    {
        var t = Alloc<ContentNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        t->GetStatus = &FakeStatus;
        t->LabelOwner = &FakeLabel;
        t->RevertOwner = &FakeRevert;
        Swap(typeof(Content), "_table", Box(t));
        _reverts = 0;
        ModAttribution.ForgetLogged();
    }

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "/mods/" + id), owner, ".");

    [Fact]
    public void A_late_call_of_an_unloaded_mod_keeps_no_ready_handler()
    {
        var mod = NewMod("late-ready", 901);
        var ran = 0;
        // the tracker is not subscribed again on the retired mod (that cleanup would never run, and the handler it keeps
        // would pin the mod), and the mod's own thread is not refused with a throw
        LateCalls.LateCall(mod, () => Content.OnReady(_ => ran++), () => ran);
        Assert.Equal(0, ran);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_reverts_nothing()
    {
        var mod = NewMod("late-revert", 902);
        HostAccess.Current = mod;
        Content.OnReady(_ => { });  // tracked while loaded: its unload reverts its owner once
        HostAccess.Current = Mod;
        // LateCall retires it (its one revert at the unload), then the late Revert reverts nothing more
        LateCalls.LateCall(mod, () => Content.Revert(), () => _reverts);
        Assert.Equal(1, _reverts);
    }
}
