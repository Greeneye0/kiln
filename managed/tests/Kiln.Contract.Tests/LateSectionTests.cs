// SPDX-License-Identifier: MIT
// Content.RegisterSection and UnregisterSection since 1.0: a mod's section goes when the mod unloads, a call of a mod that
// has unloaded changes nothing, and Kiln's own sections stay Kiln's whatever mod first touched their service. A fake
// kiln.gamedata table.
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class LateSectionTests : FakeTableTest
{
    private static readonly List<string> Native = [];  // the sections kiln.content has a handler for
    private static delegate* unmanaged[Cdecl]<void*, NativeStr, NativeStr, NativeStr, NativeStr, ulong, uint, byte*, nuint, nuint*, int> _apply;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRegister(ulong owner, NativeStr name,
        delegate* unmanaged[Cdecl]<void*, NativeStr, NativeStr, NativeStr, NativeStr, ulong, uint, byte*, nuint, nuint*, int> apply,
        delegate* unmanaged[Cdecl]<void*, NativeStr, NativeStr, NativeStr, void> revert, void* user)
    {
        var text = name.ToString();
        Native.Remove(text);
        Native.Add(text);
        _apply = apply;
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeUnregister(NativeStr name) => Native.Remove(name.ToString()) ? ContentNative.Ok : ContentNative.InvalidArgument;

    // the managed side's handlers by section name, which the process keeps between tests
    private static IDictionary Sections => (IDictionary)typeof(Content).GetField("Sections", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    public LateSectionTests()
    {
        Native.Clear();
        Sections.Clear();
        var gd = Alloc<GameDataNative.Table>();
        gd->Header = new ServiceHeader { Size = (uint)sizeof(GameDataNative.Table), Version = GameDataNative.Version };
        gd->RegisterSection = &FakeRegister;
        gd->UnregisterSection = &FakeUnregister;
        Serve(GameDataNative.Service, gd, typeof(Content), "_gd");
        Swap(typeof(Content), "_gdTried", false);
        HostAccess.Current = null;
    }

    public override void Dispose()
    {
        Sections.Clear();
        base.Dispose();
    }

    private static ModContext NewMod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), 90 + (ulong)id.Length, ".");

    private static void InMod(ModContext mod, Action action)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { action(); }
        finally { ModContext.CurrentMod = previous; }
    }

    // a handler that writes what it was asked into `log`
    private static void Register(string name, string tag = "", List<string>? log = null) =>
        Content.RegisterSection(name, _ => { log?.Add($"apply {tag}"); return ContentSectionResult.Ok(1); },
            (owner, source) => log?.Add($"revert {tag} {owner} {source ?? "-"}"));

    private static void Apply(string name, string owner)
    {
        using var section = new ContentNative.Utf8(name);
        using var json = new ContentNative.Utf8("{}");
        using var by = new ContentNative.Utf8(owner);
        var report = stackalloc byte[512];
        nuint length = 0;
        Assert.Equal(ContentNative.Ok, _apply(null, section.Str, json.Str, by.Str, by.Str, 1, 0, report, 512, &length));
    }

    internal static class ModCode
    {
        public static void Register() =>
            Content.RegisterSection("late-section", static _ => ContentSectionResult.Ok(1), static (_, _) => { });

        public static void Unregister() => Content.UnregisterSection("potions");
    }

    [Fact]
    public void A_mods_section_goes_with_its_unload_and_the_next_loads_takes_its_place()
    {
        var ran = new List<string>();
        var old = NewMod("sections");
        InMod(old, () => Register("potions", "old", ran));
        old.Retire();
        Assert.Empty(Sections);
        Assert.Empty(Native);

        var next = NewMod("sections");
        InMod(next, () => Register("potions", "next", ran));
        Assert.Equal(["potions"], Native);

        // and when the newer one registers before the older goes, the older one's unload leaves it
        var newest = NewMod("sections");
        InMod(newest, () => Register("potions", "newest", ran));
        next.Retire();
        Assert.Equal(["potions"], Native);
        Apply("potions", "pack:someone");
        Assert.Equal(["apply newest"], ran);
    }

    [Fact]
    public void A_late_call_registers_and_removes_nothing()
    {
        var live = NewMod("keeper");
        InMod(live, () => Register("potions"));
        var mod = NewMod("late-sections");
        mod.Retire();
        LateCalls.LateCall(mod, () =>
        {
            ModCode.Register();
            ModCode.Unregister();
            Assert.False(Content.UnregisterSection("potions"));
        }, () => (Sections.Count, string.Join(",", Native)));
        Assert.Equal(["potions"], Native);
    }

    [Fact]
    public void A_late_call_keeps_nothing_of_the_mod()
    {
        var left = LateCalls.FromModCode(() => NewMod("kept-sections"), typeof(ModCode), nameof(ModCode.Register));
        Assert.True(LateCalls.Collected(left));
        Assert.Empty(Sections);
    }

    [Fact]
    public void The_retired_instance_still_gets_the_argument_checks()
    {
        var mod = NewMod("retired-sections");
        mod.Retire();
        InMod(mod, () =>
        {
            Assert.Throws<ArgumentNullException>(() => Content.RegisterSection("x", null!, static (_, _) => { }));
            Register("x");
        });
        Assert.Empty(Sections);
        Assert.Empty(Native);
    }

    // No mod on the thread (its own thread, a timer): the section is the mod's whose code it hands over, not Kiln's.
    [Fact]
    public void A_registration_from_the_mods_own_thread_goes_with_the_mod()
    {
        var mod = NewMod("threaded-sections");
        var context = new AssemblyLoadContext("threaded-sections", isCollectible: true);
        var copy = context.LoadFromAssemblyPath(typeof(ModCode).Assembly.Location);
        ModContext.Remember(copy, mod);
        var register = copy.GetType(typeof(ModCode).FullName!)!.GetMethod(nameof(ModCode.Register))!;
        register.Invoke(null, null);
        Assert.Equal(["late-section"], Native);
        mod.Retire();
        Assert.Empty(Sections);
        Assert.Empty(Native);
        context.Unload();
    }

    // kiln.content told a mod's revert handler that the mod's own content went, at the revoke after its unload.
    [Fact]
    public void A_mods_revert_is_told_at_the_unload_that_its_own_content_goes()
    {
        var mine = new List<string>();
        var others = new List<string>();
        var mod = NewMod("own-content");
        InMod(mod, () =>
        {
            Register("potions", "potions", mine);
            Register("spells", "spells", others);
        });
        Apply("potions", "mod:own-content");
        Apply("spells", "pack:someone");
        mod.Retire();
        Assert.Equal(["apply potions", "revert potions mod:own-content -"], mine);
        Assert.Equal(["apply spells"], others);
    }

    // Kiln's own two sections, first registered while a mod that has unloaded is what the thread descends from.
    [Theory]
    [InlineData("creatures")]
    [InlineData("structures")]
    public void Kilns_own_section_stays_Kilns_under_a_gone_mods_flow(string section)
    {
        var gone = NewMod("first-toucher");
        gone.Retire();
        Capabilities.Report("kiln.gamedata", CapabilityState.Available, CapabilityReason.None, "");
        var (type, member) = section == "creatures"
            ? (typeof(Creatures).Assembly.GetType("Kiln.ContentLink")!, "_done")
            : (typeof(Build).Assembly.GetType("Kiln.BuildStructures")!, "_registered");
        if (section == "creatures") Swap(type, member, 0);
        else Swap(type, member, false);
        var flow = ModAttribution.Enter(gone);
        try { type.GetMethod("Register", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, null); }
        finally { ModAttribution.Restore(flow); }
        Assert.Contains(section, Native);
    }
}
