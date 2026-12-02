// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Player actions that Kiln can hold independently when their game gates are qualified.</summary>
[Flags]
public enum PlayerActions : uint
{
    /// <summary>No actions.</summary>
    None = 0,

    /// <summary>Stick movement, jump and movement speed inputs.</summary>
    Movement = 1,

    /// <summary>Glider deployment. An already deployed glider follows ordinary game rules.</summary>
    Glider = 2,

    /// <summary>The player's dodge input.</summary>
    Dodge = 4,

    /// <summary>The player's building actions.</summary>
    Building = 8,
}

/// <summary>The action gates available to a player and the actions held by any mod.</summary>
/// <param name="Available">The requested actions with a qualified hold gate for this connection.</param>
/// <param name="Held">The aggregate of actions currently held for this connection by any mod.</param>
/// <param name="Reason">Why a requested gate is unavailable, or an empty string when every requested gate is available.</param>
public readonly record struct PlayerActionHoldAvailability(PlayerActions Available, PlayerActions Held, string Reason);

/// <summary>A hold owned by the mod that acquired it. It ends when released, when the player leaves or when the mod unloads.</summary>
public sealed class PlayerActionHold : IDisposable
{
    private readonly ulong _owner;
    private long _handle;

    internal PlayerActionHold(ulong owner, ulong handle)
    {
        _owner = owner;
        _handle = unchecked((long)handle);
    }

    /// <summary>Whether this live hold is installed on the local game or confirmed by its current joined client.</summary>
    /// <remarks>Check in server Pre or Post. A newly acquired remote hold can take time to install.</remarks>
    [ServerOnly]
    [TickThreadOnly]
    public bool IsInstalled
    {
        get
        {
            var handle = unchecked((ulong)Interlocked.Read(ref _handle));
            return handle != 0 && PlayerActionHoldsNative.IsInstalled(_owner, handle);
        }
    }

    /// <summary>Releases this hold once. Other mods' holds stay in effect.</summary>
    [AnyThread]
    public unsafe void Dispose()
    {
        var handle = unchecked((ulong)Interlocked.Exchange(ref _handle, 0));
        if (handle == 0) return;
        var table = PlayerActionHoldsNative.Table;
        if (table != null) table->Release(_owner, handle);
    }
}

public sealed partial record Player
{
    /// <summary>Checks the requested actions for this connection in server Pre or Post.</summary>
    /// <param name="actions">One or more actions.</param>
    /// <returns>The supported subset, the aggregate of active holds, and the reason if a requested gate is unavailable.</returns>
    [ServerOnly]
    [TickThreadOnly]
    public PlayerActionHoldAvailability GetActionHoldAvailability(PlayerActions actions)
    {
        PlayerActionHoldsNative.CheckActions(actions);
        return PlayerActionHoldsNative.Status(this, actions);
    }

    /// <summary>Holds all requested actions before the game consumes them. The player's raw input remains readable.
    /// Call from this mod's server Pre or Post. Dispose the handle to release this mod's hold.</summary>
    /// <exception cref="KilnUnavailableException">Any requested gate is unavailable for this player.</exception>
    /// <exception cref="InvalidOperationException">Called outside a mod's server tick, or this player has left.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public PlayerActionHold HoldActions(PlayerActions actions)
    {
        PlayerActionHoldsNative.CheckActions(actions);
        var owner = ModContext.CurrentMod?.Owner ?? throw new InvalidOperationException("Action holds require a running mod.");
        return PlayerActionHoldsNative.Acquire(this, actions, owner);
    }
}

internal static unsafe class PlayerActionHoldsNative
{
    internal const string Service = "kiln.player_action_holds";
    private const PlayerActions All = PlayerActions.Movement | PlayerActions.Glider | PlayerActions.Dodge | PlayerActions.Building;
    private const int Ok = 0, NotFound = 2, Unavailable = 3, WrongThread = 4, Full = 5, Revoked = 6;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size;
        public PlayerActions Available, Held;
        public uint Reserved;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, ulong, PlayerActions, NativeStatus*, int> Status;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, PlayerActions, ulong*, int> Acquire;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Release;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct InstalledTable
    {
        public NativeTable Base;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint*, int> IsInstalled;
    }

    internal static bool IsInstalled(ulong owner, ulong handle)
    {
        var table = Services.Get<InstalledTable>(Service, 1);
        if (table == null || table->IsInstalled == null) return false;
        uint installed;
        var code = table->IsInstalled(owner, handle, &installed);
        if (code == WrongThread) throw WrongThreadException();
        return code == Ok && installed != 0;
    }

    internal static NativeTable* Table
    {
        get
        {
            var t = Services.Get<NativeTable>(Service, 1);
            return t != null && t->Status != null && t->Acquire != null && t->Release != null ? t : null;
        }
    }

    internal static void CheckActions(PlayerActions actions)
    {
        if (actions == PlayerActions.None || (actions & ~All) != 0)
            throw new ArgumentOutOfRangeException(nameof(actions), actions, "Choose one or more named player actions.");
    }

    internal static PlayerActionHoldAvailability Status(Player player, PlayerActions actions)
    {
        var table = Table;
        if (table == null) return new(0, 0, "The player action hold service is unavailable.");
        var status = new NativeStatus { Size = (uint)sizeof(NativeStatus) };
        var rc = table->Status(player.Entity.Value, PlayerIdentity.StampOf(player), actions, &status);
        return rc switch
        {
            Ok => new(status.Available, status.Held, Marshal.PtrToStringUTF8((nint)status.Reason) ?? ""),
            NotFound => new(0, 0, "That player session has ended."),
            WrongThread => throw WrongThreadException(),
            _ => new(0, 0, $"The game could not check action hold availability ({rc})."),
        };
    }

    internal static PlayerActionHold Acquire(Player player, PlayerActions actions, ulong owner)
    {
        var table = Table;
        if (table == null) throw ServiceCaps.Unavailable(Service, "The player action hold service is unavailable.");
        ulong handle = 0;
        var rc = table->Acquire(owner, player.Entity.Value, PlayerIdentity.StampOf(player), actions, &handle);
        return rc switch
        {
            Ok when handle != 0 => new(owner, handle),
            NotFound => throw new InvalidOperationException("That player session has ended."),
            Unavailable => throw ServiceCaps.Unavailable(Service, Status(player, actions).Reason),
            WrongThread => throw WrongThreadException(),
            Full => throw new InvalidOperationException("The server has reached the active player action hold limit."),
            Revoked => throw new InvalidOperationException("The mod that requested the hold has unloaded."),
            _ => throw new InvalidOperationException($"Could not acquire the player action hold ({rc})."),
        };
    }

    private static InvalidOperationException WrongThreadException() =>
        new("Player action holds must be checked and acquired in server Pre or Post.");
}
