// SPDX-License-Identifier: MIT
// /system and the profiler's replies, over a stand-in kiln.types table with two systems.
using System.Reflection;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

public sealed class DevToolsSystemsTests : IDisposable
{
    private readonly IKilnBackend _before = Backend.Current;
    private readonly TypesTable _types = new();

    public DevToolsSystemsTests()
    {
        var mod = HostAccess.CreateContext(new ModInfo("systems-tools", "systems-tools", "1", "/tmp"), 457, "/tmp");
        HostAccess.Current = mod;
        try { KilnDevTools.Start(); }
        finally { HostAccess.Current = null; }
        Backend.Current = _types;
    }

    public void Dispose()
    {
        Backend.Current = _before;
        _types.Dispose();
    }

    private static CommandResult Run(string line) => Commands.Execute(CommandSource.Console, line);

    [Theory]
    [InlineData("system profile on", "did you mean /systems profile on?")]
    [InlineData("system Profile off", "did you mean /systems profile off?")]
    [InlineData("system top on", "did you mean /systems top?")]
    [InlineData("system list off", "did you mean /systems?")]
    [InlineData("system allon on", "did you mean /systems allon?")]
    [InlineData("system stamina on", "/systems find <words> searches them")]
    public void AnUnknownNameSaysSoInsteadOfFailing(string line, string hint)
    {
        var result = Run(line);
        Assert.False(result.Ok);
        Assert.StartsWith($"no system named '{line.Split(' ')[1]}'; ", result.Error);
        Assert.EndsWith(hint, result.Error);
        Assert.Empty(_types.Switched);
    }

    [Fact]
    public void AKnownNameStillSwitches()
    {
        var off = Run("system stamina_depletion_sprint off");
        Assert.True(off.Ok, off.Error);
        Assert.Contains("stamina_depletion_sprint is off", Assert.Single(off.Output));
        var on = Run("system stamina_depletion_sprint on");
        Assert.True(on.Ok, on.Error);
        Assert.Equal("stamina_depletion_sprint is on", Assert.Single(on.Output));
        Assert.Equal([false, true], _types.Switched);
    }

    [Fact]
    public void WithoutSystemsItSaysTheyAreUnavailable()
    {
        _types.Present = false;
        var result = Run("system profile on");
        Assert.False(result.Ok);
        Assert.StartsWith("the game's systems are unavailable: ", result.Error);
    }

    [Fact]
    public void WhoStartedTheProfilerIsToldOnceWhenItSwitchesItselfOff()
    {
        var started = Run("systems profile on");
        Assert.True(started.Ok, started.Error);
        // the command's own context: what is said to it later is not in the result's copy of the output
        var by = (CommandContext)typeof(KilnDevTools).GetField("_profileBy", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        KilnDevTools.WatchProfiler();
        Assert.Single(by.Output); // still running: nothing to say

        const string note = "the profiler switched itself off: it cost about 33.0 ms a step over 3 s (its limit is 3 ms)";
        _types.StopProfiler("2 systems; " + note);
        KilnDevTools.WatchProfiler();
        KilnDevTools.WatchProfiler();
        Assert.Equal(note + "; /systems top shows what it measured", Assert.Single(by.Output.Skip(1)));
        Assert.Equal(note, Assert.Single(Run("systems top").Output));
    }

    [Fact]
    public void AReplyDoesNotFollowAnEntityNumberIntoAnotherWorld()
    {
        Assert.True(Run("systems profile on").Ok);
        var by = (CommandContext)typeof(KilnDevTools).GetField("_profileBy", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var phase = Lifecycle.Phase;
        try
        {
            Lifecycle.Phase = ServerPhase.Booting;
            _types.StopProfiler("the profiler switched itself off: 8 consecutive calls cost over 3 ms each");
            KilnDevTools.WatchProfiler();
            Assert.Single(by.Output);
        }
        finally { Lifecycle.Phase = phase; }
    }

    [Fact]
    public void TopReportsElapsedSliceTimeAndShowsTheReasonWithResults()
    {
        _types.WithStats = true;
        const string note = "the profiler switched itself off: 8 consecutive calls cost over 3 ms each";
        _types.StopProfiler(note);
        var top = KilnDevTools.Top(1);
        Assert.Contains("elapsed", top);
        Assert.Contains("2.500 ms/s", top);
        Assert.Contains("4.0/s", top);
        Assert.EndsWith(note, top);
    }

    [Fact]
    public void StoppingTheProfilerByHandSaysNothingLater()
    {
        Assert.True(Run("systems profile on").Ok);
        var by = (CommandContext)typeof(KilnDevTools).GetField("_profileBy", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.True(Run("systems profile off").Ok);
        KilnDevTools.WatchProfiler();
        Assert.Single(by.Output);
    }

    // kiln.types' table as Kiln.Api reads it (TypesNative.Table): only the entries these commands call.
    private sealed class TypesTable : IKilnBackend, IDisposable
    {
        private static readonly string[] Names = ["fall_damage_infliction", "stamina_depletion_sprint"];
        private readonly List<nint> _memory = [];
        private readonly List<Delegate> _calls = [];
        private readonly nint _table;
        private readonly nint[] _names;
        private readonly bool[] _off = new bool[Names.Length];
        private nint _detail;
        private nuint _detailLength;
        private bool _profiling;

        public bool Present = true;
        public bool WithStats;
        public List<bool> Switched { get; } = [];

        [StructLayout(LayoutKind.Sequential)] private record struct Str(nint Ptr, nuint Len);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetStatusFn(nint status);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint CountFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InfoFn(uint index, nint info);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FindFn(Str name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SwitchFn(ulong owner, uint index, [MarshalAs(UnmanagedType.I1)] bool on);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ProfileFn([MarshalAs(UnmanagedType.I1)] bool on);

        public TypesTable()
        {
            _names = Names.Select(n => Keep(Marshal.StringToCoTaskMemUTF8(n))).ToArray();
            var size = Marshal.SizeOf<TypesNative.Table>();
            _table = Keep(Marshal.AllocCoTaskMem(size));
            Marshal.Copy(new byte[size], 0, _table, size);
            Marshal.WriteInt32(_table, 0, size);                        // ServiceHeader: size, version
            Marshal.WriteInt32(_table, 4, (int)TypesNative.Version);
            Set("GetStatus", new GetStatusFn(GetStatus));
            Set("SystemCount", new CountFn(() => (uint)Names.Length));
            Set("SystemInfo", new InfoFn(SystemInfo));
            Set("SystemFind", new FindFn(n => Array.IndexOf(Names, Marshal.PtrToStringUTF8(n.Ptr, (int)n.Len))));
            Set("SystemSetEnabled", new SwitchFn((_, i, on) => { _off[i] = !on; Switched.Add(on); return 0; }));
            Set("Profile", new ProfileFn(on => { _profiling = on; if (on) _detailLength = 0; return 0; }));
        }

        public void StopProfiler(string detail)
        {
            _profiling = false;
            _detail = Keep(Marshal.StringToCoTaskMemUTF8(detail));
            _detailLength = (nuint)System.Text.Encoding.UTF8.GetByteCount(detail);
        }

        private nint Keep(nint memory) { _memory.Add(memory); return memory; }

        private void Set<T>(string field, T call) where T : Delegate
        {
            _calls.Add(call);
            Marshal.WriteIntPtr(_table, (int)Marshal.OffsetOf<TypesNative.Table>(field), Marshal.GetFunctionPointerForDelegate(call));
        }

        private static int At<T>(string field) => (int)Marshal.OffsetOf<T>(field);

        private int GetStatus(nint status)
        {
            Marshal.WriteByte(status, At<TypesNative.Status>("Systems"), 1);
            if (WithStats) Marshal.WriteInt64(status, At<TypesNative.Status>("ProfileSeconds"), BitConverter.DoubleToInt64Bits(2));
            Marshal.WriteByte(status, At<TypesNative.Status>("Profiling"), (byte)(_profiling ? 1 : 0));
            var detail = At<TypesNative.Status>("Detail");
            Marshal.WriteIntPtr(status, detail, _detail);
            Marshal.WriteIntPtr(status, detail + nint.Size, (nint)_detailLength);
            return 0;
        }

        private int SystemInfo(uint index, nint info)
        {
            Marshal.WriteInt32(info, At<TypesNative.SystemInfo>("Index"), (int)index);
            var name = At<TypesNative.SystemInfo>("Name");
            Marshal.WriteIntPtr(info, name, _names[index]);
            Marshal.WriteIntPtr(info, name + nint.Size, Names[index].Length);
            Marshal.WriteByte(info, At<TypesNative.SystemInfo>("Enabled"), (byte)(_off[index] ? 0 : 1));
            if (WithStats && index == 0)
            {
                Marshal.WriteInt64(info, At<TypesNative.SystemInfo>("Calls"), 8);
                Marshal.WriteInt64(info, At<TypesNative.SystemInfo>("Ms"), BitConverter.DoubleToInt64Bits(5));
            }
            return 0;
        }

        public void Dispose()
        {
            foreach (var m in _memory) Marshal.FreeCoTaskMem(m);
        }

        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Present && name == TypesNative.Name ? _table : 0;
        public ulong OwnerCreate(string id) => 321;
    }
}
