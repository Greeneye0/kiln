// SPDX-License-Identifier: MIT
namespace Kiln.Host;

// Only the host's Pre entry can open a world. The core's per-kind session
// serial survives reuse of a world address. An address is compared locally
// while that session is live and never becomes an ID or a diagnostic.
internal sealed unsafe class LibraryWorldDriver(ModManager mods, bool client)
{
    private LibraryRole _role;
    private uint _serial;
    private nuint _world;

    internal void Update(KilnApi* api, ulong step, bool started)
    {
        var authority = !client || mods.Hosting;
        var kind = authority ? KilnAbi.WorldServer : KilnAbi.WorldClient;
        var role = authority ? LibraryRole.Authority : LibraryRole.Client;
        var side = client ? KilnAbi.SideClient : KilnAbi.SideServer;
        var state = !client ? KilnSessionInfo.Dedicated : authority ? KilnSessionInfo.Host : KilnSessionInfo.Remote;
        KilnSessionInfo session = default;
        session.Size = (uint)sizeof(KilnSessionInfo);
        if (authority && !started || step == 0 || api == null || api->Size < sizeof(KilnApi) ||
            api->AbiVersion != KilnAbi.Version || api->Session == null || api->Side == null || api->Side() != side ||
            api->OnWorldThread == null || api->OnWorldThread(kind) == 0 || api->World == null ||
            api->Session(&session) != KilnAbi.Ok || session.Size != sizeof(KilnSessionInfo) ||
            session.Side != side || session.State != state || session.Steps[kind] != step ||
            session.Sessions[kind] == 0 || session.Worlds[kind] == 0 || session.Worlds[kind] != api->World(kind))
        {
            Retire();
            return;
        }
        var world = (nuint)session.Worlds[kind];
        var serial = session.Sessions[kind];
        if (_role == role && _serial == serial)
        {
            if (_world != world) Retire();
            return;
        }
        Retire();
        _role = role;
        _serial = serial;
        _world = world;
        mods.LibraryWorldChanged(role, serial, authority ? "server" : "client");
    }

    internal void Stopping(uint kind, uint session)
    {
        if (kind == (_role == LibraryRole.Authority ? KilnAbi.WorldServer : KilnAbi.WorldClient) &&
            session == _serial) Retire();
    }

    // A callback can arrive between host updates. A reused thread or world address alone
    // cannot prove that an earlier admission still identifies the stepping world.
    internal bool InDedicatedWorld(KilnApi* api) =>
        !client && InCurrentWorld(api, LibraryRole.Authority, _serial);

    internal bool InCurrentWorld(KilnApi* api, LibraryRole role, ulong token)
    {
        if (role == LibraryRole.None || _role != role || _serial == 0 || token != _serial ||
            _world == 0 || api == null || api->Size < sizeof(KilnApi) || api->AbiVersion != KilnAbi.Version ||
            api->Session == null || api->World == null || api->OnWorldThread == null || api->Side == null)
            return false;

        var authority = !client || mods.Hosting;
        if (role != (authority ? LibraryRole.Authority : LibraryRole.Client)) return false;
        var kind = authority ? KilnAbi.WorldServer : KilnAbi.WorldClient;
        var side = client ? KilnAbi.SideClient : KilnAbi.SideServer;
        var state = !client ? KilnSessionInfo.Dedicated : authority ? KilnSessionInfo.Host : KilnSessionInfo.Remote;
        if (api->Side() != side || api->OnWorldThread(kind) == 0) return false;
        KilnSessionInfo session = default;
        session.Size = (uint)sizeof(KilnSessionInfo);
        return api->Session(&session) == KilnAbi.Ok && session.Size == sizeof(KilnSessionInfo) &&
            session.Side == side && session.State == state && session.Steps[kind] != 0 &&
            session.Sessions[kind] == token && session.Worlds[kind] == _world && api->World(kind) == _world;
    }

    internal void Retire()
    {
        if (_role == LibraryRole.None) return;
        mods.LibraryWorldChanged(_role, 0, null);
        _role = LibraryRole.None;
        _serial = 0;
        _world = 0;
    }
}
