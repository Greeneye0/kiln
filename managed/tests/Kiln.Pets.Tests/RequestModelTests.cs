// SPDX-License-Identifier: MIT
// Pet requests in any order, against a model (review round 4 of petState's Gate requests): two owners with three pets each, every
// kind of request, repeated request ids, logouts, unloads, world ends, downs, saves, costs that settle early, late or never,
// and faults of single bodies or of the whole world, as a seeded run draws them. Whatever came, the rules below hold. After
// that the owners leave and come back, with no fault on: what they wanted out is out again, once. A failure names its rule,
// its seed and the last things that happened, so the same run can be looked at again.
// Not in it: Adopt, attack orders and followers, which have tests of their own.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class RequestModelTests
{
    /// <summary>Costs as Kiln.Items settles them: one debit per request id, its receipt some steps later (or never), the same
    /// id the same answer.</summary>
    private sealed class ModelCosts(Random rng, Action<string> note) : IPetCosts
    {
        internal enum Fate { Pending, Committed, Refused, Uncertain, Lost }

        internal sealed class Debit
        {
            public Fate State;
            public Fate Ends;
            public int In;
            public readonly TaskCompletionSource<CostReceipt> Source = new();
            public PetCostDefinition Cost = null!;
            public Guid Id;
            public int Calls;   // how often it was asked for
        }

        public readonly Dictionary<Guid, Debit> Debits = [];
        public bool Calm;
        public bool QuoteFaulted;

        public Task<string?> Quote(PetOwner owner, PetCostDefinition cost, ItemSelection? selection)
        {
            if (Calm) return Task.FromResult<string?>(null);
            var n = rng.Next(40);
            if (n == 0) return Task.FromResult<string?>("CostUnavailable: no meat");
            if (n != 1) return Task.FromResult<string?>(null);
            QuoteFaulted = true;
            return Task.FromException<string?>(new NullReferenceException("quote, in the test"));
        }

        public Task<CostReceipt> Commit(PetOwner owner, PetCostDefinition cost, ItemSelection? selection, Guid requestId)
        {
            if (Debits.TryGetValue(requestId, out var have))
            {
                have.Calls++;
                return have.Source.Task;
            }
            var n = Calm ? 0 : rng.Next(20);
            var d = new Debit
            {
                Id = requestId, Cost = cost, Calls = 1, In = Calm ? rng.Next(30) : rng.Next(4) == 0 ? CostWait + rng.Next(-3, 4) : rng.Next(6),
                Ends = n switch { < 12 => Fate.Committed, < 15 => Fate.Refused, < 17 => Fate.Uncertain, < 19 => Fate.Pending, _ => Fate.Lost },
            };
            Debits[requestId] = d;
            note($"debit {Short(requestId)} will be {d.Ends} in {d.In}");
            if (d.Ends == Fate.Lost)
            {
                d.State = Fate.Lost;
                throw new NullReferenceException("commit, in the test");
            }
            if (d.In == 0 && d.Ends != Fate.Pending) Settle(d);
            return d.Source.Task;
        }

        public void Step()
        {
            foreach (var d in Debits.Values)
                if (d.State == Fate.Pending && d.Ends != Fate.Pending && --d.In <= 0) Settle(d);
        }

        private void Settle(Debit d)
        {
            d.State = d.Ends;
            d.Source.TrySetResult(new CostReceipt(d.Cost.Item, d.Cost.Count, d.Ends == Fate.Refused ? 0 : d.Cost.Count, d.Ends == Fate.Committed)
                { RequestId = d.Id, Uncertain = d.Ends == Fate.Uncertain });
        }
    }

    /// <summary>The steps a revive waits for its cost (PetRoster.CostSettleSteps): the model settles costs around it.</summary>
    private const int CostWait = 600;

    private sealed class Asked
    {
        public PetRoster.Kind Kind;
        public Guid Id;
        public CharacterKey Owner;
        public PetId Pet;
        public string Definition = "";
        public string Payload = "";
        public PetOrder Order;
        public Guid CancelTarget;
        public ulong Epoch;
        public Task<PetResult> Task = null!;
        public int At;
        public bool Answered;
        public double AnsweredAt;
        public bool Fault;    // a fault was on while it ran
        public int World;     // which of the run's worlds it was asked in (0: one the roster had not stepped into yet)
    }

    private sealed class Run : IDisposable
    {
        private readonly int _seed;
        private readonly Random _rng;
        private readonly RosterTests _t = new();
        private readonly ModelCosts _costs;
        private readonly List<string> _trace = [];
        private readonly List<Asked> _asked = [];
        private readonly List<(CharacterKey Owner, PetId Id)> _granted = [];   // every pet there ever was, also of worlds that ended
        // the pets of this world: those granted here and those its owners' saves brought back
        private List<(CharacterKey Owner, PetId Id)> Here => _t.Roster.AllStates.Select(p => (p.Owner, p.Id)).ToList();
        private readonly Dictionary<Guid, int> _started = [], _ended = [];
        private readonly SortedDictionary<string, string> _broken;
        private readonly Dictionary<string, int> _count;
        private readonly SortedDictionary<string, int> _ends;   // how requests ended, over every run
        private readonly CharacterKey[] _owners;
        private readonly HashSet<PetId> _away = [];             // dismissed, and not asked for since
        private readonly HashSet<PetId> _goingDown = [];        // asked about (PetDowningEvent), not down yet
        private readonly Dictionary<Guid, int> _cut = [];   // revives canceled or cut, and before which step
        private readonly HashSet<PetId> _noPlace = [];          // other pets had every place at some step since its owner joined
        private uint _generation = 1;
        private int _step;
        private ulong _world;     // the world of the roster's last step
        private int _worlds = 1;  // counted: every time without a world has the same epoch, 0
        private bool _calm, _repaired, _saveNext;

        private static readonly string[] Defs = ["mod-a:free", "mod-a:paid", "mod-a:lying"];

        public Run(int seed, SortedDictionary<string, string> broken, Dictionary<string, int> count, SortedDictionary<string, int> ends)
        {
            (_seed, _broken, _count, _ends) = (seed, broken, count, ends);
            _rng = new Random(seed);
            _costs = new ModelCosts(_rng, Note);
            _owners = [_t.A, _t.B];
            foreach (var d in Defs) Define(d);
            PetsRuntime.DrainEventsForTests(out _);
            _t.Roster.Costs = _costs;
            _t.Roster.Post = Event;
            _t.Roster.AskReviving = e =>
            {
                if (_calm) return e;
                var n = _rng.Next(30);
                if (n == 0) e.Cancel();
                if (n == 1) throw new NullReferenceException("reviving, in the test");
                return e;
            };
            _t.Roster.AskDowning = e =>
            {
                if (!_goingDown.Add(e.Pet.Id)) Broken("the mods are asked about a down once", $"{Short(e.Pet.Id.Value)}, {e.Cause}", e.Pet.Id);
                if (_calm) return e;
                var n = _rng.Next(20);
                if (n == 0) e.Outcome = PetDownedOutcome.Release;
                if (n == 1) e.Outcome = PetDownedOutcome.Absent;
                if (n == 2) throw new NullReferenceException("downing, in the test");
                return e;
            };
            foreach (var o in _owners) _t.World.Join(o, Home(o));
        }

        public void Dispose() => _t.Dispose();

        private static WorldPosition Home(CharacterKey o) => new(o.Id.ToByteArray()[0] % 2 == 0 ? 10 : 40, 0, 10);

        private static void Define(string id) => Pets.DefineAs(new PetDefinition
        {
            Id = id, Creature = "game:enemy_wildbeast_wolf", Limits = new PetLimits { LivePerCharacter = 2 },
            Downed = new PetDownedPolicy { Outcome = id == "mod-a:lying" ? PetDownedOutcome.Body : PetDownedOutcome.RecoveryAnchor },
            Revive = new PetRevivePolicy { ChannelSeconds = 0.2, Cost = id == "mod-a:free" ? null : new PetCostDefinition(new ItemId(77), 3) },
        }, "mod-a");

        private void Note(string what) => _trace.Add($"{_step}: {what}");

        /// <summary>One broken rule; with <paramref name="of"/>, only what happened to that pet and to everyone is told.</summary>
        private void Broken(string rule, string what, PetId of = default)
        {
            _count[rule] = _count.GetValueOrDefault(rule) + 1;
            if (_broken.ContainsKey(rule)) return;
            var pets = _granted.Select(p => Short(p.Id.Value)).Where(p => p != Short(of.Value)).ToList();
            var told = of.IsNone ? _trace : _trace.Where(t => !pets.Any(t.Contains));
            _broken[rule] = $"seed {_seed}, step {_step}: {what}\n      " + string.Join("\n      ", told.TakeLast(of.IsNone ? 30 : 45));
        }

        private void Event(KilnEvent e)
        {
            if (e is PetReviveStartedEvent s) _started[s.Change.RequestId] = _started.GetValueOrDefault(s.Change.RequestId) + 1;
            if (e is PetReviveCanceledEvent c) _ended[c.Change.RequestId] = _ended.GetValueOrDefault(c.Change.RequestId) + 1;
            if (e is PetRevivedEvent r) _ended[r.Change.RequestId] = _ended.GetValueOrDefault(r.Change.RequestId) + 1;
            if (e is PetDownedEvent d && !_goingDown.Remove(d.Pet)) Broken("the mods are asked before a pet is down", Describe(d.Pet), d.Pet);
        }

        // ---- what a run does ----

        public void Go(int steps)
        {
            GrantAll();
            for (var i = 0; i < steps; i++)
            {
                if (_saveNext) Save(snapshot: true, commit: true);
                _saveNext = false;
                // now and then two things between two steps, as a mod that asks something as its player joins
                for (var n = i <= 3 ? 0 : _rng.Next(4) == 0 ? 2 : 1; n > 0; n--) Act();
                Step();
            }
            // nothing more is asked; the faults stay on: every request ends all the same
            _calm = _costs.Calm = true;
            for (var i = 0; i < 1600 && _asked.Any(a => !a.Task.IsCompleted); i++) Step();
            foreach (var a in _asked.Where(a => !a.Task.IsCompleted))
                Broken($"a request always ends ({a.Kind})", $"the {a.Kind} {Short(a.Id)} of {Short(a.Pet.Value)}, asked at step {a.At}, has no answer; its pet: {Describe(a.Pet)}", a.Pet);
            // the faults pass: nothing is left over
            Repair();
            for (var i = 0; i < 900; i++) Step();
            AtRest();
            StillFree();
            for (var i = 0; i < 3; i++) ComeBack();
            AtRest();
        }

        private void GrantAll()
        {
            foreach (var o in _owners)
                foreach (var d in Defs) Ask(new Asked { Kind = PetRoster.Kind.Grant, Id = Guid(), Owner = o, Definition = d, Payload = "grant|" + d });
        }

        private Guid Guid()
        {
            Span<byte> b = stackalloc byte[16];
            _rng.NextBytes(b);
            return new Guid(b);
        }

        private void Repair()
        {
            Note("repaired");
            var w = _t.World;
            w.Faulty.Clear();
            foreach (var b in w.Made) (b.Faulty, b.RetireRefuses) = (null, false);
            (w.GroundOn, w.BodiesOn, w.RetireRefuses, w.ReadySteps) = (true, true, false, 1);
            w.OwnerHp.Clear();
            foreach (var d in Defs) if (Pets.Definition(d) is null) Define(d);
            if (w.WorldEpoch == 0) (w.WorldEpoch, _worlds) = (_lastEpoch + 1, _worlds + 1);
            foreach (var o in _owners) if (!w.Online.ContainsKey(o)) w.Join(o, Home(o));
            _repaired = true;
        }

        private ulong _lastEpoch = 1;

        private void NextWorld(bool none)
        {
            var w = _t.World;
            _lastEpoch = Math.Max(_lastEpoch, w.WorldEpoch);
            w.WorldEpoch = none ? 0 : _lastEpoch + 1;
            _worlds++;
            w.Bodies.Clear();   // they go with their world
            w.Decors.Clear();
            Note($"world {w.WorldEpoch}");
        }

        private static readonly string[] Sites = ["create", "poll", "activate", "read", "retire", "order", "health", "hostility", "ground", "decor", "hold"];
        private static readonly string[] BodySites = ["poll", "activate", "read", "retire", "order", "hold"];

        private void Act()
        {
            var w = _t.World;
            var n = _rng.Next(100);
            if (n < 32) Request();
            else if (n < 36 && w.Bodies.Count > 0) Harm(w.Bodies.Values.ElementAt(_rng.Next(w.Bodies.Count)));
            else if (n < 38) { w.ReadySteps = _rng.Next(5) == 0 ? 400 : _rng.Next(0, 8); Note($"bodies ready after {w.ReadySteps}"); }
            else if (n < 40) { w.GroundOn = _rng.Next(4) != 0; Note($"ground {w.GroundOn}"); }
            else if (n < 41) { w.BodiesOn = _rng.Next(5) != 0; Note($"bodies {w.BodiesOn}"); }
            else if (n < 44)
            {
                var o = _owners[_rng.Next(2)];
                if (w.Online.ContainsKey(o)) { if (_rng.Next(3) == 0) Leave(o); }
                else Join(o);
            }
            else if (n < 45) { w.OwnerHp[_owners[_rng.Next(2)]] = _rng.Next(0, 100); Note("an owner is hurt"); }
            else if (n < 47)
            {
                // next to a downed pet's anchor, as a player who wants it revived, or away from it
                var pets = Here;
                var (owner, id) = pets.Count == 0 ? default : pets[_rng.Next(pets.Count)];
                if (w.Online.ContainsKey(owner)) w.Move(owner, _rng.Next(4) != 0 && _t.Roster.Get(id)?.RecoveryAnchor is { } at ? at : Home(owner));
            }
            else if (n < 48) Unload();
            else if (n == 51 && w.Bodies.Count > 0)
            {
                var b = w.Bodies.Values.ElementAt(_rng.Next(w.Bodies.Count));
                b.Riders = _rng.Next(1, 4);
                Note($"body {b.Entity} is ridden ({b.Riders})");
            }
            else if (n < 49) Save(snapshot: _rng.Next(2) == 0, commit: _rng.Next(4) != 0);
            else if (n == 49 && _rng.Next(3) == 0)
            {
                NextWorld(none: w.WorldEpoch != 0 && _rng.Next(2) != 0);
            }
            else if (n == 50 && _rng.Next(3) == 0)
            {
                var by = _rng.Next(2) == 0 ? 400 : 700;   // around RetainSeconds
                w.Now += by;
                Note($"the clock jumps {by} s");
            }
            else if (n is 52 or 53) Fault();
        }

        /// <summary>A login; now and then a mod asks for something at once, before the roster has seen the owner.</summary>
        private void Join(CharacterKey o)
        {
            _t.World.Join(o, Home(o));
            _noPlace.RemoveWhere(id => _t.Roster.Get(id)?.Owner == o);
            Note($"{Short(o.Id)} joins");
            foreach (var (_, id) in Here.Where(p => p.Owner == o))
                if (_rng.Next(6) == 0) Request(o, id);
        }

        private void Leave(CharacterKey o)
        {
            _t.World.Leave(o);
            Note($"{Short(o.Id)} leaves");
        }

        private void Cut(Func<PetRecord, bool> whose)
        {
            foreach (var p in _t.Roster.AllStates.Where(whose))
                if (p.Running is { Kind: PetRoster.Kind.Revive } r) _cut.TryAdd(r.OperationId, _step);
        }

        private void Harm(FakeWorld.FakeBody b)
        {
            var n = _rng.Next(6);
            Note($"body {b.Entity} harmed {n}");
            if (n == 0) b.Health = 0;
            else if (n == 1) b.DownPending = true;
            else if (n == 2) b.ProtectionLost = true;
            else if (n == 3) b.ControlLost = "ControlLost: in the test";
            else if (n == 4) _t.World.Bodies.Remove(b.Entity);
            else b.Health = Math.Max(1, b.Health - 10);
        }

        private void Unload()
        {
            var d = Defs[_rng.Next(Defs.Length)];
            if (Pets.Definition(d) is null) { Define(d); Note($"{d} is defined"); return; }
            Unload(d);
            if (_rng.Next(2) != 0) return;
            Define(d);
            Note($"{d} is defined again at once");
            foreach (var (owner, id) in Here.Where(x => _t.Roster.Get(x.Id)?.Definition == d))
                if (_rng.Next(2) == 0 && _t.World.Online.ContainsKey(owner)) Request(owner, id);
        }

        private void Unload(string d)
        {
            Note($"{d} unloads");
            Cut(p => p.Definition == d);
            PetsRuntime.ResetForTests();   // the model keeps its other definitions
            foreach (var other in Defs) if (other != d && (_repaired || Pets.Definition(other) is null)) Define(other);
            Try("unload", () => _t.Roster.Unload([d]));
        }

        private void Save(bool snapshot, bool commit)
        {
            Note($"save {_generation} ({snapshot})");
            Try("save", () => _t.Store.Stage(_generation, snapshot));
            if (_world == _t.World.WorldEpoch) Saved(snapshot);
            if (commit) Try("commit", () => _t.Store.Commit(_generation));
            _generation++;
        }

        // what the save holds is what the pets are; the final snapshot reads the bodies again and never keeps a dead pet ready
        private void Saved(bool snapshot)
        {
            foreach (var p in _t.Roster.AllStates)
            {
                var kept = _t.Store.Docs.TryGetValue(p.Owner, out var json) ? PetRecordJson.Read(json, p.Owner)?.Pets.FirstOrDefault(x => x.Id == p.Id) : null;
                if (kept is null || (kept.Life, kept.WantsSummoned, kept.StateRevision) != (p.Life, p.WantsSummoned, p.StateRevision))
                    Broken("a save holds every pet as it is", $"{kept?.ToString() ?? "nothing"}; {Describe(p.Id)}", p.Id);
                if (!snapshot || kept is not { Life: PetLife.Ready } || p.Body is not { Tag: FakeWorld.FakeBody b }) continue;
                var readable = !_t.World.Faulty.Contains("read") && b.Faulty?.Contains("read") != true;
                if (readable && (!_t.World.Bodies.ContainsKey(b.Entity) || b.Health <= 0 || b.Dead || b.DownPending || b.ProtectionLost))
                    Broken("a save never keeps a dead pet ready", Describe(p.Id), p.Id);
            }
        }

        private void Fault()
        {
            var w = _t.World;
            if (w.Faulty.Count > 0 || _rng.Next(3) == 0)
            {
                w.Faulty.Clear();
                w.RetireRefuses = false;
                foreach (var b in w.Made) (b.Faulty, b.RetireRefuses) = (null, false);
                Note("faults off");
                return;
            }
            if (_rng.Next(2) == 0 && w.Bodies.Count > 0)
            {
                var b = w.Bodies.Values.ElementAt(_rng.Next(w.Bodies.Count));
                if (_rng.Next(4) == 0) { b.RetireRefuses = true; Note($"body {b.Entity} does not go"); return; }
                var of = BodySites[_rng.Next(BodySites.Length)];
                (b.Faulty ??= []).Add(of);
                Note($"body {b.Entity} faults at {of}");
                return;
            }
            if (_rng.Next(5) == 0) { w.RetireRefuses = true; Note("no body goes"); return; }
            var site = Sites[_rng.Next(Sites.Length)];
            w.Faulty.Add(site);
            Note($"the world faults at {site}");
        }

        private void Request()
        {
            var pets = _rng.Next(20) == 0 ? _granted : Here;   // now and then one that may be another world's
            if (pets.Count == 0)
            {
                if (_world == _t.World.WorldEpoch && _world != 0) GrantAll();
                return;
            }
            if (_rng.Next(12) == 0 && _asked.Count > 0)
            {
                // the same request again
                var first = _asked[_rng.Next(_asked.Count)];
                if (first.Kind != PetRoster.Kind.Grant && _t.World.Online.ContainsKey(first.Owner)) Again(first);
                return;
            }
            var (owner, pet) = pets[_rng.Next(pets.Count)];
            var p = _t.Roster.Get(pet);
            if (p?.Life == PetLife.Released && _rng.Next(4) != 0)
            {
                Ask(new Asked { Kind = PetRoster.Kind.Grant, Id = Guid(), Owner = owner, Definition = Defs[_rng.Next(3)], Payload = "grant" });
                return;
            }
            if (_t.World.Online.ContainsKey(owner)) Request(owner, pet);   // Pets.* answers OwnerOffline before the roster is asked
        }

        private void Request(CharacterKey owner, PetId pet)
        {
            var p = _t.Roster.Get(pet);
            var a = new Asked { Id = Guid(), Owner = owner, Pet = pet };
            var n = _rng.Next(20);
            var lies = p is { Life: PetLife.Downed, Presence: PetPresence.RecoveryAnchor, Transition: PetTransition.None };
            a.Kind = n switch
            {
                < 10 => lies || n == 0 ? PetRoster.Kind.Revive : PetRoster.Kind.Summon,
                < 13 => PetRoster.Kind.Dismiss,
                < 16 => PetRoster.Kind.Command,
                < 18 => PetRoster.Kind.CancelRevive,
                _ => PetRoster.Kind.Release,
            };
            if (a.Kind == PetRoster.Kind.Revive && p?.RecoveryAnchor is { } at && _rng.Next(5) != 0) _t.World.Move(owner, at);
            if (a.Kind == PetRoster.Kind.Command) a.Order = _rng.Next(2) == 0 ? PetOrder.Stay : PetOrder.Follow;
            if (a.Kind == PetRoster.Kind.CancelRevive)
            {
                var revive = _asked.LastOrDefault(x => x.Kind == PetRoster.Kind.Revive && x.Pet == pet);
                if (revive is null) return;
                a.CancelTarget = revive.Id;
                _cut.TryAdd(revive.Id, _step);
            }
            a.Payload = $"{a.Kind}|{pet}|{a.Order}|{a.CancelTarget}";
            Ask(a);
        }

        private PetRoster.Op OpOf(Asked a) => new()
        {
            Kind = a.Kind, OperationId = a.Id, OwnerKey = a.Owner, Who = _t.World.Online.ContainsKey(a.Owner) ? _t.Who(a.Owner) : default, Pet = a.Pet,
            Definition = a.Definition.Length > 0 ? a.Definition : null, Payload = a.Payload, Order = a.Order, CancelTarget = a.CancelTarget,
        };

        private void Ask(Asked a)
        {
            Note($"{a.Kind} {Short(a.Id)} of {Short(a.Pet.Value)}{(a.Kind == PetRoster.Kind.CancelRevive ? $" cancels {Short(a.CancelTarget)}" : "")}");
            Asking(a, _t.Roster.Submit(OpOf(a)));
        }

        private void Asking(Asked a, Task<PetResult> task)
        {
            (a.At, a.Epoch, a.World, a.Task) = (_step, _t.World.WorldEpoch, _world == _t.World.WorldEpoch ? _worlds : 0, task);
            _asked.Add(a);
            _cut.Remove(a.Id);   // an id used again, once its answer was let go, is another revive
        }

        // the first answer for RetainSeconds of the world's clock; asked again after that it is another request of that id
        private void Again(Asked picked)
        {
            var first = _asked.Last(x => x.Id == picked.Id);
            if (first.World != _worlds || _world != _t.World.WorldEpoch) return;   // another world: another request
            Note($"{first.Kind} {Short(first.Id)} again");
            var again = _t.Roster.Submit(OpOf(first));
            if (ReferenceEquals(again, first.Task)) return;
            if (!first.Answered || _t.World.Now - first.AnsweredAt < PetRoster.RetainSeconds)
                Broken("a request id asked again gets its first answer", $"{first.Kind} {Short(first.Id)}", first.Pet);
            Asking(new Asked { Kind = first.Kind, Id = first.Id, Owner = first.Owner, Pet = first.Pet, Order = first.Order, CancelTarget = first.CancelTarget, Payload = first.Payload }, again);
        }

        // ---- the rules ----

        private void Try(string what, Action run)
        {
            try { run(); }
            catch (Exception e) { Broken($"no fault stops everyone's requests ({what}: {e.Message})", e.ToString().Split('\n').Take(6).Aggregate((a, b) => a + "\n      " + b)); }
        }

        private void Step()
        {
            _costs.Step();
            var faulty = _costs.QuoteFaulted || _t.World.Faulty.Count > 0 || _t.World.Made.Any(b => b.Faulty is not null);   // also a lost body's
            if (faulty) foreach (var a in _asked) if (!a.Task.IsCompleted) a.Fault = true;
            _costs.QuoteFaulted = false;
            if (_world != _t.World.WorldEpoch) { _away.Clear(); _goingDown.Clear(); }   // another world's pets
            Cut(p => !_t.World.Online.ContainsKey(p.Owner));   // one that left and is back by now was never seen gone
            var before = OutNow();
            Try("step", _t.Roster.Step);
            _world = _t.World.WorldEpoch;
            var now = _t.World.Now;
            _t.World.Step++;
            _t.World.Now += 1 / 60.0;
            _step++;
            var answered = _asked.Where(a => !a.Answered && a.Task.IsCompleted).ToList();
            // out before the step, after it, or within it
            var places = before.Union(OutNow()).Union(answered.Where(a => a.Task.Result.Ok).Select(a => a.Pet)).ToHashSet();
            int Others(CharacterKey owner, PetId than) => places.Count(id => id != than && _t.Roster.Get(id)?.Owner == owner);
            foreach (var p in _t.Roster.AllStates)
                if (p.Body is null && Others(p.Owner, p.Id) >= 2) _noPlace.Add(p.Id);
            foreach (var a in answered)
            {
                (a.Answered, a.AnsweredAt) = (true, now);
                Note($"  {a.Kind} {Short(a.Id)} of {Short(a.Pet.Value)} -> {(a.Task.Result.Ok ? "Ok" : a.Task.Result.Reason)}{(a.Task.Result.Costs.Count > 0 ? $" [{a.Task.Result.Costs[0].State}]" : "")}");
                Check(a, a.Task.Result);
                if (a.Task.Result.Refusal == PetRefusal.Capacity && Others(a.Owner, a.Pet) < 2)
                    Broken("Capacity only where the places are taken", a.Task.Result.Reason!, a.Pet);
            }
            foreach (var o in _owners)
            {
                var live = _t.Roster.AllStates.Count(p => p.Owner == o && p.Body is not null);
                if (live > 2) Broken("a character never has more live pets than the definition allows", $"{live} of {Short(o.Id)}");
            }
            foreach (var p in _t.Roster.AllStates)
            {
                if (_away.Contains(p.Id) && (p.WantsSummoned || p.Body is not null || p.Presence == PetPresence.RecoveryAnchor))
                    Broken("a dismissed pet stays away until it is asked for", Describe(p.Id), p.Id);
                if (_goingDown.Contains(p.Id) && p.Transition != PetTransition.Downing) Broken("a pet that goes down is down", Describe(p.Id), p.Id);
            }
            if (!_repaired) return;
            foreach (var pet in _t.World.Bodies.Values.Where(b => b.Active).GroupBy(b => b.Request.Pet).Where(g => g.Count() > 1))
                Broken("a pet is there once", $"{pet.Count()} bodies of {Short(pet.Key.Value)}", pet.Key);
        }

        // the pets that take one of their owner's places: with a body, or about to get one
        private List<PetId> OutNow() => _t.Roster.AllStates.Where(p => p.Body is not null || p.Transition == PetTransition.Spawning ||
            (p.Running is { Kind: PetRoster.Kind.Revive, Phase: >= 3 } r && !(_cut.TryGetValue(r.OperationId, out var at) && at < _step))).Select(p => p.Id).ToList();

        private void Check(Asked a, PetResult r)
        {
            var end = $"{a.Kind} {r.Refusal}{(r.Costs.Count > 0 ? $" {r.Costs[0].State}" : "")}";
            _ends[end] = _ends.GetValueOrDefault(end) + 1;
            if (r.Ok != (r.Refusal == PetRefusal.None) || (!r.Ok && string.IsNullOrEmpty(r.Reason))) Broken("an answer says why", $"{a.Kind}: {r.Reason}");
            if (!r.Ok && r.Refusal == PetRefusal.Failed && !a.Fault) Broken("Failed only where something faulted", $"{a.Kind}: {r.Reason}", a.Pet);
            if (r.Ok && a.Kind == PetRoster.Kind.Grant) _granted.Add((a.Owner, r.Pet!.Id));
            if (a.Kind == PetRoster.Kind.Revive) CheckCosts(a, r);
            if (r.Ok && a.Kind == PetRoster.Kind.Release) _saveNext = _rng.Next(2) == 0;   // the save that drops its record
            if (r.Ok && a.Kind == PetRoster.Kind.Dismiss) _away.Add(a.Pet);
            if (r.Ok && a.Kind is PetRoster.Kind.Summon or PetRoster.Kind.Revive) _away.Remove(a.Pet);
            if (r.Ok && a.Kind == PetRoster.Kind.CancelRevive && _asked.Last(x => x.Id == a.CancelTarget).Task is not { IsCompleted: true, Result.Ok: false })
                Broken("an Ok is what happened (CancelRevive)", $"the revive {Short(a.CancelTarget)} was not ended", a.Pet);
            if (!r.Ok || r.Pet is not { } p) return;
            var said = $"{a.Kind} Ok, and the pet is {p.Life}/{p.Presence}/{p.Transition}, body {p.Body}";
            switch (a.Kind)
            {
                case PetRoster.Kind.Summon when (p.Life, p.Presence) is not ((PetLife.Ready, PetPresence.Live) or (PetLife.Downed, PetPresence.RecoveryAnchor)):
                case PetRoster.Kind.Dismiss when p.Presence != PetPresence.Absent || !p.Body.IsNone:
                case PetRoster.Kind.Release when p.Life != PetLife.Released || !p.Body.IsNone:
                case PetRoster.Kind.Command when p.RequestedOrder != a.Order || p.Presence != PetPresence.Live:
                case PetRoster.Kind.Revive when (p.Life, p.Presence) != (PetLife.Ready, PetPresence.Live):
                    Broken($"an Ok is what happened ({a.Kind})", said, a.Pet);
                    break;
            }
        }

        private void CheckCosts(Asked a, PetResult r)
        {
            var id = GamePetCosts.RequestFor(a.Id, a.Epoch);
            var fate = _costs.Debits.TryGetValue(id, out var d) ? d.State : ModelCosts.Fate.Refused;
            var told = r.Costs.Count == 0 ? CostState.Refused : r.Costs[0].State;
            var want = fate switch
            {
                ModelCosts.Fate.Committed => CostState.Committed,
                ModelCosts.Fate.Refused => CostState.Refused,
                _ => CostState.Uncertain,   // not known yet, or never
            };
            var what = $"revive {Short(a.Id)}: {(r.Ok ? "Ok" : r.Reason)}; told {told}, the debit is {(d is null ? "not asked" : fate.ToString())}";
            if (r.Costs.Count > 1) Broken("one revive is one cost", what);
            // a request id used again after its answer was let go ends before its debit, whose receipt is the first one's: told then
            if (told != want && _asked.Count(x => x.Id == a.Id) == 1) Broken("the answer says what was taken", what, a.Pet);
            if (r.Costs.Count > 0 && r.Costs[0].RequestId != id) Broken("a receipt names its debit", what);
            if (told != CostState.Refused && (r.Reason ?? "").Contains("nothing was taken", StringComparison.Ordinal)) Broken("the reason and the receipt agree", what);
            var free = _t.Roster.Get(a.Pet)?.Definition == "mod-a:free";
            if (r.Ok && !free && told != CostState.Committed) Broken("a revived pet was paid for", what);
        }

        private void AtRest()
        {
            var w = _t.World;
            foreach (var p in _t.Roster.AllStates)
                if (p.Running is not null || p.Transition != PetTransition.None || p.PendingLeave is not null || p.PendingDown is not null)
                    Broken("a pet is free once nothing is asked of it", Describe(p.Id), p.Id);
            var held = _t.Roster.AllStates.SelectMany(p => new[] { p.Body, p.Decor }).OfType<PetBody>().Select(b => b.Entity.Id.Value).ToHashSet();
            foreach (var b in w.Bodies.Values.Where(b => !held.Contains(b.Entity)))
                Broken("no body is left behind", $"body {b.Entity} of {Short(b.Request.Pet.Value)}, active {b.Active}, decorative {w.Decors.Contains(b.Entity)}", b.Request.Pet);
            foreach (var id in held.Where(id => !w.Bodies.ContainsKey(id))) Broken("no pet holds a body that is gone", $"body {id}");
            foreach (var p in _t.Roster.AllStates.Where(p => p.Life == PetLife.Ready && p.Presence is PetPresence.Retiring or PetPresence.RecoveryAnchor))
                Broken("a ready pet is out or away", Describe(p.Id), p.Id);
            foreach (var a in _asked.Where(a => a.Kind == PetRoster.Kind.Revive))
            {
                var (started, ended) = (_started.GetValueOrDefault(a.Id), _ended.GetValueOrDefault(a.Id));
                // a world's end posts no event of its pets: they are of no world then
                if (ended > started || (ended < started && a.Task.IsCompleted && a.Task.Result.Refusal != PetRefusal.WorldEnded && _asked.Count(x => x.Id == a.Id) == 1))
                    Broken("a channel that started ends once", $"revive {Short(a.Id)}: {started} started, {ended} ended ({a.Task.Result.Reason})", a.Pet);
            }
            var revives = _asked.Where(a => a.Kind == PetRoster.Kind.Revive).GroupBy(a => GamePetCosts.RequestFor(a.Id, a.Epoch)).ToDictionary(g => g.Key, g => g.Count());
            foreach (var d in _costs.Debits.Values.Where(d => d.Calls > revives.GetValueOrDefault(d.Id)))
                Broken("one debit per revive", $"debit {Short(d.Id)} was asked for {d.Calls} times by {revives.GetValueOrDefault(d.Id)} revives");
        }

        // every pet can be put away and brought out again (all put away first: no more than the limit are out at once)
        private void StillFree()
        {
            var kinds = new[] { PetRoster.Kind.Summon, PetRoster.Kind.Dismiss };
            foreach (var (owner, id, all) in Here.Select(p => (p.Owner, p.Id, true)).Concat(Here.Select(p => (p.Owner, p.Id, false))).ToList())
            {
                if (_t.Roster.Get(id) is not { Life: not PetLife.Released }) continue;
                foreach (var kind in all ? kinds[1..] : kinds)
                {
                    var a = new Asked { Kind = kind, Id = Guid(), Owner = owner, Pet = id, Payload = "free" };
                    Ask(a);
                    for (var i = 0; i < 30 && !a.Task.IsCompleted; i++) Step();
                    if (!a.Task.IsCompleted) Broken($"a pet takes requests afterwards ({kind})", $"no answer; {Describe(id)}", id);
                    else if (!a.Task.Result.Ok) Broken($"a pet takes requests afterwards ({kind})", a.Task.Result.Reason ?? "", id);
                }
            }
        }

        /// <summary>The owners leave and come back, once or more: bodies still going (a rider, a game that does not let go yet),
        /// pets going down, a revive whose debit is under way, their mod reloading, a world that ends. What they wanted out when
        /// they left is out again, unless it was put away since. No fault is on then, so nothing excuses a pet that stays away.</summary>
        private void ComeBack()
        {
            var w = _t.World;
            foreach (var (owner, id) in Here)
                if (_rng.Next(4) != 0 && _t.Roster.Get(id) is { Life: not PetLife.Released }) Finish(PetRoster.Kind.Summon, owner, id);
            foreach (var b in w.Bodies.Values.Where(b => b.Active))
            {
                if (_rng.Next(3) == 0) { b.Health = 0; Note($"body {b.Entity} dies"); }
                b.Riders = _rng.Next(5);
            }
            var lying = Here.Where(p => _t.Roster.Get(p.Id) is { Life: PetLife.Downed, RecoveryAnchor: not null }).ToList();
            if (lying.Count > 0)
            {
                var (owner, id) = lying[_rng.Next(lying.Count)];
                w.Move(owner, _t.Roster.Get(id)!.RecoveryAnchor!.Value);
                Ask(new Asked { Kind = PetRoster.Kind.Revive, Id = Guid(), Owner = owner, Pet = id, Payload = "back" });
            }
            for (var i = _rng.Next(50); i > 0; i--) Step();
            w.RetireRefuses = _rng.Next(2) == 0;
            if (_rng.Next(4) == 0)
            {
                var d = Defs[_rng.Next(Defs.Length)];
                Unload(d);
                Define(d);
            }
            for (var n = _rng.Next(1, 4); n > 0; n--)
            {
                foreach (var o in _owners) Leave(o);
                for (var i = _rng.Next(1, 6); i > 0; i--) Step();
                if (_rng.Next(4) == 0)
                {
                    Save(snapshot: true, commit: true);
                    NextWorld(none: false);
                }
                foreach (var o in _owners) Join(o);
                for (var i = _rng.Next(1, 6); i > 0; i--) Step();
            }
            w.RetireRefuses = false;
            for (var i = 0; i < 200; i++) Step();
            foreach (var p in _t.Roster.AllStates.Where(p => p.WantsSummoned && p.Life != PetLife.Released))
            {
                // one whose place another summon took by then stays away (Capacity)
                if ((p.Life, p.Presence) == (PetLife.Ready, PetPresence.Absent) && _noPlace.Contains(p.Id)) continue;
                if ((p.Life, p.Presence) is not ((PetLife.Ready, PetPresence.Live) or (PetLife.Downed, PetPresence.RecoveryAnchor)))
                    Broken("what its owner wanted out is out again after a login", Describe(p.Id), p.Id);
                var back = $"back {p.Life}";
                _ends[back] = _ends.GetValueOrDefault(back) + 1;
            }
            if (_t.Roster.AllStates.FirstOrDefault(p => p.Decor is not null) is { Decor.Tag: FakeWorld.FakeBody body } released && _rng.Next(2) == 0)
            {
                // released, and its record dropped by a save, before its lying body goes
                if (_rng.Next(2) == 0) body.RetireRefuses = true;
                else body.Faulty = ["retire"];
                Finish(PetRoster.Kind.Release, released.Owner, released.Id);
                Save(snapshot: true, commit: true);
                Step();
                (body.RetireRefuses, body.Faulty) = (false, null);
                Step();
            }
            foreach (var (owner, id) in Here)
                if (_t.Roster.Get(id) is { Life: not PetLife.Released }) Finish(PetRoster.Kind.Dismiss, owner, id);
        }

        private void Finish(PetRoster.Kind kind, CharacterKey owner, PetId pet)
        {
            var a = new Asked { Kind = kind, Id = Guid(), Owner = owner, Pet = pet, Payload = "back" };
            Ask(a);
            for (var i = 0; i < 30 && !a.Task.IsCompleted; i++) Step();
            if (!a.Task.IsCompleted) Broken($"a pet takes requests afterwards ({kind})", $"no answer; {Describe(pet)}", pet);
        }

        private string Describe(PetId id) => _t.Roster.State(id) is not { } p ? "no record" :
            $"pet {Short(id.Value)} {p.Life}/{p.Presence}/{p.Transition}, running {p.Running?.Kind.ToString() ?? "nothing"} (phase {p.Running?.Phase}), " +
            $"leaving {p.PendingLeave?.ToString() ?? "no"}, down {p.PendingDown?.ToString() ?? "no"}, body {p.Body}";
    }

    private static string Short(Guid id) => id.ToString("N")[..6];

    [Fact]
    public void Whatever_comes_every_request_ends_once_with_the_truth_and_nothing_is_left_behind()
    {
        // a longer hunt: KILN_PETS_MODEL_RUNS=<n> KILN_PETS_MODEL_SEED=<first>
        var runs = int.TryParse(Environment.GetEnvironmentVariable("KILN_PETS_MODEL_RUNS"), out var n) ? n : 250;
        var first = int.TryParse(Environment.GetEnvironmentVariable("KILN_PETS_MODEL_SEED"), out var s) ? s : 1;
        var broken = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var count = new Dictionary<string, int>();
        var ends = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (var seed = first; seed < first + runs; seed++)
        {
            using var run = new Run(seed, broken, count, ends);
            run.Go(400);
        }
        Assert.True(broken.Count == 0, $"{broken.Count} rules broken in {runs} runs:\n" +
            string.Join("\n", broken.Select(b => $"  {b.Key} ({count[b.Key]}x)\n    {b.Value}")));
        // the runs come to every end that matters, or the rules above say little
        string[] wanted =
        [
            "Summon None", "Summon Failed", "Summon DefinitionUnloaded", "Summon OwnerLeft", "Dismiss None", "Dismiss RetireFailed", "Dismiss BodyDowned", "Release None",
            "Command None", "Revive None", "Revive None Committed", "Revive CostUnavailable", "Revive UncertainCommit Uncertain", "Revive CanceledNoCost",
            "Revive CanceledCostCommitted Committed", "Revive ReviveFailedCostCommitted Committed", "Revive WorldEnded", "Revive WorldEnded Committed",
            "Revive WorldEnded Uncertain", "Revive Capacity", "CancelRevive None", "Summon Busy", "Dismiss Busy", "back Ready", "back Downed",
        ];
        Assert.True(wanted.All(ends.ContainsKey), "never reached: " + string.Join(", ", wanted.Where(w => !ends.ContainsKey(w))));
    }
}
