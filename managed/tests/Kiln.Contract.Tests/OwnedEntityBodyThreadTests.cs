// SPDX-License-Identifier: MIT
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>OwnedEntityRecords.Body and Bodies (since 1.0) are server tick reads, as DefineBody: the mod's own code on a thread of its
/// own is told so (it used to read null, as if it had defined nothing), and once the mod has unloaded the same code's call is late and
/// reads null or empty without a throw, also from a thread that nothing flowed to. The tests of what they read are in Kiln.Saves.Tests
/// (OwnedEntityBodyReadTests); this one needs to load its own assembly again as a mod's code, which this project can do (it has no
/// module initializer of its own).</summary>
public sealed class OwnedEntityBodyThreadTests : IDisposable
{
    private static readonly TemplateInfo Horse = new(Guid.Parse("70c1d2e3-f4a5-4b6c-8d7e-9f8a7b6c5d4e"), "Mount_Horse", "Horse",
        TemplateKind.Creature, false, true);
    private readonly IKilnBackend _prior = Backend.Current;
    private readonly ModContext _mod = HostAccess.CreateContext(new ModInfo("stable-t", "Stable", "1.0.0", "."), 7301, ".");

    private sealed class TickOnly(IKilnBackend inner, Thread tick) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => Thread.CurrentThread == tick;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
    }

    public OwnedEntityBodyThreadTests() => Backend.Current = new TickOnly(_prior, Thread.CurrentThread);

    public void Dispose()
    {
        Backend.Current = _prior;
        HostAccess.Current = null;
        _mod.Retire();  // its definitions go with it
    }

    private T As<T>(Func<T> read)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = _mod;
        try { return read(); }
        finally { ModContext.CurrentMod = outer; }
    }

    [Fact]
    public void Off_the_tick_a_live_mod_is_told_and_its_late_call_reads_nothing_without_a_throw()
    {
        var def = new OwnedEntityBodyDefinition("stable-t:horse", Horse, 1, 0.6, 1.2, 1.8);
        As(() =>
        {
            OwnedEntityRecords.DefineBody(def);
            return 0;
        });
        var alc = new System.Runtime.Loader.AssemblyLoadContext("owned-body-reads-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(OwnedBodyBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _mod);
            var reads = code.GetType(typeof(OwnedBodyBareThreadReads).FullName!)!;
            (object? Value, Exception? Error) Run(string name, params object[] args) =>
                ((object?, Exception?))reads.GetMethod(name)!.Invoke(null, args)!;

            var body = Run(nameof(OwnedBodyBareThreadReads.Body), "stable-t:horse");
            Assert.IsType<InvalidOperationException>(body.Error);  // the mod's own thread: the tick rule, not a null
            Assert.Contains("tick thread", body.Error!.Message);
            Assert.IsType<InvalidOperationException>(Run(nameof(OwnedBodyBareThreadReads.Bodies)).Error);
            var outside = OwnedBodyBareThreadReads.Body("stable-t:horse");  // no mod's code off the tick: the rule as well
            Assert.IsType<InvalidOperationException>(outside.Error);
            Assert.Same(def, As(() => OwnedEntityRecords.Body("stable-t:horse")));  // on the tick it reads

            _mod.Retire();
            var late = Run(nameof(OwnedBodyBareThreadReads.Body), "stable-t:horse");  // its thread outlives it, no flow
            Assert.Null(late.Error);
            Assert.Null(late.Value);
            var lateAll = Run(nameof(OwnedBodyBareThreadReads.Bodies));
            Assert.Null(lateAll.Error);
            Assert.Empty((IReadOnlyList<OwnedEntityBodyDefinition>)lateAll.Value!);
        }
        finally { alc.Unload(); }
        // the late-call shapes of 1.0: its dead frame on the tick, a Kiln worker running it, a thread under its flow
        LateCalls.LateCall(_mod, () => Assert.Null(OwnedEntityRecords.Body("stable-t:horse")), () => OwnedEntityRuntime.BodiesOf(_mod).Count,
            refused: static _ => false);
        LateCalls.LateCall(_mod, () => Assert.Empty(OwnedEntityRecords.Bodies), () => OwnedEntityRuntime.BodiesOf(_mod).Count,
            refused: static _ => false);
        Assert.True(typeof(OwnedEntityRecords).GetMethod(nameof(OwnedEntityRecords.Body))!.MethodImplementationFlags
            .HasFlag(MethodImplAttributes.NoInlining));  // GetCallingAssembly names the reader
        Assert.True(typeof(OwnedEntityRecords).GetProperty(nameof(OwnedEntityRecords.Bodies))!.GetMethod!.MethodImplementationFlags
            .HasFlag(MethodImplAttributes.NoInlining));
    }
}

/// <summary>OwnedEntityRecords.Body and Bodies on a thread of its own with nothing flowed to it.
/// <see cref="OwnedEntityBodyThreadTests"/> also loads this assembly again in a collectible load context that names a mod and calls it
/// there: that copy's reads are the mod's own code.</summary>
public static class OwnedBodyBareThreadReads
{
    public static (object? Value, Exception? Error) Body(string id) => OnBareThread(() => OwnedEntityRecords.Body(id));

    public static (object? Value, Exception? Error) Bodies() => OnBareThread(() => OwnedEntityRecords.Bodies);

    private static (object? Value, Exception? Error) OnBareThread(Func<object?> read)
    {
        object? value = null;
        Exception? error = null;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() =>
            {
                try { value = read(); }
                catch (Exception e) { error = e; }
            });
            thread.Start();
        }
        thread.Join();
        return (value, error);
    }
}
