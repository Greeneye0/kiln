// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kiln;
using Kiln.TestKit;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
namespace Kiln.PlayerAnimTests;

public sealed unsafe class DefineTests
{
    private const string ModId = "playeranim-probe";
    private static int graph;
    private static int calls;
    private static int defineRc;
    private static string defineReport = "";
    private static bool growing;   // claims one byte more than any buffer it is given, as a broken service might
    private static int stagings;   // definitions the fake service kept
    private static string? lastJson;
    [StructLayout(LayoutKind.Sequential)]
    private struct Str { public byte* Ptr; public nuint Len; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int State() => graph;
    // define_json as the native service answers it (playeranim.cpp t_define): *length is the report's length; a report
    // buffer too small for it is KILN_ERR_BUFFER_TOO_SMALL with nothing kept; otherwise the rc, kept when OK, and the report.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Define(Str text, byte* output, nuint capacity, nuint* length)
    {
        calls++;
        lastJson = Encoding.UTF8.GetString(text.Ptr, (int)text.Len);
        var report = Encoding.UTF8.GetBytes(defineReport);
        var needed = growing ? capacity + 1 : (nuint)report.Length;
        if (length != null) *length = needed;
        if (output != null && capacity < needed) return 5;
        if (defineRc == 0) stagings++;
        if (output != null) report.CopyTo(new Span<byte>(output, (int)capacity));
        return defineRc;
    }

    private sealed class NoGameData : IReadOnlyGameData
    {
        public BootDataResult Read(string key) => new(false, "no game data in this test", null);
    }

    /// <summary>A boot-author frame as Kiln.Host's RunBootAuthor opens it (Kiln.Api's internal constructor).</summary>
    private static BootContext Frame(string mod, ulong generation, bool open = true, bool bootOn = true)
    {
        var ctor = typeof(BootContext).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(string), typeof(ulong), typeof(BootRoles), typeof(IReadOnlyGameData)], null)!;
        var boot = (BootContext)ctor.Invoke([mod, generation, BootRoles.DedicatedServer, new NoGameData()]);
        typeof(BootContext).GetProperty("Open", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boot, open);
        typeof(BootContext).GetProperty("BootOn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boot, bootOn);
        return boot;
    }

    /// <summary>Runs <paramref name="body"/> on the harness thread with the probe mod as the calling mod and
    /// <paramref name="frame"/> as the thread's boot-author frame (null: none, as in OnLoad or a tick), over a
    /// kiln.playeranim table with only state and define_json.</summary>
    private static void WithTable(int state, Func<BootContext?> frame, Action body)
    {
        WithNativeTable(state, kiln =>
        {
            var mod = kiln.Load<ProbeMod>(new ModManifest(ModId));
            kiln.Step();
            var bootFrame = typeof(BootContext).Assembly.GetType("Kiln.BootFrame")!.GetField("Current", BindingFlags.Static | BindingFlags.NonPublic)!;
            var ran = false;
            kiln.As(mod, () =>
            {
                bootFrame.SetValue(null, frame());
                try { body(); ran = true; }
                finally { bootFrame.SetValue(null, null); }
            });
            Assert.True(ran);
        });
    }

    private static void WithNativeTable(int state, Action<KilnHarness> run)
    {
        var field = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var table = (byte*)NativeMemory.AllocZeroed(104);
        *(uint*)table = 104; *(uint*)(table + 4) = 1;
        ((nint*)(table + 8))[0] = (nint)(delegate* unmanaged[Cdecl]<int>)&State;
        ((nint*)(table + 8))[7] = (nint)(delegate* unmanaged[Cdecl]<Str, byte*, nuint, nuint*, int>)&Define;
        graph = state; calls = 0; stagings = 0; lastJson = null;
        field.SetValue(null, Pointer.Box(table, field.FieldType));
        try
        {
            using var kiln = new KilnHarness();
            run(kiln);
        }
        finally { field.SetValue(null, Pointer.Box(null, field.FieldType)); NativeMemory.Free(table); }
    }

    [Fact]
    public void Host_runs_the_author_once_and_the_runtime_instance_cannot_reopen_its_frame()
    {
        defineRc = 0; defineReport = """{"status":"pending"}""";
        WithNativeTable(2, kiln =>
        {
            // TestKit supplies the boot generation. Kiln.Host.RunBootAuthor creates the mod, frame and context.
            var folder = Directory.CreateDirectory(Path.Combine(kiln.KilnDirectory, "author")).FullName;
            File.Copy(typeof(BootProbe).Assembly.Location, Path.Combine(folder, "Author.dll"));
            File.WriteAllText(Path.Combine(folder, "kiln.mod.json"), """
                {"id":"playeranim-probe","name":"Boot probe","version":"1.0.0","apiVersion":"0.2",
                 "entryAssembly":"Author.dll","entryType":"Kiln.PlayerAnimTests.BootProbe",
                 "boot":true,"side":"both","clients":"mod"}
                """);
            var run = kiln.BootPhase.Run(folder);
            Assert.True(run.Ok, run.Reason);
            Assert.Equal(BootModState.Committed, run.State);
            Assert.Equal(1, calls);
            using var doc = JsonDocument.Parse(lastJson!);
            Assert.Equal(ModId, doc.RootElement.GetProperty("mod").GetString());
            Assert.Equal(1UL, doc.RootElement.GetProperty("generation").GetUInt64());
            var mod = kiln.LoadFolder(folder);
            kiln.Boot();
            Assert.True(mod.IsLoaded, mod.Error);
            kiln.Unload(mod);
            var reload = Mods.LoadAsync(ModId);
            kiln.Step(2);
            Assert.True(reload.Result.Ok, reload.Result.Message);
            Assert.Equal(1, calls);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void DefineUsesUnavailableExceptionOnlyWhenGraphIsOff(int state)
    {
        WithTable(state, () => null, () =>
        {
            if (state == 0)
            {
                var error = Assert.Throws<KilnUnavailableException>(() => PlayerAnimStates.Define(new("slash", "slash", "Parry_FullBody")));
                Assert.Contains("anim.player_states", error.Message);
                Assert.Equal(0, calls);
            }
            else
            {
                // outside OnBoot (OnLoad, a tick): refused with the reason, nothing sent to the service, nothing kept
                var result = PlayerAnimStates.Define(new("slash", "slash", "Parry_FullBody"));
                Assert.Equal(PlayerAnimStateStatus.Refused, result.Status);
                Assert.False(result.Ok);
                Assert.Contains("definitions from code", result.Reason);
                Assert.Contains("not available", result.Reason);
                Assert.Contains("OnBoot", result.Reason);
                Assert.Equal(0, calls);
            }
        });
    }

    [Theory]
    [InlineData("second-author")]
    [InlineData("first-author")]  // TestKit gives a replacement instance the same id and generation.
    public void Earlier_authors_callback_cannot_use_the_next_authors_boot_frame(string nextId)
    {
        defineRc = 0; defineReport = """{"status":"pending"}""";
        WithNativeTable(2, kiln =>
        {
            // Cancel runs earlier registrations on the second author's thread. Only Register
            // restores the first author's flow. A failed constructor never got a bound context.
            using var source = new CancellationTokenSource();
            var refused = new List<string>();
            var previous = AppContext.GetData(CallbackProbe.Key);
            try
            {
                foreach (var slot in new[] { "failed-author", "first-author", "second-author" })
                {
                    var id = slot == "second-author" ? nextId : slot;
                    AppContext.SetData(CallbackProbe.Key, (source, refused, slot == "first-author"));
                    var probe = slot == "failed-author" ? typeof(FailedConstructorProbe) : typeof(CallbackProbe);
                    var folder = Directory.CreateDirectory(Path.Combine(kiln.KilnDirectory, slot)).FullName;
                    File.Copy(probe.Assembly.Location, Path.Combine(folder, "Author.dll"));
                    File.WriteAllText(Path.Combine(folder, "kiln.mod.json"), $$"""
                        {"id":"{{id}}","name":"Callback probe","version":"1.0.0","apiVersion":"0.2",
                         "entryAssembly":"Author.dll","entryType":"{{probe.FullName}}",
                         "boot":true,"side":"both","clients":"mod"}
                        """);
                    var run = kiln.BootPhase.Run(folder);
                    if (id == "failed-author") Assert.Equal(BootModState.ExcludedCallback, run.State);
                    else Assert.True(run.Ok, run.Reason);
                }
                Assert.Contains("flowed", refused);
                Assert.Contains("unflowed", refused);
                Assert.Contains("unbound", refused);
                Assert.Contains("indirect", refused);
                Assert.Equal(1, calls);
                using var doc = JsonDocument.Parse(lastJson!);
                Assert.Equal(nextId, doc.RootElement.GetProperty("mod").GetString());
                Assert.Equal("own", doc.RootElement.GetProperty("name").GetString());
            }
            finally { AppContext.SetData(CallbackProbe.Key, previous); }
        });
    }

    [Fact]
    public void Define_does_not_replace_invalid_text_with_another_states_name_or_clip()
    {
        defineRc = 0; defineReport = """{"status":"pending"}""";
        WithTable(2, () => Frame(ModId, 1), () =>
        {
            foreach (var invalid in new PlayerAnimState[] {
                new("bad\ud800", "clip", "Parry_FullBody"),
                new("state", "clip\udc00", "Parry_FullBody"),
                new("state", "clip", "Parry\ud800_FullBody") })
            {
                var result = PlayerAnimStates.Define(invalid);
                Assert.True(result.Status == PlayerAnimStateStatus.Refused, $"{result.Status} with {lastJson}");
                Assert.Contains("Unicode", result.Reason);
            }
            Assert.Equal(0, calls);
            var actual = PlayerAnimStates.Define(new("bad\ufffd", "clip\U0001f409", "Parry_FullBody"));
            Assert.Equal(PlayerAnimStateStatus.Pending, actual.Status);
            Assert.Equal(1, calls);
        });
    }

    [Theory]
    [InlineData(1)]  // waiting: files define states
    [InlineData(2)]  // untouched: no file defines one
    public void Define_in_the_mods_own_OnBoot_stages_the_state_with_its_boot_generation(int state)
    {
        defineRc = 0; defineReport = """{"status":"pending"}""";
        WithTable(state, () => Frame(ModId, 7), () =>
        {
            var result = PlayerAnimStates.Define(new("lunge", "lunge-clip", "SM_Main/Parry_FullBody") { BlendIn = 0.25f, Loop = false, Speed = 1.5f });
            Assert.Equal(1, calls);
            Assert.Equal(1, stagings);
            Assert.Equal(PlayerAnimStateStatus.Pending, result.Status);
            Assert.False(result.Ok);  // staged is not accepted: the merge decides, Find tells after it
            Assert.Equal("staged for this boot's graph merge", result.Reason);
            Assert.Equal(ModId, result.Mod);
            Assert.Equal("lunge", result.Name);
            Assert.Equal(PlayerAnimStates.GuidOf(ModId, "lunge"), result.Guid);
            Assert.Equal(PlayerAnimStates.IdOf(result.Guid), result.Id);
            // the boot form of define_json: the author, its generation, the state as player-states.json writes it
            using var doc = JsonDocument.Parse(lastJson!);
            var root = doc.RootElement;
            Assert.Equal(["mod", "generation", "name", "playerState"], root.EnumerateObject().Select(p => p.Name));
            Assert.Equal(ModId, root.GetProperty("mod").GetString());
            Assert.Equal(7UL, root.GetProperty("generation").GetUInt64());
            Assert.Equal("lunge", root.GetProperty("name").GetString());
            var s = root.GetProperty("playerState");
            Assert.Equal(["clip", "like", "blendIn", "loop", "speed"], s.EnumerateObject().Select(p => p.Name));
            Assert.Equal("lunge-clip", s.GetProperty("clip").GetString());
            Assert.Equal("SM_Main/Parry_FullBody", s.GetProperty("like").GetString());
            Assert.Equal(0.25f, s.GetProperty("blendIn").GetSingle());
            Assert.False(s.GetProperty("loop").GetBoolean());
            Assert.Equal(1.5f, s.GetProperty("speed").GetSingle());
        });
    }

    [Fact]
    public void Define_in_OnBoot_leaves_unset_properties_to_the_neighbour()
    {
        defineRc = 0; defineReport = """{"status":"pending"}""";
        WithTable(1, () => Frame(ModId, 3), () =>
        {
            PlayerAnimStates.Define(new("plain", "c", "Parry_FullBody"));
            using var doc = JsonDocument.Parse(lastJson!);
            Assert.Equal(["clip", "like"], doc.RootElement.GetProperty("playerState").EnumerateObject().Select(p => p.Name));
        });
    }

    [Theory]
    [InlineData(1, """{"status":"refused","reason":"mod playeranim-probe, state lunge: already declared in this start's OnBoot with another definition"}""", "already declared")]
    [InlineData(1, """{"status":"refused","reason":"mod playeranim-probe, state lunge: like 'a/b/c': State or Machine/State"}""", "State or Machine/State")]
    [InlineData(3, """{"status":"refused","reason":"the player's graph was already merged in this process"}""", "already merged")]
    [InlineData(1, "", "error 1")]
    [InlineData(3, "", "no longer takes")]
    public void Define_in_OnBoot_reports_the_services_refusal(int rc, string report, string expected)
    {
        defineRc = rc; defineReport = report;
        WithTable(1, () => Frame(ModId, 7), () =>
        {
            var result = PlayerAnimStates.Define(new("lunge", "lunge-clip", "Parry_FullBody"));
            Assert.Equal(1, calls);
            Assert.Equal(PlayerAnimStateStatus.Refused, result.Status);
            Assert.False(result.Ok);
            Assert.Contains(expected, result.Reason);
        });
    }

    // The rc decides: OK is staged (pending, never live), anything else refused. A missing, malformed or contrary report
    // only ever supplies a refusal's reason.
    [Theory]
    [InlineData(0, "", PlayerAnimStateStatus.Pending, "staged")]
    [InlineData(0, "not json {", PlayerAnimStateStatus.Pending, "staged")]
    [InlineData(0, """{"status":"live"}""", PlayerAnimStateStatus.Pending, "staged")]
    [InlineData(0, """{"status":"refused","reason":"contrary"}""", PlayerAnimStateStatus.Pending, "staged")]
    [InlineData(1, """{"status":"pending"}""", PlayerAnimStateStatus.Refused, "error 1")]
    [InlineData(1, """{"status":"live"}""", PlayerAnimStateStatus.Refused, "error 1")]
    [InlineData(1, "not json {", PlayerAnimStateStatus.Refused, "error 1")]
    [InlineData(1, """{"reason":"\ud800"}""", PlayerAnimStateStatus.Refused, "error 1")]
    [InlineData(2, "", PlayerAnimStateStatus.Refused, "error 2")]
    public void Define_in_OnBoot_takes_its_answer_from_the_rc_never_from_the_report(int rc, string report, PlayerAnimStateStatus status, string expected)
    {
        defineRc = rc; defineReport = report;
        WithTable(1, () => Frame(ModId, 7), () =>
        {
            var result = PlayerAnimStates.Define(new("lunge", "lunge-clip", "Parry_FullBody"));
            Assert.Equal(status, result.Status);
            Assert.False(result.Ok);
            Assert.Contains(expected, result.Reason);
            Assert.Equal(1, calls);
        });
    }

    [Theory]
    [InlineData(0, PlayerAnimStateStatus.Pending, 1)]
    [InlineData(1, PlayerAnimStateStatus.Refused, 0)]
    public void Define_in_OnBoot_reads_a_long_report_on_the_retry_and_stages_once(int rc, PlayerAnimStateStatus status, int kept)
    {
        // longer than the first 4096-byte buffer: the first call keeps nothing and says how long the report is
        var reason = "mod playeranim-probe, state lunge: " + new string('r', 5000);
        defineRc = rc;
        defineReport = rc == 0
            ? JsonSerializer.Serialize(new { status = "pending", note = new string('n', 5000) })
            : JsonSerializer.Serialize(new { status = "refused", reason });
        WithTable(1, () => Frame(ModId, 7), () =>
        {
            var result = PlayerAnimStates.Define(new("lunge", "lunge-clip", "Parry_FullBody"));
            Assert.Equal(2, calls);
            Assert.Equal(kept, stagings);
            Assert.Equal(status, result.Status);
            if (rc != 0) Assert.Equal(reason, result.Reason);
        });
    }

    [Fact]
    public void Define_in_OnBoot_refuses_when_the_report_never_fits()
    {
        defineRc = 0; defineReport = """{"status":"pending"}"""; growing = true;
        try
        {
            WithTable(1, () => Frame(ModId, 7), () =>
            {
                var result = PlayerAnimStates.Define(new("lunge", "lunge-clip", "Parry_FullBody"));
                Assert.Equal(3, calls);
                Assert.Equal(0, stagings);
                Assert.Equal(PlayerAnimStateStatus.Refused, result.Status);
                Assert.Contains("error 5", result.Reason);
            });
        }
        finally { growing = false; }
    }

    public static TheoryData<string, ulong, bool, bool, string> WrongFrames => new()
    {
        { "other-mod", 7, true, true, "own OnBoot" },          // a frame of another mod on this thread
        { ModId, 7, false, true, "closed" },                     // a frame that has returned
        { ModId, 7, true, false, "mods.boot is off" },           // the boot phase is switched off
        { ModId, 0, true, true, "generation" },
    };

    [Theory]
    [MemberData(nameof(WrongFrames))]
    public void Define_outside_the_mods_own_open_OnBoot_never_reaches_a_boot_generation(string frameMod, ulong generation, bool open, bool bootOn, string expected)
    {
        defineRc = 0; defineReport = """{"status":"pending"}""";
        WithTable(1, () => Frame(frameMod, generation, open, bootOn), () =>
        {
            var result = PlayerAnimStates.Define(new("lunge", "lunge-clip", "Parry_FullBody"));
            Assert.Equal(PlayerAnimStateStatus.Refused, result.Status);
            Assert.Contains(expected, result.Reason);
            Assert.Equal(ModId, result.Mod);  // the calling mod, never the frame's
            Assert.Equal(0, calls);
        });
    }

    [Fact]
    public void Define_validates_before_it_looks_for_a_frame()
    {
        WithTable(1, () => Frame(ModId, 7), () =>
        {
            Assert.Throws<ArgumentException>(() => PlayerAnimStates.Define(new("a/b", "c", "Parry_FullBody")));
            Assert.Throws<ArgumentException>(() => PlayerAnimStates.Define(new("a", "", "Parry_FullBody")));
            Assert.Throws<ArgumentOutOfRangeException>(() => PlayerAnimStates.Define(new("a", "c", "Parry_FullBody") { BlendIn = -1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => PlayerAnimStates.Define(new("a", "c", "Parry_FullBody") { BlendIn = float.PositiveInfinity }));
            Assert.Throws<ArgumentOutOfRangeException>(() => PlayerAnimStates.Define(new("a", "c", "Parry_FullBody") { Speed = 0 }));
            Assert.Equal(0, calls);
            // blendIn above 5 is accepted (known to work 0..5; native merge warns)
            defineRc = 0; defineReport = """{"status":"pending"}""";
            Assert.Equal(PlayerAnimStateStatus.Pending, PlayerAnimStates.Define(new("a", "c", "Parry_FullBody") { BlendIn = 6 }).Status);
        });
    }

    [Fact]
    public void The_shipped_Define_keeps_one_signature_for_inferred_and_typed_delegates()
    {
        // A second overload under the name would break `var f = PlayerAnimStates.Define;` (no natural type) in old source.
        var inferred = PlayerAnimStates.Define;
        Func<PlayerAnimState, PlayerAnimDefineResult> typed = PlayerAnimStates.Define;
        Assert.Equal(typed.Method, inferred.Method);
        var defines = typeof(PlayerAnimStates).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "Define").ToArray();
        var only = Assert.Single(defines);
        Assert.Equal(typeof(PlayerAnimDefineResult), only.ReturnType);
        Assert.Equal([typeof(PlayerAnimState)], only.GetParameters().Select(p => p.ParameterType));
    }
}

public sealed class ProbeMod : Mod
{
    public override void OnLoad() { }
}

public sealed class FailedConstructorProbe : Mod
{
    public FailedConstructorProbe()
    {
        var (source, refused, _) = CallbackProbe.Inputs;
        source.Token.UnsafeRegister(_ =>
        {
            var define = PlayerAnimStates.Define;
            var direct = define(new("unbound", "x", "Parry_FullBody"));
            // The framework invokes the delegate with the failed author's code still on the stack.
            var indirect = (PlayerAnimDefineResult)define.DynamicInvoke(new PlayerAnimState("indirect", "x", "Parry_FullBody"))!;
            foreach (var result in new[] { direct, indirect })
                if (result.Status == PlayerAnimStateStatus.Refused && result.Mod == "" && result.Guid == Guid.Empty && result.Id == 0)
                    refused.Add(result.Name);
        }, null);
        throw new InvalidOperationException("failed before the host could bind this author");
    }
}

public sealed class CallbackProbe : Mod
{
    public const string Key = "Kiln.PlayerAnimTests.CallbackProbe";
    internal static (CancellationTokenSource, List<string>, bool) Inputs =>
        ((CancellationTokenSource, List<string>, bool))AppContext.GetData(Key)!;

    public override void OnBoot(BootContext boot)
    {
        var (source, refused, register) = Inputs;
        if (register)
        {
            void TryEarlierAuthor(string name)
            {
                var stale = PlayerAnimStates.Define(new(name, "x", "Parry_FullBody"));
                if (stale.Status != PlayerAnimStateStatus.Refused || stale.Mod != boot.ModId ||
                    stale.Guid != PlayerAnimStates.GuidOf(boot.ModId, name) || stale.Id != PlayerAnimStates.IdOf(stale.Guid))
                    throw new InvalidOperationException($"{boot.ModId} callback got {stale}");
                refused.Add(name);
            }
            source.Token.Register(() => TryEarlierAuthor("flowed"));
            source.Token.UnsafeRegister(_ => TryEarlierAuthor("unflowed"), null);
            return;
        }
        source.Cancel();
        var define = PlayerAnimStates.Define;
        var own = (PlayerAnimDefineResult)define.DynamicInvoke(new PlayerAnimState("own", "x", "Parry_FullBody"))!;
        if (own.Status != PlayerAnimStateStatus.Pending) throw new InvalidOperationException(own.Reason);
    }

    public override void OnLoad() { }
}

public sealed class BootProbe : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var define = PlayerAnimStates.Define;
        var result = define(new("lunge", "x", "Parry_FullBody"));
        if (result.Mod != boot.ModId || result.Status != PlayerAnimStateStatus.Pending || result.Ok)
            throw new InvalidOperationException($"unexpected boot result {result}");
    }

    public override void OnLoad()
    {
        var result = PlayerAnimStates.Define(new("late", "x", "Parry_FullBody"));
        if (result.Status != PlayerAnimStateStatus.Refused) throw new InvalidOperationException($"unexpected runtime result {result}");
    }
}

/// <summary>[RequiresCapability] says that a member throws when its row is off: of PlayerAnimStates only Define does; the
/// lookups answer Off, the zero hash, null or empty without the service (dev.26's behaviour), so they carry no mark.</summary>
public sealed unsafe class CapabilityMarkTests
{
    [Fact]
    public void Only_Define_is_marked_and_the_lookups_answer_without_the_service()
    {
        var field = typeof(PlayerAnimStates).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var before = field.GetValue(null);
        field.SetValue(null, Pointer.Box(null, field.FieldType));  // no kiln.playeranim: no backend of this process has one
        try
        {
            Assert.Equal(PlayerAnimGraphState.Off, PlayerAnimStates.Graph);
            Assert.Equal("0000000000000000", PlayerAnimStates.GraphHash);
            Assert.Empty(PlayerAnimStates.FindGameStates("Idle"));
            Assert.Null(PlayerAnimStates.Find("mod", "slash"));
            Assert.Empty(PlayerAnimStates.All);
        }
        finally
        {
            field.SetValue(null, before);
        }
        var marked = typeof(PlayerAnimStates).GetMembers(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<RequiresCapabilityAttribute>() is not null).Select(m => m.Name).ToArray();
        Assert.Equal(["Define"], marked);
    }
}
