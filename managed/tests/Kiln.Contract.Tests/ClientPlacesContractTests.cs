// SPDX-License-Identifier: MIT
// ClientPlaces (1.0): the graves, flame altars and tracked quest a game client knows, from kiln.places.client (kiln_client_places.h:
// KilnClientPlace, 40 bytes, and the table { header, graves, altars, tracked_quest }). Native side: client_places_test.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ClientPlacesContractTests : FakeTableTest
{
    private static int _rc;
    private static uint _graves, _altars, _player;

    // place i: at (i*100, 40, i*100+1); altar i has entity 70+i, and altar 1 is the preferred one
    private static int Fill(byte* o, uint capacity, uint* count, uint total, bool altars)
    {
        if (count == null || o == null || capacity == 0 || *(uint*)o != 40) return 1;
        *count = 0;
        if (_rc != 0) return _rc;
        for (uint i = 0; i < total && i < capacity; i++)
        {
            var at = o + i * 40;
            *(uint*)at = 40;
            *(uint*)(at + 4) = altars ? 70 + i : 0;
            *(uint*)(at + 8) = altars && i == 1 ? 1u : 0u;
            var p = (double*)(at + 16);
            (p[0], p[1], p[2]) = (i * 100, 40, i * 100 + 1);
        }
        *count = total;
        return total <= capacity ? 0 : 5;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGraves(byte* o, uint capacity, uint* count) => Fill(o, capacity, count, _graves, altars: false);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAltars(byte* o, uint capacity, uint* count) => Fill(o, capacity, count, _altars, altars: true);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeState(uint* state)
    {
        state[1] = 1;  // a game client
        state[4] = _player;
        return 0;
    }

    private void Serve(bool there)
    {
        var items = typeof(ClientItems).Assembly.GetType("Kiln.ClientItemsNative", throwOnError: true)!;
        foreach (var (owner, name) in new[] { (typeof(ClientPlaces), "_table"), (typeof(Client), "_table"), (items, "_table") })
        {
            var field = owner.GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!;
            Swap(owner, name, Pointer.Box(null, field.FieldType));
        }
        var client = (byte*)NativeMemory.AllocZeroed(64);  // left allocated, as Alloc's blocks
        *(ServiceHeader*)client = new ServiceHeader { Size = 64, Version = 1 };
        *(delegate* unmanaged[Cdecl]<uint*, int>*)(client + sizeof(ServiceHeader)) = &FakeState;
        Backend.Tables["kiln.client"] = (nint)client;
        Backend.Tables.Remove("kiln.items.client");  // no name can be read: an altar stays listed without one
        Backend.Tables.Remove("kiln.places.client");
        if (!there) return;
        var size = sizeof(ServiceHeader) + 3 * sizeof(nint);
        var t = (byte*)NativeMemory.AllocZeroed((nuint)size);
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)size, Version = 1 };
        *(delegate* unmanaged[Cdecl]<byte*, uint, uint*, int>*)(t + sizeof(ServiceHeader)) = &FakeGraves;
        *(delegate* unmanaged[Cdecl]<byte*, uint, uint*, int>*)(t + sizeof(ServiceHeader) + sizeof(nint)) = &FakeAltars;
        *(delegate* unmanaged[Cdecl]<uint*, int>*)(t + sizeof(ServiceHeader) + 2 * sizeof(nint)) = &FakeQuest;
        Backend.Tables["kiln.places.client"] = (nint)t;
    }

    private static uint _quest;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeQuest(uint* quest)
    {
        if (quest == null) return 1;
        *quest = _rc == 0 ? _quest : 0;
        return _rc;
    }

    [Fact]
    public void The_tracked_quest_is_a_number_none_or_unknown()
    {
        (_rc, _quest, _player) = (0, 0x1234, 7);
        Serve(there: true);
        Assert.True(ClientPlaces.TryGetTrackedQuest(out var quest));
        Assert.Equal(0x1234u, quest);
        _quest = 0;  // known: none is tracked
        Assert.True(ClientPlaces.TryGetTrackedQuest(out quest));
        Assert.Equal(0u, quest);
        (_rc, _quest) = (3, 9);  // not measured on this build
        Assert.False(ClientPlaces.TryGetTrackedQuest(out quest));
        Assert.Equal(0u, quest);
        (_rc, _player) = (0, 0);  // no character in a world
        Assert.False(ClientPlaces.TryGetTrackedQuest(out _));
        (_rc, _player) = (4, 7);
        Assert.Throws<InvalidOperationException>(() => ClientPlaces.TryGetTrackedQuest(out _));
        (_rc, _player) = (0, 7);
        Serve(there: false);
        Assert.False(ClientPlaces.TryGetTrackedQuest(out _));
    }

    [Fact]
    public void The_graves_and_the_altars()
    {
        (_rc, _graves, _altars, _player) = (0, 3, 2, 7);
        Serve(there: true);
        Assert.True(ClientPlaces.TryGetGraves(out var graves));
        Assert.Equal([new WorldPosition(0, 40, 1), new WorldPosition(100, 40, 101), new WorldPosition(200, 40, 201)], graves);
        Assert.True(ClientPlaces.TryGetAltars(out var altars));
        Assert.Equal(2, altars.Count);
        Assert.Equal(new EntityId(70), altars[0].Entity);
        Assert.False(altars[0].IsPreferredSpawn);
        Assert.True(altars[1].IsPreferredSpawn);
        Assert.Null(altars[1].Name);
        Assert.False(ClientPlaces.OpenAltarRename(altars[1].Entity));  // older table
        Assert.True(ClientPlaces.RenamingAltar.IsNone);
        Assert.Equal("Flame Altar at 100, 101", altars[1].DisplayName);
        Assert.Equal("Home", (altars[1] with { Name = "Home" }).DisplayName);
        (_graves, _altars) = (0, 0);  // known: there are none
        Assert.True(ClientPlaces.TryGetGraves(out graves));
        Assert.Empty(graves);
        Assert.True(ClientPlaces.TryGetAltars(out altars));
        Assert.Empty(altars);
    }

    [Fact]
    public void What_cannot_be_told_is_unknown_never_none()
    {
        (_rc, _graves, _altars, _player) = (2, 3, 2, 7);  // no world, or the layout does not hold
        Serve(there: true);
        Assert.False(ClientPlaces.TryGetGraves(out var graves));
        Assert.Empty(graves);
        Assert.False(ClientPlaces.TryGetAltars(out var altars));
        Assert.Empty(altars);
        (_rc, _player) = (0, 0);  // no character in a world yet: nothing of the world before is given out
        Assert.False(ClientPlaces.TryGetGraves(out _));
        Assert.False(ClientPlaces.TryGetAltars(out _));
        _player = 7;
        Serve(there: false);  // a Kiln before 1.0
        Assert.False(ClientPlaces.TryGetGraves(out _));
        Assert.False(ClientPlaces.TryGetAltars(out _));
    }

    [Fact]
    public void A_chest_this_client_cannot_read_is_unknown_never_not_looted()
    {
        Assert.False(ClientPlaces.Looted(true, true, [1, 0]));
        Assert.True(ClientPlaces.Looted(true, true, [1, 1]));
        Assert.Null(ClientPlaces.Looted(false, true, [1, 1]));  // not a loot chest of the world
        Assert.Null(ClientPlaces.Looted(true, false, [1, 0]));  // not loaded here, or not read
        Assert.Null(ClientPlaces.Looted(true, true, [0, 0]));   // not what a chest's state looks like
        Assert.Null(ClientPlaces.Looted(true, true, [1, 7]));
        (_rc, _player) = (0, 0);
        Serve(there: true);
        Assert.Null(ClientPlaces.IsChestLooted(new EntityId(500)));  // no character in a world
        Assert.Null(ClientPlaces.IsChestLooted(default));
    }

    [Fact]
    public void Off_the_main_thread_it_throws()
    {
        (_rc, _graves, _altars, _player) = (4, 1, 1, 7);
        Serve(there: true);
        Assert.Throws<InvalidOperationException>(() => ClientPlaces.TryGetGraves(out _));
        Assert.Throws<InvalidOperationException>(() => ClientPlaces.TryGetAltars(out _));
    }
}
