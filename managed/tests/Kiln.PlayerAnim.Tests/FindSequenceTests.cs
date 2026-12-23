// SPDX-License-Identifier: MIT
// Kiln 1.0, contract section 5 ("every do has a get"): ActorAnimations.FindSequence reads back what DefineSequence
// declared (state, duration) and whether the game serves the sequence (kiln.playeranim's sequence_asset, as Play asks it).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;
using Native = Kiln.PlayerAnimNative;

namespace Kiln.PlayerAnimTests;

public sealed unsafe class FindSequenceTests
{
    private static int _defineRc, _assetRc;
    private static byte[]? _assetGuid;

    [StructLayout(LayoutKind.Sequential)]
    private struct Str { public byte* Ptr; public nuint Len; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Define(Str json, byte* report, nuint capacity, nuint* length) => _defineRc;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Asset(byte* guid, uint* duration)
    {
        _assetGuid = new ReadOnlySpan<byte>(guid, 16).ToArray();
        *duration = 96;
        return _assetRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Never() => 99;

    // A kiln.playeranim table with the runtime: define_json and sequence_asset answer; the rest is never called here.
    private static AnimationTableScope Install(KilnHarness kiln, Native.Table* table)
    {
        *(uint*)table = (uint)sizeof(Native.Table);
        ((uint*)table)[1] = Native.Version;
        *(nint*)&table->DefineJson = (nint)(delegate* unmanaged[Cdecl]<Str, byte*, nuint, nuint*, int>)&Define;
        table->SequenceAsset = &Asset;
        var never = (nint)(delegate* unmanaged[Cdecl]<int>)&Never;
        *(nint*)&table->Capture = never;
        *(nint*)&table->Locomotion = never;
        *(nint*)&table->SequenceFrame = never;
        *(nint*)&table->SequenceChange = never;
        *(nint*)&table->PoseInfo = never;
        *(nint*)&table->PoseNumbers = never;
        *(nint*)&table->Clock = never;
        return new AnimationTableScope(kiln, (nint)table);
    }

    private sealed class NoGameData : IReadOnlyGameData
    {
        public BootDataResult Read(string key) => new(false, "no game data in this test", null);
    }

    // Runs body as the mod's OnBoot does: an open boot-author frame of mod, generation 1, as the thread's frame.
    private static bool InBoot(KilnHarness kiln, ModHandle mod, string modId, Func<BootContext, bool> body)
    {
        var ctor = typeof(BootContext).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(string), typeof(ulong), typeof(BootRoles), typeof(IReadOnlyGameData)], null)!;
        var boot = (BootContext)ctor.Invoke([modId, 1UL, BootRoles.DedicatedServer, new NoGameData()]);
        typeof(BootContext).GetProperty("Open", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boot, true);
        typeof(BootContext).GetProperty("BootOn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boot, true);
        var current = typeof(BootContext).Assembly.GetType("Kiln.BootFrame")!.GetField("Current", BindingFlags.Static | BindingFlags.NonPublic)!;
        return kiln.As(mod, () =>
        {
            current.SetValue(null, boot);
            try { return body(boot); }
            finally { current.SetValue(null, null); }
        });
    }

    [Fact]
    public void FindSequence_reads_back_the_declaration_and_whether_the_game_serves_it()
    {
        const string Id = "find-sequence-probe";
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest(Id));
        kiln.Boot();
        Native.Table table = default;
        using var scope = Install(kiln, &table);
        var state = Guid.NewGuid();
        (_defineRc, _assetRc, _assetGuid) = (0, 0, null);

        Assert.Null(kiln.As(mod, () => ActorAnimations.FindSequence(Id, "rear")));   // nothing declared
        Assert.True(InBoot(kiln, mod, Id, boot => ActorAnimations.DefineSequence(boot, "rear", state, TimeSpan.FromMilliseconds(1600))));

        // on the server tick: served
        var info = kiln.As(mod, () => ActorAnimations.FindSequence(Id, "rear"));
        Assert.NotNull(info);
        Assert.Equal((Id, "rear", state, TimeSpan.FromMilliseconds(1600)), (info.Mod, info.Name, info.State, info.Duration));
        Assert.True(info.Served);
        Assert.Null(info.Reason);
        Assert.Equal(PlayerAnimStates.GuidOf(Id, "actor-animation/rear").ToByteArray(), _assetGuid);   // the GUID Play asks for
        Assert.Equal("Rear", info.DisplayName);

        // not served: absent from this boot generation, or the runtime refuses, in Play's words
        _assetRc = 2;
        info = kiln.As(mod, () => ActorAnimations.FindSequence(Id, "rear"))!;
        Assert.False(info.Served);
        Assert.Equal("the animation sequence is absent from this boot generation", info.Reason);
        _assetRc = 3;
        info = kiln.As(mod, () => ActorAnimations.FindSequence(Id, "rear"))!;
        Assert.False(info.Served);
        Assert.Equal("the build has no qualified mapping for this animation operation", info.Reason);

        // the game cannot be asked (inside a world program; another thread): null, the declaration still answers
        _assetRc = 4;
        info = kiln.As(mod, () => ActorAnimations.FindSequence(Id, "rear"))!;
        Assert.Null(info.Served);
        Assert.NotNull(info.Reason);
        _assetRc = 0;
        _assetGuid = null;
        var off = Task.Run(() => ActorAnimations.FindSequence(Id, "rear")).GetAwaiter().GetResult();
        Assert.NotNull(off);
        Assert.Null(off.Served);
        Assert.Contains("server tick", off.Reason);
        Assert.Equal(state, off.State);
        Assert.Null(_assetGuid);   // not asked off the tick

        // names compare exactly; another mod's names are its own
        Assert.Null(kiln.As(mod, () => ActorAnimations.FindSequence(Id, "Rear")));
        Assert.Null(kiln.As(mod, () => ActorAnimations.FindSequence("another-mod", "rear")));
        Assert.Throws<ArgumentNullException>(() => ActorAnimations.FindSequence(null!, "rear"));
    }

    [Fact]
    public void A_timed_declaration_is_read_back_as_one()
    {
        const string Id = "find-sequence-timed";
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest(Id));
        kiln.Boot();
        Native.Table table = default;
        using var scope = Install(kiln, &table);
        var state = Guid.NewGuid();
        (_defineRc, _assetRc) = (0, 0);
        Assert.True(InBoot(kiln, mod, Id, boot => ActorAnimations.DefineTimedSequence(boot, "buck", state, TimeSpan.FromSeconds(1.6))));
        Assert.True(InBoot(kiln, mod, Id, boot => ActorAnimations.DefineSequence(boot, "rear", state, TimeSpan.FromSeconds(1.6))));
        var buck = kiln.As(mod, () => ActorAnimations.FindSequence(Id, "buck"))!;
        Assert.Equal((state, TimeSpan.FromSeconds(1.6), true, true), (buck.State, buck.Duration, buck.Timed, buck.Served));
        Assert.False(kiln.As(mod, () => ActorAnimations.FindSequence(Id, "rear"))!.Timed);

        // a refused one is not kept
        _defineRc = 1;
        Assert.False(InBoot(kiln, mod, Id, boot => ActorAnimations.DefineTimedSequence(boot, "kick", state, TimeSpan.FromSeconds(1.6))));
        Assert.Null(kiln.As(mod, () => ActorAnimations.FindSequence(Id, "kick")));
    }

    [Fact]
    public void A_refused_declaration_reads_null_and_the_first_declaration_stays()
    {
        const string Id = "find-sequence-refused";
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest(Id));
        kiln.Boot();
        Native.Table table = default;
        using var scope = Install(kiln, &table);
        var state = Guid.NewGuid();
        (_defineRc, _assetRc) = (1, 0);
        Assert.False(InBoot(kiln, mod, Id, boot => ActorAnimations.DefineSequence(boot, "wave", state, TimeSpan.FromSeconds(1))));
        Assert.Null(kiln.As(mod, () => ActorAnimations.FindSequence(Id, "wave")));

        // kiln.playeranim keeps the first declaration of a name; the same ticks again (1590 and 1600 ms are 96 ticks) are
        // the same declaration, so the read keeps the first one too
        _defineRc = 0;
        Assert.True(InBoot(kiln, mod, Id, boot => ActorAnimations.DefineSequence(boot, "wave", state, TimeSpan.FromMilliseconds(1590))));
        Assert.True(InBoot(kiln, mod, Id, boot => ActorAnimations.DefineSequence(boot, "wave", state, TimeSpan.FromMilliseconds(1600))));
        Assert.Equal(TimeSpan.FromMilliseconds(1590), kiln.As(mod, () => ActorAnimations.FindSequence(Id, "wave"))!.Duration);

        // the declaration outlives the mod, as the served sequence does
        kiln.Unload(mod, checkCollected: false);
        Assert.Equal(state, ActorAnimations.FindSequence(Id, "wave")!.State);
    }
}
