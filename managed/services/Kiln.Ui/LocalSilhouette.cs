// SPDX-License-Identifier: MIT
// Ui.World.LocalSilhouette (api-appearance S, since 0.2.0-dev.33): a faint, tinted copy of the local player's animated pose that only this player
// sees while the body is hidden (to everyone, by ui.self_invisible or the game). The leases compose here, in load order. The pass that would draw
// the top one is not in this build: kiln-ui reports ui.local_silhouette off (native/services/ui/local_silhouette_core.h) until the hidden body's
// evaluated pose and skin palette, and a mask drawn from them, are proved. Without a lease there is no extra pass. Nothing here writes the
// game's Hide, a state flag, a material or dissolve, and nothing is sent over the network: the silhouette is this client's presentation only.
namespace Kiln;

public static partial class Ui
{
    public static partial class World
    {
        /// <summary>The capability row of <see cref="LocalSilhouette"/>. Off on this build (reason policy): Kiln has not yet proved where
        /// the game keeps the hidden local body's evaluated pose and skin palette, or a way to draw a material-independent mask from them
        /// without touching the game's Hide, materials or dissolve. On a dedicated server it is off as wrong-side. Since 0.2.0-dev.33.</summary>
        public const string LocalSilhouetteCapability = "ui.local_silhouette";

        /// <summary>Shows this player a faint silhouette of their own character's animated pose, tinted <paramref name="tint"/>,
        /// while the body is hidden (for example by an invisibility effect). Only this player sees it: other players, the server
        /// and the game's Hide are not touched, and nothing is sent. It lasts until you dispose the handle, your mod unloads or
        /// the client world ends (a new hosted or joined game). Several leases compose in the mods' load order, the newest
        /// first within a mod: the top one draws, and disposing it shows the one below. Without a lease nothing extra is drawn.
        /// Client only. Since 0.2.0-dev.33.</summary>
        /// <param name="tint">The silhouette's colour; its alpha is how strong it is (1 to 255).</param>
        /// <returns>The lease: dispose it to take this silhouette away. Disposing twice does nothing.</returns>
        /// <exception cref="ArgumentException"><paramref name="tint"/> has alpha 0 (it would never show).</exception>
        /// <exception cref="KilnUnavailableException">The row <see cref="LocalSilhouetteCapability"/> is off: on this build, always
        /// (the exception names the row and its reason).</exception>
        /// <exception cref="InvalidOperationException">Your mod is unloading.</exception>
        [ClientOnly, AnyThread, RequiresCapability(LocalSilhouetteCapability)]
        public static IDisposable LocalSilhouette(Color tint) => LocalSilhouettes.Add(tint);
    }
}

/// <summary>The local silhouette's leases, in the order they compose: by the owning mod's load order (Kiln's own first), then by
/// creation. The last one live in the current client world is the one drawn.</summary>
internal static class LocalSilhouettes
{
    private static readonly List<Lease> Stack = [];
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static long _next;

    // Seams for tests: whether the row is on (RequireCapability's check), the client world, and a mod's load index.
    internal static Action<string> Require = UiValueBridge.RequireCapability;
    internal static Func<uint> World = ClientWorld;
    internal static Func<ModContext?, int> LoadIndex = LoadIndexOf;

    private static uint ClientWorld() => Client.ClientWorldSession;

    private static int LoadIndexOf(ModContext? mod)
    {
        if (mod is null) return -1;  // Kiln's own first, as pacing orders handlers
        try { return Mods.Get(mod.Info.Id) is { LoadIndex: >= 0 } e ? e.LoadIndex : int.MaxValue; }
        catch (Exception) { return int.MaxValue; }
    }

    internal sealed class Lease(ModContext? mod, Color tint, int loadIndex, long order, uint world) : IDisposable
    {
        internal ModContext? Mod { get; } = mod;
        internal Color Tint { get; } = tint;
        internal int LoadIndex { get; } = loadIndex;
        internal long Order { get; } = order;
        internal uint World { get; } = world;
        internal bool Ended { get; private set; }

        internal void End() => Ended = true;

        public void Dispose() => Remove(this);
    }

    internal static IDisposable Add(Color tint)
    {
        if (tint.A == 0) throw new ArgumentException("the silhouette's tint has alpha 0 (it would never show)", nameof(tint));
        Require(Ui.World.LocalSilhouetteCapability);
        var mod = UiModCalls.Caller;
        UiModCalls.RequireAlive(mod);
        var lease = new Lease(mod, tint, LoadIndex(mod), Interlocked.Increment(ref _next), World());
        lock (Stack)
        {
            var at = Stack.FindLastIndex(l => l.LoadIndex <= lease.LoadIndex) + 1;  // after every lease of a mod loaded no later
            Stack.Insert(at, lease);
        }
        Watch(mod);
        if (mod is { Alive: false }) lease.Dispose();  // it unloaded in between
        return lease;
    }

    /// <summary>The tint drawn now: the top lease of the current client world, or null for no extra pass. Leases of an earlier
    /// world end here.</summary>
    internal static Color? Top
    {
        get
        {
            var world = World();
            lock (Stack)
            {
                for (var i = Stack.Count - 1; i >= 0; i--)
                    if (Stack[i].World != world)
                    {
                        Stack[i].End();
                        Stack.RemoveAt(i);
                    }
                return Stack.Count == 0 ? null : Stack[^1].Tint;
            }
        }
    }

    private static void Remove(Lease lease)
    {
        lock (Stack)
        {
            lease.End();
            Stack.Remove(lease);
        }
    }

    /// <summary>Ends every lease of <paramref name="mod"/>. Never throws.</summary>
    internal static void ClearOf(ModContext? mod)
    {
        lock (Stack)
            for (var i = Stack.Count - 1; i >= 0; i--)
                if (ReferenceEquals(Stack[i].Mod, mod))
                {
                    Stack[i].End();
                    Stack.RemoveAt(i);
                }
    }

    private static void Watch(ModContext? mod)
    {
        if (mod is null) return;
        lock (Watched)
            if (!Watched.Add(mod)) return;
        mod.Retiring += () =>
        {
            ClearOf(mod);
            lock (Watched) Watched.Remove(mod);
        };
    }

    /// <summary>Leases held now, in composing order (tests).</summary>
    internal static Lease[] Leases
    {
        get { lock (Stack) return [.. Stack]; }
    }

    internal static void ResetForTests()
    {
        lock (Stack) Stack.Clear();
        lock (Watched) Watched.Clear();
        Require = UiValueBridge.RequireCapability;
        World = ClientWorld;
        LoadIndex = LoadIndexOf;
    }
}
