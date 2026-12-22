// SPDX-License-Identifier: MIT
// Kiln.HammerMaterials: a per-player voxel material for the game's own hammer placements (kiln.gameplay.hammer,
// native/core/abi/services/kiln_gameplay_hammer.h, native/services/gameplay/hammer.cpp; docs/kiln/services/gameplay-hammer.md).
// While a player has one, every shape that player's hammer places is made of it. Server-authoritative: the server's
// own voxel edit, replicated like any placement. Since 0.2.0-dev.32.16.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What <see cref="HammerMaterials.Set"/> did. Since 0.2.0-dev.32.16.</summary>
/// <param name="Ok">The player's hammer places in the material from now on.</param>
/// <param name="Reason">Why not; null when <paramref name="Ok"/>.</param>
public sealed record HammerMaterialResult(bool Ok, string? Reason) : IKilnResult
{
    internal static readonly HammerMaterialResult Done = new(true, null);
    internal static HammerMaterialResult No(string reason) => new(false, reason);
}

/// <summary>
/// A voxel material per player for the game's own hammer: while a player has one, every shape that player's hammer
/// places is made of it instead of the material the selected building item gives. Any voxel material the game defines
/// works: a terrain material (stone, dirt, an ore: cell ids 1..127) or a building one (128..255). The game takes the cost
/// as always (the selected item's) and runs every check as always; the shape's cells are the server's own voxel edit,
/// replicated to every client like any placement. Server side (a dedicated server, or the host). Since 0.2.0-dev.32.16.
/// </summary>
/// <remarks>
/// <para>Capability row <c>gameplay.hammer_material</c>: kiln-gameplay, the sigdb feature
/// <c>gameplay.blueprint_material</c> on this build, the hook not failed. The hook goes in at the first
/// <see cref="Set"/> of the game, never before.</para>
/// <para>One material per player: a newer <see cref="Set"/> replaces it, whichever mod set it. A material goes when the
/// player leaves, when the world stops, when the mod that set it unloads, and with <see cref="Clear"/>. Who may use which
/// material is the mod's decision; Kiln checks only that the game defines it (the voxel material catalog,
/// <see cref="Content.TryGetVoxelMaterials"/>).</para>
/// <para>Only the cells change: the game's placement effects (sound, particles) and its own terrain-or-building test of
/// the selected item still see the item's own material.</para>
/// </remarks>
[ServerOnly]
[AnyThread]
public static unsafe class HammerMaterials
{
    /// <summary>The capability row: available where kiln-gameplay found the hammer's material site on this game build
    /// (hooked at the first set), unless the hook failed.</summary>
    public const string Capability = "gameplay.hammer_material";

    private static int _watching;

    /// <summary>Hammer materials can be set here: the row is on and kiln.gameplay.hammer is there. Any thread; never
    /// throws. (A joined client has the row too, from its own code, but no server world: <see cref="Set"/> refuses
    /// there.)</summary>
    [CapabilityGuard(Capability)]
    public static bool Available => HammerNative.T != null && Capabilities.Is(Capability);

    /// <summary>Sets <paramref name="player"/>'s hammer material: every shape that player's hammer places from now on is
    /// made of the voxel material with cell id <paramref name="cellId"/>. Not <see cref="HammerMaterialResult.Ok"/> (with
    /// the reason) when the id is not a material the game defines, the material catalog is not read yet (the first call
    /// starts reading it: try again, or <c>await</c> <see cref="Content.LoadVoxelMaterialsAsync"/> first), the entity is
    /// not a player in game, no server world runs here, or 64 other players have one. Any thread.</summary>
    /// <param name="player">A player in game (<see cref="Players.IsPlayer"/>).</param>
    /// <param name="cellId">A voxel material's cell id (<see cref="VoxelMaterial.CellId"/>: 1..127 terrain, 128..255
    /// building).</param>
    /// <exception cref="ArgumentException"><paramref name="player"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off here (kiln-gameplay is not loaded, this
    /// game build lacks the site, or the hook failed).</exception>
    [RequiresCapability(Capability)]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static HammerMaterialResult Set(EntityId player, int cellId)
    {
        const string api = "HammerMaterials.Set";
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod))
            return HammerMaterialResult.No("the mod has unloaded");
        if (player.IsNone) throw new ArgumentException("a player entity is required", nameof(player));
        var t = HammerNative.T;
        if (t == null) throw ServiceCaps.Unavailable(Capability, "kiln.gameplay.hammer is not here (a kiln-gameplay before 0.2.0-dev.32.16)");
        if (!Capabilities.Is(Capability)) throw ServiceCaps.Unavailable(Capability);
        if (cellId is < 1 or > 255) return HammerMaterialResult.No($"{cellId} is no voxel material cell id (1..255)");
        if (Defined(cellId) is { } undefined) return HammerMaterialResult.No(undefined);
        if (Players.Available && !Players.IsPlayer(player)) return HammerMaterialResult.No($"entity {player.Value} is not a player in game");
        // the unloading instance's own call: kiln.gameplay refuses its owner, as 33.23 answered
        if (mod is not null && ModContext.LateCall(api, mod)) return HammerMaterialResult.No("the mod is unloading");
        WatchPlayers();
        var rc = t->Set(mod?.Owner ?? 0, player.Value, (uint)cellId);
        return rc switch
        {
            HammerNative.Ok => HammerMaterialResult.Done,
            HammerNative.NoWorld => HammerMaterialResult.No("no server world runs here (a joined client, or no world is loaded)"),
            HammerNative.BufferTooSmall => HammerMaterialResult.No("64 other players have a hammer material"),
            HammerNative.Revoked => HammerMaterialResult.No("the mod is unloading"),
            HammerNative.Unavailable => HammerMaterialResult.No($"the hammer's material cannot be hooked now ({Capabilities.Why(Capability)}); try again later"),
            _ => HammerMaterialResult.No($"kiln.gameplay.hammer's set answered {rc}"),
        };
    }

    /// <summary>Takes away <paramref name="player"/>'s hammer material if the calling mod set it: the selected item's
    /// material is used again. False when the calling mod set none for that player (another mod's stays). Any thread.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Clear(EntityId player)
    {
        const string api = "HammerMaterials.Clear";
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod)) return false;
        var t = HammerNative.T;
        if (t == null || player.IsNone || mod is not null && ModContext.LateCall(api, mod)) return false;
        return t->Clear(mod?.Owner ?? 0, player.Value) == HammerNative.Ok;
    }

    /// <summary>The cell id of <paramref name="player"/>'s hammer material (set by any mod), or null when none. Its name:
    /// <see cref="Content.TryGetVoxelMaterials"/>' <see cref="VoxelMaterialCatalog.Get"/>(id).DisplayName. Any thread.</summary>
    public static int? MaterialOf(EntityId player)
    {
        var t = HammerNative.T;
        if (t == null || player.IsNone) return null;
        uint m = 0;
        return t->Get(player.Value, &m, null) == HammerNative.Ok ? (int)m : null;
    }


    /// <summary>Why a cell id is no material the game defines; null when it is one (the game's voxel material catalog; a
    /// test's own).</summary>
    internal static Func<int, string?> Defined = DefinedByGame;

    private static string? DefinedByGame(int cellId)
    {
        if (Content.TryGetVoxelMaterials() is not { } catalog)
            return "the game's voxel materials are still being read: try again, or await Content.LoadVoxelMaterialsAsync first";
        if (!catalog.Available) return $"the game's voxel materials cannot be read here ({catalog.Reason})";
        return catalog.Get(cellId) is null ? $"the game defines no voxel material {cellId}" : null;
    }

    internal static void ResetForTests(Func<int, string?>? defined)
    {
        Defined = defined ?? DefinedByGame;
        Interlocked.Exchange(ref _watching, 0);
    }

    // A player who leaves loses the material (their entity id could be another player's later): once, Kiln's own handler.
    private static void WatchPlayers()
    {
        if (!Players.Available || Interlocked.Exchange(ref _watching, 1) != 0) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            Events.On<PlayerLeftEvent>(e => Forget(e.Player.Entity));
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    internal static void Forget(EntityId player)
    {
        var t = HammerNative.T;
        if (t == null || player.IsNone) return;
        ulong owner = 0;
        if (t->Get(player.Value, null, &owner) == HammerNative.Ok) t->Clear(owner, player.Value);
    }
}

/// <summary>kiln.gameplay.hammer v1 (native/core/abi/services/kiln_gameplay_hammer.h). Byte-exact with the header:
/// Kiln.Api.Tests' HammerMaterialsTests check every size and offset.</summary>
internal static unsafe class HammerNative
{
    public const string Name = "kiln.gameplay.hammer";
    public const uint Version = 1;
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, BufferTooSmall = 5, Revoked = 6;  // KilnResult
    public const int NoWorld = 200;  // KILN_GAMEPLAY_HAMMER_ERR_NO_WORLD
    public const uint MaxPlayers = 64;  // KILN_GAMEPLAY_HAMMER_MAX_PLAYERS

    /// <summary>KilnGameplayHammerStatus (24 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, Players, Installed, Reserved;
        public ulong Applied;
    }

    /// <summary>KilnGameplayHammerApi (40 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> Set;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> Clear;
        public delegate* unmanaged[Cdecl]<uint, uint*, ulong*, int> Get;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    // The table found under a backend (a test swaps backends; a game has one): asked once per backend while it is there.
    private sealed record Found(IKilnBackend Backend, nint Address);
    private static volatile Found? _found;

    /// <summary>The table (header.size of at least 40), or null.</summary>
    public static Table* T
    {
        get
        {
            var backend = Backend.Current;
            if (_found is { } found && ReferenceEquals(found.Backend, backend)) return (Table*)found.Address;
            var t = Services.Get<Table>(Name, Version);
            if (t != null) _found = new Found(backend, (nint)t);
            return t;
        }
    }
}
