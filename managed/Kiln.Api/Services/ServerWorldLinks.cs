// SPDX-License-Identifier: MIT
// The native links behind event subscriptions, installed on the server world's thread (0.2.0-dev.32.37). A game client
// loads the mods in the main menu, on its UI thread, before any world: a subscription made in OnLoad there keeps its
// handler and its link waits here for the server world's next step (a hosted world's first one).
namespace Kiln;

/// <summary>
/// Where an event subscription's native link goes in. Combat.OnRelease, OnCost, OnRegen and OnDamageCalculated, SpellEvents
/// and Kiln.Abilities' native attachments and natives (Natives.Attach, Wrap, Register, RegisterSync, Abilities.OnDamage, a
/// mod's [ImpactNative] methods) hand a dispatcher, an attachment or a native to a native service, which takes it only on
/// the server world's thread (the core's tick thread, <see cref="IKilnBackend.OnServerWorldThread"/>). A dedicated server
/// runs a mod's OnLoad and ticks there. A game client does not: it loads the mods in the main menu (the UI thread, no world
/// yet) and, while it is not hosting, steps them from the client world (the main thread). A subscription made there is not
/// refused: the handler is in at once, and the link waits here until the server world's thread runs <see cref="Run"/>: at
/// the first step of a world the client hosts, before any mod code of that step (Kiln.Host: before its task hops, before the
/// side "server" mods load and ServerStartingEvent, ModManager.StartHosting; Kiln's service tick runs it again before the
/// mods' Pre). The links go in in the order they waited, so the order mods subscribed in is kept.
/// <para>A joined game steps no server world: its links wait, harmlessly, until the player hosts one. The native services
/// keep a link for the process (none points at a world): it goes in once, stays through the menu and later worlds, and a
/// world's own state (its native registry, its programs) is the service's to renew.</para>
/// <para>A link a mod made waits as that mod's: when the mod unloads first it is dropped (its handler is not kept alive).
/// A link that cannot go in then is logged under the API's name (the service's status says why).</para>
/// </summary>
internal static class ServerWorldLinks
{
    private readonly record struct Link(string Api, Func<bool> Install, ModContext? Mod);

    private static readonly object Gate = new();
    private static List<Link> _waiting = [];
    private static volatile int _count;

    /// <summary>True on the server world's thread: a native service takes a link here.</summary>
    internal static bool Here => Backend.Current.OnServerWorldThread;

    /// <summary>True where a subscription keeps its handler and leaves its link waiting: Kiln runs the mods' code on this
    /// thread (<see cref="Game.IsTickThread"/>) but the server world does not step on it (a game client's main menu, its
    /// client world's step, a joined game).</summary>
    internal static bool MustWait => Game.IsTickThread && !Here;

    /// <summary>Links waiting for the server world's thread.</summary>
    internal static int Waiting => _count;

    /// <summary>Runs <paramref name="install"/> on the server world's thread at its next step, before any mod code of that
    /// step (in the order the links waited). The caller keeps its own "waiting" mark so a link waits once;
    /// <paramref name="install"/> checks again that a handler still wants it (the last one may have left meanwhile) and
    /// answers whether it put a link in (false: nothing wanted it). <paramref name="mod"/>: the mod whose handler the
    /// install holds; the link is dropped when that mod unloads first. Any thread.</summary>
    internal static void Wait(string api, Func<bool> install, ModContext? mod = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(api);
        ArgumentNullException.ThrowIfNull(install);
        if (mod is { Alive: false }) return;  // unloaded already: nothing of it goes in
        lock (Gate)
        {
            // the mod's first waiting link: its unload drops them all (a later one rides on the same watch)
            if (mod != null && (mod.Gone || !_waiting.Exists(l => ReferenceEquals(l.Mod, mod)) &&
                !mod.TryOnRetiring(() => Forget(mod)))) return;
            _waiting.Add(new Link(api, install, mod));
            _count = _waiting.Count;
        }
    }

    /// <summary>Drops the links <paramref name="mod"/> left waiting (it unloaded before a server world's step took them).
    /// Returns how many. Any thread.</summary>
    internal static int Forget(ModContext mod)
    {
        lock (Gate)
        {
            var n = _waiting.RemoveAll(l => ReferenceEquals(l.Mod, mod));
            _count = _waiting.Count;
            return n;
        }
    }

    /// <summary>On the server world's thread, the waiting links go in (Kiln.Host at a hosted world's first step, and Kiln's
    /// service tick every step). Elsewhere (the menu's UI frame, the client world) nothing happens.</summary>
    internal static void Run()
    {
        if (_count == 0 || !Here) return;
        List<Link> run;
        lock (Gate)
        {
            run = _waiting;
            _waiting = [];
            _count = 0;
        }
        var apis = new SortedSet<string>(StringComparer.Ordinal);
        var done = 0;
        foreach (var (api, install, mod) in run)
        {
            if (mod is { Alive: false }) continue;  // unloaded meanwhile (Forget raced with this step)
            try
            {
                if (!install()) continue;
                done++;
                apis.Add(api);
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"{api}: its link could not go in at the server world's step: {e.Message}");
            }
        }
        if (done > 0)
            Backend.Current.Log(0, LogLevel.Info, $"subscriptions: {done} link(s) made off the server world's thread went in at its step ({string.Join(", ", apis)})");
    }

    /// <summary>Tests: nothing waits.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            _waiting = [];
            _count = 0;
        }
    }
}
