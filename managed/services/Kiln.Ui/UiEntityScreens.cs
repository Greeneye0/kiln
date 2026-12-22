// SPDX-License-Identifier: MIT
// Ui.OpenEntityScreen (0.2.0-dev.32.2, EMBER #14d; chests, factories and altars since 0.2.0-dev.32.3): one of the game's
// own screens about an entity, opened for the local player, over kiln-core's kiln.ui.entityscreens v2 (v2 kinds only after
// the server's yes: UiEntityScreensNet.cs, native/core/abi/services/kiln_ui_entity_screens.h,
// ui_native_entity_screens.cpp). kiln-core asks the game in the local player's next player-UI update and looks at what
// the game shows after a UI frame; it calls back once per request on the game's main thread after a UI frame. This file
// turns that into a Task<EntityScreenOpenResult> completed from there: through Client.Post in a world (before the client
// world's next step), through Kiln.Ui's UI dispatcher (after the next UI frame) out of one. Same completion and ownership
// rules as Ui.Confirm after its review (d1a246f5): an arrived native result wins over the token, unload during the native
// request still closes it, a task stays owned until its completion actually runs. v3 (0.2.0-dev.32.16, kiln#181): a
// navigation session's switch is the same request through nav_switch (UiEntityNav.cs). v4 (0.2.0-dev.32.17, EMBER #14d
// follow-ups): the altar's pages as kinds, the crafting kinds asked to the server where one can check them, the result's
// flags (EntityScreenOpenResult.ServerConfirmed).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>A game screen about an entity that <see cref="Ui.OpenEntityScreen"/> opens for the local player: the screen
/// the game opens itself when the player talks to that NPC or uses that station. Since 0.2.0-dev.32.2.</summary>
public enum EntityScreenKind
{
    /// <summary>An NPC's crafting screen: what a survivor crafts at his workshop, as after talking to him and picking
    /// crafting.</summary>
    NpcCrafting = 1,

    /// <summary>A crafting station's crafting screen (a workbench, a forge, ...), as when the player uses it.</summary>
    StationCrafting = 2,

    /// <summary>A storage container's screen (a chest), as when the player opens it: its slots beside the player's. Opens
    /// only after the server's yes: the server runs the game's own interaction checks for the player first (offered now,
    /// the knowledge and permission rules, the lock, and that the container's own interaction opens this screen), because
    /// the server checks no item move on this screen itself. Since 0.2.0-dev.32.3.</summary>
    StorageChest = 3,

    /// <summary>A production station's screen (its recipe, its inputs and outputs), as when the player uses it. The game
    /// shows it only while the player stands inside the station's base. Opens only after the server's yes (as
    /// <see cref="StorageChest"/>). Since 0.2.0-dev.32.3.</summary>
    Factory = 4,

    /// <summary>A Flame Altar's screen, as when the player uses the altar. Opens only after the server's yes (as
    /// <see cref="StorageChest"/>); every altar action from it is still the server's decision. Since 0.2.0-dev.32.3.</summary>
    FlameAltar = 5,

    /// <summary>A Flame Altar's upgrade page (the altar's next level), opened directly on the altar. The altar's pages
    /// open as <see cref="FlameAltar"/> does: only after the server's yes (the altar's checks: the player's press opens
    /// the altar), about an entity the game has altar data for (else <see cref="EntityScreenRefusal.NotAnAltar"/>). Every
    /// action on a page stays the server's decision. The page's screen is the running game build's, by name. Since
    /// 0.2.0-dev.32.17.</summary>
    AltarUpgrade = 6,

    /// <summary>A Flame Altar's Flame upgrade page (the Flame's next level), opened directly on the altar (as
    /// <see cref="AltarUpgrade"/>). Since 0.2.0-dev.32.17.</summary>
    FlameUpgrade = 7,

    /// <summary>A Flame Altar's page that abandons the base, opened directly on the altar (as <see cref="AltarUpgrade"/>;
    /// the game asks the player to confirm there). Since 0.2.0-dev.32.17.</summary>
    AltarDeactivate = 8,

    /// <summary>A Flame Altar's skill reset page, opened directly on the altar (as <see cref="AltarUpgrade"/>). Since
    /// 0.2.0-dev.32.17.</summary>
    AltarReskill = 9,

    /// <summary>A Flame Altar's item pickup page, opened directly on the altar (as <see cref="AltarUpgrade"/>). Since
    /// 0.2.0-dev.32.17.</summary>
    AltarItemPickup = 10,
}

/// <summary>Why the game did not show the screen (<see cref="EntityScreenOpenResult.Refusal"/>). Since 0.2.0-dev.32.2.</summary>
public enum EntityScreenRefusal
{
    /// <summary>Not refused: the game shows the screen.</summary>
    None = 0,

    /// <summary>No local player in a game world when it was asked (the main menu, loading).</summary>
    NotInWorld = 1,

    /// <summary>The game's world changed (ended, or another began) before the screen showed.</summary>
    WorldChanged = 2,

    /// <summary>The game showed no HUD the whole wait (loading, or its UI hidden).</summary>
    HudHidden = 3,

    /// <summary>The local player's HUD did not update during the wait (the game loading or not running its world).</summary>
    NoUpdate = 4,

    /// <summary>The entity is not in this client's world: gone, never there, or beyond what this client has of the world.</summary>
    TargetGone = 5,

    /// <summary>The entity has no crafting workshop the game can show: it is not a crafting NPC or station.</summary>
    NoWorkshop = 6,

    /// <summary>Another screen or entity took the HUD before the screen showed (the player closed it, or another
    /// interaction).</summary>
    Replaced = 7,

    /// <summary>The game was asked, but no later HUD update came during the wait to see the screen.</summary>
    NotSeen = 8,

    /// <summary>The runtime cannot queue another request (older runtimes cap the queue at 16): try again when one ended. For
    /// <see cref="Ui.OpenEntityScreenSession"/> also: another navigation session is open (one for the whole client), or
    /// Kiln's text budget for the mod is spent.</summary>
    Busy = 9,

    /// <summary>The entity's inventory (or the player's) is not in this client's world: the game closed the screen.
    /// Since 0.2.0-dev.32.3.</summary>
    NoInventory = 10,

    /// <summary>The game shows a production station only while the player stands inside the station's base.
    /// Since 0.2.0-dev.32.3.</summary>
    NotInStationBase = 11,

    /// <summary>The entity is not a Flame Altar. Since 0.2.0-dev.32.3.</summary>
    NotAnAltar = 12,

    /// <summary>The player's user group lacks the permission the entity's lock requires. Since 0.2.0-dev.32.3.</summary>
    NoPermission = 13,

    /// <summary>The entity is locked: a required item the player has not used on it yet (the game takes it when the player
    /// opens the lock; Kiln's open takes nothing), or a buff, daytime, toggle or water lock. Since 0.2.0-dev.32.3.</summary>
    Locked = 14,

    /// <summary>The entity offers no interaction now, or its own interaction opens another screen (a loot container's,
    /// a trader's, none). Since 0.2.0-dev.32.3.</summary>
    NotOffered = 15,

    /// <summary>No server to ask: chests, factories and altars open only after the server's check, which needs Kiln
    /// 0.2.0-dev.32.3 or newer on the server (an altar's pages 0.2.0-dev.32.17). Never a client-only open. An NPC's or a
    /// station's crafting screen is never refused for this: without a server that checks it, it opens on the client's
    /// own checks (<see cref="EntityScreenOpenResult.ServerConfirmed"/> false). Since 0.2.0-dev.32.3.</summary>
    ServerMissing = 16,

    /// <summary>The server did not confirm the open: the game's interaction checks refused it for the player (a knowledge
    /// lock, an NPC's dialogue condition, the building spark, a permission rule, ...), no answer came in the wait, or its
    /// yes came too late or went stale before the game could open the screen (a yes opens only within 2 seconds of the
    /// question).
    /// <see cref="EntityScreenOpenResult.Reason"/> has the server's words. Since 0.2.0-dev.32.3.</summary>
    NotConfirmed = 17,

    /// <summary>An NPC's or a station's crafting screen: the game set the screen up but did not draw its crafting menu
    /// (its recipes) for the entity's workshop, so Kiln put the game's HUD back. Before 0.2.0-dev.32.11 such a screen was
    /// reported <see cref="None"/> (kiln#179). Since 0.2.0-dev.32.11.</summary>
    NoCraftingMenu = 18,

    /// <summary>Kiln's protection on the server refuses the player this entity: a protected object (the entity, or the one
    /// it is part of) or a protection zone at it that denies the player Interact, as it declines the player's own press.
    /// Since 0.2.0-dev.32.17.</summary>
    Protected = 19,

    /// <summary>The calling mod has unloaded: the call came from its code that outlived the unload (its own thread, a
    /// timer, an await that resumed later), so Kiln asked the game nothing. Kiln.Ui's own answer, never one of kiln-core's
    /// reasons (they stay below 64). Since 1.0.</summary>
    ModUnloaded = 64,
}

/// <summary>What <see cref="Ui.OpenEntityScreen"/> did. <see cref="Opened"/> (and <see cref="Ok"/>) when the game shows the
/// screen about the entity; otherwise <see cref="Refusal"/> and <see cref="Reason"/> say why and nothing is shown. Opening
/// grants nothing: every craft from the screen is the server's decision, as for a screen the player opened himself.
/// Since 0.2.0-dev.32.2.</summary>
/// <param name="Target">The entity it was about.</param>
/// <param name="Screen">The screen asked for.</param>
/// <param name="Refusal">Why the game did not show it; <see cref="EntityScreenRefusal.None"/> when it did.</param>
/// <param name="Message">kiln-core's words for the refusal; empty when it opened.</param>
public sealed record EntityScreenOpenResult(EntityId Target, EntityScreenKind Screen, EntityScreenRefusal Refusal, string Message)
    : IKilnResult
{
    /// <summary>True when the game shows the screen about <see cref="Target"/>.</summary>
    public bool Opened => Refusal == EntityScreenRefusal.None;

    /// <summary>True when the game shows the screen (the same as <see cref="Opened"/>).</summary>
    public bool Ok => Opened;

    /// <summary>Why it did not open, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason => Ok ? null : Message.Length > 0 ? Message : Refusal.ToString();

    /// <summary>True when the server checked this open and said yes before the game showed it: always for an opened
    /// chest, factory, altar or altar page, and for an NPC's or a station's crafting screen on a server with Kiln
    /// 0.2.0-dev.32.17 or newer whose check runs on its build. False when such a crafting screen opened on the client's
    /// own checks alone, because the server has no checking channel (a vanilla server or an older Kiln), and
    /// for every result that did not open. Since 0.2.0-dev.32.17.</summary>
    public bool ServerConfirmed { get; internal init; }

    /// <summary>The outcome in one line, for a log.</summary>
    public override string ToString() =>
        Opened ? $"{Screen} of {Target}: opened" : $"{Screen} of {Target}: not opened ({Refusal}): {Reason}";
}

public static partial class Ui
{
    /// <summary>The capability of <see cref="OpenEntityScreen"/>: the game's screens about an entity. Since
    /// 0.2.0-dev.32.2.</summary>
    public const string EntityScreensCapability = "ui.entity_screens";

    /// <summary>True when <see cref="OpenEntityScreen"/> can ask the game for <paramref name="screen"/> now (capability
    /// <c>ui.entity_screens</c>): a game client on the build Kiln measured this on, every signature resolved, kiln.ui's
    /// game-UI integration on, Kiln's hook installed or scheduled for the next post-frame UI tick (the first read only
    /// schedules it; it never patches on the caller's thread), and no fault since. False for a value that is not an
    /// <see cref="EntityScreenKind"/>. <see cref="EntityScreenUnavailableReason"/> says why not. Any thread.
    /// Since 0.2.0-dev.32.2.</summary>
    /// <param name="screen">The screen.</param>
    /// <returns>Whether <see cref="OpenEntityScreen"/> asks the game for it.</returns>
    [AnyThread]
    public static bool CanOpenEntityScreen(EntityScreenKind screen) => UiEntityScreens.Can(screen, out _);

    /// <summary>Why <see cref="CanOpenEntityScreen"/> is false for <paramref name="screen"/>, in plain words; empty when
    /// it is true. Any thread. Since 0.2.0-dev.32.2.</summary>
    /// <param name="screen">The screen.</param>
    /// <returns>The reason, or an empty string.</returns>
    [AnyThread]
    public static string EntityScreenUnavailableReason(EntityScreenKind screen) =>
        UiEntityScreens.Can(screen, out var why) ? "" : why;

    /// <summary>Opens one of the game's own screens about an entity for the local player: <paramref name="screen"/>
    /// about <paramref name="target"/>, the screen the game opens itself when the player talks to that NPC or uses that
    /// station, drawn by the game with its look and input. Completes with <see cref="EntityScreenOpenResult.Opened"/>
    /// when the game shows it; otherwise the result's <see cref="EntityScreenOpenResult.Refusal"/> says why (the entity
    /// is not in this client's world, it has no crafting workshop, another screen took over, the wait ran out, ...).
    /// An NPC's or a station's crafting screen counts as shown only when the game drew its crafting menu (the recipes)
    /// for the entity's workshop; a screen the game set up but did not draw is
    /// <see cref="EntityScreenRefusal.NoCraftingMenu"/> and Kiln puts the game's HUD back (since 0.2.0-dev.32.11,
    /// kiln#179).
    /// <para><paramref name="target"/> is an entity of this client's world (on a host the same id as the server
    /// world's). It must exist there now: Kiln adds no distance limit (the game's own open path has none), but a far
    /// entity the client does not have is <see cref="EntityScreenRefusal.TargetGone"/>. The game does not check that an
    /// NPC's screen is about an NPC: pick the kind that fits the entity. Opening grants nothing: every craft from the
    /// screen is the server's decision, as for a screen the player opened himself. The screen stays the game's: the
    /// player's back, another screen or the entity leaving the client's world closes it as usual.</para>
    /// <para>Since 0.2.0-dev.32.3 <see cref="EntityScreenKind.StorageChest"/>, <see cref="EntityScreenKind.Factory"/> and
    /// <see cref="EntityScreenKind.FlameAltar"/> open only after the server's yes. The server checks no item move on a
    /// chest's screen and almost nothing on a factory's (its recipe, start, stop, water) or an altar's (beyond the base
    /// permission), because the game's real gate is the interaction itself: so the server runs the game's own interaction
    /// checks for this player and entity first (offered now, the building spark, the knowledge lock, the permission
    /// rules, the lock with its required item, buff, daytime, toggle and water, and that the entity's own interaction
    /// opens this screen) and Kiln opens only on its yes; otherwise the refusal says why
    /// (<see cref="EntityScreenRefusal.NotOffered"/>, <see cref="EntityScreenRefusal.Locked"/>,
    /// <see cref="EntityScreenRefusal.NoPermission"/>, <see cref="EntityScreenRefusal.NotConfirmed"/>, ...). A server
    /// without Kiln 0.2.0-dev.32.3 cannot answer: <see cref="EntityScreenRefusal.ServerMissing"/>, never a client-only
    /// open. A factory opens only while the player stands inside the station's base
    /// (<see cref="EntityScreenRefusal.NotInStationBase"/>, also when the game would show it empty). Still no distance
    /// limit: the server skips the game's range and view tests.</para>
    /// <para>Since 0.2.0-dev.32.17 the altar's pages (<see cref="EntityScreenKind.AltarUpgrade"/> to
    /// <see cref="EntityScreenKind.AltarItemPickup"/>) open as the altar does, and an NPC's or a station's crafting screen
    /// is asked to the server first too where it can check it (a server with Kiln 0.2.0-dev.32.17 or newer): the same
    /// interaction checks, without the screen test (an NPC's press opens its dialog), and a refusal ends the request
    /// with the server's reason. On a vanilla server or an older Kiln without the checking channel, a crafting screen
    /// opens on the client's own checks as before; <see cref="EntityScreenOpenResult.ServerConfirmed"/> says which.
    /// An unready connection, a failed send or an unavailable server check refuses with
    /// <see cref="EntityScreenRefusal.NotConfirmed"/> instead of opening unchecked.
    /// On a Kiln server Kiln's own protection is asked as well: a protected object or a protection zone that denies the
    /// player Interact refuses (<see cref="EntityScreenRefusal.Protected"/>), as it declines the player's own press.</para>
    /// <para>One request at a time for the whole client, first come first asked. Since 0.2.0-dev.32.17 there is no
    /// Kiln-side queue cap beyond the native pending-count representation. Kiln asks in the local player's next HUD update and looks
    /// after a UI frame; each step may take 30 UI frames. Canceling <paramref name="cancellationToken"/> cancels the
    /// task (<see cref="TaskCanceledException"/>) and the request; a result that arrived first wins; a request the game
    /// was asked already is not taken back. Unloading the mod cancels its requests. A server mod cannot draw a client's
    /// UI: it sends the intended player's client a message, and that client calls this.</para>
    /// <para>Completion: on the game's main thread, never inside the game's update or drawing: in a world through
    /// <c>Client.Post</c> (before the client world's next step), else after the next UI frame. Continuations run
    /// asynchronously: an <c>await</c> resumes on the caller's synchronization context; without one, or with
    /// <c>ConfigureAwait(false)</c>, on a thread-pool thread (no tick thread: hop with <c>Client.Post</c> before
    /// touching the game).</para>
    /// <para>Since 0.2.0-dev.32.2.</para></summary>
    /// <param name="target">The entity: a crafting NPC, a crafting station, a storage container, a production station or a
    /// Flame Altar of this client's world (also for the altar's pages).</param>
    /// <param name="screen">The screen to open about it.</param>
    /// <param name="cancellationToken">Cancels the task and the request.</param>
    /// <returns>What the game showed. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// asks nothing: its task completes at once, refused with <see cref="EntityScreenRefusal.ModUnloaded"/> (since 1.0).</returns>
    /// <exception cref="ArgumentException"><paramref name="target"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="screen"/> is not an <see cref="EntityScreenKind"/>.</exception>
    /// <exception cref="KilnUnavailableException">Not available here (<see cref="EntityScreenUnavailableReason"/>: a
    /// dedicated server, another game build, a refused hook). The task faults with it too when the feature went off
    /// before the result (a refused hook install, a fault of the game's code: then off for the session).</exception>
    /// <exception cref="InvalidOperationException">The mod is unloading.</exception>
    [ClientOnly, AnyThread, RequiresCapability(EntityScreensCapability)]
    public static Task<EntityScreenOpenResult> OpenEntityScreen(EntityId target, EntityScreenKind screen,
        CancellationToken cancellationToken = default) =>
        UiEntityScreens.Start(target, screen, cancellationToken);
}

internal static unsafe class UiEntityScreens
{
    internal const string Service = "kiln.ui.entityscreens";
    internal const uint Version = 1;
    internal const int ReasonBytes = 192;
    internal const uint Opened = 1, NotOpened = 2, Cancelled = 3, Unavailable = 4, Failed = 5;
    internal const uint FlagConfirmed = 0x1;  // KILN_UI_ENTITY_SCREEN_F_CONFIRMED (v4). kiln-game-value: not a game value: Kiln's own C ABI flag bit (kiln_ui_entity_screens.h)
    internal const int Ok = 0, InvalidArgument = 1, NotFound = 2, ErrUnavailable = 3, BufferTooSmall = 5, Revoked = 6;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size, Available, Screens, Pending;
        public fixed byte Reason[ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Result
    {
        public uint Size, Status;
        public ulong Id;
        public uint Target, Screen, Why, Flags;  // Flags: v4 (0.2.0-dev.32.17; was reserved, 0)
        public fixed byte Reason[ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStatus*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Request;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Cancel;
        // v2 (0.2.0-dev.32.3): the link to the server and its answers (read only when Header.Size covers them)
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<ulong, uint, uint, void*, uint>, void*, int> Link;
        public delegate* unmanaged[Cdecl]<ulong, uint, byte*, int> Answer;
        // v3 (0.2.0-dev.32.16, kiln#181): navigation sessions (UiEntityNav.cs; read only when Header.Size covers them)
        public delegate* unmanaged[Cdecl]<UiEntityNav.NativeStatus*, int> NavStatus;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, UiEntityNav.NativeNav*,
            delegate* unmanaged[Cdecl]<UiEntityNav.NativeEvent*, void*, void>, void*, ulong*, int> NavBegin;
        public delegate* unmanaged[Cdecl]<ulong, ulong, UiEntityNav.NativeNav*, int> NavSet;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, uint, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*,
            ulong*, int> NavSwitch;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> NavEnd;
    }
    internal static readonly int V1Size = (int)Marshal.OffsetOf<Table>(nameof(Table.Link));
    internal static readonly int V2Size = (int)Marshal.OffsetOf<Table>(nameof(Table.NavStatus));

    private static Lazy<nint> _address = new(Find);
    private static nint Find()
    {
        try { return (nint)Services.Get<Table>(Service, Version); }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or DllNotFoundException) { return 0; }
    }

    internal static Table* T
    {
        get
        {
            var t = (Table*)Volatile.Read(ref _address).Value;
            return t != null && t->Header.Version >= Version && t->Header.Size >= V1Size && t->GetStatus != null &&
                t->Request != null && t->Cancel != null ? t : null;
        }
    }

    /// <summary>The table with its v2 members (a kiln-core of 0.2.0-dev.32.3 or newer), else null.</summary>
    internal static Table* T2
    {
        get
        {
            var t = T;
            return t != null && t->Header.Version >= 2 && t->Header.Size >= V2Size && t->Link != null &&
                t->Answer != null ? t : null;
        }
    }

    /// <summary>The table with its v3 members (navigation sessions: a kiln-core of 0.2.0-dev.32.16 or newer), else null.</summary>
    internal static Table* T3
    {
        get
        {
            var t = T2;
            return t != null && t->Header.Version >= 3 && t->Header.Size >= sizeof(Table) && t->NavStatus != null &&
                t->NavBegin != null && t->NavSet != null && t->NavSwitch != null && t->NavEnd != null ? t : null;
        }
    }

    internal const string NoService =
        "kiln.ui.entityscreens is not here: a dedicated server, or a kiln-core older than 0.2.0-dev.32.2";

    /// <summary>The native status (schedules the hook on the next post-frame UI tick): <paramref name="screen"/> can be
    /// asked for, else why not.</summary>
    internal static bool Can(EntityScreenKind screen, out string why)
    {
        if (!Enum.IsDefined(screen)) { why = $"{(int)screen} is not an EntityScreenKind"; return false; }
        var t = T;
        if (t == null) { why = NoService; return false; }
        NativeStatus s = default;
        s.Size = (uint)sizeof(NativeStatus);
        if (t->GetStatus(&s) != Ok) { why = "kiln.ui.entityscreens did not answer its status"; return false; }
        if (s.Available == 0)
        {
            why = Text(s.Reason);
            if (why.Length == 0) why = "kiln.ui.entityscreens is not available";
            return false;
        }
        if ((s.Screens & (1u << (int)screen)) == 0) { why = $"this kiln-core does not open {screen}"; return false; }
        why = "";
        return true;
    }

    private static string Text(byte* p)
    {
        var n = 0;
        while (n < ReasonBytes && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    // ---- requests ----

    private sealed class Pending(ModContext? mod, ulong owner, EntityId target, EntityScreenKind screen)
    {
        public readonly ModContext? Mod = mod;
        public readonly ulong Owner = owner;
        public readonly EntityId Target = target;
        public readonly EntityScreenKind Screen = screen;
        public readonly TaskCompletionSource<EntityScreenOpenResult> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ulong NativeId;
        public bool Answered;  // native result claimed: token cancellation loses; unload still owns it until completion
        public CancellationTokenRegistration Registration;
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<long, Pending> Pendings = new();
    private static long _next;

    /// <summary>Requests this process has open (tests).</summary>
    internal static int Open { get { lock (Lock) return Pendings.Count; } }

    /// <summary>Where a native result completes its task (seams for tests): in a world, before the client world's next
    /// step (Client.Post); else after the next UI frame (Kiln.Ui's UI dispatcher).</summary>
    internal static Func<bool> InWorld = static () => Client.InGame;
    internal static Action<Action> PostToClient = static work => Client.Post(work);
    internal static Action<Action> PostToUi = static work => UiKeyDispatch.Post(work, release: true);

    internal static Task<EntityScreenOpenResult> Start(EntityId target, EntityScreenKind screen, CancellationToken ct) =>
        // a late call asks nothing, not even as Kiln's own: refused with ModUnloaded (an await of it never throws)
        UiModCalls.TryCaller("Ui.OpenEntityScreen", out var mod) ? Start(target, screen, ct, mod, 0) : Task.FromResult(Unloaded(target, screen));

    /// <summary>A late call's answer: refused with <see cref="EntityScreenRefusal.ModUnloaded"/>, nothing asked.</summary>
    internal static EntityScreenOpenResult Unloaded(EntityId target, EntityScreenKind screen) =>
        new(target, screen, EntityScreenRefusal.ModUnloaded, UiModCalls.Unloaded);

    /// <summary>A request; with <paramref name="nav"/> (a navigation session's native id, v3) the session's switch:
    /// kiln-core moves the session to the screen when it asks the game (nav_switch).</summary>
    internal static Task<EntityScreenOpenResult> Start(EntityId target, EntityScreenKind screen, CancellationToken ct,
        ModContext? mod, ulong nav)
    {
        if (target.IsNone) throw new ArgumentException("target is EntityId.None: name an entity of this client's world", nameof(target));
        if (!Enum.IsDefined(screen)) throw new ArgumentOutOfRangeException(nameof(screen), screen, "not an EntityScreenKind");
        if (ct.IsCancellationRequested) return Task.FromCanceled<EntityScreenOpenResult>(ct);
        UiModCalls.RequireAlive(mod);
        var t = nav != 0 ? T3 : T;
        if (t == null)
            throw nav != 0 ? new KilnUnavailableException(Ui.EntityScreenNavCapability, UiEntityNav.NoService)
                : new KilnUnavailableException(Ui.EntityScreensCapability, NoService);
        UiModCalls.Watch(mod);  // unload cancels its requests (UiEngine.Retire -> RemoveOwnedBy)
        var owner = UiValueBridge.OwnerOf(mod);
        var key = Interlocked.Increment(ref _next);
        var p = new Pending(mod, owner, target, screen);
        lock (Lock)
        {
            UiModCalls.RequireAlive(mod);
            Pendings[key] = p;  // before the native call: its done() may come at the next UI frame
        }
        ulong id = 0;
        int rc;
        try
        {
            rc = nav != 0 ? t->NavSwitch(owner, nav, target.Value, (uint)screen, &OnDone, (void*)key, &id)
                : t->Request(owner, target.Value, (uint)screen, &OnDone, (void*)key, &id);
        }
        catch
        {
            lock (Lock) Pendings.Remove(key);
            throw;
        }
        if (rc != Ok || id == 0)
        {
            lock (Lock) Pendings.Remove(key);
            switch (rc)
            {
                case BufferTooSmall:  // older runtimes enforce a queue cap; keep their refusal a result
                    return Task.FromResult(new EntityScreenOpenResult(target, screen, EntityScreenRefusal.Busy,
                        "the runtime cannot queue another entity-screen request (older runtimes cap the queue): try again when one ended"));
                case ErrUnavailable:
                    if (nav != 0)
                        throw new KilnUnavailableException(Ui.EntityScreenNavCapability, UiEntityNav.Available(out var navWhy)
                            ? $"a navigation session is not over {screen}" : navWhy);
                    Can(screen, out var why);
                    throw new KilnUnavailableException(Ui.EntityScreensCapability,
                        why.Length > 0 ? why : "kiln.ui.entityscreens is not available");
                case InvalidArgument:
                    throw new ArgumentException($"kiln.ui.entityscreens refused the request ({target}, {screen})");
                case NotFound when nav != 0:  // the session ended (its ENDED event is coming or came)
                    throw new InvalidOperationException("the navigation session has ended");
                case Revoked:
                    UiModCalls.Refuse(mod);
                    return Task.FromResult(Unloaded(target, screen));
                default:
                    throw new InvalidOperationException($"Ui.OpenEntityScreen: kiln.ui.entityscreens refused the request ({rc})");
            }
        }
        bool retired;
        lock (Lock)
        {
            p.NativeId = id;
            retired = !Pendings.ContainsKey(key);
        }
        if (retired)
        {
            // Unload removed the pending while Request was still returning its id (Retire could not cancel id 0): now
            // that the id exists, cancel the native request too (an ended one answers NOT_FOUND).
            t->Cancel(owner, id);
            return p.Tcs.Task;
        }
        if (ct.CanBeCanceled)
        {
            var registration = ct.Register(static state =>
            {
                var (k, token) = ((long, CancellationToken))state!;
                Cancel(k, token);
            }, (key, ct));
            bool finished;
            lock (Lock)
            {
                finished = !Pendings.ContainsKey(key) || p.Answered;
                if (!finished) p.Registration = registration;
            }
            // done(), cancellation or unload may have won before Register returned: do not leave the registration on
            // the caller's token once the pending stopped watching it.
            if (finished) registration.Dispose();
        }
        if (mod is { Alive: false }) RemoveOwnedBy(mod);  // unload raced the request: never an orphan
        return p.Tcs.Task;
    }

    /// <summary>The token was canceled: the request is cancelled and the task canceled now, unless its result arrived.</summary>
    private static void Cancel(long key, CancellationToken ct)
    {
        Pending? p;
        lock (Lock)
        {
            if (!Pendings.TryGetValue(key, out p) || p.Answered) return;  // the result came first
        }
        var t = T;
        // NOT_FOUND also means kiln-core decided already and done() is queued for its post-frame tick: that result wins.
        if (t != null && p.NativeId != 0 && t->Cancel(p.Owner, p.NativeId) == NotFound) return;
        lock (Lock)
        {
            if (p.Answered || !Pendings.Remove(key)) return;  // done() won while the native cancel ran
        }
        p.Tcs.TrySetCanceled(ct);
    }

    /// <summary>Unload: the mod's requests are cancelled and their tasks canceled.</summary>
    internal static void RemoveOwnedBy(ModContext mod)
    {
        List<Pending> gone = [];
        lock (Lock)
        {
            foreach (var (k, p) in Pendings.ToArray())
                if (ReferenceEquals(p.Mod, mod)) { Pendings.Remove(k); gone.Add(p); }
        }
        var t = T;
        foreach (var p in gone)
        {
            if (t != null && p.NativeId != 0) t->Cancel(p.Owner, p.NativeId);
            p.Registration.Dispose();
            p.Tcs.TrySetCanceled();
        }
    }

    internal static EntityScreenRefusal RefusalOf(uint why) => why switch
    {
        >= 1 and <= 8 => (EntityScreenRefusal)why,
        >= 10 and <= 19 => (EntityScreenRefusal)why,  // v2 (0.2.0-dev.32.3); 18 NoCraftingMenu (0.2.0-dev.32.11); 19 Protected (0.2.0-dev.32.17)
        // 9 Busy and 64 ModUnloaded are Kiln.Ui's own answers, never kiln-core's
        _ => EntityScreenRefusal.NotSeen,  // a reason a newer kiln-core added: not seen open
    };

    /// <summary>kiln-core's end of a request: on the game's main thread after a UI frame, once.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDone(Result* r, void* user)
    {
        try
        {
            if (r == null || r->Size < sizeof(Result)) return;
            var key = (long)user;
            Pending? p;
            lock (Lock)
            {
                if (!Pendings.TryGetValue(key, out p) || p.Answered) return;  // canceled, unloaded or ended first
                p.Answered = true;  // token cancellation loses now, but unload still owns the task until completion
            }
            var (status, why, flags, text) = (r->Status, r->Why, r->Flags, Text(r->Reason));
            p.Registration.Dispose();
            Complete(key, p, status, why, text, flags);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"Ui.OpenEntityScreen: a result could not be delivered: {e}");
        }
    }

    private static void Complete(long key, Pending p, uint status, uint why, string text, uint flags = 0)
    {
        Action work = () =>
        {
            lock (Lock)
            {
                if (!Pendings.Remove(key)) return;  // unloaded, or the other dispatcher completed first
                if (p.Mod is { Alive: false } || status == Cancelled) p.Tcs.TrySetCanceled();
                else if (status == Opened)
                    p.Tcs.TrySetResult(new EntityScreenOpenResult(p.Target, p.Screen, EntityScreenRefusal.None, "")
                    {
                        ServerConfirmed = (flags & FlagConfirmed) != 0,
                    });
                else if (status == NotOpened) p.Tcs.TrySetResult(new EntityScreenOpenResult(p.Target, p.Screen, RefusalOf(why), text));
                else p.Tcs.TrySetException(new KilnUnavailableException(Ui.EntityScreensCapability, text.Length > 0 ? text
                    : status == Failed ? "the game's screens about an entity faulted" : "kiln.ui.entityscreens went unavailable"));
            }
        };
        if (InWorld())
        {
            PostToClient(work);
            // a world that ends before its next step keeps Client.Post's work waiting for the next world: out of the
            // world, a UI frame completes it instead (the first completion wins)
            PostToUi(() => WhenOutOfWorld(p, work));
        }
        else PostToUi(work);
    }

    private static void WhenOutOfWorld(Pending p, Action work)
    {
        if (p.Tcs.Task.IsCompleted) return;
        if (!InWorld()) work();
        else PostToUi(() => WhenOutOfWorld(p, work));
    }

    internal static void ResetForTests()
    {
        lock (Lock) Pendings.Clear();
        Volatile.Write(ref _address, new Lazy<nint>(Find));
        InWorld = static () => Client.InGame;
        PostToClient = static work => Client.Post(work);
        PostToUi = static work => UiKeyDispatch.Post(work, release: true);
    }
}
