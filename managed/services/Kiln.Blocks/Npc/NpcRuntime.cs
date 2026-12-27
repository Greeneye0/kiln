// SPDX-License-Identifier: MIT
// What creature blocks need while the game runs: brains (the game's AI off for a creature, C# driving it on the tick thread, with a perception of its own,
// since the game's target pass stops with its AI), named pickers and brains for blocks in data files, and effects run by rules.
using System.Numerics;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>
/// Your code in place of the game's AI, for each creature whose behaviour names it: <c>Behaviour = new BehaviourBlock { Brain = () =&gt; new MyBrain() }</c>.
/// <see cref="Tick"/> runs on the tick thread every step, with the whole API. The game's decisions stop for that creature, and so does its perception:
/// <see cref="NpcControl"/> sees for it. What the game's combat states did (blocking, dodging, flanking, hit reactions) is yours to do; the body, its
/// sequences and damage run as before. About 4 µs per creature per step.
/// </summary>
public abstract class NpcBrain
{
    /// <summary>Once, when it takes the creature over.</summary>
    public virtual void Start(NpcControl npc) { }

    /// <summary>Every step while the creature lives.</summary>
    public abstract void Tick(NpcControl npc);

    /// <summary>Once, when the creature is gone or the mod unloads.</summary>
    public virtual void Stop(NpcControl npc) { }
}

/// <summary>One creature as a brain sees and drives it. Tick thread.</summary>
public sealed class NpcControl
{
    internal NpcControl(EntityId entity, NpcCreature block)
    {
        Entity = entity;
        Block = block;
        Perception = new NpcPerception(block.Perception);
    }

    internal NpcPerception Perception { get; }

    /// <summary>How this creature sees: its behaviour's <see cref="BehaviourBlock.Perception"/> as it was when the creature was spawned.</summary>
    [ServerOnly, TickThreadOnly]
    public NpcPerceptionPolicy PerceptionPolicy => Perception.Policy;

    /// <summary>What its sight did so far: how many looks, and how each candidate's line of sight ended.</summary>
    [ServerOnly, TickThreadOnly]
    public NpcPerceptionStats PerceptionStats => Perception.Stats;

    internal NpcCreature Block { get; }
    internal Func<bool>? VillagerCurrent { get; init; }
    internal Func<bool>? VillagerBody { get; init; }
    /// <summary>The brain threw and drives him no more: only its mod can mend that, so it is not started again on him.</summary>
    internal Action? VillagerThrew { get; init; }
    internal bool Started;
    private Creatures.OwnerKey _brainOwner;
    internal bool CanAct => VillagerCurrent == null || NpcRuntime.Drives(this) && VillagerCurrent();
    internal readonly List<EntityId> SeenList = [];
    internal long NextLook;

    /// <summary>The creature's entity.</summary>
    public EntityId Entity { get; }
    /// <summary>The creature block's name.</summary>
    public string Name => Block.Name;
    /// <summary>The creature as rules see it: health, phase, position.</summary>
    public NpcView View => new(Entity);
    /// <summary>Where the creature is in metres, or null when it does not exist or has no transform.</summary>
    public WorldPosition? Position => World.Position(Entity);
    /// <summary>True while the creature exists and is not dead. A creature with no health reading counts as alive.</summary>
    public bool Alive => World.Exists(Entity) && (Creatures.Of(Entity).Inspect() is not { } i || i.HealthMax <= 0 || i.Health > 0);

    /// <summary>Enemies within its sight, nearest first, looked for four times a second. Its own perception: the game's stops with its AI.</summary>
    public IReadOnlyList<EntityId> Seen => SeenList;

    /// <summary>What it is after: the nearest of <see cref="Seen"/> until you set another. Default when there is none.</summary>
    public EntityId Target { get; set; }

    /// <summary>Metres to <see cref="Target"/>, or null.</summary>
    public double? TargetDistance => Target.IsNone || !World.TryGetPosition(Entity, out var a) || !World.TryGetPosition(Target, out var b) ? null : a.DistanceTo(b);

    /// <summary>Seconds since the brain took over.</summary>
    public double Time { get; internal set; }

    /// <summary>Walks (or runs) toward a place: the body turns and moves as its walk or run state plays. Each step's input lasts that step: call it every tick.</summary>
    public void MoveTo(WorldPosition to, bool run = false)
    {
        if (!CanAct || !World.TryGetPosition(Entity, out var at)) return;
        var d = new Vector3((float)(to.X - at.X), 0, (float)(to.Z - at.Z));
        if (d.LengthSquared() < 0.01f)
        {
            Stop();
            return;
        }
        d = Vector3.Normalize(d);
        NpcInput.Write(Entity, d, d, run ? NpcInput.Run : NpcInput.Walk);
    }

    /// <summary>Stands still.</summary>
    public void Stop() { if (CanAct) NpcInput.Write(Entity, Vector3.Zero, null, NpcInput.Zero); }

    /// <summary>Turns toward a place where it stands.</summary>
    public void Face(WorldPosition to)
    {
        if (!CanAct || !World.TryGetPosition(Entity, out var at)) return;
        var d = new Vector3((float)(to.X - at.X), 0, (float)(to.Z - at.Z));
        if (d.LengthSquared() > 0.0001f) NpcInput.Write(Entity, Vector3.Zero, Vector3.Normalize(d), NpcInput.Zero);
    }

    /// <summary>Starts one of its attacks by name: its sequence plays, and its hit lands where it lands. False: no such attack, or another is playing.</summary>
    public bool Attack(string name)
    {
        if (!CanAct || !Block.AttackSequences.TryGetValue(name, out var seq)) return false;
        if (Abilities.SequenceOf(Entity) is { Sequence: not 0 }) return false;
        return Abilities.PlaySequence(Entity, seq, abortCurrent: false);
    }

    /// <summary>Holds a state of its animation while no sequence plays (the state input when nothing else sets one): <see cref="AnimState.Idle"/> to let go.</summary>
    /// <seealso cref="PoseState"/>
    public void Pose(AnimState state)
    {
        if (!CanAct) return;
        var id = state.Hash(Block.Mod);
        if (NpcInput.Pose(Entity, id)) _posed = (state, id);
    }

    // The last state Pose wrote and its id, kept only when the write happened: PoseState names that id by it.
    private (AnimState State, uint Id)? _posed;

    /// <summary>
    /// The state the game holds in this creature's animation state input now (<c>ActorInput.defaultAnimationStateId</c>,
    /// what <see cref="Pose"/> writes), read from the world at each call: the state this control last posed when the input
    /// holds its id; else the engine's state of that id (<see cref="AnimState.Idle"/>, <see cref="AnimState.Walk"/>, ...);
    /// else the game's state by its id (<c>"0x9a3f00c1"</c>, any other id, 0 included). Null when the input can't be read:
    /// the creature is gone or has no input, this build's field is not known, or kiln.world is missing. Since 1.0.
    /// </summary>
    /// <remarks>
    /// <para>A read needs no control of the body, unlike <see cref="Pose"/>: it answers whenever the input can be read, so
    /// it shows what the game holds even after a Pose that did nothing (the brain no longer drives the body, its lease does
    /// not drive it now, or the write did not land), and what another writer (the game, another mod) put there.</para>
    /// <para><c>Pose(npc.PoseState)</c> writes the same id back, for each of the three kinds. A state of this mod's
    /// animation reads by its name only while it is the last one this control posed; otherwise by its id.</para>
    /// <para>One world read per call; nothing is kept but the last state Pose wrote.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    public AnimState? PoseState
    {
        get
        {
            Services.RequireTickThread("NpcControl.PoseState");
            return NpcInput.ReadPose(Entity) is { } id ? StateOf(id) : null;
        }
    }

    // An id of the state input in AnimState terms whose Hash gives the id back: the posed state, the engine's, the game's.
    private AnimState StateOf(uint id) =>
        _posed is { } p && p.Id == id ? p.State
        : AnimState.Engine.FirstOrDefault(e => e.Hash == id).Name is { } engine ? new AnimState(engine)
        : new AnimState($"0x{id:x8}");

    /// <summary>Runs an effect block on what it is after (or on <paramref name="on"/>), with this creature as the one who did it. The effect must be one
    /// the creature's rules or this mod's blocks name, so that its program exists: <see cref="Blocks.Find"/>.</summary>
    public void Effect(string effect, EntityId? on = null)
    {
        if (CanAct) NpcRuntime.RunEffect(Block, effect, Entity, on ?? Target);
    }

    /// <summary>The creature's own changes, as a mod's layers: level, faction, AI values, overrides.</summary>
    public CreatureRef Creature
    {
        get
        {
            if (VillagerCurrent == null) return Creatures.Of(Entity).As(Block.Owner);
            if (!CanAct) throw new InvalidOperationException("The brain no longer drives this villager");
            // A brain's writes end with the lease. Keep the NPC's own AI values under their original owner.
            if (_brainOwner.IsNone) _brainOwner = Creatures.OwnerKey.Named($"brain:{Block.Owner.Name}");
            return Creatures.Of(Entity).As(_brainOwner);
        }
    }

    internal void DropBrainLayers()
    {
        if (!_brainOwner.IsNone && VillagerBody?.Invoke() == true) Creatures.Of(Entity).As(_brainOwner).Reset();
    }

    /// <summary>The pet this creature is, when its body is a pet's of a definition with <see cref="PetMovementMode.Brain"/>
    /// (Kiln.Pets): its owner, its order (Follow, Stay, Attack), the target of an attack and its state; null when it is no
    /// pet. Your brain decides what each order means for it (Kiln changes no lease for an order: the body stays under the
    /// pet's input lease, the game's AI off); the pet's target rule still decides every hit. Since 0.2.0-dev.32.</summary>
    [ServerOnly, TickThreadOnly]
    public PetSnapshot? Pet => PetsRuntime.PetOfBody(Entity)?.Pet;

    /// <summary>The player entity of the pet's owner while they are in game (<see cref="Pet"/>); none otherwise. Since
    /// 0.2.0-dev.32.</summary>
    [ServerOnly, TickThreadOnly]
    public EntityId PetOwner => PetsRuntime.PetOfBody(Entity)?.Owner ?? EntityId.None;

    /// <summary>A brain pet's control (PetBrainHost): the lease it writes under is the pet's, never released here.</summary>
    internal bool AsPet { get; init; }
}

/// <summary>Where a rule's effect lands.</summary>
public enum NpcEffectOn
{
    /// <summary>On the creature's combat target, from the creature. Without one, nothing happens.</summary>
    Target,
    /// <summary>On the creature itself: an area around it reaches its enemies.</summary>
    Self,
}

/// <summary>What creature blocks add to <see cref="Blocks"/> and <see cref="Act"/>.</summary>
public static class NpcBlocksApi
{
    extension(Act)
    {
        /// <summary>Runs an effect block: on the creature's combat target (it did it), or on itself. Queued to the tick thread like <see cref="Act.Custom"/>.</summary>
        public static RuleAction Effect(EffectRef effect, NpcEffectOn on = NpcEffectOn.Target) => NpcRuntime.EffectAction(effect, on);
    }

    extension(Blocks)
    {
        /// <summary>A brain for blocks in data files to name: <c>"brain": "name"</c>. Call in <c>OnLoad</c>. Names are
        /// shared by every mod: the last registration of a name is the one kept, until its mod unloads. A late call (code of
        /// a mod that already unloaded) registers nothing, here and in the pickers below. Read it back with
        /// <see cref="FindBrain"/>; <c>Blocks.Brains</c> lists them all.</summary>
        /// <seealso cref="FindBrain"/>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly
        public static void Brain(string name, Func<NpcBrain> make) =>
            NpcRuntime.Named(NpcRuntime.Brains, name, make, "Blocks.Brain", System.Reflection.Assembly.GetCallingAssembly());

        /// <summary>A target picker for data files: <c>"pickTarget": "name"</c>. Read it back with
        /// <see cref="FindTarget"/>.</summary>
        /// <seealso cref="FindTarget"/>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly
        public static void Target(string name, Func<NpcView, EntityId> pick) =>
            NpcRuntime.Named(NpcRuntime.Targets, name, pick, "Blocks.Target", System.Reflection.Assembly.GetCallingAssembly());

        /// <summary>An attack picker for data files: <c>"pickAttack": "name"</c>. Read it back with
        /// <see cref="FindAttackPicker"/>.</summary>
        /// <seealso cref="FindAttackPicker"/>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly
        public static void AttackPicker(string name, Func<NpcView, string?> pick) =>
            NpcRuntime.Named(NpcRuntime.AttackPicks, name, pick, "Blocks.AttackPicker", System.Reflection.Assembly.GetCallingAssembly());

        /// <summary>A rule condition for data files: <c>{ "custom": "name" }</c>. Runs on the tick thread, as <see cref="Is.Custom"/>.
        /// The same registry as <see cref="Arsenals.Condition"/>: read it back with <see cref="Arsenals.FindCondition"/>.</summary>
        /// <seealso cref="Arsenals.FindCondition"/>
        public static void Condition(string name, Func<NpcView, bool> check, double every = 1) => Arsenals.Condition(name, check, every);

        /// <summary>A rule action for data files: <c>{ "custom": "name" }</c>. Runs on the tick thread. The same registry as
        /// <see cref="Arsenals.Action"/>: read it back with <see cref="Arsenals.FindAction"/>.</summary>
        /// <seealso cref="Arsenals.FindAction"/>
        public static void Action(string name, Action<NpcView> run) => Arsenals.Action(name, run);

        /// <summary>The brain <see cref="Brain"/> keeps for <paramref name="name"/>, as data files name it: whose it is
        /// (<see cref="NamedCodeInfo.Mod"/>, <see cref="NamedCodeInfo.Mine"/>), never the code. Null when no loaded mod or
        /// Kiln registered it (also once its mod unloaded: its names go with it), and for a late call (code of a mod that
        /// already unloaded). A name registered in a mod's OnLoad reads back at once, from every mod. Any thread.
        /// <c>Blocks.Brains</c> lists them all. Since 1.0.</summary>
        /// <param name="name">The name as given to <see cref="Brain"/> (ordinal).</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
        /// <seealso cref="Brain"/>
        [AnyThread]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
        public static NamedCodeInfo? FindBrain(string name) =>
            NpcRuntime.NamedInfo("Blocks.FindBrain", System.Reflection.Assembly.GetCallingAssembly(), NpcRuntime.Brains, name);

        /// <summary>Every brain <see cref="Brain"/> keeps now, by name (ordinal): every mod's and Kiln's,
        /// <see cref="NamedCodeInfo.Mine"/> marking the calling mod's. Empty for a late call. Any thread. Since 1.0.</summary>
        /// <seealso cref="FindBrain"/>
        [AnyThread]
        public static IReadOnlyList<NamedCodeInfo> Brains
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
            get => NpcRuntime.NamedInfos("Blocks.Brains", System.Reflection.Assembly.GetCallingAssembly(), NpcRuntime.Brains);
        }

        /// <summary>The target picker <see cref="Target"/> keeps for <paramref name="name"/>: whose it is, never the code.
        /// Null when none is registered under it (also once its mod unloaded), and for a late call. Any thread.
        /// <c>Blocks.Targets</c> lists them all. Since 1.0.</summary>
        /// <param name="name">The name as given to <see cref="Target"/> (ordinal).</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
        /// <seealso cref="Target"/>
        [AnyThread]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
        public static NamedCodeInfo? FindTarget(string name) =>
            NpcRuntime.NamedInfo("Blocks.FindTarget", System.Reflection.Assembly.GetCallingAssembly(), NpcRuntime.Targets, name);

        /// <summary>Every target picker <see cref="Target"/> keeps now, by name (ordinal), every mod's and Kiln's. Empty for
        /// a late call. Any thread. Since 1.0.</summary>
        /// <seealso cref="FindTarget"/>
        [AnyThread]
        public static IReadOnlyList<NamedCodeInfo> Targets
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
            get => NpcRuntime.NamedInfos("Blocks.Targets", System.Reflection.Assembly.GetCallingAssembly(), NpcRuntime.Targets);
        }

        /// <summary>The attack picker <see cref="AttackPicker"/> keeps for <paramref name="name"/>: whose it is, never the
        /// code. Null when none is registered under it (also once its mod unloaded), and for a late call. Any thread.
        /// <c>Blocks.AttackPickers</c> lists them all. Since 1.0.</summary>
        /// <param name="name">The name as given to <see cref="AttackPicker"/> (ordinal).</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
        /// <seealso cref="AttackPicker"/>
        [AnyThread]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
        public static NamedCodeInfo? FindAttackPicker(string name) =>
            NpcRuntime.NamedInfo("Blocks.FindAttackPicker", System.Reflection.Assembly.GetCallingAssembly(), NpcRuntime.AttackPicks, name);

        /// <summary>Every attack picker <see cref="AttackPicker"/> keeps now, by name (ordinal), every mod's and Kiln's.
        /// Empty for a late call. Any thread. Since 1.0.</summary>
        /// <seealso cref="FindAttackPicker"/>
        [AnyThread]
        public static IReadOnlyList<NamedCodeInfo> AttackPickers
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
            get => NpcRuntime.NamedInfos("Blocks.AttackPickers", System.Reflection.Assembly.GetCallingAssembly(), NpcRuntime.AttackPicks);
        }

        /// <summary>Spawns a creature block of this mod (or <c>"other-mod:name"</c>) with all its parts. Tick thread.</summary>
        public static Task<EntityId> Spawn(string creature, WorldPosition at, float yawDegrees = 0, CreatureSpawnOptions? options = null)
        {
            var h = (creature.Contains(':') ? Blocks.Find(creature[(creature.IndexOf(':') + 1)..], creature[..creature.IndexOf(':')]) : Blocks.Find(creature)) as CreatureHandle
                    ?? throw new KeyNotFoundException($"no creature block \"{creature}\"");
            return h.Spawn(at, yawDegrees, options);
        }
    }
}

/// <summary>
/// What a creature block registers in the server world: its arsenal, variant and spawn rules. On the tick thread of a server they are written at once
/// (a dedicated server runs OnLoad and data files there). A game client runs OnLoad off the tick thread, and has a server world only while it hosts one:
/// there they wait, and are written on the tick thread of the first server world that runs, before anything of it spawns. A client joined to another
/// server never needs them: the creature's mind is that server's.
/// </summary>
internal static class NpcServerSide
{
    private static readonly object Gate = new();
    private static readonly List<(ModBlocks Mod, string Block, Action Run)> Pending = [];
    private static IDisposable? _tick;

    // where it runs: the tick thread, a game client, a server world running here (tests put their own in)
    internal static Func<bool> OnTickThread = () => Game.IsTickThread;
    internal static Func<bool> IsClient = () => BlocksBridge.IsClient;
    internal static Func<bool> ServerRunning = () => Lifecycle.IsServerRunning;

    /// <summary>Server-world work can run here and now: the tick thread of a server, or of a client that hosts the world that runs.</summary>
    public static bool Now => OnTickThread() && (!IsClient() || ServerRunning());

    /// <summary>How many wait for a server world.</summary>
    public static int Waiting
    {
        get { lock (Gate) return Pending.Count; }
    }

    /// <summary>Runs <paramref name="run"/> now if it can (see <see cref="Now"/>), otherwise at the first step of a server world here.</summary>
    public static void Post(ModBlocks mod, string block, Action run)
    {
        if (Now)
        {
            Run(mod, block, run);
            return;
        }
        lock (Gate)
        {
            Pending.Add((mod, block, run));
            _tick ??= BlocksBridge.AddTick("kiln creature blocks: server world", OnTick);
        }
    }

    /// <summary>A block's server-world part was refused after its Define returned: an error of the mod, by block and field, as a data file's are.</summary>
    public static void Fail(ModBlocks mod, string message)
    {
        lock (mod.Errors) mod.Errors.Add(message);
        mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Error, $"blocks: {mod.Id}: {message}");
    }

    internal static void OnTick(ulong step)
    {
        if (!Now) return;   // a client's menu, or its own world joined to another server: nothing of a creature's mind runs here
        List<(ModBlocks Mod, string Block, Action Run)> work;
        lock (Gate)
        {
            work = Pending.ToList();
            Pending.Clear();
        }
        foreach (var (mod, block, run) in work) Run(mod, block, run);
    }

    private static void Run(ModBlocks mod, string block, Action run)
    {
        try { run(); }
        catch (BlockError e) { Fail(mod, e.Message); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidOperationException or KeyNotFoundException) { Fail(mod, $"block {block}: {e.Message}"); }
    }
}

/// <summary>What <see cref="Blocks.Define{T}"/> gives back for a creature: its variant, template and arsenal, and a way to spawn it.</summary>
public sealed class CreatureHandle : BlockHandle<CreatureBlock>
{
    internal CreatureHandle(string mod, string name, Guid guid, string gameName, CreatureBlock block, NpcCreature c) : base(mod, name, guid, gameName, block) => Info = c;

    internal NpcCreature Info { get; }
    /// <summary>The kiln.creatures variant every creature of this block is: <c>/creature spawn</c> takes it.</summary>
    public string Variant => Info.Variant;
    /// <summary>The template its creatures are: a game creature's, or a new one for a body of its own.</summary>
    public string Template => Info.Template;
    /// <summary>Its arsenal, when its behaviour has attacks or rules; null otherwise.</summary>
    public Guid? Arsenal => Info.Arsenal;
    /// <summary>The state ids its animation answers to, by name.</summary>
    public IReadOnlyDictionary<string, uint> States => Info.States;
    /// <summary>The body's checked flight animation state IDs, when supplied by its cook.</summary>
    public CreatureFlightStates? FlightStates { get; internal init; }
    /// <summary>The body's verified named points. Names are case-sensitive.</summary>
    public IReadOnlyDictionary<string, BodyAttachmentPoint> AttachmentPoints { get; internal init; } =
        System.Collections.Frozen.FrozenDictionary<string, BodyAttachmentPoint>.Empty;
    /// <summary>The body's verified joint-attached combat hit shapes, in authored order. Empty when none were declared. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public IReadOnlyList<BodyHitShape> HitShapes { get; internal init; } = [];
    /// <summary>The body's authored visual extents, when supplied.</summary>
    public BodyVisualBounds? VisualBounds { get; internal init; }

    /// <summary>The creature's name as players read it: never null or empty, and never the <c>mod:name</c> id
    /// (docs/kiln/modding/display-names.md). The first of: <see cref="CreatureBlock.Name"/>; on a game body, the name of
    /// the game's creature it is (<see cref="CreatureTemplate.DisplayName"/>, when the game or Kiln's catalog names it);
    /// a name made from the block's name (<c>"war-horse"</c> is "War Horse"). Since 0.2.0-dev.33.</summary>
    /// <remarks>Any thread. Read again at each call: the game's name is there once the creature catalog is.</remarks>
    public string DisplayName => PlayerName.Name;

    /// <summary>Where <see cref="DisplayName"/> comes from: <see cref="DisplayNameSource.Mod"/> for
    /// <see cref="CreatureBlock.Name"/>, the game creature's source (<see cref="DisplayNameSource.Game"/> or
    /// <see cref="DisplayNameSource.Catalog"/>), or <see cref="DisplayNameSource.Derived"/> for a name made from the
    /// block's name. Since 0.2.0-dev.33.</summary>
    public DisplayNameSource DisplayNameSource => PlayerName.Source;

    internal (string Name, DisplayNameSource Source) PlayerName => NameOf(Block.Name, Name, GameTemplate);

    /// <summary>The game creature this one is, on a game body; null on a body of the mod's own (a new template, which
    /// the game has no name for).</summary>
    private string? GameTemplate => Info.TemplateGuid == Guid.Empty ? Info.Template : null;

    /// <summary>Tests: the game's name of a creature template, instead of the creature catalog.</summary>
    internal static Func<string, (string Name, DisplayNameSource Source)?>? GameNameOverride;

    /// <summary>The name chain of <see cref="DisplayName"/>: the block's Name, the game creature's name, the block's
    /// name as words. Never throws.</summary>
    internal static (string Name, DisplayNameSource Source) NameOf(string? blockName, string key, string? gameTemplate)
    {
        if (DisplayNames.Clean(blockName) is { } own) return (own, DisplayNameSource.Mod);
        if (gameTemplate is not null && GameName(gameTemplate) is { } game) return game;
        return (DisplayNames.FromKilnName(key), DisplayNameSource.Derived);
    }

    private static (string Name, DisplayNameSource Source)? GameName(string template)
    {
        try
        {
            if (GameNameOverride is { } over) return over(template) is { } o && DisplayNames.Clean(o.Name) is { } n ? (n, o.Source) : null;
            // a name made from the template's debug name is no game name: the block's own name says more
            if (NpcCompiler.GameTemplate(template) is not { } t || t.DisplayNameSource == DisplayNameSource.Derived) return null;
            return DisplayNames.Clean(t.DisplayName) is { } name ? (name, t.DisplayNameSource) : null;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;  // no catalog to ask: the block's name below
        }
    }

    /// <summary>Starts selecting authored gaits from this body's measured speed on each authoritative server step.
    /// Returns null when the animation declares no speed gaits. Call after the caller's ground control lease is Active.
    /// While the creature is in the air the driver waits; it goes on after the touch-down (since 0.2.0-dev.33.28).</summary>
    [ServerOnly]
    [TickThreadOnly]
    public CreatureGaitDriver? StartGaits(ControlLeaseId lease, int priority = 0)
    {
        if (lease.Value == 0) throw new ArgumentException("A control lease is required.", nameof(lease));
        Game.AssertTickThread();
        return Info.Gaits is { } gaits ? CreatureGaitDriver.Start(gaits, Info.TemplateGuid, lease, priority) : null;
    }

    /// <summary>Starts selecting authored gaits for the calling mod's active ride on this creature template.
    /// Returns null when the animation declares no speed gaits. The driver stops when the seat ends. While the creature is
    /// in the air the driver waits; it goes on after the touch-down (since 0.2.0-dev.33.28).</summary>
    /// <param name="ride">The active ride ID returned by <see cref="RideSeats.Board"/>.</param>
    /// <param name="priority">Animation layer priority. Higher priority requests take precedence.</param>
    /// <exception cref="ArgumentException"><paramref name="ride"/> does not identify a session.</exception>
    /// <exception cref="InvalidOperationException">The caller lacks a current active ride and ground lease
    /// on a body of this template in the authoritative server world.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public CreatureGaitDriver? StartGaits(RideSessionId ride, int priority = 0)
    {
        if (ride.Sequence == 0) throw new ArgumentException("A ride session is required.", nameof(ride));
        Game.AssertTickThread();
        if (Info.Gaits is not { } gaits) return null;
        var source = RideSeats.GaitSource(ride);
        return CreatureGaitDriver.Start(gaits, Info.TemplateGuid, source.Lease, priority, source.IsActive);
    }

    /// <summary>Spawns one with all its parts. Tick thread.</summary>
    /// <exception cref="ArgumentException">The block was left out (<see cref="BlockHandle.LeftOut"/>): there is no such creature
    /// in this game. As every failure of a spawn, it comes out of the task.</exception>
    public async Task<EntityId> Spawn(WorldPosition at, float yawDegrees = 0, CreatureSpawnOptions? options = null)
    {
        if (LeftOut != null) throw new ArgumentException(LeftOutBlocks.Gone(this));
        var e = await Creatures.Spawn(Info.Variant, at, yawDegrees, options);
        NpcRuntime.Spawned(Info, e);
        AiRuntime.Spawned(Info, e);   // npcai
        return e;
    }
}

/// <summary>The result of defining a roster NPC block.</summary>
public sealed class NpcHandle : BlockHandle<NpcBlock>
{
    internal NpcHandle(string mod, string name, Guid guid, string gameName, NpcBlock block,
        IReadOnlyDictionary<string, BodyAttachmentPoint> points, BodyVisualBounds? visualBounds) : base(mod, name, guid, gameName, block)
    {
        AttachmentPoints = points;
        VisualBounds = visualBounds;
    }

    /// <summary>The body's verified named points. Names are case-sensitive.</summary>
    public IReadOnlyDictionary<string, BodyAttachmentPoint> AttachmentPoints { get; }
    /// <summary>The body's authored visual extents, when supplied.</summary>
    public BodyVisualBounds? VisualBounds { get; }

    /// <summary>The NPC's name as players read it, in English (<see cref="NpcBlock.Name"/>).</summary>
    public string DisplayName => Block.Name;

    /// <summary>True when this villager was defined with a crafting workshop of its own (<see cref="RosterBlock.OwnWorkshop"/>). Since 1.0.</summary>
    public bool HasOwnWorkshop { get; internal init; }

    /// <summary>The workshop id this villager runs (FNV-1a of <see cref="WorkshopGuid"/> when <see cref="HasOwnWorkshop"/>,
    /// else its explicit or body workshop id; 0 when none). Matches <see cref="KnowledgeNpc.Workshop"/>. Since 1.0.</summary>
    public uint WorkshopId { get; internal init; }

    /// <summary>The workshop GUID when <see cref="HasOwnWorkshop"/> is true; null otherwise. Since 1.0.</summary>
    public Guid? WorkshopGuid { get; internal init; }

    /// <summary>The authored profession / workshop label (<see cref="RosterBlock.Profession"/>), or null when not set. Since 1.0.</summary>
    public UiText? Profession => Block.Roster?.Profession;

    /// <summary>The profession label players see, never null or empty: <see cref="Profession"/> in the current language when set,
    /// else this villager's name in that language or <see cref="DisplayName"/>. Since 1.0.</summary>
    public string ProfessionDisplayName => ProfessionDisplayNameIn(null);

    /// <summary>The profession label in <paramref name="language"/> (<c>"de-de"</c>; null or <c>""</c> for the game's text language),
    /// never null or empty: <see cref="Profession"/> when set, else this villager's name in that language or <see cref="DisplayName"/>. Since 1.0.</summary>
    public string ProfessionDisplayNameIn(string? language)
    {
        var lang = string.IsNullOrWhiteSpace(language) ? Game.Language : language;
        if (Profession is { } p && p.For(lang) is { } s && !string.IsNullOrWhiteSpace(s)) return s;
        if (Block.Names is { Count: > 0 } names)
        {
            var key = lang.Trim().Replace('_', '-').ToLowerInvariant();
            foreach (var (k, v) in names)
                if (k.Trim().Replace('_', '-').Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
                    return v;
            var dash = key.IndexOf('-');
            if (dash > 0)
            {
                var primary = key[..dash];
                foreach (var (k, v) in names)
                    if (k.Trim().Replace('_', '-').Equals(primary, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
                        return v;
            }
        }
        return DisplayName;
    }

    /// <summary>The <c>LocaTagId</c> written into <c>NpcResource.workshopLabel</c> (and <c>WorkshopResource.name</c> when
    /// <see cref="HasOwnWorkshop"/>); 0 when the base body's label is kept unchanged. Since 1.0.</summary>
    public uint WorkshopLabelTag { get; internal init; }

    /// <summary>The placement preview model authored in <see cref="RosterBlock.PreviewModel"/>, or null when not set. Since 1.0.</summary>
    public string? PreviewModel => Block.Roster?.PreviewModel;

    /// <summary>His fighting mind (<see cref="NpcBlock.AI"/>, <see cref="NpcBlock.Behaviour"/>) as it was compiled; null without one.</summary>
    internal VillagerMind? Mind { get; init; }
    /// <summary>The workshop reference recipes targeting this villager use ("workshop:&lt;guid&gt;" or "0x…"); null when none.</summary>
    internal string? Station { get; init; }
    /// <summary>With <see cref="HasOwnWorkshop"/>: the game workshop id ("0x…") whose crafting menu tabs are borrowed.</summary>
    internal string? Menu { get; init; }
    /// <summary>With <see cref="HasOwnWorkshop"/>: the summon tool's debug name (used as RecipeDefinition.StationItem).</summary>
    internal string? SummonItemName { get; init; }
    /// <summary>With <see cref="HasOwnWorkshop"/>: the station-menu origin used by <see cref="StationMenus.DefineForNpc"/> and inline tabs.</summary>
    internal StationMenuCompiler.Station? MenuStation { get; init; }
}

/// <summary>A creature block as the runtime knows it.</summary>
internal sealed class NpcCreature
{
    public required string Mod;
    public required string Name;
    public required string Variant;
    public required string Template;
    public Guid TemplateGuid;
    public Guid? Arsenal;
    public required Creatures.OwnerKey Owner;
    public Func<NpcBrain>? Brain;
    public double Sight = 30;
    public Faction? Faction;
    /// <summary>How its brain sees (BehaviourBlock.Perception), copied to each creature's control.</summary>
    public NpcPerceptionPolicy Perception = new();
    /// <summary>The mod instance that defined it: its brain's callbacks and its sight run as that mod.</summary>
    public ModContext? Context;
    /// <summary>A villager without a combat body: no arsenal, so no rules and no attacks of his.</summary>
    public bool NoRules;
    /// <summary>Why a villager's movement lease was refused last; null once one was given.</summary>
    public string? LeaseWhy;
    public Dictionary<string, uint> States = new(StringComparer.Ordinal);
    public GaitProfile? Gaits;
    public IReadOnlyList<HitShapeGroup> HitShapeGroups = [];
    internal OfferGeometry? PromptBody;
    public Dictionary<string, Guid> AttackSequences = new(StringComparer.Ordinal);
    public Dictionary<string, (Guid Program, NpcEffectOn On)> Effects = new(StringComparer.Ordinal);
}

/// <summary>The game's per-entity input: where a body is told to go. Offsets come from the game's reflection, through a template's own copy of the component.</summary>
internal static class NpcInput
{
    public const uint Zero = 0, Walk = 2, Run = 3;
    private static int _move = -1, _look = -1, _speed = -1, _state = -1, _speedSize = 4;
    private static bool _tried, _warned;

    private static bool Resolve()
    {
        if (_tried) return _move >= 0;
        _tried = true;
        try
        {
            var t = Content.Templates.Get("Enemy_Vukah_Melee");
            if (t == null) return false;
            long Address(string path) => t.GetJson(path)?["address"]?.GetValue<long>() ?? -1;
            var at = Address("ActorInput");
            if (at <= 0) return false;
            int Off(string f) => Address($"ActorInput.{f}") is var a and > 0 ? (int)(a - at) : -1;
            _state = Off("defaultAnimationStateId");
            _move = Off("desiredWorldMoveInput");
            _look = Off("desiredWorldLookDirection");
            _speed = Off("locomotionSpeed");
            if (t.GetJson("ActorInput.locomotionSpeed")?["type"]?.ToString() is { } type && (type.Contains("uint8") || type.Contains("enum8"))) _speedSize = 1;
            BlocksBridge.Log(LogLevel.Info, $"blocks: creature input: state +0x{_state:x}, move +0x{_move:x}, look +0x{_look:x}, speed +0x{_speed:x} ({_speedSize} B)");
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: creature input is not known on this build, brains can't move bodies: {e.Message}");
        }
        return _move >= 0;
    }

    private static bool Authorized(EntityId e) =>
        Leases.TryGetValue(e.Value, out var lease) ? CreatureControl.CanDriveNow(lease) : !PetsRuntime.IsPetBody(e);

    /// <summary>The broker's lease each brain-driven body is moved under (NpcRuntime.Spawned); none when creature_control is off.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, ControlLeaseId> Leases = new();

    /// <summary>Whose creature each leased body is (its block's owner key and name), for the fallback when its lease fails.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (Creatures.OwnerKey Owner, string Name)> Leased = new();

    /// <summary>Bodies whose brain has no movement lease: Kiln switched the game's AI off for them itself, as the owner
    /// named here, and gives it back when the brain goes (with a lease the broker does both).</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Creatures.OwnerKey> AiOff = new();

    /// <summary>The game's AI switch of one body, as a layer of <paramref name="owner"/> (tests put their own here).</summary>
    internal static Action<EntityId, Creatures.OwnerKey, bool> AiSwitch = static (e, owner, on) => Creatures.Of(e).As(owner).AiEnabled = on;

    /// <summary>The game's AI off for a body whose brain runs without a lease. Throws what the switch throws.</summary>
    internal static void SwitchAiOff(EntityId e, Creatures.OwnerKey owner)
    {
        AiSwitch(e, owner, false);
        AiOff[e.Value] = owner;
    }

    /// <summary>The brain is gone: the game's AI has the body again, if Kiln had switched it off for that brain. At a mod's
    /// unload (<paramref name="unloading"/>) its own layers go by themselves; a layer of its data files' owner does not.</summary>
    internal static void GiveAiBack(EntityId e, bool unloading = false)
    {
        if (!AiOff.TryRemove(e.Value, out var owner) || (unloading && owner.Mod is not null) || !World.Exists(e)) return;
        try { AiSwitch(e, owner, true); }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: the game's AI could not be turned on again for {e}, whose brain is gone: {x.Message}");
        }
    }

    public static void Write(EntityId e, Vector3 move, Vector3? look, uint speed)
    {
        // a body under a lease moves only while the broker says this lease drives it (its SteeringAgent removed, the AI held
        // off): Pending, Preempted (a rider), released or lost, nothing is written. A pet's body is written only under the
        // pet's lease (a brain pet's), never without one
        if (!Authorized(e)) return;
        if (!Resolve())
        {
            if (!_warned) BlocksBridge.Log(LogLevel.Warn, "blocks: a brain asked a body to move, and this build's input fields were not found");
            _warned = true;
            return;
        }
        World.TryWrite(e, "ActorInput", _move, move);
        if (look is { } l && _look >= 0) World.TryWrite(e, "ActorInput", _look, l);
        // locomotionSpeed is a one-byte LocomotionSpeedSelector (kiln.creature_control's layout guard checks it): a wider store
        // would overwrite lastLocomotionSpeed beside it
        if (_speed >= 0) World.TryWrite(e, "ActorInput", _speed, (byte)speed);
    }

    /// <summary>Writes the state input; true when the store happened (NpcControl.Pose keeps the state then).</summary>
    public static bool Pose(EntityId e, uint state)
    {
        if (!Authorized(e)) return false;
        return Resolve() && _state >= 0 && World.TryWrite(e, "ActorInput", _state, state);
    }

    /// <summary>The state input the entity holds now (NpcControl.PoseState), read whoever drives it: no lease is asked.
    /// Null when it can't be read: no kiln.world, this build's field not known, no such entity or input.</summary>
    public static uint? ReadPose(EntityId e)
    {
        if (!World.Available || !Resolve() || _state < 0) return null;
        if (_state == 0) return World.TryRead<uint>(e, "ActorInput", out var held) ? held : null;  // the field is first on today's build
        var bytes = World.ReadBytes(e, "ActorInput");
        return bytes != null && bytes.Length >= _state + sizeof(uint) ? BitConverter.ToUInt32(bytes, _state) : null;
    }
}

internal static class NpcRuntime
{
    internal static readonly Dictionary<string, Func<NpcBrain>> Brains = new(StringComparer.Ordinal);
    internal static readonly Dictionary<string, Func<NpcView, EntityId>> Targets = new(StringComparer.Ordinal);
    internal static readonly Dictionary<string, Func<NpcView, string?>> AttackPicks = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, NpcCreature> ByVariant = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, (NpcControl Control, NpcBrain Brain)> Driven = new();
    private static readonly Dictionary<int, (EffectRef Effect, NpcEffectOn On)> PendingEffects = new();
    private static IDisposable? _tick;
    private static long _ticks, _brainTicks;
    private static int _nextEffect = 1;
    private static bool _unleased, _leaseWatch;

    /// <summary>Steps brains ran, all creatures together; and how many creatures are driven now.</summary>
    internal static (long Ticks, int Driven) Counters
    {
        get { lock (Gate) return (_brainTicks, Driven.Count); }
    }

    // Data definitions may compile with no mod on the stack. Keep the registration's exact owner
    // beside its callback, including registrations made from shared libraries.
    private static readonly Dictionary<(object Table, string Name), ModContext> NamedOwners = [];

    // Whose name it is: the mod whose callback runs on this thread; with no mod on it (a live mod's own thread, a timer, an
    // await), the mod whose code the callback is, else the calling code's (1.0, decision 3), so the mod's unload takes it. The
    // name itself carries no owner: data finds it as before. A late call (code of a mod that already unloaded) names nothing:
    // it replaced the next load's code with the gone one's, for good. The unloading instance's own call gets 33.23's argument
    // checks, then names nothing.
    internal static void Named<T>(Dictionary<string, T> table, string name, T value, string api = "Blocks.Brain",
        System.Reflection.Assembly? calling = null) where T : Delegate
    {
        if (!ModContext.TryCallerOrRetired(api, calling, out var caller, value)) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        if (ModContext.LateCall(api, caller)) return;
        lock (Gate)
        {
            var key = (table, name);
            if (caller is { } owner)
            {
                if (owner.Unloading || !owner.Alive) return;
                void Remove()
                {
                    lock (Gate)
                        if (NamedOwners.GetValueOrDefault(key) == owner)
                        {
                            NamedOwners.Remove(key);
                            table.Remove(name);
                        }
                }
                if (NamedOwners.GetValueOrDefault(key) != owner && !owner.TryOnRetiring(Remove)) return;
                if (!owner.Alive) return;
                NamedOwners[key] = owner;
            }
            else NamedOwners.Remove(key);
            table[name] = value;
        }
    }

    internal static T? Callback<T>(Dictionary<string, T> table, T? direct, string? name, ModContext? source, out ModContext? owner)
        where T : Delegate
    {
        lock (Gate)
        {
            if (direct != null)
            {
                owner = ModContext.OwnerOf(direct) ?? source;
                return direct;
            }
            owner = null;
            if (name == null || !table.TryGetValue(name, out var callback)) return null;
            owner = NamedOwners.GetValueOrDefault((table, name)) ?? ModContext.OwnerOf(callback) ?? source;
            return callback;
        }
    }

    internal static T? Lookup<T>(Dictionary<string, T> table, string name) where T : class
    {
        lock (Gate) return table.TryGetValue(name, out var v) ? v : null;
    }

    // ---- the read-back of Named (Blocks.FindBrain, FindTarget, FindAttackPicker and their lists; since 1.0) ----

    /// <summary>The entry <see cref="Named"/> keeps for <paramref name="name"/> in <paramref name="table"/>, for the read
    /// <paramref name="api"/>: whose it is, never the code. Null for none, for a gone owner's leftover, and for a late
    /// call. Any thread.</summary>
    internal static NamedCodeInfo? NamedInfo<T>(string api, System.Reflection.Assembly calling, Dictionary<string, T> table, string name)
        where T : Delegate
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!ModContext.TryReader(api, calling, out var reader)) return null;
        lock (Gate) return table.TryGetValue(name, out var code) ? NamedEntry(table, name, code, reader) : null;
    }

    /// <summary>Every entry of <paramref name="table"/> by name (ordinal), for the read <paramref name="api"/>; empty for a
    /// late call. Any thread.</summary>
    internal static IReadOnlyList<NamedCodeInfo> NamedInfos<T>(string api, System.Reflection.Assembly calling, Dictionary<string, T> table)
        where T : Delegate
    {
        if (!ModContext.TryReader(api, calling, out var reader)) return [];
        var list = new List<NamedCodeInfo>();
        lock (Gate)
            foreach (var (name, code) in table.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                if (NamedEntry(table, name, code, reader) is { } info)
                    list.Add(info);
        return list;
    }

    // The owner as Callback finds it when Kiln runs the code (the registration's, else the mod whose code it is); an entry
    // whose owner is gone is a leftover no read reports (its mod unloaded: Kiln runs none of its code). Under Gate.
    private static NamedCodeInfo? NamedEntry<T>(Dictionary<string, T> table, string name, T code, ModContext? reader) where T : Delegate
    {
        var owner = NamedOwners.GetValueOrDefault((table, name)) ?? ModContext.OwnerOf(code);
        return owner is { Gone: true } ? null : NamedCodeInfo.Of(name, owner, reader);
    }

    // ---- effects from rules ----

    /// <summary>A rule action that runs an effect: a placeholder the creature's compile replaces with the effect's program.</summary>
    internal static RuleAction EffectAction(EffectRef effect, NpcEffectOn on)
    {
        lock (Gate)
        {
            var id = _nextEffect++;
            PendingEffects[id] = (effect, on);
            return new RuleAction(new JsonObject { ["blocksEffect"] = id });
        }
    }

    internal static (EffectRef Effect, NpcEffectOn On)? EffectOf(RuleAction a)
    {
        if (a.Json["blocksEffect"]?.GetValue<int>() is not { } id) return null;
        lock (Gate) return PendingEffects.TryGetValue(id, out var v) ? v : null;
    }

    internal static void RunEffect(NpcCreature c, string effect, EntityId by, EntityId on)
    {
        if (!c.Effects.TryGetValue(effect, out var p))
            throw new KeyNotFoundException(c.NoRules
                ? $"npc {c.Name} has no effect \"{effect}\": a villager without a combat body has no rules to name one in. Run it with Abilities.RunImpact, or add combat and name it in a rule of his behaviour"
                : $"creature {c.Name} has no effect \"{effect}\": name it in one of its rules");
        RunProgram(c, p.Program, p.On, by, on);
    }

    internal static void RunProgram(NpcCreature c, Guid program, NpcEffectOn on, EntityId by, EntityId target)
    {
        if (!World.TryGetPosition(by, out var at)) return;
        if (on == NpcEffectOn.Target)
        {
            if (target.IsNone || !World.Exists(target)) return;
            if (World.TryGetPosition(target, out var tp)) at = tp;
        }
        var options = new ImpactOptions { Root = by, Tag = $"blocks:{c.Mod}:{c.Name}", Configs = on == NpcEffectOn.Target ? new ImpactConfigs { [$"0x{EffectEmitter.CfgTarget:x8}"] = target } : null };
        var t = Abilities.RunProgram(program, at, options);
        if (t.IsFaulted) BlocksBridge.Log(LogLevel.Warn, $"blocks: creature {c.Name}: an effect did not start: {t.Exception?.GetBaseException().Message}");
    }

    // ---- creatures and brains ----

    internal static void Register(NpcCreature c)
    {
        lock (Gate) ByVariant[c.Variant] = c;
        if (c.PromptBody != null) OfferReach.Geometry = OfferGeometry.Read;
        if (c.HitShapeGroups.Count > 0 || HitShapesRuntime.TryGetProfile(c.Variant, c.TemplateGuid) != null)
            HitShapesRuntime.Register(c);
        if (c.Brain == null && c.HitShapeGroups.Count == 0) return;
        EnsureTick();
        if (c.Brain != null) PetsRuntime.Brains ??= PetBrainHost.Instance;   // a creature with a brain may be a brain pet (PetMovementMode.Brain)
    }

    internal static void Forget(string modId)
    {
        if (string.IsNullOrEmpty(modId)) return;
        List<NpcControl> gone;
        lock (Gate)
        {
            foreach (var key in ByVariant.Where(kv => string.Equals(kv.Value.Mod, modId, StringComparison.Ordinal)).Select(kv => kv.Key).ToList())
                ByVariant.Remove(key);
            // its brains go with it: kept, they were skipped every tick for good, the body never driven by the mod's next load
            // (Spawned saw it driven) and the old brains held the unloaded code. No Stop into the mod that is going away.
            // The roster detaches pets next. It still needs their brains and leases to run Stop exactly once.
            gone = Driven.Values.Where(d => !d.Control.AsPet && string.Equals(d.Control.Block.Mod, modId, StringComparison.Ordinal))
                .Select(d => d.Control).ToList();
            foreach (var ctl in gone) Driven.Remove(ctl.Entity.Value);
        }
        foreach (var ctl in gone)
        {
            // the body's lease ends: the broker gives it its SteeringAgent and the game's AI back (a brain pet's is the pet's)
            NpcInput.Leased.TryRemove(ctl.Entity.Value, out _);
            if (NpcInput.Leases.TryRemove(ctl.Entity.Value, out var lease))
                try { CreatureControl.ReleaseNow(lease); }
                catch (Exception x) when (x is ArgumentException or KilnUnavailableException or InvalidOperationException) { }
            NpcInput.GiveAiBack(ctl.Entity, unloading: true);
        }
    }

    /// <summary>After the roster let the unloading mod's own pets go: brains of its blocks that still drive another mod's pet.
    /// That pet stays with its mod, but the old code must not stay loaded behind it. No Stop into the mod that is going away.</summary>
    internal static void ForgetPets(string modId)
    {
        if (string.IsNullOrEmpty(modId)) return;
        lock (Gate)
            foreach (var body in Driven.Where(d => d.Value.Control.AsPet && string.Equals(d.Value.Control.Block.Mod, modId, StringComparison.Ordinal))
                .Select(d => d.Key).ToList())
            {
                Driven.Remove(body);
                NpcInput.Leased.TryRemove(body, out _);
                NpcInput.Leases.TryRemove(body, out _);   // the lease itself is the pet's
            }
    }

    internal static NpcCreature? Of(string variant)
    {
        lock (Gate) return ByVariant.TryGetValue(variant, out var c) ? c : null;
    }

    private static NpcBrain CreateBrain(NpcCreature c)
    {
        var previous = ModAttribution.Capture();
        previous.SwitchTo(c.Context);
        try { return c.Brain!(); }
        finally { previous.Restore(); }
    }

    /// <summary>A creature of a block appeared (spawned by the block, or found by the poll).</summary>
    internal static void Spawned(NpcCreature c, EntityId e, Func<bool>? villagerCurrent = null, Func<bool>? villagerBody = null, Action? villagerThrew = null)
    {
        if (c.HitShapeGroups.Count > 0) HitShapesRuntime.Attach(c, e);
        if (c.Brain == null) return;
        // a pet's body is Kiln.Pets': its brain runs only as a brain pet's (PetBrainHost.Start, under the pet's lease), never
        // taken over here with a lease of its own (the broker would answer Busy) or the game's AI switched off as the mod's
        if (PetsRuntime.IsPetBody(e)) return;
        lock (Gate)
            if (Driven.ContainsKey(e.Value))
                return;
        using var admission = ModAttribution.Admit(c.Context);
        if (admission.Refused || c.Context is { Alive: false }) return;
        NpcBrain brain;
        try { brain = CreateBrain(c); }
        catch (Exception x)
        {
            BlocksBridge.Log(LogLevel.Error, $"blocks: creature {c.Name}: its brain could not be made: {x.Message}");
            villagerThrew?.Invoke();
            return;
        }
        if (villagerCurrent != null && !villagerCurrent()) return; // the factory can change the order
        lock (Gate)
            if (Driven.ContainsKey(e.Value)) return; // the factory may have installed another controller
        var ctl = new NpcControl(e, c) { VillagerCurrent = villagerCurrent, VillagerBody = villagerBody, VillagerThrew = villagerThrew };
        // The body's movement belongs to kiln.creature_control: a base lease (PetFollow) under Kiln.Blocks' own owner, for the mod
        // that defined the creature. The broker holds the game's AI off (perception included: the target pass checks the same
        // switch) and removes the SteeringAgent that overwrote every input write, so MoveTo walks; it gives both back when the
        // lease ends. Without the broker the AI is switched off as before, and the body cannot walk.
        NpcInput.Leases.TryRemove(e.Value, out _);
        NpcInput.Leased.TryRemove(e.Value, out _);
        NpcInput.AiOff.TryRemove(e.Value, out _);  // an earlier body's with this id
        // A lease that was admitted can still fail while the brain lives (the broker's 5 s wait: BodyNotReady, AiLayer, ...):
        // the brain then falls back as a refused lease does, the game's AI off and the one warning, never left with the AI on
        // and its writes dropped. A body that is gone, or a lease the brain released, needs nothing.
        if (!_leaseWatch)
        {
            _leaseWatch = true;
            CreatureControl.LeaseEnded += ended =>
            {
                var id = ended.Body.Entity.Value;
                if (!NpcInput.Leases.TryGetValue(id, out var mine) || mine != ended.Lease) return;
                (NpcControl Control, NpcBrain Brain) driver;
                lock (Gate) Driven.TryGetValue(id, out driver);
                if (driver.Control?.VillagerCurrent != null)
                {
                    Release(driver.Control, driver.Brain);
                    return; // a villager never falls through to unleased input
                }
                if (ended.State != ControlLeaseState.Failed) return;
                NpcInput.Leases.TryRemove(id, out _);
                if (ended.Result is ControlResultCode.BodyGone or ControlResultCode.WorldEnded or ControlResultCode.Retired
                    or ControlResultCode.ExpiredHandle or ControlResultCode.OwnerUnloaded)
                {
                    NpcInput.Leased.TryRemove(id, out _);
                    return;
                }
                if (!NpcInput.Leased.TryRemove(id, out var who) || !World.Exists(ended.Body.Entity)) return;
                try
                {
                    NpcInput.SwitchAiOff(ended.Body.Entity, who.Owner);
                    BlocksBridge.Log(LogLevel.Info, $"blocks: creature {who.Name}: the movement lease of {ended.Body.Entity} ended {ended.Result} ({ended.Reason}): the game's AI is off without it");
                    if (!_unleased)
                        BlocksBridge.Log(LogLevel.Warn, $"blocks: creature {who.Name}: no movement lease for {ended.Body.Entity} ({ended.Reason}): the game's AI is off, and its brain's MoveTo cannot walk the body");
                    _unleased = true;
                }
                catch (Exception x) when (x is NotSupportedException or InvalidOperationException or KeyNotFoundException or ArgumentException)
                {
                    BlocksBridge.Log(LogLevel.Error, $"blocks: creature {who.Name}: its lease ended and the game's AI could not be turned off for {ended.Body.Entity}: {x.Message}");
                }
            };
        }
        string? why = null;
        if (CreatureControl.Available && Capabilities.Is("creature_control"))
        {
            try
            {
                var r = CreatureControl.AcquireAs("kiln.blocks", c.Context, new EntityRef(e, 0), ControlRole.PetFollow);
                if (r.Ok)
                {
                    NpcInput.Leases[e.Value] = r.Lease;
                    NpcInput.Leased[e.Value] = (c.Owner, c.Name);
                }
                else why = r.Reason;
            }
            catch (Exception x) when (x is ArgumentException or KilnUnavailableException or InvalidOperationException) { why = x.Message; }
        }
        else why = Capabilities.Is("creature_control") ? "kiln.creature_control is not loaded" : Capabilities.Why("creature_control");
        if (villagerCurrent != null && !NpcInput.Leases.ContainsKey(e.Value))
        {
            // once for each reason: a civilian's brain is tried again every few seconds
            if (c.LeaseWhy != why) BlocksBridge.Log(LogLevel.Warn, $"blocks: npc {c.Name}: movement lease refused for {e} ({why}), keeping the game in control");
            c.LeaseWhy = why;
            return;
        }
        c.LeaseWhy = null;
        if (why != null)
            try
            {
                NpcInput.SwitchAiOff(e, c.Owner);
                if (!_unleased)
                    BlocksBridge.Log(LogLevel.Warn, $"blocks: creature {c.Name}: no movement lease for {e} ({why}): the game's AI is off, and its brain's MoveTo cannot walk the body");
                _unleased = true;
            }
            catch (Exception x) when (x is NotSupportedException or InvalidOperationException or KeyNotFoundException or ArgumentException)
            {
                BlocksBridge.Log(LogLevel.Error, $"blocks: creature {c.Name}: the game's AI could not be turned off for {e}, so its brain does not run: {x.Message}");
                return;
            }
        lock (Gate) Driven[e.Value] = (ctl, brain);
        EnsureTick();
        if (villagerCurrent != null) return; // wait for the lease to become active before calling Start
        var previous = ModAttribution.Capture();
        previous.SwitchTo(c.Context);
        try { brain.Start(ctl); }
        catch (Exception x) { BlocksBridge.Log(LogLevel.Error, $"blocks: creature {c.Name}: its brain's Start threw: {x}"); }
        finally { previous.Restore(); }
        BlocksBridge.Log(LogLevel.Info, $"blocks: creature {c.Name}: {e} is driven by its brain");
    }

    private static void EnsureTick()
    {
        lock (Gate) _tick ??= BlocksBridge.AddTick("kiln creature brains", OnTick);
    }

    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    internal static void OnTick(ulong step)
    {
        // A creature's mind is the server's: brains run on the tick thread of a server world here (a dedicated server's, or the one a client
        // hosts), never in a client's menu or in its world joined to another server, where the game's state is not this side's to touch.
        if (!NpcServerSide.Now)
        {
            if (NpcServerSide.IsClient() && !NpcServerSide.ServerRunning()) Drop();
            return;
        }
        _ticks++;
        if (step % 40 == 7) Poll();
        List<(NpcControl Control, NpcBrain Brain)> list;
        lock (Gate) list = Driven.Values.ToList();
        var now = Clock.ElapsedMilliseconds;
        foreach (var (ctl, brain) in list)
        {
            if (ctl.VillagerCurrent != null && !ctl.CanAct) continue;
            if (!World.Exists(ctl.Entity))
            {
                Release(ctl, brain);
                continue;
            }
            using var admission = ModAttribution.Admit(ctl.Block.Context);
            if (admission.Refused || ctl.Block.Context is { Alive: false }) continue;
            // the look and the brain run as the mod that defined the creature (what they ask of Kiln is that mod's)
            var previous = ModAttribution.Capture();
            previous.SwitchTo(ctl.Block.Context);
            try
            {
                if (ctl.VillagerCurrent != null && !ctl.Started)
                {
                    ctl.Started = true;
                    brain.Start(ctl);
                    if (!ctl.CanAct) continue;
                }
                if (now >= ctl.NextLook)
                {
                    ctl.NextLook = now + 250;
                    Look(ctl);
                }
                if (ctl.VillagerCurrent != null && !ctl.CanAct) continue;
                ctl.Time += 1.0 / 24.0;
                brain.Tick(ctl);
                lock (Gate) _brainTicks++;
            }
            catch (Exception x)
            {
                BlocksBridge.Log(LogLevel.Error, $"blocks: creature {ctl.Name}: its brain threw, and is stopped for {ctl.Entity}: {x}");
                Release(ctl, brain);
                ctl.VillagerThrew?.Invoke();
            }
            finally { previous.Restore(); }
        }
    }

    /// <summary>The hosted world stopped, its creatures with it: their brains are let go without a Stop (nothing of that world is left to touch).</summary>
    private static void Drop()
    {
        HitShapesRuntime.ClearWorld();
        int n;
        lock (Gate)
        {
            n = Driven.Count;
            if (n == 0) return;
            // An ordinary brain also held a lease in the old world. Drop the local
            // records without asking the new world's broker to release anything.
            foreach (var (ctl, _) in Driven.Values)
            {
                NpcInput.Leased.TryRemove(ctl.Entity.Value, out _);
                NpcInput.Leases.TryRemove(ctl.Entity.Value, out _);
                NpcInput.AiOff.TryRemove(ctl.Entity.Value, out _);
            }
            Driven.Clear();
        }
        BlocksBridge.Log(LogLevel.Info, $"blocks: the server world stopped: {n} creature brain(s) let go");
    }

    private static void Release(NpcControl ctl, NpcBrain brain)
    {
        lock (Gate)
        {
            if (!Driven.TryGetValue(ctl.Entity.Value, out var current) || !ReferenceEquals(current.Control, ctl)) return;
            Driven.Remove(ctl.Entity.Value);
        }
        // the body's lease ends: the broker restores its SteeringAgent and the game's AI (a body that is gone: its lease failed already).
        // A brain pet's lease is the pet's (Kiln.Pets ends it), never released here
        NpcInput.Leased.TryRemove(ctl.Entity.Value, out _);
        if (!ctl.AsPet && NpcInput.Leases.TryGetValue(ctl.Entity.Value, out var lease)) CreatureControl.ReleaseNow(lease);
        var previous = ModAttribution.Capture();
        previous.SwitchTo(ctl.Block.Context);
        try
        {
            if (ctl.VillagerCurrent == null) brain.Stop(ctl);
            else if (ctl.Started && ctl.VillagerBody?.Invoke() == true)
            {
                ctl.DropBrainLayers();
                using var admission = ModAttribution.Admit(ctl.Block.Context);
                if (!admission.Refused && ctl.Block.Context is not ({ Alive: false } or { Unloading: true })) brain.Stop(ctl);
            }
        }
        catch (Exception) { }
        finally
        {
            // Stop runs after revocation too: retain the gate until it returns so a Stop/Pose cannot write through
            // the legacy unleased path while a rider or the broker is restoring this body.
            lock (Gate)
                if (!Driven.ContainsKey(ctl.Entity.Value)) NpcInput.Leases.TryRemove(ctl.Entity.Value, out _);
            if (!ctl.AsPet) NpcInput.GiveAiBack(ctl.Entity);
            previous.Restore();
        }
    }

    internal static bool Drives(NpcControl ctl)
    {
        lock (Gate)
            if (!Driven.TryGetValue(ctl.Entity.Value, out var current) || !ReferenceEquals(current.Control, ctl)) return false;
        return NpcInput.Leases.TryGetValue(ctl.Entity.Value, out var lease) && CreatureControl.CanDriveNow(lease);
    }

    /// <summary>Stops the brain that drives <paramref name="e"/>, if one does: its lease ends (the broker gives the body back its
    /// SteeringAgent and the game's AI) and its <see cref="NpcBrain.Stop"/> runs. A villager's fighting mind (VillagerMinds) drives him only
    /// while he fights. False: no brain drove it.</summary>
    internal static bool Stop(NpcCreature owner, EntityId e)
    {
        (NpcControl Control, NpcBrain Brain) d;
        lock (Gate)
            if (!Driven.TryGetValue(e.Value, out d) || !ReferenceEquals(d.Control.Block, owner))
                return false;
        Release(d.Control, d.Brain);
        return true;
    }

    /// <summary>A brain of <paramref name="owner"/> drives <paramref name="e"/>, or waits for its lease.</summary>
    internal static bool Driving(NpcCreature owner, EntityId e)
    {
        lock (Gate) return Driven.TryGetValue(e.Value, out var d) && ReferenceEquals(d.Control.Block, owner);
    }

    // ---- brain pets (PetMovementMode.Brain) ----

    /// <summary>Kiln.Pets' brain host: a brain pet's brain runs here under the pet's own base lease.</summary>
    internal sealed class PetBrainHost : IPetBrains
    {
        internal static readonly PetBrainHost Instance = new();

        public bool HasBrain(string variant) => Of(variant)?.Brain != null;

        public void Start(EntityId body, string variant, ControlLeaseId lease)
        {
            var c = Of(variant) ?? throw new KeyNotFoundException($"no creature block of variant {variant}");
            if (c.Brain == null) throw new InvalidOperationException($"creature {c.Name} has no brain");
            lock (Gate)
                if (Driven.ContainsKey(body.Value))
                    return;
            using var admission = ModAttribution.Admit(c.Context);
            if (admission.Refused || c.Context is { Alive: false })
                throw new InvalidOperationException($"creature {c.Name}'s brain owner is unavailable");
            var brain = CreateBrain(c);
            var ctl = new NpcControl(body, c) { AsPet = true };
            NpcInput.Leased.TryRemove(body.Value, out _);
            NpcInput.Leases[body.Value] = lease;   // its writes only while the pet's lease drives the body
            lock (Gate) Driven[body.Value] = (ctl, brain);
            EnsureTick();
            var previous = ModAttribution.Capture();
            previous.SwitchTo(c.Context);
            try { brain.Start(ctl); }
            catch (Exception x) { BlocksBridge.Log(LogLevel.Error, $"blocks: creature {c.Name}: its brain's Start threw: {x}"); }
            finally { previous.Restore(); }
            BlocksBridge.Log(LogLevel.Info, $"blocks: creature {c.Name}: pet body {body} is driven by its brain");
        }

        public void Stop(EntityId body)
        {
            (NpcControl Control, NpcBrain Brain) d;
            lock (Gate)
                if (!Driven.TryGetValue(body.Value, out d))
                    return;
            Release(d.Control, d.Brain);
        }
    }

    /// <summary>Creatures of a block with a brain or custom hit shapes that the game spawned, which no block call saw: by their variant, or a template of the block's own.</summary>
    private static void Poll()
    {
        HitShapesRuntime.Prune();
        List<NpcCreature> tracked;
        lock (Gate) tracked = ByVariant.Values.Where(c => c.Brain != null || c.HitShapeGroups.Count > 0).ToList();
        var anyBrain = tracked.Any(c => c.Brain != null);
        var anyHitShapes = tracked.Any(c => c.HitShapeGroups.Count > 0) || HitShapesRuntime.HasProfiles;
        if (!anyBrain && !anyHitShapes) return;
        foreach (var e in World.Find("Enemy01BehaviorState"))
        {
            bool driven;
            lock (Gate) driven = !anyBrain || Driven.ContainsKey(e.Value);
            var attached = !anyHitShapes || HitShapesRuntime.IsAttached(e);
            if (driven && attached) continue;
            var v = CreatureVariants.Of(e);
            var tpl = Spawn.Inspect(e)?.Template ?? Guid.Empty;
            var c = v != null ? tracked.FirstOrDefault(x => x.Variant == v.Id) : null;
            if (c == null && tpl != Guid.Empty) c = tracked.FirstOrDefault(x => x.TemplateGuid == tpl && x.TemplateGuid != Guid.Empty);
            if (c != null)
            {
                if (!attached)
                {
                    if (c.HitShapeGroups.Count > 0) HitShapesRuntime.Attach(c, e);
                    else if (HitShapesRuntime.TryGetProfile(v?.Id, tpl) is { } bootProfile) HitShapesRuntime.AttachProfile(bootProfile, e);
                }
                if (c.Brain != null && !driven) Spawned(c, e);
            }
            else if (!attached && HitShapesRuntime.TryGetProfile(v?.Id, tpl) is { } persistentProfile)
            {
                // Persistent stripped template whose defining mod unloaded: keep newly spawned instances hittable.
                HitShapesRuntime.AttachProfile(persistentProfile, e);
            }
        }
    }

    /// <summary>The brain's own perception: enemies within sight by the game's faction rule (equal sides are friends, as are all on the players' side).</summary>
    private static void Look(NpcControl ctl)
    {
        ctl.SeenList.Clear();
        // An unavailable LOS dependency can also make candidate collection unavailable. Count the refused update and
        // clear the target before touching the world, rather than letting that exception stop the creature's brain.
        if (ctl.PerceptionPolicy.Occlusion == NpcOcclusionMode.Voxels && SightOff() is { } off)
        {
            ctl.Perception.Look(ctl.Entity, default, [], () => off, Queries.VoxelLineOfSight);
            Normalize(ctl);
            return;
        }
        if (!World.TryGetPosition(ctl.Entity, out var at))
        {
            ctl.Perception.Look(ctl.Entity, default, [], SightOff, Queries.VoxelLineOfSight);
            Normalize(ctl);
            return;
        }
        var mine = ctl.Block.Faction ?? SafeFaction(ctl.Entity);
        var found = new List<(EntityId E, double D)>();
        foreach (var p in Players.All)
            if (!p.Entity.IsNone && World.TryGetPosition(p.Entity, out var pp) && pp.DistanceTo(at) <= ctl.Block.Sight && Hostile(mine, Faction.Player))
                found.Add((p.Entity, pp.DistanceTo(at)));
        foreach (var e in Creatures.Near(at, ctl.Block.Sight))
        {
            if (e == ctl.Entity || !World.TryGetPosition(e, out var ep)) continue;
            if (Creatures.Of(e).Inspect() is { HealthMax: > 0, Health: <= 0 }) continue;
            if (Hostile(mine, SafeFaction(e))) found.Add((e, ep.DistanceTo(at)));
        }
        // nearest first, then by id; with Voxels only those with a clear line (NpcPerception): never a fallback to distance alone
        var candidates = found.OrderBy(x => x.D).ThenBy(x => x.E.Value).Select(x => (x.E, World.TryGetPosition(x.E, out var p) ? p : at)).ToList();
        ctl.SeenList.AddRange(ctl.Perception.Look(ctl.Entity, at, candidates, SightOff, Queries.VoxelLineOfSight));
        Normalize(ctl);
    }

    private static string? SightOff()
    {
        // The snapshot of a composed row can predate its inputs. Use the same live decision as a direct LOS call.
        try { QueriesCaps.Require(NpcPerception.Capability); return null; }
        catch (KilnUnavailableException) { return Capabilities.Why(NpcPerception.Capability); }
    }

    /// <summary>The target follows what is seen, on every way out of a look: nothing seen leaves no auto-chosen target alive.</summary>
    private static void Normalize(NpcControl ctl)
    {
        if (ctl.SeenList.Count == 0) { ctl.Target = default; return; }
        if (ctl.Target.IsNone || !World.Exists(ctl.Target) || !ctl.SeenList.Contains(ctl.Target))
            ctl.Target = ctl.SeenList.Count > 0 ? ctl.SeenList[0] : default;
    }

    private static Faction SafeFaction(EntityId e)
    {
        try { return Creatures.Of(e).Faction; }
        catch (Exception x) when (x is NotSupportedException or KeyNotFoundException or InvalidOperationException or ArgumentException) { return Faction.None; }
    }

    internal static bool Hostile(Faction a, Faction b)
    {
        if (a == b || a == Faction.None || b == Faction.None || a == Faction.Environment || b == Faction.Environment) return false;
        static bool Players(Faction f) => f is Faction.Player or Faction.AutomatedPlayer or Faction.PlayerAlly;
        return !(Players(a) && Players(b));
    }
}
