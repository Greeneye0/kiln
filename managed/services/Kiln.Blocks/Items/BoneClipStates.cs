// SPDX-License-Identifier: MIT
// The while of the boneClips blocks: the server plays such a clip on a player who is in its state and stops it after. Only a
// change is acted on, so a mod that stops the clip in between is not undone until the player enters the state again.
namespace Kiln;


internal static class BoneClipStates
{
    /// <summary>A null state is <c>"always"</c>.</summary>
    private sealed record While(string Mod, string Clip, PlayerStateId? State);

    private static readonly object Gate = new();
    private static readonly List<While> Entries = new();
    // what was last done for a character and a clip
    private static readonly Dictionary<(uint Entity, string Clip), bool> Held = new();
    private static IDisposable? _states, _sweep, _left;
    private static int _epoch;
    private static bool _toldNoStates;

    internal static Func<bool> ServerSide = DefaultServerSide;
    internal static Func<IReadOnlyList<EntityId>> Roster = DefaultRoster;
    internal static Func<EntityId, PlayerStateId, bool?> Check = DefaultCheck;

    private static bool DefaultServerSide() => Client.IsDedicatedServer || Client.IsHosting;
    private static IReadOnlyList<EntityId> DefaultRoster() =>
        Players.Available ? Players.All.Where(p => p.InGame && !p.Entity.IsNone).Select(p => p.Entity).ToArray() : [];
    private static bool? DefaultCheck(EntityId who, PlayerStateId state) => PlayerStates.Check(who, state);

    public static void Add(string mod, string clip, PlayerStateId? state)
    {
        lock (Gate)
        {
            Entries.RemoveAll(e => e.Clip == clip);
            Entries.Add(new While(mod, clip, state));
        }
    }

    /// <summary>A mod is making its blocks again. Its clips stopped with the catalogue's entries.</summary>
    public static void Forget(string mod)
    {
        lock (Gate)
        {
            foreach (var e in Entries.Where(e => e.Mod == mod).ToList())
            {
                Entries.Remove(e);
                foreach (var key in Held.Keys.Where(k => k.Clip == e.Clip).ToList()) Held.Remove(key);
            }
        }
    }

    /// <summary>Tests: forgets everything and puts the game's own questions back.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Entries.Clear();
            Held.Clear();
            _toldNoStates = false;
        }
        ServerSide = DefaultServerSide;
        Roster = DefaultRoster;
        Check = DefaultCheck;
    }

    /// <summary>From the service's own tick, so that the subscription is the service's: a mod's would end with the mod.</summary>
    public static void Subscribe()
    {
        lock (Gate)
        {
            if (Entries.Count == 0)
            {
                // the last one is gone (its mod unloaded): nobody asks any more
                _states?.Dispose();
                _sweep?.Dispose();
                _left?.Dispose();
                _states = _sweep = _left = null;
                return;
            }
            if (!ServerSide()) return;
            // the next player gets the same entity: theirs starts again
            if (Players.Available) _left ??= Events.On<PlayerLeftEvent>(e => Left(e.Player.Entity), EventPriority.Monitor);
            if (Entries.Any(e => e.State != null))
            {
                if (PlayerStates.Available) _states ??= Events.On<PlayerStateChangedEvent>(e => OnState(e.Player.Entity, e.State, e.Entered));
                else if (!_toldNoStates)
                {
                    _toldNoStates = true;
                    BlocksBridge.Log(LogLevel.Warn, "blocks: kiln.playerstate isn't here, so bone clips with a \"while\" on a state don't start by themselves");
                }
            }
            _sweep ??= BlocksBridge.AddTick("kiln blocks bone clips", step =>
            {
                // the events say what changes; who joins in a state, and "always", are found here
                if (step % 25 == 11 && ServerSide()) Sweep();
            });
        }
    }

    /// <summary>A player left: what was done for them says nothing about the next one with that entity.</summary>
    internal static void Left(EntityId who)
    {
        lock (Gate)
            foreach (var key in Held.Keys.Where(k => k.Entity == who.Value).ToList()) Held.Remove(key);
    }

    internal static void OnState(EntityId who, PlayerStateId state, bool entered)
    {
        While[] mine;
        lock (Gate) mine = Entries.Where(e => e.State == state).ToArray();
        foreach (var w in mine) Do(w, who, entered);
    }

    internal static void Sweep()
    {
        While[] entries;
        lock (Gate) entries = Entries.ToArray();
        if (entries.Length == 0) return;
        foreach (var who in Roster())
            foreach (var w in entries)
                if ((w.State is { } state ? Check(who, state) : true) is { } on) Do(w, who, on);
    }

    private static void Do(While w, EntityId who, bool on)
    {
        if (BoneCatalog.FindClip(w.Clip) is not { } clip) return;
        bool? was;
        lock (Gate)
        {
            // a new world: nothing plays any more, whatever was started before
            if (_epoch != BoneRuntime.Epoch)
            {
                _epoch = BoneRuntime.Epoch;
                Held.Clear();
            }
            was = Held.TryGetValue((who.Value, w.Clip), out var h) ? h : null;
        }
        if (was == on) return;
        // never started by this: there is nothing of ours to stop (a mod's own Play stays)
        if (on)
        {
            if (!BoneRuntime.StartClip(who, clip, null)) return;
        }
        else if (was == true) BoneRuntime.StopClip(who, clip, null);
        lock (Gate) Held[(who.Value, w.Clip)] = on;
    }
}
