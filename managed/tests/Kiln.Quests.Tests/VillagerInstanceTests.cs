// SPDX-License-Identifier: MIT
// 0.2.0-dev.33 K: VillagerInstances without a game: argument rules come first, every call refuses before anything is written
// while npcs.instances is off (here: no row), and the records' DisplayName is never null or empty.
using Kiln;
using Xunit;

namespace Kiln.QuestTests;

public class VillagerInstanceTests
{
    private static readonly WorldPosition Home = new(3802, 835, 1500);

    [Fact]
    public void Bad_arguments_are_argument_errors_before_the_capability()
    {
        Assert.Throws<ArgumentException>(() => { _ = VillagerInstances.Place(new SurvivorId(0), Home, 10); });
        Assert.Throws<ArgumentException>(() => { _ = VillagerInstances.Place(new SurvivorId(7), new WorldPosition(double.NaN, 0, 0), 10); });
        Assert.Throws<ArgumentException>(() => { _ = VillagerInstances.Place(new SurvivorId(7), Home, 0); });
        Assert.Throws<ArgumentException>(() => { _ = VillagerInstances.Place(new SurvivorId(7), Home, -1); });
        Assert.Throws<ArgumentException>(() => { _ = VillagerInstances.Place(new SurvivorId(7), Home, double.PositiveInfinity); });
        Assert.Throws<ArgumentException>(() => { _ = VillagerInstances.Place(new SurvivorId(7), Home, 10, float.NaN); });
        Assert.Throws<ArgumentException>(() => { _ = VillagerInstances.Remove(Guid.Empty); });
    }

    [Fact]
    public void Every_call_refuses_before_a_write_while_the_capability_is_off()
    {
        Assert.False(Capabilities.Is(VillagerInstances.Capability));
        var place = Assert.Throws<KilnUnavailableException>(() => { _ = VillagerInstances.Place(new SurvivorId(0x672da6c9), Home, 12, 90); });
        Assert.Equal("npcs.instances", place.Capability);
        Assert.False(string.IsNullOrEmpty(place.Reason));
        Assert.Equal("npcs.instances", Assert.Throws<KilnUnavailableException>(() => VillagerInstances.List()).Capability);
        Assert.Equal("npcs.instances", Assert.Throws<KilnUnavailableException>(() => { _ = VillagerInstances.Remove(Guid.NewGuid()); }).Capability);
        Assert.IsAssignableFrom<NotSupportedException>(place);
    }

    [Fact]
    public void Display_names_are_never_empty()
    {
        Assert.False(string.IsNullOrWhiteSpace(VillagerInstances.DisplayName));
        var id = new Guid("0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0");
        var named = new VillagerInstance(id, new SurvivorId(7), new EntityId(2034), Home, 12, "Second blacksmith");
        Assert.Equal("Second blacksmith", named.DisplayName);
        var unnamed = new VillagerInstance(id, new SurvivorId(7), EntityId.None, Home, 12, null!);
        Assert.Equal("Villager instance 0b1c2d3e", unnamed.DisplayName);
        Assert.Equal("Villager instance 0b1c2d3e", (named with { DisplayName = " " }).DisplayName);
        Assert.Equal("Third", (unnamed with { DisplayName = "Third" }).DisplayName);
        var (gotId, source, _, home, range, name) = named;
        Assert.Equal((id, new SurvivorId(7), Home, 12.0, "Second blacksmith"), (gotId, source, home, range, name));

        var refused = new VillagerInstanceResult(false, "Unsupported: no qualified identity path", null, "");
        Assert.Equal("Refused", refused.DisplayName);
        IKilnResult result = refused;
        Assert.False(result.Ok);
        Assert.Equal("Unsupported: no qualified identity path", result.Reason);
        Assert.Equal("Second blacksmith: done", new VillagerInstanceResult(true, null, named, null!).DisplayName);
        Assert.Equal("Second blacksmith: refused", new VillagerInstanceResult(false, "x", named, "").DisplayName);
        Assert.Equal("Placed", new VillagerInstanceResult(true, null, named, "Placed").DisplayName);
    }
}
