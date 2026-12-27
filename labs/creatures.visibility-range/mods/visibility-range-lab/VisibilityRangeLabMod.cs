// SPDX-License-Identifier: MIT
// Lab probe for creatures.visibilityRange and CreatureBlock.VisibilityRange (world.relevance_range). It judges nothing: every part
// writes lines "KIND {json}" and ends with DONE, or with FAILED and why.
//
// How "a player gets it" is measured. A bot never acknowledges anything, and before a player's game has acknowledged the handshake the
// game sends it nothing but the handshake (docs/re/network.md, "Context"). So no lab with bots can see a creature being sent. What a
// lab can see is the decision before it: the server keeps a list per player of the entities relevant to that player now, filled by the
// distance test that the range changes. kiln.repl.net's peer_entities reads that list (native/core/abi/services/kiln_repl.h), as Kiln's
// own content sync does on every server. That the creature then arrives and is drawn needs a player's game.
//
// Parts (/vr PART): ready, registry, distance, own, reload, cost, bytes.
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
    private const string Ranged = "Enemy_Vukah_Melee", Plain = "Animal_Baby_T1_Goat", OwnMod = "visibility-range-own";
    private const double Range = 300;
    // a level stretch of the first map's high ground, for a world without a lit spawn point in reach
    private static readonly WorldPosition Plateau = new(3024.25, 903.0, 1548.25);

    private readonly List<EntityId> _mine = [];
    private (double X, double Z) _way = (1, 0);  // from Ona to Bea, one metre long
    private string? _ownFolder;

    private void Say(string kind, JsonObject data) => Log.Info($"{kind} {data.ToJsonString()}");

    public override void OnLoad() => Commands.Register("vr", ctx =>
    {
        if (!ctx.Source.IsPlayer) { ctx.Reply("for a player"); return; }
        var part = ctx.Args.Count > 0 ? ctx.Args[0] : "";
        _ = Part(part, ctx.Source.Player);
        ctx.Reply("started");
    }, CommandPermission.Everyone, "ready|registry|distance|own|reload|cost|bytes", "lab: how far a creature is sent");

    public override void OnUnload() => CleanUp();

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
            CleanUp();
            Log.Info("DONE");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            CleanUp();
            Say("FAILED", new JsonObject { ["part"] = part, ["why"] = $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}" });
        }
    }

    private void CleanUp()
    {
        foreach (var e in _mine)
            try { if (World.Exists(e)) Spawn.Destroy(e); } catch (Exception) { /* the world may be stopping */ }
        _mine.Clear();
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    // ---- places ----

    private static double Flat(WorldPosition a, WorldPosition b) => double.Hypot(a.X - b.X, a.Z - b.Z);

    private static WorldPosition At(EntityId e) => World.Position(e) ?? throw new InvalidOperationException($"{e} has no position");

    private static EntityId Player(string name) => Players.Find(name)?.Entity ?? throw new InvalidOperationException($"no player {name}");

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
            var r = await Teleport.To(bea, to, new TeleportOptions { FindGround = true });
            await Steps(30);
            var off = Flat(At(bea), to);
            tries.Add($"{i * 45} deg: {r.Status} {r.Reason}, {off:0.0} m off");
            if (r.Ok && off < 5) { ok = true; _way = (x, z); }
        }
        await Steps(120);
        Say("PLACES", new JsonObject
        {
            ["ona_moved"] = went.Ok, ["cal_moved"] = calWent.Ok, ["bea_moved"] = ok, ["tries"] = tries,
            ["home"] = $"{home.X:0.0} {home.Y:0.0} {home.Z:0.0}",
            ["ona_to_bea"] = Math.Round(Flat(At(ona), At(bea)), 1), ["ona_to_cal"] = Math.Round(Flat(At(ona), At(cal)), 1),
        });
    }

    private WorldPosition Along(WorldPosition from, double metres, double side)
    {
        var x = from.X + _way.X * metres - _way.Z * side;
        var z = from.Z + _way.Z * metres + _way.X * side;
        try
        {
            // from high above: the land between Ona and Bea is not level
            var g = Queries.GroundBelow(new WorldPosition(x, from.Y + 60, z), 120);
            if (g.Ok && g.Hit is { } hit) return new WorldPosition(x, hit.Position.Y + 0.5, z);
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException)
        {
            // ground that is not loaded there: only the distance along the ground counts
        }
        return new WorldPosition(x, from.Y + 2, z);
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
        var e = await spawn(Along(At(ona), metres, side));
        _mine.Add(e);
        return new Put(kind, Math.Abs(metres), e);
    }

    private static readonly SpawnOptions Lab = new() { Flags = SpawnFlags.Transient, Tag = "visibility-range-lab" };

    private Task<Put> PutGame(string kind, string template, EntityId ona, int metres, double side) =>
        PutAt(kind, ona, metres, side, p => Spawn.Entity(template, p, 0, Lab));

    private Task<Put> PutOwn(string kind, Guid template, EntityId ona, int metres, double side) =>
        PutAt(kind, ona, metres, side, p => Spawn.Entity(template, p, 0, Lab));

    // Watches them for `steps` steps and writes one ROW each: whether Ona's list had it at the end and at any time, where it stood then.
    private async Task Look(string phase, EntityId ona, IReadOnlyCollection<Put> puts, int steps = 90)
    {
        var first = new Dictionary<uint, int>();
        HashSet<uint> now = [];
        for (var i = 0; i <= steps; i += 3)
        {
            now = RelevantTo(ona);
            foreach (var p in puts)
                if (now.Contains(p.Entity.Value)) first.TryAdd(p.Entity.Value, i);
            if (i < steps) await Steps(3);
        }
        var bea = RelevantTo(Player("Bea"));
        var from = At(ona);
        foreach (var p in puts)
        {
            var exists = World.Exists(p.Entity);
            var range = exists ? World.GetEntityVisibilityRange(p.Entity) : null;
            Say("ROW", new JsonObject
            {
                ["phase"] = phase, ["kind"] = p.Kind, ["at"] = p.At, ["entity"] = p.Entity.Value, ["exists"] = exists,
                ["dist"] = exists && World.Position(p.Entity) is { } q ? Math.Round(Flat(q, from), 1) : null,
                ["ona"] = now.Contains(p.Entity.Value), ["ona_ever"] = first.ContainsKey(p.Entity.Value),
                ["after_steps"] = first.TryGetValue(p.Entity.Value, out var s) ? s : null,
                ["bea"] = bea.Contains(p.Entity.Value),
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

    private static RegistryChange SetRange(double metres)
    {
        var c = DataRegistry.Change(view => view.Creatures[RangedId].VisibilityRange = metres);
        if (!c.Result.Ok) throw new InvalidOperationException($"creatures.visibilityRange = {metres}: {c.Result.Outcome} {c.Result.Reason}");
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

        // leaving can be seen at all: a creature that never had a range goes from 60 to 150 m
        var goes = plain[0];
        var moved = await Teleport.To(goes.Entity, Along(At(ona), 150, 12));
        goes.At = 150;
        await Look(moved.Ok ? "moved" : $"not moved: {moved.Reason}", ona, [goes]);
    }

    // ---- the creatures of a mod ----

    private static Guid? OwnTemplate(string block) => Blocks.Find(block, OwnMod) is { } h && h.Guid != Guid.Empty ? h.Guid : null;

    private async Task<bool> OwnRangeIs(Guid template, double metres, int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            if (Math.Abs(World.GetTemplateVisibilityRange(template) - metres) < 0.01) return true;
            await Steps(1);
        }
        return false;
    }

    private static (Guid Far, Guid Near) OwnTemplates() =>
        (OwnTemplate("far-walker") ?? throw new InvalidOperationException($"{OwnMod} has no far-walker"),
         OwnTemplate("near-walker") ?? throw new InvalidOperationException($"{OwnMod} has no near-walker"));

    private async Task Own(EntityId ona)
    {
        await OwnModIs(loaded: true);
        var (far, near) = OwnTemplates();
        var set = await OwnRangeIs(far, Range, 900);
        var before = WithheldSoFar();
        var puts = new List<Put>();
        foreach (var d in new[] { 60, 150, 250, 290, 310 }) puts.Add(await PutOwn("own-far", far, ona, d, -3));
        foreach (var d in new[] { 60, 150 }) puts.Add(await PutOwn("own-near", near, ona, d, 3));
        await Look("own", ona, puts, 120);
        Status("own", far);
        Say("OWN", new JsonObject
        {
            ["range_set"] = set, ["far_metres"] = World.GetTemplateVisibilityRange(far), ["near_metres"] = World.GetTemplateVisibilityRange(near),
            // 1: kiln.net keeps it from a player whose game has not the mod, as a bot's has not
            ["withheld_from_bots"] = Withheld(puts[0].Entity), ["withheld_more"] = WithheldSoFar() - before,
        });
    }

    private async Task Reload(EntityId ona)
    {
        await OwnModIs(loaded: true);
        var (far, near) = OwnTemplates();
        await OwnRangeIs(far, Range, 900);
        List<Put> puts =
        [
            await PutOwn("own-far", far, ona, 150, -3),
            await PutOwn("own-near", near, ona, 60, 3),
            await PutGame("plain", Plain, ona, 60, 8),
        ];

        async Task Now(string phase, ModOperationResult? did)
        {
            await Look(phase, ona, puts);
            Status(phase, far);
            Say("RELOAD", new JsonObject { ["phase"] = phase, ["ok"] = did?.Ok ?? true, ["message"] = did?.Message, ["loaded"] = Mods.IsLoaded(OwnMod) });
        }

        await Now("loaded", null);
        var unloaded = await Mods.UnloadAsync(OwnMod);
        await Steps(30);
        await Now("unloaded", unloaded);
        var back = await Mods.LoadAsync(_ownFolder!);
        await OwnRangeIs(far, Range, 900);
        await Now("back", back);
        var again = await Mods.ReloadAsync(OwnMod);
        await Steps(60);
        await OwnRangeIs(far, Range, 900);
        await Now("reloaded", again);
    }

    // ---- what it costs ----

    private async Task<List<Put>> Ten(EntityId ona)
    {
        var ten = new List<Put>();
        for (var i = 0; i < 10; i++) ten.Add(await PutGame("ranged", Ranged, ona, 140 + i * 2, (i - 4.5) * 4));
        return ten;
    }

    // Off and on in turn, so that what the server does anyway falls on both alike. The processor's time is the whole server's, all
    // threads: the range is applied on the game's worker threads.
    private async Task Cost(EntityId ona)
    {
        await OwnModIs(loaded: false);
        var ten = await Ten(ona);
        var bots = new[] { ona, Player("Bea"), Player("Cal") };
        using var process = Process.GetCurrentProcess();
        for (var round = 1; round <= 3; round++)
            foreach (var range in new[] { 0.0, Range })
            {
                var change = SetRange(range);
                await Steps(60);
                const int steps = 240;
                var s0 = World.RelevanceRangeStatus;
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var clock = Stopwatch.StartNew();
                await Steps(steps);
                var wall = clock.Elapsed.TotalMilliseconds;
                process.Refresh();
                var used = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                var s1 = World.RelevanceRangeStatus;
                var pairs = 0;
                foreach (var b in bots)
                {
                    var relevant = RelevantTo(b);
                    pairs += ten.Count(p => relevant.Contains(p.Entity.Value));
                }
                Say("COST", new JsonObject
                {
                    ["round"] = round, ["metres"] = range, ["steps"] = steps, ["alive"] = ten.Count(p => World.Exists(p.Entity)), ["pairs"] = pairs,
                    ["steps_per_s"] = Math.Round(steps / wall * 1000, 2), ["cpu_ms_per_step"] = Math.Round(used / steps, 3),
                    ["hits_per_step"] = Math.Round((s1.ScalarHits + s1.Avx2Hits - s0.ScalarHits - s0.Avx2Hits) / (double)steps, 2), ["hooked"] = s1.Hooked,
                });
                change.Revert();
            }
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
            (long Bytes, long Messages, long Creates, long Updates) Sum()
            {
                var rows = Replication.Stats().Where(r => r.Fake).ToList();
                return (rows.Sum(r => r.Bytes), rows.Sum(r => r.Messages), rows.Sum(r => r.Creates), rows.Sum(r => r.Updates));
            }

            async Task Window(string what, int steps)
            {
                var a = Sum();
                await Steps(steps);
                var b = Sum();
                Say("BYTES", new JsonObject
                {
                    ["what"] = what, ["steps"] = steps, ["bytes"] = b.Bytes - a.Bytes, ["messages"] = b.Messages - a.Messages,
                    ["creates"] = b.Creates - a.Creates, ["updates"] = b.Updates - a.Updates,
                    ["bytes_per_step"] = Math.Round((b.Bytes - a.Bytes) / (double)steps, 1),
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
