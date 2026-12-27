// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>One Shroud Root's patch in the running world. See <see cref="ShroudPatches.Read"/>.</summary>
public sealed class ShroudPatch
{
    internal ShroudPatch(ShroudRoot root, bool game, string? owner, bool? held, bool? mine)
    {
        Root = root;
        GameCleared = game;
        Cleared = held ?? game;
        ModId = owner;
        MyChoice = mine;
    }

    /// <summary>The root whose destruction clears this patch.</summary>
    public ShroudRoot Root { get; }
    /// <summary>True while this patch is clear after applying mods' choices.</summary>
    public bool Cleared { get; }
    /// <summary>Whether the game itself currently clears this patch in this world.</summary>
    public bool GameCleared { get; }
    /// <summary>The mod whose choice applies, or null when the game decides.</summary>
    public string? ModId { get; }
    /// <summary>The caller's own choice, even if another wins. Null for no choice or an event snapshot.</summary>
    public bool? MyChoice { get; }
}

/// <summary>A root's patch cleared or returned in this world, or the game changed its own state under a hold.
/// Independent of character knowledge. The first observation is the baseline. Server tick thread.</summary>
public sealed class ShroudPatchChangedEvent : KilnEvent
{
    internal ShroudPatchChangedEvent(ShroudPatch before, ShroudPatch after) { Before = before; After = after; }
    /// <summary>The previous state of this patch.</summary>
    public ShroudPatch Before { get; }
    /// <summary>The new state, with the deciding mod if any.</summary>
    public ShroudPatch After { get; }
}

/// <summary>Read and hold the Shroud patches of <see cref="WorldProgress.ShroudRoots"/> by root id. Server tick thread.</summary>
public static class ShroudPatches
{
    private const string Key = "kiln.shroud.patches";
    private static readonly Dictionary<ModContext, Dictionary<string, bool>> Owners = [];
    private static readonly HashSet<ModContext> Watching = [];
    private static readonly HashSet<string> Unreadable = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static IDisposable? _tick;
    private static uint _session;
    private static bool _restore;
    // This world holds choices of a mod that isn't running. While it does, a new mod list is looked at.
    private static bool _waiting;
    private static IReadOnlyList<ModEntry>? _mods;
    private static readonly ShroudPatch?[] Last = new ShroudPatch?[ShroudMapping.Roots.Length];
    private static readonly uint[] Ids = ShroudMapping.Roots.Select(p => p.Patch).ToArray();
    private static Dictionary<int, (string Mod, bool Clear)> _effective = [];

    /// <summary>Read a root's patch by <see cref="ShroudRoot.Id"/>. Null for an unknown root, no current mapping
    /// or a retired caller. The game's own state can change while a mod keeps the patch clear.</summary>
    [TickThreadOnly]
    public static ShroudPatch? Read(string rootId)
    {
        if (!QuestsInternals.TryCaller("ShroudPatches.Read", out var mod)) return null;
        Services.RequireTickThread("ShroudPatches.Read");
        if (!Current() || Root(rootId) is not { } root) return null;
        if (mod != null && Adopt(mod)) Publish();
        int i = ShroudMapping.Index(root);
        if (i < 0) return null;
        Span<byte> game = stackalloc byte[1];
        return ShroudMapping.Read(_session, Ids.AsSpan(i, 1), game) ? Snapshot(root, i, game[0] != 0, mod) : null;
    }

    /// <summary>Keep a root's patch clear (true), bring back its Shroud (false), or withdraw this mod's choice
    /// (null). The first mod id in ordinal order wins. Each mod's choice is saved with the world and applies only
    /// while that mod runs. False if the caller, world data, root or mapping service is unavailable.</summary>
    [TickThreadOnly]
    public static bool Set(string rootId, bool? cleared)
    {
        if (!QuestsInternals.TryCaller("ShroudPatches.Set", out var mod) || mod == null) return false;
        Services.RequireTickThread("ShroudPatches.Set");
        if (!Current() || !Saves.Available || !Saves.WorldDataReady) return false;
        Adopt(mod);
        if (Unreadable.Contains(mod.Info.Id) || Root(rootId) is not { } root || ShroudMapping.Index(root) < 0 || !Watch(mod)) return false;
        Owners.TryGetValue(mod, out var old);
        var book = old == null ? new Dictionary<string, bool>() : new(old);
        if (cleared.HasValue) book[root.Id] = cleared.Value;
        else book.Remove(root.Id);
        Put(mod, book);
        if (!Publish())
        {
            Put(mod, old);
            return false;
        }
        try
        {
            if (book.Count == 0) WorldData.Remove(Key);
            else WorldData.Set(Key, book);
        }
        catch
        {
            Put(mod, old);
            Publish();
            throw;
        }
        return true;
    }

    private static ShroudRoot? Root(string id) => string.IsNullOrWhiteSpace(id) ? null : WorldProgress.ShroudRoot(id);

    private static void Put(ModContext mod, Dictionary<string, bool>? book)
    {
        if (book is { Count: > 0 }) Owners[mod] = book;
        else Owners.Remove(mod);
    }

    /// <summary>A mod loaded after the world brings its saved choices: with its first call at the latest, or the
    /// call would replace them. True when there were some.</summary>
    private static bool Adopt(ModContext mod) =>
        !Watching.Contains(mod) && !Unreadable.Contains(mod.Info.Id) && Saves.Available && Saves.WorldDataReady && Take(mod);

    private static bool Take(ModContext mod)
    {
        // WorldData.TryGet creates a live, watched bundle. Leave unrelated mods alone.
        if (SavesRuntime.Store.FindBundle("world/" + mod.Info.Id)?.Keys.ContainsKey(Key) != true) return false;
        var taken = false;
        try
        {
            QuestsInternals.RunAs(mod, () =>
            {
                if (WorldData.TryGet<Dictionary<string, bool>>(Key, out var book) && book.Count > 0 && Watch(mod))
                {
                    Put(mod, book);
                    taken = true;
                }
            });
        }
        catch (InvalidDataException ex)
        {
            if (Unreadable.Add(mod.Info.Id))
                QuestsInternals.Warn($"Shroud choices for {mod.Info.Id} left intact: {ex.Message}");
        }
        return taken;
    }

    private static bool Watch(ModContext mod)
    {
        if (Watching.Contains(mod)) return true;
        if (!QuestsInternals.OnRetiring(mod, () =>
            {
                Watching.Remove(mod);
                if (!Owners.Remove(mod)) return;
                (_waiting, _mods) = (true, Mods.All);
                Wake();
                if (!Publish())
                {
                    // Never retain the departing owner's list when a replacement was refused.
                    ShroudMapping.Replace(0, _session, []);
                    _effective.Clear();
                    ShroudSync.Send(new byte[Ids.Length]);
                }
            })) return false;
        return Watching.Add(mod);
    }

    internal static Dictionary<int, (string Mod, bool Clear)> Resolve(
        IEnumerable<(string Mod, Dictionary<string, bool> Choices)> mods, IReadOnlyList<ShroudRoot> roots)
    {
        Dictionary<int, (string, bool)> result = [];
        foreach (var (id, choices) in mods.OrderBy(m => m.Mod, StringComparer.Ordinal))
            foreach (var root in roots)
                if (choices.TryGetValue(root.Id, out bool choice))
                {
                    int i = ShroudMapping.Index(root);
                    if (i >= 0) result.TryAdd(i, (id, choice));
                }
        return result;
    }

    private static bool Publish()
    {
        if (_session == 0 || _session != Client.ServerWorldSession) return false;
        var next = Resolve(Owners.Select(o => (o.Key.Info.Id, o.Value)), Owners.Count == 0 ? [] : WorldProgress.ShroudRoots);
        byte[] votes = new byte[Ids.Length];
        foreach (var (i, v) in next) votes[i] = v.Clear ? (byte)2 : (byte)1;
        if (!ShroudMapping.Replace(0, _session, votes)) return false;
        _effective = next;
        ShroudSync.Send(votes);
        return true;
    }

    private static ShroudPatch Snapshot(ShroudRoot root, int i, bool game, ModContext? mod)
    {
        bool? mine = mod != null && Owners.TryGetValue(mod, out var book) && book.TryGetValue(root.Id, out var choice)
            ? choice : null;
        return _effective.TryGetValue(i, out var v) ? new(root, game, v.Mod, v.Clear, mine) : new(root, game, null, null, mine);
    }

    // The channel and world lifecycle belong to the service even if a mod triggers startup.
    internal static void Start() => QuestsInternals.RunAs(null, static () =>
    {
        ShroudSync.Start();
        Events.SubscriptionTypeAdded += static t => { if (t == typeof(ShroudPatchChangedEvent)) Wake(); };
        Events.On<WorldLoadedEvent>(static _ => Restore());
        Events.On<ServerStartedEvent>(static _ => Restore());
        Events.On<ModReloadedEvent>(static _ => Restore());
        Events.On<ServerStoppingEvent>(static _ => Stop());
        Restore();
    });

    internal static void Stop()
    {
        if (_session != 0) ShroudMapping.Replace(0, _session, []);
        _session = 0;
        _restore = _waiting = false;
        _mods = null;
        Owners.Clear();
        Unreadable.Clear();
        _effective.Clear();
        Array.Clear(Last);
        ShroudSync.Reset();
        lock (Gate) { _tick?.Dispose(); _tick = null; }
    }

    private static bool Current()
    {
        if (!Lifecycle.IsServerRunning || Client.ServerWorldSession == 0) return false;
        if (_session != Client.ServerWorldSession) Restore();
        return _session != 0 && _session == Client.ServerWorldSession;
    }

    private static void Restore()
    {
        if (!Lifecycle.IsServerRunning || Client.ServerWorldSession == 0) return;
        if (_session != Client.ServerWorldSession)
        {
            Stop();
            _session = Client.ServerWorldSession;
        }
        if (Saves.Available && Saves.WorldDataReady)
        {
            Owners.Clear();
            Unreadable.Clear();
            var mods = _mods = Mods.All;
            foreach (var entry in mods)
                if (entry.IsLoaded && entry.Info is { } info && ModContext.FindLive(info) is { } mod) Take(mod);
            _waiting = SavesRuntime.Store.BundlesWithPrefix("world/").Any(b => b.Keys.ContainsKey(Key) &&
                !mods.Any(m => m.IsLoaded && "world/" + m.Id == b.Scope));
            _restore = Owners.Count > 0 && !WorldProgress.PlacesReady;
            if (!_restore && (Owners.Count > 0 || _effective.Count > 0) && !Publish())
                QuestsInternals.Warn("Could not restore Shroud patch choices in this world.");
        }
        if (_restore || _waiting || Events.HasSubscribers<ShroudPatchChangedEvent>()) Wake();
    }

    private static void Wake()
    {
        lock (Gate) _tick ??= ServiceTick.Add("Shroud patches", Tick);
    }

    internal static bool Changed(ShroudPatch? before, ShroudPatch after) =>
        before != null && (before.Cleared != after.Cleared || before.GameCleared != after.GameCleared);

    private static void Tick(in TickInfo _)
    {
        if (_waiting && !ReferenceEquals(_mods, Mods.All)) Restore();
        if (_restore && (WorldProgress.PlacesReady || WorldIndex.PlacesState == WorldIndexState.Failed))
        {
            _restore = false;
            if (!WorldProgress.PlacesReady || !Publish())
                QuestsInternals.Warn("Could not restore Shroud patch choices in this world.");
        }
        lock (Gate)
        {
            if (!Events.HasSubscribers<ShroudPatchChangedEvent>())
            {
                Array.Clear(Last);
                if (!_restore && !_waiting) { _tick?.Dispose(); _tick = null; }
                return;
            }
        }
        if (!Current() || !WorldProgress.PlacesReady) return;
        uint session = _session;
        Span<byte> game = stackalloc byte[Ids.Length];
        if (!ShroudMapping.Read(session, Ids, game)) return;
        foreach (var root in WorldProgress.ShroudRoots)
        {
            int i = ShroudMapping.Index(root);
            if (i < 0) continue;
            var before = Last[i];
            if (before != null && before.GameCleared == (game[i] != 0) &&
                (_effective.TryGetValue(i, out var v) ? before.ModId == v.Mod && before.Cleared == v.Clear : before.ModId == null))
                continue;
            var after = Snapshot(root, i, game[i] != 0, null);
            Last[i] = after;
            if (Changed(before, after)) Events.Post(new ShroudPatchChangedEvent(before!, after));
            if (_session != session) break;
        }
    }
}
