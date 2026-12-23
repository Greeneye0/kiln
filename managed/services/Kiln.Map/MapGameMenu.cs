// SPDX-License-Identifier: MIT
// MapGameMenu (GitHub issue 154, owner 11-27): the game's own menu on the world map, the "(Waypoint)" popup a right-click
// opens on empty map (Send Ping, Create Marker, Set Waypoint) and the menu it opens on a marker (docs/re/map.md section 8).
// Kiln sees every press on the game's window before the game does (kiln.ui's owned input); the game opens that menu from
// the right button's click it reads afterwards. So Kiln can keep a right-click from the game (its menu does not open) or
// let it through. Mods decide which: a cancellable event at the press (Opening) and a trigger the game's menu moves to
// (Rebind, later wins). Kiln's own popup (MapMenu) takes a plain right-click only where the game does not get it, so
// with no mod asking, every right-click stays the game's, exactly as without Kiln. Kiln picks nothing.
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Diagnostics;

namespace Kiln;

/// <summary>When the game's own map menu opens (<see cref="MapGameMenu.Rebind"/>), or Kiln's in a server's players' games
/// (<see cref="MapActions.SetMenuTrigger"/>, since 0.2.0-dev.32.17): the right mouse button with exactly these modifiers,
/// or never. Since mod API 0.2.29 (dev.32).</summary>
/// <remarks>Kiln does not make clicks: it can only keep a right-click from the game or let it through, so a trigger is the
/// right button with modifiers held (or <see cref="Never"/>). Whether the game opens its menu with a modifier held is the
/// game's (Kiln lets the press through unchanged).</remarks>
public sealed record MapTrigger
{
    private const KeyMods Allowed = KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt;
    private readonly KeyMods? _mods;

    private MapTrigger(KeyMods? mods) => _mods = mods;

    /// <summary>A plain right-click (no Ctrl, Shift or Alt).</summary>
    public static MapTrigger RightClick { get; } = new(KeyMods.None);

    /// <summary>Never: the game's map menu does not open from the mouse at all.</summary>
    public static MapTrigger Never { get; } = new((KeyMods?)null);

    /// <summary>A right-click with exactly <paramref name="mods"/> held (e.g. <see cref="KeyMods.Shift"/>).</summary>
    /// <exception cref="ArgumentException"><paramref name="mods"/> has more than Ctrl, Shift and Alt.</exception>
    public static MapTrigger RightClickWith(KeyMods mods)
    {
        if ((mods & ~Allowed) != 0)
            throw new ArgumentException("a map trigger's modifiers are Ctrl, Shift and Alt", nameof(mods));
        return mods == KeyMods.None ? RightClick : new MapTrigger(mods);
    }

    /// <summary>The modifiers held with the right button, or null for <see cref="Never"/>.</summary>
    public KeyMods? Mods => _mods;

    /// <summary>The game's map menu never opens from the mouse.</summary>
    public bool IsNever => _mods is null;

    /// <summary>A press of <paramref name="button"/> with <paramref name="mods"/> is this trigger.</summary>
    public bool Matches(MapButton button, KeyMods mods) => _mods is { } m && button == MapButton.Right && mods == m;

    /// <inheritdoc />
    public override string ToString() => _mods switch
    {
        null => "never",
        KeyMods.None => "right-click",
        { } m => $"{m.ToString().Replace(", ", "+")}+right-click",
    };
}

/// <summary>A press the game's map menu is about to get (<see cref="MapGameMenu.Opening"/>): cancel it and the game never
/// sees that press, so its menu does not open. Since mod API 0.2.29 (dev.32).</summary>
public sealed class MapGameMenuOpening
{
    internal MapGameMenuOpening(MapClick click) => Click = click;

    /// <summary>The press: the button, the modifiers, the world position, the Kiln marker under the cursor and the view.</summary>
    public MapClick Click { get; }

    /// <summary>A handler cancelled it (also one before this handler).</summary>
    public bool Cancelled { get; private set; }

    /// <summary>The id of the mod whose handler cancelled it first, or null.</summary>
    public string? CancelledBy { get; private set; }

    internal string? Caller;

    /// <summary>The game does not get this press: its map menu does not open, and where the press is a plain right-click
    /// Kiln's own menu (<see cref="MapMenu"/>) takes it if a mod's entry applies there.</summary>
    public void Cancel()
    {
        if (Cancelled) return;
        Cancelled = true;
        CancelledBy = Caller;
    }
}

/// <summary>A trigger a mod gave the game's map menu (<see cref="MapGameMenu.Rebind"/>). Dispose it to take it back: the
/// newest trigger still held applies, or the game's own behaviour when none is. A mod's triggers also go when it unloads.
/// Since mod API 0.2.29 (dev.32).</summary>
public sealed class MapGameMenuBinding : IDisposable, IKilnResult
{
    internal MapGameMenuBinding(MapTrigger trigger, bool ok, string? reason) => (Trigger, Ok, Reason) = (trigger, ok, reason);

    /// <summary>The trigger this binding asks for.</summary>
    public MapTrigger Trigger { get; }

    /// <summary>It was registered (it may still be overridden by a newer one: <see cref="MapGameMenu.SetBy"/>).</summary>
    public bool Ok { get; }

    /// <summary>Why not, or null.</summary>
    public string? Reason { get; }

    internal MapGameMenu.Binding? Entry;

    /// <summary>Takes the trigger back. Any thread.</summary>
    public void Dispose()
    {
        if (Entry is { } e) MapGameMenu.Remove(e);
        Entry = null;
    }
}

/// <summary>The game's own menu on the world map: the "(Waypoint)" popup a right-click opens on empty map (Send Ping,
/// Create Marker, Set Waypoint) and the one it opens on a marker. A mod can cancel it per press
/// (<see cref="Opening"/>) or move it to another trigger, such as Shift+right-click (<see cref="Rebind"/>); where the game
/// does not get a plain right-click, Kiln's own menu (<see cref="MapMenu"/>) takes it. With no mod asking, every
/// right-click is the game's, as without Kiln, also when mods have <see cref="MapMenu"/> entries. Game client only. Since
/// mod API 0.2.29 (dev.32).</summary>
/// <remarks>
/// <para>Kiln picks nothing: a mod opts in. Two mods asking for different triggers: the newer
/// <see cref="Rebind"/> wins while it is held, and kiln.log names the winner and whom it overrode
/// (<see cref="Trigger"/>, <see cref="SetBy"/>).</para>
/// <para>Threads: <see cref="Opening"/> runs on the game's window thread at the press, before the game sees it (as a
/// <see cref="KeyInput.Listen"/> listener does): keep it short and call no game services from it. A handler that throws is
/// logged under its mod and does not cancel; five throws in a row remove it. <see cref="Rebind"/>, <see cref="Trigger"/>
/// and <see cref="SetBy"/> any thread.</para>
/// <para>Needs <c>map.clicks</c> (Kiln's press listener); without it the game keeps every click.</para>
/// </remarks>
/// <example><code>
/// // the game's waypoint menu on Shift+right-click, Kiln's menu (this mod's entries) on a plain right-click
/// MapGameMenu.Rebind(MapTrigger.RightClickWith(KeyMods.Shift));
/// MapMenu.Add(new MapMenuEntry("Teleport here") { Scope = MapScope.Ground, Action = "teleport-here" });
/// </code></example>
[ClientOnly]
public static class MapGameMenu
{
    internal const int FaultLimit = 5;

    /// <summary>A handler slower than this on the window thread is logged (once per handler).</summary>
    internal const double SlowMs = 4;

    internal sealed class Binding
    {
        public required MapTrigger Trigger;
        public required string ModId;
        public ModContext? Owner;
        public long Seq;
    }

    private sealed class Handler(Action<MapGameMenuOpening> fn, ModContext? owner, string? modId)
    {
        public readonly Action<MapGameMenuOpening> Fn = fn;
        public readonly ModContext? Owner = owner;
        public readonly string? ModId = modId;
        public int Faults;
        public bool ToldSlow;
    }

    private static readonly object Lock = new();
    private static Binding[] _bindings = [];
    private static Handler[] _opening = [];

    /// <summary>Tests: the rebindings and Opening handlers held now.</summary>
    internal static int BindingCount => _bindings.Length;
    internal static int OpeningCount => _opening.Length;
    private static long _seq;
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static volatile Binding? _winner;

    /// <summary>The trigger the game's map menu opens on now, or null: no mod asked, the game gets every right-click as
    /// without Kiln.</summary>
    [AnyThread]
    public static MapTrigger? Trigger => _winner?.Trigger;

    /// <summary>The id of the mod whose trigger applies now (<see cref="Trigger"/>), or null.</summary>
    [AnyThread]
    public static string? SetBy => _winner?.ModId;

    /// <summary>Moves the game's map menu to <paramref name="trigger"/> for as long as the returned binding is held (and the
    /// mod is loaded): a right-click that is not the trigger never reaches the game on the map; the trigger's press does,
    /// unchanged. Later wins: a newer binding of any mod replaces this one's effect until it goes (kiln.log says who won).
    /// <see cref="MapTrigger.Never"/> keeps every right-click on the map from the game.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="trigger"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code, or the mod is unloading.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MapGameMenuBinding Rebind(MapTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        MapGameMenuBinding Late() => new(trigger, false, "the calling mod has unloaded (a late call), so nothing was rebound");
        if (MapMenuModel.Caller("Rebind", Assembly.GetCallingAssembly(), "MapGameMenu") is not { } who) return Late();
        var b = new Binding { Trigger = trigger, ModId = who.Id, Owner = who.Mod };
        lock (Lock)
        {
            if (!Watch(who.Mod))
            {
                ModContext.LateCall("MapGameMenu.Rebind", who.Mod);
                return Late();
            }
            b.Seq = ++_seq;
            _bindings = [.. _bindings, b];
        }
        Changed();
        MapRuntime.EnsureClient();
        return new MapGameMenuBinding(trigger, true, null) { Entry = b };
    }

    /// <summary>A press the game's map menu is about to get, on the visible map: the right button (with the modifiers of
    /// <see cref="Trigger"/>, or any while no mod rebound it). <see cref="MapGameMenuOpening.Cancel"/> keeps the press from
    /// the game. Runs on the game's window thread at the press (see the remarks). Owned by the subscribing mod (removed when
    /// it unloads). The game may still open nothing for a press it got (a click it does not take as a menu click).</summary>
    public static event Action<MapGameMenuOpening>? Opening
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        add
        {
            if (value is null) return;
            // a late += adds nothing; a live mod's own thread is that mod's, so its unload takes the handler out
            if (ModContext.TryCallerOrRetired("MapGameMenu.Opening", Assembly.GetCallingAssembly(), out var mod, value)) AddOpening(value, mod);
        }
        remove
        {
            if (value is null) return;
            lock (Lock)
            {
                var i = Array.FindLastIndex(_opening, h => h.Fn == value);
                if (i >= 0) _opening = _opening.Where((_, k) => k != i).ToArray();
            }
        }
    }

    /// <summary>Opening's += once its caller is known. The throw is the retired instance's own call only: a mod that went since
    /// its lookup, on a thread of its own, adds nothing (<see cref="Watch"/> refuses it).</summary>
    internal static void AddOpening(Action<MapGameMenuOpening> handler, ModContext? mod)
    {
        if (mod is { Alive: false } && ModContext.RunsHere(mod)) throw new InvalidOperationException("MapGameMenu.Opening: the mod is unloading");
        var id = mod?.Info.Id ?? MapMenuModel.TestCaller?.Id;
        lock (Lock)
        {
            if (!Watch(mod))
            {
                ModContext.LateCall("MapGameMenu.Opening", mod);
                return;
            }
            _opening = [.. _opening, new Handler(handler, mod, id)];
        }
        MapRuntime.EnsureClient();
    }

    // under Lock, before an entry is added: false when the mod went since the caller check (no cleanup would run for it)
    private static bool Watch(ModContext? mod)
    {
        if (mod is null) return true;
        if (Watched.Contains(mod)) return !mod.Gone;
        if (!mod.TryOnRetiring(() => RemoveOwnedBy(mod))) return false;
        Watched.Add(mod);
        return true;
    }

    internal static void Remove(Binding b)
    {
        lock (Lock) _bindings = _bindings.Where(x => !ReferenceEquals(x, b)).ToArray();
        Changed();
    }

    private static void RemoveOwnedBy(ModContext mod)
    {
        lock (Lock)
        {
            _bindings = _bindings.Where(x => !ReferenceEquals(x.Owner, mod)).ToArray();
            _opening = _opening.Where(h => !ReferenceEquals(h.Owner, mod)).ToArray();
            Watched.Remove(mod);
        }
        Changed();
    }

    /// <summary>The newest binding wins; a change of the winner is logged with the mod it overrides.</summary>
    private static void Changed()
    {
        Binding? before, now, overridden;
        lock (Lock)
        {
            before = _winner;
            now = _bindings.Length > 0 ? _bindings[^1] : null;
            overridden = _bindings.Length > 1 ? _bindings[^2] : null;
            _winner = now;
        }
        if (ReferenceEquals(before, now)) return;
        if (now is null)
        {
            MapCalls.Log(LogLevel.Info, "the game's map menu is the game's again: every right-click on the map reaches it");
            return;
        }
        var over = overridden is null ? "" : $"; it overrides {overridden.ModId}'s {overridden.Trigger} (later wins)";
        MapCalls.Log(overridden is null || overridden.Trigger == now.Trigger ? LogLevel.Info : LogLevel.Warn,
            $"the game's map menu opens on {now.Trigger} now ({now.ModId}{over})");
    }

    /// <summary>The press decision (window thread): whether the game gets a press on the visible map, and whether Kiln's
    /// menu takes it. Only the right button is ever kept from the game. The game's trigger gets <see cref="Opening"/>
    /// first; Kiln's menu takes a plain right-click the game does not get where <paramref name="kilnApplies"/>. While no
    /// mod here moved the game's menu, the server's trigger for Kiln's menu (<see cref="MapMenu.ServerTrigger"/>, since
    /// 0.2.0-dev.32.17) takes its press from the game where <paramref name="kilnApplies"/>; elsewhere that press is the
    /// game's as before.</summary>
    internal static (bool GameGets, bool KilnMenu) Decide(MapClick click, bool kilnApplies)
    {
        if (click.Button != MapButton.Right) return (true, false);
        var trigger = _winner?.Trigger;
        if (trigger is null && kilnApplies && MapOfferClient.Trigger is { } server && server.Matches(click.Button, click.Mods))
            return (false, true);
        var isTrigger = trigger is null || trigger.Matches(click.Button, click.Mods);
        var gameGets = isTrigger && !RaiseOpening(click);
        return (gameGets, !gameGets && click.Mods == KeyMods.None && kilnApplies);
    }

    /// <summary>Raises <see cref="Opening"/> (every handler, each as its mod, guarded); true when one cancelled.</summary>
    private static bool RaiseOpening(MapClick click)
    {
        Handler[] handlers;
        lock (Lock) handlers = _opening;
        if (handlers.Length == 0) return false;
        var e = new MapGameMenuOpening(click);
        foreach (var h in handlers)
        {
            e.Caller = h.ModId;
            var sw = Stopwatch.StartNew();
            var ok = MapCalls.Invoke(h.Owner, () => h.Fn(e), "a MapGameMenu.Opening handler", h.ModId, skipUnavailable: true);
            var ms = sw.Elapsed.TotalMilliseconds;
            if (ok) h.Faults = 0;
            else if (++h.Faults >= FaultLimit)
            {
                MapCalls.Log(LogLevel.Error, $"{h.ModId ?? "a mod"}: a MapGameMenu.Opening handler failed {FaultLimit} times in a row: it was removed");
                lock (Lock) _opening = _opening.Where(x => !ReferenceEquals(x, h)).ToArray();
            }
            if (ms > SlowMs && !h.ToldSlow)
            {
                h.ToldSlow = true;
                MapCalls.Log(LogLevel.Warn, $"{h.ModId ?? "a mod"}: a MapGameMenu.Opening handler took {ms:0.0} ms on the game's window thread (keep it short)");
            }
        }
        return e.Cancelled;
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _bindings = [];
            _opening = [];
            _seq = 0;
            Watched.Clear();
            _winner = null;
        }
    }
}
