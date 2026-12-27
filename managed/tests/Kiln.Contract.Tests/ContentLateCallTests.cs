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
    public void Retirement_drops_only_the_looks_still_owned_by_that_load()
    {
        var first = NewMod("first-look", 911);
        var next = NewMod("next-look", 912);
        var item = new ItemDefinition { Guid = Guid.NewGuid(), Name = "My_Item", BaseOn = "0x1", VanillaLook = "0x2" };
        var other = item with { Guid = Guid.NewGuid(), Name = "Other_Item" };
        try
        {
            HostAccess.Current = first;
            NewContent.Register(item);
            NewContent.Register(other);
            HostAccess.Current = next;
            NewContent.Register(other with { VanillaLook = "0x3" });
            HostAccess.Current = Mod;
            first.Retire();
            Assert.False(NewContent.VanillaLooks.ContainsKey(item.Guid));
            Assert.Equal("0x3", NewContent.VanillaLooks[other.Guid]);
            next.Retire();
            Assert.False(NewContent.VanillaLooks.ContainsKey(other.Guid));
        }
        finally
        {
            HostAccess.Current = Mod;
            first.Retire();
            next.Retire();
            NewContent.VanillaLooks.TryRemove(item.Guid, out _);
            NewContent.VanillaLooks.TryRemove(other.Guid, out _);
        }
    }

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
        // the retired instance's shapes read the file as 0.2.0-dev.33.23 did (and apply nothing); a late call reads none
        var file = Path.Combine(Path.GetTempPath(), $"kiln-late-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, "{\"items\":[]}");
        // each member answers through its own failure field, before anything reaches kiln.content or kiln.gamedata (with
        // the fix off a late call gets the mod's revoked owner and writes natively under it, or throws "from mod code")
        try
        {
        LateCalls.LateCall(mod, () =>
        {
            answers.Add(Content.Apply("{\"items\":[]}"));
            answers.Add(Content.ApplyFile(file));
            answers.Add(NewContent.Register(new ItemDefinition { Guid = item, Name = "Late_Item", BaseOn = "0x1", VanillaLook = "0x2" }));
            answers.Add(NewContent.Register(new RecipeDefinition { Guid = recipe, Name = "Late_Recipe", Inputs = [], Outputs = [] }));
            answers.Add(NewContent.RegisterJson(ContentKind.Items, $"{{\"guid\":\"{item}\",\"name\":\"Late_Json\",\"base\":\"0x1\"}}"));
            answers.Add(Content.Templates.Define(new System.Text.Json.Nodes.JsonObject
                { ["guid"] = CloneGuid.ToString(), ["name"] = "Late_Clone", ["base"] = "0x3" }));
            answers.Add(Content.Buffs.Define(new System.Text.Json.Nodes.JsonObject
                { ["guid"] = CloneGuid.ToString(), ["name"] = "Late_Buff", ["base"] = "0x4" }, new DefinitionRegistrationOptions()));
        }, () => (_applies, _defines, _clones, _buffs, NewContent.VanillaLooks.ContainsKey(item)));
        }
        finally { File.Delete(file); }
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

    // Content.OnReady keeps the handler and tracks the mod: a late one kept both for good, and with them the mod's code.
    [Fact]
    public void A_late_OnReady_keeps_nothing_of_the_mod() =>
        Assert.True(LateCalls.Collected(LateCalls.FromModCode(() => NewMod("late-keeps", 905), typeof(ContentModCode), nameof(ContentModCode.Ready))));

    // 0.2.0-dev.33.23 read the JSON before it looked for the calling mod: code that is no mod's got the JSON's own exception.
    [Fact]
    public void RegisterJson_refuses_bad_JSON_before_it_asks_for_mod_code()
    {
        HostAccess.Current = null;
        try
        {
            Assert.Equal("a JSON object is expected", Assert.Throws<ArgumentException>(() => NewContent.RegisterJson(ContentKind.Items, "[1]")).Message);
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => NewContent.RegisterJson(ContentKind.Items, "{"));
            Assert.Throws<ArgumentNullException>(() => NewContent.RegisterJson(ContentKind.Items, null!));
            Assert.Equal("content changes must be made from mod code", Assert.Throws<InvalidOperationException>(() => NewContent.RegisterJson(ContentKind.Items, "{}")).Message);
        }
        finally { HostAccess.Current = Mod; }
        // code of a mod that is gone still gets no exception, whatever the JSON
        ContentDefinition? late = null;
        var gone = NewMod("late-json", 906);
        foreach (var json in new[] { "[", "[1]", "{\"guid\":1,\"name\":{}}", "{\"guid\":\"a\",\"guid\":\"b\"}", "{\"name\":\"\\ud800\"}", null })
        {
            late = null;
            LateCalls.LateCall(gone, () => late = NewContent.RegisterJson(ContentKind.Items, json!), () => _defines, LateCallShapes.NullUnderFlow);
            Assert.Equal(NewContent.LateProblem, late!.Problem);
        }
    }

    // The retired instance's own call (Kiln running the mod's code as it unloads, the instance on the thread): 0.2.0-dev.33.23
    // made these members' checks and then acted (the mod's owner is revoked after its Retiring handlers, so kiln.content and
    // kiln.gamedata took the call); 1.0 makes the same checks, each throwing as there (off the tick, the tick refusal of the
    // tick-only members; a file that is not there; a null or non-object definition), and then does nothing, logged once per
    // member (DECISIONS "Late calls R6", rule (b)).
    [Fact]
    public void The_retired_instance_gets_33_23s_checks_and_throws_and_then_applies_registers_and_defines_nothing()
    {
        var mod = NewMod("retired-content", 904);
        var item = Guid.Parse("5c1a7e00-0000-4000-8000-00000000271e");
        var recipe = Guid.Parse("5c1a7e00-0000-4000-8000-00000000fc1e");
        var file = Path.Combine(Path.GetTempPath(), $"kiln-retired-{Guid.NewGuid():N}.json");
        var missing = file + ".missing";
        File.WriteAllText(file, "{\"items\":[]}");
        static string Show(object? a) => a switch
        {
            ContentReport r => $"report {r.Applied} {string.Join("|", r.Errors)}",
            ContentDefinition d => $"{d.Kind} {d.Guid} {d.State}: {d.Problem}",
            GameDataDefinition g => $"{g.Section} {g.Guid} {g.State}: {g.Error}",
            DefinitionRegistrationResult b => $"buff {b.Ok} {b.Code} {b.State} {b.SlotsConsumed} {b.Definition}",
            _ => $"{a}",
        };
        static string Answer(Func<object?> call)
        {
            try { return Show(call()); }
            catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
        }
        List<string> Round() =>
        [
            Answer(() =>
            {
                Content.OnReady(_ => { });
                return "ready";
            }),
            Answer(() => Content.Apply("{\"items\":[]}")),
            Answer(() => Content.ApplyFile(file)),
            Answer(() => Content.ApplyFile(missing)),
            Answer(() => NewContent.Register(new ItemDefinition { Guid = item, Name = "Retired_Item", BaseOn = "0x1", VanillaLook = "0x2" })),
            Answer(() => NewContent.Register((ItemDefinition)null!)),
            Answer(() => NewContent.Register(new RecipeDefinition { Guid = recipe, Name = "Retired_Recipe", Inputs = [], Outputs = [] })),
            Answer(() => NewContent.RegisterJson(ContentKind.Items, $"{{\"guid\":\"{item}\",\"name\":\"Retired_Json\",\"base\":\"0x1\"}}")),
            Answer(() => NewContent.RegisterJson(ContentKind.Items, "[1]")),
            Answer(() => Content.Templates.Define(new System.Text.Json.Nodes.JsonObject
                { ["guid"] = CloneGuid.ToString(), ["name"] = "Retired_Clone", ["base"] = "0x3" })),
            Answer(() => Content.Templates.Define((System.Text.Json.Nodes.JsonObject)null!)),
            Answer(() => Content.Buffs.Define(new System.Text.Json.Nodes.JsonObject
                { ["guid"] = CloneGuid.ToString(), ["name"] = "Retired_Buff", ["base"] = "0x4" }, new DefinitionRegistrationOptions())),
        ];
        (int, int, int, int, bool) State() => (_applies, _defines, _clones, _buffs, NewContent.VanillaLooks.ContainsKey(item));
        var before = State();
        mod.Retire();
        var handlers = mod.RetiringHandlers;
        HostAccess.Current = mod;
        List<string> onTick, offTick;
        try
        {
            onTick = Round();
            Backend.TickThread = false;  // the instance on a worker
            offTick = Round();
        }
        finally
        {
            Backend.TickThread = true;
            HostAccess.Current = Mod;
            File.Delete(file);
        }
        var report = $"report 0 {Content.LateApplyError}";
        var notFound = $"FileNotFoundException: Could not find file '{missing}'.";
        var registered = $"Items {item} error: {NewContent.LateProblem}";
        var recipeRegistered = $"Recipes {recipe} error: {NewContent.LateProblem}";
        var nullRef = "NullReferenceException: Object reference not set to an instance of an object.";
        var notObject = "ArgumentException: a JSON object is expected";
        var clone = $"Templates {CloneGuid} error: {GameDataRegistry.LateError}";
        var nullDefinition = "ArgumentNullException: Value cannot be null. (Parameter 'definition')";
        var buff = $"buff False OwnerInactive Refused 0 {CloneGuid}";
        static string Tick(string api) => $"InvalidOperationException: {api} must be called on the tick thread (use Scheduler.Post)";
        Assert.Equal(["ready", report, report, notFound, registered, nullRef, recipeRegistered, registered, notObject, clone, nullDefinition, buff], onTick);
        Assert.Equal(
        [
            Tick("Content.OnReady"), Tick("Content.Apply"), Tick("Content.Apply"), notFound, registered, nullRef, recipeRegistered, registered, notObject,
            Tick("GameDataRegistry.Define"), nullDefinition, Tick("GameDataRegistry.Define"),
        ], offTick);
        Assert.Equal(before, State());
        Assert.Equal(handlers, mod.RetiringHandlers);
        foreach (var api in new[] { "Content.OnReady", "Content.Apply", "NewContent.Register", "NewContent.RegisterJson", "GameDataRegistry.Define" })
            Assert.Single(Backend.Lines, l => l.Contains($"retired-content: {api} was called after the mod unloaded, so it did nothing", StringComparison.Ordinal));
    }
}

/// <summary>Run as a gone mod's code, from a copy of this assembly in its load context (<c>LateCalls.FromModCode</c>).</summary>
internal static class ContentModCode
{
    internal static void Ready() => Content.OnReady(static _ => { });
}
