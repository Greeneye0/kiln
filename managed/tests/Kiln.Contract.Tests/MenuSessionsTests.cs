// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class MenuSessionsTests : FakeTableTest
{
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
            Assert.Equal(MenuResult.ModUnloaded, Client.Sessions.Cancel());
            Assert.False(Client.Sessions.Ready);
            Assert.Null(Ui.Menus.AddBeforePlay("Foo", () => { }));
            Assert.Null(Ui.Menus.AddPlayTile("Foo", "Bar", () => { }));
        }, () => "", refused: _ => false);
    }
}
