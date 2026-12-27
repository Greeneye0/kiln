// SPDX-License-Identifier: MIT
// The pets of a world (19d §4.1, §4.2, §4.7): one central roster owns every PetId. Records are kept per character in the
// world's save (IPetStore), bodies are made and retired through IPetWorld; every change runs on the server tick thread,
// serialized per pet, and settles before its events are posted. StateRevision rises once per logical change; after-events
// of one change share it; a distinct intermediate transition has its own. The save receipt acknowledges only the revision
// the committed bytes hold.
namespace Kiln;

internal sealed class PetRecord
{
    // kept in the record
    public PetId Id;
    public CharacterKey Owner;
    public string Definition = "";
    public PetLife Life;
    public bool WantsSummoned;
    public PetOrder Order;
    public int Level = 1;
    public double HealthFraction = 1;
    public int LastHealthMax;
    public int OwnMaxHealth;   // the pet's own maximum (Pets.SetMaxHealth); 0: its creature's
    public WorldPosition? Anchor;
    public string? AnchorWorld;
    public ulong StateRevision;
    public ulong Unsaved;   // the newest revisions that only changed OrderState: nothing of them is saved
    // derived from receipts
    public ulong DurableRevision;
    public PetCommit? LastCommit;
    // session
    public PetPresence Presence;
    public PetTransition Transition;
    public EntityRef Target;
    public PetOrderState OrderState;   // as read last; shown only while there is a live body
    public bool BackRefused;           // an attack ended and the order back to follow was refused (asked again next step)
    public PetBody? Body;
    public int Health;
    public int HealthMax;
    public WorldPosition? LastSafe;
    public PetRoster.Op? Running;
    public PetDefinition? Snapshot;          // the definition a live body or a running operation uses (immutable meanwhile)
    public PetChangeCause? PendingDown;      // a down the final save staging already wrote (its retirement follows)
    public PetChangeCause? PendingLeave;     // a logout whose retirement is retried
    public PetChangeCause? DownCause;
    public bool DownCaptured;
    public PetDownedOutcome? DownOutcome;
    public int RetireTries, DecorTries;
    public Guid? ReviveOperation;
    public double ReviveElapsed, ReviveDuration;
    public PetBody? Decor;                   // a downed pet's decorative body (PetDownedOutcome.Body), session only
    public object? Session;                  // the follower's / the broker's own state (packages 3, 4)

    /// <summary>The pet's name for players (PetNames: the definition's Name, else its creature's, else made from the
    /// definition id), from the definition a live body or a running operation uses, else the one defined now.</summary>
    public (string Name, DisplayNameSource Source) DisplayName => PetNames.Of(Snapshot ?? PetsRuntime.Definition(Definition), Definition);

    public PetSnapshot View(ulong epoch)
    {
        var (name, source) = DisplayName;
        return View(name, source);
    }

    private PetSnapshot View(string name, DisplayNameSource source) => new()
    {
        Id = Id, Owner = Owner, Definition = Definition, Label = name, DisplayNameSource = source,
        WorldEpoch = Body?.WorldEpoch ?? 0, BodyGeneration = Body?.Generation ?? 0, Body = Body?.Entity ?? EntityRef.None,
        Life = Life, Presence = Presence, Transition = Transition, WantsSummoned = WantsSummoned, RequestedOrder = Order,
        RequestedTarget = Target,
        OrderState = Life == PetLife.Ready && Presence == PetPresence.Live && Body is not null ? OrderState : PetOrderState.None,
        DownedBody = Decor?.Entity ?? EntityRef.None, RecoveryAnchor = Presence == PetPresence.RecoveryAnchor || (Life == PetLife.Downed && Anchor is not null) ? Anchor : null,
        Level = Level,
        Health = Life == PetLife.Downed ? 0 : Body is not null ? Health : HealthOf(HealthFraction, MaxAway),
        HealthMax = Body is not null ? HealthMax : MaxAway, OwnMaxHealth = OwnMaxHealth > 0 ? OwnMaxHealth : null,
        StateRevision = StateRevision, DurableRevision = DurableRevision, LastCommit = LastCommit,
        ReviveRequest = ReviveOperation, ReviveElapsed = Seconds.Of(ReviveElapsed), ReviveDuration = Seconds.Of(ReviveDuration),
    };

    // the maximum of a pet with no body: its own, else the last body's
    private int MaxAway => OwnMaxHealth > 0 ? OwnMaxHealth : LastHealthMax;

    /// <summary>A revision with something of the record in it.</summary>
    public void Bump()
    {
        StateRevision++;
        Unsaved = 0;
    }

    /// <summary>A revision of <see cref="OrderState"/> alone: a save holds nothing of it, so a record that was durable stays
    /// durable.</summary>
    public void BumpUnsaved()
    {
        var durable = DurableRevision >= StateRevision - Unsaved;
        StateRevision++;
        Unsaved++;
        if (durable) DurableRevision = StateRevision;
    }

    /// <summary>ceil(max x fraction), as revive and summon restore it (a share stored as 0.55 of 100 is 55, not 56).</summary>
    public static int HealthOf(double fraction, int max) => max <= 0 ? 0 : (int)Math.Ceiling(Math.Clamp(fraction, 0, 1) * max - 1e-6);

    public PetRecordData Record() => new()
    {
        Id = Id, Definition = Definition, Life = Life, WantsSummoned = WantsSummoned, RequestedOrder = Order == PetOrder.Stay ? PetOrder.Stay : PetOrder.Follow,
        Level = Level, HealthFraction = HealthFraction, LastHealthMax = LastHealthMax, MaxHealth = OwnMaxHealth, RecoveryAnchor = Anchor, AnchorWorld = AnchorWorld,
        StateRevision = StateRevision,
    };
}

internal sealed partial class PetRoster
{
    internal const int MaxRecordsPerCharacter = 128, MaxBodies = 256;
    internal const double RetainSeconds = 600, AnchorMeters = 3;
    internal const int RetireRetries = 120;   // steps a failed retirement is retried (protected meanwhile) before RetireFailed
    internal const int FaultRetries = 10;     // steps a request under way that throws is tried again before it ends

    private readonly IPetWorld _world;
    private readonly IPetStore _store;
    private readonly Dictionary<CharacterKey, OwnerState> _owners = [];
    private readonly Dictionary<PetId, PetRecord> _pets = [];
    private readonly List<Op> _queue = [];
    private readonly Dictionary<(CharacterKey, Guid), Op> _retained = [];
    private readonly HashSet<CharacterKey> _online = [];
    private readonly Dictionary<uint, Dictionary<CharacterKey, (string Sha, Dictionary<PetId, (ulong Revision, PetLife Life)> Revisions)>> _receipts = [];
    private int _saveSession = -1;
    private ulong _epoch;
    private double _played;    // the time of the roster's own steps: it goes on where the world clock stands still (no world)
    private bool _presenceChanged;
    private readonly List<KilnEvent> _events = [];
    // Reusable per-tick scratch buffers (tick-thread only) to avoid per-step LINQ/list/set allocations.
    private readonly List<PetOwner> _onlineScratch = [];
    private readonly HashSet<CharacterKey> _onlineNow = [];
    private readonly List<CharacterKey> _presenceScratch = [];
    private readonly List<PetRecord> _petScratch = [];
    private readonly List<Op> _opScratch = [];
    private readonly List<(CharacterKey, Guid)> _expireScratch = [];

    internal int ActivePets => _pets.Count;

    internal bool HasPendingWork =>
        _queue.Count > 0 || _leftovers.Count > 0 || _ended.Count > 0 || _retained.Count > 0 || _online.Count > 0 ||
        _presenceChanged || _hostile.Count > 0 || _hostileDirty || _events.Count > 0 || _world.WorldEpoch != _epoch;

    /// <summary>Where settled after-events go (PetsRuntime's queue; tests read them).</summary>
    internal Action<KilnEvent> Post { get; set; } = PetsRuntime.Enqueue;
    /// <summary>Asks the mods what a pet that goes down becomes (posts PetDowningEvent at once; tests answer).</summary>
    internal Func<PetDowningEvent, PetDowningEvent> AskDowning { get; set; } = e => Events.Post(e);
    /// <summary>Whether a target may be attacked by the pet; null: yes, else the reason. Default: the pets' target rule
    /// (PetTargetRule) on what the world says of the target.</summary>
    internal Func<PetRecord, EntityRef, string?> TargetCheck { get; set; }

    /// <summary>Character pairs a mod declared hostile (PvP by mod rule), each ordered.</summary>
    private readonly HashSet<(CharacterKey, CharacterKey)> _hostile = [];
    private bool _hostileDirty;

    internal void SetHostile(CharacterKey a, CharacterKey b, bool on)
    {
        var pair = PetTargetRule.Pair(a, b);
        if (on ? _hostile.Add(pair) : _hostile.Remove(pair)) _hostileDirty = true;
    }

    internal bool IsHostile(CharacterKey a, CharacterKey b) => _hostile.Contains(PetTargetRule.Pair(a, b));

    /// <summary>The characters declared hostile to <paramref name="c"/>.</summary>
    internal IReadOnlyList<CharacterKey> HostileTo(CharacterKey c) =>
        _hostile.Where(p => p.Item1 == c || p.Item2 == c).Select(p => p.Item1 == c ? p.Item2 : p.Item1).ToList();

    /// <summary>Every declared pair, once each (the test kit lists them).</summary>
    internal IReadOnlyList<(CharacterKey A, CharacterKey B)> HostilePairs => _hostile.ToList();

    private string? DefaultTargetCheck(PetRecord p, EntityRef target)
    {
        var def = p.Snapshot ?? PetsRuntime.Definition(p.Definition);
        if (def is null) return "DefinitionUnknown";
        var targetPet = _pets.Values.FirstOrDefault(x => x.Body is { } b && b.Entity.Id == target.Id);
        var targetDef = targetPet is null ? null : targetPet.Snapshot ?? PetsRuntime.Definition(targetPet.Definition);
        return PetTargetRule.Check(p, def, target, _world.Classify(target), targetPet, targetDef, _hostile);
    }

    internal sealed class OwnerState(CharacterKey key)
    {
        public readonly CharacterKey Key = key;
        public readonly List<PetRecord> Pets = [];
        public bool Dirty;
        public string? Unread;   // a document Kiln could not read: kept as it is, never overwritten
        public readonly List<string> Kept = [];   // records of a read document that did not read: written back as they were
    }

    public PetRoster(IPetWorld world, IPetStore store)
    {
        TargetCheck = DefaultTargetCheck;
        _world = world;
        _store = store;
        _epoch = world.WorldEpoch;
        store.Staging += OnStaging;
        store.Staged += OnStaged;
        store.Committed += OnCommitted;
    }

    public void Detach()
    {
        _store.Staging -= OnStaging;
        _store.Staged -= OnStaged;
        _store.Committed -= OnCommitted;
    }

    // ---- reads ----

    public PetSnapshot? Get(PetId id) => _pets.TryGetValue(id, out var p) ? p.View(_epoch) : null;

    public IReadOnlyList<PetSnapshot> Of(CharacterKey owner)
    {
        var o = EnsureLoaded(owner);
        return o is null ? [] : o.Pets.Where(p => p.Life != PetLife.Released).Select(p => p.View(_epoch)).ToList();
    }

    internal PetRecord? State(PetId id) => _pets.GetValueOrDefault(id);

    /// <summary>The owner's view of their pets (released ones left out), for the channel kiln:pets.</summary>
    internal IReadOnlyList<PetViewEntry> ViewOf(CharacterKey owner)
    {
        if (!_owners.TryGetValue(owner, out var o)) return [];
        var list = new List<PetViewEntry>();
        foreach (var p in o.Pets.Where(p => p.Life != PetLife.Released))
        {
            var v = p.View(_epoch);
            var hud = (p.Snapshot ?? PetsRuntime.Definition(p.Definition))?.Hud ?? new PetHudPolicy();
            list.Add(new PetViewEntry
            {
                Id = p.Id, Definition = p.Definition, Label = v.Label, DisplayNameSource = v.DisplayNameSource, Life = v.Life,
                Presence = v.Presence, Transition = v.Transition,
                Body = p.Body is { } b ? new PetBodyViewKey(b.Entity.Id.Value, b.Generation) : null,
                RecoveryAnchor = v.Presence == PetPresence.RecoveryAnchor ? v.RecoveryAnchor : null, RequestedOrder = v.RequestedOrder,
                OrderState = v.OrderState, Level = v.Level, Current = v.Health, Maximum = v.HealthMax, ReviveRequest = v.ReviveRequest,
                ReviveElapsed = PetViewCodec.Millis(v.ReviveElapsed), ReviveDuration = PetViewCodec.Millis(v.ReviveDuration),
                StateRevision = v.StateRevision, DurableRevision = v.DurableRevision, ShowBar = hud.Bar, ShowMarker = hud.RecoveryMarker,
            });
        }
        return list;
    }
    internal IEnumerable<PetRecord> AllStates => _pets.Values;
    internal readonly HashSet<Guid> GateAttempts = [];  // tame attempts share the Gate's pet keys
    internal IPetWorld World => _world;

    public bool DefinitionInUse(string id) =>
        _pets.Values.Any(p => p.Definition == id && (p.Body is not null || p.Running is not null || p.Transition != PetTransition.None));

    internal int LiveBodies => _pets.Values.Count(p => p.Body is not null);

    // ---- requests ----

    internal enum Kind { Grant, Summon, Dismiss, Release, Command, Revive, CancelRevive, LoginSummon, Adopt, MaxHealth, SummonInto, SetFree }

    internal sealed class Op
    {
        public Kind Kind;
        public Guid OperationId;
        public CharacterKey OwnerKey;
        public PlayerRef Who;
        public PetId Pet;
        public string Payload = "";
        /// <summary><see cref="Payload"/> without the serials of the entities it names (<see cref="Target"/>, the
        /// <see cref="Selection"/>'s owner and item), built with <see cref="Add"/> and <see cref="Name"/>. Null (an op Kiln
        /// makes itself): only its payload compares.</summary>
        public string? Print;
        public ulong Expected;
        public PetOrder Order;
        public EntityRef Target;
        public string? Definition;
        public Guid CancelTarget;
        public ItemSelection? Selection;
        public PetAdoptOptions? Adopt;
        public int MaxHealth;    // Kind.MaxHealth: the pet's own maximum, 0 its creature's
        public PlacementSearch? Search;   // a look for the ground that goes on over steps
        public double NotBefore;   // a login's summon that found no place yet: when it is tried again
        public string? Waits;      // ... and the reason it logged
        public PetHeld? Held;    // a creature held to become the body (SummonInto, Adopt with KeepBody); Target names it
        public bool KeepHealth;  // SummonInto: the pet takes the creature's share of health
        public double Share = double.NaN;   // the share a taken body gets
        public readonly TaskCompletionSource<PetResult> Source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public double DoneAt = double.NaN;
        public int Phase;          // 0: not under way
        public int Faults;         // its steps that threw
        public double Since;
        public PetBody? Body;
        public PetOwner Owner;
        public int Level;
        public object? Extra;
        public List<CostReceipt> Costs = [];
        /// <summary>The Gate's ticket when the request came through the Gate (petState's action; since 1.0), else 0.</summary>
        public ulong GateTicket;
        public bool Internal => Kind == Kind.LoginSummon;

        /// <summary>Text for both <see cref="Payload"/> and <see cref="Print"/>.</summary>
        public Op Add(string text)
        {
            Payload += text;
            Print += text;
            return this;
        }

        /// <summary>An entity the request names: <c>id:serial</c> in <see cref="Payload"/> (as the Gate notes it), its id
        /// alone in <see cref="Print"/>; <see cref="SameRequest"/> compares its serial apart.</summary>
        public Op Name(EntityRef e)
        {
            Payload += $"{e.Id.Value}:{e.Serial}";
            Print += $"{e.Id.Value}";
            return this;
        }

        /// <summary>Whether <paramref name="now"/>, asked under this retained request's id, is this request again: the same
        /// payload, or the same <see cref="Print"/> with each entity it names the same by EntityRef's rule
        /// (IdentitySources.SameSerial, 1.0): a ref captured again for the resend while kiln.world had no answer for it
        /// (serial 0 against its incarnation) names the same entity; another incarnation or stamp does not (RequestConflict).
        /// A world's retained requests go with it, so a stamp of another world never meets 0 here.</summary>
        public bool SameRequest(Op now) => Payload == now.Payload || Print is not null && Print == now.Print &&
            IdentitySources.SameSerial(Target.Serial, now.Target.Serial) &&
            IdentitySources.SameSerial(Selection?.InventoryOwner.Serial ?? 0, now.Selection?.InventoryOwner.Serial ?? 0) &&
            IdentitySources.SameSerial(Selection?.Instance.Entity.Serial ?? 0, now.Selection?.Instance.Entity.Serial ?? 0);
    }

    /// <summary>Queues a request; it starts at the next step. A retained operation id gives its first task back; the same id
    /// with another request (<see cref="Op.SameRequest"/>) answers RequestConflict.</summary>
    internal Task<PetResult> Submit(Op op)
    {
        var key = (op.OwnerKey, op.OperationId);
        if (_retained.TryGetValue(key, out var have))
            return have.SameRequest(op) ? have.Source.Task
                : Task.FromResult(new PetResult(false, "RequestConflict: this operation id was used for another request", Get(op.Pet), op.OperationId, []));
        _retained[key] = op;
        _queue.Add(op);
        op.GateTicket = PetsGate.Asking;
        // the Gate counts a mod's request (petState's action); one asked through the Gate is its own record, never noted too
        if (op.GateTicket == 0) PetsGate.Noted(op.Kind, op.Pet, op.Payload, "Pets." + op.Kind);
        return op.Source.Task;
    }

    /// <summary>True when the owner's request id names a request still retained (a retry gets its first answer).</summary>
    internal bool Retains(CharacterKey owner, Guid operation) => _retained.ContainsKey((owner, operation));

    /// <summary>The owner whose retained request of this id was about <paramref name="pet"/> (a released pet's record goes
    /// with the save that kept its release; the request's answer stays), or null.</summary>
    internal CharacterKey? RetainedOwner(PetId pet, Guid operation)
    {
        foreach (var ((owner, id), op) in _retained)
            if (id == operation && op.Pet == pet) return owner;
        return null;
    }

    /// <summary>False from a change of the server world until the roster's next step, which ends the old world's records and
    /// requests.</summary>
    internal bool InWorld => _world.WorldEpoch == _epoch;

    private void Complete(Op op, bool ok, string? reason, PetRecord? p)
    {
        if (op.Source.Task.IsCompleted) return;
        op.DoneAt = _world.Now;
        if (p is not null && ReferenceEquals(p.Running, op)) p.Running = null;
        // nobody waits for a login's summon: the log is where its answer can be read
        if (!ok && op is { Internal: true, Payload: "login" } && p is { WantsSummoned: true, Life: not PetLife.Released } && _world.OnlineOwner(op.OwnerKey) is not null)
            PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: pet {op.Pet} did not come back to its owner at login ({reason})");
        op.Source.TrySetResult(new PetResult(ok, ok ? null : reason, p?.View(_epoch), op.OperationId, op.Costs.ToList()));
    }

    // ---- the step ----

    /// <summary>A step of a sixtieth of a second (tests).</summary>
    public void Step() => _ = StepWithOnline(1.0 / 60);

    /// <summary>Runs one roster step and returns the tick's online-owner snapshot so <see cref="PetsRuntime"/> can reuse it
    /// for view publishing without querying <see cref="IPetWorld.OnlineOwners"/> twice per tick.</summary>
    internal IReadOnlyList<PetOwner> StepWithOnline(double seconds)
    {
        _played += seconds;
        if (_world.WorldEpoch != _epoch) WorldChanged();
        if (_ended.Count > 0) SettleEnded();
        IReadOnlyList<PetOwner> online;
        if (_epoch == 0)
        {
            _onlineScratch.Clear();
            online = _onlineScratch;
        }
        else if (_world is GamePetWorld gameWorld)
        {
            gameWorld.FillOnlineOwners(_onlineScratch);
            online = _onlineScratch;
        }
        else
        {
            online = _world.OnlineOwners();
        }
        Presence(online);
        if (_hostileDirty || _presenceChanged)
        {
            try
            {
                _world.SyncHostility(_hostile);
                _hostileDirty = _presenceChanged = false;
            }
            catch (Exception e) { Threw(0, "telling the world who may hurt whom", e); }   // tried again next step
        }
        Reconcile();
        TidyDecor(online);
        if (_leftovers.Count > 0) RetireLeftovers();
        Move(online);
        AdvanceRunning();
        if (_taking.Count > 0) AdvanceTaking();
        StartQueued();
        Expire();
        Flush();
        return online;
    }

    private void Flush()
    {
        if (_events.Count == 0) return;
        var list = _events.ToList();
        _events.Clear();
        foreach (var e in list) Post(e);
    }

    private void Expire()
    {
        if (_retained.Count == 0) return;
        var now = _world.Now;
        _expireScratch.Clear();
        try
        {
            foreach (var (key, op) in _retained)
                if (!double.IsNaN(op.DoneAt) && now - op.DoneAt >= RetainSeconds) _expireScratch.Add(key);
            for (var i = 0; i < _expireScratch.Count; i++) _retained.Remove(_expireScratch[i]);
        }
        finally
        {
            _expireScratch.Clear();
        }
    }

    /// <summary>The server world ended (or another started): nothing is restored into another world. Bodies are gone with
    /// it; live pets become absent with their health kept; running requests end WorldEnded; the next world's records are
    /// read from its own save.</summary>
    private void WorldChanged()
    {
        foreach (var p in _pets.Values)
        {
            LetGo(p.Body);
            LetGo(p.Decor);
            if (p.Running is { } op)
            {
                op.Held = null;
                LetGo(op.Body);
                op.Body = null;
                if (!EndWithWorld(op, p)) _ended.Add((op, p));
            }
            p.Body = null;
            p.Decor = null;
            p.Presence = PetPresence.Absent;
            p.Transition = PetTransition.None;
            p.Target = EntityRef.None;
            p.ReviveOperation = null;
            p.Snapshot = null;
            DropSession(p);
        }
        foreach (var t in _taking)
        {
            LetGo(t.Op.Body);
            Complete(t.Op, false, WorldEnded, null);
        }
        _taking.Clear();
        foreach (var left in _leftovers) LetGo(left.Body);
        _leftovers.Clear();
        _threw.Clear();
        foreach (var op in _queue) Complete(op, false, WorldEnded, null);
        _queue.Clear();
        _owners.Clear();
        _pets.Clear();
        GateAttempts.Clear();
        _online.Clear();
        _receipts.Clear();
        _retained.Clear();   // a closed world's operation ids never replay in the next one
        // declared duel pairs last for their world session (Pets.SetHostile): the next world starts with none, and the
        // native table (which forgot its pairs with the old epoch) is told so
        _hostileDirty |= _hostile.Count > 0;
        _hostile.Clear();
        _epoch = _world.WorldEpoch;
        OnWorldChanged?.Invoke();
    }

    // a body of the world that ended went with it: nothing is removed, the world side only forgets it
    private void LetGo(PetBody? body)
    {
        if (body is not null) TryRetire(body, PetChangeCause.WorldEnd);
    }

    internal event Action? OnWorldChanged;

    private const string WorldEnded = "WorldEnded: the server world ended";
    // revives whose world ended while their debit was in flight: answered once kiln.item_costs has settled it, or once that
    // took too long (CostSettled)
    private readonly List<(Op Op, PetRecord Pet)> _ended = [];

    private void SettleEnded()
    {
        for (var i = _ended.Count - 1; i >= 0; i--)
            if (EndWithWorld(_ended[i].Op, _ended[i].Pet)) _ended.RemoveAt(i);
    }

    /// <summary>The mods that defined <paramref name="definitions"/> unloaded: requests of their pets end, bodies are retired
    /// (their health and the owner's wish kept), anchors stay. The records stay, dormant until a definition comes back.</summary>
    internal void Unload(IReadOnlyCollection<string> definitions)
    {
        foreach (var p in _pets.Values.Where(p => definitions.Contains(p.Definition)).ToList())
        {
            if (p.Running is { Kind: Kind.Revive }) CancelChannel(p, PetChangeCause.Unload);
            else if (p.Running is { } op) EndStaging(op, p, "DefinitionUnloaded: the mod that defined the pet unloaded", PetChangeCause.Unload);
            if (p.Body is null || p.Transition == PetTransition.Downing) continue;   // one going down is down once: that goes on (Reconcile)
            if (DownBefore(p) is { } down) BeginDown(p, down);
            else RetireForLeave(p, PetChangeCause.Unload);
        }
        foreach (var t in _taking.Where(t => definitions.Contains(t.Definition.Id)).ToList())
            EndTaking(t, "DefinitionUnloaded: the mod that defined the pet unloaded");
        foreach (var op in _queue.Where(q => _pets.TryGetValue(q.Pet, out var p) && definitions.Contains(p.Definition)).ToList())
        {
            _queue.Remove(op);
            Complete(op, false, "DefinitionUnloaded: the mod that defined the pet unloaded", State(op.Pet));
        }
        Flush();
    }

    // ---- owners coming and going ----

    private void Presence(IReadOnlyList<PetOwner> online)
    {
        if (_epoch == 0) return;
        _onlineNow.Clear();
        for (var i = 0; i < online.Count; i++)
        {
            var k = online[i].Key;
            if (!k.IsNone && !k.IsAccountOnly) _onlineNow.Add(k);
        }
        _presenceScratch.Clear();
        try
        {
            foreach (var k in _online)
                if (!_onlineNow.Contains(k)) _presenceScratch.Add(k);
            for (var i = 0; i < _presenceScratch.Count; i++)
            {
                var left = _presenceScratch[i];
                _presenceChanged = true;
                _online.Remove(left);
                OwnerLeft(left);
            }
            _presenceScratch.Clear();
            foreach (var k in _onlineNow)
                if (!_online.Contains(k)) _presenceScratch.Add(k);
            for (var i = 0; i < _presenceScratch.Count; i++)
            {
                var came = _presenceScratch[i];
                _presenceChanged = true;
                _online.Add(came);
                OwnerCame(came);
            }
        }
        finally
        {
            _onlineNow.Clear();
            _presenceScratch.Clear();
        }
    }

    private static PetOwner? FindOnline(IReadOnlyList<PetOwner> online, CharacterKey key)
    {
        for (var i = 0; i < online.Count; i++)
            if (online[i].Key == key) return online[i];
        return null;
    }

    /// <summary>Logout: requests end, live bodies are retired (Ready becomes Ready/Absent with its health kept, Downed stays
    /// Downed/Absent); WantsSummoned is kept, so the next login brings it back. No release, no ownership loss.</summary>
    private void OwnerLeft(CharacterKey key)
    {
        if (!_owners.TryGetValue(key, out var o)) return;
        foreach (var p in o.Pets)
        {
            if (p.Running is { Kind: Kind.Revive }) CancelChannel(p, PetChangeCause.Logout);   // its preview goes with it
            else if (p.Running is { } op) EndStaging(op, p, "OwnerLeft: the owner left the world", PetChangeCause.Logout);
            CancelChannel(p, PetChangeCause.Logout);
            if (p.Transition == PetTransition.Downing) continue;   // down once, whoever leaves meanwhile: that goes on (Reconcile)
            if (p.Body is not null && DownBefore(p) is { } down) BeginDown(p, down);
            else if (p.Body is not null) RetireForLeave(p, PetChangeCause.Logout);
            else if (p.Presence == PetPresence.RecoveryAnchor)
                Mutate(p, Guid.Empty, PetChangeCause.Logout, s => s.Presence = PetPresence.Absent, c => new PetRecoveryAnchorChangedEvent(c));
        }
        foreach (var op in _queue.Where(q => q.OwnerKey == key).ToList())
        {
            _queue.Remove(op);
            Complete(op, false, "OwnerLeft: the owner left the world", State(op.Pet));
        }
    }

    private void RetireForLeave(PetRecord p, PetChangeCause cause)
    {
        ReadInto(p);
        if (!TryRetire(p.Body!, cause))
        {
            // retried at the next step, after RetireRetries once in 60: the body stays protected meanwhile, never left as a wild creature
            if (p.PendingLeave is null) p.RetireTries = 0;
            p.Presence = PetPresence.Retiring;
            p.PendingLeave = cause;
            return;
        }
        p.PendingLeave = null;
        Mutate(p, Guid.Empty, cause, s =>
        {
            s.Body = null;
            s.Presence = PetPresence.Absent;
            s.Transition = PetTransition.None;
            s.Target = EntityRef.None;
            s.Snapshot = null;
            DropSession(s);
        }, c => new PetBodyRetiredEvent(c));
    }

    /// <summary>Login: the records are read, and what the owner wanted out comes back (a Ready pet's body; a Downed pet's
    /// anchor next to its owner, never its health), also one whose body is still leaving or whose cut revive
    /// still waits for its cost: the summon waits its turn.</summary>
    private void OwnerCame(CharacterKey key)
    {
        var o = EnsureLoaded(key);
        if (o is null) return;
        foreach (var p in o.Pets.Where(p => p.WantsSummoned && p.Life != PetLife.Released && (p.Body is null || p.Presence == PetPresence.Retiring)))
            _queue.Add(new Op { Kind = Kind.LoginSummon, OperationId = Guid.NewGuid(), OwnerKey = key, Pet = p.Id, Payload = "login" });
    }

    /// <summary>How long until a login's summon is tried again (seconds).</summary>
    internal const double LoginRetrySeconds = 2;

    /// <summary>A summon that found no place, could not read its owner's level or cannot make bodies yet. The login's own is
    /// tried again while its owner is in the game and still wants the pet out: in the step a player appears, the ground around
    /// them may not be loaded yet, and nobody would ask again. Every other request gets its answer.</summary>
    private void NoPlaceYet(Op op, PetRecord p, string reason)
    {
        if (op is not { Internal: true, Payload: "login" })
        {
            Complete(op, false, reason, p);
            return;
        }
        if (op.Waits is null)
            PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: pet {p.Id} cannot come back to its owner yet ({reason}); tried again every {LoginRetrySeconds:0} s while they are in the game");
        op.Waits = reason;
        op.NotBefore = _world.Now + LoginRetrySeconds;
        op.Search = null;   // from the start, near the owner as they stand then
        p.Running = null;
        _queue.Add(op);
    }

    internal OwnerState? EnsureLoaded(CharacterKey key)
    {
        if (key.IsNone || key.IsAccountOnly) return null;
        if (_owners.TryGetValue(key, out var have)) return have;
        if (!_store.Available || _epoch == 0) return null;
        var o = new OwnerState(key);
        if (_store.Load(key) is { } json)
        {
            var problems = new List<string>();
            var doc = PetRecordJson.Read(json, key, problems);
            foreach (var line in problems) PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: character {key}: {line}");
            if (doc is null) o.Unread = json;
            else
            {
                o.Kept.AddRange(doc.Kept ?? []);
                foreach (var r in doc.Pets)
                {
                    if (_pets.ContainsKey(r.Id))
                    {
                        // one PetId, one owner: a record naming a pet another character holds stays in this document as it is
                        PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: character {key}: pet {r.Id} belongs to another character here; its record is kept, not used");
                        o.Kept.Add(PetRecordJson.Record(r).ToJsonString());
                        continue;
                    }
                    var p = new PetRecord
                    {
                        Id = r.Id, Owner = key, Definition = r.Definition, Life = r.Life, WantsSummoned = r.WantsSummoned, Order = r.RequestedOrder,
                        Level = r.Level, HealthFraction = r.Life == PetLife.Downed ? 0 : r.HealthFraction, LastHealthMax = r.LastHealthMax,
                        OwnMaxHealth = r.MaxHealth, Anchor = r.RecoveryAnchor, AnchorWorld = r.AnchorWorld, StateRevision = r.StateRevision, DurableRevision = r.StateRevision,
                        Presence = PetPresence.Absent,
                    };
                    o.Pets.Add(p);
                    _pets[p.Id] = p;
                    PetsGate.Changed(p.View(_epoch));  // the Gate's petState knows a pet once its owner's records are read
                }
            }
        }
        _owners[key] = o;
        return o;
    }

    // ---- live bodies ----

    /// <summary>19d §4.5: current wounds are read again before any voluntary retirement (dismiss, release, logout, an
    /// unload): a lethal reading or a latched down is a down, never hidden by the voluntary path.</summary>
    private bool DownedNow(PetRecord p, out PetChangeCause cause)
    {
        cause = PetChangeCause.NativeLethal;
        if (p.Body is null) return false;
        if (TryRead(p.Body) is not { } r) return false;
        if (!r.Exists) cause = PetChangeCause.BodyLost;
        else if (r.ProtectionLost) cause = PetChangeCause.ProtectionLost;
        return !r.Exists || r.Lethal || r.ProtectionLost;
    }

    /// <summary>A body's reading. One that throws (the game's entity read faulted) says nothing, neither that the body is gone
    /// nor that it lives: null, and whoever asked goes on with what was read last. It never stops the other pets.</summary>
    private PetBodyReading? TryRead(PetBody body)
    {
        try { return _world.Read(body); }
        catch (Exception e)
        {
            Threw(body.Generation, $"reading body {body}", e);
            return null;
        }
    }

    // what threw outside a request: by body (its generation; 0: no body) and what was done. Logged once each
    private readonly HashSet<(ulong Body, string What)> _threw = [];

    private void Threw(ulong body, string what, Exception e)
    {
        if (_threw.Add((body, what))) PetsRuntime.Log(LogLevel.Error, $"Kiln.Pets: {what} threw (logged once): {e}");
    }

    /// <summary>A down the final save staging captured, or one the body shows now (<see cref="DownedNow"/>); null when none.</summary>
    private PetChangeCause? DownBefore(PetRecord p) => p.PendingDown ?? (DownedNow(p, out var cause) ? cause : (PetChangeCause?)null);

    /// <summary>A down takes over a dismiss or a release in flight: it settles as the definition (or PetDowningEvent) says, and
    /// the request reports it. A release of a pet that is down then goes on (as <see cref="Release"/> does).</summary>
    private void DownDuring(Op op, PetRecord p, PetChangeCause cause)
    {
        BeginDown(p, cause);
        if (op.Kind != Kind.Release)
        {
            Complete(op, false, "BodyDowned: the pet went down before it was dismissed", p);
            return;
        }
        if (p.Life == PetLife.Released) Complete(op, true, null, p);
        else if (p.Transition == PetTransition.Downing) Complete(op, false, "Busy: the pet is going down; release it once it is down", p);
        else ReleaseBodyless(op, p);
    }

    private void ReadInto(PetRecord p)
    {
        if (p.Body is null || TryRead(p.Body) is not { } r) return;
        if (!r.Exists || r.Lethal) return;
        // unchanged: the record's share is the exact one, the body's whole numbers are not (33% of a maximum of 1 is 1 of 1)
        if (r.HealthMax > 0 && (r.Health != p.Health || r.HealthMax != p.HealthMax))
        {
            p.Health = r.Health;
            p.HealthMax = r.HealthMax;
            p.LastHealthMax = r.HealthMax;
            p.HealthFraction = Math.Clamp((double)r.Health / r.HealthMax, 0, 1);
        }
    }

    /// <summary>Every bound body, every step, before any request: a body gone is a lost body (never rebuilt by itself), a
    /// lethal reading or the guard's latch is a down, health changes are stats.</summary>
    private void Reconcile()
    {
        if (_pets.Count == 0) return;
        _petScratch.Clear();
        foreach (var pet in _pets.Values) _petScratch.Add(pet);
        try
        {
            for (var i = 0; i < _petScratch.Count; i++)
            {
                var p = _petScratch[i];
                if (p.PendingLeave is { } leave && p.Body is not null)
                {
                    // 19d §4.5: a retried retirement reads the wounds again first; a down that came meanwhile is a down
                    if (DownBefore(p) is { } down) BeginDown(p, down);
                    else if (++p.RetireTries <= RetireRetries || p.RetireTries % 60 == 0) RetireForLeave(p, leave);
                    continue;
                }
                if (p.Transition == PetTransition.Downing)
                {
                    ContinueDown(p);
                    continue;
                }
                if (p.PendingDown is { } pending)
                {
                    if (p.Running is { Kind: Kind.Dismiss or Kind.Release } voluntary) DownDuring(voluntary, p, pending);
                    else BeginDown(p, pending);
                    continue;
                }
                if (p.Body is null || p.Presence != PetPresence.Live || p.Transition is PetTransition.Spawning or PetTransition.Dismissing or PetTransition.Releasing) continue;
                if (TryRead(p.Body) is not { } r) continue;
                if (!r.Exists)
                {
                    BeginDown(p, PetChangeCause.BodyLost);
                    continue;
                }
                if (r.ProtectionLost)
                {
                    BeginDown(p, PetChangeCause.ProtectionLost);
                    continue;
                }
                if (r.ControlLost is { } lost)
                {
                    // the broker ended a lease of ours: the body is no longer held as a pet; it is retired (never left wild)
                    PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: pet {p.Id}: {lost}; its body is retired");
                    BeginDown(p, PetChangeCause.Control);
                    continue;
                }
                if (r.Lethal)
                {
                    BeginDown(p, PetChangeCause.NativeLethal);
                    continue;
                }
                if (double.IsFinite(r.Position.X) && double.IsFinite(r.Position.Y) && double.IsFinite(r.Position.Z)) p.LastSafe = r.Position;
                if (r.HealthMax > 0 && (r.Health != p.Health || r.HealthMax != p.HealthMax))
                    Mutate(p, Guid.Empty, PetChangeCause.Stats, s =>
                    {
                        s.Health = r.Health;
                        s.HealthMax = r.HealthMax;
                        s.LastHealthMax = r.HealthMax;
                        s.HealthFraction = Math.Clamp((double)r.Health / r.HealthMax, 0, 1);
                    }, c => new PetStatsChangedEvent(c));
                ObserveOrder(p);
            }
        }
        finally
        {
            _petScratch.Clear();
        }
    }

    private PetOrderState OrderStateOf(PetRecord p, PetBody body)
    {
        if (p.BackRefused) return PetOrderState.Starting;
        try { return _world.OrderState(body); }
        catch (Exception e)
        {
            Threw(body.Generation, $"reading the order's state of body {body}", e);
            return p.OrderState;
        }
    }

    // a live body's order state: a change is told as any change of the pet, but nothing of it is saved
    private void ObserveOrder(PetRecord p)
    {
        if (p.Body is null) return;
        var state = OrderStateOf(p, p.Body);
        if (state == p.OrderState) return;
        var before = p.View(_epoch);
        p.OrderState = state;
        p.BumpUnsaved();
        Changed(p, Guid.Empty, PetChangeCause.Control, before, [c => new PetOrderStateChangedEvent(c)], saves: false);
    }

    /// <summary>A pet goes down: the mods choose what it becomes, its producers are revoked and its combat body retired;
    /// only once the body is gone does the pet settle and PetDownedEvent go out.</summary>
    private void BeginDown(PetRecord p, PetChangeCause cause)
    {
        if (p.Running is { } op && op.Kind is not (Kind.Dismiss or Kind.Release))
            Complete(op, false, $"BodyDowned: the pet went down ({cause})", p);
        CancelChannel(p, cause);
        var def = p.Snapshot ?? PetsRuntime.Definition(p.Definition);
        var outcome = def?.Downed.Outcome ?? PetDownedOutcome.RecoveryAnchor;
        try { outcome = AskDowning(new PetDowningEvent(p.View(_epoch), cause, outcome)).Outcome; }
        catch (Exception e) { PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: a PetDowningEvent handler threw: {e.Message}"); }
        if (!Enum.IsDefined(outcome)) outcome = PetDownedOutcome.RecoveryAnchor;
        p.DownOutcome = outcome;
        p.DownCause = cause;
        var captured = p.PendingDown is not null;   // the final save staging already wrote it Downed with its revision
        p.PendingDown = null;
        p.PendingLeave = null;   // a body on its way out goes as a downed one now
        if (p.Body is not null && cause != PetChangeCause.BodyLost)
        {
            if (captured) { p.Transition = PetTransition.Downing; p.Presence = PetPresence.Retiring; }
            else Mutate(p, Guid.Empty, cause, s => { s.Transition = PetTransition.Downing; s.Presence = PetPresence.Retiring; }, c => new PetTransitionChangedEvent(c));
            p.RetireTries = 0;
            p.DownCaptured = captured;
            ContinueDown(p);
            return;
        }
        p.DownCaptured = captured;
        // a body the world lost is retired all the same: its guard row and broker binding go only with the retirement (the
        // native guard matches rows by world and entity id: never left for the next creature that gets the id)
        if (p.Body is { } lost) RetireLeft(lost, cause, lost: true);
        SettleDown(p);
    }

    // bodies no pet has any more whose retirement in the world is not confirmed yet: a lost body (its pet moved on), or one
    // made for a summon or a revive that then ended. Tried every step, after RetireRetries tries once in 60. A lost body's
    // entity id that is some new entity's by then is never retired (that would destroy the new entity): it is let go, logged
    private readonly List<(PetBody Body, PetChangeCause Cause, bool Lost, int Tries)> _leftovers = [];

    private void RetireLeft(PetBody body, PetChangeCause cause, bool lost)
    {
        if (!lost && Loosed(body)) return;
        if (!TryRetire(body, cause)) _leftovers.Add((body, cause, lost, 0));
    }

    // a retirement that throws is one that did not happen: tried again like any other, and the other pets go on
    private bool TryRetire(PetBody body, PetChangeCause cause)
    {
        try
        {
            var gone = _world.Retire(body, cause);
            if (gone && _threw.Count > 0) _threw.RemoveWhere(t => t.Body == body.Generation);
            return gone;
        }
        catch (Exception e)
        {
            Threw(body.Generation, $"retiring body {body} (it is tried again)", e);
            return false;
        }
    }

    private void RetireLeftovers()
    {
        for (var i = _leftovers.Count - 1; i >= 0; i--)
        {
            var (body, cause, lost, tries) = _leftovers[i];
            _leftovers[i] = (body, cause, lost, ++tries);
            if (tries == RetireRetries) PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: body {body}, no pet's any more, could not be retired in {tries} steps; tried once in 60 from now (it stays protected)");
            if (tries > RetireRetries && tries % 60 != 0) continue;
            var now = lost ? TryRead(body) : null;
            if (lost && now is null) continue;   // not known whose the id is now: tried again
            if (now is { Exists: true })
            {
                _leftovers.RemoveAt(i);
                PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: the lost body {body} was not retired yet and its entity id is in use again; it is let go as it is");
                continue;
            }
            if (TryRetire(body, cause)) _leftovers.RemoveAt(i);
        }
    }

    private void ContinueDown(PetRecord p)
    {
        if (p.Body is not null)
        {
            // the guard keeps it protected and its outgoing hits denied; never resumed as alive. Tried every step, after
            // RetireRetries tries once in 60, as the leftovers are
            if (++p.RetireTries > RetireRetries && p.RetireTries % 60 != 0) return;
            if (!TryRetire(p.Body, p.DownCause ?? PetChangeCause.NativeLethal))
            {
                if (p.RetireTries is 1 or RetireRetries) PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: pet {p.Id}: its body {p.Body} could not be retired yet; retrying (it stays protected)");
                return;
            }
        }
        SettleDown(p);
    }

    private void SettleDown(PetRecord p)
    {
        var cause = p.DownCause ?? PetChangeCause.NativeLethal;
        var outcome = p.DownOutcome ?? PetDownedOutcome.RecoveryAnchor;
        var hadBody = p.Body is not null || cause == PetChangeCause.BodyLost;
        var anchor = p.LastSafe ?? p.Anchor;
        var events = new List<Func<PetChange, PetChangeEvent>>();
        if (cause == PetChangeCause.ProtectionLost) events.Add(c => new PetProtectionLostEvent(c));
        if (cause == PetChangeCause.BodyLost) events.Add(c => new PetBodyLostEvent(c));
        else if (hadBody) events.Add(c => new PetBodyRetiredEvent(c));
        events.Add(c => new PetDownedEvent(c));
        if (outcome == PetDownedOutcome.Release) events.Add(c => new PetReleasedEvent(c));
        var decor = outcome == PetDownedOutcome.Body && anchor is { } lying ? MakeDecor(p, lying) : null;
        Mutate(p, Guid.Empty, cause, s =>
        {
            s.Body = null;
            s.Decor = decor;
            s.Life = outcome == PetDownedOutcome.Release ? PetLife.Released : PetLife.Downed;
            s.Health = 0;
            s.HealthFraction = 0;
            s.Transition = PetTransition.None;
            s.Order = PetOrder.Follow;
            s.Target = EntityRef.None;
            s.Snapshot = null;
            DropSession(s);
            s.Anchor = anchor;
            s.AnchorWorld = PetsRuntime.WorldId;
            s.Presence = outcome is PetDownedOutcome.RecoveryAnchor or PetDownedOutcome.Body && anchor is not null ? PetPresence.RecoveryAnchor : PetPresence.Absent;
            if (outcome == PetDownedOutcome.Release) s.WantsSummoned = false;
        }, bump: !p.DownCaptured || outcome == PetDownedOutcome.Release, events.ToArray());
        p.DownOutcome = null;
        p.DownCause = null;
        p.DownCaptured = false;
    }

    // ---- decorative bodies (PetDownedOutcome.Body) ----

    /// <summary>A decorative body of <paramref name="p"/>'s creature lying at <paramref name="at"/>; null (logged) when none
    /// can be made: the pet then lies as a bodyless anchor.</summary>
    private PetBody? MakeDecor(PetRecord p, WorldPosition at)
    {
        PetBody? decor;
        string? noDecor;
        try
        {
            if (_world.OnlineOwner(p.Owner) is not { } owner || (p.Snapshot ?? PetsRuntime.Definition(p.Definition)) is not { } def ||
                PetCreatures.Resolve(def.Creature, out _) is not { Problem: null } creature)
                return null;
            decor = _world.CreateDecor(new PetBodyRequest
            {
                Pet = p.Id, Owner = p.Owner, OwnerSession = owner.Session, Definition = def, Creature = creature, Position = at,
                Level = Math.Max(1, p.Level), HealthFraction = 1,
            }, out noDecor);
        }
        catch (Exception e)
        {
            // what lies there is for the eyes only: the pet's down, its revive's answer and the other pets go on
            PetsRuntime.Log(LogLevel.Error, $"Kiln.Pets: making pet {p.Id}'s decorative body threw; the pet lies as a bodyless anchor: {e}");
            return null;
        }
        if (decor is null) PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: pet {p.Id} lies as a bodyless anchor: no decorative body ({noDecor})");
        return decor;
    }

    /// <summary>Every step: a decorative body lies only while its pet is downed at that anchor with its owner in game and its
    /// definition loaded, and while it is still inert: alive, its guard row holding (a withdrawn guard would leave a killable
    /// creature with loot and XP) and its lease the broker's (an ended lease gives its AI and SteeringAgent back). It is held
    /// still, and retired the step that stops being so (a revive, a dismiss, a release, a re-anchor, a logout, an unload, a
    /// lost guard or lease: the pet keeps its bodyless anchor). One the world lost is retired all the same (its guard row and broker binding, which
    /// the native guard matches by world and entity id, go only with the retirement: never left for the next creature that
    /// gets the id).</summary>
    private void TidyDecor(IReadOnlyList<PetOwner> online)
    {
        if (_pets.Count == 0) return;
        foreach (var p in _pets.Values)
        {
            if (p.Decor is not { } d) continue;
            var keep = p.Life == PetLife.Downed && p.Presence == PetPresence.RecoveryAnchor && p.Anchor is { } a &&
                       FindOnline(online, p.Owner) is not null && PetsRuntime.Definition(p.Definition) is not null &&
                       TryRead(d) is { Exists: true, Dead: false, ProtectionLost: false, ControlLost: null } r && r.Position.DistanceTo(a) <= 2;
            try
            {
                if (keep && _world.HoldDecor(d))
                {
                    p.DecorTries = 0;
                    continue;
                }
            }
            catch (Exception e) { Threw(d.Generation, $"holding the decorative body {d}", e); }   // not known to be held: it goes
            if (++p.DecorTries > RetireRetries && p.DecorTries % 60 != 0) continue;
            if (!TryRetire(d, PetChangeCause.Request)) continue;   // tried again next step, after RetireRetries once in 60
            p.DecorTries = 0;
            Mutate(p, Guid.Empty, PetChangeCause.Request, s => s.Decor = null, bump: false);
        }
    }

    // ---- movement (package 4) ----

    /// <summary>The engine side of followers; null: bodies are not moved (no follower in this process).</summary>
    internal IPetMover? Mover { get; set; }
    private Func<PetRecord, bool>? _mayAttack;

    private void DropSession(PetRecord p)
    {
        var f = p.Session as PetFollower;
        p.Session = null;
        p.OrderState = PetOrderState.None;
        p.BackRefused = false;
        if (f is null || Mover is null) return;
        try { f.Forget(Mover); }
        catch (Exception e) { Threw(0, "canceling a follower's path request", e); }
    }

    /// <summary>Every live pet's follower, after the bodies were read and before requests: follow, stay, attack.</summary>
    private void Move(IReadOnlyList<PetOwner> online)
    {
        if (Mover is null || _pets.Count == 0) return;
        _petScratch.Clear();
        foreach (var pet in _pets.Values) _petScratch.Add(pet);
        try
        {
            for (var i = 0; i < _petScratch.Count; i++)
            {
                var p = _petScratch[i];
                if (p.Body is null || p.Presence != PetPresence.Live || p.Transition != PetTransition.None || p.Life != PetLife.Ready) continue;
                if (FindOnline(online, p.Owner) is not { } owner) continue;
                var def = p.Snapshot ?? PetsRuntime.Definition(p.Definition);
                if (def is null) continue;
                var f = p.Session as PetFollower;
                if (f is null) p.Session = f = new PetFollower { MayAttack = _mayAttack ??= x => TargetCheck(x, x.Target) is null };
                try { f.Step(p, def, owner, Mover, _world.Now); }
                catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
                {
                    if (_threw.Add((p.Body.Generation, "following: " + e.GetType().Name)))
                        PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: pet {p.Id}'s follower (logged once): {e.Message}");
                }
                catch (Exception e) { Threw(p.Body.Generation, $"moving body {p.Body}", e); }
                if (!f.TargetEnded || p.Order != PetOrder.Attack) p.BackRefused = false;
                else
                {
                    // the target is gone, dead or protected: back to following (the broker resumes the base lease under the
                    // combat one). Refused for now: the next step asks again, or an attack that waits would start later
                    // under a Follow order
                    var back = false;
                    try { back = _world.Order(p.Body, PetOrder.Follow, EntityRef.None, out _); }
                    catch (Exception e) { Threw(p.Body.Generation, $"ordering body {p.Body} back", e); }
                    p.BackRefused = !back;
                    if (!back)
                    {
                        ObserveOrder(p);
                        continue;
                    }
                    Ordered(p, Guid.Empty, PetChangeCause.Control, PetOrder.Follow, EntityRef.None);
                }
            }
        }
        finally
        {
            _petScratch.Clear();
        }
    }

    // ---- running requests ----

    private void AdvanceRunning()
    {
        if (_pets.Count == 0) return;
        _petScratch.Clear();
        foreach (var pet in _pets.Values) _petScratch.Add(pet);
        try
        {
            for (var i = 0; i < _petScratch.Count; i++)
            {
                var p = _petScratch[i];
                if (p.Running is not { } op || op.Source.Task.IsCompleted) continue;
                try { Advance(op, p); }
                catch (Exception e) { Faulted(op, p, e); }
            }
        }
        finally
        {
            _petScratch.Clear();
        }
    }

    private void StartQueued()
    {
        if (_queue.Count == 0) return;
        _opScratch.Clear();
        for (var i = 0; i < _queue.Count; i++) _opScratch.Add(_queue[i]);
        _queue.Clear();
        try
        {
            for (var i = 0; i < _opScratch.Count; i++)
            {
                // a fault in one is its own: the requests after it have left the queue too, and start all the same
                try { Start(_opScratch[i]); }
                catch (Exception e) { Faulted(_opScratch[i], State(_opScratch[i].Pet), e); }
            }
        }
        finally
        {
            _opScratch.Clear();
        }
    }

    private void Start(Op op)
    {
        if (op.NotBefore > _world.Now)
        {
            _queue.Add(op);
            return;
        }
        if (op.Kind == Kind.Grant)
        {
            Grant(op);
            return;
        }
        if (op.Kind == Kind.Adopt)
        {
            AdoptOp(op);
            return;
        }
        if (!_pets.TryGetValue(op.Pet, out var p))
        {
            EnsureLoaded(op.OwnerKey);
            if (!_pets.TryGetValue(op.Pet, out p))
            {
                Complete(op, false, "NotFound: no such pet", null);
                return;
            }
        }
        if (p.Owner != op.OwnerKey)
        {
            Complete(op, false, "NotOwner: the pet belongs to another character", null);
            return;
        }
        if (p.Life == PetLife.Released)
        {
            Complete(op, false, "AlreadyReleased: the pet was released", p);
            return;
        }
        if (op is { Internal: true, Payload: "login" } && !p.WantsSummoned)
        {
            Complete(op, false, "NotSummoned: the pet was put away since its owner joined", p);   // that answer was Ok: it holds
            return;
        }
        // revisions that only changed OrderState are no change a request was made against
        if (op.Expected != 0 && (op.Expected > p.StateRevision || op.Expected < p.StateRevision - p.Unsaved))
        {
            Complete(op, false, $"StaleRevision: the pet is at revision {p.StateRevision}, the request was made at {op.Expected}", p);
            return;
        }
        if (op.Kind == Kind.CancelRevive)
        {
            CancelRevive(op, p);
            return;
        }
        // a summon still waiting for the ground (no body has been made yet) yields to dismiss or release, so a player
        // who sends the pet away or releases it during a wait gets their way; an adopt's background summon also makes room
        // for a summon somebody asked for (any other request is Busy, as while a body is being made: the pet still comes)
        if (p.Running is { Kind: Kind.Summon or Kind.LoginSummon, Phase: 0 } waiting &&
            p.Transition == PetTransition.None && p.PendingDown is null && p.PendingLeave is null)
        {
            if (op.Kind == Kind.Dismiss)
                Complete(waiting, false, "NotSummoned: the summon was canceled because the pet was dismissed", p);
            else if (op.Kind == Kind.Release)
                Complete(waiting, false, "AlreadyReleased: the summon was canceled because the pet was released", p);
            else if (waiting is { Internal: true, Payload: "adopt" } && op is { Internal: false, Kind: Kind.Summon or Kind.SummonInto })
                Complete(waiting, false, "Busy: another summon of the pet started", p);
        }
        // a body whose owner or mod left and that is not gone yet (PendingLeave) is on its way out under no request: one that
        // took it over would lose it on the way and never end
        if (p.Running is not null || p.Transition != PetTransition.None || p.PendingDown is not null || p.PendingLeave is not null)
        {
            if (op.Internal) _queue.Add(op);   // a login summon waits its turn
            else Complete(op, false, $"Busy: the pet is {(p.Transition != PetTransition.None ? p.Transition.ToString() : p.PendingLeave is not null ? "leaving" : "busy")}", p);
            return;
        }
        if (op.Kind != Kind.Grant && op.Kind != Kind.Release && op.Kind != Kind.Dismiss && op.Kind != Kind.SetFree)
        {
            var owner = op.Internal ? _world.OnlineOwner(op.OwnerKey) : _world.Owner(op.Who, out var why) ?? Refuse(op, p, why);
            if (owner is null)
            {
                if (op.Internal) Complete(op, false, "OwnerLeft", p);
                return;
            }
            op.Owner = owner.Value;
        }
        p.Running = op;
        switch (op.Kind)
        {
            case Kind.Summon or Kind.LoginSummon: Summon(op, p); break;
            case Kind.Dismiss: Dismiss(op, p); break;
            case Kind.Release: Release(op, p); break;
            case Kind.Command: Command(op, p); break;
            case Kind.Revive: StartRevive(op, p); break;
            case Kind.MaxHealth: SetMaxHealth(op, p); break;
            case Kind.SummonInto: SummonInto(op, p); break;
            case Kind.SetFree: SetFree(op, p); break;
            default: Complete(op, false, "Unsupported", p); break;
        }
    }

    /// <summary>A request that threw (a fault of Kiln's or the game's: mods' handlers are guarded where they run). One not
    /// under way yet is answered Failed, its pet left as it was. One under way is tried again at the next steps, and ends once
    /// <see cref="FaultRetries"/> of them threw: the body it made goes, the pet is as it was (never left busy), and the answer
    /// says what was taken. Logged when it first throws.</summary>
    private void Faulted(Op op, PetRecord? p, Exception e)
    {
        if (op.Faults++ == 0) PetsRuntime.Log(LogLevel.Error, $"Kiln.Pets: a {op.Kind} request of pet {op.Pet} threw: {e}");
        if (op.Source.Task.IsCompleted || (op.Phase != 0 && op.Faults < FaultRetries)) return;
        var why = $"Failed: Kiln.Pets could not run the request ({e.GetType().Name}: {e.Message})";
        if (p is null || !ReferenceEquals(p.Running, op)) Complete(op, false, why, p);
        else if (op is { Kind: Kind.Revive, Extra: Revival rv }) FailRevive(op, p, rv, why);
        else if (op is { Kind: Kind.Dismiss or Kind.Release, Phase: not 0 } && p.Body is not null) KeepBody(op, p, $" ({e.GetType().Name}: {e.Message})");
        else EndStaging(op, p, why, PetChangeCause.Request);
    }

    /// <summary>Ends a request whose pet got no body from it: a body being made never was the pet's, so it goes, and the
    /// record is as it was (no health, order or wish changed).</summary>
    private void EndStaging(Op op, PetRecord p, string reason, PetChangeCause cause)
    {
        if (op.Held is not null) LetCreatureGo(op);
        if (op.Body is { } staging && !ReferenceEquals(staging, p.Body)) RetireLeft(staging, cause, lost: false);
        op.Body = null;
        if (p.Transition == PetTransition.Spawning)
        {
            p.Snapshot = null;
            Mutate(p, op.OperationId, cause, s => s.Transition = PetTransition.None, c => new PetTransitionChangedEvent(c));
        }
        Complete(op, false, reason, p);
    }

    private PetOwner? Refuse(Op op, PetRecord p, string? why)
    {
        Complete(op, false, why ?? "OwnerOffline: the owner is not in game", p);
        return null;
    }

    private void Advance(Op op, PetRecord p)
    {
        switch (op.Kind)
        {
            case Kind.Summon or Kind.LoginSummon or Kind.SummonInto: AdvanceSummon(op, p); break;
            case Kind.Dismiss or Kind.Release: AdvanceRetire(op, p); break;
            case Kind.Revive: AdvanceRevive(op, p); break;
        }
    }

    // ---- a pet's own maximum health ----

    private void SetMaxHealth(Op op, PetRecord p)
    {
        var maximum = op.MaxHealth;
        if (maximum != 0 && !_world.CanSetMaxHealth(out var off))
        {
            Complete(op, false, off, p);
            return;
        }
        var live = p.Body is not null && p.Presence == PetPresence.Live;
        var after = default(PetBodyReading);
        if (live)
        {
            // wounds are read first: a body that is dying is a down, never given a new maximum
            if (DownBefore(p) is { } down)
            {
                Complete(op, false, "BodyDowned: the pet went down before its maximum was changed", p);
                BeginDown(p, down);
                return;
            }
            // the share is the record's (read from the body this step), so changing the number again never creeps it
            if (!_world.SetMaxHealth(p.Body!, maximum, p.HealthFraction, out var why))
            {
                Complete(op, false, why, p);
                return;
            }
            after = TryRead(p.Body!) ?? default;
        }
        var moved = after.HealthMax > 0 && (after.Health != p.Health || after.HealthMax != p.HealthMax);
        if (moved || p.OwnMaxHealth != maximum)
            Mutate(p, op.OperationId, PetChangeCause.Request, s =>
            {
                s.OwnMaxHealth = maximum;
                if (!moved) return;
                s.Health = after.Health;
                s.HealthMax = after.HealthMax;
                s.LastHealthMax = after.HealthMax;   // its share stays as it was
            }, c => new PetStatsChangedEvent(c));
        Complete(op, true, null, p);
    }

    // ---- grant ----

    private void Grant(Op op)
    {
        var def = op.Definition is { } id ? PetsRuntime.Definition(id) : null;
        if (def is null)
        {
            Complete(op, false, $"DefinitionUnknown: no pet definition {op.Definition}", null);
            return;
        }
        if (NewRecord(op, def, _world.OnlineOwner(op.OwnerKey)) is not { } p) return;
        var before = p.View(_epoch);
        AddRecord(p);
        Mutate(p, op.OperationId, PetChangeCause.Request, _ => { }, before, c => new PetGrantedEvent(c));
        Complete(op, true, null, p);
    }

    /// <summary>A new Ready record of <paramref name="def"/> for the op's owner, not yet added; null when the owner's
    /// records cannot take it (the op is completed with why): unreadable records, a cap, no level.</summary>
    private PetRecord? NewRecord(Op op, PetDefinition def, PetOwner? online)
    {
        var o = EnsureLoaded(op.OwnerKey);
        if (o is null)
        {
            Complete(op, false, _store.Available && _epoch != 0 ? "NoCharacter: the owner has no character id" : "RecordsUnavailable: no world records here", null);
            return null;
        }
        if (o.Unread is not null)
        {
            Complete(op, false, "RecordsUnreadable: this character's pet records are of a newer Kiln or do not read; they are kept as they are", null);
            return null;
        }
        var alive = o.Pets.Where(x => x.Life != PetLife.Released).ToList();
        if (alive.Count(x => x.Definition == def.Id) >= def.Caps.RetainedPerCharacter)
        {
            Complete(op, false, $"Capacity: the character keeps {def.Caps.RetainedPerCharacter} pets of {def.Id} already", null);
            return null;
        }
        if (o.Pets.Count >= MaxRecordsPerCharacter)
        {
            Complete(op, false, $"Capacity: a character keeps at most {MaxRecordsPerCharacter} pet records", null);
            return null;
        }
        var level = def.Level.Level;
        if (def.Level.Mode == PetLevelMode.OwnerAtTame)
        {
            if (online is not { Level: > 0 } owner)
            {
                Complete(op, false, "LevelUnavailable: the owner's level cannot be read (is the owner in game?)", null);
                return null;
            }
            level = owner.Level;
        }
        return new PetRecord { Id = new PetId(Guid.NewGuid()), Owner = op.OwnerKey, Definition = def.Id, Life = PetLife.Ready, Level = Math.Clamp(level, 1, PetDefinitionRules.MaxLevel), Presence = PetPresence.Absent };
    }

    private void AddRecord(PetRecord p)
    {
        EnsureLoaded(p.Owner)!.Pets.Add(p);
        _pets[p.Id] = p;
    }

    // ---- adopt (PETS-2: a pet record over a tamed wildlife or farm animal, or any creature its mod gives a player) ----

    private void AdoptOp(Op op)
    {
        var def = op.Definition is { } id ? PetsRuntime.Definition(id) : null;
        if (def is null)
        {
            Complete(op, false, $"DefinitionUnknown: no pet definition {op.Definition}", null);
            return;
        }
        if (_world.Owner(op.Who, out var offline) is not { } owner)
        {
            Complete(op, false, offline ?? "OwnerOffline: the owner is not in game", null);
            return;
        }
        var creature = PetCreatures.Resolve(def.Creature, out var unknown);
        var unfit = creature is null ? unknown : creature.Problem ?? MovementProblem(def, creature);
        if (creature is null || unfit is not null)
        {
            Complete(op, false, unfit, null);   // before anything changes: the creature stays
            return;
        }
        var options = op.Adopt ?? new PetAdoptOptions();
        if (SourceProblem(op.Target, def, creature, out var src, out _) is { } problem)
            Complete(op, false, problem, null);
        else if (_taking.Any(t => t.Op.Target.Id == op.Target.Id) || _pets.Values.Any(x => x.Running?.Held?.Creature.Id == op.Target.Id))
            Complete(op, false, "Busy: the creature is being taken already", null);
        else if (options.KeepBody)
            AdoptInBody(op, def, creature, owner, src, options);
        else if (NewRecord(op, def, owner) is { } p)
        {
            if (options.KeepHealth && src.HealthMax > 0) p.HealthFraction = Math.Clamp((double)src.Health / src.HealthMax, 0.01, 1);
            if (options.KeepHealth && src.HealthMax > 0) p.LastHealthMax = src.HealthMax;
            var before = p.View(_epoch);
            AddRecord(p);
            Mutate(p, op.OperationId, PetChangeCause.Request, _ => { }, before, c => new PetGrantedEvent(c));
            // the ownership commit is the record; then the creature's own body goes (the pet's comes from Summon), so the
            // world never has both. A body that cannot be removed is logged: the record stands
            var removed = !options.RemoveSource;
            var fault = "";
            try { removed = removed || _world.RemoveSource(op.Target); }
            catch (Exception e) { fault = $": {e}"; }
            if (!removed) PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: pet {p.Id} of {def.Id} was adopted; the creature {op.Target.Id} could not be removed{fault}");
            if (options.Summon)
                _queue.Add(new Op { Kind = Kind.LoginSummon, OperationId = Guid.NewGuid(), OwnerKey = p.Owner, Pet = p.Id, Payload = "adopt" });
            Complete(op, true, null, p);
        }
    }

    // ---- summon ----

    // a pet with a body or about to get one: a summon is making it, or a revive is past its last look at the limits (Recheck)
    private static bool Out(PetRecord x) => x.Body is not null || x.Transition == PetTransition.Spawning ||
        x.Running is { Kind: Kind.Revive, Phase: >= 3, Extra: Revival { CancelRequested: false } };
    private int LiveOf(CharacterKey owner) => _pets.Values.Count(x => x.Owner == owner && Out(x));
    private int LiveOfDefinition(string def) => _pets.Values.Count(x => x.Definition == def && Out(x));

    private void Summon(Op op, PetRecord p)
    {
        if (p.Life == PetLife.Downed)
        {
            SummonAnchor(op, p);
            return;
        }
        if (p.Body is not null)
        {
            Complete(op, true, null, p);   // idempotent: no health reset, no event
            return;
        }
        if (BodyFor(op, p) is not var (def, creature)) return;
        if (LevelOf(def, creature, p, op.Owner) is not (> 0 and var level))
        {
            NoPlaceYet(op, p, "LevelUnavailable: the owner's level cannot be read");
            return;
        }
        if (!Look(op.Search ??= new(), op.Owner.Position, 2, 4, def, creature, op.Owner.Entity.Id, out var at, out var notLooked,
                waitNotLoaded: op is not { Internal: true, Payload: "login" })) return;   // next step
        if (at is null)
        {
            NoPlaceYet(op, p, notLooked ?? "NoSafeGround: no safe ground 2 to 4 m from the owner");
            return;
        }
        p.Snapshot = def;
        Mutate(p, op.OperationId, PetChangeCause.Request, s => s.Transition = PetTransition.Spawning, c => new PetTransitionChangedEvent(c));
        var body = _world.CreateBody(new PetBodyRequest
        {
            Pet = p.Id, Owner = p.Owner, OwnerSession = op.Owner.Session, Definition = def, Creature = creature, Position = at.Value, Level = level,
            HealthFraction = Math.Max(p.HealthFraction, 1e-9), MaxHealth = p.OwnMaxHealth,
        }, out var refused);
        if (body is null)
        {
            EndStaging(op, p, refused ?? "SpawnRefused", PetChangeCause.Request);
            return;
        }
        op.Body = body;
        op.Level = level;
        op.Since = _world.Now;
        op.Phase = 1;
        AdvanceSummon(op, p);
    }

    // what a new body of p needs: its definition, its creature, and room for one more. Null: the request was answered
    private (PetDefinition Definition, PetCreatureInfo Creature)? BodyFor(Op op, PetRecord p)
    {
        if (!_world.CanMakeBodies(out var off))
        {
            NoPlaceYet(op, p, off);
            return null;
        }
        var def = PetsRuntime.Definition(p.Definition);
        if (def is null)
        {
            Complete(op, false, $"DefinitionUnknown: {p.Definition} is not defined in this session (the record is kept)", p);
            return null;
        }
        var creature = PetCreatures.Resolve(def.Creature, out var why);
        var unfit = creature is null ? why : creature.Problem ?? MovementProblem(def, creature);
        if (creature is null || unfit is not null)
        {
            Complete(op, false, unfit, p);
            return null;
        }
        if (Full(def, p.Owner) is { } full)
        {
            Complete(op, false, full, p);
            return null;
        }
        return (def, creature);
    }

    // why there is no room for one more body of def for the owner (the creatures being taken count)
    private string? Full(PetDefinition def, CharacterKey owner)
    {
        if (LiveOf(owner) + _taking.Count(t => t.Op.OwnerKey == owner) >= def.Caps.LivePerCharacter)
            return $"Capacity: {def.Caps.LivePerCharacter} live pet(s) per character for {def.Id}";
        if (LiveOfDefinition(def.Id) + _taking.Count(t => t.Definition.Id == def.Id) >= def.Caps.LivePerWorld)
            return $"Capacity: {def.Caps.LivePerWorld} live pets of {def.Id} in the world";
        return LiveBodies + _taking.Count >= MaxBodies ? $"Capacity: {MaxBodies} pet bodies in the world" : null;
    }

    // the level of a new body; 0 when the owner's cannot be read
    private static int LevelOf(PetDefinition def, PetCreatureInfo creature, PetRecord p, PetOwner owner)
    {
        var level = def.Level.Mode switch
        {
            PetLevelMode.Fixed => def.Level.Level,
            PetLevelMode.OwnerAtSummon => owner.Level,
            _ => p.Level,
        };
        return level <= 0 ? 0 : Math.Clamp(level, 1, creature.LevelMax > 0 ? Math.Min(creature.LevelMax, PetDefinitionRules.MaxLevel) : PetDefinitionRules.MaxLevel);
    }

    /// <summary>How long a summon, an anchor, a revive or a catch-up goes on looking while the step's ground queries are used
    /// up by others (seconds of the pets' clock).</summary>
    internal const double LookForGroundSeconds = 2;

    /// <summary>How long a summon, an anchor or a revive waits for unloaded ground near the spot (seconds of the pets'
    /// clock; below <see cref="PetCommandClient.TimeoutSeconds"/> so a client command gets the server's answer rather than
    /// timing out).</summary>
    internal const double LoadGroundSeconds = 8;

    // a place near the owner. False: still waiting (the step's ground queries were used up, or the ground around the spot
    // is not loaded yet), ask again later. True: at is the place, or null: no ground, or (notLooked says so) the look never
    // got through
    private bool Look(PlacementSearch search, WorldPosition near, double min, double max, PetDefinition def, PetCreatureInfo? creature, EntityId owner,
        out WorldPosition? at, out string? notLooked, bool waitNotLoaded = true)
    {
        var now = _world.Now;
        if (waitNotLoaded && search.NotBefore > now)
        {
            at = null;
            notLooked = null;
            return false;
        }
        at = _world.SafeGround(near, min, max, def, creature, owner, search);
        return Looked(search, now, ref at, out notLooked, waitNotLoaded);
    }

    internal static bool Looked(PlacementSearch search, double now, ref WorldPosition? at, out string? notLooked, bool waitNotLoaded = true)
    {
        notLooked = null;
        if (at is not null) return true;
        if (search.NotLooked)
        {
            if (double.IsNaN(search.Until))
            {
                var until = now + LookForGroundSeconds;
                search.Until = double.IsNaN(search.LoadUntil) ? until : Math.Min(until, search.LoadUntil);
            }
            if (now < search.Until) return false;
            at = search.Crowded;   // what was seen so far
            if (at is null) notLooked = "GroundNotLooked: the step's ground queries stayed used up, so the ground was not looked at (not the same as no room; ask again)";
            search.Restart();
            return true;
        }
        if (!search.NotLoaded) return true;
        if (waitNotLoaded)
        {
            if (double.IsNaN(search.LoadUntil)) search.LoadUntil = now + LoadGroundSeconds;
            if (now < search.LoadUntil)
            {
                search.NotBefore = now + PlacementRetrySeconds;
                return false;
            }
        }
        notLooked = "GroundNotLooked: the ground around the spot is not loaded yet (not the same as no room; ask again)";
        search.Restart();
        return true;
    }

    private void AdvanceSummon(Op op, PetRecord p)
    {
        if (op.Phase == 0)
        {
            // still looking for the ground: every check again, the world moved on, and near the owner as they stand now
            if (_world.OnlineOwner(op.OwnerKey) is not { } owner || owner.Session != op.Owner.Session)
            {
                Complete(op, false, "OwnerLeft: the owner left the world", p);
                return;
            }
            op.Owner = owner;
            if (p.Life == PetLife.Downed) SummonAnchor(op, p);
            else Summon(op, p);
            return;
        }
        if (op.Phase == 3)
        {
            TakeForSummon(op, p);
            return;
        }
        if (op.Phase != 1 || op.Body is not { } body) return;
        var poll = _world.Poll(body, op.Since, out var why);
        if (poll == PetBodyPoll.Pending) return;
        if (poll == PetBodyPoll.Ready && !_world.Activate(body, out why)) poll = PetBodyPoll.Failed;
        if (poll == PetBodyPoll.Failed)
        {
            EndStaging(op, p, why ?? "BodyNotReady", PetChangeCause.Request);
            return;
        }
        GoLive(op, p, body);
    }

    // a ready, activated body is the pet's live one, and the request that made it is answered
    private void GoLive(Op op, PetRecord p, PetBody body)
    {
        var r = _world.Read(body);
        var doing = OrderStateOf(p, body);
        var resetOrder = p.Order != PetOrder.Follow || !p.Target.IsNone;
        var events = new List<Func<PetChange, PetChangeEvent>>();
        if (resetOrder) events.Add(c => new PetCommandChangedEvent(c));
        events.Add(c => new PetSummonedEvent(c));
        Mutate(p, op.Internal ? Guid.Empty : op.OperationId, op.Internal ? PetChangeCause.Login : PetChangeCause.Request, s =>
        {
            s.Body = body;
            s.Presence = PetPresence.Live;
            s.Transition = PetTransition.None;
            s.WantsSummoned = true;
            s.Order = PetOrder.Follow;
            s.Target = EntityRef.None;
            s.OrderState = doing;
            s.Level = op.Level;
            if (!double.IsNaN(op.Share)) s.HealthFraction = op.Share;   // a taken creature's, or the pet's own on it
            if (r.HealthMax > 0)
            {
                s.Health = r.Health;
                s.HealthMax = r.HealthMax;
                s.LastHealthMax = r.HealthMax;
            }
            s.LastSafe = r.Position;
        }, events.ToArray());
        op.Phase = 2;
        BodyActivated?.Invoke(p);
        Complete(op, true, null, p);
    }

    /// <summary>A pet's body became live (package 3/4 start its lease and follower).</summary>
    internal event Action<PetRecord>? BodyActivated;

    /// <summary>Why a body of <paramref name="creature"/> cannot move as <paramref name="def"/> says (null: it can). Define
    /// checks it when the creature catalog is readable then; a definition made before that (a mod's OnLoad on a dedicated
    /// server) is checked here, when a body is first made.</summary>
    internal static string? MovementProblem(PetDefinition def, PetCreatureInfo creature) =>
        def.Movement.Mode == PetMovementMode.EngineGuard && !creature.CanFight
            ? $"CreatureUnsupported: movement mode EngineGuard is the game's enemy guard; {creature.Id} is {creature.Kind.ToString().ToLowerInvariant()} (use QueryInput)"
            : null;

    private void SummonAnchor(Op op, PetRecord p)
    {
        var def = PetsRuntime.Definition(p.Definition);
        if (p.Presence == PetPresence.RecoveryAnchor && p.Anchor is { } at && at.DistanceTo(op.Owner.Position) <= AnchorMeters)
        {
            Complete(op, true, null, p);   // idempotent
            return;
        }
        if (def is null)
        {
            Complete(op, false, $"DefinitionUnknown: {p.Definition}", p);
            return;
        }
        if (!Look(op.Search ??= new(), op.Owner.Position, 0, AnchorMeters, def, null, op.Owner.Entity.Id, out var spot, out var notLooked,
                waitNotLoaded: op is not { Internal: true, Payload: "login" })) return;   // next step
        if (spot is null)
        {
            NoPlaceYet(op, p, notLooked ?? "NoSafeGround: no safe ground within 3 m of the owner");
            return;
        }
        var events = new List<Func<PetChange, PetChangeEvent>> { c => new PetRecoveryAnchorChangedEvent(c) };
        if (p.Presence != PetPresence.RecoveryAnchor || !p.WantsSummoned) events.Add(c => new PetSummonedEvent(c));
        Mutate(p, op.Internal ? Guid.Empty : op.OperationId, op.Internal ? PetChangeCause.Login : PetChangeCause.Request, s =>
        {
            s.Anchor = spot;
            s.AnchorWorld = PetsRuntime.WorldId;
            s.Presence = PetPresence.RecoveryAnchor;
            s.WantsSummoned = true;
        }, events.ToArray());
        Complete(op, true, null, p);
    }

    // ---- dismiss and release ----

    private void Dismiss(Op op, PetRecord p)
    {
        if (p.Body is not null && DownedNow(p, out var downed))
        {
            BeginDown(p, downed);
            Complete(op, false, "BodyDowned: the pet went down before it was dismissed", p);
            return;
        }
        if (p.Body is not null)
        {
            ReadInto(p);
            Mutate(p, op.OperationId, PetChangeCause.Request, s => { s.Transition = PetTransition.Dismissing; s.Presence = PetPresence.Retiring; }, c => new PetTransitionChangedEvent(c));
            op.Phase = 1;
            p.RetireTries = 0;
            AdvanceRetire(op, p);
            return;
        }
        if (p.Life == PetLife.Downed)
        {
            if (p.Presence == PetPresence.Absent && !p.WantsSummoned)
            {
                Complete(op, true, null, p);
                return;
            }
            var hid = p.Presence == PetPresence.RecoveryAnchor;
            var events = new List<Func<PetChange, PetChangeEvent>>();
            if (hid) events.Add(c => new PetRecoveryAnchorChangedEvent(c));
            events.Add(c => new PetDismissedEvent(c));
            Mutate(p, op.OperationId, PetChangeCause.Request, s => { s.Presence = PetPresence.Absent; s.WantsSummoned = false; }, events.ToArray());
            Complete(op, true, null, p);
            return;
        }
        if (p.WantsSummoned) Mutate(p, op.OperationId, PetChangeCause.Request, s => s.WantsSummoned = false, c => new PetDismissedEvent(c));
        Complete(op, true, null, p);
    }

    private void Release(Op op, PetRecord p)
    {
        if (p.Body is not null && DownedNow(p, out var downed))
        {
            // the down settles first (with the definition's outcome); the release then finds a downed pet
            BeginDown(p, downed);
            if (p.Life == PetLife.Released)
            {
                Complete(op, true, null, p);
                return;
            }
            if (p.Transition == PetTransition.Downing)
            {
                Complete(op, false, "Busy: the pet is going down; release it once it is down", p);
                return;
            }
        }
        if (p.Body is not null)
        {
            ReadInto(p);
            Mutate(p, op.OperationId, PetChangeCause.Request, s => { s.Transition = PetTransition.Releasing; s.Presence = PetPresence.Retiring; }, c => new PetTransitionChangedEvent(c));
            op.Phase = 1;
            p.RetireTries = 0;
            AdvanceRetire(op, p);
            return;
        }
        ReleaseBodyless(op, p);
    }

    private void ReleaseBodyless(Op op, PetRecord p)
    {
        CancelChannel(p, PetChangeCause.Request);
        Mutate(p, op.OperationId, PetChangeCause.Request, s =>
        {
            s.Life = PetLife.Released;
            s.Presence = PetPresence.Absent;
            s.WantsSummoned = false;
            s.Target = EntityRef.None;
        }, c => new PetReleasedEvent(c));
        Complete(op, true, null, p);
    }

    private void AdvanceRetire(Op op, PetRecord p)
    {
        if (op.Phase != 1 || p.Body is null) return;
        // 19d §4.5: every try of the voluntary destroy reads the wounds again (a try retried while a rider gets off, or after
        // a destroy that did not take, must not hide a down latched meanwhile)
        if (DownBefore(p) is { } down)
        {
            DownDuring(op, p, down);
            return;
        }
        if (!_world.Retire(p.Body, PetChangeCause.Request))
        {
            if (++p.RetireTries >= RetireRetries) KeepBody(op, p, "");
            return;
        }
        var release = op.Kind == Kind.Release;
        Mutate(p, op.OperationId, PetChangeCause.Request, s =>
        {
            s.Body = null;
            s.Transition = PetTransition.None;
            s.Presence = PetPresence.Absent;
            s.WantsSummoned = false;
            s.Target = EntityRef.None;
            s.Snapshot = null;
            DropSession(s);
            if (release) s.Life = PetLife.Released;
        }, c => new PetBodyRetiredEvent(c), release ? c => new PetReleasedEvent(c) : c => new PetDismissedEvent(c));
        Complete(op, true, null, p);
    }

    // a dismiss or release whose body could not be removed: it stays with its protection and its record; the request reports it
    private void KeepBody(Op op, PetRecord p, string why)
    {
        Mutate(p, op.OperationId, PetChangeCause.Request, s => { s.Transition = PetTransition.None; s.Presence = PetPresence.Live; }, c => new PetTransitionChangedEvent(c));
        Complete(op, false, $"RetireFailed: the body could not be removed{why}; it stays protected and the record is kept", p);
    }

    // ---- orders ----

    private void Command(Op op, PetRecord p)
    {
        if (p.Life != PetLife.Ready || p.Body is null)
        {
            Complete(op, false, "NotSummoned: the pet has no body to order", p);
            return;
        }
        if (op.Order == PetOrder.Attack && (p.Snapshot ?? PetsRuntime.Definition(p.Definition)) is { Movement.Mode: not PetMovementMode.Brain } fights &&
            (p.Body.Creature ?? PetCreatures.Resolve(fights.Creature, out _)) is { CanFight: false } walker)
        {
            // wildlife and farm animals have no combat AI: an attack order would hand the body to nothing
            Complete(op, false, $"CannotFight: {walker.Id} is {walker.Kind.ToString().ToLowerInvariant()}, with no combat AI to attack for it", p);
            return;
        }
        if (op.Order == PetOrder.Attack && TargetCheck(p, op.Target) is { } protectedWhy)
        {
            Complete(op, false, protectedWhy, p);
            return;
        }
        var target = op.Order == PetOrder.Attack ? op.Target : EntityRef.None;
        // the order the pet has: a target captured again without a serial while kiln.world had no answer is the one it attacks
        // (EntityRef's same-entity rule, 1.0); the kept ref stays. A kept target without a serial ordered again with one is
        // ordered again: the pet keeps the ref that tells a later entity under the id apart
        if (p.Order == op.Order && (target.IsNone ? p.Target.IsNone
                : p.Target == target || !target.HasSerial && IdentitySources.SameEntity(p.Target, target)))
        {
            Complete(op, true, null, p);
            return;
        }
        if (!_world.Order(p.Body, op.Order, target, out var refused))
        {
            Complete(op, false, refused ?? "ControlRefused", p);
            return;
        }
        p.BackRefused = false;
        Ordered(p, op.OperationId, PetChangeCause.Request, op.Order, target);
        OrderChanged?.Invoke(p);
        Complete(op, true, null, p);
    }

    // the world took the order: the change carries what it is doing, told also as PetOrderStateChangedEvent when that moved
    private void Ordered(PetRecord p, Guid operation, PetChangeCause cause, PetOrder order, EntityRef target)
    {
        var doing = OrderStateOf(p, p.Body!);
        List<Func<PetChange, PetChangeEvent>> events = [c => new PetCommandChangedEvent(c)];
        if (doing != p.OrderState) events.Add(c => new PetOrderStateChangedEvent(c));
        Mutate(p, operation, cause, s => { s.Order = order; s.Target = target; s.OrderState = doing; }, events.ToArray());
    }

    /// <summary>A live pet's order changed (package 3/4 move its lease and follower).</summary>
    internal event Action<PetRecord>? OrderChanged;

    // ---- changes ----

    private void Mutate(PetRecord p, Guid operation, PetChangeCause cause, Action<PetRecord> change, params Func<PetChange, PetChangeEvent>[] events) =>
        Mutate(p, operation, cause, change, p.View(_epoch), events);

    private void Mutate(PetRecord p, Guid operation, PetChangeCause cause, Action<PetRecord> change, bool bump, params Func<PetChange, PetChangeEvent>[] events)
    {
        var before = p.View(_epoch);
        change(p);
        if (bump) p.Bump();
        Changed(p, operation, cause, before, events);
    }

    private void Mutate(PetRecord p, Guid operation, PetChangeCause cause, Action<PetRecord> change, PetSnapshot before, params Func<PetChange, PetChangeEvent>[] events)
    {
        change(p);
        p.Bump();
        Changed(p, operation, cause, before, events);
    }

    private void Changed(PetRecord p, Guid operation, PetChangeCause cause, PetSnapshot before, Func<PetChange, PetChangeEvent>[] events, bool saves = true)
    {
        if (saves && _owners.TryGetValue(p.Owner, out var o)) o.Dirty = true;
        var after = p.View(_epoch);
        foreach (var make in events)
            _events.Add(make(new PetChange { EventId = Guid.NewGuid(), RequestId = operation, ObservedStep = _world.Step, Before = before, After = after, Cause = cause }));
        // the change is made: a fault in telling the owners' views or the Gate of it is never the request's
        try { Changes?.Invoke(p); }
        catch (Exception e)
        {
            if (!_tellFaulted) PetsRuntime.Log(LogLevel.Error, $"Kiln.Pets: telling a change of pet {p.Id} threw (logged once): {e}");
            _tellFaulted = true;
        }
    }

    private bool _tellFaulted;

    /// <summary>Any change of a pet (the owners' view publisher marks its owner dirty).</summary>
    internal event Action<PetRecord>? Changes;

    // ---- the save ----

    /// <summary>A staging (tick thread): dirty characters' documents are written. The final snapshot staging first re-reads
    /// every live body (19d §4.7): a lethal reading or a missing body is written Downed now, so a save in the lethal step
    /// never keeps it Ready; its retirement and events follow at the next step with the revision written here.</summary>
    private void OnStaging(ServiceCharacters.StagingInfo info)
    {
        if (info.Session != _saveSession)
        {
            _saveSession = info.Session;
            _receipts.Clear();
        }
        if (info.Snapshot)
            foreach (var p in _pets.Values)
            {
                if (p.Body is null || p.Transition is PetTransition.Spawning || p.PendingDown is not null) continue;
                if (p.Transition == PetTransition.Downing)
                {
                    // a down whose body is still being retired (a rider getting off, a destroy retried): its record is the
                    // downed one now, never Ready with the health it had (a crash after this save must not bring it back)
                    if (!p.DownCaptured) CaptureDown(p);
                    continue;
                }
                if (p.Presence is not (PetPresence.Live or PetPresence.Retiring)) continue;
                if (TryRead(p.Body) is not { } r) continue;   // written as it was read last
                if (!r.Exists || r.Lethal || r.ProtectionLost)
                {
                    // also a body being dismissed, released or retired at a logout: its next try takes the down
                    CaptureDown(p);
                    p.PendingDown = !r.Exists ? PetChangeCause.BodyLost : r.ProtectionLost ? PetChangeCause.ProtectionLost : PetChangeCause.NativeLethal;
                }
                else if (p.Presence == PetPresence.Live && r.HealthMax > 0 && (r.Health != p.Health || r.HealthMax != p.HealthMax))
                {
                    p.Health = r.Health;
                    p.HealthMax = r.HealthMax;
                    p.LastHealthMax = r.HealthMax;
                    p.HealthFraction = Math.Clamp((double)r.Health / r.HealthMax, 0, 1);
                    p.Bump();
                    if (_owners.TryGetValue(p.Owner, out var dirty)) dirty.Dirty = true;
                }
            }
        foreach (var o in _owners.Values)
        {
            if (!o.Dirty || o.Unread is not null) continue;
            if (o.Pets.Count == 0 && o.Kept.Count == 0) _store.Delete(o.Key);
            else _store.Write(o.Key, PetRecordJson.Write(new PetRecordDoc(o.Key, o.Pets.Select(x => x.Record()).ToList(), o.Kept)));
            o.Dirty = false;
        }
    }

    /// <summary>The final staging writes a down that has not settled yet as it will settle (Downed, no health, the anchor
    /// SettleDown keeps), with its own revision; SettleDown then posts it under that revision.</summary>
    private void CaptureDown(PetRecord p)
    {
        p.Life = PetLife.Downed;
        p.HealthFraction = 0;
        p.Health = 0;
        p.Anchor = p.LastSafe ?? p.Anchor;
        p.AnchorWorld = PetsRuntime.WorldId;
        p.Bump();
        p.DownCaptured = true;
        if (_owners.TryGetValue(p.Owner, out var dirty)) dirty.Dirty = true;
    }

    private void OnStaged(ServiceCharacters.Receipt receipt)
    {
        if (receipt.Service != PetsRuntime.ServiceName) return;
        if (receipt.Session != _saveSession)
        {
            _saveSession = receipt.Session;
            _receipts.Clear();
        }
        if (!_receipts.TryGetValue(receipt.Generation, out var gen)) _receipts[receipt.Generation] = gen = [];
        // a snapshot staging replaces the request staging's receipt of the same generation
        gen[receipt.Character] = (receipt.Sha256, PetRecordJson.Revisions(receipt.Bytes));
    }

    /// <summary>The game committed a generation: exactly the revisions its staged bytes hold become durable, and released
    /// tombstones it holds go (the next staging drops them).</summary>
    private void OnCommitted(ServiceCharacters.CommitInfo info)
    {
        if (info.Session != _saveSession || !_receipts.TryGetValue(info.Generation, out var gen)) return;
        foreach (var (key, (sha, revisions)) in gen)
        {
            if (!_owners.TryGetValue(key, out var o)) continue;
            foreach (var (id, (rev, life)) in revisions)
            {
                if (!_pets.TryGetValue(id, out var p) || p.Owner != key) continue;
                // the revisions after the saved one that only changed OrderState hold nothing a save could
                var holds = rev >= p.StateRevision - p.Unsaved ? p.StateRevision : rev;
                if (holds > p.DurableRevision || p.LastCommit is null)
                {
                    var previous = p.DurableRevision;
                    p.DurableRevision = Math.Max(p.DurableRevision, holds);
                    p.LastCommit = new PetCommit { WorldEpoch = (ulong)info.Session, WorldRevision = info.Generation, WorldUnix = info.WorldUnix, StateRevision = rev, BundleHash = sha };
                    _events.Add(new PetRecordCommittedEvent(id, key, rev, previous, p.LastCommit));
                }
                if (life == PetLife.Released && p.Life == PetLife.Released && p.StateRevision == rev && p.Running is null)
                {
                    if (p.Decor is { } lying) RetireLeft(lying, PetChangeCause.Request, lost: false);   // not gone yet: tried on without its record
                    o.Pets.Remove(p);
                    _pets.Remove(id);
                    o.Dirty = true;
                }
            }
        }
        foreach (var g in _receipts.Keys.Where(g => g <= info.Generation).ToList()) _receipts.Remove(g);
        Flush();
    }
}
