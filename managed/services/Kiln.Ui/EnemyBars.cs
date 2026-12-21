// SPDX-License-Identifier: MIT
// Ui.EnemyBars (Kiln.Ui, client only): hide Enshrouded's overhead hostile health bars and level badges globally or per
// entity without touching the player's saved HUD settings, and read live canvas/screen anchor coordinates per enemy.
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Category recorded by the game client on a cached overhead entity health widget.
/// Values match Enshrouded's <c>CachedHealthWidget</c> kind byte.</summary>
public enum EnemyBarKind
{
    /// <summary>Friendly player or ally overhead widget (controlled by the game's friendly bar setting).</summary>
    Friendly = 0,

    /// <summary>Hostile enemy overhead bar and level badge.</summary>
    Hostile = 1,

    /// <summary>Boss encounter entity (the top-of-screen boss health banner is drawn separately by the HUD).</summary>
    Boss = 2,

    /// <summary>Neutral creature overhead bar (grouped with hostile bars by the game's HUD setting).</summary>
    Neutral = 3,

    /// <summary>Pacified creature overhead widget (grouped with friendly bars by the game's HUD setting).</summary>
    Pacified = 4,

    /// <summary>Tamed animal overhead widget (grouped with friendly bars by the game's HUD setting).</summary>
    Tamed = 6,

    /// <summary>Wildlife creature overhead bar (grouped with hostile bars by the game's HUD setting).</summary>
    Wildlife = 7,
}

/// <summary>Read-only double-buffered snapshot of one enemy's overhead widget during the most recent UI frame,
/// captured before any mod hide override skips drawing so mods can align replacement bars and badges.</summary>
public sealed class EnemyBarSnapshot
{
    internal EnemyBarSnapshot() { }

    /// <summary>Client entity id of the enemy (or explicitly hidden entity).</summary>
    public EntityId Entity { get; internal init; }

    /// <summary>Widget category reported by Enshrouded.</summary>
    public EnemyBarKind Kind { get; internal init; }

    /// <summary>Current health rendered on the widget.</summary>
    public int Health { get; internal init; }

    /// <summary>Maximum health rendered on the widget.</summary>
    public int MaxHealth { get; internal init; }

    /// <summary>Entity level shown on the level badge (<c>0</c> if none).</summary>
    public int Level { get; internal init; }

    /// <summary>Pixel position on the screen window, converted using the active UI frame viewport and PPU scale.</summary>
    public Vector2 ScreenPosition { get; internal init; }

    /// <summary>Anchor position in the game's UI canvas coordinate space.</summary>
    public Vector2 CanvasPosition { get; internal init; }

    /// <summary>Computed widget opacity in <c>0..1</c> before mod suppression.</summary>
    public float Alpha { get; internal init; }

    /// <summary>Combined scale multiplier (game HUD scale times per-widget scale).</summary>
    public float Scale { get; internal init; }

    /// <summary>True when a Kiln mod hid this widget (globally via <see cref="Ui.EnemyBars.Hidden"/> or via
    /// <see cref="Ui.EnemyBars.Hide"/>).</summary>
    public bool IsHiddenByMod { get; internal init; }

    /// <summary>True when the player's own game HUD setting hid this bar.</summary>
    public bool IsHiddenByGame { get; internal init; }

    /// <summary>True when neither the game nor any mod suppressed drawing this frame.</summary>
    public bool IsVisible { get; internal init; }

    /// <summary>True when the widget belongs to the hostile health-bar group
    /// (<see cref="EnemyBarKind.Hostile"/>, <see cref="EnemyBarKind.Neutral"/>, or <see cref="EnemyBarKind.Wildlife"/>).</summary>
    public bool IsHostile { get; internal init; }

    /// <summary>True when Enshrouded clamped this anchor to the viewport edge.</summary>
    public bool IsClamped { get; internal init; }

    /// <summary>Readable summary for tools and logs. Never null.</summary>
    public string DisplayName => string.Create(CultureInfo.InvariantCulture, $"#{Entity.Value} ({Health}/{MaxHealth}, Lv {Level})");

    internal static EnemyBarSnapshot FromNative(in EnemyBarsNative.NativeSnapshot s)
    {
        uint flags = s.SnapshotFlags;
        return new EnemyBarSnapshot
        {
            Entity = new EntityId(s.Entity),
            Kind = (EnemyBarKind)s.Kind,
            Health = s.Health,
            MaxHealth = s.MaxHealth,
            Level = (int)Math.Min(s.Level, (uint)int.MaxValue),
            ScreenPosition = new Vector2(s.ScreenX, s.ScreenY),
            CanvasPosition = new Vector2(s.CanvasX, s.CanvasY),
            Alpha = s.Alpha,
            Scale = s.Scale,
            IsHiddenByMod = (flags & EnemyBarsNative.SnapHiddenByMod) != 0,
            IsHiddenByGame = (flags & EnemyBarsNative.SnapHiddenByGame) != 0,
            IsVisible = (flags & EnemyBarsNative.SnapVisible) != 0,
            IsHostile = (flags & EnemyBarsNative.SnapHostile) != 0,
            IsClamped = (flags & EnemyBarsNative.SnapClamped) != 0,
        };
    }
}

public static partial class Ui
{
    /// <summary>Suppress Enshrouded's overhead hostile health bars and level badges globally or per enemy, and read
    /// each enemy's live projected screen/canvas anchor coordinates (even while hidden by a mod). Client only; capability
    /// <c>ui.enemy_bars</c>. Since 0.2.0-dev.32.34.</summary>
    /// <remarks>The top-of-screen boss banner (<c>bossRoot</c>, <c>hideBossHealthBar</c>) and
    /// <see cref="EnemyBarKind.Boss"/> widgets are separate from <c>ui/EnemyBarGate</c> and are not hidden by
    /// <see cref="Hidden"/> or <see cref="Hide"/>.</remarks>
    [ClientOnly]
    public static class EnemyBars
    {
        /// <summary>The capability row: <c>ui.enemy_bars</c>.</summary>
        public const string Capability = "ui.enemy_bars";

        /// <summary>True when running on a game client whose overhead health-widget hooks resolved cleanly
        /// (<see cref="Capability"/>). Any thread.</summary>
        [ClientOnly, AnyThread, CapabilityGuard(Capability)]
        public static bool Available => EnemyBarsRuntime.Available(out _);

        /// <summary>Plain-word reason why <see cref="Available"/> is false; empty when available. Any thread.</summary>
        [ClientOnly, AnyThread]
        public static string UnavailableReason => EnemyBarsRuntime.Available(out var why) ? "" : why;

        /// <summary>Globally hides the game's overhead hostile health bars and level badges for your mod (without touching
        /// the player's saved game HUD setting). Tracked per mod: bars remain hidden while any loaded mod sets this to
        /// <c>true</c>, and revert automatically when that mod sets it back to <c>false</c> or unloads. Live anchor
        /// tracking via <see cref="Live"/>, <see cref="CopyLive"/>, and <see cref="TryGetAnchor"/> keeps running while
        /// hidden. A late set (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) changes nothing
        /// (since 1.0). Any thread.</summary>
        /// <exception cref="KilnUnavailableException">Thrown when setting <c>true</c> while <see cref="Available"/> is false.</exception>
        [ClientOnly, AnyThread]
        public static bool Hidden
        {
            get => EnemyBarsRuntime.GetHidden();
            set
            {
                if (UiModCalls.TryCaller("Ui.EnemyBars.Hidden", out var mod)) EnemyBarsRuntime.SetHidden(mod, value);
            }
        }

        /// <summary>Hides the game's overhead bar and level badge for <paramref name="entity"/> across gated overhead widget
        /// kinds (<see cref="EnemyBarKind.Hostile"/>, <see cref="EnemyBarKind.Neutral"/>, <see cref="EnemyBarKind.Wildlife"/>,
        /// <see cref="EnemyBarKind.Friendly"/>, <see cref="EnemyBarKind.Pacified"/>, <see cref="EnemyBarKind.Tamed"/>) on
        /// behalf of your mod without changing the player's saved settings. Refcounted across mods and cleared automatically
        /// on mod unload or world unload/disconnect; <see cref="EnemyBarKind.Boss"/> widgets bypass the overhead gate and are
        /// unaffected. Live anchor tracking still captures gated <paramref name="entity"/> bars while hidden. A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) hides nothing (since 1.0). Any
        /// thread.</summary>
        /// <param name="entity">Target entity id; must not be <see cref="EntityId.None"/>.</param>
        /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>.</exception>
        /// <exception cref="KilnUnavailableException"><see cref="Available"/> is false.</exception>
        [ClientOnly, AnyThread, RequiresCapability(Capability)]
        public static void Hide(EntityId entity)
        {
            if (UiModCalls.TryCaller("Ui.EnemyBars.Hide", out var mod)) EnemyBarsRuntime.Hide(mod, entity);
        }

        /// <summary>Releases your mod's per-entity hide hold on <paramref name="entity"/> (other mods' holds and global
        /// <see cref="Hidden"/> stays in effect). A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
        /// releases nothing (since 1.0). Any thread.</summary>
        /// <param name="entity">Target entity id; must not be <see cref="EntityId.None"/>.</param>
        /// <exception cref="ArgumentException"><paramref name="entity"/> is <see cref="EntityId.None"/>.</exception>
        [ClientOnly, AnyThread]
        public static void Show(EntityId entity)
        {
            if (UiModCalls.TryCaller("Ui.EnemyBars.Show", out var mod)) EnemyBarsRuntime.Show(mod, entity);
        }

        /// <summary>Releases every per-entity hide hold registered by your mod (does not change <see cref="Hidden"/>).
        /// A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) releases nothing (since
        /// 1.0). Any thread.</summary>
        [ClientOnly, AnyThread]
        public static void ClearHidden()
        {
            if (UiModCalls.TryCaller("Ui.EnemyBars.ClearHidden", out var mod)) EnemyBarsRuntime.ClearHidden(mod);
        }

        /// <summary>True when <paramref name="entity"/> currently has an active per-entity hide hold from any mod. Any thread.</summary>
        [ClientOnly, AnyThread]
        public static bool IsHidden(EntityId entity) => EnemyBarsRuntime.IsEntityHidden(entity);

        /// <summary>All enemy bar snapshots published during the most recent UI frame (convenience allocation; prefer
        /// <see cref="CopyLive"/> inside tight per-frame draw loops). Captured even while hidden by a mod. Any thread.</summary>
        [ClientOnly, AnyThread]
        public static IReadOnlyList<EnemyBarSnapshot> Live => EnemyBarsRuntime.GetLive();

        /// <summary>Copies the most recent frame's enemy bar snapshots into <paramref name="destination"/> (cleared first)
        /// and returns the native UI frame counter. Any thread.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/> is null.</exception>
        [ClientOnly, AnyThread]
        public static ulong CopyLive(List<EnemyBarSnapshot> destination)
        {
            ArgumentNullException.ThrowIfNull(destination);
            return EnemyBarsRuntime.CopyLive(destination);
        }

        /// <summary>Looks up the latest projected screen/canvas anchor and status snapshot for <paramref name="entity"/>
        /// without allocating a list. Works even when the game's bar is hidden by a mod. Any thread.</summary>
        [ClientOnly, AnyThread]
        public static bool TryGetAnchor(EntityId entity, [NotNullWhen(true)] out EnemyBarSnapshot? snapshot) =>
            EnemyBarsRuntime.TryGetAnchor(entity, out snapshot);
    }
}

internal static unsafe class EnemyBarsNative
{
    internal const string Service = "kiln.ui.enemybars";
    internal const uint Version = 1;
    internal const int ReasonMax = 160;
    internal const int LiveMax = 64;
    internal const string NoService = "kiln-core has no kiln.ui.enemybars (older than 0.2.0-dev.32.34)";

    internal const uint SnapHiddenByMod = 1u << 0;
    internal const uint SnapHiddenByGame = 1u << 1;
    internal const uint SnapVisible = 1u << 2;
    internal const uint SnapHostile = 1u << 3;
    internal const uint SnapClamped = 1u << 4;

    // KilnResult (native/core/abi/kiln_api.h): the codes kiln.ui.enemybars returns.
    internal const int Ok = 0;
    internal const int InvalidArgument = 1;  // KILN_ERR_INVALID_ARGUMENT
    internal const int NotFound = 2;         // KILN_ERR_NOT_FOUND
    internal const int Unavailable = 3;      // KILN_ERR_UNAVAILABLE
    internal const int Revoked = 6;          // KILN_ERR_REVOKED

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSnapshot
    {
        public uint Size;
        public uint SnapshotFlags;
        public uint Entity;
        public uint Kind;
        public int Health;
        public int MaxHealth;
        public uint Level;
        public uint Reserved0;
        public float ScreenX;
        public float ScreenY;
        public float CanvasX;
        public float CanvasY;
        public float Alpha;
        public float Scale;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size;
        public uint Ready;
        public uint Hidden;
        public uint HiddenEntityCount;
        public uint LiveCount;
        public uint Reserved;
        public ulong Frame;
        public fixed byte Reason[ReasonMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStatus*, int> Prepare;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> SetHidden;
        public delegate* unmanaged[Cdecl]<uint*, int> GetHidden;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> HideEntity;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> ShowEntity;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearHidden;
        public delegate* unmanaged[Cdecl]<uint, uint*, int> IsEntityHidden;
        public delegate* unmanaged[Cdecl]<NativeSnapshot*, uint, uint*, ulong*, int> CopyLive;
    }

    internal static Table* T
    {
        get
        {
            var t = Services.Get<Table>(Service, 1);
            return t != null && t->Header.Size >= (uint)sizeof(Table) && t->Prepare != null && t->SetHidden != null &&
                   t->GetHidden != null && t->HideEntity != null && t->ShowEntity != null &&
                   t->ClearHidden != null && t->IsEntityHidden != null && t->CopyLive != null
                ? t
                : null;
        }
    }

    internal static int BindingEpoch => Volatile.Read(ref _bindingEpoch);
    private static int _bindingEpoch;

    internal static void ReportRows()
    {
        Interlocked.Increment(ref _bindingEpoch);
        if (T == null) ServiceCaps.LowerOff(Ui.EnemyBars.Capability, CapabilityReason.ServiceOlder, NoService);
        else ServiceCaps.TakeBackOff(Ui.EnemyBars.Capability);
    }

    internal static uint WriteUtf8(string? text, Span<byte> dest)
    {
        if (string.IsNullOrEmpty(text) || dest.Length == 0) return 0;
        var clean = text.IndexOf('\0') >= 0 ? text.Replace("\0", "") : text;
        var bytes = Encoding.UTF8.GetBytes(clean);
        var fit = Math.Min(bytes.Length, dest.Length - 1);
        if (fit < bytes.Length)
        {
            while (fit > 0 && (bytes[fit] & 0xC0) == 0x80) fit--;
        }
        bytes.AsSpan(0, fit).CopyTo(dest);
        dest[fit] = 0;
        return (uint)fit;
    }

    internal static string ReadReason(NativeStatus* st)
    {
        if (st == null) return "";
        int n = 0;
        while (n < ReasonMax && st->Reason[n] != 0) n++;
        return n == 0 ? "" : Encoding.UTF8.GetString(st->Reason, n);
    }
}

internal static unsafe class EnemyBarsRuntime
{
    private static readonly object PrepareLock = new();
    private static nint _preparedTable;
    private static int _preparedEpoch;
    private static bool _preparedOk;

    internal static bool Available(out string why)
    {
        var t = EnemyBarsNative.T;
        if (t == null)
        {
            why = EnemyBarsNative.NoService;
            return false;
        }
        if (!Capabilities.Is(Ui.EnemyBars.Capability))
        {
            why = Capabilities.Why(Ui.EnemyBars.Capability);
            return false;
        }
        if (EnsurePreparedFast(t))
        {
            why = "";
            return true;
        }
        return EnsurePrepared(t, out why);
    }

    private static bool EnsurePreparedFast(EnemyBarsNative.Table* t)
    {
        var epoch = EnemyBarsNative.BindingEpoch;
        if (Volatile.Read(ref _preparedOk)
            && Volatile.Read(ref _preparedEpoch) == epoch
            && Volatile.Read(ref _preparedTable) == (nint)t)
            return true;
        return EnsurePrepared(t, out _);
    }

    private static bool EnsurePrepared(EnemyBarsNative.Table* t, out string why)
    {
        lock (PrepareLock)
        {
            var epoch = EnemyBarsNative.BindingEpoch;
            var st = new EnemyBarsNative.NativeStatus { Size = (uint)sizeof(EnemyBarsNative.NativeStatus) };
            var rc = t->Prepare(&st);
            if (rc == EnemyBarsNative.Ok && st.Ready != 0)
            {
                Volatile.Write(ref _preparedOk, false);
                Volatile.Write(ref _preparedTable, (nint)t);
                Volatile.Write(ref _preparedEpoch, epoch);
                Volatile.Write(ref _preparedOk, true);
                why = "";
                return true;
            }
            Volatile.Write(ref _preparedOk, false);
            var msg = EnemyBarsNative.ReadReason(&st);
            why = msg.Length > 0 ? msg : Capabilities.Why(Ui.EnemyBars.Capability);
            if (why.Length == 0) why = EnemyBarsNative.NoService;
            ServiceCaps.LowerOff(Ui.EnemyBars.Capability, CapabilityReason.Faulted, why);
            return false;
        }
    }

    internal static bool GetHidden()
    {
        var t = EnemyBarsNative.T;
        if (t == null || !Capabilities.Is(Ui.EnemyBars.Capability) || !EnsurePreparedFast(t)) return false;
        uint h = 0;
        return t->GetHidden(&h) == EnemyBarsNative.Ok && h != 0;
    }

    internal static void SetHidden(ModContext? mod, bool hidden)
    {
        UiModCalls.RequireAlive(mod);
        var t = EnemyBarsNative.T;
        if (t == null)
        {
            if (hidden) throw new KilnUnavailableException(Ui.EnemyBars.Capability, EnemyBarsNative.NoService);
            return;
        }
        if (hidden && !Available(out var why))
            throw new KilnUnavailableException(Ui.EnemyBars.Capability, why);
        if (mod != null)
        {
            UiModCalls.Watch(mod);
            UiModCalls.RequireAlive(mod);
        }
        var rc = t->SetHidden(UiValueBridge.OwnerOf(mod), hidden ? 1u : 0u);
        if (rc == EnemyBarsNative.Ok) return;
        if (rc == EnemyBarsNative.Revoked) throw new InvalidOperationException("mod is unloading");
        if (hidden)
        {
            EnsurePrepared(t, out var detail);
            throw new KilnUnavailableException(Ui.EnemyBars.Capability,
                detail.Length > 0 ? detail : Capabilities.Why(Ui.EnemyBars.Capability));
        }
    }

    internal static void Hide(ModContext? mod, EntityId entity)
    {
        if (entity == EntityId.None) throw new ArgumentException("EntityId must not be None.", nameof(entity));
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why)) throw new KilnUnavailableException(Ui.EnemyBars.Capability, why);
        var t = EnemyBarsNative.T;
        if (t == null) throw new KilnUnavailableException(Ui.EnemyBars.Capability, EnemyBarsNative.NoService);
        if (mod != null)
        {
            UiModCalls.Watch(mod);
            UiModCalls.RequireAlive(mod);
        }
        var rc = t->HideEntity(UiValueBridge.OwnerOf(mod), entity.Value);
        if (rc == EnemyBarsNative.Ok) return;
        if (rc == EnemyBarsNative.Revoked) throw new InvalidOperationException("mod is unloading");
        EnsurePrepared(t, out var detail);
        throw new KilnUnavailableException(Ui.EnemyBars.Capability,
            detail.Length > 0 ? detail : Capabilities.Why(Ui.EnemyBars.Capability));
    }

    internal static void Show(ModContext? mod, EntityId entity)
    {
        if (entity == EntityId.None) throw new ArgumentException("EntityId must not be None.", nameof(entity));
        UiModCalls.RequireAlive(mod);
        var t = EnemyBarsNative.T;
        if (t == null) return;
        var rc = t->ShowEntity(UiValueBridge.OwnerOf(mod), entity.Value);
        if (rc == EnemyBarsNative.Revoked) throw new InvalidOperationException("mod is unloading");
    }

    internal static void ClearHidden(ModContext? mod)
    {
        UiModCalls.RequireAlive(mod);
        var t = EnemyBarsNative.T;
        if (t == null) return;
        var rc = t->ClearHidden(UiValueBridge.OwnerOf(mod));
        if (rc == EnemyBarsNative.Revoked) throw new InvalidOperationException("mod is unloading");
    }

    internal static bool IsEntityHidden(EntityId entity)
    {
        if (entity == EntityId.None) return false;
        var t = EnemyBarsNative.T;
        if (t == null || !Capabilities.Is(Ui.EnemyBars.Capability) || !EnsurePreparedFast(t)) return false;
        uint h = 0;
        return t->IsEntityHidden(entity.Value, &h) == EnemyBarsNative.Ok && h != 0;
    }

    internal static IReadOnlyList<EnemyBarSnapshot> GetLive()
    {
        var list = new List<EnemyBarSnapshot>();
        CopyLive(list);
        return list;
    }

    internal static ulong CopyLive(List<EnemyBarSnapshot> destination)
    {
        destination.Clear();
        var t = EnemyBarsNative.T;
        if (t == null || !Capabilities.Is(Ui.EnemyBars.Capability) || !EnsurePreparedFast(t)) return 0;

        Span<EnemyBarsNative.NativeSnapshot> buf = stackalloc EnemyBarsNative.NativeSnapshot[EnemyBarsNative.LiveMax];
        uint count = 0;
        ulong frame = 0;
        fixed (EnemyBarsNative.NativeSnapshot* p = buf)
        {
            if (t->CopyLive(p, (uint)buf.Length, &count, &frame) != EnemyBarsNative.Ok) return 0;
        }
        int take = (int)Math.Min(count, (uint)buf.Length);
        if (destination.Capacity < take) destination.Capacity = take;
        for (int i = 0; i < take; i++)
            destination.Add(EnemyBarSnapshot.FromNative(buf[i]));
        return frame;
    }

    internal static bool TryGetAnchor(EntityId entity, [NotNullWhen(true)] out EnemyBarSnapshot? snapshot)
    {
        snapshot = null;
        if (entity == EntityId.None) return false;
        var t = EnemyBarsNative.T;
        if (t == null || !Capabilities.Is(Ui.EnemyBars.Capability) || !EnsurePreparedFast(t)) return false;

        Span<EnemyBarsNative.NativeSnapshot> buf = stackalloc EnemyBarsNative.NativeSnapshot[EnemyBarsNative.LiveMax];
        uint count = 0;
        ulong frame = 0;
        fixed (EnemyBarsNative.NativeSnapshot* p = buf)
        {
            if (t->CopyLive(p, (uint)buf.Length, &count, &frame) != EnemyBarsNative.Ok) return false;
        }
        int take = (int)Math.Min(count, (uint)buf.Length);
        uint target = entity.Value;
        for (int i = 0; i < take; i++)
        {
            if (buf[i].Entity == target)
            {
                snapshot = EnemyBarSnapshot.FromNative(buf[i]);
                return true;
            }
        }
        return false;
    }

    internal static void RemoveOwnedBy(ModContext mod)
    {
        var t = EnemyBarsNative.T;
        if (t == null || mod.Owner == 0) return;
        t->SetHidden(mod.Owner, 0u);
        t->ClearHidden(mod.Owner);
    }
}
