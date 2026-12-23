// SPDX-License-Identifier: MIT
// Every ordering of a small camera-lease world: the real ServerBinding and ClientBinding on the Rig's link and clock, with
// the native lease rules on both ends as a small model, explored from one bound pair until no new state is left. A state is
// both bindings' private fields, the messages on their way and the model. Time has no bound of its own: states are told
// apart by ages, not by the clock, so only the budgets in Bound limit a run.
//
// What the link does follows the channel the game gives Kiln (reliable messages in unreliable packets, resent after
// 500 ms, with no sequence number and no duplicate check on receipt): a message arrives in order within its step for free;
// each loss, delay past later ones or second copy costs one of Bound.Faults.
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using Kiln.CameraTransport;

namespace Kiln.CameraTests.Transport;

internal sealed class ProtocolExplorer
{
    /// <summary>What a run may do, each a budget for the whole run.</summary>
    internal sealed record Bound
    {
        /// <summary>Messages lost, held back (delivered at any later time) or delivered twice (the copy at any later time).</summary>
        public int Faults { get; init; }
        /// <summary>Requests the server's two mods make (Apply, Update, End, and a reload: End under a new owner next).</summary>
        public int Ops { get; init; }
        /// <summary>Frames the client's camera refuses.</summary>
        public int Refusals { get; init; }
        /// <summary>Leases the client ends by itself (target lost, a client mod's own camera, a client mod unloading).</summary>
        public int ClientEnds { get; init; }
        /// <summary>Times the client stops stepping, up to <see cref="SuspendSteps"/> steps each.</summary>
        public int Suspends { get; init; }
        /// <summary>Times the server stops stepping, up to <see cref="SuspendSteps"/> steps each: what reaches it waits.</summary>
        public int Stalls { get; init; }
        /// <summary>Client world changes on the same connection.</summary>
        public int Worlds { get; init; }
        /// <summary>Disconnects followed by a rejoin.</summary>
        public int Rejoins { get; init; }
        /// <summary>Further Applies by the second mod once the requests are used up: one that retries whatever it is told.</summary>
        public int Retries { get; init; }
        /// <summary>Outages: everything sent in one direction or both is lost, for any time, or everything sent in one is
        /// held back, for up to <see cref="OutageSteps"/> steps.</summary>
        public int Outages { get; init; }
        public int OutageSteps { get; init; } = 8;
        public bool Updates { get; init; } = true;
        public bool Reloads { get; init; }
        public int StepMs { get; init; } = 500;
        public int SuspendSteps { get; init; } = 8;
        /// <summary>The leases' Duration; 0: longer than any run.</summary>
        public uint DurationMs { get; init; }
        /// <summary>Checks the explorer's two shortcuts as well. Key: a state that counts as seen must lead to the very states
        /// the first one led to. Prune: the messages a run dropped go along with it, and in every later state delivering one
        /// must still change nothing.</summary>
        public bool CheckItself { get; init; }
        /// <summary>One thread, shortest path first, stopping at the first broken rule.</summary>
        public bool Shortest { get; init; }
        /// <summary>Changes a message the server sends, or takes it away (null), without telling the rules: a defect planted to
        /// see that they notice.</summary>
        public Func<CameraMessage, byte[], byte[]?>? Planted { get; init; }
        /// <summary>Looks for this rule alone (null: all of them).</summary>
        public string? Only { get; init; }
        public int Threads { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        public long MaxStates { get; init; } = 20_000_000;
        /// <summary>Stops a run that takes longer; its outcome then says so.</summary>
        public int MaxSeconds { get; init; } = 120;
    }

    internal sealed record Broken(string Rule, string Detail, IReadOnlyList<string> Path)
    {
        public override string ToString() => $"{Rule}: {Detail}\n  " + string.Join("\n  ", Path);
    }

    internal sealed record Outcome(long States, long Transitions, bool Complete, long LongestOverrunMs, long LongestSettleMs,
        IReadOnlyList<Broken> Broken)
    {
        public override string ToString() =>
            $"{States:N0} states, {Transitions:N0} transitions, {(Complete ? "complete" : "NOT complete")}, longest overrun {LongestOverrunMs} ms, " +
            $"longest settle {LongestSettleMs} ms, {Broken.Count} broken rules" + string.Concat(Broken.Select(b => "\n" + b));
    }

    internal static Outcome Run(Bound bound) => new ProtocolExplorer(bound).Explore();

    // ================================================================ the state

    private enum Act : byte
    {
        Time, Down, LoseDown, HoldDown, TwiceDown, LateDown, Up, LoseUp, HoldUp, TwiceUp, LateUp, ServerTick, ClientTick, Frame, NoFrame,
        Report, ClientEnd, Apply, ApplyLow, Update, End, Reload, Suspend, Resume, WorldEnds, LinkEnds, ServerNotices, Join,
        DownLost, UpLost, BothLost, DownHeld, UpHeld, LinkBack, Stall, StallEnds,
    }

    private sealed class Msg
    {
        public required CameraMessage Id;
        public required byte[] Body;
        public WireBinding Binding;
        public ulong Serial, Lease, Revision, Owner, Sequence, Nonce;
        public bool Ok, Low;              // Low: an Apply below every other lease
        public ushort Reason;
        public uint Remaining;            // the lease's time left, as the client told it
        // when it was sent: the leases the server stood behind, and the newest lease it had handed out
        public ulong LiveA, LiveB, Issued;
        public override string ToString() => Id switch
        {
            CameraMessage.Hello => $"Hello(world {Nonce})",
            CameraMessage.Welcome => $"Welcome(token {Binding.Token:x})",
            CameraMessage.Heartbeat => $"Heartbeat({Sequence}, lease {Lease}, through {Serial})",
            CameraMessage.Status => $"Status(lease {Lease})",
            CameraMessage.Ack => $"Ack({Serial}, lease {Lease}, {(Ok ? "ok" : "refused " + Reason)})",
            _ => $"{Id}({Serial}, lease {Lease})",
        };
    }

    private readonly record struct Note(bool Done, ulong Serial, ulong Lease, bool Ok, ushort Reason);  // a native answer, or a lease that ended

    // One point of a run. The arrays are never written to, so a copy is shallow.
    private sealed class State
    {
        public State? Parent;
        public bool Again;                // seen before, expanded only to compare (Bound.CheckItself)
        public Act Act;
        public int Arg;

        public object?[] S = [], C = [];  // the bindings' fields
        public int ServerAt, ClientAt;    // which connection, which client world
        public long Now;
        public ulong Tokens;
        public Msg[] Down = [], Up = [], LateDown = [], LateUp = [];

        public int Faults, Ops, Refusals, ClientEnds, Suspends, Stalls, Worlds, Rejoins, Outages, Retries;
        public bool Ticked, Suspended, Stalled, Received, Due, Gone, LinkDead, ServerClosed;
        public int SuspendLeft, StallLeft, OutLeft, Burst;
        public byte DownOut, UpOut;       // an outage: 1 lost, 2 held back

        // native kiln.camera on the server: the lease it holds for the player, the one replacing it
        public ulong Held, HeldOwner, HeldRevision, Wanted, WantedOwner, Issued, Tokens1 = 1, Tokens2 = 2;
        public bool HeldEnding, Updating;
        public int Open;                  // requests without an answer
        public Msg[] DroppedDown = [], DroppedUp = [];  // with Bound.CheckItself
        public ulong[] Ends = [];         // ends reported before this step's answers

        // the client's camera: what it really shows, the Apply waiting for its frame, other work
        public ulong Aim, AimOwner, AimSerial, Next, NextOwner, NextSerial, UpdateSerial, EndSerial, EndLease;
        public int AimPriority, NextPriority;
        public long AimSince, WorkSince;
        public uint AimDuration;
        public bool UpdateMuted;
        public Note[] Notes = [];

        // what the rules look at
        // the last heartbeat that spoke for it (for a new lease: the last one at all), by arrival
        public long AimHeard, NextHeard, LinkHeard;
        public long[] Withdrawn = [-1];     // lease -> when the server let go of it (-1: not yet)
        public ulong Started, Shown, Dead, ClientEnded;

        public State Copy() => (State)MemberwiseClone();
    }

    private readonly Bound _b;
    private readonly CameraWireRequest _aim;
    private readonly Shard[] _seen = [.. Enumerable.Range(0, 256).Select(_ => new Shard())];
    private readonly ConcurrentBag<State> _shared = [];
    private readonly ConcurrentDictionary<UInt128, (UInt128 Next, State First)> _leadsTo = [];  // with Bound.CheckItself
    private readonly List<Broken> _broken = [];
    private long _states, _transitions, _open, _overrun, _settle;
    private readonly long _until;
    private volatile bool _stop;
    private int _idle;

    private sealed class Shard
    {
        public readonly HashSet<UInt128> States = [], Settled = [];
    }

    private ProtocolExplorer(Bound bound)
    {
        _b = bound;
        _until = Environment.TickCount64 + bound.MaxSeconds * 1000L;
        _aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo, DurationMs = bound.DurationMs == 0 ? CameraWireAbi.MaxDurationMs : bound.DurationMs };
    }

    private Outcome Explore()
    {
        var first = new Worker(this);
        var start = first.Begin();
        IsNew(start, first.Key(start));
        _open = 1;
        if (_b.Shortest) Drain(first, new Queue<State>([start]));
        else
        {
            _shared.Add(start);
            Exception? failed = null;
            var threads = Enumerable.Range(0, _b.Threads).Select(i => new Thread(() =>
            {
                try { Work(i == 0 ? first : new Worker(this)); }
                catch (Exception e) { failed = e; _stop = true; }
            }, 16 << 20)).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            if (failed is not null) throw new InvalidOperationException("the explorer itself failed", failed);
        }
        return new Outcome(_states, _transitions, !_stop, _overrun, _settle, _broken);
    }

    private void Drain(Worker w, Queue<State> queue)
    {
        while (!_stop && queue.TryDequeue(out var s))
            foreach (var next in w.Expand(s)) queue.Enqueue(next);
    }

    private void Work(Worker w)
    {
        var local = new Stack<State>();
        while (!_stop)
        {
            if (!local.TryPop(out var s) && !_shared.TryTake(out s))
            {
                if (Interlocked.Read(ref _open) == 0) return;
                Interlocked.Increment(ref _idle);
                Thread.Sleep(1);
                Interlocked.Decrement(ref _idle);
                continue;
            }
            var next = w.Expand(s);
            Interlocked.Add(ref _open, next.Count - 1);
            foreach (var n in next)
                if (Volatile.Read(ref _idle) > 0 && _shared.IsEmpty) _shared.Add(n);
                else local.Push(n);
        }
    }

    private bool IsNew(State s, UInt128 key)
    {
        var shard = _seen[(int)((ulong)key & 255)];
        lock (shard)
            if (!shard.States.Add(key)) return false;
        var states = Interlocked.Increment(ref _states);
        if (states >= _b.MaxStates || Environment.TickCount64 > _until || (states % 4096 == 0 && GC.GetTotalMemory(false) > 2L << 30)) _stop = true;
        return true;
    }

    private bool IsNewToSettle(UInt128 key)
    {
        var shard = _seen[(int)((ulong)key & 255)];
        lock (shard) return shard.Settled.Add(key);
    }

    private void Break(State s, string rule, string detail)
    {
        if (_b.Only is { } only && only != rule) return;
        lock (_broken)
        {
            // one example for each rule
            if (_broken.Any(b => b.Rule == rule)) return;
            _broken.Add(new Broken(rule, $"{detail} (at {s.Now - 1000} ms)", Trail(s)));
            if (_b.Shortest) _stop = true;
        }
    }

    private static List<string> Trail(State s)
    {
        List<string> path = [];
        for (State? p = s; p is { Parent: not null }; p = p.Parent) path.Add(Describe(p));
        path.Reverse();
        return path;
    }

    private static string Describe(State p)
    {
        var at = p.Parent!;
        object what = p.Act switch
        {
            Act.Down or Act.LoseDown or Act.HoldDown or Act.TwiceDown => at.Down[0],
            Act.Up or Act.LoseUp or Act.HoldUp or Act.TwiceUp => at.Up[0],
            Act.LateDown => at.LateDown[p.Arg],
            Act.LateUp => at.LateUp[p.Arg],
            Act.Apply or Act.ApplyLow => $"mod {p.Arg}, lease {p.Issued}",
            Act.Update or Act.End or Act.Reload => $"mod {p.Arg}",
            Act.Frame => at.Next != 0 ? $"lease {at.Next}" : "work",
            _ => "",
        };
        return $"{at.Now - 1000,6} ms  {p.Act} {what}".TrimEnd() + $"   [server {p.Held}{(p.Wanted != 0 ? "<-" + p.Wanted : "")}, client {p.Aim}]";
    }

    // ================================================================ a binding's private fields

    // Reads and writes all of them, by generated code: a state is restored once per transition.
    private sealed class Fields
    {
        private static readonly ConcurrentDictionary<Type, Fields> Known = new();
        private static readonly ConcurrentDictionary<Type, Func<object, object>?> Cloners = new();
        private static readonly Func<object, object> Shallow =
            typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Func<object, object>>();
        public readonly Func<object, object?[]> Get;
        public readonly Action<object, object?[]> Set;
        private readonly Dictionary<string, int> _at = [];

        public static Fields Of(Type t) => Known.GetOrAdd(t, static t => new Fields(t));

        /// <summary>A field's place, or -1 for one an older version does not have.</summary>
        public int this[string name] => _at.TryGetValue(name, out var i) ? i : -1;

        public IEnumerable<string> Names => _at.Keys;

        private Fields(Type t)
        {
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(f => f.Name != "_o").ToArray();
            for (var i = 0; i < fields.Length; i++) _at[fields[i].Name] = i;
            var get = new DynamicMethod("get", typeof(object[]), [typeof(object)], t, true);
            var il = get.GetILGenerator();
            il.Emit(OpCodes.Ldc_I4, fields.Length);
            il.Emit(OpCodes.Newarr, typeof(object));
            for (var i = 0; i < fields.Length; i++)
            {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, t);
                il.Emit(OpCodes.Ldfld, fields[i]);
                if (fields[i].FieldType.IsValueType) il.Emit(OpCodes.Box, fields[i].FieldType);
                il.Emit(OpCodes.Stelem_Ref);
            }
            il.Emit(OpCodes.Ret);
            Get = get.CreateDelegate<Func<object, object?[]>>();
            var set = new DynamicMethod("set", null, [typeof(object), typeof(object[])], t, true);
            il = set.GetILGenerator();
            for (var i = 0; i < fields.Length; i++)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, t);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Unbox_Any, fields[i].FieldType);
                il.Emit(OpCodes.Stfld, fields[i]);
            }
            il.Emit(OpCodes.Ret);
            Set = set.CreateDelegate<Action<object, object?[]>>();
        }

        public static object?[] Copy(object?[] values)
        {
            var copy = new object?[values.Length];
            for (var i = 0; i < values.Length; i++) copy[i] = Copy(values[i]);
            return copy;
        }

        private static object? Copy(object? v)
        {
            if (v is null or ValueType or string or byte[] or Delegate or CameraWireRequest) return v;
            var clone = Cloners.GetOrAdd(v.GetType(), static t => Cloner(t));
            return clone is null ? v : clone(v);
        }

        private static Func<object, object>? Cloner(Type t)
        {
            if (t.IsGenericType)
            {
                var g = t.GetGenericTypeDefinition();
                var name = g == typeof(List<>) ? nameof(List) : g == typeof(Queue<>) ? nameof(Queue) : g == typeof(HashSet<>) ? nameof(Hashes) :
                    g == typeof(Dictionary<,>) ? nameof(Map) : null;
                if (name is not null)
                    return typeof(Fields).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(t.GetGenericArguments())
                        .CreateDelegate<Func<object, object>>();
            }
            if (t.Namespace?.StartsWith("System", StringComparison.Ordinal) == true) throw new NotSupportedException($"the explorer cannot copy a {t}");
            return v =>
            {
                var copy = Shallow(v);
                var f = Of(t);
                f.Set(copy, Copy(f.Get(v)));
                return copy;
            };
        }

        private static object List<T>(object v) => new List<T>((List<T>)v);
        private static object Queue<T>(object v) => new Queue<T>((Queue<T>)v);
        private static object Hashes<T>(object v) => new HashSet<T>((HashSet<T>)v);
        private static object Map<TKey, TValue>(object v) where TKey : notnull => new Dictionary<TKey, TValue>((Dictionary<TKey, TValue>)v);
    }

    private static readonly Fields Sv = Fields.Of(typeof(ServerBinding)), Cl = Fields.Of(typeof(ClientBinding));
    private static readonly Fields Pend = Fields.Of(typeof(ServerBinding).GetNestedType("Pending", BindingFlags.NonPublic)!),
        Remote = Fields.Of(typeof(ClientBinding).GetNestedType("PendingRemote", BindingFlags.NonPublic)!),
        Active = Fields.Of(typeof(ClientBinding).GetNestedType("Active", BindingFlags.NonPublic)!);

    // Every field Key reads or leaves out on purpose. A new field must be added here and, unless it cannot change what a
    // binding does next, to Key: two states that differ only in it would otherwise count as one.
    private static readonly string[] KnownFields =
    [
        "_incarnation", "_state", "_readySince", "_ready", "_hello", "_clientWorlds", "_binding", "_welcome", "_welcomeSentAt", "_helloRebindAt",
        "_clientCaps", "_maxBody", "_maxKeys", "_serial", "_requestId", "_heartbeats", "_lastHeartbeat", "_pending", "_results", "_ends", "_active",
        "_activeHeard", "_activeSince", "_activeAfter", "_activeMissed", "_activeRemaining", "_excluded", "_tokens", "_tokensAt",
        "_nonce", "_lastHello", "_allowedCaps", "_highestSerial", "_heartbeatSequence", "_heartbeatSerial", "_welcomed", "_lastAuthority", "_acks", "_ackOrder",
        "_tombstones", "_tombOrder",
        "Op", "Owner", "Lease", "Revision", "Request", "Done", "Serial", "RequestId", "Bytes", "FirstSentAt", "LastSentAt", "ParkedAt", "Retries",
        "EndBeforeAck", "Header", "ReceivedAt", "EstablishedBySerial", "DurationMs", "T0", "Authority", "AimToo",
        // A push (Camera.Kick) has its own count and its own tokens, and no request, lease or heartbeat reads them. Nobody
        // pushes here, so they stay as they began and are not in Key.
        "_kickTokens", "_kickTokensAt", "_kicks", "_lastKick",
    ];

    static ProtocolExplorer()
    {
        var unknown = new[] { Sv, Cl, Pend, Remote, Active }.SelectMany(f => f.Names).Except(KnownFields).ToList();
        if (unknown.Count != 0)
            throw new InvalidOperationException($"a binding has state the explorer does not tell apart yet: {string.Join(", ", unknown)}. Add it to ProtocolExplorer.Key.");
    }

    // ================================================================ one thread's bindings

    private sealed class Worker
    {
        private readonly ProtocolExplorer _x;
        private readonly Bound _b;
        private readonly Rig _rig = new();
        private readonly List<ServerBinding> _servers = [];
        private readonly List<ClientBinding> _clients = [];
        private readonly List<(TransportOp Op, TransportResult Result)> _answers = [];
        private State s = new();
        private bool _quiet;
        [ThreadStatic] private static Worker? _current;
        // one delegate for each op: a request's answer goes to whichever thread runs the state it is in
        private static readonly Action<TransportResult>[] Done =
            [.. Enumerable.Range(0, 5).Select(op => (Action<TransportResult>)(r => _current!._answers.Add(((TransportOp)op, r))))];

        public Worker(ProtocolExplorer x)
        {
            _x = x;
            _b = x._b;
            _rig.Endpoint.Auto = false;
            _rig.Endpoint.Refuse = Start;
        }

        public State Begin()
        {
            _current = this;
            s = new State
            {
                Now = 1000, Tokens = _rig.Tokens, Faults = _b.Faults, Ops = _b.Ops, Refusals = _b.Refusals, ClientEnds = _b.ClientEnds, Suspends = _b.Suspends,
                Worlds = _b.Worlds, Rejoins = _b.Rejoins, Outages = _b.Outages, Retries = _b.Retries, Stalls = _b.Stalls, Ticked = true,
            };
            _rig.Now = s.Now;
            _rig.Server = ServerAt(0);
            _rig.Client = ClientAt(0);
            _rig.Server.PeerReady();
            _rig.Client.Start();
            AfterClient();
            AfterServer();
            Settle(0);
            return Save();
        }

        private ServerBinding ServerAt(int i)
        {
            while (_servers.Count <= i) _servers.Add(_rig.NewServer(incarnation: 77 + (ulong)_servers.Count));
            return _servers[i];
        }

        private ClientBinding ClientAt(int i)
        {
            while (_clients.Count <= i) _clients.Add(_rig.NewClient(Nonce(_clients.Count), 3 + (uint)_clients.Count));
            return _clients[i];
        }

        private static ulong Nonce(int world) => 0xC11E47 + ((ulong)world << 24);

        private void Load(State from)
        {
            s = from.Copy();
            _rig.Now = s.Now;
            _rig.Tokens = s.Tokens;
            _rig.Server = ServerAt(s.ServerAt);
            _rig.Client = ClientAt(s.ClientAt);
            Sv.Set(_rig.Server, Fields.Copy(from.S));
            Cl.Set(_rig.Client, Fields.Copy(from.C));
        }

        // The state takes the bindings' own collections: the next Load gives them copies.
        private State Save()
        {
            s.S = Sv.Get(_rig.Server);
            s.C = Cl.Get(_rig.Client);
            s.Tokens = _rig.Tokens;
            return s;
        }

        /// <summary>Every state one action away that was not seen before.</summary>
        public List<State> Expand(State from)
        {
            _current = this;
            List<State> found = [];
            var leadsTo = UInt128.Zero;
            Load(from);
            var actions = Actions();
            for (var i = 0; i < actions.Count; i++)
            {
                if (i > 0) Load(from);
                Interlocked.Increment(ref _x._transitions);
                s.Parent = from;
                (s.Act, s.Arg) = actions[i];
                Do(s.Act, s.Arg);
                Prune();
                var next = Save();
                var key = Key(next);
                leadsTo = unchecked(leadsTo + key);
                if (from.Again) continue;
                if (!_x.IsNew(next, key))
                {
                    if (!_b.CheckItself) continue;
                    next.Again = true;
                    found.Add(next);
                    continue;
                }
                found.Add(next);
                // With nothing on its way, both ends must come to agree without another fault or request.
                if (s.Act == Act.Time && _x.IsNewToSettle(Key(next, budgets: false)))
                {
                    Load(next);
                    _quiet = true;
                    var from0 = s.Now;
                    s.Parent = next;
                    Settle(12_000);
                    Max(ref _x._settle, s.Now - from0);
                    _quiet = false;
                    s = next;
                }
            }
            if (_b.CheckItself && _x._leadsTo.GetOrAdd(Key(from), (leadsTo, from)) is var first && first.Next != leadsTo)
                throw new InvalidOperationException("two states count as one and lead to different ones:\n  " + string.Join("\n  ", Trail(first.First)) +
                    "\nand\n  " + string.Join("\n  ", Trail(from)) + "\n" + Difference(first.First, from));
            return found;
        }

        // The first action after which two states that count as one differ, and where in the key.
        private string Difference(State one, State other)
        {
            List<(Act, int)> Next(State at)
            {
                Load(at);
                return Actions();
            }
            List<ulong> Words(State at, (Act Act, int Arg) a)
            {
                Load(at);
                Do(a.Act, a.Arg);
                Prune();
                Mix.Log = [];
                Key(Save());
                var words = Mix.Log;
                Mix.Log = null;
                return words;
            }
            var (a1, a2) = (Next(one), Next(other));
            if (!a1.SequenceEqual(a2)) return $"next: {string.Join(", ", a1)} / {string.Join(", ", a2)}";
            foreach (var a in a1)
            {
                var (w1, w2) = (Words(one, a), Words(other, a));
                for (var i = 0; i < Math.Max(w1.Count, w2.Count); i++)
                    if (w1.ElementAtOrDefault(i) != w2.ElementAtOrDefault(i))
                        return $"after {a}, word {i} of {w1.Count}/{w2.Count}: {w1.ElementAtOrDefault(i):x} / {w2.ElementAtOrDefault(i):x}, after {string.Join(' ', w1.Take(i).Select(w => w.ToString("x")))}";
            }
            return "no difference the second time";
        }

        // ---- what can happen next ----

        private List<(Act, int)> Actions()
        {
            List<(Act, int)> a = [];
            bool clientRuns = !s.Suspended && !s.Gone, fault = s.Faults > 0;
            if (s.Down.Length > 0 && clientRuns)
            {
                a.Add((Act.Down, 0));
                if (fault) a.AddRange([(Act.LoseDown, 0), (Act.HoldDown, 0), (Act.TwiceDown, 0)]);
            }
            if (s.Up.Length > 0 && !s.Stalled)
            {
                a.Add((Act.Up, 0));
                if (fault) a.AddRange([(Act.LoseUp, 0), (Act.HoldUp, 0), (Act.TwiceUp, 0)]);
            }
            if (clientRuns && s.DownOut == 0)
                for (var i = 0; i < s.LateDown.Length; i++) a.Add((Act.LateDown, i));
            if (!s.ServerClosed && !s.Stalled && s.UpOut == 0)
                for (var i = 0; i < s.LateUp.Length; i++) a.Add((Act.LateUp, i));
            if (s.Received || s.Due) a.Add((Act.ServerTick, 0));
            var working = s.Next != 0 || s.UpdateSerial != 0 || s.EndSerial != 0;
            if (clientRuns && s.Burst == 0)
            {
                if (working) a.Add((Act.Frame, 0));
                if (s.Refusals > 0 && (s.Next != 0 || s.UpdateSerial != 0)) a.Add((Act.NoFrame, 0));
                if (s.Notes.Length > 0) a.Add((Act.Report, 0));
                else if (!s.Ticked) a.Add((Act.ClientTick, 0));
                if (s.ClientEnds > 0 && s.Aim != 0) a.Add((Act.ClientEnd, 0));
                if (s.Suspends > 0 && s.Ticked) a.Add((Act.Suspend, 0));
                if (s.Worlds > 0) a.Add((Act.WorldEnds, 0));
                if (s.Rejoins > 0) a.Add((Act.LinkEnds, 0));
            }
            if (s.Suspended) a.Add((Act.Resume, 0));
            if (s.Stalls > 0 && !s.Stalled && !s.Received && !s.Due && !s.ServerClosed) a.Add((Act.Stall, 0));
            if (s.Stalled) a.Add((Act.StallEnds, 0));
            if (s.Gone) a.Add((Act.Join, 0));
            if (s.LinkDead && !s.ServerClosed && !s.Received && !s.Stalled) a.Add((Act.ServerNotices, 0));
            if (s.Outages > 0 && s.DownOut == 0 && s.UpOut == 0) a.AddRange([(Act.DownLost, 0), (Act.UpLost, 0), (Act.BothLost, 0), (Act.DownHeld, 0), (Act.UpHeld, 0)]);
            if (s.DownOut != 0 || s.UpOut != 0) a.Add((Act.LinkBack, 0));
            // a mod asks between two pumps: the answers of the messages received so far are out
            if (s.Ops + s.Retries > 0 && !s.Received && !s.ServerClosed && !s.Stalled)
                for (var mod = s.Ops > 0 ? 1 : 2; mod <= 2; mod++)
                {
                    var owner = mod == 1 ? s.Tokens1 : s.Tokens2;
                    bool holds = s.Held != 0 && s.HeldOwner == owner && !s.HeldEnding, waits = s.Wanted != 0 && s.WantedOwner == owner;
                    if (!_rig.Server.Busy && s.Wanted == 0 && !s.Updating && !holds)
                    {
                        a.Add((Act.Apply, mod));
                        if (s.Held == 0) a.Add((Act.ApplyLow, mod));  // below every other lease: replaces none
                    }
                    if (s.Ops == 0) break;
                    if (_b.Updates && holds && !s.Updating && s.Wanted == 0 && !_rig.Server.Busy) a.Add((Act.Update, mod));
                    if (holds || waits)
                    {
                        a.Add((Act.End, mod));
                        if (_b.Reloads) a.Add((Act.Reload, mod));
                    }
                }
            // The step is over once everything in it arrived and the client stepped. An End, and an Update that concerns
            // aim, get the client camera's answer within its own second.
            if ((s.Stalled ? s.StallLeft > 0 : s.Up.Length == 0) && !s.Received && !s.Due && ((s.DownOut != 2 && s.UpOut != 2) || s.OutLeft > 0) &&
                (s.Gone || (s.Suspended ? s.SuspendLeft > 0 : s.Down.Length == 0 && s.Burst == 0 && s.Ticked && s.Notes.Length == 0)) &&
                !(clientRuns && (s.UpdateSerial != 0 || s.EndSerial != 0) && s.Now - s.WorkSince >= 1000)) a.Add((Act.Time, 0));
            return a;
        }

        private void Do(Act act, int arg)
        {
            switch (act)
            {
                case Act.Time: Time(); break;
                case Act.Down: TakeDown(deliver: true); break;
                case Act.LoseDown: s.Faults--; TakeDown(deliver: false); break;
                case Act.HoldDown: s.Faults--; s.LateDown = Later(s.LateDown, s.Down[0]); TakeDown(deliver: false); break;
                case Act.TwiceDown: s.Faults--; s.LateDown = Later(s.LateDown, s.Down[0]); TakeDown(deliver: true); break;
                case Act.LateDown: { var m = s.LateDown[arg]; s.LateDown = Without(s.LateDown, arg); ToClient(m); break; }
                case Act.Up: TakeUp(deliver: true); break;
                case Act.LoseUp: s.Faults--; TakeUp(deliver: false); break;
                case Act.HoldUp: s.Faults--; s.LateUp = Later(s.LateUp, s.Up[0]); TakeUp(deliver: false); break;
                case Act.TwiceUp: s.Faults--; s.LateUp = Later(s.LateUp, s.Up[0]); TakeUp(deliver: true); break;
                case Act.LateUp: { var m = s.LateUp[arg]; s.LateUp = Without(s.LateUp, arg); ToServer(m); break; }
                case Act.ServerTick: ServerTick(); break;
                case Act.ClientTick: ClientTick(); break;
                case Act.Frame: Frame(ok: true); break;
                case Act.NoFrame: s.Refusals--; Frame(ok: false); break;
                case Act.Report: Report(); break;
                case Act.ClientEnd: s.ClientEnds--; EndOnClient(CameraEndReasons.TargetLost); break;
                case Act.Apply or Act.ApplyLow or Act.Update or Act.End or Act.Reload: if (s.Ops > 0) s.Ops--; else s.Retries--; Mod(act, arg); break;
                case Act.Suspend: s.Suspends--; s.Suspended = true; s.SuspendLeft = _b.SuspendSteps; break;
                case Act.Resume: s.Suspended = false; s.Ticked = false; s.Burst = s.Down.Length; break;
                case Act.Stall: s.Stalls--; s.Stalled = true; s.StallLeft = _b.SuspendSteps; break;
                case Act.StallEnds: s.Stalled = false; s.StallLeft = 0; s.Due = true; break;
                case Act.WorldEnds: s.Worlds--; Leave(); break;
                case Act.LinkEnds: s.Rejoins--; Leave(); s.LinkDead = true; s.Up = s.LateUp = s.LateDown = []; break;
                case Act.ServerNotices: CloseServer(); break;
                case Act.Join: Join(); break;
                case Act.DownLost: s.Outages--; s.DownOut = 1; break;
                case Act.DownHeld: s.Outages--; s.DownOut = 2; s.OutLeft = _b.OutageSteps; break;
                case Act.UpLost: s.Outages--; s.UpOut = 1; break;
                case Act.BothLost: s.Outages--; s.DownOut = s.UpOut = 1; break;
                case Act.UpHeld: s.Outages--; s.UpOut = 2; s.OutLeft = _b.OutageSteps; break;
                case Act.LinkBack: s.DownOut = s.UpOut = 0; s.OutLeft = 0; break;
            }
        }

        // Held back messages have no order of their own.
        private static Msg[] Later(Msg[] held, params Msg[] more) =>
            [.. held.Concat(more).OrderBy(m => m.Binding.Token).ThenBy(m => m.Serial).ThenBy(m => m.Sequence).ThenBy(m => m.Id).ThenBy(m => m.Nonce)];

        private static T[] Without<T>(T[] a, int i) => [.. a[..i], .. a[(i + 1)..]];

        private void TakeDown(bool deliver)
        {
            var m = s.Down[0];
            s.Down = s.Down[1..];
            if (s.Burst > 0) s.Burst--;
            if (deliver) ToClient(m);
        }

        private void TakeUp(bool deliver)
        {
            var m = s.Up[0];
            s.Up = s.Up[1..];
            if (deliver) ToServer(m);
        }

        // ---- time ----

        private void Time()
        {
            s.Now += _b.StepMs;
            _rig.Now = s.Now;
            if (_b.DurationMs == 0) KeepLeasesYoung();
            if (s.Suspended) s.SuspendLeft--;
            if (s.Stalled) s.StallLeft--;
            if (s.OutLeft > 0) s.OutLeft--;
            // A mod may ask just before the server's step, so its request is on the way when a heartbeat leaves.
            s.Due = !s.ServerClosed && !s.Stalled;
            if (s.Due && (s.Ops + s.Retries == 0 || _quiet)) ServerTick();
            if (s.Suspended || s.Gone) return;
            // The client's step falls before or after each message of this one. Where it changes nothing, its place cannot matter.
            var before = Fields.Copy(Cl.Get(_rig.Client));
            var (acks, tombs) = (_rig.Client.AckCount, _rig.Client.TombstoneCount);
            _rig.Client.Tick();
            var e = _rig.Endpoint;
            s.Ticked = _rig.ToServer.Count == 0 && e.Cancelled.Count == 0 && e.Released.Count == 0;
            if (s.Ticked && (acks != _rig.Client.AckCount || tombs != _rig.Client.TombstoneCount))
            {
                // it forgot something old: does anything still depend on that?
                var after = Key(Save());
                s.C = before;
                s.Ticked = Key(s) == after;
            }
            if (s.Ticked)
            {
                CheckOverrun();
                return;
            }
            _rig.ToServer.Clear();
            e.Cancelled.Clear();
            e.Released.Clear();
            Cl.Set(_rig.Client, before);
        }

        private static readonly FieldInfo T0 = typeof(ClientBinding).GetNestedType("Active", BindingFlags.NonPublic)!.GetField("T0")!,
            ClientActive = typeof(ClientBinding).GetField("_active", BindingFlags.Instance | BindingFlags.NonPublic)!,
            ServerSince = typeof(ServerBinding).GetField("_activeSince", BindingFlags.Instance | BindingFlags.NonPublic)!,
            ServerHeard = typeof(ServerBinding).GetField("_activeHeard", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Without a Duration in play no lease may reach one, however long the run gets.
        private void KeepLeasesYoung()
        {
            if (ClientActive.GetValue(_rig.Client) is { } a) T0.SetValue(a, s.Now);
            ServerSince.SetValue(_rig.Server, s.Now);
            ServerHeard.SetValue(_rig.Server, s.Now);
        }

        private void ClientTick()
        {
            _rig.Client.Tick();
            AfterClient(deadline: true);
            s.Ticked = true;
            CheckOverrun();
        }

        // ---- the server ----

        private bool Live(ulong lease) => lease != 0 && ((lease == s.Held && !s.HeldEnding) || lease == s.Wanted);

        private void ToServer(Msg m)
        {
            if (s.ServerClosed) return;
            _rig.Server.Receive(m.Id, m.Body);
            AfterServer();
            s.Received = true;
        }

        private void ServerTick()
        {
            _rig.Server.Tick();
            Plant();
            s.Received = s.Due = false;
            Answered();
            if (s.Open != (_rig.Server.Busy ? 1 : 0)) Break("one answer", $"{s.Open} requests wait for an answer, the binding carries {(_rig.Server.Busy ? 1 : 0)}");
            foreach (var m in AfterServer())
                if (m.Id == CameraMessage.Heartbeat && m.Lease != 0 && !Live(m.Lease) && (s.ClientEnded >> (int)m.Lease & 1) == 0)
                    Break("naming", $"a heartbeat names lease {m.Lease}, which the server let go");
        }

        // native takes a step's answers first, then the ends (RemoteBackend::step)
        private void Answered()
        {
            foreach (var (op, r) in _answers)
            {
                if (--s.Open < 0) Break("one answer", $"a second answer for lease {r.Lease}");
                if (op == TransportOp.End)
                {
                    if (r.Lease == s.Held) LetGo();
                    if (r.Ok) Never(r.Lease, "its End was confirmed");
                }
                else if (op != TransportOp.Apply) s.Updating = false;
                else if (r.Lease == s.Wanted)
                {
                    if (r.Ok) (s.Held, s.HeldOwner, s.HeldRevision, s.HeldEnding) = (s.Wanted, s.WantedOwner, 1, false);
                    (s.Wanted, s.WantedOwner) = (0, 0);
                }
                if (op == TransportOp.Apply && r.Ok && (s.Shown >> (int)r.Lease & 1) == 0) Break("honest answer", $"lease {r.Lease} is confirmed but was never shown");
                if (op == TransportOp.Apply && !r.Ok && !r.MayHaveApplied) Never(r.Lease, "it was refused as never applied");
                if (op != TransportOp.End && r.Reason == CameraReasons.RateLimit) throw new InvalidOperationException("the bound runs into the rate limit");
                if (op != TransportOp.End && r.Reason == CameraReasons.TransportTimeout) MustEnd(r.Lease);
            }
            _answers.Clear();
            TakeEnds();
            foreach (var lease in s.Ends)
                if (lease == s.Held) LetGo();
            s.Ends = [];
        }

        // A lease the server hears has ended is gone there. (One it gave up itself may not be yet: its End is on the way.)
        private void TakeEnds()
        {
            foreach (var e in _rig.Ended)
                if (e.Lease == s.Aim && e.EndReason is not (CameraEndReasons.TransportTimeout or CameraEndReasons.PeerDisconnected))
                    Break("no false end", $"the server takes lease {e.Lease} for ended ({e.EndReason}) while the client shows it");
            if (_rig.Ended.Count > 0) s.Ends = [.. s.Ends, .. _rig.Ended.Select(e => e.Lease)];
            _rig.Ended.Clear();
        }

        private void LetGo() => (s.Held, s.HeldOwner, s.HeldRevision, s.HeldEnding, s.Updating) = (0, 0, 0, false, false);

        private void Never(ulong lease, string why)
        {
            if (s.Aim == lease) Break("honest answer", $"lease {lease} is still shown after {why}");
            s.Dead |= 1ul << (int)lease;
        }

        // Giving up a lease the client may show always sends its End, whatever the heartbeats say later.
        private void MustEnd(ulong lease)
        {
            foreach (var (id, body) in _rig.ToClient)
                if (id == CameraMessage.End && CameraWire.TryHeaderOnly(body, CameraWireAbi.MaxBody, out var h) && h.Lease == lease) return;
            Break("every withdrawal is sent", $"the server let go of lease {lease} and sent no End for it");
        }

        private List<Msg> AfterServer()
        {
            TakeEnds();
            Withdraw();
            List<Msg> sent = [];
            while (_rig.ToClient.TryDequeue(out var raw))
            {
                var m = Parse(raw.Id, raw.Body);
                (m.LiveA, m.LiveB, m.Issued) = (s.HeldEnding ? 0 : s.Held, s.Wanted, s.Issued);
                sent.Add(m);
            }
            _rig.SentToClient.Clear();
            _rig.Results.Clear();
            if (sent.Count == 0 || s.LinkDead) return sent;
            // (a client between two worlds empties its inbox)
            if (s.DownOut == 2) s.LateDown = Later(s.LateDown, [.. sent]);
            else if (s.DownOut == 0 && !s.Gone) s.Down = [.. s.Down, .. sent];
            return sent;
        }

        private void Withdraw()
        {
            for (var lease = 1ul; lease <= s.Issued; lease++)
                if (s.Withdrawn[lease] < 0 && !Live(lease))
                {
                    s.Withdrawn = [.. s.Withdrawn];
                    s.Withdrawn[lease] = s.Now;
                }
        }

        private void Mod(Act act, int mod)
        {
            var owner = mod == 1 ? s.Tokens1 : s.Tokens2;
            var bound = _rig.Server.State == ServerBindingState.Bound;
            switch (act)
            {
                case Act.Apply or Act.ApplyLow:
                    NewLease(owner);
                    Submit(TransportOp.Apply, owner, s.Wanted, 1, _x._aim with { Priority = act == Act.Apply ? (int)s.Issued : 0 });
                    break;
                case Act.Update:
                    s.Updating = true;
                    Submit(TransportOp.UpdateRestart, owner, s.Held, ++s.HeldRevision, _x._aim with { Priority = (int)s.Held });
                    break;
                default:
                {
                    var lease = s.Held != 0 && s.HeldOwner == owner && !s.HeldEnding ? s.Held : s.Wanted;
                    var other = s.Wanted != lease ? s.Wanted : 0;  // an End cancels another lease's Apply as well
                    if (lease == s.Held) s.HeldEnding = true;
                    else (s.Wanted, s.WantedOwner) = (0, 0);
                    Submit(TransportOp.End, owner, lease, lease == s.Held ? s.HeldRevision : 1, null);
                    if (bound)
                    {
                        MustEnd(lease);
                        if (other != 0) MustEnd(other);
                    }
                    if (act == Act.Reload && mod == 1) s.Tokens1 += 2;
                    else if (act == Act.Reload) s.Tokens2 += 2;
                    break;
                }
            }
            // the outcomes of the call itself (a cancelled request, a refusal) come at the next pump, a moment later
            AfterServer();
            ServerTick();
        }

        private void NewLease(ulong owner)
        {
            (s.Wanted, s.WantedOwner) = (++s.Issued, owner);
            s.Withdrawn = [.. s.Withdrawn, -1];
        }

        private void Submit(TransportOp op, ulong owner, ulong lease, ulong revision, CameraWireRequest? request)
        {
            s.Open++;
            _rig.Server.Submit(op, owner, lease, revision, request, Done[(int)op]);
            Plant();
        }

        private void Plant()
        {
            if (_b.Planted is not { } change) return;
            for (var n = _rig.ToClient.Count; n > 0; n--)
            {
                var (id, body) = _rig.ToClient.Dequeue();
                if (change(id, body) is { } changed) _rig.ToClient.Enqueue((id, changed));
            }
        }

        private void CloseServer()
        {
            _rig.Server.Close();
            s.ServerClosed = true;
            s.Received = s.Due = false;
            Answered();
            AfterServer();
            if (s.Open != 0) Break("one answer", "a closed binding left a request without an answer");
        }

        // ---- the client ----

        private void ToClient(Msg m)
        {
            if (m.Id == CameraMessage.Heartbeat && m.Binding == _rig.Client.Binding && m.Sequence > (ulong)Cl.Get(_rig.Client)[Cl["_heartbeatSequence"]]!)
            {
                s.LinkHeard = s.Now;
                // it speaks for what the server stood behind when it was sent, and not against a lease that came later
                if (s.Aim != 0 && (s.Aim == m.LiveA || s.Aim == m.LiveB || s.Aim > m.Issued)) s.AimHeard = s.Now;
                if (s.Next != 0 && (s.Next == m.LiveA || s.Next == m.LiveB || s.Next > m.Issued)) s.NextHeard = s.Now;
            }
            var token = _rig.Client.Binding.Token;
            _rig.Client.Receive(m.Id, m.Body);
            if (_rig.Client.Binding.Token != token) s.LinkHeard = s.Now;
            AfterClient();
            if (m.Id == CameraMessage.Heartbeat) CheckOverrun();
        }

        private void AfterClient(bool deadline = false)
        {
            Stopped(deadline);
            while (_rig.ToServer.TryDequeue(out var raw))
            {
                if (raw.Id == CameraMessage.Ended && CameraWire.TryHeaderOnly(raw.Body, CameraWireAbi.MaxBody, out var gone)) s.ClientEnded |= 1ul << (int)gone.Lease;
                if (s.LinkDead || s.UpOut == 1) continue;
                var m = Parse(raw.Id, raw.Body);
                if (s.UpOut == 2) s.LateUp = Later(s.LateUp, m);
                else s.Up = [.. s.Up, m];
            }
            _rig.SentToServer.Clear();
            _rig.Endpoint.Started.Clear();
        }

        // What the binding stopped since the last look (LocalEndpoint.Cancel and Release).
        private void Stopped(bool deadline = false)
        {
            foreach (var serial in _rig.Endpoint.Cancelled)
            {
                var drawn = s.Aim != 0 && s.AimSerial == serial && s.Notes.Any(n => n.Done && n.Serial == serial);  // not reported yet
                var lease = s.Next != 0 && s.NextSerial == serial ? s.Next : drawn ? s.Aim : 0;
                // its frame deadline may stop an Apply, and so may the server's silence: nothing else while the server wants it
                if (lease != 0 && _rig.Client.State != ClientBindingState.Closed && Live(lease) && !(deadline && s.Now - s.WorkSince >= ClientBinding.FrameDeadlineMs) &&
                    s.Now - (drawn ? s.AimHeard : s.NextHeard) < ClientBinding.AuthorityTimeoutMs)
                    Break("no false end", $"the client cancelled lease {lease}, which the server still wants");
                if (drawn) s.Aim = 0;
                else if (lease != 0) s.Next = 0;
                if (s.UpdateSerial == serial) s.UpdateMuted = true;
                if (s.EndSerial == serial) s.EndSerial = 0;
                s.Notes = [.. s.Notes.Where(n => !n.Done || n.Serial != serial)];
            }
            _rig.Endpoint.Cancelled.Clear();
            foreach (var (lease, reason) in _rig.Endpoint.Released)
            {
                if (reason == CameraEndReasons.AuthorityTimeout && lease == s.Aim && Live(lease) && s.Now - s.AimHeard < ClientBinding.AuthorityTimeoutMs)
                    Break("no false end", $"the client let go of lease {lease} {s.Now - s.AimHeard} ms after the server's last word for it");
                if (reason == CameraEndReasons.Expired && lease == s.Aim && s.Now - s.AimSince < s.AimDuration)
                    Break("no false end", $"lease {lease} expired early");
                if (lease == s.Aim) s.Aim = 0;
                s.Notes = [.. s.Notes.Where(n => n.Done || n.Lease != lease)];
            }
            _rig.Endpoint.Released.Clear();
        }

        // The client's camera takes a request (native state.cpp: one lease an author, a higher priority replaces).
        private ushort Start(RemoteRequest r)
        {
            Stopped();
            switch (r.Kind)
            {
                case CameraMessage.Apply:
                    if ((s.Started >> (int)r.Lease & 1) != 0) Break("never again", $"lease {r.Lease} was started twice");
                    if ((s.Dead >> (int)r.Lease & 1) != 0) Break("honest answer", $"lease {r.Lease} starts after the server was told it would not");
                    if (s.Aim != 0 && s.AimOwner == r.OwnerToken) return CameraReasons.AlreadyOwned;
                    if (s.Next != 0 || (s.Aim != 0 && r.Request!.Priority <= s.AimPriority)) return CameraReasons.Busy;
                    s.Started |= 1ul << (int)r.Lease;
                    (s.Next, s.NextOwner, s.NextSerial, s.NextPriority, s.NextHeard, s.WorkSince) = (r.Lease, r.OwnerToken, r.Serial, r.Request!.Priority, s.LinkHeard, s.Now);
                    return CameraReasons.None;
                case CameraMessage.Update:
                    if (s.Aim != r.Lease) return CameraReasons.UnknownLease;
                    if (s.UpdateSerial != 0) return CameraReasons.Busy;
                    (s.UpdateSerial, s.UpdateMuted, s.WorkSince) = (r.Serial, false, s.Now);
                    return CameraReasons.None;
                default:
                    if (s.Aim != r.Lease) return CameraReasons.UnknownLease;
                    s.Aim = 0;
                    s.UpdateSerial = 0;
                    s.Notes = [.. s.Notes.Where(n => n.Done || n.Lease != r.Lease)];
                    (s.EndSerial, s.EndLease, s.WorkSince) = (r.Serial, r.Lease, s.Now);
                    return CameraReasons.None;
            }
        }

        // The client's camera draws (or refuses) what it was given; the binding hears of it at its next step.
        private void Frame(bool ok)
        {
            if (s.Next != 0)
            {
                if (ok)
                {
                    if (s.Aim != 0) s.Notes = [.. s.Notes, new Note(false, 0, s.Aim, false, CameraEndReasons.Superseded)];
                    (s.Aim, s.AimOwner, s.AimSerial, s.AimPriority, s.AimHeard) = (s.Next, s.NextOwner, s.NextSerial, s.NextPriority, s.NextHeard);
                    (s.AimSince, s.AimDuration, s.UpdateSerial) = (s.Now, _x._aim.DurationMs, 0);
                    s.Shown |= 1ul << (int)s.Aim;
                }
                s.Notes = [.. s.Notes, new Note(true, s.NextSerial, s.Next, ok, ok ? CameraReasons.None : CameraReasons.NoCameraFrame)];
                s.Next = 0;
            }
            else if (s.EndSerial != 0)
            {
                s.Notes = [.. s.Notes, new Note(true, s.EndSerial, s.EndLease, true, CameraReasons.None)];
                s.EndSerial = 0;
            }
            else
            {
                if (ok) s.AimSince = s.Now;
                if (!s.UpdateMuted) s.Notes = [.. s.Notes, new Note(true, s.UpdateSerial, s.Aim, ok, ok ? CameraReasons.None : CameraReasons.NoCameraFrame)];
                s.UpdateSerial = 0;
            }
        }

        private void EndOnClient(byte reason)
        {
            if (s.UpdateSerial != 0 && !s.UpdateMuted) s.Notes = [.. s.Notes, new Note(true, s.UpdateSerial, s.Aim, false, CameraReasons.Cancelled)];
            s.UpdateSerial = 0;
            s.Notes = [.. s.Notes, new Note(false, 0, s.Aim, false, reason)];
            s.Aim = 0;
        }

        // CameraBridgeHost.ReportLocal
        private void Report()
        {
            var notes = s.Notes;
            s.Notes = [];
            var previous = _rig.Client.ReplacingLease;
            foreach (var n in notes)
                if (!n.Done && n.Lease == previous) _rig.Client.LocalEnded(n.Lease, (byte)n.Reason, CameraReasons.None, 600);
            foreach (var n in notes)
                if (n.Done) _rig.Client.Complete(n.Serial, new NativeOutcome(n.Ok, n.Reason, n.Ok ? CameraWireAbi.CommitClientFrame : CameraWireAbi.CommitNone, 0, n.Ok ? 600u : 0u));
            foreach (var n in notes)
                if (!n.Done && n.Lease != previous) _rig.Client.LocalEnded(n.Lease, (byte)n.Reason, CameraReasons.None, 600);
            AfterClient();
            CheckOverrun();
        }

        private void Leave()
        {
            _rig.Client.Close();
            AfterClient();
            (s.Notes, s.Down, s.Burst) = ([], [], 0);
            if (s.Aim != 0) Break("a closed binding holds nothing", $"lease {s.Aim} outlives the client's binding");
            (s.Aim, s.Next, s.UpdateSerial, s.EndSerial, s.Gone) = (0, 0, 0, 0, true);
        }

        private void Join()
        {
            if (s.LinkDead)
            {
                // a new connection: the server drops the old one at the latest now
                if (!s.ServerClosed) CloseServer();
                s.LinkDead = s.ServerClosed = s.Received = s.Due = false;
                (s.DownOut, s.UpOut) = (0, 0);
                _rig.Server = ServerAt(++s.ServerAt);
                Sv.Set(_rig.Server, Fields.Copy(_freshServer));
                _rig.Server.PeerReady();
            }
            _rig.Client = ClientAt(++s.ClientAt);
            var fresh = Fields.Copy(_freshClient);
            if (Cl["_nonce"] >= 0) fresh[Cl["_nonce"]] = Nonce(s.ClientAt);
            Cl.Set(_rig.Client, fresh);
            s.Gone = false;
            s.Ticked = true;
            _rig.Client.Start();
            AfterClient();
        }

        private static readonly object?[] _freshServer = Sv.Get(new Rig().Server), _freshClient = Cl.Get(new Rig().Client);

        private static Msg Parse(CameraMessage id, byte[] body)
        {
            var m = new Msg { Id = id, Body = body };
            WireHeader h = default;
            switch (id)
            {
                case CameraMessage.Hello when CameraWire.TryHello(body, out var hello):
                    m.Nonce = hello.ClientNonce;
                    return m;
                case CameraMessage.Welcome when CameraWire.TryWelcome(body, out var w):
                    (m.Nonce, m.Binding) = (w.ClientNonce, new WireBinding(w.Token, w.ServerNonce, w.ServerEpoch, w.ClientNonce, w.ClientEpoch, w.Player, w.Incarnation));
                    return m;
                case CameraMessage.Heartbeat when CameraWire.TryHeartbeat(body, out var hb):
                    (m.Binding, m.Serial, m.Lease, m.Revision, m.Sequence) = (hb.Binding, hb.HighestSerial, hb.Lease, hb.Revision, hb.Sequence);
                    break;
                case CameraMessage.Status when CameraWire.TryStatus(body, out var st):
                    (m.Binding, m.Lease, m.Revision, m.Sequence, m.Remaining) = (st.Binding, st.Lease, st.Revision, st.Sequence, st.RemainingMs);
                    break;
                case CameraMessage.Ack when CameraWire.TryAck(body, out var ack):
                    (h, m.Ok, m.Reason, m.Remaining) = (ack.Header, ack.Ok, ack.Reason, ack.RemainingMs);
                    break;
                case CameraMessage.Ended when CameraWire.TryEnded(body, out var ended):
                    (h, m.Reason) = (ended.Header, ended.EndReason);
                    break;
                case CameraMessage.Apply or CameraMessage.Update or CameraMessage.End when CameraWire.TryHeaderOnly(body, CameraWireAbi.MaxBody, out h):
                    break;
                default:
                    throw new InvalidOperationException($"a binding sent a {id} its peer cannot read");
            }
            if (id is not (CameraMessage.Heartbeat or CameraMessage.Status)) (m.Binding, m.Serial, m.Lease, m.Revision, m.Owner) = (h.Binding, h.Serial, h.Lease, h.Revision, h.OwnerToken);
            m.Nonce = m.Binding.ClientNonce;
            m.Low = id == CameraMessage.Apply && CameraWire.TryMutation(id, body, CameraWireAbi.MaxBody, CameraWireAbi.MaxKeys, out var apply) && apply!.Request!.Priority == 0;
            return m;
        }

        // ---- the rules that need a look ahead ----

        private void Break(string rule, string detail)
        {
            if (!_quiet) _x.Break(s, rule, detail);
        }

        private static void Max(ref long at, long value)
        {
            for (var seen = Interlocked.Read(ref at); value > seen; seen = Interlocked.Read(ref at))
                if (Interlocked.CompareExchange(ref at, value, seen) == seen) return;
        }

        // If not one more message arrived, the client would let go 3 s after the server's last word for this lease.
        private void CheckOverrun()
        {
            if (s.Aim == 0 || s.Suspended || s.Gone || s.Notes.Length > 0 || _quiet) return;
            if (s.Withdrawn[s.Aim] >= 0) Max(ref _x._overrun, s.Now - s.Withdrawn[s.Aim]);
            var kept = Fields.Copy(Cl.Get(_rig.Client));
            var last = Math.Max(s.Now, s.AimHeard + ClientBinding.AuthorityTimeoutMs);  // (one drawn after a longer silence goes at the next step)
            var released = false;
            for (_rig.Now = s.Now; !released && _rig.Now <= last; _rig.Now += _b.StepMs)
            {
                _rig.Client.Tick();
                released = _rig.Endpoint.Released.Any(r => r.Lease == s.Aim);
            }
            _rig.Now = s.Now;
            _rig.ToServer.Clear();
            _rig.SentToServer.Clear();
            _rig.Endpoint.Cancelled.Clear();
            _rig.Endpoint.Released.Clear();
            Cl.Set(_rig.Client, kept);
            if (!released) Break("at most 3 s on its own", $"lease {s.Aim} would stay longer than 3 s after the server's last word for it, {s.Now - s.AimHeard} ms ago");
        }

        // The rest of a run in which nothing more goes wrong and no mod asks: every message arrives at once, in order.
        private void Settle(long within)
        {
            var until = s.Now + within;
            if (s.Suspended) Do(Act.Resume, 0);
            if (s.Stalled) Do(Act.StallEnds, 0);
            (s.DownOut, s.UpOut, s.LateDown, s.LateUp) = (0, 0, [], []);
            if (s.Gone) Join();
            while (true)
            {
                Deliver();
                if (Agree()) break;
                if (s.Now >= until)
                {
                    _quiet = false;
                    Break("the ends agree again", $"still not {within} ms after the link is clean: server holds {s.Held}, its binding {_rig.Server.State} " +
                        $"{(_rig.Server.Busy ? "busy" : "idle")}; client shows {s.Aim}, its binding {_rig.Client.State} on {_rig.Client.ActiveLease}, " +
                        $"tokens {_rig.Server.Binding.Token:x}/{_rig.Client.Binding.Token:x}");
                    return;
                }
                Time();
            }
            if (within == 0) return;
            // and the next camera works
            var seen = s.Now;
            NewLease(99);
            Submit(TransportOp.Apply, 99, s.Wanted, 1, _x._aim with { Priority = 1000 });
            AfterServer();
            Deliver();
            s.Now = seen;
            if (s.Held == s.Issued && s.Aim == s.Issued) return;
            _quiet = false;
            Break("the next camera works", $"a new lease was not shown: server holds {s.Held}, client shows {s.Aim}");
        }

        private void Deliver()
        {
            while (true)
            {
                if (s.Up.Length > 0) TakeUp(deliver: true);
                else if (s.Received || s.Due) ServerTick();
                else if (s.Down.Length > 0) TakeDown(deliver: true);
                else if (s.Next != 0 || s.UpdateSerial != 0 || s.EndSerial != 0) Frame(ok: true);
                else if (s.Notes.Length > 0) Report();
                else if (!s.Ticked) ClientTick();
                else return;
            }
        }

        private bool Agree() => _rig.Server.State == ServerBindingState.Bound && !_rig.Server.Busy && _rig.Client.State == ClientBindingState.Bound &&
            _rig.Server.Binding == _rig.Client.Binding && s.Aim == s.Held && _rig.Client.ActiveLease == s.Aim && ServerHolds(Sv.Get(_rig.Server)) == s.Held;

        private static ulong ServerHolds(object?[] v) =>
            v[Sv["_active"]] is { } a ? (((ulong Lease, ulong Revision, ulong Owner, uint DurationMs))a).Lease : 0;

        // ---- telling states apart ----

        // Messages their receiver must drop whatever happens next take part in nothing: an older binding's, a serial or a
        // heartbeat already passed, an answer nobody waits for. (The sole effect some have is an ACK the server ignores.)
        private void Prune()
        {
            var (down, up) = _b.CheckItself ? (s.Down.Concat(s.LateDown).ToArray(), s.Up.Concat(s.LateUp).ToArray()) : ([], []);
            if (!s.Gone && (s.Down.Length > 0 || s.LateDown.Length > 0))
            {
                var c = Cl.Get(_rig.Client);
                var burst = s.Down.Take(s.Burst).Count(m => !InertDown(m, c));
                s.Down = Keep(s.Down, m => !InertDown(m, c));
                s.Burst = burst;
                s.LateDown = Keep(s.LateDown, m => !InertDown(m, c));
            }
            if (s.Up.Length > 0 || s.LateUp.Length > 0)
            {
                var v = Sv.Get(_rig.Server);
                s.Up = Keep(s.Up, m => !InertUp(m, v));
                s.LateUp = Keep(s.LateUp, m => !InertUp(m, v));
            }
            if (!_b.CheckItself) return;
            s.DroppedDown = [.. s.DroppedDown.Concat(down.Except(s.Down).Except(s.LateDown)).TakeLast(6)];
            s.DroppedUp = [.. s.DroppedUp.Concat(up.Except(s.Up).Except(s.LateUp)).TakeLast(6)];
            if (s.LinkDead || s.ServerClosed || s.Gone) return;
            foreach (var m in s.DroppedDown) StillInert(m, toClient: true);
            foreach (var m in s.DroppedUp) StillInert(m, toClient: false);
        }

        private void StillInert(Msg m, bool toClient)
        {
            var at = Save().Copy();
            var before = Key(at);
            (at.S, at.C) = (Fields.Copy(at.S), Fields.Copy(at.C));
            if (toClient) _rig.Client.Receive(m.Id, m.Body);
            else _rig.Server.Receive(m.Id, m.Body);
            var e = _rig.Endpoint;
            var changed = Key(Save()) != before || e.Started.Count + e.Cancelled.Count + e.Released.Count + _rig.Ended.Count > 0;
            // what it made the receiver send must be nothing to the other end either
            foreach (var (id, body) in _rig.ToServer) changed |= !InertUp(Parse(id, body), Sv.Get(_rig.Server));
            changed |= _rig.ToClient.Count > 0;
            if (changed) throw new InvalidOperationException($"{m} was dropped as a message without effect, and has one");
            _rig.ToServer.Clear();
            _rig.SentToServer.Clear();
            Sv.Set(_rig.Server, at.S);
            Cl.Set(_rig.Client, at.C);
        }

        private static Msg[] Keep(Msg[] all, Func<Msg, bool> keep) => Array.TrueForAll(all, m => keep(m)) ? all : [.. all.Where(keep)];

        private ulong ServerWaitsFor() => Sv.Get(_rig.Server)[Sv["_pending"]] is { } p && Pend.Get(p) is var f && f[Pend["Bytes"]] is not null ? (ulong)f[Pend["Serial"]]! : 0;

        private bool InertDown(Msg m, object?[] c)
        {
            if (m.Nonce != (Cl["_nonce"] >= 0 ? (ulong)c[Cl["_nonce"]]! : Nonce(s.ClientAt))) return true;  // for another client world
            var current = m.Binding == _rig.Client.Binding;
            if (m.Id == CameraMessage.Welcome || !current) return Welcomed(c, m.Binding.Token);
            if (m.Id == CameraMessage.Heartbeat) return m.Sequence <= (ulong)c[Cl["_heartbeatSequence"]]!;
            if (m.Serial <= (ulong)c[Cl["_highestSerial"]]!) return m.Serial != ServerWaitsFor();
            return m.Id != CameraMessage.End && m.Serial < (ulong)c[Cl["_heartbeatSerial"]]!;
        }

        // (a version without the field ignores every Status that names another lease)
        private static ulong After(object?[] v) => Sv["_activeAfter"] is >= 0 and var i ? (ulong)v[i]! : ulong.MaxValue;

        private static bool Welcomed(object?[] c, ulong token) => Recent<ulong>(c[Cl["_welcomed"]]!).Contains(token);

        private static Queue<T> Recent<T>(object history) => (Queue<T>)Fields.Of(history.GetType()).Get(history)[0]!;

        private bool InertUp(Msg m, object?[] v)
        {
            if (m.Id == CameraMessage.Hello)
                return m.Nonce != _rig.Server.Binding.ClientNonce && Recent<(ulong Nonce, uint Epoch)>(v[Sv["_clientWorlds"]]!).Any(w => w.Nonce == m.Nonce);
            if (m.Binding != _rig.Server.Binding) return true;
            if (m.Id == CameraMessage.Ack) return m.Serial != ServerWaitsFor();
            var waits = v[Sv["_pending"]] is { } p ? (ulong)Pend.Get(p)[Pend["Lease"]]! : 0;
            if (m.Id == CameraMessage.Ended) return m.Lease != ServerHolds(v) && m.Lease != waits;
            var holds = ServerHolds(v);
            // its times count for the lease it names, also when it overtook that lease's ACK
            if (_b.DurationMs != 0 && m.Lease != 0 && (m.Lease == holds || m.Lease == waits)) return false;
            return holds == 0 || m.Lease == holds || m.Sequence <= After(v) || (Sv["_activeMissed"] is >= 0 and var i && v[i] is not null);
        }

        public UInt128 Key(State at, bool budgets = true)
        {
            var h = new Mix();
            object?[] v = at.S, c = at.C;
            var now = at.Now;
            var pending = v[Sv["_pending"]] is { } pv ? Pend.Get(pv) : null;
            var remote = c[Cl["_pending"]] is { } pc ? Remote.Get(pc) : null;
            var active = c[Cl["_active"]] is { } ac ? Active.Get(ac) : null;
            var served = ((ulong Lease, ulong Revision, ulong Owner, uint DurationMs)?)v[Sv["_active"]];
            var request = remote is null ? default : (RemoteRequest)remote[Remote["Request"]]!;
            ulong serial = (ulong)v[Sv["_serial"]]!, pendingLease = pending is null ? 0 : (ulong)pending[Pend["Lease"]]!,
                pendingSerial = pending is null ? 0 : (ulong)pending[Pend["Serial"]]!;

            // the leases anything still refers to, by age: a lease is told apart by its place among them, not by its number
            Span<ulong> leases = stackalloc ulong[64];
            var count = 0;
            void Add(ulong lease, Span<ulong> to)
            {
                if (lease != 0 && !to[..count].Contains(lease)) to[count++] = lease;
            }
            Add(pendingLease, leases);
            Add(served?.Lease ?? 0, leases);
            Add(at.Held, leases);
            Add(at.Wanted, leases);
            foreach (var m in at.Down) Add(m.Lease, leases);
            foreach (var m in at.LateDown) Add(m.Lease, leases);
            var named = count;  // what a message to the client can still name: only these tombstones matter
            Span<ulong> alive = stackalloc ulong[named];
            leases[..named].CopyTo(alive);
            foreach (var m in at.Up) Add(m.Lease, leases);
            foreach (var m in at.LateUp) Add(m.Lease, leases);
            foreach (var l in at.Ends) Add(l, leases);
            foreach (var n in at.Notes) Add(n.Lease, leases);
            Add(request.Lease, leases);
            Add(active is null ? 0 : (ulong)active[Active["Lease"]]!, leases);
            Add(at.Aim, leases);
            Add(at.Next, leases);
            if (at.EndSerial != 0) Add(at.EndLease, leases);
            foreach (var (_, r) in (List<(Action<TransportResult>, TransportResult)>)v[Sv["_results"]]!) Add(r.Lease, leases);
            leases = leases[..count];
            leases.Sort();
            ulong L(ulong lease, ReadOnlySpan<ulong> of) => lease == 0 ? 0 : (ulong)of.IndexOf(lease) + 1;
            ulong Age(long t, long cap) => (ulong)Math.Clamp(now - t, -1, cap);
            ulong Sn(ulong x) => x == 0 ? 0xFFFF : serial - x;  // (0: nothing seen under this binding yet)
            ReadOnlySpan<ulong> ls = leases;

            if (budgets) h.Add(Pack(at.Faults, at.Ops + (at.Retries << 4), at.Refusals, at.ClientEnds, at.Suspends, at.Worlds, at.Rejoins, at.Outages));
            h.Add(Pack(at.Ticked ? 1 : 0, at.Suspended ? 1 : 0, (at.Received ? 1 : 0) + (at.Due ? 2 : 0), (at.Gone ? 1 : 0) + (at.LinkDead ? 2 : 0) + (at.ServerClosed ? 4 : 0), at.SuspendLeft, at.Burst,
                at.DownOut + 4 * at.UpOut, at.OutLeft));
            h.Add((at.Stalled ? 1ul + (ulong)at.StallLeft : 0) | (budgets ? (ulong)at.Stalls << 8 : 0));

            // the server's binding
            var sstate = (ServerBindingState)v[Sv["_state"]]!;
            h.Add((ulong)sstate + ((bool)v[Sv["_ready"]]! ? 8ul : 0));
            var serverToken = ((WireBinding)v[Sv["_binding"]]!).Token;
            h.Add(serverToken);
            h.Add(((HelloMessage?)v[Sv["_hello"]])?.ClientNonce ?? 0);
            h.Add((uint)at.ServerAt | at.Tokens << 8);
            foreach (var (nonce, _) in Recent<(ulong Nonce, uint Epoch)>(v[Sv["_clientWorlds"]]!)) h.Add(nonce);
            if (sstate == ServerBindingState.Waiting) h.Add(Age((long)v[Sv["_readySince"]]!, ServerBinding.NegotiationTimeoutMs));
            if (sstate == ServerBindingState.Bound)
            {
                h.Add(Age((long)v[Sv["_welcomeSentAt"]]!, ServerBinding.WelcomeResendIntervalMs));
                h.Add((long?)v[Sv["_helloRebindAt"]] is { } rebound ? Age(rebound, ServerBinding.HelloRebindIntervalMs) : 99999);
            }
            h.Add(Age((long)v[Sv["_lastHeartbeat"]]!, ServerBinding.HeartbeatIntervalMs));
            if (pending is not null)
            {
                h.Add((ulong)(TransportOp)pending[Pend["Op"]]! | L(pendingLease, ls) << 8 | (ulong)pending[Pend["Owner"]]! << 16 | (ulong)pending[Pend["Revision"]]! << 32);
                var sent = pending[Pend["Bytes"]] is not null;
                h.Add(sent ? Sn(pendingSerial) : 1ul << 40);
                h.Add(sent ? Age((long)pending[Pend["FirstSentAt"]]!, 9999) << 32 | Age((long)pending[Pend["LastSentAt"]]!, 9999) : Age((long)pending[Pend["ParkedAt"]]!, 9999));
                h.Add((uint)(int)pending[Pend["Retries"]]! | (pending[Pend["EndBeforeAck"]] is not null ? 256ul : 0) |
                    (pending[Pend["Request"]] is CameraWireRequest { Priority: 0 } ? 512ul : 0));
            }
            else h.Add(7);
            h.Add(served is { } sa ? L(sa.Lease, ls) | sa.Revision << 8 | sa.Owner << 32 : 0);
            if (served is not null && Sv["_activeMissed"] is >= 0 and var missed && v[missed] is long since) h.Add(Age(since, ServerBinding.CleanupGraceMs));
            if (_b.DurationMs != 0 && served is { } timed)
                h.Add(Age((long)v[Sv["_activeSince"]]!, 99999) | Age((long)v[Sv["_activeHeard"]]!, 99999) << 20 | (ulong)(uint)v[Sv["_activeRemaining"]]! << 40);
            var excluded = (HashSet<ulong>)v[Sv["_excluded"]]!;
            h.Add((excluded.Contains(pendingLease) ? 1ul : 0) | (served is { } se && excluded.Contains(se.Lease) ? 2ul : 0));
            foreach (var (_, r) in (List<(Action<TransportResult>, TransportResult)>)v[Sv["_results"]]!) h.Add(L(r.Lease, ls) | (r.Ok ? 256ul : 0) | (ulong)r.Reason << 16 | (r.MayHaveApplied ? 1ul << 32 : 0));
            h.Add(77);
            foreach (var e in (List<RemoteEnded>)v[Sv["_ends"]]!) h.Add(L(e.Lease, ls));

            // the client's
            var cstate = (ClientBindingState)c[Cl["_state"]]!;
            h.Add((ulong)cstate);
            h.Add(((WireBinding)c[Cl["_binding"]]!).Token);
            h.Add((ulong)at.ClientAt);
            if (Cl["_nonce"] >= 0) h.Add((ulong)c[Cl["_nonce"]]!);
            foreach (var token in Recent<ulong>(c[Cl["_welcomed"]]!)) h.Add(token);
            if (cstate == ClientBindingState.Hello) h.Add(Age((long)c[Cl["_lastHello"]]!, ClientBinding.HelloRetryMs));
            if (cstate == ClientBindingState.Bound)
            {
                h.Add(Sn((ulong)c[Cl["_highestSerial"]]!));
                h.Add(Sn((ulong)c[Cl["_heartbeatSerial"]]!));
                h.Add(Age((long)c[Cl["_lastAuthority"]]!, ClientBinding.AuthorityTimeoutMs));
                if (remote is not null)
                {
                    h.Add((ulong)request.Kind | L(request.Lease, ls) << 8 | request.OwnerToken << 16 | request.Revision << 32);
                    h.Add(Sn(request.Serial));
                    h.Add(Age((long)remote[Remote["ReceivedAt"]]!, ClientBinding.FrameDeadlineMs));
                }
                else h.Add(5);
                if (active is not null)
                {
                    h.Add(L((ulong)active[Active["Lease"]]!, ls) | (ulong)active[Active["Revision"]]! << 8 | (ulong)active[Active["Owner"]]! << 32);
                    h.Add(Sn((ulong)active[Active["EstablishedBySerial"]]!));
                    if (Active["Authority"] >= 0) h.Add(Age((long)active[Active["Authority"]]!, ClientBinding.AuthorityTimeoutMs));
                    if (_b.DurationMs != 0) h.Add(Age((long)active[Active["T0"]]!, 99999));
                }
                else h.Add(3);
                var acks = (Dictionary<ulong, (byte[] Ack, long At)>)c[Cl["_acks"]]!;
                foreach (var (sn, (bytes, when)) in acks)
                {
                    // a retry is answered from it, and a heartbeat for a refused lease is judged by it (CoversCandidate)
                    if (!CameraWire.TryAck(bytes, out var ack)) continue;
                    var wanted = sn == pendingSerial && pendingSerial != 0;
                    bool Judged(Msg m) => m.Id == CameraMessage.Heartbeat && m.Serial == sn && !ack.Ok && (m.Lease, m.Revision) == (ack.Header.Lease, ack.Header.Revision);
                    foreach (var m in at.Down) wanted |= Judged(m);
                    foreach (var m in at.LateDown) wanted |= Judged(m);
                    if (!wanted) continue;
                    h.Add(Sn(sn) | (ack.Ok ? 1ul << 16 : 0) | (ulong)ack.Reason << 20 | L(ack.Header.Lease, ls) << 32 | ack.Header.Revision << 40);
                    h.Add(Age(when, ClientBinding.CacheTtlMs) | (_b.DurationMs != 0 ? (ulong)ack.RemainingMs << 32 : 0));
                }
                h.Add(78);
                var tombs = (Dictionary<ulong, (long At, EndedMessage? Notice)>)c[Cl["_tombstones"]]!;
                foreach (var lease in ls)
                    if (alive.Contains(lease) && tombs.TryGetValue(lease, out var tomb))
                    {
                        h.Add(L(lease, ls) | Age(tomb.At, ClientBinding.CacheTtlMs) << 32);
                        h.Add(tomb.Notice is { } note ? note.Header.Revision | (ulong)note.EndReason << 8 | note.Header.OwnerToken << 16 | Sn(note.Header.Serial) << 32 : 0);
                    }
            }
            h.Add(79);

            // the messages, in order; a heartbeat's number only says which one is newer
            void Messages(Msg[] all, ref Mix to, ReadOnlySpan<ulong> of)
            {
                foreach (var m in all)
                {
                    to.Add((ulong)m.Id | L(m.Lease, of) << 8 | m.Revision << 16 | (m.Ok ? 1ul << 32 : 0) | (ulong)m.Reason << 33 | m.Owner << 48 | (m.Low ? 1ul << 60 : 0));
                    if (m.Id == CameraMessage.Hello) to.Add(m.Nonce);
                    else to.Add(m.Binding.Token << 32 ^ (m.Id == CameraMessage.Status ? m.Sequence > After(at.S) ? 1ul : 0 : Sn(m.Serial)));
                    if (_b.DurationMs != 0) to.Add(m.Remaining);
                    if (m.Id != CameraMessage.Heartbeat) continue;
                    ulong newer = 0, issued = 0;
                    foreach (var o in at.Down) newer += o.Id == CameraMessage.Heartbeat && o.Sequence > m.Sequence ? 1ul : 0;
                    foreach (var o in at.LateDown) newer += o.Id == CameraMessage.Heartbeat && o.Sequence > m.Sequence ? 1ul : 0;
                    foreach (var l in of) issued += l <= m.Issued ? 1ul : 0;
                    to.Add(newer | (m.Sequence > After(at.S) ? 1ul << 40 : 0) | issued << 8 | Known(m.LiveA, of) << 16 | Known(m.LiveB, of) << 24);
                }
                to.Add(80);
            }
            static ulong Known(ulong lease, ReadOnlySpan<ulong> of) => lease == 0 ? 0 : (ulong)(of.IndexOf(lease) + 1);
            Messages(at.Down, ref h, ls);
            Messages(at.Up, ref h, ls);
            Messages(at.LateDown, ref h, ls);
            Messages(at.LateUp, ref h, ls);

            // the cameras and what the rules remember
            h.Add(L(at.Held, ls) | at.HeldOwner << 8 | at.HeldRevision << 16 | (at.HeldEnding ? 1ul << 32 : 0) | (at.Updating ? 1ul << 33 : 0) | (ulong)at.Open << 40);
            h.Add(L(at.Wanted, ls) | at.WantedOwner << 8 | at.Tokens1 << 32 | at.Tokens2 << 40);
            foreach (var l in at.Ends) h.Add(L(l, ls));
            h.Add(81);
            if (at.Aim != 0)
            {
                h.Add(L(at.Aim, ls) | at.AimOwner << 8 | (at.AimPriority == 0 ? 1ul << 32 : 0) | Age(at.AimHeard, 4000) << 40);
                if (_b.DurationMs != 0) h.Add(Age(at.AimSince, 99999));
            }
            if (at.Next != 0) h.Add(L(at.Next, ls) << 8 | at.NextOwner << 16 | (at.NextPriority == 0 ? 1ul << 32 : 0) | Age(at.NextHeard, 4000) << 40);
            if (at.UpdateSerial != 0) h.Add(Sn(at.UpdateSerial) << 8 | (at.UpdateMuted ? 1ul : 2ul));
            if (at.EndSerial != 0) h.Add(Sn(at.EndSerial) << 16 | L(at.EndLease, ls) << 8 | 3ul);
            if (at.Next != 0 || at.UpdateSerial != 0 || at.EndSerial != 0) h.Add(Age(at.WorkSince, 1000));
            foreach (var n in at.Notes) h.Add((n.Done ? 1ul : 0) | (n.Ok ? 2ul : 0) | L(n.Lease, ls) << 8 | (n.Done ? Sn(n.Serial) : 0) << 16 | (ulong)n.Reason << 48);
            h.Add(82);
            h.Add(Age(at.LinkHeard, 4000));
            foreach (var lease in ls)
                h.Add((at.Started >> (int)lease & 1) | (at.Shown >> (int)lease & 1) << 1 | (at.Dead >> (int)lease & 1) << 2 | (at.ClientEnded >> (int)lease & 1) << 3 |
                    // how long it has been let go of, while it is shown or can still be
                    (at.Withdrawn[lease] >= 0 && (lease == at.Aim || lease == at.Next || ApplyOnItsWay(lease)) ? Age(at.Withdrawn[lease], 9000) << 8 : 0));
            bool ApplyOnItsWay(ulong lease) => Array.Exists(at.Down, m => m.Lease == lease && m.Id == CameraMessage.Apply) ||
                Array.Exists(at.LateDown, m => m.Lease == lease && m.Id == CameraMessage.Apply);
            return h.Done();
        }

        private static ulong Pack(params ReadOnlySpan<int> v)
        {
            ulong p = 0;
            foreach (var x in v) p = p << 8 | (byte)x;
            return p;
        }
    }

    private struct Mix
    {
        [ThreadStatic] public static List<ulong>? Log;
        private ulong _a = 0x9E3779B97F4A7C15, _b = 0xC2B2AE3D27D4EB4F;

        public Mix() { }

        public void Add(ulong v)
        {
            Log?.Add(v);
            var hi = Math.BigMul(v ^ _a, 0xA0761D6478BD642F, out var lo);
            _a = (hi ^ lo) + 0xE7037ED1A0B428DB;
            hi = Math.BigMul((v + _b) ^ 0x8EBC6AF09C88C6E3, 0x589965CC75374CC3, out lo);
            _b = System.Numerics.BitOperations.RotateLeft(_b, 23) * 0x1D8E4E27C47D124F ^ hi ^ lo;
        }

        public readonly UInt128 Done() => new(_a ^ _a >> 29, _b ^ _b >> 31);
    }
}
