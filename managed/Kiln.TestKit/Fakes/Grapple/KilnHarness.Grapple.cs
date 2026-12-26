// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessGrapple? _grapple;

    /// <summary>The scripted world behind <c>GrappleTargets</c> in this harness (since 0.2.0-dev.33.3 in the kit): whether the
    /// game's pull-target check is linked, what runs (a host by default), the connected peers, and
    /// <see cref="HarnessGrapple.Offer"/> to ask about a candidate as the game would.</summary>
    public HarnessGrapple Grapple => _grapple ??= new HarnessGrapple(this);
}

/// <summary>
/// The scripted world of a harness behind <c>GrappleTargets</c> (<see cref="KilnHarness.Grapple"/>).
/// <c>GrappleTargets.Subscribe</c>, <c>Readiness</c> and the subscriptions' order, faults, facts and handshake rule run
/// on it as in a game. Defaults: linked; this process hosts (<see cref="ClientState.Hosting"/>) with its own player 1, so
/// a subscription is asked about that player without any peer.
/// </summary>
/// <remarks><b>Not modelled.</b> The game's targeting itself (range, line of sight, the prompt, the pull and swing), the
/// network (a peer here declares at once) and the game's skill rule: <see cref="Offer"/> takes the game's answer as an
/// argument. The harness's subscriptions end with it.</remarks>
public sealed class HarnessGrapple
{
    private readonly KilnHarness _harness;

    internal HarnessGrapple(KilnHarness harness) => _harness = harness;

    private GrappleFakeState State => KitFakes.State<GrappleFakeState>(_harness);

    /// <summary>A name for logs, never null or empty.</summary>
    public string DisplayName => "Grounding Hook pull targets (test kit)";

    /// <summary>The game's pull-target check resolves here (row <c>gameplay.grapple_eligibility</c>). False:
    /// <c>GrappleTargets.Available</c> is false and <c>Subscribe</c> throws <c>KilnUnavailableException</c>; a connected
    /// peer then sees no registration of this side. Default true.</summary>
    public bool Linked
    {
        get { lock (State.Lock) return State.Linked; }
        set
        {
            lock (State.Lock) State.Linked = value;
            if (GrappleTargets.WorldOverride is GrappleFake.World w && ReferenceEquals(w.Harness, _harness))
                GrappleTargets.ReportRows();
        }
    }

    /// <summary>What runs: <see cref="ClientState.Hosting"/> (default), <see cref="ClientState.DedicatedServer"/>,
    /// <see cref="ClientState.Remote"/> (a joined client) or <see cref="ClientState.Menu"/> (no world: nobody is asked).
    /// Changing roles clears client and server matches.</summary>
    public ClientState Role
    {
        get { lock (State.Lock) return State.Role; }
        set
        {
            var state = State;
            lock (state.Lock)
            {
                if (state.Role == value) return;
                state.Role = value;
                state.ServerMatches = false;
                state.Clients.Clear();
            }
        }
    }

    /// <summary>This client's own player while hosting or joined (default player 1). A host's subscriptions are asked about
    /// it without a peer. A joined client predicts only for it and needs a new match after reassignment.</summary>
    public EntityId LocalPlayer
    {
        get { lock (State.Lock) return State.LocalPlayer; }
        set
        {
            var state = State;
            lock (state.Lock)
            {
                if (state.Role == ClientState.Remote && state.LocalPlayer.IsPlayer && state.LocalPlayer != value)
                    state.ServerMatches = false;
                state.LocalPlayer = value;
            }
        }
    }

    /// <summary>While joined (<see cref="ClientState.Remote"/>): the server declares this side's registrations (the same
    /// mods, revisions and facts). False (default): it declares none (a server without Kiln or without the mod), so the
    /// prediction keeps the game's answer.</summary>
    public bool ServerMatches
    {
        get { lock (State.Lock) return State.ServerMatches; }
        set { lock (State.Lock) State.ServerMatches = value; }
    }

    /// <summary>On the authority (hosting or a dedicated server): a client connects as <paramref name="player"/>. With
    /// <paramref name="sameMods"/> it declares this side's registrations as they are at every offer (a Kiln client with
    /// the same mods); without, none (a vanilla client, or one without the mod or with another revision). Again for the
    /// same player: replaces it.</summary>
    /// <exception cref="ArgumentException"><paramref name="player"/> is outside the game's player id range.</exception>
    public void ConnectClient(EntityId player, bool sameMods = true)
    {
        if (!player.IsPlayer) throw new ArgumentException("a client needs a player", nameof(player));
        lock (State.Lock)
        {
            State.Clients[player.Value] = sameMods;
            State.Sessions[player.Value] = ++State.Serial;
        }
    }

    /// <summary>The client of <paramref name="player"/> leaves. False when none was connected.</summary>
    public bool DisconnectClient(EntityId player)
    {
        lock (State.Lock) return State.Clients.Remove(player.Value);
    }

    /// <summary>Asks about one pull-target candidate as the game's link would, on the calling thread: the answer of the
    /// subscriptions (<see cref="GrappleDecision.Original"/>: the game's answer, <paramref name="original"/>, stands).</summary>
    /// <param name="player">The player the game picks a target for.</param>
    /// <param name="target">The candidate actor.</param>
    /// <param name="original">The game's own answer (its skill rule).</param>
    /// <param name="flyingEnemy">The game sees a flying enemy (<c>GrappleCandidate.FlyingEnemy</c> true).</param>
    /// <exception cref="ObjectDisposedException">This harness has ended.</exception>
    public GrappleDecision Offer(EntityId player, EntityId target, bool original = false, bool flyingEnemy = false)
    {
        if (GrappleTargets.WorldOverride is not GrappleFake.World world || !ReferenceEquals(world.Harness, _harness))
            throw new ObjectDisposedException(nameof(KilnHarness));
        lock (State.Lock) State.Offers++;
        return GrappleTargets.Decide(player, target, original, flyingEnemy, out _, world);
    }

    /// <summary>Whether the game would treat <paramref name="target"/> as a pull target for <paramref name="player"/>
    /// after the subscriptions (<see cref="Offer"/>, then the game's own answer where it stands).</summary>
    /// <exception cref="ObjectDisposedException">This harness has ended.</exception>
    public bool Eligible(EntityId player, EntityId target, bool original = false, bool flyingEnemy = false) =>
        Offer(player, target, original, flyingEnemy) switch
        {
            GrappleDecision.Accept => true,
            GrappleDecision.Reject => false,
            _ => original,
        };

    /// <summary>Script a body root, or its named joint or slot, with identity rotation. While a point runs, a body that is
    /// there already goes to <paramref name="at"/> during the next step's movement, as in the game. A different serial
    /// replaces the body at once. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <param name="body">The body.</param>
    /// <param name="at">Where the root, joint or slot is.</param>
    /// <param name="joint">The name for <c>OfferOrigin.Joint</c> or <c>RideSlot</c>, or null for the root.</param>
    /// <param name="live">False: the body's animation doesn't place that joint now (<c>GrappleAnchor.Live</c>).</param>
    public void Body(EntityRef body, WorldPosition at, string? joint = null, bool live = true) => _harness.Run(() =>
    {
        var goes = GrappleAnchors.Running && State.Bodies.TryGetValue(body.Id, out var old) && old.Body == body && old.Joint == joint;
        State.Bodies[body.Id] = new(body, joint, goes ? State.Bodies[body.Id].At : at, at, live);
    });

    /// <summary>Take hold if this player can reach and use the point. The next step delivers Held. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public bool Hold(GrappleAnchor anchor, EntityId player, WorldPosition feet) => _harness.Run(() =>
    {
        var session = GrappleAnchors.World.Session(player);
        if (!anchor.Allows(player, session, feet) || State.Pulls.ContainsKey(player)) return false;
        State.Pulls[player] = (anchor.Id, new(player, session, feet, null));
        return true;
    });

    /// <summary>Script the game's next feet or interruption. The real service decides arrival on the next step. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public void Pull(EntityId player, WorldPosition feet, GrappleChangeKind? end = null) => _harness.Run(() =>
    {
        if (end is GrappleChangeKind.Held or GrappleChangeKind.Arrived)
            throw new ArgumentException("Use Hold or move the player to the point.", nameof(end));
        var (id, shot) = State.Pulls[player];
        State.Pulls[player] = (id, shot with { Feet = feet, End = end });
    });

    /// <summary>How many candidates <see cref="Offer"/> and <see cref="Eligible"/> asked about in this harness.</summary>
    public int Offers
    {
        get { lock (State.Lock) return State.Offers; }
    }
}
