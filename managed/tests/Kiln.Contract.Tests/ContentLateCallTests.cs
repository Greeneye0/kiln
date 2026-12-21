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

    // what reached the fake native tables: data-pack applies, item/recipe defines, clone defines, buff defines
    private static int _applies, _defines, _clones, _buffs;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeApply(ulong owner, NativeStr text, NativeStr source, byte* report, nuint cap, nuint* len)
    {
        Interlocked.Increment(ref _applies);
        return Reply("{\"applied\":1,\"errors\":[]}", report, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, uint kind, NativeStr json, byte* report, nuint cap, nuint* len)
    {
        Interlocked.Increment(ref _defines);
        return Reply("{\"state\":\"defined\"}", report, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClone(ulong owner, uint section, NativeStr json, byte* report, nuint cap, nuint* len)
    {
        Interlocked.Increment(ref _clones);
        return Reply($"{{\"entry\":{{\"section\":\"templates\",\"guid\":\"{CloneGuid}\",\"name\":\"Late_Clone\",\"state\":\"defined\"}}}}", report, cap, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeBuff(ulong owner, NativeStr json, uint timing, KilnDefinitionReply* r, byte* report, nuint cap, nuint* len)
    {
        Interlocked.Increment(ref _buffs);
        var size = r->Size;
        *r = default;
        r->Size = size;
        r->Kind = 1;
        r->ReasonCode = 7;  // NotReady: refused, so nothing else follows
        return Reply("{\"reason\":\"not ready\",\"warnings\":[]}", report, cap, len);
    }

    private static int Reply(string json, byte* report, nuint cap, nuint* len)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        for (var i = 0; i < bytes.Length && i < (int)cap - 1; i++) report[i] = bytes[i];
        *len = (nuint)bytes.Length;
        return 0;
    }

    private static readonly Guid CloneGuid = Guid.Parse("5c1a7e00-0000-4000-8000-00000000c10e");

    public ContentLateCallTests()
    {
        var t = Alloc<ContentNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        t->GetStatus = &FakeStatus;
        t->LabelOwner = &FakeLabel;
        t->RevertOwner = &FakeRevert;
        t->ApplyJson = &FakeApply;
        t->Define = &FakeDefine;
        Swap(typeof(Content), "_table", Box(t));
        var gd = Alloc<GameDataNative.BuffTable>();
        gd->V1.Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.BuffTable), Version = GameDataNative.Version };
        gd->V1.Define = &FakeClone;
        gd->DefineBuffResult = &FakeBuff;
        Serve(GameDataNative.Service, (GameDataNative.Table*)gd, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);
        _reverts = _applies = _defines = _clones = _buffs = 0;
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

    [Fact]
    public void A_late_call_of_an_unloaded_mod_applies_registers_and_defines_nothing_not_even_as_Kiln()
    {
        var mod = NewMod("late-content", 903);
        var item = Guid.Parse("5c1a7e00-0000-4000-8000-00000000171e");
        var recipe = Guid.Parse("5c1a7e00-0000-4000-8000-00000000ec1e");
        var answers = new List<object>();
        // each member answers through its own failure field, before anything reaches kiln.content or kiln.gamedata (with
        // the fix off a late call gets the mod's revoked owner and writes natively under it, or throws "from mod code")
        LateCalls.LateCall(mod, () =>
        {
            answers.Add(Content.Apply("{\"items\":[]}"));
            answers.Add(Content.ApplyFile("late.json"));
            answers.Add(NewContent.Register(new ItemDefinition { Guid = item, Name = "Late_Item", BaseOn = "0x1", VanillaLook = "0x2" }));
            answers.Add(NewContent.Register(new RecipeDefinition { Guid = recipe, Name = "Late_Recipe", Inputs = [], Outputs = [] }));
            answers.Add(NewContent.RegisterJson(ContentKind.Items, $"{{\"guid\":\"{item}\",\"name\":\"Late_Json\",\"base\":\"0x1\"}}"));
            answers.Add(Content.Templates.Define(new System.Text.Json.Nodes.JsonObject
                { ["guid"] = CloneGuid.ToString(), ["name"] = "Late_Clone", ["base"] = "0x3" }));
            answers.Add(Content.Buffs.Define(new System.Text.Json.Nodes.JsonObject
                { ["guid"] = CloneGuid.ToString(), ["name"] = "Late_Buff", ["base"] = "0x4" }, new DefinitionRegistrationOptions()));
        }, () => (_applies, _defines, _clones, _buffs, NewContent.VanillaLooks.ContainsKey(item)));
        Assert.Equal(3 * 7, answers.Count);
        foreach (var a in answers)
            switch (a)
            {
                case ContentReport r:
                    Assert.Equal(0, r.Applied);
                    Assert.Equal([Content.LateApplyError], r.Errors);
                    break;
                case ContentDefinition d:
                    Assert.Equal("error", d.State);
                    Assert.Equal(NewContent.LateProblem, d.Problem);
                    Assert.Contains(d.Guid, new[] { item, recipe });
                    break;
                case GameDataDefinition g:
                    Assert.Equal(GameDataRegistry.LateError, g.Error);
                    Assert.Equal(CloneGuid, g.Guid);
                    break;
                case DefinitionRegistrationResult b:
                    Assert.False(b.Ok);
                    Assert.Equal(DefinitionRefusalCode.OwnerInactive, b.Code);
                    Assert.Equal(DefinitionRegistrationState.Refused, b.State);
                    Assert.Equal(0u, b.SlotsConsumed);
                    break;
                default:
                    Assert.Fail($"unexpected answer {a}");
                    break;
            }
    }
}
