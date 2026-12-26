// SPDX-License-Identifier: MIT
// kiln:rules: the server tells each Kiln player's game its own rules for the client-side hooks (the fly-mode gate and
// the glider in the prediction world, the build cursor). Opened by Kiln itself on both sides (not by a mod), not required: a client
// without it joins as before and gets only the server-side rules.
//
// Messages (channel v4; additions never change the version, which must match exactly): 0 RulesMsg to the client
// (dev.24 appends the glider steering limit; an older client reads the fields it knows, NetChannel ignores the rest),
// 1 FlightCapability to the server, 2 ClientHooks to the server (since dev.24: the predicted hooks this game has; an
// older server has no handler for it and drops it unread; dev.27 adds the NoClip hook's bit, which an older server
// ignores and an older game never sets). 0.2.0-dev.31.33 appends the skill cost factor and the server's count of the
// player's paid record to message 0 (an older server's message ends before them: the game's price, nothing paid).
// 0.2.0-dev.32.2 appends the viewer's compass, nameplate and near distances; missing / invalid fields keep vanilla.
// 0.2.0-dev.32.12 appends the fall speed to message 0 (an older server's message ends before it: the game's fall, 1) and
// the fall-speed hook's bit to message 2 (an older server ignores it; an older game never sets it).
// dev.32.14 appends the active-altar placement flags to message 0.
// 0.2.0-dev.32.17 (ProtectedTeleport) appends the protected teleport's id to message 0 (0: none; the altar flags are then
// written too, to keep the place), adds the landing read's bit to message 2 (this game reports its landing) and message 3,
// LandingReport, to the server: what the player's own game reads of its protection and its ground while a protected
// teleport runs. An older server drops message 3 unread and ignores the bit; an older game never sends either.
// 0.2.0-dev.32.37 (the flight key) adds the flight key's hook bit to message 2 (this game's flight reads KILN_RULES_FLIGHT_KEY
// and FLIGHT_ON) and message 4, FlightInput, to the server: the player's take-off pick (Settings > Kiln > Character flight)
// and whether their flight key has flight on. An older server drops message 4 unread and ignores the bit (its players take
// off by jumping); an older game never sends either.
// 1.0 adds message 5, the player's travel grants, to the client (RulesTravel.cs). An older game drops it unread; an older
// server never sends it.
// 0.2.0-dev.33.23 appends the flight's vertical speed and sprint factor to message 0 (written only when one is not the
// default 8 m/s, x2.5; the altar flags and the protected teleport's id are then written too, to keep their places; an older
// message ends before them: 8 and 2.5) and a second word to message 2, the game's features (FeatureFlightSpeeds: its
// flight reads them). An older server reads the first word only; an older game never sends the second (none).
// 1.0 appends the jumps in the air and their speed to message 0 (written only when a rule has them; the fields before them
// are then written too, to keep their places; an older message ends before them: none, the game's own double jump) and the
// feature bit FeatureAirJumps to message 2 (this game has the jump's hooks). A server sends neither to a game that did not
// confirm them. The updrafts per flight follow the jumps the same way (feature bit FeatureUpdrafts), then the glide's
// shape: lowest speed, dive thrust, dive speed, pull-up factor (feature bit FeatureGlideShape). NoLandingRoll is a bit of
// message 0's flags sent only to a game that confirmed FeatureLandingRoll.
// The turn factor and options follow the pull-up factor. Only GlideTurnBackSet adds a final Back
// factor. A joined game confirms turning and held dive independently with FeatureGlideTurn and FeatureGlideDive.
// FeatureAirCurrents permits timed edits (6) to that game. It confirms its active prediction stage and reports
// per-clock contributions (7) for that session. No air enters the server movement step before this confirmation.
namespace Kiln;

internal static unsafe class RulesNet
{
    private const ushort MsgRules = 0;
    internal const ushort MsgClientHooks = 2;
    internal const string ChannelVersion = "4";  // character flight needs matching prediction hooks, including on older Kiln clients
    private static readonly object Lock = new();
    private static NetChannel? _channel;
    internal static NetChannel? AirChannel => _channel;
    internal static bool AirAvailable;
    internal const uint FeatureAirCurrents = 0x80;  // kiln-game-value: not a game value: Kiln's own kiln:rules wire bit
    private static readonly Dictionary<NetPeer, bool> AirPeers = [];

    internal static AirSupport AirSupportOf(NetPeer? peer)
    {
        if (peer is null || peer.State == NetPeerState.Connecting) return AirSupport.Pending;
        if (peer.State != NetPeerState.Ready || !peer.HasChannel(Rules.ChannelName)) return AirSupport.Unavailable;
        lock (Lock) return !AirPeers.TryGetValue(peer, out var has) ? AirSupport.Pending :
            has ? AirSupport.Ready : AirSupport.Unavailable;
    }
    private static RulesNativePart _local = RulesNativePart.Default;
    private readonly record struct FlightCapability(bool Enabled);
    private static readonly HashSet<NetPeer> FlightPeers = new();
    private static bool? _flightSent;

    /// <summary>The client's own kiln.rules hooks its prediction applies (KILN_RULES_HOOK_* bits; the server reads
    /// <see cref="RulesNative.HookGlideSteer"/>, since dev.27 <see cref="RulesNative.HookNoClip"/> and since dev.32.12
    /// <see cref="RulesNative.HookFallSpeed"/>), and since 0.2.0-dev.33.23 what else its game does (Feature* bits: the
    /// status's 32 hook bits are all taken).</summary>
    internal readonly record struct ClientHooks(uint Hooks, uint Features = 0);

    /// <summary>Message 2's second word (since 0.2.0-dev.33.23): this game's flight reads the vertical speed and sprint
    /// factor of message 0 (KilnRulesPlayer.flight_vertical_speed and flight_vertical_sprint). Sent with the flight hook.</summary>
    internal const uint FeatureFlightSpeeds = 0x1;  // kiln-game-value: not a game value: Kiln's own kiln:rules wire bit (message 2's features word)
    private static readonly HashSet<NetPeer> FlightSpeedPeers = new();  // since 0.2.0-dev.33.23: games whose flight reads the speeds
    /// <summary>Message 2's second word (since 1.0): this game has the hooks of a jump in the air (KILN_RULES_HOOK2_AIR_JUMPS).</summary>
    internal const uint FeatureAirJumps = 0x2;  // kiln-game-value: not a game value: Kiln's own kiln:rules wire bit (message 2's features word)
    private static readonly HashSet<NetPeer> AirJumpPeers = new();  // since 1.0: games that predict a jump in the air
    /// <summary>Message 2's second word (since 1.0): this game has the updraft's hooks (KILN_RULES_HOOK2_UPDRAFTS).</summary>
    internal const uint FeatureUpdrafts = 0x4;  // kiln-game-value: not a game value: Kiln's own kiln:rules wire bit (message 2's features word)
    private static readonly HashSet<NetPeer> UpdraftPeers = new();  // since 1.0: games that predict a rule's updrafts
    /// <summary>Message 2's second word (since 1.0): this game has the landing roll's hooks (KILN_RULES_HOOK2_LANDING_ROLL).</summary>
    internal const uint FeatureLandingRoll = 0x8;  // kiln-game-value: not a game value: Kiln's own kiln:rules wire bit (message 2's features word)
    private static readonly HashSet<NetPeer> LandingRollPeers = new();  // since 1.0: games that leave out a landing's roll
    /// <summary>Message 2's second word (since 1.0): this game's glide reads the boost's shape (with KILN_RULES_HOOK_GLIDE).</summary>
    internal const uint FeatureGlideShape = 0x10;  // kiln-game-value: not a game value: Kiln's own kiln:rules wire bit (message 2's features word)
    private static readonly HashSet<NetPeer> GlideShapePeers = new();  // since 1.0: games that fly the boost's shape
    /// <summary>Message 2's second word (since 1.0): this game has the glider's turn hook (KILN_RULES_HOOK2_GLIDE_TURN).</summary>
    internal const uint FeatureGlideTurn = 0x20;  // kiln-game-value: not a game value: Kiln's own kiln:rules wire bit (message 2's features word)
    private static readonly HashSet<NetPeer> GlideTurnPeers = new();  // since 1.0: games that turn by a rule's factor
    /// <summary>Message 2's second word (since 1.0): this game has the held dive's hook (KILN_RULES_HOOK2_GLIDE_DIVE).</summary>
    internal const uint FeatureGlideDive = 0x40;  // kiln-game-value: not a game value: Kiln's own kiln:rules wire bit (message 2's features word)
    private static readonly HashSet<NetPeer> GlideDivePeers = new();  // since 1.0: games that dive on a held forward by a rule
    internal const uint PredictedHooks = RulesNative.HookGlideSteer | RulesNative.HookNoClip | RulesNative.HookFallSpeed |
        RulesNative.HookLanding |  // since 0.2.0-dev.32.17: not predicted, but this game reports its landing (message 3)
        RulesNative.HookFlightKey |  // since 0.2.0-dev.32.37: this game's flight reads the flight key's bits
        RulesNative.HookFlightPose;  // since 0.2.0-dev.32.38: this game can show Levitate
    private static readonly HashSet<NetPeer> LevitatePeers = new();
    private static readonly HashSet<NetPeer> SteerPeers = new();
    private static readonly HashSet<NetPeer> NoClipPeers = new();  // since dev.27: games that confirmed the collision hook
    private static readonly HashSet<NetPeer> FallPeers = new();  // since dev.32.12: games that confirmed the fall-speed hook
    internal const ushort MsgLandingReport = 3;
    private static readonly HashSet<NetPeer> LandingPeers = new();  // since dev.32.17: games that report their landing
    private static readonly Dictionary<NetPeer, LandingReport> Reports = new();  // each such game's last report
    internal const ushort MsgFlightInput = 4;
    private static readonly HashSet<NetPeer> FlightKeyPeers = new();  // since dev.32.37: games whose flight reads the flight key
    private static readonly Dictionary<NetPeer, FlightInput> Inputs = new();  // each such game's last FlightInput
    private static FlightInput _hostInput;     // a hosting game's own player: set in this process, no message
    private static FlightInput _localInput;    // this game's flight key (client), as FlightKeys last set it
    private static FlightInput? _inputSent;

    /// <summary>Message 4 (since 0.2.0-dev.32.37): the player's take-off pick and whether their flight key has flight on.
    /// The server's rules still decide whether there is a flight at all (RulesRuntime.WithFlightKey).</summary>
    internal readonly record struct FlightInput(CharacterFlightTakeoff Takeoff, bool On);

    internal static void WriteFlightInput(FlightInput m, NetWriter w) => w.Byte((byte)m.Takeoff).Bool(m.On);

    // An unknown take-off (a later Kiln's) reads as Jump. On is kept whatever the pick: a server's rule set may ask for the
    // flight key for a player who picked Jump (RulesRuntime.WithFlightKey reads On only where the flight key is in effect).
    internal static FlightInput ReadFlightInput(ref NetReader r)
    {
        var t = (CharacterFlightTakeoff)r.Byte();
        var on = r.Bool();
        return new(Enum.IsDefined(t) ? t : CharacterFlightTakeoff.Jump, on);
    }

    /// <summary>The player's game flies at the vertical speed and sprint factor message 0 carries (since 0.2.0-dev.33.23).</summary>
    internal static bool FlightSpeedsReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && FlightSpeedPeers.Contains(peer);
    }

    /// <summary>The player's game jumps in the air as message 0 says (since 1.0).</summary>
    internal static bool AirJumpsReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && AirJumpPeers.Contains(peer);
    }

    /// <summary>The player's game gives updrafts as message 0 says (since 1.0).</summary>
    internal static bool UpdraftsReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && UpdraftPeers.Contains(peer);
    }

    /// <summary>The player's game flies the boost's shape as message 0 says (since 1.0).</summary>
    internal static bool GlideShapeReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && GlideShapePeers.Contains(peer);
    }

    /// <summary>The player's game turns its glider by message 0's factor (since 1.0).</summary>
    internal static bool GlideTurnReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && GlideTurnPeers.Contains(peer);
    }

    /// <summary>The player's game dives on a held forward where message 0 says so (since 1.0).</summary>
    internal static bool GlideDiveReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && GlideDivePeers.Contains(peer);
    }

    /// <summary>The player's game leaves out the landing roll as message 0 says (since 1.0).</summary>
    internal static bool LandingRollReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && LandingRollPeers.Contains(peer);
    }

    internal static bool LevitateReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && LevitatePeers.Contains(peer);
    }

    internal static bool FlightKeyReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && FlightKeyPeers.Contains(peer);
    }

    /// <summary>Server: the player's take-off pick and flight key (default: Jump, off). Their game's last message 4, or
    /// for a hosting game's own player what it set here; tests set <see cref="InputProbe"/>.</summary>
    internal static FlightInput FlightInputOf(EntityId player)
    {
        if (InputProbe is { } probe) return probe(player);
        try
        {
            if (Client.IsHosting && Client.LocalPlayer == player) lock (Lock) return _hostInput;
        }
        catch (Exception)
        {
            // no kiln.client: a dedicated server
        }
        if (!Network.Available) return default;
        var peer = Network.PeerOf(player);
        lock (Lock) return peer is { State: NetPeerState.Ready } && FlightKeyPeers.Contains(peer) && Inputs.TryGetValue(peer, out var i) ? i : default;
    }

    /// <summary>Tests: replaces <see cref="FlightInputOf"/>.</summary>
    internal static Func<EntityId, FlightInput>? InputProbe;

    internal static void FlightInputFrom(NetPeer peer, FlightInput input)
    {
        lock (Lock)
        {
            if (peer.State != NetPeerState.Ready) return;
            if (Inputs.TryGetValue(peer, out var was) && was == input) return;
            Inputs[peer] = input;
        }
        RulesRuntime.Dirty();
    }

    /// <summary>Client: this game's take-off pick and flight key changed (FlightKeys). Sent to the server on the next
    /// client tick (again after every join); a hosting game's own player takes it at once.</summary>
    internal static void SetLocalInput(FlightInput input)
    {
        bool hosting;
        try
        {
            hosting = Client.IsHosting;
        }
        catch (Exception)
        {
            hosting = false;
        }
        lock (Lock)
        {
            if (_localInput == input && (!hosting || _hostInput == input)) return;
            _localInput = input;
            if (hosting) _hostInput = input;
        }
        if (hosting) RulesRuntime.Dirty();
    }

    private static void ClientInput(in TickInfo _)
    {
        try
        {
            if (Client.IsHosting) return;
            FlightInput now;
            lock (Lock) now = _localInput;
            if (_inputSent != now && _channel?.SendToServer(now) == true) _inputSent = now;
        }
        catch (Exception) { } // no client world or channel yet; retry next client tick
    }
    private static LandingReport? _hostReport;  // a hosting game's own player: read in this process, no message
    private static LandingReport? _landingSent;
    private static uint _landingTeleports;
    private static uint _readySteps;
    private static ClientHooks? _hooksSent;
    private static uint _clientHooks;  // this game's hooks as ClientFlight last read them (client tick)
    private static uint _clientHooks2;

    internal static bool NoClipReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && NoClipPeers.Contains(peer);
    }

    internal static bool SteerReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && SteerPeers.Contains(peer);
    }

    internal static bool FallReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && FallPeers.Contains(peer);
    }

    /// <summary>The player's game reports its landing (message 3; since 0.2.0-dev.32.17).</summary>
    internal static bool LandingReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && LandingPeers.Contains(peer);
    }

    /// <summary>The last landing report of the player's game (a remote one), or null.</summary>
    internal static LandingReport? ReportOf(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && LandingPeers.Contains(peer) && Reports.TryGetValue(peer, out var r) ? r : null;
    }

    /// <summary>The hosting game's report for its own player (read in this process), or null.</summary>
    internal static LandingReport? HostReport
    {
        get { lock (Lock) return _hostReport; }
    }

    internal static void LandingReportOf(NetPeer peer, LandingReport report)
    {
        lock (Lock)
            if (peer.State == NetPeerState.Ready && LandingPeers.Contains(peer)) Reports[peer] = report;
    }

    internal static void ClientHooksOf(NetPeer peer, uint hooks, uint features = 0)
    {
        lock (Lock)
        {
            if (peer.State == NetPeerState.Ready) AirPeers[peer] = (features & FeatureAirCurrents) != 0;
            else AirPeers.Remove(peer);
            if ((features & FeatureFlightSpeeds) != 0 && peer.State == NetPeerState.Ready) FlightSpeedPeers.Add(peer);
            else FlightSpeedPeers.Remove(peer);
            if ((features & FeatureAirJumps) != 0 && peer.State == NetPeerState.Ready) AirJumpPeers.Add(peer);
            else AirJumpPeers.Remove(peer);
            if ((features & FeatureUpdrafts) != 0 && peer.State == NetPeerState.Ready) UpdraftPeers.Add(peer);
            else UpdraftPeers.Remove(peer);
            if ((features & FeatureLandingRoll) != 0 && peer.State == NetPeerState.Ready) LandingRollPeers.Add(peer);
            else LandingRollPeers.Remove(peer);
            if ((features & FeatureGlideShape) != 0 && peer.State == NetPeerState.Ready) GlideShapePeers.Add(peer);
            else GlideShapePeers.Remove(peer);
            if ((features & FeatureGlideTurn) != 0 && peer.State == NetPeerState.Ready) GlideTurnPeers.Add(peer);
            else GlideTurnPeers.Remove(peer);
            if ((features & FeatureGlideDive) != 0 && peer.State == NetPeerState.Ready) GlideDivePeers.Add(peer);
            else GlideDivePeers.Remove(peer);
            if ((hooks & RulesNative.HookLanding) != 0 && peer.State == NetPeerState.Ready) LandingPeers.Add(peer);
            else
            {
                LandingPeers.Remove(peer);
                Reports.Remove(peer);
            }
            if ((hooks & RulesNative.HookGlideSteer) != 0 && peer.State == NetPeerState.Ready) SteerPeers.Add(peer);
            else SteerPeers.Remove(peer);
            if ((hooks & RulesNative.HookNoClip) != 0 && peer.State == NetPeerState.Ready) NoClipPeers.Add(peer);
            else NoClipPeers.Remove(peer);
            if ((hooks & RulesNative.HookFallSpeed) != 0 && peer.State == NetPeerState.Ready) FallPeers.Add(peer);
            else FallPeers.Remove(peer);
            if ((hooks & RulesNative.HookFlightPose) != 0 && peer.State == NetPeerState.Ready) LevitatePeers.Add(peer);
            else LevitatePeers.Remove(peer);
            if ((hooks & RulesNative.HookFlightKey) != 0 && peer.State == NetPeerState.Ready) FlightKeyPeers.Add(peer);
            else
            {
                FlightKeyPeers.Remove(peer);
                Inputs.Remove(peer);
            }
        }
        RulesRuntime.Dirty();
    }

    internal static void WriteClientHooks(ClientHooks m, NetWriter w)
    {
        w.UInt32(m.Hooks);
        if (m.Features != 0) w.UInt32(m.Features);  // since 0.2.0-dev.33.23
    }

    // kiln.net may pad a frame by up to 3 zero bytes: the features are read only when all 4 bytes are there
    internal static ClientHooks ReadClientHooks(ref NetReader r)
    {
        var hooks = new ClientHooks(r.UInt32(), r.Remaining >= 4 ? r.UInt32() : 0u);
        if (!TransportPadding.Is(r.Rest())) throw new NetFormatException("trailing client hooks data");
        return hooks;
    }

    /// <summary>Message 2's features for this game's hooks: the flight speeds with the flight hook (the native flight and
    /// this Kiln.Rules ship together), and the jumps in the air, the updrafts and the landing roll with their hooks (hooks2).</summary>
    internal static uint ClientFeatures(uint hooks, uint hooks2 = 0) =>
        ((hooks & RulesNative.HookFlight) != 0 ? FeatureFlightSpeeds : 0) |
        ((hooks2 & RulesNative.Hook2AirJumps) != 0 ? FeatureAirJumps : 0) |
        ((hooks2 & RulesNative.Hook2Updrafts) != 0 ? FeatureUpdrafts : 0) |
        ((hooks2 & RulesNative.Hook2LandingRoll) != 0 ? FeatureLandingRoll : 0) |
        ((hooks & RulesNative.HookGlide) != 0 ? FeatureGlideShape : 0) |
        ((hooks2 & RulesNative.Hook2GlideTurn) != 0 ? FeatureGlideTurn : 0) |
        ((hooks2 & RulesNative.Hook2GlideDive) != 0 ? FeatureGlideDive : 0);

    /// <summary>Message 3 (since 0.2.0-dev.32.17): what the player's game read of its own landing for protected teleport
    /// <paramref name="Trip"/> (the id message 0 carries). The rest is the game's KilnRulesLanding for its local player
    /// (readiness from its prediction world, the teleport count from its client world, the server's count replicated);
    /// <paramref name="ReadySteps"/> counts its client steps in a row with the ground ready since its
    /// teleport count last changed (held at <see cref="ReportedReadySteps"/>).</summary>
    internal readonly record struct LandingReport(uint Trip, uint Flags, uint Teleports, uint Hooks, uint RulesFlags,
        float FallSpeed, uint ReadySteps)
    {
        public LandingRead Read => new(Flags, Teleports, Hooks, RulesFlags, FallSpeed);
    }

    /// <summary>The most ready steps a report counts: half a second of client steps.</summary>
    internal const uint ReportedReadySteps = 30;

    internal static void WriteLandingReport(LandingReport m, NetWriter w) =>
        w.UInt32(m.Trip).UInt32(m.Flags).UInt32(m.Teleports).UInt32(m.Hooks).UInt32(m.RulesFlags).Single(m.FallSpeed).UInt32(m.ReadySteps);

    internal static LandingReport ReadLandingReport(ref NetReader r) =>
        new(r.UInt32(), r.UInt32(), r.UInt32(), r.UInt32(), r.UInt32(), r.Single(), r.UInt32());

    // The next report of this game for trip `trip` from its landing read `l` (null: unreadable now): ready steps count
    // while the ground stays ready and the teleport count stays the same.
    internal static LandingReport NextReport(uint trip, RulesNative.Landing? l, ref uint lastTeleports, ref uint readySteps)
    {
        if (l is not { } x) return new LandingReport(trip, 0, 0, 0, 0, 1f, readySteps = 0);
        var ready = (x.Flags & (RulesNative.LandingReadyKnown | RulesNative.LandingReady)) ==
                    (RulesNative.LandingReadyKnown | RulesNative.LandingReady);
        var moved = (x.Flags & RulesNative.LandingTeleportsKnown) != 0 && x.Teleports != lastTeleports;
        lastTeleports = x.Teleports;
        readySteps = !ready ? 0 : moved ? 1 : Math.Min(readySteps + 1, ReportedReadySteps);
        return new LandingReport(trip, x.Flags, x.Teleports, x.Hooks, x.RulesFlags, x.FallSpeed, readySteps);
    }

    // Client tick: while the server's rules carry a protected teleport, this game reads its own landing and reports it
    // when it changes (a hosting game keeps it here for its own player).
    private static void ClientLanding(in TickInfo _)
    {
        try
        {
            uint trip;
            lock (Lock) trip = _local.Landing;
            var hosting = Client.IsHosting;
            if (trip == 0)
            {
                _readySteps = 0;
                _landingSent = null;
                if (hosting) lock (Lock) _hostReport = null;
                return;
            }
            var report = NextReport(trip, RulesNative.LandingOf(0, out var l) ? l : null, ref _landingTeleports, ref _readySteps);
            if (hosting)
            {
                lock (Lock) _hostReport = report;
                return;
            }
            if (_landingSent != report && _channel?.SendToServer(report) == true) _landingSent = report;
        }
        catch (Exception) { } // no client world or channel yet; retry next client tick
    }

    // dev.32.37 installed HookFlightPose but never sent it in message 2. Advertise it only for the fourth pose.
    internal static uint PredictionHooks(uint hooks, bool levitate) => hooks &
        (RulesNative.SupportsLevitate(hooks, levitate) ? PredictedHooks : PredictedHooks & ~RulesNative.HookFlightPose);

    private static void ClientPredicts(in TickInfo _)
    {
        try
        {
            // Sent when it changes: the steering hook is installed at boot or never, NoClip's with character flight's at
            // the first world. ClientFlight read the status this tick already (it costs a lock per slot).
            if (Client.IsHosting) return;
            var m = new ClientHooks(PredictionHooks(_clientHooks, Capabilities.Is(RulesNative.LevitateCapability)),
                ClientFeatures(_clientHooks, _clientHooks2) |
                (AirAvailable ? FeatureAirCurrents : 0u));
            if (_hooksSent != m && _channel?.SendToServer(m) == true) _hooksSent = m;
        }
        catch (Exception) { } // no client world or channel yet; retry next client tick
    }

    internal static bool FlightReady(NetPeer? peer)
    {
        lock (Lock) return peer is { State: NetPeerState.Ready } && FlightPeers.Contains(peer);
    }

    internal static void FlightCapabilityOf(NetPeer peer, bool enabled)
    {
        lock (Lock)
        {
            if (enabled && peer.State == NetPeerState.Ready) FlightPeers.Add(peer);
            else FlightPeers.Remove(peer);
        }
        RulesRuntime.Dirty();
    }

    private static void ClientFlight(in TickInfo _)
    {
        try
        {
            if (Client.IsHosting) return;
            (_clientHooks, _clientHooks2) = RulesNative.BothHooks;
            // since 0.2.0-dev.32.37 also while Creative Mode (Flame) runs: whether Kiln flies the player is their choice
            // (/creative effect character-flight; Kiln's flight starts off while Creative Mode runs: Creative.FlameDefaults)
            var enabled = (_clientHooks & RulesNative.HookFlight) != 0;
            if (_flightSent != enabled && _channel?.SendToServer(new FlightCapability(enabled)) == true) _flightSent = enabled;
        }
        catch (Exception) { } // no client world or channel yet; retry next client tick
    }

    // v2: + the Shroud floor and the glider values; v3 (released in 0.2.0-dev.15): + the glider's climb rate; v4 the same
    // fields, and since dev.24 the glider steering limit at the end (an older server's message ends before it: 0)
    internal readonly record struct RulesMsg(uint Flags, float BuildCost, float BuildRefund, float DigDamage, float ShroudFloor,
        float GlideSink, float GlideThrust, float GlideMaxSpeed, float GlideLift, float GlideCoast, float GlideClimb,
        float GlideSteerLimit = 0f, float SkillCost = 1f, int SkillDiscount = 0,
        float? PlayerCompassDistance = null, float? PlayerNameplateDistance = null, float? PlayerNearDistance = null,
        float FallSpeed = 1f, ActiveAltarPlacementRules ActiveAltarPlacement = ActiveAltarPlacementRules.None, uint Landing = 0,
        float FlightVerticalSpeed = RulesNativePart.DefaultFlightVerticalSpeed,
        float FlightVerticalSprint = RulesNativePart.DefaultFlightVerticalSprint, int AirJumps = 0, float AirJumpSpeed = 0f,
        int Updrafts = 0, float GlideMinSpeed = 0f, float GlideDiveThrust = 0f, float GlideDiveMax = 0f,
        float GlidePullUp = 0f, float GlideTurn = 0f, uint GlideOptions = 0, float GlideTurnBack = 0f);

    internal static void WriteRules(RulesMsg m, NetWriter w)
    {
        w.UInt32(m.Flags).Single(m.BuildCost).Single(m.BuildRefund)
            .Single(m.DigDamage).Single(m.ShroudFloor).Single(m.GlideSink).Single(m.GlideThrust).Single(m.GlideMaxSpeed).Single(m.GlideLift)
            .Single(m.GlideCoast).Single(m.GlideClimb).Single(m.GlideSteerLimit).Single(m.SkillCost).Int32(m.SkillDiscount)
            .Single(m.PlayerCompassDistance ?? 0).Single(m.PlayerNameplateDistance ?? 0).Single(m.PlayerNearDistance ?? 0)
            .Single(m.FallSpeed);
        // since 0.2.0-dev.33.23 the flight's vertical speeds come last: the fields before them are written to keep their places
        // since 1.0 the jumps in the air follow them, the same way
        // since 1.0 the glide's lowest speed, dive speed and pull-up factor follow the updrafts
        // since 1.0 the glider's turn factor, options and back-held turn factor are last of all, after those
        var back = (m.GlideOptions & RulesNative.GlideTurnBackSet) != 0;
        var feel = m.GlideOptions != 0;  // a set factor has its bit there, whatever the number
        var shape = feel || m.GlideMinSpeed > 0f || m.GlideDiveThrust > 0f || m.GlideDiveMax > 0f || m.GlidePullUp > 0f;
        var updrafts = shape || (m.Flags & RulesNative.Updrafts) != 0;
        var jumps = updrafts || (m.Flags & RulesNative.AirJumps) != 0 || m.AirJumpSpeed > 0f;
        var speeds = jumps || m.FlightVerticalSpeed != RulesNativePart.DefaultFlightVerticalSpeed ||
                     m.FlightVerticalSprint != RulesNativePart.DefaultFlightVerticalSprint;
        if (m.ActiveAltarPlacement != ActiveAltarPlacementRules.None || m.Landing != 0 || speeds) w.UInt32((uint)m.ActiveAltarPlacement);
        if (m.Landing != 0 || speeds) w.UInt32(m.Landing);  // since 0.2.0-dev.32.17
        if (speeds) w.Single(m.FlightVerticalSpeed).Single(m.FlightVerticalSprint);
        if (jumps) w.UInt32((uint)Math.Max(m.AirJumps, 0)).Single(m.AirJumpSpeed);
        if (updrafts) w.UInt32((uint)Math.Max(m.Updrafts, 0));
        if (shape) w.Single(m.GlideMinSpeed).Single(m.GlideDiveThrust).Single(m.GlideDiveMax).Single(m.GlidePullUp);
        if (feel) w.Single(m.GlideTurn).UInt32(m.GlideOptions);
        if (back) w.Single(m.GlideTurnBack);
    }

    // kiln.net may pad a frame by up to 3 zero bytes: a field is read only when all 4 of its bytes are there
    internal static RulesMsg ReadRules(ref NetReader r)
    {
        var flags = r.UInt32();
        var buildCost = r.Single();
        var buildRefund = r.Single();
        var digDamage = r.Single();
        var shroudFloor = r.Single();
        var glideSink = r.Single();
        var glideThrust = r.Single();
        var glideMaxSpeed = r.Single();
        var glideLift = r.Single();
        var glideCoast = r.Single();
        var glideClimb = r.Single();
        var glideSteerLimit = r.Remaining >= 4 ? r.Single() : 0f;
        var skillCost = r.Remaining >= 4 ? r.Single() : 1f;
        var skillDiscount = r.Remaining >= 4 ? r.Int32() : 0;
        var compass = ReadDistance(ref r);
        var nameplate = ReadDistance(ref r);
        var near = ReadDistance(ref r);
        var fallSpeed = r.Remaining >= 4 ? r.Single() : 1f;
        var altar = r.Remaining >= 4 ? (ActiveAltarPlacementRules)r.UInt32() : ActiveAltarPlacementRules.None;
        var landing = r.Remaining >= 4 ? r.UInt32() : 0u;
        var vSpeed = r.Remaining >= 4 ? r.Single() : RulesNativePart.DefaultFlightVerticalSpeed;
        var vSprint = r.Remaining >= 4 ? r.Single() : RulesNativePart.DefaultFlightVerticalSprint;
        var airJumps = r.Remaining >= 4 ? (int)Math.Min(r.UInt32(), int.MaxValue) : 0;
        var airJumpSpeed = r.Remaining >= 4 ? r.Single() : 0f;
        var updrafts = r.Remaining >= 4 ? (int)Math.Min(r.UInt32(), int.MaxValue) : 0;
        var minSpeed = r.Remaining >= 4 ? r.Single() : 0f;
        var diveThrust = r.Remaining >= 4 ? r.Single() : 0f;
        var diveMax = r.Remaining >= 4 ? r.Single() : 0f;
        var pullUp = r.Remaining >= 4 ? r.Single() : 0f;
        var turn = r.Remaining >= 4 ? r.Single() : 0f;
        var hasOptions = r.Remaining >= 4;
        var options = hasOptions ? r.UInt32() : 0u;
        var hasTurnBack = (options & RulesNative.GlideTurnBackSet) != 0 && r.Remaining >= 4;
        var turnBack = hasTurnBack ? r.Single() : 0f;
        if (!hasTurnBack) options &= ~RulesNative.GlideTurnBackSet;
        // Before the options word, legacy readers tolerate incomplete fields such as view distances.
        if (hasOptions && !TransportPadding.Is(r.Rest())) throw new NetFormatException("trailing glide rules data");
        return new(flags, buildCost, buildRefund, digDamage, shroudFloor, glideSink, glideThrust, glideMaxSpeed, glideLift,
            glideCoast, glideClimb, glideSteerLimit, skillCost, skillDiscount, compass, nameplate, near, fallSpeed, altar,
            landing, vSpeed, vSprint, airJumps, airJumpSpeed, updrafts, minSpeed, diveThrust, diveMax, pullUp, turn,
            options, turnBack);
    }

    private static float? ReadDistance(ref NetReader r) => r.Remaining >= 4 ? PlayerRules.CleanViewDistance(r.Single()) : null;

    internal static RulesMsg MessageOf(RulesNativePart p) => new(p.Flags, p.BuildCost, p.BuildRefund, p.DigDamage, p.ShroudFloor,
        p.GlideSink, p.GlideThrust, p.GlideMaxSpeed, p.GlideLift, p.GlideCoast, p.GlideClimb, p.GlideSteerLimit, p.SkillCost,
        p.SkillDiscount, p.PlayerCompassDistance, p.PlayerNameplateDistance, p.PlayerNearDistance, p.FallSpeed, p.ActiveAltarPlacement,
        p.Landing, p.FlightVerticalSpeed, p.FlightVerticalSprint, p.AirJumps, p.AirJumpSpeed, p.Updrafts, p.GlideMinSpeed,
        p.GlideDiveThrust, p.GlideDiveMax, p.GlidePullUp, p.GlideTurn, p.GlideOptions, p.GlideTurnBack);

    internal static RulesNativePart PartOf(RulesMsg m) => new(m.Flags, Clean(m.BuildCost), Clean(m.BuildRefund), Clean(m.DigDamage),
        Clean(m.ShroudFloor, 0f), Clean(m.GlideSink), Clean(m.GlideThrust, 0f), Clean(m.GlideMaxSpeed, 0f), Clean(m.GlideLift, 0f),
        Clean(m.GlideCoast, 0f), Clean(m.GlideClimb, 0f), Clean(m.GlideSteerLimit, 0f),
        m.SkillCost is >= 0f and <= 1f ? m.SkillCost : 1f, Math.Max(0, m.SkillDiscount),
        PlayerRules.CleanViewDistance(m.PlayerCompassDistance), PlayerRules.CleanViewDistance(m.PlayerNameplateDistance),
        PlayerRules.CleanViewDistance(m.PlayerNearDistance), PlayerRules.CleanFallSpeed(m.FallSpeed),
        m.ActiveAltarPlacement & PlayerRules.KnownActiveAltarPlacementRules, Landing: m.Landing,  // by name: the tool radii (server only, never sent) come before it
        FlightVerticalSpeed: Clean(m.FlightVerticalSpeed, RulesNativePart.DefaultFlightVerticalSpeed),
        FlightVerticalSprint: Clean(m.FlightVerticalSprint, RulesNativePart.DefaultFlightVerticalSprint),
        AirJumps: Math.Max(m.AirJumps, 0), AirJumpSpeed: Clean(m.AirJumpSpeed, 0f), Updrafts: Math.Max(m.Updrafts, 0),
        GlideMinSpeed: Clean(m.GlideMinSpeed, 0f), GlideDiveThrust: Clean(m.GlideDiveThrust, 0f), GlideDiveMax: Clean(m.GlideDiveMax, 0f),
        GlidePullUp: Factor(m.GlidePullUp, m.GlideOptions & RulesNative.GlidePullUpSet),
        GlideTurn: Factor(m.GlideTurn, m.GlideOptions & RulesNative.GlideTurnSet),
        GlideOptions: m.GlideOptions & (RulesNative.GlideDiveOnHeld |
            (float.IsFinite(m.GlideTurn) ? RulesNative.GlideTurnSet : 0u) |
            (float.IsFinite(m.GlidePullUp) ? RulesNative.GlidePullUpSet : 0u) |
            (float.IsFinite(m.GlideTurnBack) ? RulesNative.GlideTurnBackSet : 0u)),
        GlideTurnBack: Factor(m.GlideTurnBack, m.GlideOptions & RulesNative.GlideTurnBackSet));

    // 0 and below are factors too; what is no number, or is not marked as set, is none
    private static float Factor(float v, uint set) => set != 0 && float.IsFinite(v) ? v : 0f;

    public static bool Open => _channel is not null;

    /// <summary>The local player's rules as this game applies them (client).</summary>
    public static RulesNativePart Local
    {
        get { lock (Lock) return _local; }
    }

    public static void Start()
    {
        lock (Lock)
        {
            if (_channel is not null || !Network.Available) return;
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                Network.SetHandshakeProperty(AirCurrents.Capability, static () => AirAvailable ? "1" : "0");
                _channel = Network.Channel(Rules.ChannelName, ChannelVersion, required: false)
                    .Register<RulesMsg>(MsgRules, static (m, w) => WriteRules(m, w), static (ref NetReader r) => ReadRules(ref r),
                        static (m, _) => OnRules(m), NetDirection.ToClient)
                    .Register<FlightCapability>(1, static (m, w) => w.Bool(m.Enabled),
                        static (ref NetReader r) => new FlightCapability(r.Bool()),
                        static (m, c) => FlightCapabilityOf(c.Sender, m.Enabled), NetDirection.ToServer)
                    .Register<ClientHooks>(MsgClientHooks, static (m, w) => WriteClientHooks(m, w),
                        static (ref NetReader r) => ReadClientHooks(ref r),
                        static (m, c) => ClientHooksOf(c.Sender, m.Hooks, m.Features), NetDirection.ToServer)
                    .Register<LandingReport>(MsgLandingReport, static (m, w) => WriteLandingReport(m, w),
                        static (ref NetReader r) => ReadLandingReport(ref r),
                        static (m, c) => LandingReportOf(c.Sender, m), NetDirection.ToServer)
                    .Register<FlightInput>(MsgFlightInput, static (m, w) => WriteFlightInput(m, w),
                        static (ref NetReader r) => ReadFlightInput(ref r),
                        static (m, c) => FlightInputFrom(c.Sender, m), NetDirection.ToServer)
                    .Register<RulesTravel.TravelMsg>(RulesTravel.MsgTravel, static (m, w) => RulesTravel.Write(m, w),
                        static (ref NetReader r) => RulesTravel.Read(ref r),
                        static (m, _) => RulesTravel.OnMessage(m), NetDirection.ToClient)
                    .Register<AirMessage>(6, AirWire.Write, AirWire.Read,
                        static (m, _) => AirRuntime.Receive(m), NetDirection.ToClient)
                    .Register<AirReport>(7, AirWire.WriteReport, AirWire.ReadReport,
                        static (m, c) => AirRuntime.Receive(c.Sender, m), NetDirection.ToServer);
                Network.Disconnected += _ =>
                {
                    AirRuntime.Disconnected();
                    _flightSent = null;
                    _hooksSent = null;
                    _landingSent = null;
                    _inputSent = null;
                    SetLocal(RulesNativePart.Default);
                    RulesTravel.SetLocal(0);
                    RulesSkillCost.Client(1f, 0);
                };
                Network.ServerReady += _ => { _flightSent = null; _hooksSent = null; _landingSent = null; _inputSent = null; };
                Events.On<NetPeerLeftEvent>(e => { FlightCapabilityOf(e.Peer, false); ClientHooksOf(e.Peer, 0); });
                Events.On<ServerStoppingEvent>(_ =>
                {
                    lock (Lock)
                    {
                        FlightPeers.Clear(); SteerPeers.Clear(); NoClipPeers.Clear(); FallPeers.Clear(); LandingPeers.Clear(); Reports.Clear();
                        FlightKeyPeers.Clear(); LevitatePeers.Clear(); FlightSpeedPeers.Clear(); AirJumpPeers.Clear(); UpdraftPeers.Clear(); LandingRollPeers.Clear(); GlideShapePeers.Clear(); GlideTurnPeers.Clear(); GlideDivePeers.Clear();
                        AirPeers.Clear();
                        Inputs.Clear();
                        _hostReport = null;
                        _hostInput = default;
                    }
                });
                Client.Tick += ClientFlight;
                Client.Tick += ClientPredicts;
                Client.Tick += ClientLanding;
                Client.Tick += ClientInput;
            }
            catch (Exception e)
            {
                RulesRuntime.Log(LogLevel.Warn, $"channel {Rules.ChannelName} unavailable: {e.Message}");
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    // Client: the server's word on this player's rules. A hosting game applies its own player's rules directly.
    private static void OnRules(RulesMsg m)
    {
        try
        {
            if (Client.IsHosting) return;
        }
        catch (Exception)
        {
            // no kiln.client
        }
        var part = PartOf(m);
        SetLocal(part);
        RulesSkillCost.Client(part.SkillCost, part.SkillDiscount);
    }

    private static float Clean(float v, float fallback = 1f) => float.IsFinite(v) && v >= 0 ? v : fallback;

    public static void SetLocal(RulesNativePart part)
    {
        // A hosting world's tick and the client's disconnect handler can both publish here. Keep the whole snapshot
        // and its native update together so a reader never sees mixed fields and native writes cannot be reordered.
        lock (Lock)
        {
            if (part == _local) return;
            _local = part;
            var t = RulesNative.T;
            if (t == null) return;
            var p = RulesNative.Of(part);
            t->SetLocal(part.IsDefault ? null : &p);
            RulesRuntime.Log(LogLevel.Info, $"local player's rules: flags 0x{part.Flags:x}, build cost x{part.BuildCost}, glide sink x{part.GlideSink}" +
                ((part.Flags & RulesNative.GlideBoost) != 0
                    ? $", boost {part.GlideThrust} m/s² to {part.GlideMaxSpeed} m/s, lift {part.GlideLift}, climb {part.GlideClimb} m/s" +
                      (part.HasGlideShape ? $", at least {part.GlideMinSpeed} m/s, dive {part.GlideDiveThrust} m/s² up to {part.GlideDiveMax} m/s" : "")
                    : "") +
                ((part.Flags & RulesNative.GlideSteer) != 0 ? $", glider steering up to {part.GlideSteerLimit}°" : "") +
                (part.HasGlidePullUp ? $", pull-up x{part.GlidePullUp}" : "") +
                (part.HasGlideTurnFactor ? $", turn x{part.GlideTurn}" : "") +
                (part.HasGlideTurnBack ? $", turn while back x{part.GlideTurnBack}" : "") +
                (part.HasGlideDive ? ", a held forward dives" : "") +
                ((part.Flags & RulesNative.NoClip) != 0 ? ", NoClip" : "") +
                ((part.Flags & RulesNative.NoGlider) != 0 ? ", no glider" : "") +
                (part.FallSpeed != 1f ? $", fall speed x{part.FallSpeed}" : "") +
                ((part.Flags & RulesNative.AirJumps) != 0 ? $", jumps in the air {part.AirJumps}" : "") +
                (part.AirJumpSpeed > 0f ? $", a jump from a fall at {part.AirJumpSpeed} m/s" : "") +
                (part.HasUpdrafts ? $", updrafts per flight {part.Updrafts}" : "") +
                (part.HasNoLandingRoll ? ", no landing roll" : "") +
                (part.HasFlightSpeeds ? $", flight up and down {part.FlightVerticalSpeed} m/s, x{part.FlightVerticalSprint} with sprint" : ""));
        }
    }

    /// <summary>Server: sends a player's travel grants to their game (message 5); false as <see cref="Send"/>.</summary>
    internal static bool SendTravel(EntityId player, RulesTravel.TravelMsg m)
    {
        try
        {
            return _channel?.SendTo(player, m) == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Server: sends a player's rules to their game; false when it has no Kiln with this channel.</summary>
    public static bool Send(EntityId player, RulesNativePart part)
    {
        var ch = _channel;
        if (ch is null) return false;
        try
        {
            return ch.SendTo(player, MessageOf(part));
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>Started by Kiln at the first service tick on both sides: every Kiln game has the rules channel, and every
/// world (a dedicated server's, or one a game hosts or plays offline) has <c>/creative</c>.</summary>
internal static class RulesStartup
{
    static RulesStartup()
    {
        RulesCaps.Rows.Ensure();  // the rules.* features lowered when kiln.rules is missing (never throws)
        try
        {
            Events.On<ServerStoppingEvent>(_ => AirRuntime.Close(), EventPriority.Lowest);
            RulesNet.Start();
            RulesSkillCost.Start();
            RulesRuntime.StartExternalWatch();
        }
        catch (Exception e)
        {
            RulesRuntime.Log(LogLevel.Warn, $"startup: {e.Message}");
        }
        try
        {
            // since 0.2.0-dev.32.16: the rows rules.zones and rules.altar_classes*, the zones' tick and the altar classes'
            // entity-data scope (no zone or class is taken up here, and kiln.saves is not started)
            RuleZoneRuntime.Boot();
            AltarClassRuntime.Boot();
        }
        catch (Exception e)
        {
            RulesRuntime.Log(LogLevel.Warn, $"rule zones and altar classes: {e.Message}");
        }
        try
        {
            CreativeNet.Start();
            _ = CreativeFlame.Running;  // logs once when Creative Mode runs here
            CreativeMenu.Start();
            FlightKeys.Start();  // since 0.2.0-dev.32.37: character flight's take-off pick and flight key (game client)
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            RulesRuntime.Log(LogLevel.Warn, $"the creative menu is not available: {e.Message}");
        }
        try
        {
            Creative.RegisterCommand();
            NoClip.RegisterCommand();
            UnlimitedFlight.RegisterCommand();
            UnlimitedFlight.RegisterAirStatus();
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or InvalidOperationException)
        {
            RulesRuntime.Log(LogLevel.Warn, $"/creative, /noclip and /unlimitedflight are not available: {e.Message}");
        }
    }
}
