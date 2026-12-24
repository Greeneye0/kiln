// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>The paid record's life on a server (RulesSkillCost; review of 0.2.0-dev.31.33): Kiln.Rules in a KilnHarness with
/// a stand-in kiln.skills table. Each player's join check waits for their record; the record is given at the join (an
/// empty one too), saved before every world save, kept per character, and forgotten at the leave, so the next player
/// with the entity id never gets it.</summary>
public sealed class SkillCostLifecycleTests
{
    // Startup and the table are process-wide: each scenario gets fresh service assemblies.
    private sealed class StartupContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(SkillCostLifecycleTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    [Theory]
    [InlineData(nameof(SkillCostLifecycleScenario.JoinSaveLeaveRejoin))]
    [InlineData(nameof(SkillCostLifecycleScenario.TheLastSaveEndsTheRecords))]
    public void Scenario(string scenario)
    {
        var context = new StartupContext();
        try
        {
            context.LoadFromAssemblyPath(typeof(SkillCostLifecycleTests).Assembly.Location)
                .GetType(typeof(SkillCostLifecycleScenario).FullName!)!.GetMethod(scenario)!.Invoke(null, null);
        }
        catch (TargetInvocationException e) { Assert.Fail(e.InnerException!.ToString()); }
        finally { context.Unload(); }
    }
}

// This type runs only in StartupContext.
public static unsafe class SkillCostLifecycleScenario
{
    // the stand-in kiln.skills: each entity's record and factor, and what Kiln.Rules asked
    private static readonly Dictionary<uint, List<RulesSkillCost.Paid>> Rows = new();
    private static readonly List<string> Calls = new();
    private static ulong _seq;
    private static int _wait;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ShadowOn() => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CostSet(uint world, uint entity, float factor)
    {
        Calls.Add($"factor {entity} {factor}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CostPaid(uint world, uint entity, RulesSkillCost.Paid* out_, uint capacity, uint* count)
    {
        var rows = Rows.TryGetValue(entity, out var r) ? r : [];
        *count = (uint)rows.Count;
        for (var i = 0; out_ != null && i < rows.Count && i < capacity; i++) out_[i] = rows[i];
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CostPaidSet(uint world, uint entity, RulesSkillCost.Paid* rows, uint count)
    {
        if (rows == null && count == 0) Calls.Add($"null record {entity}");  // not "given": the join check would wait on
        var list = new List<RulesSkillCost.Paid>();
        for (var i = 0; i < count; i++) list.Add(rows[i]);
        Rows[entity] = list;
        Calls.Add($"given {entity} {count}");
        _seq++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CostDiscount(uint world, uint entity, int* points)
    {
        *points = Rows.TryGetValue(entity, out var r) ? r.Sum(p => p.Discount) : 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CostClient(float factor, int discount) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong CostSeq() => _seq;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CostWait(int on)
    {
        _wait = on;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CostForget(uint world, uint entity)
    {
        Rows.Remove(entity);
        Calls.Add($"forget {entity}");
        _seq++;
        return 0;
    }

    private static void Install()
    {
        var t = (RulesSkillCost.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RulesSkillCost.Table));
        t->Size = (uint)sizeof(RulesSkillCost.Table);
        t->Version = 1;
        t->ShadowOn = &ShadowOn;
        t->CostSet = &CostSet;
        t->CostPaid = &CostPaid;
        t->CostPaidSet = &CostPaidSet;
        t->CostDiscount = &CostDiscount;
        t->CostClient = &CostClient;
        t->CostSeq = &CostSeq;
        t->CostWait = &CostWait;
        t->CostForget = &CostForget;
        RulesSkillCost.UseTable(t);
    }

    private static RulesSkillCost.Paid Row(uint node, ushort discount) => new() { Node = node, Discount = discount };

    private static int[] Discounts(IEnumerable<RulesSkillCost.Paid> rows) => [.. rows.Select(p => (int)p.Discount)];

    public static void JoinSaveLeaveRejoin()
    {
        Install();
        using var k = new KilnHarness();
        const ulong AliceSteam = 76561190000000011, BobSteam = 76561190000000012;
        var alice = k.Players.Join("Alice", steamId: AliceSteam);
        k.Step(3);
        Assert.True(k.HasLog("Kiln.Saves: started"), k.DumpLogs());  // the records go through Kiln.Saves, as on a server
        var a = alice.Entity.Value;
        Assert.Equal(1, _wait);  // every player's join check waits for their record
        Assert.Contains($"given {a} 0", Calls);  // an empty record is given too: her join check may judge the tree now
        Assert.DoesNotContain($"null record {a}", Calls);

        // she takes a 2-point node free: the world's save right after has it, without waiting for the 1 s look
        Rows[a] = [Row(0xa, 2)];
        _seq++;
        k.World.Save();
        Assert.Equal([2], Discounts(k.Run(() => RulesSkillCost.Saved(AliceSteam, Guid.Empty))));

        // she leaves: the record goes with her, and Bob, who gets her entity id, starts with none
        alice.Leave();
        k.Step(3);
        Assert.Contains($"forget {a}", Calls);
        Assert.False(Rows.ContainsKey(a));
        var bob = k.Players.Join("Bob", steamId: BobSteam);
        k.Step(3);
        Assert.Equal(a, bob.Entity.Value);
        Assert.Empty(Rows[a]);
        Assert.Empty(k.Run(() => RulesSkillCost.Saved(BobSteam, Guid.Empty)));
        bob.Leave();
        k.Step(3);

        // she comes back: her record is given again before her tree is judged
        var again = k.Players.Join("Alice", steamId: AliceSteam);
        k.Step(3);
        Assert.Equal([2], Discounts(Rows[again.Entity.Value]));
        Assert.True(k.HasLog("1 skill level(s) paid under a skill cost rule"), k.DumpLogs());
    }

    public static void TheLastSaveEndsTheRecords()
    {
        Install();
        using var k = new KilnHarness();
        const ulong Steam = 76561190000000021;
        var p = k.Players.Join("Carol", steamId: Steam);
        k.Step(3);
        Assert.True(k.HasLog("Kiln.Saves: started"), k.DumpLogs());  // the records go through Kiln.Saves, as on a server
        var e = p.Entity.Value;
        Rows[e] = [Row(0xb, 1), Row(0xb, 0)];
        _seq++;
        k.Stop();  // the shutdown save: the record is saved, then taken off the entity (the next world's players are others)
        Assert.Contains($"forget {e}", Calls);
        Assert.False(Rows.ContainsKey(e));
    }
}
