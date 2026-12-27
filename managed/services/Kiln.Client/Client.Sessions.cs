// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

/// <summary>How to open an existing world from the main menu. Since 1.0.</summary>
public enum WorldMode
{
    /// <summary>Play on this machine alone.</summary>
    Offline = 0,
    /// <summary>Host a multiplayer game.</summary>
    Hosted = 2,
}

/// <summary>Who can join a world, as set on the player's Session Mode screen. Since 1.0.</summary>
public enum WorldAccess
{
    /// <summary>No one can join. To play alone use <see cref="WorldMode.Offline"/>.</summary>
    Offline = 0,
    /// <summary>Only invited players. The game still supports this choice but its menu no longer shows it.</summary>
    InviteOnly = 1,
    /// <summary>The player's friends can join.</summary>
    Friends = 2,
    /// <summary>Anyone can join, subject to the world's own rules.</summary>
    Public = 3,
}

/// <summary>A menu request's immediate answer, or its latest outcome in <see cref="Client.Sessions.Result"/>.</summary>
public enum MenuResult
{
    /// <summary>The client cannot take menu requests on this build.</summary>
    Unavailable,
    /// <summary>This mod has no previous request.</summary>
    Idle,
    /// <summary>Accepted. Poll Result to see what happened.</summary>
    Pending,
    /// <summary>The game entered the world.</summary>
    Started,
    /// <summary>Your request was withdrawn.</summary>
    Cancelled,
    /// <summary>Another start or join is underway.</summary>
    Busy,
    /// <summary>The player is already in a world.</summary>
    InWorld,
    /// <summary>The menu is absent or could not load the requested saves.</summary>
    NotReady,
    /// <summary>The endpoint, password length, slots or mode were invalid.</summary>
    Invalid,
    /// <summary>The game did not confirm the requested selection.</summary>
    SelectionChanged,
    /// <summary>The game opened its error window. Read Client.Sessions.GameError.</summary>
    GameError,
    /// <summary>You have no request left to cancel.</summary>
    TooLate,
    /// <summary>The calling mod has ended.</summary>
    ModUnloaded,
    /// <summary>Join must run inside a menu callback.</summary>
    WrongThread,
    /// <summary>The game could not save the requested access. If Offline, choose Friends or Public in Session Mode first.</summary>
    AccessUnavailable,
}

/// <summary>A world or character in the game's save list. Since 1.0.</summary>
public sealed class MenuSave
{
    internal MenuSave(ushort slot, string name) => (Slot, DisplayName) = (slot, name.Length == 0 ? $"Slot {slot & 255}" : name);
    /// <summary>Pass this identifier to StartWorld. It includes the storage location.</summary>
    public ushort Slot { get; }
    /// <summary>True for a cloud save.</summary>
    public bool Cloud => Slot > 255;
    /// <summary>The name in the save list, or a slot number if unnamed.</summary>
    public string DisplayName { get; }
}

public static unsafe partial class Client
{
    /// <summary>The game client's main menu. Since 1.0. Available without a server mod.</summary>
    [ClientOnly]
    public static class Sessions
    {
        // kiln_ui_sessions.h. The password must never enter an interned string pool.
        [StructLayout(LayoutKind.Sequential)]
        internal readonly struct Text(byte* data, nuint length)
        {
            internal readonly byte* Data = data;
            internal readonly nuint Length = length;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Slot
        {
            internal ushort Id, Length;
            internal fixed byte Name[256];
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct State
        {
            internal uint Size;
            internal byte Ready, Busy, Result, Error;
            internal ushort World, Character;
            internal byte Mode, Worlds, Characters, Reserved;
            internal fixed byte Server[64];
            internal Slot* Slots;
            internal byte Access, LastAccess;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Table
        {
            internal ServiceHeader Header;
            internal delegate* unmanaged[Cdecl]<ulong, void*, int> Read;
            internal delegate* unmanaged[Cdecl]<ulong, Text, Text, uint> Join;
            internal delegate* unmanaged[Cdecl]<ulong, ushort, ushort, byte, uint> Start;
            internal delegate* unmanaged[Cdecl]<ulong, uint> Cancel;
            internal delegate* unmanaged[Cdecl]<ulong, void*, ulong*, int> Add;
            internal delegate* unmanaged[Cdecl]<ulong, ulong, int> Remove;
            internal delegate* unmanaged[Cdecl]<ulong, ushort, ushort, byte, byte, uint> StartWithAccess;
        }

        private static Table* _api;
        internal static Table* Api
        {
            get
            {
                // The original v1 table ends at Remove. Check the appended action separately.
                var t = _api != null ? _api : (_api = (Table*)Services.Get<ServiceHeader>("kiln.ui.sessions", 1));
                return t != null && t->Header.Size >= sizeof(Table) - sizeof(nint) ? t : null;
            }
        }

        private static State Read(Slot* slots = null)
        {
            if (!ModContext.TryCaller("Client.Sessions", null, out var owner) || owner == null)
                return new State { Result = (byte)MenuResult.ModUnloaded };
            var t = Api;
            var s = new State { Size = (uint)sizeof(State), Slots = slots };
            if (t != null && t->Header.Size < sizeof(Table)) s.Size = (uint)sizeof(State) - sizeof(ulong);
            if (t == null || t->Read == null || t->Read(owner.Owner, &s) != 0) return default;
            s.Slots = null;
            return s;
        }

        /// <summary>The main menu or Play Selection is drawn and able to take a request. The first read starts observation.</summary>
        [AnyThread] public static bool Ready => Read().Ready != 0;
        /// <summary>A start or join is underway, including one the player requested.</summary>
        [AnyThread] public static bool Busy => Read().Busy != 0;
        /// <summary>The outcome of your latest accepted request. Poll after Pending.</summary>
        [AnyThread] public static MenuResult Result => (MenuResult)Read().Result;
        /// <summary>The game's own error window kind for GameError. The game displays the translated reason.</summary>
        [AnyThread] public static byte? GameError
        {
            get
            {
                var s = Read();
                return s.Result == (byte)MenuResult.GameError ? s.Error : null;
            }
        }
        /// <summary>Last successful server observed, as an endpoint for Join. Can contain a private address.</summary>
        [AnyThread] public static string? LastServer
        {
            get
            {
                var s = Read();
                var bytes = new ReadOnlySpan<byte>(s.Server, 64);
                var n = bytes.IndexOf((byte)0);
                return n > 0 ? Encoding.UTF8.GetString(bytes[..n]) : null;
            }
        }
        /// <summary>Slot of the last own world observed, or null. Check against the current list before use.</summary>
        [AnyThread] public static ushort? LastWorld => Read().World is > 0 and var slot ? slot : null;
        /// <summary>Character slot used for LastWorld.</summary>
        [AnyThread] public static ushort? LastCharacter => Read().Character is > 0 and var slot ? slot : null;
        /// <summary>How LastWorld was opened.</summary>
        [AnyThread] public static WorldMode? LastMode
        {
            get
            {
                var s = Read();
                return s.World == 0 ? null : (WorldMode)s.Mode;
            }
        }
        /// <summary>The player's Session Mode at the last menu read, including Offline. Null until known.</summary>
        [AnyThread] public static WorldAccess? Access
        {
            get
            {
                var s = Read();
                return s.Size >= sizeof(State) && s.Access <= (byte)WorldAccess.Public ? (WorldAccess)s.Access : null;
            }
        }
        /// <summary>Access used for the last successful hosted start. Null for older history or if unknown.</summary>
        [AnyThread] public static WorldAccess? LastAccess
        {
            get
            {
                var s = Read();
                return s.Size >= sizeof(State) && s.LastAccess is >= 1 and <= 3 ? (WorldAccess)s.LastAccess : null;
            }
        }
        /// <summary>Existing local and cloud worlds. Empty while the menu loads them.</summary>
        [AnyThread] public static IReadOnlyList<MenuSave> Worlds => List(false);
        /// <summary>Existing local and cloud characters. Empty while the menu loads them.</summary>
        [AnyThread] public static IReadOnlyList<MenuSave> Characters => List(true);

        private static MenuSave[] List(bool characters)
        {
            Slot* slots = stackalloc Slot[52];
            var s = Read(slots);
            if (s.Worlds > 20 || s.Characters > 32) return [];
            var saves = new MenuSave[characters ? s.Characters : s.Worlds];
            for (var i = 0; i < saves.Length; i++)
            {
                var p = slots + (characters ? s.Worlds : 0) + i;
                if (p->Length > 256) return [];
                saves[i] = new MenuSave(p->Id, Encoding.UTF8.GetString(p->Name, p->Length));
            }
            return saves;
        }

        /// <summary>Join from a menu callback. Supply an IPv4 address with port or LastServer. Kiln keeps no password.
        /// Returns InWorld while playing, WrongThread outside the menu callback, or Pending when submitted.</summary>
        [ClientMainThread]
        public static MenuResult Join(string address, ReadOnlySpan<char> password = default)
        {
            if (!ModContext.TryCaller("Client.Sessions.Join", null, out var owner) || owner == null) return MenuResult.ModUnloaded;
            var t = Api;
            if (t == null || t->Join == null) return MenuResult.Unavailable;
            if (string.IsNullOrEmpty(address) || address.Length >= 64 || password.Length > 1024 ||
                password.Contains('\0') || Encoding.UTF8.GetByteCount(password) > 1024) return MenuResult.Invalid;
            Span<byte> secret = stackalloc byte[1024];
            try
            {
                var n = Encoding.UTF8.GetBytes(password, secret);
                var target = Encoding.UTF8.GetBytes(address);
                fixed (byte* a = target, p = secret)
                    return (MenuResult)t->Join(owner.Owner, new Text(a, (nuint)target.Length), new Text(p, (nuint)n));
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }

        /// <summary>Start an existing world with a character from the lists. Pending means selection has started.
        /// Hosted play saves the requested access, defaulting to the player's choice or Friends when Offline.
        /// Offline play leaves that choice alone. Never leaves a running game.</summary>
        [AnyThread]
        public static MenuResult StartWorld(ushort world, ushort character, WorldMode mode, WorldAccess? access = null)
        {
            if (!ModContext.TryCaller("Client.Sessions.StartWorld", null, out var owner) || owner == null) return MenuResult.ModUnloaded;
            var t = Api;
            if (t == null) return MenuResult.Unavailable;
            if (mode is not (WorldMode.Offline or WorldMode.Hosted) ||
                access is not (null or WorldAccess.Friends or WorldAccess.Public or WorldAccess.InviteOnly)) return MenuResult.Invalid;
            if (t->Header.Size >= sizeof(Table) && t->StartWithAccess != null)
                return (MenuResult)t->StartWithAccess(owner.Owner, world, character, (byte)mode,
                    access is { } choice ? (byte)choice : byte.MaxValue);
            if (t->Start == null) return MenuResult.Unavailable;
            if (mode == WorldMode.Hosted && access != null) return MenuResult.AccessUnavailable;
            return (MenuResult)t->Start(owner.Owner, world, character, (byte)mode);
        }

        /// <summary>Cancel your own pending selection, or retract Join in the same menu callback.
        /// TooLate once the game has taken the request. Never disconnects the player.</summary>
        [AnyThread]
        public static MenuResult Cancel()
        {
            if (!ModContext.TryCaller("Client.Sessions.Cancel", null, out var owner) || owner == null) return MenuResult.ModUnloaded;
            var t = Api;
            return t == null || t->Cancel == null ? MenuResult.Unavailable : (MenuResult)t->Cancel(owner.Owner);
        }
    }
}
