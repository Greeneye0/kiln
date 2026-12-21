// SPDX-License-Identifier: MIT
// 1.0 late calls of Kiln.Skills' talent trees: Skills.Register and Skills.LoadTrees called by code of a mod that already
// unloaded (its own thread, a timer or an await that resumed after it) register nothing, neither as the gone mod (whose
// unload would never take the tree back) nor as Kiln's own, and answer the tree given or an empty list without a throw.
using Xunit;

namespace Kiln.PlayerTests;

public sealed class SkillsLateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-skills-late-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch (IOException) { }
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_registers_and_loads_no_tree()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "skills"));
        File.WriteAllText(Path.Combine(_dir, "skills", "late.json"), """{ "trees": [ { "id": "late.loaded", "nodes": [] } ] }""");
        var old = HostAccess.CreateContext(new ModInfo("late-trees", "Late", "1", _dir), 4346, _dir);
        var tree = new TalentTree { Id = "late.registered" };
        var answers = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var state = () => (Skills.Find("late.registered") is null, Skills.Find("late.loaded") is null);
        Kiln.TestKit.LateCalls.LateCall(old, () => answers.Enqueue(ReferenceEquals(Skills.Register(tree), tree) ? "register same" : "register other"), state);
        Kiln.TestKit.LateCalls.LateCall(old, () => answers.Enqueue($"load {Skills.LoadTrees(_dir).Count}"), state);
        Kiln.TestKit.LateCalls.LateCall(old, () => answers.Enqueue($"load own {Skills.LoadTrees().Count}"), state);
        Assert.Equal(9, answers.Count);
        Assert.Equal(3, answers.Count(a => a == "register same"));
        Assert.Equal(3, answers.Count(a => a == "load 0"));
        Assert.Equal(3, answers.Count(a => a == "load own 0"));
        Assert.Equal((true, true), state());
    }
}
