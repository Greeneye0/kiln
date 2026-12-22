// SPDX-License-Identifier: MIT
// Ui.OpenEntityScreenSession (0.2.0-dev.32.16, kiln#181): a mod's own entries in the top navigation bar of an NPC's or a
// station's crafting screen, over kiln-core's kiln.ui.entityscreens v3 (native/core/abi/services/kiln_ui_entity_screens.h,
// ui_native_entity_nav.cpp). kiln-core draws the entries with the game's look in place of the game's own (the NPC's name |
// Item Upgrades | Manual Crafting | Backpack | Skills), the game's Q/E, LB/RB and mouse move between them, and it reports
// the shown screen, each pick and the end once each, on the game's main thread after a UI frame. This file opens the
// screen with the session (UiEntityScreens.Start with the session: nav_switch), keeps the session object, raises its
// events as its mod, re-sends the labels in the game's new language, and ends the session at its mod's unload.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>One entry of a navigation session's bar (<see cref="Ui.OpenEntityScreenSession"/>): its label, drawn by the
/// game in the crafting screen's top bar with the game's look. Since 0.2.0-dev.32.16.</summary>
public sealed class EntityScreenNavEntry
{
    /// <summary>An entry with this label.</summary>
    /// <param name="label">The label: 1 to 128 UTF-8 bytes in every language it has, no NUL.</param>
    /// <exception cref="ArgumentNullException"><paramref name="label"/> is null.</exception>
    public EntityScreenNavEntry(UiText label) => Label = label ?? throw new ArgumentNullException(nameof(label));

    /// <summary>The label, in the game's text language when shown (it follows a language change).</summary>
    public UiText Label { get; }

    /// <summary>The label in the game's language now; never null.</summary>
    public string DisplayName => Label.ToString();

    /// <summary>The label in the game's language now.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>Why a navigation session ended (<see cref="EntityScreenSession.EndReason"/>). Since 0.2.0-dev.32.16.</summary>
public enum EntityScreenNavEnd
{
    /// <summary>Not ended: the session is open.</summary>
    None = 0,

    /// <summary>The screen closed or another took the HUD: the player's back, death, a teleport, another interaction or
    /// screen request.</summary>
    Closed = 1,

    /// <summary>The screen did not show within 120 UI frames of the session (a switch does not restart the wait).</summary>
    NotShown = 2,

    /// <summary>The game's world ended, or another began.</summary>
    WorldChanged = 3,

    /// <summary>The mod ended it (<see cref="EntityScreenSession.End"/>, <see cref="EntityScreenSession.Dispose"/>, or
    /// its unload).</summary>
    ByMod = 4,

    /// <summary>The navigation override went unavailable (Kiln could not link the game's bar, the game's bar had less
    /// room than the entries, or the screens about an entity went off).</summary>
    Unavailable = 5,

    /// <summary>A fault of the game's code that Kiln called or wrote: off for the game session.</summary>
    Failed = 6,
}

/// <summary>A mod's navigation session over an NPC's or a station's crafting screen (<see cref="Ui.OpenEntityScreenSession"/>):
/// the mod's <see cref="Entries"/> in the screen's top bar in place of the game's own, moved by the game's own navigation
/// (Q/E, LB/RB, the mouse); the game's own entries, their screens, input and focus are not there while it shows, and the
/// screen keeps its crafting menu. Each pick is <see cref="SelectionChanged"/>; answer it, for example with
/// <see cref="SwitchTo"/> (another survivor's crafting screen, or a station's) in the same session. The game's own bar is
/// back when the session ends (<see cref="Ended"/>): the screen closed, the world changed, the mod ended it or unloaded.
/// One session at a time for the whole client. Events come on the game's main thread after a UI frame, run as the mod
/// that opened the session. Since 0.2.0-dev.32.16.</summary>
public sealed class EntityScreenSession : IDisposable
{
    internal readonly ModContext? Mod;
    internal readonly ulong Owner;
    internal readonly long Key;
    internal ulong NativeId;
    private readonly object _lock = new();
    private IReadOnlyList<EntityScreenNavEntry> _entries;
    private EntityId _target;
    private EntityScreenKind _screen;
    private int _selected;
    private bool _shown, _ending;
    private EntityScreenNavEnd _end;
    private string _endMessage = "";

    internal EntityScreenSession(ModContext? mod, ulong owner, long key, EntityId target, EntityScreenKind screen,
        IReadOnlyList<EntityScreenNavEntry> entries, int selected)
    {
        (Mod, Owner, Key, _target, _screen, _entries, _selected) = (mod, owner, key, target, screen, entries, selected);
    }

    /// <summary>The entity the session's screen is about now (it follows <see cref="SwitchTo"/>).</summary>
    public EntityId Target { get { lock (_lock) return _target; } }

    /// <summary>The session's screen now: <see cref="EntityScreenKind.NpcCrafting"/> or
    /// <see cref="EntityScreenKind.StationCrafting"/> (it follows <see cref="SwitchTo"/>).</summary>
    public EntityScreenKind Screen { get { lock (_lock) return _screen; } }

    /// <summary>The entries shown, in order.</summary>
    public IReadOnlyList<EntityScreenNavEntry> Entries { get { lock (_lock) return _entries; } }

    /// <summary>The index in <see cref="Entries"/> of the entry selected now: the player's last pick, or what the mod set.</summary>
    public int Selected { get { lock (_lock) return _selected; } }

    /// <summary>True once the session's screen showed (the game draws the entries).</summary>
    public bool IsShown { get { lock (_lock) return _shown; } }

    /// <summary>True until the session ends or the mod ended it.</summary>
    public bool IsOpen { get { lock (_lock) return _end == EntityScreenNavEnd.None && !_ending; } }

    /// <summary>Why the session ended; <see cref="EntityScreenNavEnd.None"/> while it is open.</summary>
    public EntityScreenNavEnd EndReason { get { lock (_lock) return _end; } }

    /// <summary>kiln-core's words for <see cref="EndReason"/>; empty while open.</summary>
    public string EndMessage { get { lock (_lock) return _endMessage; } }

    /// <summary>The session in words, for a log; never null.</summary>
    public string DisplayName => $"navigation session over {Screen} of {Target}";

    /// <summary>The session in words, for a log.</summary>
    public override string ToString() => DisplayName;

    /// <summary>The session's screen showed: the game draws the entries from now. Once per session.</summary>
    public event Action<EntityScreenSession>? Shown;

    /// <summary>The player picked an entry with the game's navigation (Q/E, LB/RB or the mouse): <see cref="Selected"/>
    /// is its index.</summary>
    public event Action<EntityScreenSession>? SelectionChanged;

    /// <summary>The session ended (<see cref="EndReason"/>); the game's own bar is back. The last event.</summary>
    public event Action<EntityScreenSession>? Ended;

    /// <summary>Switches the session's screen to <paramref name="screen"/> about <paramref name="target"/>, as
    /// <see cref="Ui.OpenEntityScreen"/> does: the session follows the screen when Kiln asks the game for it and stays the
    /// mod's (also from an NPC's screen to a station's and back), keeping its entries and selection. A switch the game does
    /// not open leaves the session as its screen is (a screen the game closed ends it <see cref="EntityScreenNavEnd.Closed"/>).
    /// Any thread.</summary>
    /// <param name="target">The entity: a crafting NPC or a crafting station of this client's world.</param>
    /// <param name="screen"><see cref="EntityScreenKind.NpcCrafting"/> or <see cref="EntityScreenKind.StationCrafting"/>.</param>
    /// <param name="cancellationToken">Cancels the task and the request (as <see cref="Ui.OpenEntityScreen"/>).</param>
    /// <returns>What the game showed.</returns>
    /// <exception cref="ArgumentException"><paramref name="target"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="screen"/> is not a crafting screen.</exception>
    /// <exception cref="InvalidOperationException">The session has ended, or the mod is unloading.</exception>
    /// <exception cref="KilnUnavailableException">Navigation sessions went unavailable.</exception>
    [AnyThread]
    public Task<EntityScreenOpenResult> SwitchTo(EntityId target, EntityScreenKind screen,
        CancellationToken cancellationToken = default)
    {
        UiEntityNav.CheckScreen(screen);
        ulong id;
        lock (_lock)
        {
            if (_end != EntityScreenNavEnd.None || _ending) throw new InvalidOperationException("the navigation session has ended");
            id = NativeId;
        }
        return UiEntityScreens.Start(target, screen, cancellationToken, Mod, id);
    }

    /// <summary>Shows <paramref name="entries"/> with <paramref name="selected"/> selected from the next UI frame (no
    /// <see cref="SelectionChanged"/> for it). Any thread.</summary>
    /// <param name="entries">1 to 10 entries, each label 1 to 128 UTF-8 bytes in every language, no two the same in
    /// the game's language.</param>
    /// <param name="selected">The entry shown selected.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> or an entry is null.</exception>
    /// <exception cref="ArgumentException">No entries, more than 10, or a label refused (empty, too long, a NUL, the
    /// same as another).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="selected"/> is not an index of
    /// <paramref name="entries"/>.</exception>
    /// <exception cref="InvalidOperationException">The session has ended, or Kiln's text budget for the mod is spent.</exception>
    [AnyThread]
    public void SetEntries(IReadOnlyList<EntityScreenNavEntry> entries, int selected = 0)
    {
        var copy = UiEntityNav.Check(entries, selected);
        lock (_lock)
            if (_end != EntityScreenNavEnd.None || _ending) throw new InvalidOperationException("the navigation session has ended");
        UiEntityNav.Set(this, copy, selected, GameLanguage.Current, throwing: true);
    }

    /// <summary>Ends the session: the game's own bar is back at the next UI frame (the screen stays up);
    /// <see cref="Ended"/> with <see cref="EntityScreenNavEnd.ByMod"/> comes after it. Nothing when it ended already.
    /// Any thread.</summary>
    [AnyThread]
    public void End()
    {
        lock (_lock)
        {
            if (_end != EntityScreenNavEnd.None || _ending) return;
            _ending = true;
        }
        UiEntityNav.EndNative(this);
    }

    /// <summary>The same as <see cref="End"/>.</summary>
    public void Dispose() => End();

    internal void Showed(EntityId target, EntityScreenKind screen)
    {
        lock (_lock) (_shown, _target, _screen) = (true, target, screen);
        Raise(Shown, "EntityScreenSession.Shown");
    }

    internal void Picked(EntityId target, EntityScreenKind screen, int selected)
    {
        lock (_lock) (_target, _screen, _selected) = (target, screen, selected);
        Raise(SelectionChanged, "EntityScreenSession.SelectionChanged");
    }

    /// <summary>The end (kiln-core's, or the unload's); <paramref name="raise"/>: Ended runs as the mod.</summary>
    internal void Finished(EntityScreenNavEnd why, string message, bool raise)
    {
        lock (_lock)
        {
            if (_end != EntityScreenNavEnd.None) return;
            (_end, _endMessage) = (why, message);
        }
        if (raise) Raise(Ended, "EntityScreenSession.Ended");
    }

    internal void Took(IReadOnlyList<EntityScreenNavEntry> entries, int selected)
    {
        lock (_lock) (_entries, _selected) = (entries, selected);
    }

    private void Raise(Action<EntityScreenSession>? handlers, string what)
    {
        if (handlers == null) return;
        foreach (var h in handlers.GetInvocationList())
            UiModCalls.Invoke(Mod, ((Action<EntityScreenSession>)h), this, what);
    }
}

/// <summary>What <see cref="Ui.OpenEntityScreenSession"/> did: <see cref="Session"/> when the game shows the screen with the
/// mod's entries; otherwise null and <see cref="Open"/> says why. Since 0.2.0-dev.32.16.</summary>
public sealed class EntityScreenSessionResult : IKilnResult
{
    internal EntityScreenSessionResult(EntityScreenSession? session, EntityScreenOpenResult open) =>
        (Session, Open) = (session, open);

    /// <summary>The open session; null when the screen did not open (or another session is open).</summary>
    public EntityScreenSession? Session { get; }

    /// <summary>The screen's open: <see cref="EntityScreenOpenResult.Refusal"/> says why it did not;
    /// <see cref="EntityScreenRefusal.Busy"/> when another navigation session is open (one for the whole client) or Kiln's
    /// text budget for the mod is spent.</summary>
    public EntityScreenOpenResult Open { get; }

    /// <summary>True when the session is open over the shown screen.</summary>
    public bool Ok => Session != null;

    /// <summary>Why not, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason => Ok ? null : Open.Reason ?? "the screen did not open";

    /// <summary>The session in words, for a log; never null.</summary>
    public string DisplayName => Ok ? Session!.DisplayName : $"no navigation session: {Reason}";

    /// <summary>The outcome in one line, for a log.</summary>
    public override string ToString() => DisplayName;
}

public static partial class Ui
{
    /// <summary>The capability of <see cref="OpenEntityScreenSession"/>: a navigation session over an NPC's or a station's
    /// crafting screen. Since 0.2.0-dev.32.16.</summary>
    public const string EntityScreenNavCapability = "ui.entity_screens.nav";

    /// <summary>True when <see cref="OpenEntityScreenSession"/> can open a session now (capability
    /// <c>ui.entity_screens.nav</c>): a game client on a build Kiln measured the crafting screens' navigation bar on, the
    /// screens about an entity available (<see cref="CanOpenEntityScreen"/>), Kiln's link on the bar in or scheduled for
    /// the next post-frame UI tick (the first read only schedules it; it never patches on the caller's thread), and no
    /// fault since. <see cref="EntityScreenNavUnavailableReason"/> says why not. Any thread. Since 0.2.0-dev.32.16.</summary>
    // its true answer is kiln-core's: the native status needs the row ui.entity_screens.nav available
    [AnyThread, CapabilityGuard(EntityScreenNavCapability)]
    public static bool EntityScreenNavAvailable => UiEntityNav.Available(out _);

    /// <summary>Why <see cref="EntityScreenNavAvailable"/> is false, in plain words; empty when it is true. Any thread.
    /// Since 0.2.0-dev.32.16.</summary>
    [AnyThread]
    public static string EntityScreenNavUnavailableReason => UiEntityNav.Available(out var why) ? "" : why;

    /// <summary>Opens <paramref name="screen"/> about <paramref name="target"/> (as <see cref="OpenEntityScreen"/>) with
    /// the mod's own <paramref name="entries"/> in the screen's top navigation bar in place of the game's (the NPC's name |
    /// Item Upgrades | Manual Crafting | Backpack | Skills): the game draws them with its look and its navigation (Q/E,
    /// LB/RB, the mouse) moves between them; the game's own entries, their screens, input and focus are not there while
    /// the session shows, and the screen keeps its crafting menu. Completes when the game showed the screen
    /// (<see cref="EntityScreenSessionResult.Session"/>) or did not (<see cref="EntityScreenSessionResult.Open"/> says why;
    /// no session then). A screen already up about the entity counts.
    /// <para>Answer <see cref="EntityScreenSession.SelectionChanged"/>, for example with
    /// <see cref="EntityScreenSession.SwitchTo"/> to another survivor's crafting screen: the session stays the mod's
    /// across switches. It ends (<see cref="EntityScreenSession.Ended"/>) when its screen closes or another takes the HUD
    /// (the player's back, death, a teleport, another interaction), the world changes, the mod ends it
    /// (<see cref="EntityScreenSession.End"/>) or unloads, or the override goes off; the game's own bar is back at the
    /// next UI frame. Labels follow the game's language. One session at a time for the whole client: another open one is
    /// <see cref="EntityScreenRefusal.Busy"/>. Opening grants nothing: every craft is the server's decision.</para>
    /// <para>Completion as <see cref="OpenEntityScreen"/>. Canceling <paramref name="cancellationToken"/> before the screen
    /// showed cancels the task and ends the session. Since 0.2.0-dev.32.16.</para></summary>
    /// <param name="target">The entity: a crafting NPC or a crafting station of this client's world.</param>
    /// <param name="screen"><see cref="EntityScreenKind.NpcCrafting"/> or <see cref="EntityScreenKind.StationCrafting"/>.</param>
    /// <param name="entries">1 to 10 entries, each label 1 to 128 UTF-8 bytes in every language, no two the same in the
    /// game's language (the game tells its entries apart by their text).</param>
    /// <param name="selected">The entry shown selected first.</param>
    /// <param name="cancellationToken">Cancels the task, the open and the session.</param>
    /// <returns>The session, or why there is none. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// opens nothing: its task completes at once with no session, refused with <see cref="EntityScreenRefusal.ModUnloaded"/>
    /// (since 1.0).</returns>
    /// <exception cref="ArgumentException"><paramref name="target"/> is <see cref="EntityId.None"/>; no entries, more than
    /// 10, or a label refused (empty, too long, a NUL, the same as another).</exception>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> or an entry is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="screen"/> is not a crafting screen, or
    /// <paramref name="selected"/> not an index of <paramref name="entries"/>.</exception>
    /// <exception cref="KilnUnavailableException">Not available here (<see cref="EntityScreenNavUnavailableReason"/>).</exception>
    /// <exception cref="InvalidOperationException">The mod is unloading.</exception>
    [ClientOnly, AnyThread, RequiresCapability(EntityScreenNavCapability)]
    public static Task<EntityScreenSessionResult> OpenEntityScreenSession(EntityId target, EntityScreenKind screen,
        IReadOnlyList<EntityScreenNavEntry> entries, int selected = 0, CancellationToken cancellationToken = default) =>
        UiEntityNav.Start(target, screen, entries, selected, cancellationToken);
}

internal static unsafe class UiEntityNav
{
    internal const int MaxEntries = 10, LabelBytes = 128, WaitFrames = 120;
    internal const uint Shown = 1, Selected = 2, Ended = 3;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size, Available, Screens, Open;
        public fixed byte Reason[UiEntityScreens.ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeNav
    {
        public uint Size, Count, Selected, Reserved;
        public byte** Labels;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeEvent
    {
        public uint Size, Kind;
        public ulong Session;
        public uint Target, Screen, Selected, Why;
        public fixed byte Reason[UiEntityScreens.ReasonBytes];
    }

    internal const string NoService =
        "kiln.ui.entityscreens has no navigation sessions: a dedicated server, or a kiln-core older than 0.2.0-dev.32.16";

    private static readonly object Lock = new();
    private static readonly Dictionary<long, EntityScreenSession> Sessions = new();
    private static long _next;

    /// <summary>Sessions this process has (tests).</summary>
    internal static int Count { get { lock (Lock) return Sessions.Count; } }

    /// <summary>The native status (schedules the link on the next post-frame UI tick): sessions can begin, else why not.</summary>
    internal static bool Available(out string why)
    {
        var t = UiEntityScreens.T3;
        if (t == null) { why = NoService; return false; }
        NativeStatus s = default;
        s.Size = (uint)sizeof(NativeStatus);
        if (t->NavStatus(&s) != UiEntityScreens.Ok) { why = "kiln.ui.entityscreens did not answer its navigation status"; return false; }
        if (s.Available == 0)
        {
            why = Text(s.Reason);
            if (why.Length == 0) why = "navigation sessions are not available";
            return false;
        }
        why = "";
        return true;
    }

    internal static void CheckScreen(EntityScreenKind screen)
    {
        if (screen is not (EntityScreenKind.NpcCrafting or EntityScreenKind.StationCrafting))
            throw new ArgumentOutOfRangeException(nameof(screen), screen,
                "a navigation session is over an NPC's or a station's crafting screen");
    }

    /// <summary>The entries checked (a copy): 1..10, each label 1..128 UTF-8 bytes in every language with no NUL, no two
    /// the same in the game's language now, and the selection an index.</summary>
    internal static EntityScreenNavEntry[] Check(IReadOnlyList<EntityScreenNavEntry> entries, int selected)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var copy = entries.ToArray();
        if (copy.Length is 0 or > MaxEntries)
            throw new ArgumentException($"a navigation bar has 1 to {MaxEntries} entries, not {copy.Length}", nameof(entries));
        if (selected < 0 || selected >= copy.Length)
            throw new ArgumentOutOfRangeException(nameof(selected), selected, "not an index of entries");
        for (var i = 0; i < copy.Length; i++)
        {
            if (copy[i] is null) throw new ArgumentNullException(nameof(entries), $"entry {i} is null");
            if (LabelProblem(copy[i].Label) is { } bad) throw new ArgumentException($"entry {i}: {bad}", nameof(entries));
        }
        if (Duplicate(copy, GameLanguage.Current) is { } twice)
            throw new ArgumentException($"two entries are labeled \"{twice}\" (the game tells its entries apart by their text)",
                nameof(entries));
        return copy;
    }

    internal static string? LabelProblem(UiText label)
    {
        foreach (var lang in label.Languages)
        {
            var text = label.For(lang);
            var n = Encoding.UTF8.GetByteCount(text);
            if (n == 0) return $"the label is empty ({lang})";
            if (n > LabelBytes) return $"the label is over {LabelBytes} UTF-8 bytes ({lang})";
            if (text.Contains('\0')) return $"the label holds a NUL ({lang})";
        }
        return null;
    }

    private static string? Duplicate(EntityScreenNavEntry[] entries, string language)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
            if (!seen.Add(e.Label.For(language))) return e.Label.For(language);
        return null;
    }

    internal static Task<EntityScreenSessionResult> Start(EntityId target, EntityScreenKind screen,
        IReadOnlyList<EntityScreenNavEntry> entries, int selected, CancellationToken ct)
    {
        if (target.IsNone) throw new ArgumentException("target is EntityId.None: name an entity of this client's world", nameof(target));
        CheckScreen(screen);
        var copy = Check(entries, selected);
        if (ct.IsCancellationRequested) return Task.FromCanceled<EntityScreenSessionResult>(ct);
        // a late call opens nothing, not even as Kiln's own: no session, refused with ModUnloaded (an await of it never throws)
        if (!UiModCalls.TryCaller("Ui.OpenEntityScreenSession", out var mod))
            return Task.FromResult(new EntityScreenSessionResult(null, UiEntityScreens.Unloaded(target, screen)));
        UiModCalls.RequireAlive(mod);
        var t = UiEntityScreens.T3;
        if (t == null) throw new KilnUnavailableException(Ui.EntityScreenNavCapability, NoService);
        UiModCalls.Watch(mod);  // unload ends its session (UiEngine.Retire -> RemoveOwnedBy)
        var owner = UiValueBridge.OwnerOf(mod);
        var key = Interlocked.Increment(ref _next);
        var session = new EntityScreenSession(mod, owner, key, target, screen, copy, selected);
        lock (Lock)
        {
            UiModCalls.RequireAlive(mod);
            Sessions[key] = session;  // before the native call: its events come at the next UI tick
        }
        ulong id = 0;
        int rc;
        try
        {
            using var labels = new LabelBlock(copy, selected, GameLanguage.Current);
            var nav = labels.Nav;
            rc = t->NavBegin(owner, target.Value, (uint)screen, &nav, &OnEvent, (void*)key, &id);
        }
        catch
        {
            lock (Lock) Sessions.Remove(key);
            throw;
        }
        if (rc != UiEntityScreens.Ok || id == 0)
        {
            lock (Lock) Sessions.Remove(key);
            switch (rc)
            {
                case UiEntityScreens.BufferTooSmall:  // Kiln's own bounds: a result, as the game's refusals
                    var busy = OpenCount() > 0
                        ? "another navigation session is open (one for the whole client): try again when it ended"
                        : "Kiln's text budget for the mod is spent: the labels were not taken";
                    return Task.FromResult(new EntityScreenSessionResult(null,
                        new EntityScreenOpenResult(target, screen, EntityScreenRefusal.Busy, busy)));
                case UiEntityScreens.ErrUnavailable:
                    Available(out var why);
                    throw new KilnUnavailableException(Ui.EntityScreenNavCapability,
                        why.Length > 0 ? why : $"a navigation session is not over {screen} here");
                case UiEntityScreens.InvalidArgument:
                    throw new ArgumentException($"kiln.ui.entityscreens refused the session ({target}, {screen})");
                case UiEntityScreens.Revoked:
                    UiModCalls.Refuse(mod);
                    return Task.FromResult(new EntityScreenSessionResult(null, UiEntityScreens.Unloaded(target, screen)));
                default:
                    throw new InvalidOperationException($"Ui.OpenEntityScreenSession: kiln.ui.entityscreens refused the session ({rc})");
            }
        }
        session.NativeId = id;
        bool retired;
        lock (Lock) retired = !Sessions.ContainsKey(key);
        if (retired)
        {
            // unload removed it while nav_begin was returning its id: end the native session too
            t->NavEnd(owner, id);
            return Task.FromCanceled<EntityScreenSessionResult>(new CancellationToken(true));
        }
        Task<EntityScreenOpenResult> open;
        try
        {
            open = UiEntityScreens.Start(target, screen, ct, mod, id);
        }
        catch
        {
            Abandon(session);
            throw;
        }
        return UiEntityNavOpen.Finish(session, open);
    }

    /// <summary>A session the mod never got: ended without its events.</summary>
    internal static void Abandon(EntityScreenSession session)
    {
        lock (Lock) Sessions.Remove(session.Key);
        session.Finished(EntityScreenNavEnd.ByMod, "the screen did not open", raise: false);
        var t = UiEntityScreens.T3;
        if (t != null && session.NativeId != 0) t->NavEnd(session.Owner, session.NativeId);
    }

    internal static void EndNative(EntityScreenSession session)
    {
        var t = UiEntityScreens.T3;
        var rc = t != null && session.NativeId != 0 ? t->NavEnd(session.Owner, session.NativeId) : UiEntityScreens.ErrUnavailable;
        // NOT_FOUND means native ended first: keep the registration for its pending ENDED, including its true reason.
        if (rc == UiEntityScreens.NotFound) return;
        if (rc != UiEntityScreens.Ok)
        {
            // No usable table (or another failure): there is no native event to wait for.
            lock (Lock) Sessions.Remove(session.Key);
            session.Finished(EntityScreenNavEnd.ByMod, "the mod ended the session", raise: false);
        }
    }

    /// <summary>nav_set with the entries' labels in <paramref name="language"/>; false when kiln-core refused.</summary>
    internal static bool Set(EntityScreenSession session, EntityScreenNavEntry[] entries, int selected, string language,
        bool throwing)
    {
        var t = UiEntityScreens.T3;
        var rc = UiEntityScreens.ErrUnavailable;
        if (t != null)
        {
            using var labels = new LabelBlock(entries, selected, language);
            var nav = labels.Nav;
            rc = t->NavSet(session.Owner, session.NativeId, &nav);
        }
        if (rc == UiEntityScreens.Ok)
        {
            session.Took(entries, selected);
            return true;
        }
        if (!throwing) return false;
        throw rc switch
        {
            UiEntityScreens.NotFound => new InvalidOperationException("the navigation session has ended"),
            UiEntityScreens.BufferTooSmall => new InvalidOperationException("Kiln's text budget for the mod is spent: the labels were not taken"),
            UiEntityScreens.InvalidArgument => new ArgumentException("kiln.ui.entityscreens refused the entries", nameof(entries)),
            _ => new InvalidOperationException($"kiln.ui.entityscreens refused the entries ({rc})"),
        };
    }

    /// <summary>The game's language changed: every open session's labels in the new one.</summary>
    internal static void LanguageChanged(string language)
    {
        EntityScreenSession[] open;
        lock (Lock) open = Sessions.Values.Where(s => s.IsOpen).ToArray();
        foreach (var s in open)
        {
            var entries = s.Entries.ToArray();
            if (Duplicate(entries, language) is { } twice)
            {
                UiEngine.Log(LogLevel.Warn,
                    $"{s.DisplayName}: two entries are labeled \"{twice}\" in {language}: the labels stay as they were");
                continue;
            }
            if (!Set(s, entries, s.Selected, language, throwing: false))
                UiEngine.Log(LogLevel.Warn, $"{s.DisplayName}: kiln-core did not take the labels in {language}");
        }
    }

    /// <summary>A nav record for one call: the labels in one language, UTF-8 with their NULs, in unmanaged
    /// memory freed at Dispose (kiln-core borrows them for the call only).</summary>
    private sealed class LabelBlock : IDisposable
    {
        private byte* _block;
        public readonly NativeNav Nav;

        public LabelBlock(EntityScreenNavEntry[] entries, int selected, string language)
        {
            var texts = entries.Select(e => e.Label.For(language)).ToArray();
            var head = sizeof(byte*) * texts.Length;
            var total = head + texts.Sum(x => Encoding.UTF8.GetByteCount(x) + 1);
            _block = (byte*)NativeMemory.AllocZeroed((nuint)total);
            var labels = (byte**)_block;
            var at = _block + head;
            for (var i = 0; i < texts.Length; i++)
            {
                labels[i] = at;
                var n = Encoding.UTF8.GetBytes(texts[i], new Span<byte>(at, total - (int)(at - _block)));
                at += n + 1;  // the NUL: zeroed memory
            }
            Nav = new NativeNav { Size = (uint)sizeof(NativeNav), Count = (uint)texts.Length, Selected = (uint)selected, Labels = labels };
        }

        public void Dispose()
        {
            NativeMemory.Free(_block);
            _block = null;
        }
    }

    private static int OpenCount()
    {
        var t = UiEntityScreens.T3;
        if (t == null) return 0;
        NativeStatus s = default;
        s.Size = (uint)sizeof(NativeStatus);
        return t->NavStatus(&s) == UiEntityScreens.Ok ? (int)s.Open : 0;
    }

    /// <summary>Unload: the mod's session ends without its events (kiln-core ends it without a call too).</summary>
    internal static void RemoveOwnedBy(ModContext mod)
    {
        List<EntityScreenSession> gone = [];
        lock (Lock)
        {
            foreach (var (k, s) in Sessions.ToArray())
                if (ReferenceEquals(s.Mod, mod)) { Sessions.Remove(k); gone.Add(s); }
        }
        var t = UiEntityScreens.T3;
        foreach (var s in gone)
        {
            if (t != null && s.NativeId != 0) t->NavEnd(s.Owner, s.NativeId);
            s.Finished(EntityScreenNavEnd.ByMod, "the mod unloaded", raise: false);
        }
    }

    internal static EntityScreenNavEnd EndOf(uint why) => why is >= 1 and <= 6 ? (EntityScreenNavEnd)why : EntityScreenNavEnd.Closed;

    /// <summary>kiln-core's event of a session: on the game's main thread after a UI frame, each once.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvent(NativeEvent* e, void* user)
    {
        try
        {
            if (e == null || e->Size < sizeof(NativeEvent)) return;
            EntityScreenSession? s;
            lock (Lock)
            {
                if (!Sessions.TryGetValue((long)user, out s)) return;  // ended here first (unload, abandoned)
                if (e->Kind == Ended) Sessions.Remove((long)user);
            }
            var target = new EntityId(e->Target);
            var screen = (EntityScreenKind)e->Screen;
            switch (e->Kind)
            {
                case Shown: s.Showed(target, screen); break;
                case Selected: s.Picked(target, screen, (int)e->Selected); break;
                case Ended: s.Finished(EndOf(e->Why), Text(e->Reason), raise: true); break;
            }
        }
        catch (Exception x)
        {
            UiEngine.Log(LogLevel.Error, $"Ui.OpenEntityScreenSession: an event could not be delivered: {x}");
        }
    }

    private static string Text(byte* p)
    {
        var n = 0;
        while (n < UiEntityScreens.ReasonBytes && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    internal static void ResetForTests()
    {
        lock (Lock) Sessions.Clear();
    }
}

/// <summary>The open's end (an async method: not in UiEntityNav's unsafe context).</summary>
internal static class UiEntityNavOpen
{
    internal static async Task<EntityScreenSessionResult> Finish(EntityScreenSession session, Task<EntityScreenOpenResult> open)
    {
        EntityScreenOpenResult r;
        try
        {
            r = await open.ConfigureAwait(false);
        }
        catch
        {
            UiEntityNav.Abandon(session);  // canceled, unloaded or unavailable: no session
            throw;
        }
        if (r.Opened && session.IsOpen) return new EntityScreenSessionResult(session, r);
        UiEntityNav.Abandon(session);
        return new EntityScreenSessionResult(null, r.Opened
            ? new EntityScreenOpenResult(r.Target, r.Screen, EntityScreenRefusal.Replaced,
                session.EndMessage.Length > 0 ? session.EndMessage : "the navigation session ended before the screen showed")
            : r);
    }
}
