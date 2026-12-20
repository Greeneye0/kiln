// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>A villager's own attacks and rules on his fight order's arsenal (Kiln.Creatures' VillagerArsenals, since 1.0) through its
/// seams (the writer and its removal, VillagerFights.Rearm, the log; no native table): one arsenal of his per base, written on the
/// first ask; a refusal leaves him on the base; binding and unbinding set his order's arsenal again before his own go. The compile
/// side is NpcVillagerMindTests'; the order's side (Arsenal after Range, Rearm) is VillagerFightTests'.</summary>
[Collection("VillagerMoves")]
public sealed class VillagerArsenalTests : IDisposable
{
    private readonly Func<Guid, ArsenalSpec, VillagerAdditions, string, ArsenalHandle?> _write = VillagerArsenals.Write;
    private readonly Func<EntityId, bool> _rearm = VillagerArsenals.Rearm;
    private readonly Action<ArsenalHandle> _remove = VillagerArsenals.Remove;
    private readonly Action<string> _warn = VillagerArsenals.Warn;
    private readonly List<string> _calls = [];
    private readonly List<(Guid Id, ArsenalSpec Spec, string Source, ArsenalHandle Handle)> _written = [];
    private Exception? _refuse;
    private static readonly EntityId Him = new(40), Neighbor = new(41);
    private static readonly Guid Sword = Guid.Parse("00000000-0000-0000-0000-000000000001"), Reach = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    public VillagerArsenalTests()
    {
        VillagerArsenals.Reset();
        VillagerArsenals.Write = (id, spec, a, source) =>
        {
            _calls.Add($"write {source}");
            if (_refuse != null) throw _refuse;
            var h = new ArsenalHandle(id, a.Owner, source);
            _written.Add((id, spec, source, h));
            return h;
        };
        VillagerArsenals.Rearm = e =>
        {
            _calls.Add($"rearm {e.Value}");
            return true;
        };
        VillagerArsenals.Remove = h =>
        {
            _calls.Add($"remove {h.Source}");
            h.Removed = true;
        };
        VillagerArsenals.Warn = text => _calls.Add("warn " + text);
    }

    public void Dispose()
    {
        VillagerArsenals.Write = _write;
        VillagerArsenals.Rearm = _rearm;
        VillagerArsenals.Remove = _remove;
        VillagerArsenals.Warn = _warn;
        VillagerArsenals.Reset();
    }

    private static VillagerAdditions Tobin(string key = "tobin", int attacks = 1, int rules = 0) => new()
    {
        Name = $"village: npc {key}", Mod = "village", Key = key, Owner = Creatures.OwnerKey.Named($"blocks:village:npc:{key}"),
        Attacks = Enumerable.Range(0, attacks).Select(i => new ArsenalAttack
        {
            Name = $"jab{i}", Id = RuleIds.Derive("village", "attack", $"jab{i}"), Sequence = Guid.NewGuid(), Style = ["Normal"], MaxRange = 3,
        }).ToList(),
        Rules = Enumerable.Range(0, rules).Select(i => new ArsenalRule { Name = $"rule{i}", Do = [Act.Game("SetImmuneAction", ("immune", true))] }).ToList(),
    };

    [Fact]
    public void HisOrdersArsenalStartsFromTheBaseWithHisOwnAfterItWrittenOncePerBase()
    {
        var a = Tobin(rules: 1);
        Assert.Equal(Sword, VillagerArsenals.For(Him, Sword));   // not bound: the base, nothing written
        Assert.Empty(_calls);
        VillagerArsenals.Bind(Him, a, () => true);
        Assert.Equal(["rearm 40"], _calls);   // his order's arsenal again at once, now with his own
        var mine = VillagerArsenals.For(Him, Sword);
        Assert.Equal(VillagerArsenals.IdOf(a, Sword), mine);
        Assert.Equal(RuleIds.Derive("village", "arsenal", $"tobin@{Sword}"), mine);
        var (id, spec, source, h) = Assert.Single(_written);
        Assert.Equal((mine, $"blocks:tobin:villager@{Sword}", (Guid?)Sword), (id, source, spec.From));
        Assert.Equal(a.Attacks, spec.Attacks);
        Assert.Equal(a.Rules, spec.Rules);
        Assert.Null(spec.PickAttack);   // the villager attack choices pick for him, under their own owner
        Assert.Equal(a.Owner, h.Owner);
        Assert.True(VillagerArsenals.IsOwn(mine));
        Assert.True(new GameVillagerAttacks().IsVillagerArsenal(mine));   // the attack choices ask for villagers on it
        // the same base again: the same arsenal, not written again; another base (a reach variant): one more of his
        Assert.Equal(mine, VillagerArsenals.For(Him, Sword));
        var reach = VillagerArsenals.For(Him, Reach);
        Assert.NotEqual(mine, reach);
        Assert.Equal([$"blocks:tobin:villager@{Sword}", $"blocks:tobin:villager@{Reach}"], _written.Select(w => w.Source));
        // another villager without additions keeps the base; the base is not one of a villager's own
        Assert.Equal(Sword, VillagerArsenals.For(Neighbor, Sword));
        Assert.False(VillagerArsenals.IsOwn(Sword));
    }

    [Fact]
    public void AnEntityThatIsNoLongerHisTakesTheBase()
    {
        var current = true;
        VillagerArsenals.Bind(Him, Tobin(), () => current);
        current = false;   // the id now names another body: until his mind lets go, an order there gets the base
        Assert.Equal(Sword, VillagerArsenals.For(Him, Sword));
        Assert.Empty(_written);
    }

    [Fact]
    public void AWriterRefusalLeavesHimOnTheBaseAndIsSaidOnce()
    {
        var a = Tobin();
        VillagerArsenals.Bind(Him, a, () => true);
        _refuse = new ArgumentException("arsenal x: more than 32 attacks");
        Assert.Equal(Sword, VillagerArsenals.For(Him, Sword));
        Assert.Equal(Sword, VillagerArsenals.For(Him, Sword));
        var warn = Assert.Single(_calls, c => c.StartsWith("warn", StringComparison.Ordinal));
        Assert.Contains("village: npc tobin", warn);
        Assert.Contains("more than 32 attacks", warn);
        Assert.Contains("moves alone", warn);
        Assert.Single(_calls, c => c.StartsWith("write", StringComparison.Ordinal));   // not tried again on every order
        // a programming error is not a refusal: it is not swallowed
        _refuse = new NullReferenceException("bug");
        Assert.Throws<NullReferenceException>(() => VillagerArsenals.For(Him, Reach));
    }

    [Fact]
    public void LettingGoSetsHisOrdersArsenalAgainBeforeHisOwnGo()
    {
        var a = Tobin();
        VillagerArsenals.Bind(Him, a, () => true);
        var mine = VillagerArsenals.For(Him, Sword);
        _calls.Clear();
        VillagerArsenals.Unbind(Him, a, sameWorld: true);
        Assert.Equal(["rearm 40", $"remove blocks:tobin:villager@{Sword}"], _calls);   // his order's arsenal without his own first
        Assert.False(VillagerArsenals.IsOwn(mine));
        Assert.False(VillagerArsenals.Bound(Him, a));
        Assert.Equal(Sword, VillagerArsenals.For(Him, Sword));
        // bound again later: written again
        VillagerArsenals.Bind(Him, a, () => true);
        Assert.Equal(mine, VillagerArsenals.For(Him, Sword));
        Assert.Equal(2, _written.Count);
        // a stopped world: nothing set on it, his own still go
        _calls.Clear();
        VillagerArsenals.Unbind(Him, a, sameWorld: false);
        Assert.Equal([$"remove blocks:tobin:villager@{Sword}"], _calls);
    }

    [Fact]
    public void ANewDefinitionTakesHisPlaceAndTheOldOnesGoAfterHisOrdersArsenalIsSetAgain()
    {
        var old = Tobin();
        VillagerArsenals.Bind(Him, old, () => true);
        VillagerArsenals.For(Him, Sword);
        _calls.Clear();
        var next = Tobin(attacks: 2);
        VillagerArsenals.Bind(Him, next, () => true);
        Assert.Equal(["rearm 40", $"remove blocks:tobin:villager@{Sword}"], _calls);   // the new one's arsenal is set before the old goes
        Assert.True(VillagerArsenals.Bound(Him, next));
        // the same binding again: nothing to set
        _calls.Clear();
        VillagerArsenals.Bind(Him, next, () => true);
        Assert.Empty(_calls);
        // the old mind letting go late does not take the new one's binding
        VillagerArsenals.Unbind(Him, old, sameWorld: true);
        Assert.Empty(_calls);
        Assert.True(VillagerArsenals.Bound(Him, next));
    }

    [Fact]
    public void AnEntityIdTakenByAnotherVillagersMindKeepsThatMindsBinding()
    {
        var tobin = Tobin();
        var fred = Tobin("fred");
        VillagerArsenals.Bind(Him, tobin, () => true);
        var his = VillagerArsenals.For(Him, Sword);
        _calls.Clear();
        VillagerArsenals.Bind(Him, fred, () => true);   // his id now another villager's body, found first by that one's mind
        Assert.Equal(["rearm 40", $"remove blocks:tobin:villager@{Sword}"], _calls);
        Assert.False(VillagerArsenals.IsOwn(his));
        _calls.Clear();
        VillagerArsenals.Unbind(Him, tobin, sameWorld: true);   // Tobin's mind lets go of the old body
        Assert.Empty(_calls);
        Assert.True(VillagerArsenals.Bound(Him, fred));
        Assert.NotEqual(his, VillagerArsenals.For(Him, Sword));
    }

    [Fact]
    public void OnlyAttacksOrRulesMakeAnArsenalOfHisOwn()
    {
        VillagerArsenals.Bind(Him, Tobin(attacks: 0), () => true);
        Assert.Equal(Sword, VillagerArsenals.For(Him, Sword));
        Assert.Empty(_written);
        VillagerArsenals.Bind(Neighbor, Tobin("fred", attacks: 0, rules: 1), () => true);
        Assert.NotEqual(Sword, VillagerArsenals.For(Neighbor, Sword));
    }
}
