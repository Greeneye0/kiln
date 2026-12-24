// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>FoeSight (since 0.2.0-dev.33.28): what reaches kiln.npcai's sight_set and sight_get, under an owner of the calling mod's
/// that Factions.Reset does not release, what the answers become, and the refusals at the call. Over a fake kiln.npcai table; what the
/// game then sees is kiln.npcai's host tests (native/services/npcai/tests/sight_test.cpp).</summary>
public sealed unsafe class FoeSightTests : IDisposable
{
    private static readonly FieldInfo TableField = typeof(AiNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo LookedField = typeof(AiNative).GetField("_looked", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _table = TableField.GetValue(null), _looked = LookedField.GetValue(null);
    private AiNative.Table* _fake;
    private readonly List<ModContext> _contexts = [];
    private readonly List<string> _dirs = [];

    private static readonly List<string> Calls = [];
    private static readonly List<string> Opened = [];
    private static int _answer;
    private static AiNative.Sight _sight;

    [UnmanagedCallersOnly]
    private static uint OwnerOpen(AiNative.Str name)
    {
        Opened.Add(Marshal.PtrToStringUTF8((nint)name.Ptr, (int)name.Len));
        return (uint)Opened.Count;
    }

    [UnmanagedCallersOnly]
    private static int OwnerRelease(uint owner)
    {
        Calls.Add($"release {Opened[(int)owner - 1]}");
        return AiNative.Ok;
    }

    [UnmanagedCallersOnly]
    private static int SightSet(uint owner, uint e, float factor, float seconds)
    {
        Calls.Add(FormattableString.Invariant($"sight_set {Opened[(int)owner - 1]} {e} {factor} {seconds}"));
        return _answer;
    }

    [UnmanagedCallersOnly]
    private static int SightGet(uint owner, uint e, AiNative.Sight* s)
    {
        Calls.Add($"sight_get {(owner == 0 ? "nobody" : Opened[(int)owner - 1])} {e}");
        if (s->Size != sizeof(AiNative.Sight)) return AiNative.InvalidArgument;
        *s = _sight;
        return AiNative.Ok;
    }

    private void Install(uint size = 0)
    {
        Calls.Clear();
        Opened.Clear();
        _answer = AiNative.Ok;
        _sight = new AiNative.Sight { Size = (uint)sizeof(AiNative.Sight), Available = 1, Factor = 1, Seconds = -1, OwnFactor = 1, OwnSeconds = -1 };
        _fake = (AiNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AiNative.Table));
        _fake->HeaderSize = size == 0 ? (uint)sizeof(AiNative.Table) : size;
        _fake->HeaderVersion = AiNative.Version;
        _fake->OwnerOpen = &OwnerOpen;
        _fake->OwnerRelease = &OwnerRelease;
        _fake->SightSet = &SightSet;
        _fake->SightGet = &SightGet;
        TableField.SetValue(null, Pointer.Box(_fake, typeof(AiNative.Table*)));
        LookedField.SetValue(null, true);
    }

    private static void NoTable()
    {
        TableField.SetValue(null, Pointer.Box(null, typeof(AiNative.Table*)));
        LookedField.SetValue(null, true);
    }

    private ModContext Mod()
    {
        var id = $"sight-{Guid.NewGuid():N}"[..18];
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-sight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var context = HostAccess.CreateContext(new ModInfo(id, id, "1", dir), (ulong)(7100 + _contexts.Count), ".");
        _contexts.Add(context);
        return context;
    }

    public void Dispose()
    {
        ModContext.CurrentMod = null;
        foreach (var c in _contexts) AiRuntime.Retire(c.Info.Id);   // the table is still the fake one: no owner of it stays behind
        TableField.SetValue(null, _table);
        LookedField.SetValue(null, _looked);
        if (_fake != null) NativeMemory.Free(_fake);
        foreach (var c in _contexts) c.Retire();
        foreach (var d in _dirs)
            try { Directory.Delete(d, recursive: true); }
            catch (IOException) { }
    }

    [Fact]
    public void ASettingGoesToKilnNpcaiUnderTheCallingModsSightOwner()
    {
        Install();
        var mod = Mod();
        ModContext.CurrentMod = mod;
        var player = new EntityId(12);
        FoeSight.Set(player, 0.6);
        FoeSight.Set(player, 0, 8);
        FoeSight.Set(player, 1.5, 86400);
        FoeSight.Reset(player);
        FoeSight.Reset(EntityId.None);
        var owner = $"mod:{mod.Info.Id}:sight";
        Assert.Equal([$"sight_set {owner} 12 0.6 0", $"sight_set {owner} 12 0 8", $"sight_set {owner} 12 1.5 86400", $"sight_set {owner} 12 1 0"], Calls);
    }

    [Fact]
    public void FactionsResetLeavesItAndUnloadingTakesIt()
    {
        Install();
        var mod = Mod();
        ModContext.CurrentMod = mod;
        FoeSight.Set(new EntityId(12), 0.6);
        Calls.Clear();
        Factions.Reset();
        Assert.Equal([$"release mod:{mod.Info.Id}"], Calls);
        Calls.Clear();
        AiRuntime.Retire(mod.Info.Id);
        Assert.Contains($"release mod:{mod.Info.Id}:sight", Calls);
        // a mod that never set any: no owner is opened for it as it goes
        var other = Mod();
        AiRuntime.Retire(other.Info.Id);
        Assert.DoesNotContain($"mod:{other.Info.Id}:sight", Opened);
    }

    [Fact]
    public void OfSaysWhatCountsAndWhatIsMine()
    {
        Install();
        ModContext.CurrentMod = Mod();
        var player = new EntityId(12);
        Assert.Equal(new FoeSightFactor(), FoeSight.Of(player));
        Assert.Equal(1, FoeSight.Of(player).Factor);
        _sight.Factor = 0.375f;
        _sight.Seconds = 4;
        _sight.OwnFactor = 0.75f;
        Assert.Equal(new FoeSightFactor { Factor = 0.375, Seconds = 4, Mine = 0.75 }, FoeSight.Of(player));
        _sight.OwnSeconds = 9;
        Assert.Equal(9, FoeSight.Of(player).MineSeconds);
        // no mod's code, no entity: still an answer
        ModContext.CurrentMod = null;
        _sight.OwnFactor = 1;
        _sight.OwnSeconds = -1;
        Calls.Clear();
        Assert.Equal(new FoeSightFactor { Factor = 0.375, Seconds = 4 }, FoeSight.Of(player));
        Assert.Equal(["sight_get nobody 12"], Calls);
        Assert.Equal(new FoeSightFactor(), FoeSight.Of(EntityId.None));
    }

    [Fact]
    public void TheCallRefusesWhatCannotBeAndSaysWhy()
    {
        Install();
        ModContext.CurrentMod = Mod();
        var player = new EntityId(12);
        Assert.Throws<ArgumentException>(() => FoeSight.Set(EntityId.None, 0.6));
        foreach (var factor in new[] { -0.1, double.NaN, double.NegativeInfinity, double.PositiveInfinity, 1e39 })
            Assert.Contains("0 or more", Assert.Throws<ArgumentOutOfRangeException>(() => FoeSight.Set(player, factor)).Message);
        foreach (var seconds in new[] { -1, double.NaN, double.PositiveInfinity, 1e13 })
            Assert.Throws<ArgumentOutOfRangeException>(() => FoeSight.Set(player, 0.6, seconds));
        Assert.Empty(Calls);
        _answer = AiNative.NotFound;
        Assert.Throws<KeyNotFoundException>(() => FoeSight.Set(player, 0.6));
        ModContext.CurrentMod = null;
        Assert.Throws<InvalidOperationException>(() => FoeSight.Set(player, 0.6));
        Assert.Throws<InvalidOperationException>(() => FoeSight.Reset(player));
    }

    // Code of a mod that already unloaded (its thread, a timer, an await) sets and gives back nothing: a reload of the mod owns its id now.
    [Fact]
    public void ALateCallSetsAndGivesBackNothing()
    {
        Install();
        var old = Mod();
        var calls = () => string.Join("|", Calls);
        Kiln.TestKit.LateCalls.LateCall(old, () => FoeSight.Set(new EntityId(12), 0.6, 30), calls, refused: static _ => false);
        Kiln.TestKit.LateCalls.LateCall(old, () => FoeSight.Reset(new EntityId(12)), calls, refused: static _ => false);
        Assert.Empty(Calls);
        // the instance on the thread as it unloads: the same checks, then nothing; what counts still reads, under nobody's id
        ModContext.CurrentMod = old;
        Assert.Throws<ArgumentException>(() => FoeSight.Set(EntityId.None, 0.6));
        FoeSight.Set(new EntityId(12), 0.6);
        FoeSight.Reset(new EntityId(12));
        Assert.Empty(Calls);
        _sight.Factor = 0.375f;
        Assert.Equal(new FoeSightFactor { Factor = 0.375 }, FoeSight.Of(new EntityId(12)));
        Assert.Equal(["sight_get nobody 12"], Calls);
    }

    [Fact]
    public void Seconds_above_one_day_warns_once_and_reaches_native()
    {
        Install();
        var mod = Mod();
        ModContext.CurrentMod = mod;
        var player = new EntityId(12);
        var logs = new List<string>();
        var previous = Backend.Current;
        Backend.Current = new CaptureBackend(logs);
        try
        {
            FoeSight.Set(player, 0.5, 90000);
            FoeSight.Set(player, 0.4, 172800);
        }
        finally { Backend.Current = previous; }
        var owner = $"mod:{mod.Info.Id}:sight";
        Assert.Equal([$"sight_set {owner} 12 0.5 90000", $"sight_set {owner} 12 0.4 172800"], Calls);
        Assert.Single(logs, l => l.StartsWith("Warn:", StringComparison.Ordinal) && l.Contains("86400"));
    }

    private sealed class CaptureBackend(List<string> lines) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) => lines.Add($"{level}: {text}");
        public nint Service(string name, uint minVersion) => 0;
    }

    [Fact]
    public void WhereItCannotWorkOnlySetThrows()
    {
        // a client that joined a world: the table is there, no server world runs
        Install();
        ModContext.CurrentMod = Mod();
        var player = new EntityId(12);
        Assert.True(FoeSight.Available);
        _sight.Available = 0;
        _answer = AiNative.Unavailable;
        Assert.False(FoeSight.Available);
        Assert.Contains("no world runs in this process", Assert.Throws<NotSupportedException>(() => FoeSight.Set(player, 0.6)).Message);
        // an older kiln.npcai, whose table ends before the two functions
        _fake->HeaderSize = (uint)(8 + 12 * sizeof(nint));
        Elsewhere(player);
        // and none at all
        NoTable();
        Elsewhere(player);
    }

    private static void Elsewhere(EntityId player)
    {
        Calls.Clear();
        Assert.False(FoeSight.Available);
        Assert.ThrowsAny<NotSupportedException>(() => FoeSight.Set(player, 0.6));
        FoeSight.Reset(player);
        Assert.Equal(new FoeSightFactor(), FoeSight.Of(player));
        Assert.Empty(Calls);
    }
}
