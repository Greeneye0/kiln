// SPDX-License-Identifier: MIT
// kiln:modValues (ModValueDeclared.cs; lane G13): every active definition is an entry "<owner>:<id>" of Kiln's own declared
// registry, given again when one is activated or retired (and not when nothing changed).
using System.Text.Json.Nodes;
using Kiln;
using Xunit;

namespace Kiln.ModValuesTests;

[Collection("declared registries")]
public sealed class ModValueDeclaredTests : IDisposable
{
    private readonly List<string> _given = [];
    public ModValueDeclaredTests()
    {
        ModValueDeclared.ResetForTests();
        ModValueDeclared.TestSink = _given.Add;
    }
    public void Dispose()
    {
        ModValueDeclared.TestSink = null;
        ModValueDeclared.ResetForTests();
    }

    [Fact]
    public void ActiveDefinitionsAreTheRegistrysEntries()
    {
        var reg = new ModValueDefinitions();
        Assert.Null(reg.Activate(Def.FromOptions("fishing", "catches", new ModValueOptions(ModValueKind.Counter, "Catches")), new object(), out var on));
        Assert.True(on);
        var e = JsonNode.Parse(_given.Last())!["fishing:catches"]!;
        Assert.Equal("counter", e["kind"]!.GetValue<string>());
        Assert.Equal("world", e["persistence"]!.GetValue<string>());
        Assert.Equal(0, e["scale"]!.GetValue<int>());
        var count = _given.Count;
        Assert.Null(reg.Activate(Def.FromOptions("fishing", "catches", new ModValueOptions(ModValueKind.Counter, "Catches")), null, out on));
        Assert.Equal(count, _given.Count);  // the same definition again: nothing new to give
        Assert.Single(reg.Retire("fishing"));
        Assert.Equal("{}", _given.Last());
    }

    [Fact]
    public void A_change_during_a_send_waits_until_that_send_returns()
    {
        var reg = new ModValueDefinitions();
        var nested = false;
        ModValueDeclared.TestSink = text =>
        {
            if (!nested)
            {
                nested = true;
                reg.Retire("fishing");
            }
            _given.Add(text);
        };
        reg.Activate(Def.FromOptions("fishing", "catches", new ModValueOptions(ModValueKind.Counter, "Catches")), null, out _);
        Assert.Equal("{}", _given.Last());
        Assert.Equal(2, _given.Count);
    }

    [Fact]
    public void Two_changes_at_once_are_given_one_after_the_other_the_newer_list_last()
    {
        // a mod activating on one thread while another retires or activates: the sends overlapped, and the older list
        // could reach the registry last (each built its text, then sent it, outside one lock)
        var inside = 0;
        var most = 0;
        using var first = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var given = new List<string>();
        ModValueDeclared.TestSink = text =>
        {
            var now = Interlocked.Increment(ref inside);
            lock (given)
            {
                most = Math.Max(most, now);
                given.Add(text);
            }
            if (!first.IsSet)
            {
                first.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            }
            Interlocked.Decrement(ref inside);
        };
        var reg = new ModValueDefinitions();
        Task Activate(string id) => Task.Factory.StartNew(
            () => reg.Activate(Def.FromOptions("fishing", id, new ModValueOptions(ModValueKind.Counter, id)), null, out _),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var one = Activate("catches");
        Assert.True(first.Wait(TimeSpan.FromSeconds(30)));
        var two = Activate("misses");
        // The callback must be free to wait for the second change, even when it is on another thread.
        try { Assert.True(two.Wait(TimeSpan.FromSeconds(30))); }
        finally { release.Set(); }
        Assert.True(Task.WaitAll([one, two], TimeSpan.FromSeconds(10)));
        Assert.Equal(1, most);
        var last = JsonNode.Parse(given.Last())!.AsObject();
        Assert.True(last.ContainsKey("fishing:catches") && last.ContainsKey("fishing:misses"), given.Last());
    }
}
