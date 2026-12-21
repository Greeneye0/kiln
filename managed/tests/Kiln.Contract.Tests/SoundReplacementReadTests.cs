// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Sound.ReplacementOf (since 1.0), the get of Sound.Replace and Sound.Restore: the calling mod's replacement in force per
/// cue, over a fake kiln.assets that serves two replacement cues and takes every put. The caller's own, as Replace acts on the
/// calling mod's override; nothing for a refused Replace, after Restore, or for a late call of a mod that unloaded.</summary>
public sealed unsafe class SoundReplacementReadTests : FakeTableTest
{
    private static readonly SoundId Cue = new(Guid.Parse("6b1e4c2a-0f3d-4a5b-9c8d-7e6f5a4b3c2d"));
    private static readonly SoundId OtherCue = new(Guid.Parse("1a2b3c4d-5e6f-4a1b-8c2d-3e4f5a6b7c8d"));
    private static readonly SoundId Boom = new(Guid.Parse("0e1d2c3b-4a59-4687-a5b4-c3d2e1f0a9b8"));
    private static readonly SoundId Bang = new(Guid.Parse("9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a"));
    private static readonly SoundId Unknown = new(Guid.Parse("00000000-0000-4000-8000-000000000001"));
    private static readonly List<(ulong Owner, Guid Key, string Op)> Calls = [];

    private static Guid KeyGuid(AssetsNative.Key* k) => new(new ReadOnlySpan<byte>(k->Guid, 16));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRead(AssetsNative.Key* k, void* buf, nuint cap, nuint* n)
    {
        var g = KeyGuid(k);
        if (g != Boom.Cue && g != Bang.Cue) return AssetsNative.NotFound;
        *n = 4;
        if (buf != null && cap >= 4) new Span<byte>(buf, 4).Fill(g == Boom.Cue ? (byte)1 : (byte)2);
        return AssetsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePut(ulong owner, AssetsNative.Key* k, void* p, nuint n, uint flags)
    {
        Calls.Add((owner, KeyGuid(k), "put"));
        return AssetsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRemove(ulong owner, AssetsNative.Key* k)
    {
        Calls.Add((owner, KeyGuid(k), "remove"));
        return AssetsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeRevert(ulong owner) => Calls.Add((owner, Guid.Empty, "revert"));

    public SoundReplacementReadTests()
    {
        Calls.Clear();
        var t = Alloc<AssetsNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(AssetsNative.Table), Version = AssetsNative.Version };
        t->ResourceRead = &FakeRead;
        t->ResourcePut = &FakePut;
        t->ResourceRemove = &FakeRemove;
        t->RevertOwner = &FakeRevert;
        Serve(AssetsNative.Service, t, typeof(Assets), "_table");
    }

    [Fact]
    public void Replace_reads_back_its_replacement_until_Restore()
    {
        Assert.True(Assets.Available);
        Assert.Null(Sound.ReplacementOf(Cue));  // nothing replaced yet
        Assert.True(Sound.Replace(Cue, Boom));
        Assert.Equal(Boom, Sound.ReplacementOf(Cue));
        Assert.Null(Sound.ReplacementOf(OtherCue));  // per cue
        Assert.True(Sound.Replace(Cue, Bang));       // the last Replace of a cue is in force
        Assert.Equal(Bang, Sound.ReplacementOf(Cue));
        Assert.Contains(Calls, c => c.Op == "put" && c.Key == Cue.Cue);
        Sound.Restore(Cue);
        Assert.Null(Sound.ReplacementOf(Cue));
        Assert.Contains(Calls, c => c.Op == "remove" && c.Key == Cue.Cue);
        Sound.Restore(Cue);  // again: nothing to undo, still nothing
        Assert.Null(Sound.ReplacementOf(Cue));
    }

    [Fact]
    public void A_refused_Replace_reads_nothing()
    {
        Assert.False(Sound.Replace(Cue, Unknown));  // kiln.assets has no such cue to copy
        Assert.Null(Sound.ReplacementOf(Cue));
        Assert.False(Sound.Replace(SoundId.None, Boom));
        Assert.False(Sound.Replace(Cue, SoundId.None));
        Assert.Null(Sound.ReplacementOf(Cue));
        Assert.Null(Sound.ReplacementOf(SoundId.None));
        Assert.DoesNotContain(Calls, c => c.Op == "put");
    }

    [Fact]
    public void Each_mod_reads_its_own_replacement()
    {
        var other = HostAccess.CreateContext(new ModInfo("reader", "Reader", "1.0.0", "."), 78, ".");
        Assert.True(Sound.Replace(Cue, Boom));
        HostAccess.Current = other;
        Assert.Null(Sound.ReplacementOf(Cue));  // the writer's replacement is not this mod's
        Assert.True(Sound.Replace(Cue, Bang));
        Assert.Equal(Bang, Sound.ReplacementOf(Cue));
        HostAccess.Current = Mod;
        Assert.Equal(Boom, Sound.ReplacementOf(Cue));  // still the writer's own
        HostAccess.Current = other;
        Sound.Restore(Cue);
        Assert.Null(Sound.ReplacementOf(Cue));
        HostAccess.Current = Mod;
        Assert.Equal(Boom, Sound.ReplacementOf(Cue));  // another mod's Restore undoes only its own
        HostAccess.Current = null;
        Assert.Null(Sound.ReplacementOf(Cue));  // no mod: nothing of its own
        HostAccess.Current = Mod;
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_reads_null_and_never_throws()
    {
        Assert.True(Sound.Replace(Cue, Boom));
        Mod.Retire();  // kiln.assets reverts the mod's overrides
        Assert.Contains(Calls, c => c.Op == "revert");
        Assert.Null(Sound.ReplacementOf(Cue));
        // a new load of the same mod starts with nothing replaced
        var again = HostAccess.CreateContext(new ModInfo("writer", "Writer", "1.0.0", "."), 79, ".");
        HostAccess.Current = again;
        Assert.Null(Sound.ReplacementOf(Cue));
    }

    [Fact]
    public void Without_kiln_assets_Replace_is_false_and_the_read_null()
    {
        Backend.Tables.Remove(AssetsNative.Service);
        Swap(typeof(Assets), "_table", Box<AssetsNative.Table>(null));
        Assert.False(Assets.Available);
        Assert.False(Sound.Replace(Cue, Boom));
        Assert.Null(Sound.ReplacementOf(Cue));
    }

    [Fact]
    public void The_read_is_any_thread()
    {
        Assert.True(Sound.Replace(Cue, Boom));
        var mod = Mod;
        Assert.Equal(Boom, Task.Run(() =>
        {
            HostAccess.Current = mod;
            try
            {
                return Sound.ReplacementOf(Cue);
            }
            finally
            {
                HostAccess.Current = null;
            }
        }).Result);
        Assert.NotNull(typeof(Sound).GetMethod(nameof(Sound.ReplacementOf))!.GetCustomAttributes(typeof(AnyThreadAttribute), false).SingleOrDefault());
    }

    // [AnyThread]: the mod's own code on a thread of its own, with nothing flowed to it (no tick frame, no task of the mod's), reads
    // its replacement. The calling code's load context names the mod (ModContext.OwnerOfAssembly), as for Markers.Get and
    // Network.HandshakeProperty. The same code in no mod's load context reads null, and once the mod unloaded, its code still running
    // on such a thread makes a late call and reads null.
    [Fact]
    public void A_mods_own_code_on_a_thread_of_its_own_reads_its_replacement()
    {
        Assert.True(Sound.Replace(Cue, Boom));
        var other = HostAccess.CreateContext(new ModInfo("reader", "Reader", "1.0.0", "."), 78, ".");
        HostAccess.Current = other;
        Assert.True(Sound.Replace(OtherCue, Bang));
        HostAccess.Current = Mod;
        var alc = new System.Runtime.Loader.AssemblyLoadContext("sound-replacement-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(SoundBareThreadReads).Assembly.Location);
            ModContext.Remember(code, Mod);
            var read = code.GetType(typeof(SoundBareThreadReads).FullName!)!.GetMethod(nameof(SoundBareThreadReads.Read))!;
            Assert.Equal(Boom, (SoundId?)read.Invoke(null, [Cue]));         // its own, from its own thread
            Assert.Null((SoundId?)read.Invoke(null, [OtherCue]));           // another mod's replacement is not its own
            Assert.Null(SoundBareThreadReads.Read(Cue));                     // the same code in no mod's load context
            Mod.Retire();                                                    // its thread outlives it: a late call
            Assert.Null((SoundId?)read.Invoke(null, [Cue]));
            HostAccess.Current = other;
            Assert.Equal(Bang, Sound.ReplacementOf(OtherCue));               // the live mod still reads its own
        }
        finally
        {
            HostAccess.Current = Mod;
            alc.Unload();
        }
        var method = typeof(Sound).GetMethod(nameof(Sound.ReplacementOf))!;
        Assert.True(method.MethodImplementationFlags.HasFlag(System.Reflection.MethodImplAttributes.NoInlining));  // GetCallingAssembly
    }
}

/// <summary>Sound.ReplacementOf on a thread of its own with nothing flowed to it.
/// <see cref="SoundReplacementReadTests.A_mods_own_code_on_a_thread_of_its_own_reads_its_replacement"/> also loads this assembly
/// again in a collectible load context that names a mod and calls it there: that copy's read is the mod's own code.</summary>
public static class SoundBareThreadReads
{
    public static SoundId? Read(SoundId cue)
    {
        SoundId? seen = null;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = Sound.ReplacementOf(cue));
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
