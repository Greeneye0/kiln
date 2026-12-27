// SPDX-License-Identifier: MIT
// GrappleTargets (33.x): a mod's say in the Grounding Hook's pull-target eligibility, through kiln.gameplay.grapple
// (native/core/abi/services/kiln_grapple.h). docs/kiln/services/blast-and-grapple.md, "Grapple eligibility".
//  - The native link asks one decider (this file's, through GrappleNative) about every pull-target candidate, on the
//    game's worker thread that runs the targeting; this file asks the subscriptions in order, the last explicit answer wins.
//  - A subscription is asked only about a candidate with a known player and target, whose required facts are known, and
//    only where the other side matches its registration (GrappleNet's handshake): on the authority for a player whose
//    client declared the same id, revision and facts (a host's own player: always), on a joined client when the server
//    declared them. Anything else keeps the game's answer.
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>
/// A mod's say in the Grounding Hook's pull-target eligibility: which actors a player may pull to them. The game's own
/// rule asks the player's skills (one skill for a flying enemy, another otherwise); a subscriber may accept a candidate
/// the rule refuses or reject one it accepts. The game's range, line of sight, prompt, pull, swing, input and stamina rules
/// still run on their own route. Only pull-target anchors are asked about (swing points and pull-self anchors never).
/// </summary>
/// <remarks>
/// <para>Where it runs: the game picks targets on the authority (a dedicated server, a host's server world) for every
/// player and on a game client for its own player (the prediction that shows the prompt). A subscriber is asked on both,
/// with the same facts, only where both sides declared the same registration (<see cref="Readiness"/>): the authority
/// for a player whose client runs the same mod with the same id, revision and required facts (a host's own player
/// always). For a remote player the server requires a live assignment verified by kiln.players. A joined client
/// waits for a local player and a matching reply. A client's answer never decides for the server. The authority
/// asks its own subscribers. An unmatched peer, an unknown player or target, a missing required fact or a
/// subscriber that throws keeps the game's answer.</para>
/// <para>Threads: <see cref="Subscribe"/>, <see cref="Readiness"/> and disposing a subscription: any thread. The callback
/// runs on the game's worker thread inside its targeting, possibly on several at once: it reads only its
/// <see cref="GrappleCandidate"/> (no world reads, no waiting) and returns fast.</para>
/// <para><see cref="EligibilityCapability"/> covers the native link.
/// <see cref="FlyingEnemyCapability"/> covers <see cref="GrappleCandidate.FlyingEnemy"/>.</para>
/// </remarks>
public static unsafe class GrappleTargets
{
    /// <summary>Capability row: the native link resolves on this build and is not failed (kiln-gameplay).</summary>
    public const string EligibilityCapability = "gameplay.grapple_eligibility";

    /// <summary>Capability row: <see cref="GrappleCandidate.FlyingEnemy"/> is supplied (the game's own fact for the check).</summary>
    public const string FlyingEnemyCapability = "gameplay.grapple_flying_enemy";

    /// <summary>A never-empty name of this API.</summary>
    [AnyThread]
    public static string DisplayName => "Grounding Hook pull targets";

    /// <summary>The native link resolves here and is not failed (<see cref="EligibilityCapability"/>). Any thread.</summary>
    [AnyThread]
    [CapabilityGuard(EligibilityCapability)]
    public static bool Available => Usable(World, out _);

    /// <summary>
    /// Asks <paramref name="decide"/> about every pull-target candidate whose <paramref name="requires"/> facts are known,
    /// where the other side matches this registration (see <see cref="GrappleTargets"/>). Both sides use the server's mod load
    /// order and each mod's subscription order. The last <see cref="GrappleDecision.Accept"/>
    /// or <see cref="GrappleDecision.Reject"/> wins, <see cref="GrappleDecision.Original"/> keeps the answer before it.
    /// Dispose the result to stop; the subscription also ends when the mod unloads. Any thread.
    /// </summary>
    /// <param name="id">A nonempty id within the mod, using ASCII letters, digits, '.', '_' and '-'.
    /// The handshake pairs it with the mod's id: both sides must run the same mod.</param>
    /// <param name="revision">A nonempty criteria revision in printable ASCII without spaces. Change it
    /// whenever the answer for the same candidate could change: a peer with another revision keeps the game's answer.</param>
    /// <param name="requires">The facts <paramref name="decide"/> reads. A candidate lacking one is not asked about.</param>
    /// <param name="decide">The answer for one candidate. Runs on the game's worker thread; must not read the world.</param>
    /// <exception cref="ArgumentException">A bad id, revision or facts value, or the mod already has this id.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="EligibilityCapability"/> is off here.</exception>
    /// <exception cref="ArgumentNullException">The callback is null.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    [AnyThread]
    [RequiresCapability(EligibilityCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable Subscribe(string id, string revision, GrappleFacts requires, Func<GrappleCandidate, GrappleDecision> decide)
    {
        ArgumentNullException.ThrowIfNull(decide);
        if (!ValidText(id, allowPunctuation: false))
            throw new ArgumentException("GrappleTargets.Subscribe: use a nonempty id with ASCII letters, digits, '.', '_' or '-'", nameof(id));
        if (!ValidText(revision, allowPunctuation: true))
            throw new ArgumentException("GrappleTargets.Subscribe: use a nonempty revision in printable ASCII without spaces", nameof(revision));
        if ((requires & ~AllFacts) != 0) throw new ArgumentException($"GrappleTargets.Subscribe: unknown facts 0x{(int)requires:x}", nameof(requires));
        var world = World;
        if (!Usable(world, out var why)) throw ServiceCaps.Unavailable(EligibilityCapability, why);
        var mod = ModContext.CurrentMod ?? ModContext.OwnerOf(decide) ?? ModAttribution.Calling("GrappleTargets.Subscribe", System.Reflection.Assembly.GetCallingAssembly());
        var state = mod is null ? NoMod : States.GetValue(mod, _ => new ModState());
        var sub = new Subscription(KeyOf(mod, id), id, revision, requires, decide, mod, state);
        string? linkWhy = null;
        lock (Gate)
        {
            if (mod is not null && !state.Watched)
            {
                if (!mod.TryOnRetiring(() => Retire(mod, state)))
                    throw new InvalidOperationException("GrappleTargets.Subscribe: the calling mod is unloading");
                state.Watched = true;
                mod.UnloadStarting += () => Close(state);
            }
            if (mod is { Alive: false } or { Unloading: true } || Volatile.Read(ref state.Closed) != 0)
                throw new InvalidOperationException("GrappleTargets.Subscribe: the calling mod is unloading");
            if (_subs.Any(s => s.Key == sub.Key)) throw new ArgumentException($"GrappleTargets.Subscribe: \"{id}\" is already subscribed by this mod; dispose it first", nameof(id));
            if (_subs.Length > 0 || world.SetDecider(out linkWhy))
            {
                // Installation can overlap the owner's retirement, including a reentrant teardown.
                if (!sub.Live)
                {
                    if (_subs.Length == 0) world.ClearDecider();
                    throw new InvalidOperationException("GrappleTargets.Subscribe: the calling mod is unloading");
                }
                sub.Seq = ++_seq;
                sub.LoadIndex = LoadIndexOf(mod);
                // load order (Kiln's own first), a mod's own in the order it subscribed: the same on every side that
                // loads the same mods
                Volatile.Write(ref _subs, [.. _subs.Append(sub).OrderBy(s => s.LoadIndex).ThenBy(s => s.Seq)]);
                linkWhy = null;
            }
        }
        if (linkWhy is not null)
        {
            ReportRows();  // Permanent failures lower the rows. An unchecked thread allows a later retry.
            throw ServiceCaps.Unavailable(EligibilityCapability, linkWhy);
        }
        Changed?.Invoke();
        return sub;
    }

    /// <summary>Where this mod's registration <paramref name="id"/> stands here (see <see cref="GrappleReadiness"/>):
    /// on the authority its own facts (and how many connected clients match, in the reason); on a joined client what the
    /// server declared for it. Any thread.</summary>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GrappleReadiness Readiness(string id)
    {
        var mod = ModContext.CurrentMod ?? ModAttribution.Calling("GrappleTargets.Readiness", System.Reflection.Assembly.GetCallingAssembly());
        var key = KeyOf(mod, id ?? "");
        var sub = Volatile.Read(ref _subs).FirstOrDefault(s => s.Key == key && ReferenceEquals(s.Mod, mod));
        var world = World;
        return ReadinessOf(sub, world, world.Peers, $"Grapple readiness of {(string.IsNullOrEmpty(id) ? "(no id)" : id)}");
    }

    // ---- internals ----

    internal const GrappleFacts AllFacts = GrappleFacts.FlyingEnemy;

    /// <summary>The facts this build supplies: <see cref="GrappleFacts.FlyingEnemy"/> with the link.</summary>
    internal const GrappleFacts Supplied = GrappleFacts.FlyingEnemy;

    internal sealed class ModState
    {
        public bool Watched;
        public int Closed, Inflight;
    }

    internal sealed class Subscription(string key, string id, string revision, GrappleFacts requires,
        Func<GrappleCandidate, GrappleDecision> decide, ModContext? mod, ModState state) : IDisposable
    {
        public readonly string Key = key, Id = id, Revision = revision;
        public readonly GrappleFacts Requires = requires;
        public readonly Func<GrappleCandidate, GrappleDecision> Decide = decide;
        public readonly ModContext? Mod = mod;
        public readonly ModState State = state;
        public long Seq;
        public int LoadIndex, Active = 1, Warned;

        public bool Live => Volatile.Read(ref Active) != 0 && Volatile.Read(ref State.Closed) == 0
            && Mod is not ({ Alive: false } or { Unloading: true });

        public void Dispose() => Remove(this);

        public override string ToString() => $"{Key} r{Revision} ({Requires.DisplayName()})";
    }

    internal static readonly object Gate = new();
    private static readonly ConditionalWeakTable<ModContext, ModState> States = new();
    private static readonly ModState NoMod = new();
    private static Subscription[] _subs = [];
    private static long _seq;
    [ThreadStatic] private static int _inside;

    /// <summary>A subscription came or went (GrappleNet sends the new list to the peers).</summary>
    internal static event Action? Changed;

    internal static Subscription[] Subscriptions => Volatile.Read(ref _subs);

    /// <summary>The game side (the native link, the session role and the local player); tests and Kiln.TestKit set it.</summary>
    internal static volatile IGrappleWorld? WorldOverride;

    internal static IGrappleWorld World => WorldOverride ?? NativeGrappleWorld.Instance;

    /// <summary>What the peers declared, through the world (a game: what GrappleNet published; read on workers).</summary>
    internal static GrapplePeers Peers => World.Peers;

    private static GrapplePeers _published = GrapplePeers.Empty;

    /// <summary>GrappleNet's latest snapshot (<see cref="NativeGrappleWorld.Peers"/>).</summary>
    internal static GrapplePeers Published => Volatile.Read(ref _published);

    internal static void Publish(GrapplePeers peers) => Volatile.Write(ref _published, peers);

    internal static string KeyOf(ModContext? mod, string id) => $"{mod?.Info.Id ?? "kiln"}/{id}";

    internal static bool Usable(IGrappleWorld world, out string why)
    {
        var usable = world.State is GrappleNative.StateReady or GrappleNative.StateInstalled;
        if (usable && world is NativeGrappleWorld && !Client.Available)
        {
            why = "kiln.client cannot identify the active world or its local player";
            return false;
        }
        why = usable ? "" : world.Reason;  // the reason only when it is needed (a native status copy)
        return usable;
    }

    // Kiln.Network bounds the encoded declaration. Criteria may include a full, prefixed digest.
    internal static bool ValidText(string? value, bool allowPunctuation)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var ch in value)
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' || (allowPunctuation && ch is > ' ' and < (char)127))) return false;
        return true;
    }

    private static void Remove(Subscription sub)
    {
        if (Interlocked.Exchange(ref sub.Active, 0) == 0) return;
        lock (Gate)
        {
            Volatile.Write(ref _subs, _subs.Where(s => !ReferenceEquals(s, sub)).ToArray());
            // under the lock: a Subscribe racing this one sets the decider again after this clears it, never before
            if (_subs.Length == 0) World.ClearDecider();
        }
        Changed?.Invoke();
    }

    private static int LoadIndexOf(ModContext? mod)
    {
        if (mod is null) return -1;  // Kiln's own first
        try
        {
            return Mods.Get(mod.Info.Id) is { LoadIndex: >= 0 } e ? e.LoadIndex : int.MaxValue;
        }
        catch (Exception)
        {
            return int.MaxValue;
        }
    }

    private static string? Close(ModState state)
    {
        if (Interlocked.Exchange(ref state.Closed, 1) == 0 && Subscriptions.Any(s => s.State == state))
            Changed?.Invoke();  // OnUnload can be deferred while an admitted callback drains.
        // a bounded wait for calls inside this mod's callbacks, never for our own (the host defers OnUnload while busy)
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (_inside == 0 && Volatile.Read(ref state.Inflight) != 0 && timer.ElapsedMilliseconds < 2) Thread.Yield();
        var inside = Volatile.Read(ref state.Inflight);
        return inside == 0 ? null : $"kiln.gameplay.grapple: {inside} call(s) still inside GrappleTargets callbacks";
    }

    private static void Retire(ModContext mod, ModState state)
    {
        Interlocked.Exchange(ref state.Closed, 1);
        // Serialize the snapshot with first-link publication. Never miss an in-progress Subscribe.
        Subscription[] retiring;
        lock (Gate) retiring = _subs;
        foreach (var sub in retiring)
            if (ReferenceEquals(sub.Mod, mod)) Remove(sub);
    }

    /// <summary>The answer for one candidate: the native link's question, on the game's worker thread. Never throws.</summary>
    internal static GrappleDecision Decide(EntityId player, EntityId target, bool original, bool flyingEnemy) =>
        Decide(player, target, original, flyingEnemy, out _);

    internal static GrappleDecision Decide(EntityId player, EntityId target, bool original, bool flyingEnemy, out bool fault,
        IGrappleWorld? expected = null, nint? nativeLink = null)
    {
        fault = false;
        var subs = Volatile.Read(ref _subs);
        // Read the list first so an old link cannot pass validation and then pick up its successor's list.
        if (nativeLink is { } link && !NativeGrappleWorld.Instance.CurrentLink(link)) return GrappleDecision.Original;
        if (subs.Length == 0 || !player.IsPlayer || target.IsNone) return GrappleDecision.Original;  // unknown identity: the game's
        var world = World;
        if ((expected is not null && !ReferenceEquals(expected, world)) || !world.DispatchEnabled) return GrappleDecision.Original;
        var role = world.Role;
        var local = world.LocalPlayer;
        var peers = world.Peers;
        GrappleCandidate? candidate = null;
        var running = GrappleDecision.Original;
        // A joined client may load the same mods in a different order. The declaration preserves the
        // authority's order. Never let a client's list reorder the server's own subscriptions.
        if (role == ClientState.Remote) peers = peers.ForLocal(local);
        var order = role == ClientState.Remote ? peers.Server : null;
        if (role == ClientState.Remote && (order is null || player != local)) return GrappleDecision.Original;
        for (var i = 0; i < (order?.Length ?? subs.Length); ++i)
        {
            var sub = order is null ? subs[i] : FindMatch(subs, order[i]);
            if (sub is null || !sub.Live || (sub.Requires & Supplied) != sub.Requires) continue;
            // A previous callback may have outlived the connection or the local assignment.
            // Never let its captured order stand in for a live acknowledgement.
            if (order is not null)
            {
                var current = world.LocalPlayer;
                if (peers.ForLocal(current).Server is null || current != player) return GrappleDecision.Original;
            }
            if (order is null ? !Allowed(sub, player, role, local, peers) : !peers.Acknowledged(sub)) continue;
            candidate ??= new GrappleCandidate(player, target, original, HasPullAnchor: true, FlyingEnemy: flyingEnemy, DisplayName: "");
            if (Call(sub, candidate) is not { } answer)
            {
                fault = true;
                return GrappleDecision.Original;
            }
            if (answer is GrappleDecision.Accept or GrappleDecision.Reject) running = answer;
        }
        return running;
    }

    private static Subscription? FindMatch(Subscription[] subs, GrappleReg reg)
    {
        foreach (var sub in subs)
            if (GrapplePeers.Matches(reg, sub)) return sub;
        return null;
    }

    /// <summary>The handshake's rule for one subscription and player: see <see cref="GrappleTargets"/>.</summary>
    internal static bool Allowed(Subscription sub, EntityId player, ClientState role, EntityId local, GrapplePeers peers) => role switch
    {
        ClientState.DedicatedServer => peers.PeerMatches(player.Value, sub),
        ClientState.Hosting => (!local.IsNone && player == local) || peers.PeerMatches(player.Value, sub),
        ClientState.Remote => player == local && peers.ServerMatches(sub),
        _ => false,
    };

    private static GrappleDecision? Call(Subscription sub, GrappleCandidate candidate)
    {
        var state = sub.State;
        Interlocked.Increment(ref state.Inflight);
        var outer = ModAttribution.Capture();
        try
        {
            if (!sub.Live)
                return GrappleDecision.Original;
            using var admission = ModAttribution.Admit(sub.Mod);
            if (admission.Refused) return GrappleDecision.Original;
            outer.SwitchTo(sub.Mod);
            _inside++;
            try
            {
                var answer = sub.Decide(candidate);
                return answer is GrappleDecision.Accept or GrappleDecision.Reject ? answer : GrappleDecision.Original;
            }
            catch (Exception error)
            {
                if (Interlocked.Exchange(ref sub.Warned, 1) == 0)
                {
                    try
                    {
                        Backend.Current.Log(sub.Mod?.Owner ?? 0, LogLevel.Error,
                            $"gameplay: GrappleTargets \"{sub.Id}\" threw {error.GetType().Name}: {error.Message}; that candidate keeps the game's answer");
                    }
                    catch (Exception) { } // Even an exception's Message getter can throw. Keep the candidate unchanged.
                }
                return null;
            }
            finally { _inside--; }
        }
        finally
        {
            outer.Restore();
            Interlocked.Decrement(ref state.Inflight);
        }
    }

    internal static GrappleReadiness ReadinessOf(Subscription? sub, IGrappleWorld world, GrapplePeers peers, string name)
    {
        if (sub is null || !sub.Live)
            return new GrappleReadiness(GrappleFacts.None, GrappleFacts.None, GrappleFacts.None, "No live subscription of this id in this mod", name);
        var req = sub.Requires;
        var usable = Usable(world, out var why);
        var local = usable ? req & Supplied : GrappleFacts.None;
        var missing = req & ~local;
        var missingText = missing == GrappleFacts.None ? "" : $"; not supplied here: {missing.DisplayName()} (the game's answer stays)";
        switch (world.Role)
        {
            case ClientState.DedicatedServer:
            case ClientState.Hosting:
            {
                var (matched, total) = peers.CountMatches(sub);
                var who = world.Role == ClientState.Hosting ? "the host's own player, and joined players whose clients match" : "players whose clients match";
                var reason = !usable ? why
                    : missing != GrappleFacts.None ? $"Authority{missingText}"
                    : $"Authority: asked for {who} ({matched} of {total} connected client(s) match)";
                return new GrappleReadiness(local, local, local, reason, name) { Ready = usable && missing == GrappleFacts.None };
            }
            case ClientState.Remote:
            {
                peers = peers.ForLocal(world.LocalPlayer);
                var server = peers.ServerDeclared(sub);
                // the facts the server supplies for the same registration (same revision and requirement), else none
                var authority = server is { } s && s.Revision == sub.Revision && s.Requires == (int)req
                    ? req & (GrappleFacts)s.Supplied
                    : GrappleFacts.None;
                var matched = peers.Acknowledged(sub) ? local & authority : GrappleFacts.None;
                var ready = usable && world.LocalPlayer.IsPlayer && missing == GrappleFacts.None && peers.ServerMatches(sub);
                var reason = !usable ? why
                    : missing != GrappleFacts.None ? $"Joined client{missingText}"
                    : !world.LocalPlayer.IsPlayer ? "Joined client: waiting for the local player"
                    : ready ? "Joined client: matched with the server; the prediction asks this subscriber"
                    : server is null ? "Joined client: the server declared no registration of this id (no Kiln, no kiln:grapple, not this mod, or its link is off): the game's answer stays"
                    : server.Revision != sub.Revision ? $"Joined client: the server runs revision \"{server.Revision}\" of it (here \"{sub.Revision}\"): the game's answer stays"
                    : server.Requires != (int)req ? $"Joined client: the server requires {((GrappleFacts)server.Requires).DisplayName()} (here {req.DisplayName()}): the game's answer stays"
                    : !peers.Acknowledged(sub) ? "Joined client: waiting for the server to acknowledge this rule"
                    : $"Joined client: the server lacks {(req & ~(GrappleFacts)server.Supplied).DisplayName()}: the game's answer stays";
                return new GrappleReadiness(local, authority, matched, reason, name) { Ready = ready };
            }
            default:
                return new GrappleReadiness(local, GrappleFacts.None, GrappleFacts.None,
                    usable ? "No world runs: the subscription is kept and matched when one starts" : why, name);
        }
    }

    /// <summary>Report the eligibility and flying enemy rows when the registry or native binding changes.</summary>
    internal static readonly ServiceCapRows Rows = new(GrappleNative.Name, ReportRows);

    /// <summary>Kiln.Gameplay's start (GameplayStartup): the rows before a mod asks, and the handshake's channel.</summary>
    internal static void Start()
    {
        Rows.Ensure();
        GrappleNet.Start();
    }

    /// <summary>Reports the rows now.</summary>
    internal static void ReportRows()
    {
        var world = World;
        var usable = Usable(world, out var why);
        var failed = world.State == GrappleNative.StateFailed;
        var missing = world.State == GrappleNative.StateNoTable;
        var reason = missing ? CapabilityReason.ServiceOlder : failed ? CapabilityReason.Faulted : CapabilityReason.SymbolMissing;
        ServiceCaps.Static(EligibilityCapability, usable, reason, why, GrappleNative.Name, "kiln.client");
        ServiceCaps.Static(FlyingEnemyCapability, usable, reason, why, EligibilityCapability);
    }
}
