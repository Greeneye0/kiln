// SPDX-License-Identifier: MIT
// ClientPlaces (1.0): the player's graves and the flame altars a game client knows, for a player who joined someone else's
// world as much as for a host. Native: kiln.places.client (native/core/abi/services/kiln_client_places.h, in
// kiln-items.dll), whose lists are the ones GreeneyeDS's Embervale Teleport and Town Portals read; whether a chest is looted
// is read from the client world's entity, as GreeneyeDS's Worst Map reads it (all MIT, Copyright (c) 2026 Greeneye0).
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A flame altar as a game client's map knows it. Since 1.0.</summary>
/// <param name="Entity">The altar's entity; none when the client's list names none.</param>
/// <param name="Position">Where it stands.</param>
/// <param name="IsPreferredSpawn">It is the player's preferred spawn altar.</param>
/// <param name="Name">The name a player gave it with the Rename button; null when it has none, or when this client cannot
/// read it (the altar is not loaded here).</param>
public sealed record ClientAltar(EntityId Entity, WorldPosition Position, bool IsPreferredSpawn, string? Name)
{
    /// <summary>What to show: <see cref="Name"/>, or "Flame Altar at 120, -340" by its place on the ground.</summary>
    public string DisplayName => !string.IsNullOrEmpty(Name) ? Name
        : string.Create(CultureInfo.InvariantCulture, $"Flame Altar at {Position.X:0}, {Position.Z:0}");
}

/// <summary>Places a game client knows: the player's graves, the flame altars and whether a chest has been looted, hosting or
/// joined, without Kiln or the mod on the server. The game's other map markers are <c>Kiln.MapGameMarkers</c>.
/// Only an open rename window needs a drawing pass. Since 1.0.</summary>
public static unsafe class ClientPlaces
{
    /// <summary>The capability row: a game client's graves and altars can be read on this game build. Since 1.0.</summary>
    public const string Capability = "places.client";

    private const uint MaxPlaces = 64 * 256;  // the native side's bounds
    private const uint PreferredSpawn = 1;    // KILN_CLIENT_PLACE_PREFERRED_SPAWN

    // kiln_client_places.h's KilnClientPlace and KilnClientPlacesApi
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePlace
    {
        public uint Size, Entity, Flags, Reserved;
        public double X, Y, Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativePlace*, uint, uint*, int> Graves;
        public delegate* unmanaged[Cdecl]<NativePlace*, uint, uint*, int> Altars;
        public delegate* unmanaged[Cdecl]<uint*, int> TrackedQuest;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameTable
    {
        public Table Previous;
        public delegate* unmanaged[Cdecl]<uint, byte*, uint, byte*, int> AltarRename;
    }

    private const int Ok = 0, WrongThread = 4, BufferTooSmall = 5;
    private static Table* _table;

    private static Table* Places => _table != null ? _table : (_table = Services.Get<Table>("kiln.places.client", 1));

    /// <summary>Where the player's graves are, as the game's map has them (where the body lies, to be picked up). False
    /// when this client cannot tell: no character yet, a dedicated server, or a game build Kiln has not measured; true with
    /// an empty list when the map has none. The game's main thread (<see cref="Client.Tick"/>, <see cref="Client.Post"/>).
    /// Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    /// <example><code>
    /// if (ClientPlaces.TryGetGraves(out var graves))
    ///     foreach (var grave in graves)
    ///         compass.Add("Your grave", grave);
    /// </code></example>
    [ClientMainThread, ClientOnly]
    public static bool TryGetGraves(out IReadOnlyList<WorldPosition> graves)
    {
        graves = [];
        var t = Places;
        if (t == null || !Read(t->Graves, out var native)) return false;
        var list = new WorldPosition[native.Length];
        for (var i = 0; i < native.Length; i++) list[i] = new WorldPosition(native[i].X, native[i].Y, native[i].Z);
        graves = list;
        return true;
    }

    /// <summary>Every flame altar the client's altar list has, with the preferred spawn altar marked. Results as
    /// <see cref="TryGetGraves"/>. Who placed an altar is not known on a joined client. The game's main thread. Since 1.0.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, ClientOnly]
    public static bool TryGetAltars(out IReadOnlyList<ClientAltar> altars)
    {
        altars = [];
        var t = Places;
        if (t == null || !Read(t->Altars, out var native)) return false;
        var list = new ClientAltar[native.Length];
        for (var i = 0; i < native.Length; i++)
        {
            var entity = new EntityId(native[i].Entity);
            list[i] = new ClientAltar(entity, new WorldPosition(native[i].X, native[i].Y, native[i].Z),
                (native[i].Flags & PreferredSpawn) != 0, NameOf(entity));
        }
        altars = list;
        return true;
    }

    // The active UI pass owns Draw, which keeps its handle alive. Once the owner unloads,
    // this lookup must not keep the callback or its mod alive until the next rename.
    private static WeakReference<NativeUiPass>? _rename;
    private static NativeUiPass? Rename => _rename != null && _rename.TryGetTarget(out var pass) ? pass : null;
    private static EntityId _altar;
    private static uint _session;

    /// <summary>The altar whose rename window this service has requested or is showing, or None. Client main thread.</summary>
    [ClientMainThread, ClientOnly]
    public static EntityId RenamingAltar => Rename is { Active: true } && _session == Client.ClientWorldSession
        ? _altar : EntityId.None;

    /// <summary>Ask the game to open its own rename window for this Flame Altar. The player edits and confirms
    /// the name. Read it back with <see cref="TryGetAltars"/>. False for a missing altar, no permission,
    /// an unavailable window or another rename already in progress. Client main thread, since 1.0.</summary>
    [ClientMainThread, ClientOnly]
    public static bool OpenAltarRename(EntityId altar)
    {
        if (!ModContext.TryCaller("ClientPlaces.OpenAltarRename", out _) || altar.IsNone || !RenamingAltar.IsNone) return false;
        var t = (RenameTable*)Places;
        if (t == null || t->Previous.Header.Size < sizeof(RenameTable) || t->AltarRename == null || Client.LocalPlayer.IsNone ||
            t->AltarRename(altar.Value, null, 0, null) != Ok) return false;
        uint session = Client.ClientWorldSession;
        if (session == 0) return false;
        byte[] name = System.Text.Encoding.UTF8.GetBytes((NameOf(altar) ?? "") + "\0");
        NativeUiPass? request = null;
        void Draw(NativeUiDraw _)
        {
            byte open = 0;
            if (session == Client.ClientWorldSession && !Client.LocalPlayer.IsNone)
            {
                fixed (byte* text = name)
                    if (((RenameTable*)Places)->AltarRename(altar.Value, text, (uint)name.Length - 1, &open) != Ok) open = 0;
            }
            if (open == 0) request?.Dispose();
        }
        try
        {
            Rename?.Dispose();
            _session = session;
            _altar = altar;
            request = Ui.NativePanel.AddPass(NativeUiPart.Play, Draw);
            _rename = new(request);
            return request.Active;
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { return false; }
    }

    /// <summary>The quest the player has set as tracked in the journal (the one the game's map follows), as the game
    /// numbers it; 0 with true when none is tracked. <c>Journal.Find(uint)</c> of Kiln.Quests names it when the number is
    /// a journal quest's entry id (not yet seen in a running game). False when this client cannot tell: no character yet,
    /// a dedicated server, or a game build Kiln has not measured. The game's main thread. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, ClientOnly]
    public static bool TryGetTrackedQuest(out uint questId)
    {
        questId = 0;
        var t = Places;
        if (t == null || t->TrackedQuest == null || Client.LocalPlayer.IsNone) return false;
        uint id = 0;
        var rc = t->TrackedQuest(&id);
        if (rc == WrongThread) throw new InvalidOperationException(
            "ClientPlaces must be read on the game's main thread (Client.Tick or Client.Post)");
        if (rc != Ok) return false;
        questId = id;
        return true;
    }

    /// <summary>Whether a chest of the world has been looted, as this client knows it: true when the game says it is
    /// empty, false while it still holds its loot, null when this client cannot tell (the chest is not loaded here, it is
    /// not a loot chest of the world, or the game's entities cannot be read on this build). A chest outside the loaded area
    /// is unknown, never "not looted". The game's main thread. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not in a mod's code on the game's main thread (<see cref="Client.Tick"/>,
    /// <see cref="Client.Post"/>) or on the tick, and not in a Kiln task.</exception>
    /// <example><code>
    /// if (ClientPlaces.IsChestLooted(chest) == false)
    ///     compass.Add("Not looted yet", at);
    /// </code></example>
    [ClientOnly]
    public static bool? IsChestLooted(EntityId chest)
    {
        if (chest.IsNone || Client.LocalPlayer.IsNone) return null;
        Span<byte> node = stackalloc byte[4], state = stackalloc byte[2];
        // a loot chest of the world has a loot node (0 on a pearl clam) beside the game's "is empty" state
        var loot = WorldConcurrent.TryReadClient("ClientPlaces.IsChestLooted", chest, "SceneLootNodeId", node);
        var empty = loot && WorldConcurrent.TryReadClient("ClientPlaces.IsChestLooted", chest, "InventoryEmptyState", state);
        return Looted(loot, empty, state);
    }

    // InventoryEmptyState {toggleVFX, isEmpty}; GreeneyeDS's Worst Map trusts isEmpty only beside a set toggleVFX.
    internal static bool? Looted(bool lootChest, bool read, ReadOnlySpan<byte> state) =>
        lootChest && read && state[0] == 1 && state[1] <= 1 ? state[1] == 1 : null;

    // The altar's name where the client can read it; a name that cannot be read is no reason to lose the altar.
    private static string? NameOf(EntityId entity)
    {
        if (entity.IsNone) return null;
        try
        {
            return ClientItems.ContainerName(entity);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static bool Read(delegate* unmanaged[Cdecl]<NativePlace*, uint, uint*, int> call, out NativePlace[] places)
    {
        places = [];
        if (call == null || Client.LocalPlayer.IsNone) return false;
        uint count = 0;
        var probe = new NativePlace { Size = (uint)sizeof(NativePlace) };
        var rc = call(&probe, 1, &count);
        if (rc == WrongThread) throw new InvalidOperationException(
            "ClientPlaces must be read on the game's main thread (Client.Tick or Client.Post)");
        if (rc != Ok && rc != BufferTooSmall) return false;
        if (count == 0) return true;
        if (count > MaxPlaces) return false;
        var native = new NativePlace[count];
        native[0].Size = (uint)sizeof(NativePlace);
        fixed (NativePlace* first = native)
            if (call(first, count, &count) != Ok || count > native.Length) return false;
        places = count == native.Length ? native : native[..(int)count];
        return true;
    }
}
