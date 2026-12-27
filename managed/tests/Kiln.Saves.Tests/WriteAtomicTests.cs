// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed class WriteAtomicTests
{
    [Fact]
    public void A_temporary_name_left_by_a_previous_process_is_not_ours_to_truncate_or_remove()
    {
        var dir = Directory.CreateTempSubdirectory("kiln-atomic-").FullName;
        try
        {
            var path = Path.Combine(dir, "free");
            var counter = typeof(WorldStore).GetField("_tmpCounter", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var other = $"{path}.tmp-{Environment.ProcessId}-{(long)counter.GetValue(null)! + 1}";
            File.WriteAllText(other, "keep");
            var disk = new DiskTime();
            WorldStore.WriteAtomic(path, [4, 5], ref disk);
            Assert.Equal("keep", File.ReadAllText(other));
            Assert.Equal([4, 5], File.ReadAllBytes(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A write that cannot be put in place (here a folder holds the name) leaves no temporary file behind, in
    /// every durability: nothing else deletes a <c>.tmp-&lt;pid&gt;-&lt;n&gt;</c>, and each is a whole file.</summary>
    [Theory]
    [InlineData(0)]  // WorldStore.Durability: Lazy, Through, Forced (internal: no public test parameter of that type)
    [InlineData(1)]
    [InlineData(2)]
    public void A_write_that_cannot_be_put_in_place_leaves_no_temporary_file(int durability)
    {
        var how = (WorldStore.Durability)durability;
        var dir = Directory.CreateTempSubdirectory("kiln-atomic-").FullName;
        try
        {
            var path = Path.Combine(dir, "taken");
            Directory.CreateDirectory(path);
            var disk = new DiskTime();
            Assert.ThrowsAny<Exception>(() => WorldStore.WriteAtomic(path, [1, 2, 3], ref disk, how));
            Assert.Empty(Directory.GetFiles(dir, "taken.tmp-*"));
            // and one that can still works
            var ok = Path.Combine(dir, "free");
            WorldStore.WriteAtomic(ok, [4, 5], ref disk, how);
            Assert.Equal([4, 5], File.ReadAllBytes(ok));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
