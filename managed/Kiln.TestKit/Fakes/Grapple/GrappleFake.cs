// SPDX-License-Identifier: MIT
// The kit's fake behind GrappleTargets (Kiln.Gameplay, since 33.x in the kit). GrappleTargets reaches the game through one
// internal seam (GrappleTargets.WorldOverride, an IGrappleWorld: the native link, the session role, the local player and
// what the peers declared); this fake puts a scripted world of the running harness behind it, so the library's own code
// runs offline: Subscribe's checks, the order, the last explicit answer, faults, facts, the handshake's rule per role,
// readiness and unload.
namespace Kiln.TestKit;

/// <summary>One harness's Grounding Hook world: the link, the role, the local player and the connected peers.</summary>
internal sealed class GrappleFakeState
{
    public readonly object Lock = new();
    public bool Linked = true, ServerMatches;
    public ClientState Role = ClientState.Hosting;
    public EntityId LocalPlayer = new(1);
    public readonly Dictionary<uint, bool> Clients = new();
    public int Offers;
}

internal sealed class GrappleFake : IKitFake
{
    /// <summary>The native service GrappleTargets links through.</summary>
    public string Service => "kiln.gameplay.grapple";

    public void Register() { }

    public void Start(KilnHarness harness)
    {
        GrappleTargets.WorldOverride = new World(harness, KitFakes.State<GrappleFakeState>(harness));
        GrappleTargets.ReportRows();
    }

    public void BeforeStep(KilnHarness harness, ulong step) { }

    public void End(KilnHarness harness)
    {
        if (GrappleTargets.WorldOverride is not World w || !ReferenceEquals(w.Harness, harness)) return;
        foreach (var sub in GrappleTargets.Subscriptions) sub.Dispose();  // a harness's subscriptions end with it
        GrappleTargets.WorldOverride = null;
    }

    public void AddCoverage(List<CoverageRow> rows) =>
        rows.Add(new CoverageRow("GrappleTargets", CoverageKind.RecordingFake, [Service, GrappleTargets.EligibilityCapability, GrappleTargets.FlyingEnemyCapability],
            "GrappleTargets' own code on a scripted world (KilnHarness.Grapple): Subscribe's checks, load order and the last explicit " +
            "answer, a fault or a missing fact keeping the game's answer, the handshake's rule per role (a host's own player, matched or " +
            "unmatched clients, a joined client's server), readiness and unload; Offer asks as the game's link would. Not modelled: the " +
            "game's targeting itself (range, line of sight, the prompt, the pull), the network and the game's skill rule (Offer takes its answer)."));

    internal sealed class World(KilnHarness harness, GrappleFakeState s) : IGrappleWorld
    {
        public KilnHarness Harness => harness;

        public int State
        {
            get { lock (s.Lock) return s.Linked ? GrappleNative.StateReady : GrappleNative.StateUnbound; }
        }

        public string Reason
        {
            get
            {
                lock (s.Lock)
                    return s.Linked
                        ? "the Grounding Hook's pull-target check resolves (test kit)"
                        : "sigdb gameplay.grapple_pull_check does not resolve (test kit: KilnHarness.Grapple.Linked is false)";
            }
        }

        public bool SetDecider(out string why)
        {
            why = Reason;
            lock (s.Lock) return s.Linked;
        }

        public void ClearDecider() { }

        public ClientState Role
        {
            get { lock (s.Lock) return s.Role; }
        }

        public EntityId LocalPlayer
        {
            get { lock (s.Lock) return s.Role is ClientState.Hosting or ClientState.Remote ? s.LocalPlayer : EntityId.None; }
        }

        // What a peer with the same mods declares: this side's declaration as it is now.
        public GrapplePeers Peers
        {
            get
            {
                var mine = GrappleNet.Declaration(1, 1).Regs;
                lock (s.Lock)
                {
                    var authority = s.Role is ClientState.DedicatedServer or ClientState.Hosting;
                    var byPlayer = authority ? s.Clients.ToDictionary(c => c.Key, c => c.Value ? mine : []) : new Dictionary<uint, GrappleReg[]>();
                    return new GrapplePeers(byPlayer, authority ? s.Clients.Count : 0, s.Role == ClientState.Remote && s.ServerMatches ? mine : null);
                }
            }
        }
    }
}
