// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln.Host.Tests;

[CollectionDefinition("memory warning", DisableParallelization = true)]
public sealed class MemoryWarningCollection;

[Collection("memory warning")]
public sealed class MemoryWarningTests : IDisposable
{
    private const long MB = 1 << 20, GB = 1L << 30;
    private long _now = 1000;

    public MemoryWarningTests()
    {
        MemoryWarning.Reset();
        MemoryWarning.Clock = () => _now;
    }

    public void Dispose() => MemoryWarning.Reset();

    private static void Reading(long load, long total = 16 * GB, long high = 144 * GB / 10) =>
        MemoryWarning.Read = () => new(100 * MB, load, high, total);

    [Fact]
    public void A_full_machine_is_said_at_most_once_in_ten_minutes()
    {
        Reading(load: 15 * GB);
        Assert.Equal("memory: the machine is almost out of memory: the .NET heap holds 100 MB, 15.0 GB of memory is in use, " +
                     "16.0 GB in the machine; mod data may not be saved", MemoryWarning.Check());
        Assert.Null(MemoryWarning.Check());
        Assert.Null(MemoryWarning.Thrown(new OutOfMemoryException()));
        _now += MemoryWarning.EveryMs - 1;
        Assert.Null(MemoryWarning.Check());
        _now += 1;
        Assert.NotNull(MemoryWarning.Check());
    }

    [Fact]
    public void A_machine_with_room_says_nothing_until_an_out_of_memory_error_arrives()
    {
        Reading(load: 8 * GB);
        Assert.Null(MemoryWarning.Check());
        Assert.Null(MemoryWarning.Thrown(new InvalidOperationException("not memory")));
        Assert.Null(MemoryWarning.Thrown(null));
        var line = MemoryWarning.Thrown(new TargetInvocationException(new OutOfMemoryException()));
        Assert.StartsWith("memory: an out-of-memory error reached Kiln: the .NET heap holds 100 MB, 8.0 GB of memory is in use", line);
    }

    [Fact]
    public void Before_the_first_collection_the_check_says_nothing()
    {
        Reading(load: 0, high: 0);
        Assert.Null(MemoryWarning.Check());
    }

    [Fact]
    public void An_admins_lower_limit_is_named_as_one()
    {
        Reading(load: 8 * GB, total: GB);
        Assert.Contains(", a heap limit of 1.0 GB set for this process; ", MemoryWarning.Thrown(new OutOfMemoryException()));
    }

    [Fact]
    public void The_real_reading_works()
    {
        MemoryWarning.Reset();
        GC.Collect();
        Assert.NotNull(MemoryWarning.Thrown(new OutOfMemoryException()));
    }
}
