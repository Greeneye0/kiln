// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class MenuSessionsTests : FakeTableTest
{
    private static int _calls, _removed;
    private static delegate* unmanaged[Cdecl]<ulong, void> _click;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong owner, byte* state)
    {
        if (owner != 77 || *(uint*)state != 88) return 1;
        state[4] = 1;
        state[6] = (byte)MenuResult.GameError;
        state[7] = 57;
        *(ushort*)(state + 8) = 258;
        *(ushort*)(state + 10) = 4;
        state[12] = 2;
        "127.0.0.1:15637"u8.CopyTo(new Span<byte>(state + 16, 64));
        var slots = *(byte**)(state + 80);
        if (slots != null)
        {
            state[13] = state[14] = 1;
            *(ushort*)slots = 258;
            *(ushort*)(slots + 2) = 5;
            "Glade"u8.CopyTo(new Span<byte>(slots + 4, 256));
            *(ushort*)(slots + 260) = 4;
            *(ushort*)(slots + 262) = 0;
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Join(ulong owner, NativeStr target, NativeStr password)
    {
        ++_calls;
        return owner == 77 && target.ToString() == "127.0.0.1:15637" && password.Len == 4 &&
            new ReadOnlySpan<byte>(password.Ptr, 4).SequenceEqual("üab"u8)
            ? (uint)MenuResult.Pending : (uint)MenuResult.Invalid;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Add(ulong owner, byte* item, ulong* handle)
    {
        if (owner != 77 || *(uint*)item != 64 || *(uint*)(item + 4) != 2 || *(int*)(item + 8) != -2 ||
            *(uint*)(item + 12) != 5 || (*(NativeStr*)(item + 24)).ToString() != "Return") return 1;
        _click = *(delegate* unmanaged[Cdecl]<ulong, void>*)(item + 56);
        *handle = 987;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Remove(ulong owner, ulong handle)
    {
        if (owner == 77 && handle == 987) ++_removed;
        return 0;
    }

    [Fact]
    public void Snapshot_and_click_use_the_owners_table_and_utf8_bytes()
    {
        var field = typeof(Client.Sessions).GetField("_api", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client.Sessions), "_api", Pointer.Box(null, field.FieldType));
        var table = (nint*)NativeMemory.AllocZeroed(56);
        *(ServiceHeader*)table = new() { Size = 56, Version = 1 };
        table[1] = (nint)(delegate* unmanaged[Cdecl]<ulong, byte*, int>)&Read;
        table[2] = (nint)(delegate* unmanaged[Cdecl]<ulong, NativeStr, NativeStr, uint>)&Join;
        table[5] = (nint)(delegate* unmanaged[Cdecl]<ulong, byte*, ulong*, int>)&Add;
        table[6] = (nint)(delegate* unmanaged[Cdecl]<ulong, ulong, int>)&Remove;
        Backend.Tables["kiln.ui.sessions"] = (nint)table;
        _calls = _removed = 0;
        Assert.True(Client.Sessions.Ready);
        Assert.Equal((byte)57, Client.Sessions.GameError);
        Assert.Equal((ushort)258, Client.Sessions.LastWorld);
        Assert.Equal(WorldMode.Hosted, Client.Sessions.LastMode);
        Assert.Null(Client.Sessions.Access);
        Assert.Null(Client.Sessions.LastAccess);
        Assert.Equal((ushort)4, Client.Sessions.LastCharacter);
        var world = Assert.Single(Client.Sessions.Worlds);
        Assert.True(world.Cloud);
        Assert.Equal("Glade", world.DisplayName);
        Assert.Equal("Slot 4", Assert.Single(Client.Sessions.Characters).DisplayName);
        Assert.Equal(MenuResult.Invalid, Client.Sessions.Join("example", "a\0b"));
        Assert.Equal(MenuResult.Invalid, Client.Sessions.Join("example", new string('ü', 513)));
        Assert.Equal(0, _calls);
        var answer = MenuResult.Idle;
        using var tile = Ui.Menus.AddPlayTile("Return", "Play", () =>
            answer = Client.Sessions.Join(Client.Sessions.LastServer!, "üab"), order: -2, slide: 5);
        Assert.NotNull(tile);
        Assert.True(tile.Active);
        _click(987);
        Assert.Equal(MenuResult.Pending, answer);
        PlayMenuEntry.Retire(Mod);
        Assert.False(tile.Active);
        _click(987);
        Assert.Equal(1, _calls);
        Assert.Equal(1, _removed);
    }

    [Fact]
    public void Older_clients_and_servers_have_no_menu()
    {
        Assert.False(Client.Sessions.Ready);
        Assert.False(Client.Sessions.Busy);
        Assert.Empty(Client.Sessions.Worlds);
        Assert.Empty(Client.Sessions.Characters);
        Assert.Null(Client.Sessions.LastServer);
        Assert.Null(Client.Sessions.LastWorld);
        Assert.Equal(MenuResult.Unavailable, Client.Sessions.Join("127.0.0.1:15637"));
        Assert.Equal(MenuResult.Unavailable, Client.Sessions.StartWorld(1, 1, WorldMode.Offline));
        Assert.Equal(MenuResult.Unavailable, Client.Sessions.Cancel());
        Assert.Null(Ui.Menus.AddBeforePlay("Foo", () => { }));
        Assert.Null(Ui.Menus.AddPlayTile("Foo", "Bar", () => { }));
    }

    [Fact]
    public void Retired_mod_cannot_act_as_the_loader()
    {
        var old = HostAccess.CreateContext(new ModInfo("left", "Left", "1.0.0", "."), 78, ".");
        LateCalls.LateCall(old, () =>
        {
            Assert.Equal(MenuResult.ModUnloaded, Client.Sessions.Join("127.0.0.1:15637"));
            Assert.Equal(MenuResult.ModUnloaded, Client.Sessions.StartWorld(1, 1, WorldMode.Hosted));
            Assert.Equal(MenuResult.ModUnloaded, Client.Sessions.StartWorld(1, 1, WorldMode.Hosted, WorldAccess.Public));
            Assert.Null(Client.Sessions.Access);
            Assert.Null(Client.Sessions.LastAccess);
            Assert.Equal(MenuResult.ModUnloaded, Client.Sessions.Cancel());
            Assert.False(Client.Sessions.Ready);
            Assert.Null(Ui.Menus.AddBeforePlay("Foo", () => { }));
            Assert.Null(Ui.Menus.AddPlayTile("Foo", "Bar", () => { }));
        }, () => "", refused: _ => false);
    }
}
