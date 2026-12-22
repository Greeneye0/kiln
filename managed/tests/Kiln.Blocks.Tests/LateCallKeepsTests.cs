// SPDX-License-Identifier: MIT
// Late calls into Kiln.Blocks (Kiln 1.0, out/v1-late-r6b/REVIEW-2.md): ServerUi.Register, and that a late call which hands
// Kiln the mod's code keeps nothing of the mod, checked by collection of its load context (LateCalls.FromModCode). The named
// code itself: NamedCodeReadsTests.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace NamedCodeReads;

// NpcRuntime's tables and AiRuntime.Filters are process-wide, as in NamedCodeReadsTests
[Collection("named code reads")]
public sealed class LateCallKeepsTests
{
    private const string Id = "late-keeps";

    private static ModContext NewMod(ulong owner) =>
        HostAccess.CreateContext(new ModInfo(Id, Id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    // The check itself sees a reference that a call left behind.
    [Fact]
    public void The_collection_check_sees_what_a_call_keeps()
    {
        try
        {
            var left = LateCalls.FromModCode(() => NewMod(9750), typeof(LateKeepsModCode), nameof(LateKeepsModCode.Control));
            Assert.False(LateCalls.Collected(left));
        }
        finally { AppDomain.CurrentDomain.SetData(LateKeepsModCode.ControlSlot, null); }
    }

    [Fact]
    public void A_late_call_that_names_code_keeps_nothing_of_the_mod()
    {
        var left = LateCalls.FromModCode(() => NewMod(9751), typeof(LateKeepsModCode), nameof(LateKeepsModCode.NameCode));
        Assert.True(LateCalls.Collected(left));
        Assert.DoesNotContain(NpcRuntime.Brains.Keys, k => k.StartsWith("late-keeps.", StringComparison.Ordinal));
        Assert.DoesNotContain(AiRuntime.Filters.Keys, k => k.Contains("late-keeps.", StringComparison.Ordinal));
    }

    // A window offered by a gone mod had nobody to withdraw it: it kept the mod's code, and the next load's Register of the
    // same id threw "already offers". The unloading instance's own call gets 33.23's checks, then offers nothing.
    [Fact]
    public void A_late_Register_offers_no_server_window_and_the_unloading_instance_gets_33_23s_checks_first()
    {
        const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var hostField = typeof(ServerUiChannel).GetField("_host", Hidden)!;
        var startedField = typeof(ServerUiChannel).GetField("_started", Hidden)!;
        var (oldHost, oldStarted, oldBackend) = (hostField.GetValue(null), startedField.GetValue(null), Backend.Current);
        var host = new ServerUiHost(new byte[32]);
        hostField.SetValue(null, host);
        startedField.SetValue(null, 1);
        Backend.Current = new TickThreadBackend(oldBackend, Thread.CurrentThread);
        try
        {
            var mod = NewMod(9752);
            host.Add(Id, null, LateKeepsModCode.Window("taken"));
            Func<string>[] calls =
            [
                () => Show(ServerUi.Register(LateKeepsModCode.Window("late"))),
                () => Show(ServerUi.Register(LateKeepsModCode.Window("Bad Id"))),
                () => Show(ServerUi.Register(LateKeepsModCode.Window("taken"))),
                () => Show(ServerUi.Register(null!)),
            ];
            string Show(IDisposable handle)
            {
                handle.Dispose();
                return $"{host.Entries.Count} offered";
            }
            List<string> Under(LateCallShapes shape) => calls.Select(call =>
            {
                var answer = "";
                LateCalls.LateCall(mod, () => answer = TickThreadBackend.Try(call), () => host.Entries.Count, shape);
                return answer;
            }).ToList();
            const string OffTick = "InvalidOperationException: ServerUi.Register must be called on the tick thread (use Scheduler.Post)";
            Assert.Equal(
            [
                "1 offered", "ArgumentException: \"Bad Id\" is not a window id: [a-z][a-z0-9-]{0,63} (Parameter 'window')",
                $"ArgumentException: the mod '{Id}' already offers a server window 'taken' (Parameter 'window')",
                "ArgumentNullException: Value cannot be null. (Parameter 'window')",
            ], Under(LateCallShapes.OnTick));
            Assert.Equal([OffTick, OffTick, OffTick, OffTick], Under(LateCallShapes.DeadOnWorker));
            Assert.Equal(["1 offered", "1 offered", "1 offered", "1 offered"], Under(LateCallShapes.NullUnderFlow));

            // the next load of the mod offers its window, and its unload withdraws it
            var next = NewMod(9753);
            ModContext.CurrentMod = next;
            using (ServerUi.Register(LateKeepsModCode.Window("late"))) Assert.Equal(2, host.Entries.Count);
            Assert.Single(host.Entries);
            _ = ServerUi.Register(LateKeepsModCode.Window("late"));
            ModContext.CurrentMod = null;
            next.Retire();
            Assert.Single(host.Entries);
        }
        finally
        {
            ModContext.CurrentMod = null;
            Backend.Current = oldBackend;
            hostField.SetValue(null, oldHost);
            startedField.SetValue(null, oldStarted);
        }
    }
}

/// <summary>What <see cref="LateCallKeepsTests"/> runs as a gone mod's code, from a copy of this assembly in the mod's load
/// context.</summary>
internal static class LateKeepsModCode
{
    internal const string ControlSlot = "late-keeps-control";

    internal static void Control() => AppDomain.CurrentDomain.SetData(ControlSlot, (Action)(static () => { }));

    internal static void NameCode()
    {
        Blocks.Brain("late-keeps.brain", static () => null!);
        Blocks.Target("late-keeps.target", static _ => EntityId.None);
        Blocks.AttackPicker("late-keeps.picker", static _ => null);
        Blocks.SenseFilter("late-keeps.filter", static (_, _) => true);
    }

    internal static ServerWindow Window(string id) => new()
    {
        Id = id, Title = "Late", Visible = static _ => true, Page = static _ => null!, Submit = static _ => default,
    };
}

/// <summary>The backend with one thread as the tick thread, as on a server.</summary>
internal sealed class TickThreadBackend(IKilnBackend inner, Thread tick) : IKilnBackend
{
    public string Version => inner.Version;
    public bool IsTickThread => Thread.CurrentThread == tick;
    public bool HasFeature(string name) => inner.HasFeature(name);
    public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
    public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);

    /// <summary>The call's answer, or "{exception type}: {message}" when it threw.</summary>
    internal static string Try(Func<string> call)
    {
        try { return call(); }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }
}
