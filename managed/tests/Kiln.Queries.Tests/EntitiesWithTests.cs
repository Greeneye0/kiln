// SPDX-License-Identifier: MIT
// Mod API 0.2.80: Queries.EntitiesInSphereWith, the entities near a point that have a component.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed unsafe class EntitiesWithTests
{
    private static KilnHarness Started()
    {
        var kiln = new KilnHarness();
        kiln.Step(2);
        return kiln;
    }

    [Fact]
    public void The_answer_is_EntitiesInSphere_with_the_others_left_out()
    {
        using var kiln = Started();
        var random = new Random(7);
        WorldPosition At() => new(random.Next(-20, 21), random.Next(-5, 6), random.Next(-20, 21));  // whole metres: ties happen
        var made = new List<EntityId>();
        for (var i = 0; i < 200; i++)
        {
            var e = kiln.Entities.Create(At());
            if (random.Next(3) == 0) kiln.Entities.SetBytes(e, "Movement", new byte[80]);
            made.Add(e);
        }
        for (var i = 0; i < 40; i++)
        {
            var center = At();
            var radius = random.Next(0, 25);
            var exclude = made[random.Next(made.Count)];
            var max = i % 3 == 0 ? random.Next(1, 5) : Queries.MaxEntities;
            var expected = kiln.Run(() => Queries.EntitiesInSphere(center, radius, exclude).Entities.Where(e => World.Has(e, "Movement")).ToList());
            var got = kiln.Run(() => Queries.EntitiesInSphereWith("Movement", center, radius, exclude, max));
            Assert.True(got.Ok);
            Assert.Null(got.Reason);
            Assert.Equal(expected.Take(max), got.Entities);
            Assert.Equal(expected.Count, got.Total);
            Assert.Equal(expected.Count > max, got.Truncated);
        }
    }

    [Fact]
    public void A_component_nothing_has_gives_nothing_and_bad_arguments_are_refused()
    {
        using var kiln = Started();
        var center = new WorldPosition(0, 10, 0);
        kiln.Entities.Create(center);

        var none = kiln.Run(() => Queries.EntitiesInSphereWith("NoSuchComponent", center, 5));
        Assert.True(none.Ok);
        Assert.Empty(none.Entities);
        Assert.Equal(0, none.Total);

        Assert.Throws<InvalidOperationException>(() => Queries.EntitiesInSphereWith("Movement", center, 5));  // off the tick thread
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.EntitiesInSphereWith("", center, 5)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.EntitiesInSphereWith("Movement", center, -1)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.EntitiesInSphereWith("Movement", center, double.NaN)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.EntitiesInSphereWith("Movement", center, 5, max: 0)));
    }

    private static int RefusedInside(QueriesNative.EntityResult* result)
    {
        var why = "InsideProgram"u8;  // constant data: it has a fixed place
        result->Reason = new NativeStr { Ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(why)), Len = (nuint)why.Length };
        return QueriesNative.WrongThread;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int By(ulong owner, QueriesNative.EntityRequest* request, uint* ids, uint capacity, QueriesNative.EntityResult* result) =>
        RefusedInside(result);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WithBy(ulong owner, NativeStr component, QueriesNative.EntityRequest* request, uint* ids, uint capacity,
        QueriesNative.EntityResult* result) => RefusedInside(result);

    [Fact]
    public void Inside_a_world_program_the_searches_throw_and_say_so()
    {
        using var kiln = Started();
        var owned = QueriesNative.Owned;
        var with = QueriesNative.EntitiesWith;
        Assert.True(owned != null && with != null);
        var (by, withBy) = ((nint)owned->EntitiesBy, (nint)with->EntitiesWithBy);
        try
        {
            owned->EntitiesBy = &By;
            with->EntitiesWithBy = &WithBy;
            var at = new WorldPosition(0, 10, 0);
            foreach (var ask in new Action[]
                     {
                         () => Queries.EntitiesInSphere(at, 5),
                         () => Queries.EntitiesInBox(at, at),
                         () => Queries.EntitiesInSphereWith("Movement", at, 5),
                     })
                Assert.Contains("inside a world program's update", Assert.Throws<InvalidOperationException>(() => kiln.Run(ask)).Message);
        }
        finally
        {
            owned->EntitiesBy = (delegate* unmanaged[Cdecl]<ulong, QueriesNative.EntityRequest*, uint*, uint, QueriesNative.EntityResult*, int>)by;
            with->EntitiesWithBy = (delegate* unmanaged[Cdecl]<ulong, NativeStr, QueriesNative.EntityRequest*, uint*, uint, QueriesNative.EntityResult*, int>)withBy;
        }
    }
}
