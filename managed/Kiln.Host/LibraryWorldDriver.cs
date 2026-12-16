// SPDX-License-Identifier: MIT
namespace Kiln.Host;

// Only the host's Pre entry can open a world. The core's per-kind session
// serial survives reuse of a world address. An address is compared locally
// while that session is live and never becomes an ID or a diagnostic.
internal sealed unsafe class LibraryWorldDriver(ModManager mods, bool client)
{
    private sealed record ActiveWorld(LibraryRole Role, uint Serial, nuint World);
    private volatile ActiveWorld? _active;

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
        if (_active is { } current && current.Role == role && current.Serial == serial)
        {
            if (current.World != world) Retire();
            return;
        }
        Retire();
        _active = new(role, serial, world);
        mods.LibraryWorldChanged(role, serial, authority ? "server" : "client");
    }

    internal void Stopping(uint kind, uint session)
    {
        if (_active is { } current &&
            kind == (current.Role == LibraryRole.Authority ? KilnAbi.WorldServer : KilnAbi.WorldClient) &&
            session == current.Serial)
            Retire();
    }

    // A callback can arrive between host updates. A reused thread or world address alone
    // cannot prove that an earlier admission still identifies the stepping world.
    internal bool InDedicatedWorld(KilnApi* api) =>
        !client && _active is { } current && InCurrentWorld(api, LibraryRole.Authority, current.Serial);

    internal bool InCurrentWorld(KilnApi* api, LibraryRole role, ulong token)
    {
        var current = _active;
        if (role == LibraryRole.None || current is null || current.Role != role || current.Serial == 0 ||
            token != current.Serial || current.World == 0 || api == null || api->Size < sizeof(KilnApi) ||
            api->AbiVersion != KilnAbi.Version || api->Session == null || api->World == null ||
            api->OnWorldThread == null || api->Side == null)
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
            session.Sessions[kind] == token && session.Worlds[kind] == current.World && api->World(kind) == current.World;
    }

    internal void Retire()
    {
        var previous = Interlocked.Exchange(ref _active, null);
        if (previous is null) return;
        mods.LibraryWorldChanged(previous.Role, 0, null);
    }
}
