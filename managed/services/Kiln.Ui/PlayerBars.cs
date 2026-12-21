// SPDX-License-Identifier: MIT
// Ui.PlayerBars (Kiln.Ui, client only): the local player's own HUD bars (health, mana, stamina, focus): where the game
// laid each one out this frame, whether it drew it, per-bar tick spacing, and the HUD's own focus-full cue (kiln#259).
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>One of the local player's own HUD bars. Since 0.2.0-dev.32.37.</summary>
public enum PlayerBar
{
    /// <summary>The health bar.</summary>
    Health = 0,

    /// <summary>The mana bar.</summary>
    Mana = 1,

    /// <summary>The stamina bar.</summary>
    Stamina = 2,

    /// <summary>The focus bar (the game's special ability charge; <c>AbilityResource.SpecialAbility</c>).</summary>
    Focus = 3,
}

/// <summary>Where and how the game drew one of the player's bars in the latest UI frame. A value copy: no allocation.
/// Since 0.2.0-dev.32.37.</summary>
public readonly struct PlayerBarAnchor
{
    /// <summary>Which bar.</summary>
    public PlayerBar Bar { get; init; }

    /// <summary>The bar's name for tools and logs ("Health", "Mana", "Stamina", "Focus"). Never null.</summary>
    public string DisplayName => PlayerBarsNative.NameOf(Bar);

    /// <summary>True when the game drew the bar in the latest completed UI frame. False when the HUD leaves it out (a
    /// menu covers the HUD, the HUD hides that bar, no special-ability weapon for <see cref="PlayerBar.Focus"/>).</summary>
    public bool IsVisible { get; init; }

    /// <summary>True when the bar was drawn at least once since the client world started; the rectangle is then the
    /// last one drawn.</summary>
    public bool WasSeen { get; init; }

    /// <summary>The bar's top-left corner in the game's UI canvas units.</summary>
    public Vector2 CanvasPosition { get; init; }

    /// <summary>The bar's width and height in canvas units (at the current resolution, UI scale and HUD layout).</summary>
    public Vector2 CanvasSize { get; init; }

    /// <summary>True when <see cref="ScreenPosition"/> and <see cref="ScreenSize"/> hold window pixels.</summary>
    public bool HasScreenRect { get; init; }

    /// <summary>The bar's top-left corner in window pixels (the frame's viewport origin + canvas x pixels per unit, as
    /// <see cref="EnemyBarSnapshot.ScreenPosition"/>).</summary>
    public Vector2 ScreenPosition { get; init; }

    /// <summary>The bar's width and height in window pixels.</summary>
    public Vector2 ScreenSize { get; init; }

    /// <summary>The bar's value as the HUD drew it.</summary>
    public int Value { get; init; }

    /// <summary>The bar's max as the HUD drew it (the bar's full width).</summary>
    public int Max { get; init; }

    /// <summary>The tick spacing drawn, in the bar's value units; 0 = no ticks (also when a mod's spacing was finer than
    /// max / 512).</summary>
    public float TickSpacing { get; init; }

    /// <summary>The game's own tick spacing for this bar in this frame, in value units (the mana bar: the selected
    /// spell's mana cost; the other bars: 0, none), whatever a mod set.</summary>
    public float GameTickSpacing { get; init; }

    /// <summary>True when a mod's <see cref="Ui.PlayerBars.SetTickSpacing"/> drew this bar's ticks.</summary>
    public bool TickSpacingSet { get; init; }

    /// <summary>The UI frame the rectangle is from (0 = never drawn); compare with <see cref="Ui.PlayerBars.Frame"/>.</summary>
    public ulong Frame { get; init; }

    /// <summary>The shield (absorb) drawn on this bar in that frame, in health points; 0 for none. Only the health bar
    /// draws one (<see cref="Ui.ShieldBars"/>).</summary>
    public int Shield { get; init; }

    internal static PlayerBarAnchor FromNative(in PlayerBarsNative.NativeSnapshot s)
    {
        var f = s.Flags;
        return new PlayerBarAnchor
        {
            Bar = (PlayerBar)Math.Min(s.Bar, 3u),
            IsVisible = (f & PlayerBarsNative.SnapVisible) != 0,
            WasSeen = (f & PlayerBarsNative.SnapSeen) != 0,
            HasScreenRect = (f & PlayerBarsNative.SnapScreen) != 0,
            TickSpacingSet = (f & PlayerBarsNative.SnapTicksSet) != 0,
            CanvasPosition = new Vector2(s.CanvasX, s.CanvasY),
            CanvasSize = new Vector2(s.CanvasW, s.CanvasH),
            ScreenPosition = new Vector2(s.ScreenX, s.ScreenY),
            ScreenSize = new Vector2(s.ScreenW, s.ScreenH),
            Value = s.Value,
            Max = s.Max,
            TickSpacing = s.TickSpacing,
            GameTickSpacing = s.GameTickSpacing,
            Frame = s.Frame,
            Shield = (f & PlayerBarsNative.SnapShield) != 0 ? s.Shield : 0,
        };
    }
}

public static partial class Ui
{
    /// <summary>The local player's own HUD bars: each bar's rectangle as the game laid it out this frame (canvas units and
    /// window pixels), whether the game drew it, its value and max; per-bar tick spacing; the HUD's own focus-full cue.
    /// Client only; capability <c>ui.player_bars</c> (the cue: <c>ui.focus_full_cue</c>). Since 0.2.0-dev.32.37.</summary>
    /// <remarks>Read the anchors in a per-frame overlay to draw exactly over a bar at any resolution, UI scale or HUD
    /// layout. The game's own "focus full" notification (weapon glow and sound) is <c>Abilities.SpecialAbility</c>.</remarks>
    [ClientOnly]
    public static class PlayerBars
    {
        /// <summary>The capability row of the anchors and tick spacing: <c>ui.player_bars</c>.</summary>
        public const string Capability = "ui.player_bars";

        /// <summary>The capability row of <see cref="PlayFocusFullCue"/>: <c>ui.focus_full_cue</c>.</summary>
        public const string CueCapability = "ui.focus_full_cue";

        /// <summary>True on a game client whose bar hooks resolved and installed (<see cref="Capability"/>). Any thread.</summary>
        [ClientOnly, AnyThread, CapabilityGuard(Capability)]
        public static bool Available => PlayerBarsRuntime.Available(out _);

        /// <summary>Plain-word reason why <see cref="Available"/> is false; empty when available. Any thread.</summary>
        [ClientOnly, AnyThread]
        public static string UnavailableReason => PlayerBarsRuntime.Available(out var why) ? "" : why;

        /// <summary>The latest completed UI frame the service saw (0 before the first). Any thread.</summary>
        [ClientOnly, AnyThread]
        public static ulong Frame => PlayerBarsRuntime.Frame();

        /// <summary>Reads one bar's latest anchor without allocating. False when unavailable or the bar was never drawn
        /// since the client world started (<paramref name="anchor"/> then holds the bar and zeros). Any thread.</summary>
        [ClientOnly, AnyThread]
        public static bool TryGet(PlayerBar bar, out PlayerBarAnchor anchor) => PlayerBarsRuntime.TryGet(bar, out anchor);

        /// <summary>Copies the four bars into <paramref name="destination"/>, indexed by <see cref="PlayerBar"/> (as many as
        /// fit), and returns the UI frame they are from; 0 when unavailable. No allocation. Any thread.</summary>
        [ClientOnly, AnyThread]
        public static ulong CopyAll(Span<PlayerBarAnchor> destination) => PlayerBarsRuntime.CopyAll(destination);

        /// <summary>Draws the game's own tick marks across <paramref name="bar"/> at every multiple of
        /// <paramref name="spacing"/> (in the bar's value units; 0 = no ticks, which also hides the mana bar's own). The
        /// game's tick fraction is changed only while the game draws the bar and put back right after: no game state
        /// changes. Kept per mod (the most recent mod's applies) until <see cref="ClearTickSpacing"/> or the mod unloads.
        /// One plain tick per multiple: the widget has no major ticks. A spacing that would put more than 512 ticks on the
        /// bar (below max / 512) draws none (<see cref="PlayerBarAnchor.TickSpacing"/> 0): a finer step would stall the
        /// game's tick loop. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
        /// sets nothing (since 1.0). Any thread.</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bar"/> is not defined, or
        /// <paramref name="spacing"/> is negative, NaN or infinite.</exception>
        /// <exception cref="KilnUnavailableException"><see cref="Available"/> is false.</exception>
        [ClientOnly, AnyThread, RequiresCapability(Capability)]
        public static void SetTickSpacing(PlayerBar bar, float spacing)
        {
            if (UiModCalls.TryCaller("Ui.PlayerBars.SetTickSpacing", out var mod)) PlayerBarsRuntime.SetTickSpacing(mod, bar, spacing);
        }

        /// <summary>Drops your mod's tick spacing for <paramref name="bar"/>: another mod's, or the game's own, applies.
        /// A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) drops nothing, not even
        /// Kiln's own (since 1.0). Any thread.</summary>
        [ClientOnly, AnyThread]
        public static void ClearTickSpacing(PlayerBar bar)
        {
            if (UiModCalls.TryCaller("Ui.PlayerBars.ClearTickSpacing", out var mod)) PlayerBarsRuntime.ClearTickSpacing(mod, bar);
        }

        /// <summary>The tick spacing a mod set for <paramref name="bar"/> (the one that applies), or null when the game's own
        /// applies (<see cref="PlayerBarAnchor.GameTickSpacing"/>). Any thread.</summary>
        [ClientOnly, AnyThread]
        public static float? GetTickSpacing(PlayerBar bar) => PlayerBarsRuntime.GetTickSpacing(bar);

        /// <summary>Plays the HUD's own focus-full cue: queues the HUD event the game posts when focus reaches its max, so
        /// the focus bar plays its own focus-full sound in the next UI frame. Presentation only (no value changes); the
        /// bar's full look follows its value. A cue the HUD does not take within about 120 UI frames (no HUD) is dropped.
        /// A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) plays nothing (since
        /// 1.0). Any thread.</summary>
        /// <exception cref="KilnUnavailableException"><see cref="CueCapability"/> is off.</exception>
        [ClientOnly, AnyThread, RequiresCapability(CueCapability)]
        public static void PlayFocusFullCue()
        {
            if (UiModCalls.TryCaller("Ui.PlayerBars.PlayFocusFullCue", out var mod)) PlayerBarsRuntime.PlayFocusFullCue(mod);
        }
    }
}

internal static unsafe class PlayerBarsNative
{
    internal const string Service = "kiln.ui.playerbars";
    internal const int ReasonMax = 160;
    internal const int Bars = 4;
    internal const string NoService = "kiln-core has no kiln.ui.playerbars (older than 0.2.0-dev.32.37)";

    internal const uint SnapVisible = 1u << 0;
    internal const uint SnapSeen = 1u << 1;
    internal const uint SnapScreen = 1u << 2;
    internal const uint SnapTicksSet = 1u << 3;
    internal const uint SnapShield = 1u << 4;

    internal const uint ShieldOwn = 1u << 0;       // KILN_UI_PLAYERBARS_SHIELD_OWN
    internal const uint ShieldOverhead = 1u << 1;  // KILN_UI_PLAYERBARS_SHIELD_OVERHEAD

    internal const int Ok = 0;
    internal const int Unavailable = 3;  // KILN_ERR_UNAVAILABLE
    internal const int Revoked = 6;      // KILN_ERR_REVOKED

    private static readonly string[] Names = ["Health", "Mana", "Stamina", "Focus"];

    internal static string NameOf(PlayerBar bar) => (uint)bar < (uint)Names.Length ? Names[(int)bar] : "Unknown bar";

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSnapshot
    {
        public uint Size, Bar, Flags;
        public int Value, Max;
        public uint Reserved0;
        public float CanvasX, CanvasY, CanvasW, CanvasH;
        public float ScreenX, ScreenY, ScreenW, ScreenH;
        public float TickSpacing, GameTickSpacing;
        public ulong Frame;
        public int Shield;
        public uint Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size, Ready, Overrides, CueReady;
        public ulong Frame;
        public fixed byte Reason[ReasonMax];
        public uint Shields, Edits;  // Edits: KILN_UI_PLAYERBARS_EDITS_* (set_bar_edits's, 0 until it installed them)
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStatus*, int> Prepare;
        public delegate* unmanaged[Cdecl]<NativeSnapshot*, uint, uint*, ulong*, int> Copy;
        public delegate* unmanaged[Cdecl]<ulong, uint, float, int> SetTickSpacing;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> ClearTickSpacing;
        public delegate* unmanaged[Cdecl]<uint, float*, uint*, int> GetTickSpacing;
        public delegate* unmanaged[Cdecl]<ulong, int> FocusFullCue;
        public delegate* unmanaged[Cdecl]<int, uint, int> SetOwnShield;
        public delegate* unmanaged[Cdecl]<uint, int, uint, int> SetShield;
        public delegate* unmanaged[Cdecl]<int> ClearShields;
    }

    internal static Table* T
    {
        get
        {
            var t = Services.Get<Table>(Service, 1);
            return t != null && t->Header.Size >= (uint)sizeof(Table) && t->Prepare != null && t->Copy != null &&
                   t->SetTickSpacing != null && t->ClearTickSpacing != null && t->GetTickSpacing != null &&
                   t->FocusFullCue != null && t->SetOwnShield != null && t->SetShield != null && t->ClearShields != null
                ? t
                : null;
        }
    }

    internal static int BindingEpoch => Volatile.Read(ref _bindingEpoch);
    private static int _bindingEpoch;

    internal static void ReportRows()
    {
        Interlocked.Increment(ref _bindingEpoch);
        if (T == null)
        {
            ServiceCaps.LowerOff(Ui.PlayerBars.Capability, CapabilityReason.ServiceOlder, NoService);
            ServiceCaps.LowerOff(Ui.PlayerBars.CueCapability, CapabilityReason.ServiceOlder, NoService);
        }
        else
        {
            ServiceCaps.TakeBackOff(Ui.PlayerBars.Capability);
            ServiceCaps.TakeBackOff(Ui.PlayerBars.CueCapability);
        }
    }

    internal static string ReadReason(NativeStatus* st)
    {
        int n = 0;
        while (n < ReasonMax && st->Reason[n] != 0) n++;
        return n == 0 ? "" : Encoding.UTF8.GetString(st->Reason, n);
    }
}

internal static unsafe class PlayerBarsRuntime
{
    private static readonly object PrepareLock = new();
    private static nint _preparedTable;
    private static int _preparedEpoch;
    private static bool _preparedOk;
    private static bool _cueReady;
    private static uint _shields;  // PlayerBarsNative.Shield*: which bars draw shields (from the last prepare)

    internal static bool Available(out string why)
    {
        var t = PlayerBarsNative.T;
        if (t == null)
        {
            why = PlayerBarsNative.NoService;
            return false;
        }
        if (!Capabilities.Is(Ui.PlayerBars.Capability))
        {
            why = Capabilities.Why(Ui.PlayerBars.Capability);
            return false;
        }
        why = "";
        return Ready(t) || EnsurePrepared(t, out why);
    }

    private static bool Ready(PlayerBarsNative.Table* t) =>
        Volatile.Read(ref _preparedOk) && Volatile.Read(ref _preparedEpoch) == PlayerBarsNative.BindingEpoch &&
        Volatile.Read(ref _preparedTable) == (nint)t;

    private static bool EnsurePrepared(PlayerBarsNative.Table* t, out string why)
    {
        lock (PrepareLock)
        {
            var epoch = PlayerBarsNative.BindingEpoch;
            var st = new PlayerBarsNative.NativeStatus { Size = (uint)sizeof(PlayerBarsNative.NativeStatus) };
            if (t->Prepare(&st) == PlayerBarsNative.Ok && st.Ready != 0)
            {
                Volatile.Write(ref _cueReady, st.CueReady != 0);
                Volatile.Write(ref _shields, st.Shields);
                Volatile.Write(ref _preparedTable, (nint)t);
                Volatile.Write(ref _preparedEpoch, epoch);
                Volatile.Write(ref _preparedOk, true);
                why = "";
                return true;
            }
            Volatile.Write(ref _preparedOk, false);
            var msg = PlayerBarsNative.ReadReason(&st);
            why = msg.Length > 0 ? msg : PlayerBarsNative.NoService;
            ServiceCaps.LowerOff(Ui.PlayerBars.Capability, CapabilityReason.Faulted, why);
            return false;
        }
    }

    private static PlayerBarsNative.Table* ReadyTable()
    {
        var t = PlayerBarsNative.T;
        return t != null && Capabilities.Is(Ui.PlayerBars.Capability) && (Ready(t) || EnsurePrepared(t, out _)) ? t : null;
    }

    /// <summary>Which bars draw shields on this client (<see cref="PlayerBarsNative.ShieldOwn"/>,
    /// <see cref="PlayerBarsNative.ShieldOverhead"/>); 0 when the service is not ready.</summary>
    internal static uint Shields() => ReadyTable() != null ? Volatile.Read(ref _shields) : 0;

    /// <summary>The table for the shield calls (prepared, so the hooks are in); null when unavailable.</summary>
    internal static PlayerBarsNative.Table* ShieldTable(out bool ownReady)
    {
        var t = ReadyTable();
        ownReady = t != null && (Volatile.Read(ref _shields) & PlayerBarsNative.ShieldOwn) != 0;
        return t;
    }

    internal static ulong Frame()
    {
        var t = ReadyTable();
        if (t == null) return 0;
        uint n = 0;
        ulong frame = 0;
        return t->Copy(null, 0, &n, &frame) == PlayerBarsNative.Ok ? frame : 0;
    }

    internal static bool TryGet(PlayerBar bar, out PlayerBarAnchor anchor)
    {
        anchor = new PlayerBarAnchor { Bar = bar };
        if ((uint)bar >= PlayerBarsNative.Bars) return false;
        var t = ReadyTable();
        if (t == null) return false;
        var buf = stackalloc PlayerBarsNative.NativeSnapshot[PlayerBarsNative.Bars];
        uint n = 0;
        if (t->Copy(buf, PlayerBarsNative.Bars, &n, null) != PlayerBarsNative.Ok || n <= (uint)bar) return false;
        anchor = PlayerBarAnchor.FromNative(buf[(int)bar]);
        return anchor.WasSeen;
    }

    internal static ulong CopyAll(Span<PlayerBarAnchor> destination)
    {
        var t = ReadyTable();
        if (t == null) return 0;
        var buf = stackalloc PlayerBarsNative.NativeSnapshot[PlayerBarsNative.Bars];
        uint n = 0;
        ulong frame = 0;
        if (t->Copy(buf, PlayerBarsNative.Bars, &n, &frame) != PlayerBarsNative.Ok) return 0;
        var take = (int)Math.Min(n, (uint)destination.Length);
        for (int i = 0; i < take; i++) destination[i] = PlayerBarAnchor.FromNative(buf[i]);
        return frame;
    }

    internal static void SetTickSpacing(ModContext? mod, PlayerBar bar, float spacing)
    {
        if ((uint)bar >= PlayerBarsNative.Bars) throw new ArgumentOutOfRangeException(nameof(bar), bar, "not a PlayerBar");
        if (!float.IsFinite(spacing) || spacing < 0)
            throw new ArgumentOutOfRangeException(nameof(spacing), spacing, "spacing must be finite and 0 or more");
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why)) throw new KilnUnavailableException(Ui.PlayerBars.Capability, why);
        var t = PlayerBarsNative.T!;
        if (mod != null)
        {
            UiModCalls.Watch(mod);
            UiModCalls.RequireAlive(mod);
        }
        var rc = t->SetTickSpacing(UiValueBridge.OwnerOf(mod), (uint)bar, spacing);
        if (rc == PlayerBarsNative.Ok) return;
        if (rc == PlayerBarsNative.Revoked) throw new InvalidOperationException("mod is unloading");
        if (rc == PlayerBarsNative.Unavailable)
            throw new KilnUnavailableException(Ui.PlayerBars.Capability, Capabilities.Why(Ui.PlayerBars.Capability) is { Length: > 0 } w
                ? w : "kiln.ui.playerbars is not ready");
        throw new ArgumentOutOfRangeException(nameof(spacing), spacing, "spacing refused");
    }

    internal static void ClearTickSpacing(ModContext? mod, PlayerBar bar)
    {
        if ((uint)bar >= PlayerBarsNative.Bars) return;
        UiModCalls.RequireAlive(mod);
        var t = PlayerBarsNative.T;
        if (t == null) return;
        if (t->ClearTickSpacing(UiValueBridge.OwnerOf(mod), (uint)bar) == PlayerBarsNative.Revoked)
            throw new InvalidOperationException("mod is unloading");
    }

    internal static float? GetTickSpacing(PlayerBar bar)
    {
        if ((uint)bar >= PlayerBarsNative.Bars) return null;
        var t = PlayerBarsNative.T;
        if (t == null) return null;
        float s = 0;
        uint set = 0;
        return t->GetTickSpacing((uint)bar, &s, &set) == PlayerBarsNative.Ok && set != 0 ? s : null;
    }

    internal static void PlayFocusFullCue(ModContext? mod)
    {
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why)) throw new KilnUnavailableException(Ui.PlayerBars.CueCapability, why);
        if (!Volatile.Read(ref _cueReady) || !Capabilities.Is(Ui.PlayerBars.CueCapability))
            throw new KilnUnavailableException(Ui.PlayerBars.CueCapability, Capabilities.Why(Ui.PlayerBars.CueCapability) is { Length: > 0 } w
                ? w : "the HUD's focus-full event is not measured on this game build");
        var rc = PlayerBarsNative.T!->FocusFullCue(UiValueBridge.OwnerOf(mod));
        if (rc == PlayerBarsNative.Revoked) throw new InvalidOperationException("mod is unloading");
        if (rc != PlayerBarsNative.Ok)
            throw new KilnUnavailableException(Ui.PlayerBars.CueCapability, "kiln.ui.playerbars refused the cue");
    }

    internal static void RemoveOwnedBy(ModContext mod)
    {
        var t = PlayerBarsNative.T;
        if (t == null || mod.Owner == 0) return;
        for (uint b = 0; b < PlayerBarsNative.Bars; b++) t->ClearTickSpacing(mod.Owner, b);
    }
}
