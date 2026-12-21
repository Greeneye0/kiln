// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class ProtectedTeleportAvailabilityTests
{
    // The rows and native table caches live for the process: each ordering gets fresh service assemblies.
    private sealed class StartupContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(ProtectedTeleportAvailabilityTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AvailabilityAndRowFollowInputsThatBecomeReadyAfterEnsure(bool fallsFirst)
    {
        var context = new StartupContext();
        try
        {
            context.LoadFromAssemblyPath(typeof(ProtectedTeleportAvailabilityTests).Assembly.Location)
                .GetType(typeof(ProtectedTeleportAvailabilityScenario).FullName!)!
                .GetMethod(nameof(ProtectedTeleportAvailabilityScenario.InputsChange))!.Invoke(null, [fallsFirst]);
        }
        catch (TargetInvocationException e) { Assert.Fail(e.InnerException!.ToString()); }
        finally { context.Unload(); }
    }
}

// Only the availability inputs are changed, not their capability rows: world.teleport's sigdb row is fixed even while
// the world's teleport program starts or stops. An event-only refresh would miss those live status changes too.
public static unsafe class ProtectedTeleportAvailabilityScenario
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static bool _health, _falls, _teleport, _states = true;
    private static int _healthOffset, _fallsOffset, _teleportOffset, _statesOffset;
    private static int _combatReads, _worldReads, _statesReads, _rulesReads;
    private static uint _hooks = RulesNative.HookLanding | RulesNative.HookNoGlider | RulesNative.HookFallSpeed;
    private static (int Rules, int Combat, int World, int States) Reads => (_rulesReads, _combatReads, _worldReads, _statesReads);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CombatStatus(void* status)
    {
        _combatReads++;
        ((byte*)status)[_healthOffset] = _health ? (byte)1 : (byte)0;
        ((byte*)status)[_fallsOffset] = _falls ? (byte)1 : (byte)0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WorldStatus(void* status)
    {
        _worldReads++;
        ((byte*)status)[_teleportOffset] = _teleport ? (byte)1 : (byte)0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StatesStatus(void* status)
    {
        _statesReads++;
        ((byte*)status)[_statesOffset] = _states ? (byte)1 : (byte)0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RulesStatus(RulesNative.Status* status)
    {
        _rulesReads++;
        status->Hooks = _hooks;
        return 0;
    }

    // Copy a stand-in table, retaining all the kit's other functions. Restore its cache before freeing the copy.
    private sealed class StatusTable : IDisposable
    {
        private readonly FieldInfo _field;
        private readonly object? _previous;
        private readonly void* _copy;
        internal readonly Type Status;

        internal StatusTable(Type service, string cache, delegate* unmanaged[Cdecl]<void*, int> getStatus)
        {
            service.GetProperty("T", Static)!.GetValue(null);
            _field = service.GetField(cache, Static)!;
            _previous = _field.GetValue(null);
            var tableType = _field.FieldType.GetElementType()!;
            var size = (nuint)Marshal.SizeOf(tableType);
            _copy = NativeMemory.AllocZeroed(size);
            var previous = Pointer.Unbox(_previous!);
            if (previous != null) NativeMemory.Copy(previous, _copy, size);
            *(uint*)_copy = (uint)size;
            ((uint*)_copy)[1] = 1;
            *(nint*)((byte*)_copy + Marshal.OffsetOf(tableType, "GetStatus")) = (nint)getStatus;
            _field.SetValue(null, Pointer.Box(_copy, _field.FieldType));
            Status = tableType.GetField("GetStatus")!.FieldType.GetFunctionPointerParameterTypes()[0].GetElementType()!;
        }

        public void Dispose()
        {
            _field.SetValue(null, _previous);
            NativeMemory.Free(_copy);
        }
    }

    public static void InputsChange(bool fallsFirst)
    {
        // Exercise the real service tick without starting unrelated services or refreshing all rows through kit overrides.
        typeof(Game).Assembly.GetType("Kiln.ServiceTick")!.GetProperty("AutoStartEnabled", Static)!.SetValue(null, false);
        using var kiln = new KilnHarness();
        using var combat = new StatusTable(typeof(Combat).Assembly.GetType("Kiln.CombatNative")!, "_t", &CombatStatus);
        using var world = new StatusTable(typeof(Teleport).Assembly.GetType("Kiln.WorldNative")!, "_table", &WorldStatus);
        using var states = new StatusTable(typeof(PlayerStates), "_table", &StatesStatus);
        _healthOffset = (int)Marshal.OffsetOf(combat.Status, "Health");
        _fallsOffset = (int)Marshal.OffsetOf(combat.Status, "Falls");
        _teleportOffset = (int)Marshal.OffsetOf(world.Status, "Teleport");
        _statesOffset = (int)Marshal.OffsetOf(states.Status, "Reflection");
        var table = new RulesNative.LandingTable();
        table.V3.V2.V1.GetStatus = &RulesStatus;
        var baseField = typeof(RulesNative).GetField("_t", Static)!;
        var landingField = typeof(RulesNative).GetField("_l", Static)!;
        var previousBase = baseField.GetValue(null);
        var previousLanding = landingField.GetValue(null);
        baseField.SetValue(null, Pointer.Box(&table, baseField.FieldType));
        landingField.SetValue(null, Pointer.Box(&table, landingField.FieldType));
        try
        {
            // The core's service row says this installed stand-in is here, just as in a running hosted game.
            typeof(Capabilities).GetMethod("Report", Static)!.Invoke(null,
                [RulesCaps.Service, CapabilityState.Available, CapabilityReason.None, ""]);
            var rows = (object)RulesCaps.Rows;
            rows.GetType().GetMethod("Ensure")!.Invoke(rows, null);
            Check(false, "combat.falls", "world.teleport");
            var changes = new List<CapabilityChangedEvent>();
            using var subscription = Events.On<CapabilityChangedEvent>(e =>
            {
                if (e.Name == ProtectedTeleport.Capability) changes.Add(e);
            });
            QuietPeriod(false);

            _health = true;
            _falls = fallsFirst;
            _teleport = !fallsFirst;
            kiln.Step(25);
            Check(false, fallsFirst ? "world.teleport" : "combat.falls");
            Assert.DoesNotContain(fallsFirst ? "combat.falls" : "world.teleport", Capabilities.Get(ProtectedTeleport.Capability).ReasonText);

            _falls = _teleport = true;
            Assert.True(Combat.Available && Combat.Status is { Falls: true } && Teleport.Available);
            kiln.Step(25);
            Check(true);

            // Keep following losses and recoveries too, including the health and player-state prerequisites.
            _teleport = false;
            kiln.Step(25);
            Check(false, "world.teleport");
            _teleport = true;
            _falls = false;
            kiln.Step(25);
            Check(false, "combat.falls");
            _falls = true;
            _health = false;
            kiln.Step(25);
            Check(false, "combat.falls");
            _health = true;
            _states = false;
            kiln.Step(25);
            Check(false, "kiln.playerstate");
            _states = true;
            kiln.Step(25);
            Check(true);
            QuietPeriod(true);
            // Health and falls both being off have the same reason: no event for a prerequisite swap alone.
            Assert.Equal(6, changes.Count);

            // The native hooks are prerequisites too; losing any one lowers the row and restoring it lifts it.
            foreach (var (hook, name) in new[]
            {
                (RulesNative.HookLanding, "rules.landing"),
                (RulesNative.HookNoGlider, "rules.no_glider"),
                (RulesNative.HookFallSpeed, "rules.fall_speed"),
            })
            {
                _hooks &= ~hook;
                kiln.Step(25);
                Check(false, name);
                _hooks |= hook;
                kiln.Step(25);
                Check(true);
            }
            QuietPeriod(true);
            Assert.Equal(12, changes.Count);

            void QuietPeriod(bool available)
            {
                // Settle the registry, then cross two refresh boundaries with fixed inputs. Rows that other services own decide
                // at their own steps: build.structures waits for kiln.gamedata and is decided again at step 5 of every 25, and
                // whether kiln.gamedata is noted before that step's turn depends on which services the process has loaded (33.3
                // loads more than 33.2 did), so one 25-step drain does not always cover it. Whole 25-step rounds keep the
                // refresh boundary where the steps below expect it; the bound makes a row that never stops changing a failure.
                var snapshotField = typeof(Capabilities).GetField("_snapshot", Static)!;
                for (int quiet = 0, rounds = 0; quiet < 2; rounds++)
                {
                    Assert.True(rounds < 12, "the capability rows still changed after 12 rounds of 25 steps");
                    var before = snapshotField.GetValue(null);
                    kiln.Step(25);
                    quiet = ReferenceEquals(before, snapshotField.GetValue(null)) ? quiet + 1 : 0;
                }
                var snapshot = snapshotField.GetValue(null);
                var count = changes.Count;
                var logs = kiln.FindLogs("capabilit").Count;
                var reads = Reads;
                kiln.Step(24);
                Check(available);
                Assert.Equal(reads, Reads);  // no native work on the other 24 steps, or in Available/Get
                kiln.Step();
                Check(available);
                // kiln.combat's status is read twice at the refresh: once by this row, once by kiln.combat's own rows
                // (their combat.revives row reads the status's revives byte, since 0.2.0-dev.33.23)
                Assert.Equal((reads.Rules + 1, reads.Combat + 2, reads.World + 1, reads.States + 1), Reads);
                kiln.Step(25);
                Assert.Same(snapshot, snapshotField.GetValue(null));  // unchanged rows are not written at all
                Assert.Equal(count, changes.Count);
                Assert.Equal(logs, kiln.FindLogs("capabilit").Count);
            }
        }
        finally
        {
            baseField.SetValue(null, previousBase);
            landingField.SetValue(null, previousLanding);
        }
    }

    private static void Check(bool available, params string[] missing)
    {
        var row = Capabilities.Get(ProtectedTeleport.Capability);
        Assert.Equal(available, ProtectedTeleport.Available);
        Assert.Equal(available ? CapabilityState.Available : CapabilityState.Unavailable, row.State);
        Assert.Equal(available ? CapabilityReason.None : CapabilityReason.SymbolMissing, row.Reason);
        if (available) Assert.Empty(row.ReasonText);
        foreach (var name in missing) Assert.Contains(name, row.ReasonText);
    }
}
