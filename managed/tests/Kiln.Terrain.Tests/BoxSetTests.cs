// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace TerrainTests;

// The bounded boxes a history entry keeps (JournalInfo.Boxes, since 1.0).
public sealed class BoxSetTests
{
    [Fact]
    public void Whatever_is_added_it_stays_covered_by_at_most_64_boxes()
    {
        var random = new Random(1);
        for (var run = 0; run < 20; run++)
        {
            var set = new BoxSet();
            var added = new List<CellBox>();
            for (var i = 0; i < 400; i++)
            {
                var box = new CellBox(random.Next(-200, 200), random.Next(0, 64), random.Next(-200, 200),
                    random.Next(1, 9), random.Next(1, 9), random.Next(1, 9));
                added.Add(box);
                set.Add(box);
                Assert.InRange(set.Boxes.Count, 1, BoxSet.Max);
                Assert.Contains(set.Boxes, b => BoxSet.Join(b, box) == b);
            }
            Assert.All(added, box => Assert.Contains(set.Boxes, b => BoxSet.Join(b, box) == b));
        }
    }

    [Fact]
    public void Parts_that_make_one_box_become_one_and_past_the_bound_near_ones_join_first()
    {
        var set = new BoxSet();
        for (var x = 0; x < 16; x++) set.Add(new(x, 0, 0, 1, 1, 1));
        Assert.Equal([new CellBox(0, 0, 0, 16, 1, 1)], set.Boxes);
        set = new BoxSet();
        // 64 boxes far apart, then one right beside the first: that pair is the one joined
        for (var i = 0; i < 64; i++) set.Add(new(1000 * i, 0, 0, 1, 1, 1));
        set.Add(new(2, 0, 0, 1, 1, 1));
        Assert.Equal(64, set.Boxes.Count);
        Assert.Contains(new CellBox(0, 0, 0, 3, 1, 1), set.Boxes);
    }
}
