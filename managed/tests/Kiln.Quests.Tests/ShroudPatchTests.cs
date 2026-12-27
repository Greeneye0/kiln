// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.QuestTests;

public sealed class ShroudPatchTests
{
    private static ShroudRoot Root => new("root", "", false, 1, null,
        new(new(0x7740B10C, default, default, 1), ProgressScope.Character));

    [Fact]
    public void TheFirstOwnerWinsAndLeavingRevealsTheNextThenTheGame()
    {
        var a = ("a", new Dictionary<string, bool> { ["root"] = false });
        var b = ("b", new Dictionary<string, bool> { ["root"] = true });
        Assert.Equal(("a", false), ShroudPatches.Resolve([b, a], [Root])[0]);
        Assert.Equal(("b", true), ShroudPatches.Resolve([b], [Root])[0]);
        Assert.Empty(ShroudPatches.Resolve([], [Root]));
        Assert.Equal(78, ShroudMapping.Roots.Length);
        Assert.Equal(78, ShroudMapping.Roots.Select(p => p.Knowledge).Distinct().Count());
        Assert.Equal(78, ShroudMapping.Roots.Select(p => p.Patch).Distinct().Count());
        Assert.Equal(0xBD41BFF8u, ShroudMapping.Roots[0].Patch);
    }

    [Fact]
    public void TheGameCanClearAndRegrowUnderAHoldWithoutCharacterKnowledge()
    {
        var held = new ShroudPatch(Root, false, "b", true, null);
        var gone = new ShroudPatch(Root, true, "b", true, null);
        Assert.False(ShroudPatches.Changed(null, held));
        Assert.False(ShroudPatches.Changed(held, held));
        Assert.True(ShroudPatches.Changed(held, gone));
        Assert.True(ShroudPatches.Changed(gone, held));
        Assert.True(held.Cleared);
        Assert.False(held.GameCleared);
        Assert.True(ShroudPatches.Changed(held, new(Root, false, null, null, null)));
    }

    private static byte[] Decode(byte[] data)
    {
        NetReader r = new(data);
        return ShroudSync.Decode(ref r);
    }

    [Fact]
    public void CompleteSnapshotChecksTheChoicesAndTheTransportPadding()
    {
        byte[] votes = new byte[78];
        votes[0] = 1;
        votes[^1] = 2;
        var writer = new NetWriter();
        ShroudSync.Encode(votes, writer);
        byte[] bytes = writer.ToArray();
        for (int i = 0; i <= 3; ++i) Assert.Equal(votes, Decode([.. bytes, .. new byte[i]]));
        Assert.Throws<NetFormatException>(() => Decode([.. bytes, 1]));
        Assert.Throws<NetFormatException>(() => Decode([.. bytes, 0, 0, 0, 0]));
        Assert.Throws<NetFormatException>(() => Decode(bytes[..^1]));
        bytes[2] = 3;
        Assert.Throws<NetFormatException>(() => Decode(bytes));
    }
}
