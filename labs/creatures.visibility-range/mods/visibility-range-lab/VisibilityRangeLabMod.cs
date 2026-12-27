// SPDX-License-Identifier: MIT
// Lab probe for creatures.visibilityRange and CreatureBlock.VisibilityRange (world.relevance_range). It judges nothing: every part
// writes lines "KIND {json}" and ends with DONE, or with FAILED and why.
//
// How "a player gets it" is measured. A bot never acknowledges anything, and before a player's game has acknowledged the handshake the
// game sends it nothing but the handshake (docs/re/network.md, "Context"). So no lab with bots can see a creature being sent. What a
// lab can see is what comes before it, in two places:
//   decided  the outcome of the distance test, which the range changes: one bit per player for every entity, worked out anew each step.
//            Read where the game's test for the next step begins (world/RelevanceScalar, world/RelevanceAvx2): there the bits still are
//            what the step before ended with, Kiln's range included.
//   listed   the server's list per player that is filled from it. kiln.repl.net's peer_entities reads it (native/core/abi/services/
//            kiln_repl.h), as Kiln's own content sync does on every server. It shows a creature coming. For a bot it never shows one
//            going: a creature leaves the list when the player is told so, and a bot is told nothing.
// That the creature then arrives and is drawn needs a player's game.
//
// Parts (/vr PART): ready, registry, distance, own, reload, bytes, cost.
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registries;

namespace VisibilityRangeLab;

public sealed class VisibilityRangeLabMod : Mod
{
    private const string Ranged = "Enemy_Vukah_Melee", Plain = "Animal_Baby_T1_Goat", Borrowed = "Enemy_Scavenger_Melee01", OwnMod = "visibility-range-own";
    private const double Range = 300;
    // a level stretch of the first map's high ground, for a world without a lit spawn point in reach
    private static readonly WorldPosition Plateau = new(3024.25, 903.0, 1548.25);

    private readonly List<EntityId> _mine = [];
    private readonly List<RegistryChange> _ranges = [];
    private (double X, double Z) _way = (1, 0);  // from Ona to Bea, one metre long
    private string? _ownFolder;

    private void Say(string kind, JsonObject data) => Log.Info($"{kind} {data.ToJsonString()}");

    public override void OnLoad() => Commands.Register("vr", ctx =>
    {
        if (!ctx.Source.IsPlayer) { ctx.Reply("for a player"); return; }
        var part = ctx.Args.Count > 0 ? ctx.Args[0] : "";
        _ = Part(part, ctx.Source.Player);
        ctx.Reply("started");
    }, CommandPermission.Everyone, "ready|registry|distance|own|reload|bytes|cost", "lab: how far a creature is sent");

    public override void OnUnload()
    {
        Unwatch();
        CleanUp();
    }

    private async Task Part(string part, EntityId ona)
    {
        try
        {
            switch (part)
            {
                case "ready": await Ready(ona); break;
                case "registry": await Registry(ona); break;
                case "distance": await Distance(ona); break;
                case "own": await Own(ona); break;
                case "reload": await Reload(ona); break;
                case "cost": await Cost(ona); break;
                case "bytes": await Bytes(ona); break;
                default: throw new InvalidOperationException($"no part \"{part}\"");
            }
            Unwatch();
            CleanUp();
            Log.Info("DONE");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Unwatch();
            CleanUp();
            Say("FAILED", new JsonObject { ["part"] = part, ["why"] = $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}" });
        }
    }

    private void CleanUp()
    {
        foreach (var e in _mine)
            try { if (World.Exists(e)) Spawn.Destroy(e); } catch (Exception) { /* the world may be stopping */ }
        _mine.Clear();
        for (var i = _ranges.Count - 1; i >= 0; i--)
            try { _ranges[i].Revert(); } catch (Exception) { /* taken back already, or the world is stopping */ }
        _ranges.Clear();
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    // ---- places ----

    private static double Flat(WorldPosition a, WorldPosition b) => double.Hypot(a.X - b.X, a.Z - b.Z);

    private static WorldPosition At(EntityId e) => World.Position(e) ?? throw new InvalidOperationException($"{e} has no position");

    // a bot plays under the scenario's name with "Lab " before it
    private static EntityId Player(string name) =>
        Players.Find("Lab " + name)?.Entity ?? throw new InvalidOperationException($"no player Lab {name}; there are {string.Join(", ", Players.All.Select(p => p.Name))}");

    private static IEnumerable<WorldPosition> SpawnPoints(byte kind) => World.Find("PlayerSpawnPoint")
        .Where(e => World.TryRead<byte>(e, "PlayerSpawnPoint", out var k) && k == kind)
        .Select(e => World.Position(e)).Where(p => p is not null).Select(p => p!.Value);

    // The other mod's creature has a range too, so while it is loaded the hooks are in: it is there for its own parts only.
    private async Task OwnModIs(bool loaded)
    {
        _ownFolder ??= Path.GetFileName(Mods.Get(OwnMod)?.Directory ?? throw new InvalidOperationException($"{OwnMod} is not in this start"));
        if (Mods.IsLoaded(OwnMod) == loaded) return;
        var did = loaded ? await Mods.LoadAsync(_ownFolder) : await Mods.UnloadAsync(OwnMod);
        if (!did.Ok) throw new InvalidOperationException($"{OwnMod} did not {(loaded ? "load" : "unload")}: {did.Message}");
        await Steps(30);
    }

    // Ona goes out of the first cave to open ground, Cal beside them, Bea about 300 m away on whatever side has ground.
    private async Task Ready(EntityId ona)
    {
        await OwnModIs(loaded: false);
        var start = At(ona);
        var vault = SpawnPoints(0).OrderBy(p => p.X).FirstOrDefault();
        var anchor = vault == default ? start : vault;
        var lit = SpawnPoints(1).Where(p => Flat(p, anchor) > 400).OrderBy(p => Flat(p, anchor)).FirstOrDefault();
        var open = lit == default ? Plateau : lit with { X = lit.X + 12 };
        var went = await Teleport.To(ona, open, new TeleportOptions { FindGround = true });
        await Steps(120);
        await Rests(ona);
        var home = At(ona);
        var cal = Player("Cal");
        var calWent = await Teleport.To(cal, home with { X = home.X + 3 }, new TeleportOptions { FindGround = true });

        var bea = Player("Bea");
        var tries = new JsonArray();
        var ok = false;
        for (var i = 0; i < 8 && !ok; i++)
        {
            var (z, x) = Math.SinCos(i * Math.PI / 4);
            // 40 m to the side of the line, so that nothing on the line at 290 or 310 m goes for Bea
            var to = new WorldPosition(home.X + x * 300 - z * 40, home.Y, home.Z + z * 300 + x * 40);
            if (await Floor(to, 20) is not { } floor) { tries.Add($"{i * 45} deg: no ground"); continue; }
            var r = await Teleport.To(bea, to with { Y = floor + 0.5 }, new TeleportOptions { FindGround = true });
            var stands = await Rests(bea);
            var off = Flat(At(bea), to);
            tries.Add($"{i * 45} deg: {r.Status} {r.Reason}, {off:0.0} m off, {(stands ? "stands" : "does not stand")}");
            if (r.Ok && stands && off < 5) { ok = true; _way = (x, z); }
        }
        await Rests(cal);
        var beaAt = At(bea);
        Say("PLACES", new JsonObject
        {
            ["ona_moved"] = went.Ok, ["cal_moved"] = calWent.Ok, ["bea_moved"] = ok, ["tries"] = tries,
            ["home"] = $"{home.X:0.0} {home.Y:0.0} {home.Z:0.0}", ["bea_at"] = $"{beaAt.X:0.0} {beaAt.Y:0.0} {beaAt.Z:0.0}",
            ["ona_to_bea"] = Math.Round(Flat(At(ona), At(bea)), 1), ["ona_to_cal"] = Math.Round(Flat(At(ona), At(cal)), 1),
        });
    }

    // The highest ground at this place within 80 m of the height asked for. The terrain is loaded first: a player who is put where none is
    // loaded yet falls through it.
    private static async Task<double?> Floor(WorldPosition near, double around)
    {
        await Build.Load(Build.BoxAround(near, around, 80, around));
        var box = Build.BoxAround(near, 0.1, 80, 0.1);
        if (!Build.TryRead(box, out var cells) || cells is not { Length: > 0 }) return null;
        var top = Array.FindLastIndex(cells, c => !c.IsAir);
        return top < 0 ? null : Build.CornerOf(new CellPos(box.X, box.Y + top / (box.SizeX * box.SizeZ), box.Z)).Y + Build.Grid!.CellSize;
    }

    // Waits until the player has stood still for a third of a second, ten seconds at most.
    private async Task<bool> Rests(EntityId player)
    {
        var last = At(player);
        for (int i = 0, still = 0; i < 600; i++)
        {
            await Steps(1);
            if (!World.Exists(player)) return false;
            var now = At(player);
            still = now.DistanceTo(last) < 0.01 ? still + 1 : 0;
            last = now;
            if (still >= 20) return true;
        }
        return false;
    }

    // A place so far from there on the way to Bea, on its ground: the land between the two is not level. Without ground, at the same height.
    private async Task<WorldPosition> Along(WorldPosition start, double metres, double side)
    {
        var at = start with { X = start.X + _way.X * metres - _way.Z * side, Z = start.Z + _way.Z * metres + _way.X * side };
        return at with { Y = (await Floor(at, 4) ?? start.Y + 2) + 0.5 };
    }

    // ---- what is relevant to whom ----

    // kiln.repl.net's table as far as peer_entities (kiln_repl.h, KilnReplNetApi v1)
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ReplNetHead
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<uint> Capabilities;
        public void* Remove, Track;
        public delegate* unmanaged[Cdecl]<uint, PeerEntity*, uint, uint*, int> PeerEntities;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PeerEntity
    {
        public uint Entity, CreateTick, Acked;
    }

    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type ReplNet = typeof(Replication).Assembly.GetType("Kiln.ReplNetNative", throwOnError: true)!;
    private static readonly Type Net = typeof(Network).Assembly.GetType("Kiln.NetNative", throwOnError: true)!;

    private static unsafe HashSet<uint> RelevantTo(EntityId player)
    {
        var p = Players.Find(player) ?? throw new InvalidOperationException($"{player} is no player");
        var peer = Players.Diagnostics.RawSlot(p.Slot)?.Peer ?? throw new InvalidOperationException($"{p.Name}: no peer");
        var boxed = ReplNet.GetProperty("T", Any)!.GetValue(null);
        var t = boxed is null ? null : (ReplNetHead*)Pointer.Unbox(boxed);
        if (t == null) throw new InvalidOperationException("kiln.repl.net is not here");
        var buffer = new PeerEntity[4096];
        while (true)
        {
            uint n = 0;
            int rc;
            fixed (PeerEntity* b = buffer) rc = t->PeerEntities(peer, b, (uint)buffer.Length, &n);
            if (rc == 0) return buffer.Take((int)n).Select(e => e.Entity).ToHashSet();
            if (n <= buffer.Length) throw new InvalidOperationException($"peer_entities({p.Name}, 0x{peer:x}) answered {rc}");
            buffer = new PeerEntity[n + 256];
        }
    }

    private static int Withheld(EntityId e) => (int)Net.GetMethod("EntityWithheld", Any)!.Invoke(null, [e.Value])!;

    private static ulong WithheldSoFar()
    {
        var gate = Net.GetMethod("ReadGate", Any)!.Invoke(null, null)!;
        return (ulong)gate.GetType().GetField("WithheldEntities")!.GetValue(gate)!;
    }

    /// <summary>What the distance test says about some creatures and one player. The game's worker threads write it.</summary>
    private sealed class Watch(uint[] ids, int slot)
    {
        public readonly uint[] Ids = ids;
        public readonly int Bit = 1 << slot;  // set: not relevant to the player
        public readonly int[] Times = new int[ids.Length], Mask = new int[ids.Length];
        public readonly bool[] Ever = new bool[ids.Length];
    }

    private volatile Watch? _watch;
    private long _tests;  // how often the game asked its distance test while this mod watched it
    private readonly List<HookHandle> _eyes = [];

    // Both ways the game has to work the test out: an entity goes through one or the other.
    private async Task WatchThem(EntityId player, IEnumerable<Put> puts)
    {
        var p = Players.Find(player) ?? throw new InvalidOperationException($"{player} is no player");
        _watch = new Watch([.. puts.Select(x => x.Entity.Value)], p.Slot);
        if (_eyes.Count > 0) return;
        _eyes.Add(Hooks.Mid("world/RelevanceScalar", Decided));
        _eyes.Add(Hooks.Mid("world/RelevanceAvx2", Decided));
        for (var i = 0; i < 60 && _eyes.Any(h => h.State == HookRegistrationState.Pending); i++) await Steps(1);
        if (_eyes.FirstOrDefault(h => h.State != HookRegistrationState.Installed) is { } not)
            throw new InvalidOperationException($"the distance test cannot be watched: {not.State} {not.Reason}");
    }

    private void Unwatch()
    {
        _watch = null;
        foreach (var h in _eyes) h.Dispose();
        _eyes.Clear();
    }

    // rcx: the entity's record, its id first; rdx: its bits, one per player, 0 where it is relevant (relevance_range_core.h).
    private unsafe void Decided(ref Registers r)
    {
        Interlocked.Increment(ref _tests);
        if (_watch is not { } w) return;
        var i = w.Ids.AsSpan().IndexOf(*(uint*)r.Rcx);
        if (i < 0) return;
        int mask = *(ushort*)r.Rdx;
        // the first time may be before the first test of a creature that has just been made
        if (Interlocked.Increment(ref w.Times[i]) > 1 && (mask & w.Bit) == 0) w.Ever[i] = true;
        w.Mask[i] = mask;
    }

    // ---- creatures at a distance ----

    /// <summary>One creature that is watched: what it is, where it was put and which entity it is.</summary>
    private sealed class Put(string kind, int at, EntityId entity)
    {
        public string Kind => kind;
        public int At { get; set; } = at;
        public EntityId Entity => entity;
    }

    private async Task<Put> PutAt(string kind, EntityId ona, int metres, double side, Func<WorldPosition, Task<EntityId>> spawn)
    {
        var e = await spawn(await Along(At(ona), metres, side));
        _mine.Add(e);
        // A creature that fell or was fought is gone, and says nothing about the distance. It has its health some steps after it was made,
        // and an animal's young has none.
        for (var i = 0; i < 10 && !Combat.TryGetHealth(e, out _); i++) await Steps(1);
        if (Combat.TryGetHealth(e, out _)) Combat.SetInvulnerable(e);
        return new Put(kind, Math.Abs(metres), e);
    }

    private static readonly SpawnOptions Lab = new() { Flags = SpawnFlags.Transient, Tag = "visibility-range-lab" };

    private Task<Put> PutGame(string kind, string template, EntityId ona, int metres, double side) =>
        PutAt(kind, ona, metres, side, p => Spawn.Entity(template, p, 0, Lab));

    // it stays when its mod goes: the reload part looks at it then
    private Task<Put> PutOwn(string kind, CreatureHandle own, EntityId ona, int metres, double side) => PutAt(kind, ona, metres, side,
        p => own.Spawn(p, 0, new CreatureSpawnOptions { Flags = SpawnFlags.Transient, Tag = "visibility-range-lab", DespawnOnUnload = false }));

    // Watches them for `steps` steps and writes one ROW each: what was decided for Ona and whether their list had it, at the end and at any
    // time, and where it stood then.
    private async Task Look(string phase, EntityId ona, IReadOnlyCollection<Put> puts, int steps = 90)
    {
        await WatchThem(ona, puts);
        var watch = _watch!;
        var first = new Dictionary<uint, int>();
        HashSet<uint> now = [];
        for (var i = 0; i <= steps; i += 3)
        {
            now = RelevantTo(ona);
            foreach (var p in puts)
                if (now.Contains(p.Entity.Value)) first.TryAdd(p.Entity.Value, i);
            if (i < steps) await Steps(3);
        }
        var from = At(ona);
        foreach (var p in puts)
        {
            var exists = World.Exists(p.Entity);
            var range = exists ? World.GetEntityVisibilityRange(p.Entity) : null;
            var w = Array.IndexOf(watch.Ids, p.Entity.Value);
            var times = Volatile.Read(ref watch.Times[w]);
            Say("ROW", new JsonObject
            {
                ["phase"] = phase, ["kind"] = p.Kind, ["at"] = p.At, ["entity"] = p.Entity.Value, ["exists"] = exists, ["y"] = exists && World.Position(p.Entity) is { } h ? Math.Round(h.Y, 1) : null,
                ["dist"] = exists && World.Position(p.Entity) is { } q ? Math.Round(Flat(q, from), 1) : null,
                ["decided"] = times > 1 ? (watch.Mask[w] & watch.Bit) == 0 : null, ["decided_ever"] = times > 1 ? watch.Ever[w] : null, ["tests"] = times,
                ["listed"] = now.Contains(p.Entity.Value), ["listed_ever"] = first.ContainsKey(p.Entity.Value),
                ["after_steps"] = first.TryGetValue(p.Entity.Value, out var s) ? s : null,
                ["metres"] = range is { } r && float.IsFinite(r.EffectiveMeters) ? r.EffectiveMeters : null, ["source"] = range?.Source.ToString(),
            });
        }
    }

    private void Status(string when, Guid template)
    {
        var s = World.RelevanceRangeStatus;
        Say("STATUS", new JsonObject
        {
            ["when"] = when, ["available"] = s.Available, ["hooked"] = s.Hooked, ["faulted"] = s.Faulted, ["faults"] = s.Faults,
            ["templates"] = s.ActiveTemplates, ["entities"] = s.ActiveEntities, ["hits"] = s.ScalarHits + s.Avx2Hits, ["scalar"] = s.ScalarHits,
            ["avx2"] = s.Avx2Hits, ["scans"] = s.ObserverScans, ["template_metres"] = World.GetTemplateVisibilityRange(template), ["detail"] = s.Detail,
        });
    }

    // ---- the registry ----

    private static readonly RegistryId RangedId = RegistryId.Game(Ranged.ToLowerInvariant());

    private static Guid TemplateOf(string name) => Spawn.Lookup(name)?.Id ?? throw new InvalidOperationException($"no template {name}");

    private static double InRegistry()
    {
        double v = -1;
        DataRegistry.Read(view => v = view.Creatures[RangedId].VisibilityRange);
        return v;
    }

    private RegistryChange SetRange(double metres, string kind = Ranged)
    {
        var id = RegistryId.Game(kind.ToLowerInvariant());
        var c = DataRegistry.Change(view => view.Creatures[id].VisibilityRange = metres);
        if (!c.Result.Ok) throw new InvalidOperationException($"{kind}: creatures.visibilityRange = {metres}: {c.Result.Outcome} {c.Result.Reason}");
        _ranges.Add(c);  // a part that fails leaves no range behind
        return c;
    }

    private async Task Registry(EntityId ona)
    {
        var template = TemplateOf(Ranged);
        var probe = await PutGame("ranged", Ranged, ona, 60, 0);
        await Steps(10);

        void Read(string when, RegistryChange? change)
        {
            var s = World.RelevanceRangeStatus;
            var e = World.GetEntityVisibilityRange(probe.Entity);
            Say("REGISTRY", new JsonObject
            {
                ["when"] = when, ["outcome"] = change?.Result.Outcome.ToString(), ["reason"] = change?.Result.Reason,
                ["registry"] = InRegistry(), ["template"] = World.GetTemplateVisibilityRange(template),
                ["entity"] = e?.EffectiveMeters, ["entity_custom"] = e?.CustomMeters, ["source"] = e?.Source.ToString(),
                ["hooked"] = s.Hooked, ["templates"] = s.ActiveTemplates, ["faults"] = s.Faults,
            });
        }

        Read("before", null);
        var written = new List<RegistryChange>();
        foreach (var (when, metres) in new (string, double)[] { ("300", 300), ("123.5", 123.5), ("0", 0) })
        {
            var c = SetRange(metres);
            written.Add(c);
            await Steps(10);
            Read(when, c);
        }
        for (var i = written.Count - 1; i >= 0; i--) written[i].Revert();
        await Steps(10);
        Read("reverted", null);
    }

    // ---- a creature of the game at each distance ----

    private async Task Distance(EntityId ona)
    {
        var template = TemplateOf(Ranged);
        var ranged = new List<Put>();
        var plain = new List<Put>();
        foreach (var d in new[] { 60, 90, 150 }) ranged.Add(await PutGame("ranged", Ranged, ona, d, -3));
        foreach (var d in new[] { 60, 90, 110, 150 }) plain.Add(await PutGame("plain", Plain, ona, d, 3));
        Status("before", template);
        await Look("before", ona, [.. ranged, .. plain]);

        var on = SetRange(Range);
        foreach (var d in new[] { 250, 290, 310 }) ranged.Add(await PutGame("ranged", Ranged, ona, d, -3));
        // on the other side, with no player near them
        var alone = new List<Put>();
        foreach (var d in new[] { 250, 290 }) alone.Add(await PutGame("alone", Ranged, ona, -d, 0));
        Status("range-begins", template);
        await Look("range", ona, [.. ranged, .. plain, .. alone], 120);
        Status("range", template);

        var off = SetRange(0);
        ranged.Add(await PutGame("new", Ranged, ona, 150, -8));
        await Look("after", ona, [.. ranged, .. plain]);
        Status("after", template);
        off.Revert();
        on.Revert();

        // going can be seen at all: a creature that never had a range goes from 60 to 150 m
        await Move(ona, plain[0], 150, 12);
        await Look("moved", ona, [plain[0]]);
    }

    private async Task Move(EntityId ona, Put put, int metres, double side)
    {
        var moved = await Teleport.To(put.Entity, await Along(At(ona), metres, side));
        if (!moved.Ok) throw new InvalidOperationException($"{put.Kind} from {put.At} to {metres} m: {moved.Status} {moved.Reason}");
        put.At = metres;
    }

    // ---- the creatures of a mod ----

    private static CreatureHandle OwnCreature(string block) =>
        Blocks.Find(block, OwnMod) as CreatureHandle ?? throw new InvalidOperationException($"{OwnMod} has no creature {block}");

    private async Task<bool> OwnRangeIs(Guid template, double metres, int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            if (Math.Abs(World.GetTemplateVisibilityRange(template) - metres) < 0.01) return true;
            await Steps(1);
        }
        return false;
    }

    // The game knows the template of a mod's creature some steps after the mod is there.
    private async Task<CreatureHandle> OwnReady(string block)
    {
        var own = OwnCreature(block);
        for (var i = 0; i < 900; i += 5)
        {
            if (Spawn.Template(own.Guid) is { LoadedByGame: true }) return own;
            await Steps(5);
        }
        throw new InvalidOperationException($"the game does not know {block}'s template {own.Template} after 900 steps");
    }

    private async Task Own(EntityId ona)
    {
        await OwnModIs(loaded: true);
        CreatureHandle far = await OwnReady("far-walker"), near = await OwnReady("near-walker");
        var set = await OwnRangeIs(far.Guid, Range, 900);
        var before = WithheldSoFar();
        var puts = new List<Put>();
        foreach (var d in new[] { 60, 150, 250, 290, 310 }) puts.Add(await PutOwn("own-far", far, ona, d, -3));
        foreach (var d in new[] { 60, 90, 110, 150 }) puts.Add(await PutOwn("own-near", near, ona, d, 3));
        // the same creature as the game made it, beside them
        foreach (var d in new[] { 90, 110 }) puts.Add(await PutGame("game", Ranged, ona, d, 8));
        // the mod's creature on a body of the game, and the game's own creature of that kind: one template, so one range
        var shared = await OwnRangeIs(TemplateOf(Borrowed), Range, 900);
        puts.Add(await PutOwn("borrowed", OwnCreature("borrowed"), ona, 200, -8));
        puts.Add(await PutGame("lender", Borrowed, ona, 200, 8));
        await Look("own", ona, puts, 120);
        Status("own", far.Guid);

        // Three walk out from 90 to 110 m and back in, side by side: only the one with a range stays relevant out there.
        List<Put> walkers =
        [
            await PutOwn("walks-far", far, ona, 90, -12), await PutOwn("walks-near", near, ona, 90, -15), await PutGame("walks-game", Ranged, ona, 90, -18),
        ];
        await Look("in", ona, walkers);
        for (var i = 0; i < walkers.Count; i++) await Move(ona, walkers[i], 110, -12 - 3 * i);
        await Steps(3);
        await Look("out", ona, walkers);
        for (var i = 0; i < walkers.Count; i++) await Move(ona, walkers[i], 90, -12 - 3 * i);
        await Steps(3);
        await Look("in-again", ona, walkers);
        Say("OWN", new JsonObject
        {
            ["range_set"] = set, ["far_metres"] = World.GetTemplateVisibilityRange(far.Guid), ["near_metres"] = World.GetTemplateVisibilityRange(near.Guid),
            ["shared"] = shared,
            // 1: kiln.net keeps it from a player whose game does not say that it has the mod
            ["withheld"] = Withheld(puts[0].Entity), ["withheld_more"] = WithheldSoFar() - before,
        });
    }

    private async Task Reload(EntityId ona)
    {
        await OwnModIs(loaded: true);
        CreatureHandle far = await OwnReady("far-walker"), near = await OwnReady("near-walker");
        var template = far.Guid;
        await OwnRangeIs(template, Range, 900);
        List<Put> puts =
        [
            await PutOwn("own-far", far, ona, 150, -3),
            await PutOwn("own-near", near, ona, 60, 3),
            await PutGame("plain", Plain, ona, 60, 8),
        ];

        async Task Now(string phase, ModOperationResult? did)
        {
            await Look(phase, ona, puts);
            Status(phase, template);
            Say("RELOAD", new JsonObject { ["phase"] = phase, ["ok"] = did?.Ok ?? true, ["message"] = did?.Message, ["loaded"] = Mods.IsLoaded(OwnMod) });
        }

        await Now("loaded", null);
        var unloaded = await Mods.UnloadAsync(OwnMod);
        await Steps(30);
        await Now("unloaded", unloaded);
        var back = await Mods.LoadAsync(_ownFolder!);
        await OwnRangeIs(template, Range, 900);
        await Now("back", back);
        var again = await Mods.ReloadAsync(OwnMod);
        await Steps(60);
        await OwnRangeIs(template, Range, 900);
        await Now("reloaded", again);
    }

    // ---- what it costs ----

    private async Task<List<Put>> Ten(EntityId ona)
    {
        var ten = new List<Put>();
        for (var i = 0; i < 10; i++) ten.Add(await PutGame("ranged", Ranged, ona, 140 + i * 2, (i - 4.5) * 4));
        return ten;
    }

    // Milliseconds of each step: `Step` from the mods' turn at its start to their turn at its end, which is the game's whole step, and `List`
    // the pass over the players in it, after which Kiln goes through the server's entities.
    private sealed class Clock
    {
        public readonly List<double> Step = new(4096), List = new(4096);
        public long Began;
        public double InList;
        public volatile bool On;
    }

    private static double At(List<double> values, double part)
    {
        if (values.Count == 0) return -1;
        var sorted = values.Order().ToArray();
        return Math.Round(sorted[(int)((sorted.Length - 1) * part)], 4);
    }

    // A kind of which none lives. With a range on it Kiln looks at every entity and finds none to do something for.
    private async Task<string> KindWithoutAny()
    {
        foreach (var kind in (string[])["Enemy_Test_Frostling", "Enemy_Skeleton_Elite_Melee", "Enemy_Wildbeast_Sabertooth", Borrowed])
        {
            RegistryChange set;
            try { set = SetRange(Range, kind); }
            catch (Exception e) when (e is not OutOfMemoryException) { continue; }  // not one of this build's
            await Steps(30);
            var status = World.RelevanceRangeStatus;
            set.Revert();
            await Steps(5);
            if (status is { Hooked: true, ActiveEntities: 0 }) return kind;
        }
        throw new InvalidOperationException("no kind of creature without a living one to put a range on");
    }

    // Four cases in turn, in another order each round, so that what the server does anyway falls on all alike: the ten far away without a range,
    // far away with one, at about 60 m without one, and there while a kind of which none lives has one ("empty"). The third is what the game
    // itself does for ten creatures that three players get; the fourth is the same and Kiln's look at every entity.
    private async Task Cost(EntityId ona)
    {
        await OwnModIs(loaded: false);
        // Bea comes too, so that the same three players get the ten in the second and the third case
        var home = At(ona);
        var came = await Teleport.To(Player("Bea"), home with { X = home.X - 3 }, new TeleportOptions { FindGround = true });
        if (!came.Ok) throw new InvalidOperationException($"Bea to Ona: {came.Status} {came.Reason}");
        var nobody = await KindWithoutAny();
        var ten = await Ten(ona);
        await Steps(120);
        // the same ten in all four cases, and they stand still: one that walks is sent more often
        foreach (var p in ten) Creatures.Of(p.Entity).AiEnabled = false;
        var clock = new Clock();
        void Pre(in TickInfo _) { clock.Began = Stopwatch.GetTimestamp(); clock.InList = 0; }
        void Post(in TickInfo _)
        {
            if (!clock.On || clock.Began == 0) return;
            clock.Step.Add(Stopwatch.GetElapsedTime(clock.Began).TotalMilliseconds);
            clock.List.Add(clock.InList);
        }

        using var process = Process.GetCurrentProcess();
        // before all others on this function, so that what Kiln does behind it is inside
        using var list = Hooks.Detour("world/ObserverList", call =>
        {
            var t = Stopwatch.GetTimestamp();
            var r = call.CallOriginal();
            clock.InList += Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            return r;
        }, int.MaxValue);
        Context.Tick.Pre += Pre;
        Context.Tick.Post += Post;
        // each case comes after each other one equally often
        string[][] orders = [["far", "range", "empty", "near"], ["range", "near", "far", "empty"], ["near", "empty", "range", "far"], ["empty", "far", "near", "range"]];
        try
        {
            for (var round = 1; round <= 12; round++)
                foreach (var which in orders[(round - 1) % orders.Length])
                {
                    for (var i = 0; i < ten.Count; i++) await Move(ona, ten[i], (which is "near" or "empty" ? 50 : 140) + i * 2, (i - 4.5) * 4);
                    var change = which switch { "range" => SetRange(Range), "empty" => SetRange(Range, nobody), _ => null };
                    await Steps(60);
                    const int steps = 120;
                    var s0 = World.RelevanceRangeStatus;
                    var stood = ten.ConvertAll(p => At(p.Entity));
                    clock.Step.Clear();
                    clock.List.Clear();
                    process.Refresh();
                    var cpu = process.TotalProcessorTime;
                    var wall = Stopwatch.StartNew();
                    clock.On = true;
                    await Steps(steps);
                    clock.On = false;
                    var took = wall.Elapsed.TotalMilliseconds;
                    process.Refresh();
                    var used = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                    var s1 = World.RelevanceRangeStatus;
                    var walked = ten.Select((p, i) => At(p.Entity).DistanceTo(stood[i])).Max();
                    var (get, listed, tests) = await WhoGets(ona, ten);
                    Say("COST", new JsonObject
                    {
                        ["round"] = round, ["case"] = which, ["steps"] = clock.Step.Count, ["entities"] = World.EntityCount,
                        ["alive"] = ten.Count(p => World.Exists(p.Entity)), ["with_range"] = s1.ActiveEntities, ["hooked"] = s1.Hooked,
                        ["hits_per_step"] = Math.Round((s1.ScalarHits + s1.Avx2Hits - s0.ScalarHits - s0.Avx2Hits) / (double)steps, 2),
                        ["tests_per_step"] = tests, ["get"] = get, ["listed"] = listed, ["walked"] = Math.Round(walked, 2), ["step"] = At(clock.Step, 0.5), ["step_p95"] = At(clock.Step, 0.95), ["step_max"] = At(clock.Step, 1),
                        ["list"] = At(clock.List, 0.5), ["list_p95"] = At(clock.List, 0.95), ["list_max"] = At(clock.List, 1),
                        ["steps_per_s"] = Math.Round(steps / took * 1000, 2), ["cpu_per_step"] = Math.Round(used / steps, 3),
                    });
                    change?.Revert();
                }
        }
        finally
        {
            Context.Tick.Pre -= Pre;
            Context.Tick.Post -= Post;
        }
    }

    // How many of them the distance test lets each player have, and how many the server has listed for them, both as "Ona 10, Bea 10, Cal 10",
    // and how often a step the game asks its test, for whatever entity. The hooks are in only while this looks.
    private async Task<(string Get, string Listed, double Tests)> WhoGets(EntityId ona, IReadOnlyCollection<Put> puts)
    {
        string[] names = ["Ona", "Bea", "Cal"];
        await WatchThem(ona, puts);
        await Steps(1);
        var before = Interlocked.Read(ref _tests);
        await Steps(5);
        var tests = (Interlocked.Read(ref _tests) - before) / 5.0;
        var watch = _watch!;
        var get = string.Join(", ", names.Select(name =>
        {
            var bit = 1 << Players.Find(Player(name))!.Slot;
            return $"{name} {Enumerable.Range(0, watch.Ids.Length).Count(i => Volatile.Read(ref watch.Times[i]) > 1 && (watch.Mask[i] & bit) == 0)}";
        }));
        Unwatch();
        return (get, string.Join(", ", names.Select(name =>
        {
            var has = RelevantTo(Player(name));
            return $"{name} {puts.Count(p => has.Contains(p.Entity.Value))}";
        })), tests);
    }

    // What one more player who gets ten such creatures is sent. The bots are sent nothing, so this asks the lab's fake player, whom the
    // game's own replication serves (docs/kiln/modding/testing.md). It has no place in the world: it is told which creatures concern it,
    // so this measures the size of what the range causes to be sent, and not the range.
    private async Task Bytes(EntityId ona)
    {
        _ = Replication.Stats();
        var ten = await Ten(ona);
        await Steps(60);
        var fake = ReplicationLab.AddFakePeers(1)[0];
        try
        {
            // one row for each of the two channels: the fake player gets every entity on both
            List<ReplPeerStats> Sum() => [.. Replication.Stats().Where(r => r.Fake).OrderBy(r => r.Channel)];

            async Task Window(string what, int steps)
            {
                var a = Sum();
                await Steps(steps);
                var b = Sum();
                foreach (var (x, y) in a.Zip(b))
                    Say("BYTES", new JsonObject
                    {
                        ["what"] = what, ["channel"] = y.Channel.ToString(), ["steps"] = steps, ["frames"] = y.Frames - x.Frames,
                        ["bytes"] = y.Bytes - x.Bytes, ["messages"] = y.Messages - x.Messages, ["creates"] = y.Creates - x.Creates,
                        ["updates"] = y.Updates - x.Updates, ["bytes_per_step"] = Math.Round((y.Bytes - x.Bytes) / (double)steps, 1),
                    });
            }

            await Steps(120);
            await Window("nothing", 240);
            foreach (var p in ten) ReplicationLab.ForceRelevant(fake.Machine, p.Entity);
            await Window("ten arrive", 60);
            await Window("ten stay", 240);
        }
        finally
        {
            ReplicationLab.RemoveFakePeers();
        }
    }
}
