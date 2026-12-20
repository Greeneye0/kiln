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
//                            kiln/control/taming-bait.lab); its answer is logged as "taming-flow: BAIT placebait ..."
//   tf placebaitat ID X Y Z  NativeTaming.PlaceBait(ID, the spot): kept exactly as given
//   tf baitresult            the last placebait's task: running, bait N, none, or what it threw
//   tf oldbait ID [D]        the old dev.32 path (docs/re/taming.md 6), the negative control: Spawn.Entity of its favourite
//                            D m in front at the dog's own height, no ground snap, no pickup guard, no watch
//   tf tplbait ID [D] [NAME] a bait template (its favourite, or NAME) on the ground D m in front, exactly where PlaceBait
//                            puts it, but no guard and no watch: the position control (FoodBait_T2_Cat: wrong favourite)
//   tf baits X Z R           bait entities within R m of (X, bot y, Z): id, template, position, UsedItem (the item use
//                            adds it), whether a protection holds it
//   tf pickup ID             the bot accepts the bait's offer (its pickup, as a player's E): a Kiln bait must be refused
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
    private readonly List<EntityId> _spawned = new();
    private Task<EntityId>? _placed;
    private string _placedNote = "none yet";
    private readonly List<Task<CostReceipt>> _paid = new(), _refunds = new();
    private IDisposable? _hook;
    private EntityId _dog;
    private WorldPosition _dogAt;
    private string _dogNote = "none";

    public override void OnLoad()
    {
        Events.On<NativeTamingProgressEvent>(e => Log.Info($"taming-flow: EVENT progress {e} by {Who(e.By)} creature {e.CreatureId}"));
        Events.On<NativeTamedEvent>(e => Log.Info($"taming-flow: EVENT tamed {e} by {Who(e.TamedBy)} creature {e.CreatureId}"));
        Events.On<NativeBaitEatenEvent>(e => Log.Info($"taming-flow: EVENT bait {e}"));
        Log.Info($"taming-flow: loaded; taming.native {Capabilities.Is(NativeTaming.Capability)}, taming.native_observe {Capabilities.Is(NativeTaming.ObserveCapability)}");
    }

    public override void OnUnload()
    {
        _hook?.Dispose();
        foreach (var e in _spawned) Spawn.Destroy(e);
    }

    private static string Who(PlayerRef? p) => p is { } x ? $"{x} (entity {x.Entity.Id})" : "nobody";

    [Command("tf", Description = "the taming lab driver (lab only)")]
    private string Tf(CommandContext c, [Greedy] string line)
    {
        var a = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (a.Length == 0) throw new CommandException("tf ground|setup|dog|state|pet|petstep|actor|destroy");
        var bot = c.Source.Player;
        if (bot.IsNone || !World.TryGetPosition(bot, out var me)) throw new CommandException("run it as a player in game");
        string reply = a[0] switch
        {
            "ground" => Ground(new WorldPosition(D(a, 1), me.Y + (a.Length > 3 ? D(a, 3) : 8), D(a, 2))),
            "setup" => Setup(me, D(a, 1), D(a, 2), (float)D(a, 3)),
            "dog" => _dog.IsNone ? $"dog none ({_dogNote})" : $"dog {_dog.Value} at {P(_dogAt)}",
            "state" => State(Id(a)),
            "pet" => Pet(bot, Id(a)),
            "petstep" => PetStep(bot, Id(a)),
            "petstep0" => PetStep0(Id(a)),
            "pethost" => PetHost(bot, Id(a)),
            "actor" => Actor(bot),
            "destroy" => Spawn.Destroy(Id(a)) ? "destroyed" : "not destroyed",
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
            "placebait" => PlaceBait(Id(a), null, a.Length > 2 ? D(a, 2) : 2.5),
            "placebaitat" => PlaceBait(Id(a), new WorldPosition(D(a, 2), D(a, 3), D(a, 4)), 2.5),
            "baitresult" => BaitResult(),
            "oldbait" => OldBait(Id(a), a.Length > 2 ? D(a, 2) : 2.5),
            "tplbait" => TemplateBait(Id(a), a.Length > 2 ? D(a, 2) : 2.5, a.Length > 3 ? a[3] : null),
            "baits" => Baits(new WorldPosition(D(a, 1), me.Y, D(a, 2)), a.Length > 3 ? D(a, 3) : 20),
            "pickup" => Pickup(bot, Id(a)),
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
        // the ground below a point just above the bot's feet (the lab's start is the vault, under a roof); else the bot's height
        var from = new WorldPosition(me.X + dx, me.Y + 1.5, me.Z + dz);
        var g = Queries.GroundBelow(from, 20);
        var at = g is { Ok: true, Hit: { } h } ? new WorldPosition(h.Position.X, h.Position.Y + 0.3, h.Position.Z) : new WorldPosition(from.X, me.Y + 0.5, from.Z);
        _dog = EntityId.None;
        _dogNote = "spawning";
        _ = Make();
        return $"setup spawning at {P(at)}";

        async Task Make()
        {
            try
            {
                var e = await Spawn.Entity(DogTemplate, at, yaw, new SpawnOptions { Flags = SpawnFlags.Transient });
                _spawned.Add(e);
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
            var t = NativeTaming.PlaceBait(dog, at, distance);
            _placed = t;
            _placedNote = "running";
            var asked = at is { } p ? $"at {P(p)}" : $"{distance:0.##} m in front";
            t.ContinueWith(r => Log.Info($"taming-flow: BAIT placebait {dog} {asked} -> " +
                (r.IsCompletedSuccessfully ? r.Result.IsNone ? "none" : $"bait {r.Result.Value}" : r.Exception?.GetBaseException().Message)),
                TaskContinuationOptions.ExecuteSynchronously);
            return $"placebait {dog} {asked} submitted ({(t.IsCompleted ? "answered at once" : "waiting for the dog's sensor")})";
        }
        catch (Exception x) when (x is KilnUnavailableException or ArgumentException or InvalidOperationException)
        {
            _placed = null;
            _placedNote = $"threw {x.GetType().Name}: {x.Message}";
            return $"placebait refused: {_placedNote}";
        }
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
        var yaw = (World.Transform(dog)?.YawDegrees ?? 0) * Math.PI / 180;
        return new WorldPosition(p.X + Math.Sin(yaw) * distance, p.Y, p.Z + Math.Cos(yaw) * distance);
    }

    // the old path exactly (NativeTaming.PlaceBait before v1-bait): the template at the dog's height, nothing else
    private string OldBait(EntityId dog, double distance)
    {
        var tpl = Favourite(dog);
        var at = Front(dog, distance);
        Spawn.Entity(tpl, at, options: new SpawnOptions { Flags = SpawnFlags.Transient }).ContinueWith(r =>
        {
            if (r.IsCompletedSuccessfully) _spawned.Add(r.Result);
            Log.Info($"taming-flow: BAIT oldbait {dog} at {P(at)} -> {(r.IsCompletedSuccessfully ? $"bait {r.Result.Value}" : r.Exception?.GetBaseException().Message)}");
        }, TaskContinuationOptions.ExecuteSynchronously);
        return $"oldbait {tpl} at {P(at)} submitted";
    }

    // the same spot PlaceBait picks (the ground below, from 1.5 m above down to 4 m below the dog, 0.05 m up), no guard
    private string TemplateBait(EntityId dog, double distance, string? name)
    {
        var tpl = name is null ? Favourite(dog)
            : Spawn.Templates.FirstOrDefault(t => t.Name == name)?.Id ?? throw new CommandException($"no template {name}");
        var front = Front(dog, distance);
        var g = Queries.GroundBelow(front with { Y = front.Y + 1.5 }, 5.5);
        if (g is not { Ok: true, Hit: { } h }) return $"tplbait: no ground ({g.Reason})";
        var at = h.Position with { Y = h.Position.Y + 0.05 };
        var r = Spawn.TryEntity(tpl, at, 0, new SpawnOptions { Flags = SpawnFlags.Transient });
        if (!r.Ok) return $"tplbait refused: {r.Reason}";
        _spawned.Add(r.Entity.Id);
        return $"tplbait {name ?? "favourite"} {tpl} bait {r.Entity.Id.Value} at {P(at)}";
    }

    private static string Baits(WorldPosition near, double radius)
    {
        var rows = new List<string>();
        var guarded = Gameplay.ProtectedObjects.Select(p => p.Object.Entity).ToHashSet();
        foreach (var t in Spawn.Templates.Where(t => t.Name.StartsWith("FoodBait_", StringComparison.Ordinal)))
            foreach (var e in Spawn.Find(t.Id, near, radius))
                rows.Add($"{e.Value}={t.Name}@{(World.TryGetPosition(e, out var p) ? P(p) : "?")} used {World.Has(e, "UsedItem")} guarded {guarded.Contains(e)}");
        return $"baits {rows.Count}: {string.Join(" | ", rows)}";
    }

    private static string Pickup(EntityId bot, EntityId bait)
    {
        if (World.ReadBytes(bait, "InteractionOfferRuntime") is not { Length: >= 0x30 } o) return "pickup: the bait has no offer";
        var offer = BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(0x28));
        try
        {
            Gameplay.Inject.Interact(bot, bait, offer);
            return $"pickup injected (offer {offer:x8}); read tf inv and tf exists next";
        }
        catch (Exception x) { return $"pickup not injected: {x.Message}"; }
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
