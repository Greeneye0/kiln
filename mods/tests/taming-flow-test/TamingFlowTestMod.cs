// SPDX-License-Identifier: MIT
// Lab driver of the game's own taming with a bot player (dev.32 TAME-2; docs/re/taming.md 9). A lab script
// (out/tame-2/scripts/flow.py) runs the bot: it throws the dog's bait the game's own way (labbot use), and runs this mod's
// commands as the bot:
//   tf ground X Z            the first ground below (X, bot y + 8, Z)
//   tf setup DX DZ YAW       a fresh wild dog on the ground at the bot + (DX, DZ), facing YAW (transient)
//   tf dog                   the dog's entity and position once it is there
//   tf state ID              the dog's wildlife state, bait, progress, path walker, offer, IsTame and Kiln's reading
//   tf pet ID                the server side of a player's petting as the game starts it for a client: the bot accepts the
//                            dog's offer (Gameplay.Inject.Interact: the game's interaction_attempt validates it) and plays
//                            the player's own pet sequence (Interaction_Pet_Wildlife_Taming) with the dog as its
//                            interaction host (the trigger context of the bot's ActorInput, the input the game reads in
//                            the coming step); the sequence's SyncedSequenceEvent makes the dog play its own pet sequence
//   tf petstep ID            NativeTaming.PetStep(ID, the bot): the server plays the dog's pet sequence itself
//   tf actor                 the bot's Actor: its action's sequence, interaction host and offer, start time, playback
//                            state and running sequence (does the host stay after the pet interaction ends?)
//   tf destroy ID            removes an entity this mod spawned
// Added by the review of TAME-2 (out/review-tame-2):
//   tf accept ID             only the accept of the dog's offer (Gameplay.Inject.Interact), nothing played
//   tf petfor ID STEAMID     NativeTaming.PetStep(ID, a player who is not in game): must be refused, nothing played
//   tf hook keep|remove|off  NativeTaming.Hook on game:animal_wildlife_dog_*: logs its calls, answers Keep or Remove
//   tf exists ID             whether the entity is there, and IsTame
//   tf inv                   the bot's slots of the bait and of Material_T1_Metal_Scraps (slot, item, count)
//   tf max ITEM              the item's stack size
//   tf give ITEM N [SLOT]    Items.Give into the bot, the slot preferred when given (a slot id in hex)
//   tf take SLOT N           ItemCosts.Take of N from the bot's slot (hex): receipt K
//   tf refund K              ItemCosts.Refund of receipt K
//   tf receipt K             receipt K (or refund K) once it is settled: committed, taken, disposition, refusal, slot
//   tf place ID X Z YAW      teleports the dog onto the ground at (X, Z) facing YAW (Kiln.World's Teleport): a roaming
//                            dog put back within reach of the next bait, as the first one is spawned (lab positioning only)
// Added by v1-bait (NativeTaming.PlaceBait's lab proof; docs/re/taming.md 11; out/v1-bait/scripts/bait_lab.py):
//   tf placebait ID [D]      NativeTaming.PlaceBait(ID, null, D = 2.5): the API under test (lab switch: a lab server with
//                            kiln/control/taming-bait.lab); read the task with baitresult or proof
//   tf placebaitat ID X Y Z  NativeTaming.PlaceBait(ID, the spot): kept exactly as given
//   tf baitresult            the last placebait's task: running, bait N, none, or what it threw
//   tf oldbait ID [D]        the old dev.32 path (docs/re/taming.md 6), the comparison: Spawn.Entity of its favourite
//                            D m in front at the dog's own height, without a ground query or sensor watch
//   tf tplbait ID [D] [FoodBait_T2_Cat]  the grounded template comparison or the wrong favourite
//   tf proof                 JSON evidence for the running world, last spawn notification, dog and bait identities
//   tf loot ID               the second half of a player's pickup of a bait, after labbot's accept of its current offer: the
//                            loot request the player's pickup sequence sends, without the game's bypass. proof's receipts
//                            are this bait's from then on
// Kiln.Taming's native events are logged as "taming-flow: EVENT ..." (with who the game's own state says made the step).
using System.Buffers.Binary;
using Kiln;

namespace TamingFlowTest;

public sealed class TamingFlowTestMod : Mod
{
    private const string DogTemplate = "Animal_Wildlife_Dog_05_white_AG2";
    private static readonly Guid PlayerPet = Guid.Parse("2e70d813-b80a-41e5-a6a2-b3ba526ebe8e");   // Interaction_Pet_Wildlife_Taming
    // ActorInput (456 bytes on this build): triggerContext at +0x08, its interactionHostId (GameObjectId: value u64,
    // type u8, 0 = Entity) at +0x78 and interactionOfferId (u32) at +0x88 of it (kfc types; docs/re/taming.md 9)
    private const int InputHost = 0x08 + 0x78, InputHostType = 0x08 + 0x80, InputOffer = 0x08 + 0x88;

    private const string Scraps = "Material_T1_Metal_Scraps", Bait = "Food_T2_Dog_Bait";
    private readonly Dictionary<EntityId, ConcurrentEntity> _spawned = new();
    private readonly Guid _load = Guid.NewGuid();
    private readonly long _started = ProcessStart();
    private static long ProcessStart()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private WorldLoadedEvent? _loaded;
    private double _seconds;
    private ulong _step;
    private int _notices;
    private object? _last;
    private EntityId _placement;
    private int _receipts;
    private object? _received;
    private bool _placing;
    private static readonly SpawnOptions Transient = new() { Flags = SpawnFlags.Transient | SpawnFlags.NoTrack };

    private static ConcurrentEntity Open(EntityId id)
    {
        if (!Capabilities.Is("world.entity_incarnation")) throw new CommandException("entity lifetimes unavailable");
        var read = WorldConcurrent.Open(id);
        return read.IsOk && !read.Value.IsNone && read.Value.Id == id && read.Value.Session != 0 && read.Value.Generation != 0
            ? read.Value : throw new CommandException($"no live identity for {id}: {read.Status}");
    }

    private bool Mine(EntityId id) => _spawned.TryGetValue(id, out var original) &&
        Capabilities.Is("world.entity_incarnation") && WorldConcurrent.Open(id) is { IsOk: true, Value: var now } &&
        now.Id == id && original.Session == now.Session && original.Generation == now.Generation;

    private bool Remove(EntityId id)
    {
        if (!Mine(id) || !Spawn.Destroy(id)) return false;
        _spawned.Remove(id);
        return true;
    }

    private EntityId Dog(EntityId id) => id == _dog && Mine(id) ? id : throw new CommandException("the lab dog is absent or replaced");
    private Task<EntityId>? _placed;
    private string _placedNote = "none yet";
    private readonly List<Task<CostReceipt>> _paid = new(), _refunds = new();
    private IDisposable? _hook;
    private EntityId _dog;
    private WorldPosition _dogAt;
    private string _dogNote = "none";

    public override void OnLoad()
    {
        Events.On<WorldLoadedEvent>(e => _loaded = e);
        Context.Tick.Pre += (in TickInfo t) =>
        {
            _step = t.Step;
            _seconds += t.ClockDeltaTime.TotalSeconds;
        };
        Events.On<EntitySpawnedEvent>(e =>
        {
            if (!_placing) return;
            _notices++;
            _placement = e.Entity;
            _last = new { id = e.Entity.Value, template = e.Template, origin = e.Origin, at = Xyz(e.Position) };
        });
        Events.On<ItemsReceivedEvent>(Received);
        Events.On<NativeTamingProgressEvent>(e => Log.Info($"taming-flow: EVENT progress {e} by {Who(e.By)} creature {e.CreatureId}"));
        Events.On<NativeTamedEvent>(e => Log.Info($"taming-flow: EVENT tamed {e} by {Who(e.TamedBy)} creature {e.CreatureId}"));
        Events.On<NativeBaitEatenEvent>(e => Log.Info($"taming-flow: EVENT bait {e}"));
        Log.Info($"taming-flow: loaded; taming.native {Capabilities.Is(NativeTaming.Capability)}, taming.native_observe {Capabilities.Is(NativeTaming.ObserveCapability)}");
    }

    // A vanished entity and an inventory delta alone cannot identify a pickup. Retain the
    // game's transaction for the placement, including the spawn origin checked at commit.
    private void Received(ItemsReceivedEvent e)
    {
        if (_placement.IsNone || e.Source != _placement) return;
        _receipts++;
        _received = new
        {
            source = e.Source.Value, player = e.Player.Value, item = e.Item.Value, count = e.Count,
            kind = e.Kind.ToString(), pickup = e.Pickup, mod = e.Mod, step = e.Step,
            origin = e.SourceOrigin.ToString(), sourceMod = e.SourceMod,
        };
    }

    public override void OnUnload()
    {
        try
        {
            if (_placed is { IsCompleted: false } && Mine(_dog) && NativeTaming.Read(_dog) is { Bait.IsNone: true })
                Log.Info($"taming-flow: BAIT pending on unload {_load} dog {_dog} unclaimed");
        }
        finally
        {
            _hook?.Dispose();
            foreach (var id in _spawned.Keys.ToArray()) Remove(id);
        }
    }

    private static string Who(PlayerRef? p) => p is { } x ? $"{x} (entity {x.Entity.Id})" : "nobody";

    [Command("tf", Description = "the taming lab driver (lab only)")]
    private string Tf(CommandContext c, [Greedy] string line)
    {
        var a = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (a.Length == 0) throw new CommandException("tf ground|setup|dog|state|pet|petstep|actor|destroy");
        var bot = c.Source.Player;
        if (bot.IsNone || !World.TryGetPosition(bot, out var me)) throw new CommandException("run it as a player in game");
#pragma warning disable KILNX001 // Only the authenticated lab transport's in-game bots may drive this test mod.
        if (!Lifecycle.IsServerRunning || Game.IsHost || !Capabilities.Is(LabBots.Capability) || !LabBots.All().Any(b => b.InGame && b.Entity == bot))
            throw new CommandException("this driver requires an in-game LABBOT");
#pragma warning restore KILNX001
        string reply = a[0] switch
        {
            "ground" => Ground(new WorldPosition(D(a, 1), me.Y + (a.Length > 3 ? D(a, 3) : 8), D(a, 2))),
            "setup" => Setup(me, D(a, 1), D(a, 2), (float)D(a, 3)),
            "dog" => _dog.IsNone ? $"dog none ({_dogNote})" : $"dog {_dog.Value} at {P(_dogAt)}",
            "state" => State(Id(a)),
            "pet" => Pet(bot, Id(a)),
            "petstep" => PetStep(bot, Dog(Id(a))),
            "petstep0" => PetStep0(Id(a)),
            "pethost" => PetHost(bot, Id(a)),
            "actor" => Actor(bot),
            "destroy" => Remove(Id(a)) ? "destroyed" : "not destroyed",
            "accept" => Accept(bot, Id(a)),
            "petfor" => PetFor(Id(a), ulong.Parse(a.Length > 2 ? a[2] : throw new CommandException("a Steam id is missing"))),
            "hook" => HookAs(a.Length > 1 ? a[1] : "keep"),
            "exists" => $"exists {Spawn.Exists(Id(a))} tame {World.Has(Id(a), "IsTame")}",
            "inv" => Inv(bot),
            "max" => $"max {Items.All.FirstOrDefault(i => i.Name == (a.Length > 1 ? a[1] : Bait))?.MaxStack ?? -1}",
            "give" => GiveTo(bot, a),
            "take" => TakeFrom(bot, a),
            "refund" => RefundOf(a),
            "receipt" => Receipt(a),
            "place" => Place(Id(a), D(a, 2), D(a, 3), (float)D(a, 4), me),
            "placebait" => PlaceBait(Id(a).IsNone ? EntityId.None : Dog(Id(a)), null, a.Length > 2 ? D(a, 2) : 2.5),
            "placebaitat" => PlaceBait(Dog(Id(a)), new WorldPosition(D(a, 2), D(a, 3), D(a, 4)), double.NaN),
            "baitresult" => BaitResult(),
            "oldbait" => OldBait(Dog(Id(a)), a.Length > 2 ? D(a, 2) : 2.5),
            "tplbait" => TemplateBait(Dog(Id(a)), a.Length > 2 ? D(a, 2) : 2.5, a.Length > 3 ? a[3] : null),
            "proof" => ProofLines(Proof()),
            "loot" => Loot(bot, Id(a)),
            _ => throw new CommandException($"unknown op {a[0]}"),
        };
        Log.Info($"taming-flow: {line} -> {reply}");
        return reply;
    }

    private static double D(string[] a, int i) =>
        double.Parse(a.Length > i ? a[i] : throw new CommandException("a number is missing"), System.Globalization.CultureInfo.InvariantCulture);

    private static EntityId Id(string[] a) => new(uint.Parse(a.Length > 1 ? a[1] : throw new CommandException("an entity id is missing")));

    private static string P(WorldPosition p) => FormattableString.Invariant($"{p.X:0.00} {p.Y:0.00} {p.Z:0.00}");

    private static string Ground(WorldPosition from)
    {
        var r = Queries.GroundBelow(from, 60);
        return r is { Ok: true, Hit: { } h } ? $"ground {P(h.Position)}" : $"ground none ({r.Reason ?? "nothing within 60 m"})";
    }

    private string Setup(WorldPosition me, double dx, double dz, float yaw)
    {
        // the ground below a point just above the bot's feet (the lab's start is the vault, under a roof)
        var from = new WorldPosition(me.X + dx, me.Y + 1.5, me.Z + dz);
        var g = Queries.GroundBelow(from, 20);
        if (g is not { Ok: true, Hit: { } h }) throw new CommandException("the dog needs loaded ground");
        var at = h.Position with { Y = h.Position.Y + 0.3 };
        _dog = EntityId.None;
        _dogNote = "spawning";
        _ = Make();
        return $"setup spawning at {P(at)}";

        async Task Make()
        {
            try
            {
                var e = await Spawn.Entity(DogTemplate, at, yaw, Transient);
                _spawned[e] = Open(e);
                _dog = e;
                _dogAt = at;
                _dogNote = "ok";
                Log.Info($"taming-flow: dog {e} at {P(at)}");
            }
            catch (Exception x)
            {
                _dogNote = x.Message;
            }
        }
    }

    private static string State(EntityId dog)
    {
        var parts = new List<string>();
        if (World.ReadBytes(dog, "DynamicWildlife") is { Length: >= 0x90 } w)
            parts.Add($"wild state {w[0]} last {w[1]} bait {BinaryPrimitives.ReadUInt32LittleEndian(w.AsSpan(0x88))} sensed {w[0x8c]} ate {w[0x8d]} progress {w[0x8e]} " +
                      $"eatTimer {BinaryPrimitives.ReadInt64LittleEndian(w.AsSpan(0x60)) / 1e9:0.00} changed {BinaryPrimitives.ReadInt64LittleEndian(w.AsSpan(0x30)) / 1e9:0.00}");
        else parts.Add("wild none");
        if (World.ReadBytes(dog, "DynamicPathWalker") is { Length: >= 0x28 } pw)
            parts.Add($"path {pw[0]} result {pw[0x24]} target {BinaryPrimitives.ReadSingleLittleEndian(pw.AsSpan(4)):0.00},{BinaryPrimitives.ReadSingleLittleEndian(pw.AsSpan(8)):0.00},{BinaryPrimitives.ReadSingleLittleEndian(pw.AsSpan(12)):0.00}");
        if (World.ReadBytes(dog, "InteractionOfferRuntime") is { Length: >= 0x30 } o)
            parts.Add($"offer {BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(0x28)):x8} offered {o[0x2d]} override {BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(0xc)):x8} " +
                      $"accepted-by {BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(0x18))} at {BinaryPrimitives.ReadInt64LittleEndian(o.AsSpan(0)) / 1e9:0.00}");
        if (World.ReadBytes(dog, "NetworkWildlife") is { Length: >= 0x12 } n) parts.Add($"net progress {n[0x10]} eating {n[0x11]}");
        parts.Add($"tame {World.Has(dog, "IsTame")}");
        if (World.TryGetPosition(dog, out var at)) parts.Add($"at {P(at)}");
        try
        {
            if (NativeTaming.Read(dog) is { } s) parts.Add($"kiln {s.Phase} {s.Progress}/{s.Required} by {Who(s.TamedBy)} last {Who(s.LastStepBy)} creature {s.CreatureId}");
        }
        catch (Exception x) { parts.Add($"kiln: {x.Message}"); }
        return string.Join("; ", parts);
    }

    private static string Pet(EntityId bot, EntityId dog)
    {
        if (World.ReadBytes(dog, "InteractionOfferRuntime") is not { Length: >= 0x30 } o) return "pet refused: the dog has no offer";
        var offer = BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(0x28));
        var notes = new List<string> { $"offer {offer:x8} offered {o[0x2d]} override {BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(0xc)):x8}" };
        try
        {
            Gameplay.Inject.Interact(bot, dog, offer);
            notes.Add("accept injected");
        }
        catch (Exception x) { notes.Add($"accept not injected: {x.Message}"); }
        var played = Abilities.PlaySequence(bot, PlayerPet, abortCurrent: true);
        notes.Add($"player pet sequence {(played ? "triggered" : "refused")}");
        if (played)
        {
            var ok = World.WriteRaw<ulong>(bot, "ActorInput", InputHost, dog.Value) & World.WriteRaw<byte>(bot, "ActorInput", InputHostType, 0) &
                     World.WriteRaw<uint>(bot, "ActorInput", InputOffer, offer);
            notes.Add($"interaction host {(ok ? "set" : "NOT set")}");
        }
        return "pet " + string.Join(", ", notes);
    }

    private static string PetStep(EntityId bot, EntityId dog)
    {
        var r = NativeTaming.PetStep(dog, PlayerRef.Of(bot));
        return $"petstep {(r.Ok ? "ok" : r.Reason)}";
    }

    // the player's pet interaction as it runs for a client: its Actor's trigger context names the dog as its interaction
    // host (Actor.currentAction.triggerContext.interactionHostId +0x78, type +0x80, offer +0x88), which the sequence's
    // SyncedSequenceEvent reads at 0.3 s (0x79c70). Kiln's PlaySequence starts the sequence with no host; this sets it on
    // the running sequence, lab only (a raw store into the bot's own Actor, which the game reads in its coming steps).
    private static string PetHost(EntityId bot, EntityId dog)
    {
        var offer = World.ReadBytes(dog, "InteractionOfferRuntime") is { Length: >= 0x30 } o ? BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(0x28)) : 0u;
        var ok = World.WriteRaw<ulong>(bot, "Actor", 0x78, dog.Value) & World.WriteRaw<byte>(bot, "Actor", 0x80, 0) & World.WriteRaw<uint>(bot, "Actor", 0x88, offer);
        return $"pethost {(ok ? "set" : "NOT set")} (offer {offer:x8})";
    }

    // the server's step with nobody named: who made it is then only what the game's own state says
    private static string PetStep0(EntityId dog)
    {
        var r = NativeTaming.PetStep(dog);
        return $"petstep0 {(r.Ok ? "ok" : r.Reason)}";
    }

    // keen::ecs::Actor (kfc types): currentAction.triggerContext at +0 (sequenceRuntimeId.sequenceId +0, startTime +0x70,
    // interactionHostId +0x78, type +0x80, interactionOfferId +0x88), currentAction.playbackContext at +0x170 (state +0x41),
    // sequenceRuntimeId +0xc08 (sequenceId +0)
    private static string Actor(EntityId bot)
    {
        if (World.ReadBytes(bot, "Actor") is not { Length: >= 0xc20 } a) return "actor none";
        return $"actor seq {BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(0)):x8} host {BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(0x78))} type {a[0x80]} " +
               $"offer {BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(0x88)):x8} running {BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(0xc08)):x8} " +
               $"start {BinaryPrimitives.ReadInt64LittleEndian(a.AsSpan(0x70)) / 1e9:0.00} playback {a[0x170 + 0x41]:x2}";
    }

    private string Place(EntityId dog, double x, double z, float yaw, WorldPosition me)
    {
        var g = Queries.GroundBelow(new WorldPosition(x, me.Y + 1.5, z), 20);
        var at = g is { Ok: true, Hit: { } h } ? new WorldPosition(h.Position.X, h.Position.Y + 0.3, h.Position.Z) : new WorldPosition(x, me.Y + 0.5, z);
        Teleport.To(dog, at, new TeleportOptions { YawDegrees = yaw }).ContinueWith(
            t => Log.Info($"taming-flow: place {dog} -> {(t.IsCompletedSuccessfully ? t.Result.ToString() : t.Exception?.GetBaseException().Message)}"),
            TaskContinuationOptions.ExecuteSynchronously);
        return $"place {dog} at {P(at)} submitted";
    }

    // ---- v1-bait: NativeTaming.PlaceBait and its controls ----

    private string PlaceBait(EntityId dog, WorldPosition? at, double distance)
    {
        try
        {
            _notices = 0;
            _last = null;
            _placement = default;
            _receipts = 0;
            _received = null;
            _placing = true;
            var t = NativeTaming.PlaceBait(dog, at, distance);
            _placed = t;
            _placedNote = "running";
            var asked = at is { } p ? $"at {P(p)}" : $"{distance:0.##} m in front";
            return $"placebait {dog} {asked} submitted ({(t.IsCompleted ? "answered at once" : "waiting for the dog's sensor")})";
        }
        catch (Exception x) when (x is KilnUnavailableException or ArgumentException or InvalidOperationException)
        {
            _placed = null;
            _placedNote = $"threw {x.GetType().Name}: {x.Message}";
            return $"placebait refused: {_placedNote}";
        }
        finally { _placing = false; }
    }

    private string BaitResult() => _placed is not { } t ? $"baitresult {_placedNote}"
        : !t.IsCompleted ? "baitresult running"
        : t.IsCompletedSuccessfully ? t.Result.IsNone ? "baitresult none" : $"baitresult bait {t.Result.Value}"
        : $"baitresult failed {t.Exception?.GetBaseException().Message}";

    private static Guid Favourite(EntityId dog) =>
        NativeTaming.Read(dog) is { BaitTemplate: var g } && g != Guid.Empty ? g : throw new CommandException($"{dog} has no favourite bait");

    private static WorldPosition Front(EntityId dog, double distance)
    {
        if (!World.TryGetPosition(dog, out var p)) throw new CommandException($"{dog} has no position");
        var yaw = (World.Transform(dog)?.YawDegrees ?? throw new CommandException("no facing")) * Math.PI / 180;
        return new WorldPosition(p.X + Math.Sin(yaw) * distance, p.Y, p.Z + Math.Cos(yaw) * distance);
    }

    // The old template and height. Both comparisons omit the spawn tracker like the placement under test.
    private string OldBait(EntityId dog, double distance)
    {
        var tpl = Favourite(dog);
        var at = Front(dog, distance);
        var t = Spawn.Entity(tpl, at, options: Transient);
        if (!t.IsCompletedSuccessfully) throw new CommandException(t.Exception?.GetBaseException().Message ?? "spawn still pending");
        _spawned[t.Result] = Open(t.Result);
        return $"oldbait {tpl} bait {t.Result.Value} at {P(at)}";
    }

    // The same query and lift as PlaceBait, without the sensor watch.
    private string TemplateBait(EntityId dog, double distance, string? name)
    {
        if (name is not (null or "FoodBait_T2_Cat")) throw new CommandException("unknown comparison");
        var tpl = name is null ? Favourite(dog)
            : Spawn.Templates.FirstOrDefault(t => t.Name == name)?.Id ?? throw new CommandException($"no template {name}");
        var front = Front(dog, distance);
        var range = NativeTaming.Read(dog)?.SensorRangeMeters ?? throw new CommandException("no sensor range");
        var g = Queries.GroundBelow(front with { Y = front.Y + 1.5 }, Math.Min(Queries.MaxRayLength, range + 1.55));
        if (g is not { Ok: true, Hit: { } h }) return $"tplbait: no ground ({g.Reason})";
        var at = front with { Y = h.Position.Y + 0.05 };
        var r = Spawn.TryEntity(tpl, at, 0, Transient);
        if (!r.Ok) return $"tplbait refused: {r.Reason}";
        _spawned[r.Entity.Id] = Open(r.Entity.Id);
        return $"tplbait {name ?? "favourite"} {tpl} bait {r.Entity.Id.Value} at {P(at)}";
    }

    private static double[] Xyz(WorldPosition p) => [p.X, p.Y, p.Z];

    // CommandContext.Reply trims each line and clips it to 1024 UTF-8 bytes. Compact JSON is
    // ASCII here. Escape spaces inside strings so a line break cannot lose one in the task result.
    private static string ProofLines(string json) =>
        string.Join('\n', json.Replace(" ", "\\u0020").Chunk(1024).Select(part => new string(part)));

    // Read the extra witnesses by reflected field name, alongside NativeTaming's own reading.
    private string Proof()
    {
        object? dog = null;
        if (!_dog.IsNone && Mine(_dog))
        {
            var s = NativeTaming.Read(_dog) ?? throw new CommandException("no wildlife state");
            if (Reflected.Component(_dog, "keen::ecs::DynamicWildlife") is not { } w || !World.TryGetPosition(_dog, out var pos))
                throw new CommandException("incomplete dog observation");
            // Cross-check the decoder used by PlaceBait with direct, named component reads.
            var state = w.Get<byte>("state");
            var bait = w.Get<uint>("foodBaitEntityId.id");
            var progress = w.Get<byte>("tamingProgress");
            if (state != s.RawState || bait != s.Bait.Value || progress != s.Progress)
                throw new CommandException("dog observation disagrees with NativeTaming");
            var body = Open(_dog);
            dog = new
            {
                id = _dog.Value, session = body.Session, generation = body.Generation, at = Xyz(pos),
                yaw = World.Transform(_dog)?.YawDegrees, favourite = s.BaitTemplate, range = s.SensorRangeMeters,
                state, bait, progress,
                sensed = w.Get<bool>("hasSensedFoodBait"), ate = w.Get<bool>("hasFullyAtenFoodBait"),
                needy = w.Get<long>("foodBaitNeedinessTimeStamp.value"),
                timer = w.Get<long>("foodBaitEatTimer.value") / 1e9,
                duration = s.EatDuration.TotalSeconds, phase = s.Phase.ToString(), last = s.LastStepBy?.Entity.Id.Value,
            };
        }

        var rows = new List<object>();
        foreach (var name in new[] { "FoodBait_T2_Dog", "FoodBait_T2_Cat" })
        {
            var t = Spawn.Lookup(name) ?? throw new CommandException($"missing template {name}");
            if (t.Name != name) throw new CommandException($"ambiguous template {name}");
            foreach (var id in Spawn.Find(t.Id, max: int.MaxValue))
            {
                var body = Open(id);
                var info = Spawn.Inspect(id) ?? throw new CommandException("bait disappeared during scan");
                if (info.Template != t.Id || !World.TryGetPosition(id, out var at)) throw new CommandException("incomplete bait");
                rows.Add(new { id = id.Value, session = body.Session, generation = body.Generation, name,
                    serial = EntityRef.Of(id).Serial, template = t.Id, at = Xyz(at), used = World.Has(id, "UsedItem"),
                    item = info.ItemId, tracked = info.IsTracked, transient = World.Has(id, "DoNotSave") });
            }
        }
        var row = Capabilities.Get(NativeTaming.BaitCapability);
        var save = Saves.Status;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            load = _load, process = Environment.ProcessId, started = _started, seconds = _seconds, version = Game.KilnVersion,
            policy = row.State.ToString(), reason = row.Reason.ToString(), notices = _notices, spawn = _last,
            step = _step, receipts = _receipts, received = _received,
            dog, baits = rows, result = BaitResult(), world = save?.WorldId, revision = save?.Revision,
            loadedWorld = _loaded?.WorldId, loadedRevision = _loaded?.Revision, newWorld = _loaded?.NewWorld,
            writes = save?.Written, accepted = save?.Accepted, failures = save?.Failed,
        });
    }

    private static string Accept(EntityId bot, EntityId dog)
    {
        if (World.ReadBytes(dog, "InteractionOfferRuntime") is not { Length: >= 0x30 } o) return "accept refused: the dog has no offer";
        var offer = BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(0x28));
        try
        {
            Gameplay.Inject.Interact(bot, dog, offer);
            return $"accept injected (offer {offer:x8})";
        }
        catch (Exception x) { return $"accept not injected: {x.Message}"; }
    }

    // An accepted interaction moves nothing by itself: loot_pickup_item acts only on a LootInteractionEvent. For a client the
    // player's pickup sequence sends it, with the accepted offer (docs/re/taming.md 11). The game compares guest and offer with
    // its own last accept unless the request bypasses that, so this one gets nothing the accept did not win.
    private string Loot(EntityId bot, EntityId bait)
    {
        if (Reflected.Component(bait, "InteractionOfferRuntime") is not { } offer) return "loot refused: no offer on it";
        var guest = offer.Get<uint>("lastAcceptData.guestId.id");
        var id = offer.Get<uint>("lastAcceptData.offerId");
        if (guest != bot.Value) return $"loot refused: the last guest the game accepted there is {guest}, not {bot.Value}";
        if (_placement != bait) (_placement, _receipts, _received) = (bait, 0, null);
        Gameplay.Inject.Loot(bot, bait, id, lootAll: true, bypassInteraction: false);
        return $"loot sent offer {id}";
    }

    // a made-up player (a Steam id nobody in game has): Kiln must refuse the step and play nothing
    private static string PetFor(EntityId dog, ulong steam)
    {
        var r = NativeTaming.PetStep(dog, new PlayerRef(steam, Guid.NewGuid(), EntityRef.None));
        return $"petfor {(r.Ok ? "ok" : r.Reason)}";
    }

    private string HookAs(string mode)
    {
        _hook?.Dispose();
        _hook = null;
        if (mode == "off") return "hook off";
        var outcome = mode == "remove" ? NativeTamedOutcome.Remove : NativeTamedOutcome.Keep;
        _hook = NativeTaming.Hook("game:animal_wildlife_dog_*", new NativeTamingHook
        {
            Progress = e => Log.Info($"taming-flow: HOOK progress {e} by {Who(e.By)} creature {e.CreatureId}"),
            BaitEaten = e => Log.Info($"taming-flow: HOOK bait {e}"),
            Tamed = e =>
            {
                Log.Info($"taming-flow: HOOK tamed {e} by {Who(e.TamedBy)} steps by [{string.Join(", ", e.StepsBy.Select(p => p.Entity.Id.Value))}] creature {e.CreatureId} -> {outcome}");
                return outcome;
            },
        });
        return $"hook {mode}";
    }

    private static string Inv(EntityId bot)
    {
        var inv = Items.Read(bot);
        if (inv is null) return "inv none";
        var names = Items.All.Where(i => i.Name is Bait or Scraps).ToDictionary(i => i.Id, i => i.Name);
        var rows = inv.Slots.Where(s => !s.IsEmpty && names.ContainsKey(s.Item)).Select(s => $"{s.Slot.Value:x}={names[s.Item]}x{s.Count}");
        return "inv " + string.Join(" ", rows);
    }

    private static InventorySlot? SlotOf(EntityId bot, string hex) =>
        Items.Read(bot)?.Slots.FirstOrDefault(s => s.Slot.Value == ulong.Parse(hex, System.Globalization.NumberStyles.HexNumber));

    private string GiveTo(EntityId bot, string[] a)
    {
        var item = a.Length > 1 ? a[1] : throw new CommandException("an item is missing");
        var n = (int)D(a, 2);
        SlotId? slot = a.Length > 3 ? new SlotId(ulong.Parse(a[3], System.Globalization.NumberStyles.HexNumber)) : null;
        var info = Items.All.FirstOrDefault(i => i.Name == item) ?? throw new CommandException($"no item {item}");
        var t = Items.Give(bot, info.Id, n, slot: slot);
        t.ContinueWith(r => Log.Info($"taming-flow: give {item} x{n} -> {(r.IsCompletedSuccessfully ? $"{r.Result.Status} {r.Result.Done} [{string.Join(", ", r.Result.Changes.Select(c => c.ToString()))}] {r.Result.Message}" : r.Exception?.GetBaseException().Message)}"),
            TaskContinuationOptions.ExecuteSynchronously);
        return $"give {item} x{n} submitted";
    }

    private string TakeFrom(EntityId bot, string[] a)
    {
        if (a.Length < 3 || SlotOf(bot, a[1]) is not { IsEmpty: false } slot) return "take: no such slot";
        _paid.Add(ItemCosts.Take(ItemSelection.Of(EntityRef.Of(bot), slot), (int)D(a, 2), Guid.NewGuid()));
        return $"take {_paid.Count - 1} submitted ({slot.Count} in {slot.Slot.Value:x})";
    }

    private string RefundOf(string[] a)
    {
        var k = (int)D(a, 1);
        if (k >= _paid.Count || !_paid[k].IsCompletedSuccessfully) return "refund: no settled receipt";
        while (_refunds.Count <= k) _refunds.Add(Task.FromResult<CostReceipt>(null!));
        _refunds[k] = ItemCosts.Refund(_paid[k].Result, Guid.NewGuid());
        return $"refund {k} submitted";
    }

    private string Receipt(string[] a)
    {
        var k = (int)D(a, 1);
        string Of(Task<CostReceipt> t) => !t.IsCompleted ? "running" : t.Result is not { } r ? "none"
            : $"{r.State} {r.Kind} taken {r.Taken}/{r.Requested} {r.Disposition} refusal {r.Refusal} slot {r.Selection?.Slot.Value:x} '{r.Reason}'";
        return $"receipt {k}: paid {(k < _paid.Count ? Of(_paid[k]) : "none")}; refund {(k < _refunds.Count ? Of(_refunds[k]) : "none")}";
    }
}
