// SPDX-License-Identifier: MIT
// Server/client coordination for creature speech bubbles and creature talk menus (1.0, kiln#426):
//   - Handshake property kiln.npc.creature_talk = "1" identifies 1.0 clients capable of creature speech bubbles and
//     Kiln's creature talk window; 33.x and vanilla clients receive none of these messages and stay quiet.
//   - On the host, any calm, living non-NPC creature entity (SpeechCapabilitiesOf includes CreatureTalkMenu) with
//     effective Npcs.Topics or Npcs.MenuLine automatically gets a yielding Kiln-owned Talk interaction offer
//     (OfferVerbs.Talk, range 5 m) via Offers.TryAddYielding while at least one 1.0 player can use it (never
//     clobbering existing game or mod offers, yielding immediately if another mod adds an offer, removed when the
//     creature turns hostile, dies, despawns, clears topics, or the mod unloads, and re-added on reload/late join).
//   - Accepting the Talk offer opens CreatureTalkWindow locally (host's player) or via gated CreatureTalkOpenMsg on
//     kiln:npcdialog v1 (joined 1.0 clients), tracking active sessions so the host validates every creature PickedMsg
//     against open session, 1.0 peer capability, calm/alive state, range, and close/screen transitions.
using System.Text;

namespace Kiln;

internal sealed record CreatureTopicWire(
    uint Id,
    string Label,
    string Reply,
    byte Hint,
    bool Close,
    byte OpenScreen,
    uint OpenScreenTarget);

internal sealed record CreatureTalkOpenMsg(
    uint Entity,
    string SpeakerName,
    string MenuLine,
    string Farewell,
    CreatureTopicWire[] Topics);

internal sealed record CreatureTalkCloseMsg(uint Entity);

internal static partial class NpcSpeechEngine
{
    /// <summary>Handshake property announced by 1.0 clients supporting creature speech bubbles and creature talk menus.</summary>
    public const string CreatureTalkProperty = "kiln.npc.creature_talk";
    public const ushort MsgCreatureTalkOpen = 10, MsgCreatureTalkClose = 11;

    private const byte CreatureTalkOfferRangeMeters = 5;
    private const double CreatureTalkMaxAcceptDistanceMeters = 7.5;
    private const long CreatureTalkOfferBackoffMs = 2_000;
    private const int CreatureTalkSpeakerMaxBytes = 128;
    private const long UnknownLookMs = 1_000;

    // Entities currently carrying a Kiln-owned creature Talk offer on the host.
    private static readonly HashSet<uint> CreatureTalkOffers = new();
    // Backoff deadline (ms) after Offers refused a creature Talk offer so transient conflicts recover without tick spam.
    private static readonly Dictionary<uint, long> CreatureTalkOfferRetryAt = new();
    // Entities classified on the tick thread as real friendly NPCs vs non-NPC creatures.
    private static readonly HashSet<uint> KnownNativeNpcs = new();
    private static readonly HashSet<uint> KnownCreatures = new();
    // Entities touched off the tick thread on a live world before classification: 33.x peers wait until Tick classifies.
    private static readonly HashSet<uint> PendingClassify = new();
    private static readonly Dictionary<uint, SayMsg> PendingSay = new();
    private static long _unknownLookAt;
    // Active host-side creature talk sessions per player (player entity id -> creature entity id, opened timestamp).
    private static readonly Dictionary<uint, (uint Creature, long OpenedAt)> ActiveCreatureTalks = new();
    // Per-(entity, kind, player) open counts for creature MenuLine/Farewell SpeechPick selection on the host.
    private static readonly Dictionary<(uint Entity, NpcLineKind Kind, uint Player), (int Opens, int Last)> CreatureLineOpens = new();

    // Test seams for creature talk offer lifecycle and client dispatch (null in production).
    internal static Func<EntityId, Action<OfferAccepted>, (bool Ok, string Reason)>? AddOfferHook;
    internal static Func<EntityId, bool>? RemoveOfferHook;
    internal static Func<EntityId, OfferStatus>? OfferStatusHook;
    internal static Func<EntityId, EntityId, bool>? InTalkRangeHook;
    internal static Func<EntityId, string>? SpeakerNameHook;
    internal static Action<Action>? ClientPostHook;

    internal static void RegisterCreatureTalkMessages(NetChannel ch)
    {
        ch.Register<CreatureTalkOpenMsg>(MsgCreatureTalkOpen, EncodeCreatureTalkOpen, DecodeCreatureTalkOpen,
                static (m, _) => Received(m), NetDirection.ToClient)
          .Register<CreatureTalkCloseMsg>(MsgCreatureTalkClose, static (m, w) => w.UInt32(m.Entity),
                static (ref NetReader r) => new CreatureTalkCloseMsg(r.UInt32()),
                static (m, _) => Received(m), NetDirection.ToClient);
    }

    internal static bool IsKnownCreature(uint entity)
    {
        lock (Gate) return KnownCreatures.Contains(entity);
    }

    internal static bool IsPendingClassification(uint entity)
    {
        lock (Gate) return PendingClassify.Contains(entity);
    }

    internal static void ClassifyEntityIfOnTickThread(EntityId entity)
    {
        if (entity.IsNone) return;
        if (Npcs.CapabilitiesHook is null && !World.Available) return;
        if (Npcs.CapabilitiesHook is null && !Game.IsTickThread)
        {
            lock (Gate)
            {
                if (!KnownNativeNpcs.Contains(entity.Value) && !KnownCreatures.Contains(entity.Value))
                    PendingClassify.Add(entity.Value);
            }
            return;
        }
        EntitySpeechCapabilities caps;
        try { caps = Npcs.SpeechCapabilitiesOf(entity); }
        catch (Exception) { return; }
        RecordClassification(entity.Value, caps);
    }

    // None tells nothing about who it is: not in the world (yet, or its area is unloaded), no body yet, a player, or dead.
    // What is known stays; an entity nobody has seen gets its lines and topics as every NPC does, and TickCreatureTalk looks
    // again. A creature that turns out to be a friendly NPC gets them then.
    private static void RecordClassification(uint entity, EntitySpeechCapabilities caps)
    {
        var wasCreature = false;
        lock (Gate)
        {
            PendingClassify.Remove(entity);
            if (caps.HasFlag(EntitySpeechCapabilities.NativeNpcBubble))
            {
                KnownNativeNpcs.Add(entity);
                wasCreature = KnownCreatures.Remove(entity);
            }
            else if (caps != EntitySpeechCapabilities.None)
            {
                KnownCreatures.Add(entity);
                KnownNativeNpcs.Remove(entity);
            }
        }
        if (wasCreature) ChangedAll(entity);
    }

    private static void FlushPendingClassifications()
    {
        uint[] pending;
        lock (Gate)
        {
            if (PendingClassify.Count == 0) return;
            pending = PendingClassify.ToArray();
        }
        foreach (var id in pending)
        {
            ClassifyEntityIfOnTickThread(new EntityId(id));
            bool isCreature;
            SayMsg? deferredSay = null;
            lock (Gate)
            {
                isCreature = KnownCreatures.Contains(id);
                if (PendingSay.TryGetValue(id, out var s))
                {
                    deferredSay = s;
                    PendingSay.Remove(id);
                }
            }
            if (isCreature) continue;
            // A real friendly NPC, or nobody Kiln knows yet: deliver any deferred Say and sync lines/topics to older peers.
            if (deferredSay is not null)
            {
                foreach (var peer in DialogPeers())
                    if (!peer.CreatureTalk) SendSpeechTo(peer, deferredSay);
            }
            ChangedAll(id);
        }
    }

    internal static bool SendCreatureTalkToPeer(SpeechPeer peer, object m)
    {
        if (!peer.CreatureTalk) return false;
        if (SendToHook is { } hook) return hook(peer, m);
        if (_dialog is null || peer.Net is not NetPeer np) return false;
        try
        {
            return m switch
            {
                CreatureTalkOpenMsg o => _dialog.SendTo(np, o),
                CreatureTalkCloseMsg c => _dialog.SendTo(np, c),
                _ => false,
            };
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or ArgumentException)
        {
            if (Interlocked.Increment(ref _warned) <= 3)
                ModLog.Warn($"kiln.npcspeech: could not send creature talk to {np}: {e.Message}");
            return false;
        }
    }

    /// <summary>Broadcasts a SayMsg: friendly NPCs go to all kiln:npcspeech peers; classified non-NPC creatures go ONLY
    /// to 1.0 peers announcing <see cref="CreatureTalkProperty"/> so 33.x clients receive nothing and stay quiet.
    /// Off-tick calls for an unclassified entity on a live world reach 1.0 peers immediately and defer older peers until
    /// the next server tick classifies the entity.</summary>
    private static void BroadcastSayMessage(uint entity, SayMsg msg)
    {
        var pending = IsPendingClassification(entity);
        if (!IsKnownCreature(entity) && !pending)
        {
            Send(msg);
            return;
        }
        if (pending)
            lock (Gate) PendingSay[entity] = msg;
        if (PeersHook is not null || _channel is not null)
        {
            foreach (var peer in DialogPeers())
                if (peer.CreatureTalk) SendSpeechTo(peer, msg);
            return;
        }
        if (SendHook is { } hook) hook(msg);
    }

    private static bool HasCreatureTalkViewer()
    {
        if (!LocalPlayer().IsNone) return true;
        foreach (var peer in DialogPeers())
            if (peer.CreatureTalk) return true;
        return false;
    }

    private static bool CanPlayerUseCreatureTalk(EntityId player)
    {
        if (player.IsNone) return false;
        if (LocalPlayer() is { IsNone: false } local && local == player) return true;
        foreach (var peer in DialogPeers())
            if (peer.CreatureTalk && PlayerOf(peer) == player) return true;
        return false;
    }

    /// <summary>Runs on the server tick inside <see cref="Tick"/> to keep Kiln-owned creature Talk offers and active
    /// creature talk sessions in sync. Exits immediately with zero allocations when idle.</summary>
    internal static void TickCreatureTalk()
    {
        if (!IsHost) return;
        var hasBookEntries = Book.Count > 0;
        if (!hasBookEntries)
        {
            bool anyState;
            lock (Gate)
                anyState = CreatureTalkOffers.Count > 0 || ActiveCreatureTalks.Count > 0 ||
                           CreatureTalkOfferRetryAt.Count > 0 || PendingClassify.Count > 0;
            if (!anyState) return;
        }

        FlushPendingClassifications();

        var now = Clock();
        if (hasBookEntries) SweepReusedEverySecond(now);
        var hasViewer = HasCreatureTalkViewer();
        HashSet<uint>? wanted = null;
        var lookAtUnknown = now >= _unknownLookAt;  // whoever isn't in the world is looked for once a second, not every tick

        if (hasBookEntries)
        {
            var canProbe = Npcs.CapabilitiesHook is not null || World.Available;
            if (canProbe)
            {
                foreach (var id in Book.Npcs())
                {
                    var hasTopics = Book.EffectiveTopics(id, SpeechLayer.Local).Count > 0;
                    var hasMenuLine = Book.Effective(id, NpcLineKind.MenuLine, now).Mode == SpeechMode.Replace;
                    if (!hasTopics && !hasMenuLine)
                    {
                        // Classify unknown entries too, so Say/Farewell broadcasts know creature vs native NPC.
                        if (!lookAtUnknown) continue;
                        bool classified;
                        lock (Gate) classified = KnownNativeNpcs.Contains(id) || KnownCreatures.Contains(id);
                        if (classified) continue;
                        ClassifyEntityIfOnTickThread(new EntityId(id));
                        _unknownLookAt = now + UnknownLookMs;
                        continue;
                    }

                    var entity = new EntityId(id);
                    EntitySpeechCapabilities caps;
                    try { caps = Npcs.SpeechCapabilitiesOf(entity); }
                    catch (Exception) { continue; }
                    RecordClassification(id, caps);
                    if (hasViewer && caps.HasFlag(EntitySpeechCapabilities.CreatureTalkMenu))
                    {
                        wanted ??= new HashSet<uint>();
                        wanted.Add(id);
                    }
                }
            }
        }

        // Remove offers for creatures that turned hostile, died, despawned, cleared topics, or when no 1.0 viewer is online.
        List<uint>? toRemove = null;
        List<uint>? toCheck = null;
        lock (Gate)
        {
            if (CreatureTalkOffers.Count > 0)
            {
                foreach (var id in CreatureTalkOffers)
                {
                    if (wanted is null || !wanted.Contains(id)) (toRemove ??= []).Add(id);
                    else (toCheck ??= []).Add(id);
                }
                if (toRemove is not null)
                    foreach (var id in toRemove) CreatureTalkOffers.Remove(id);
            }
            if (CreatureTalkOfferRetryAt.Count > 0)
            {
                List<uint>? staleRetry = null;
                foreach (var id in CreatureTalkOfferRetryAt.Keys)
                    if (wanted is null || !wanted.Contains(id)) (staleRetry ??= []).Add(id);
                if (staleRetry is not null)
                    foreach (var id in staleRetry) CreatureTalkOfferRetryAt.Remove(id);
            }
        }

        if (toRemove is not null)
        {
            foreach (var id in toRemove)
            {
                RemoveCreatureOffer(new EntityId(id));
                CloseCreatureTalkEverywhere(id);
            }
        }

        // Detect external offer loss (chunk unload/reload, component cleared) so the offer returns cleanly.
        if (toCheck is not null)
        {
            foreach (var id in toCheck)
            {
                if (GetCreatureOfferStatus(new EntityId(id)) == OfferStatus.None)
                    lock (Gate) CreatureTalkOffers.Remove(id);
            }
        }

        // Prune active creature talk sessions whose creature became ineligible, player walked away, or peer left.
        List<(uint Player, uint Creature)>? sessionsToClose = null;
        lock (Gate)
        {
            if (ActiveCreatureTalks.Count > 0)
            {
                foreach (var (playerId, s) in ActiveCreatureTalks)
                {
                    if (wanted is null || !wanted.Contains(s.Creature) ||
                        !CanPlayerUseCreatureTalk(new EntityId(playerId)) ||
                        !IsWithinCreatureTalkRange(new EntityId(playerId), new EntityId(s.Creature)))
                    {
                        (sessionsToClose ??= []).Add((playerId, s.Creature));
                    }
                }
                if (sessionsToClose is not null)
                    foreach (var (playerId, _) in sessionsToClose) ActiveCreatureTalks.Remove(playerId);
            }
        }
        if (sessionsToClose is not null)
        {
            foreach (var (playerId, creatureId) in sessionsToClose)
                CloseCreatureTalkForPlayer(new EntityId(playerId), creatureId);
        }

        // Ensure offers for wanted calm creatures (with backoff retry if another offer temporarily blocked it).
        if (wanted is null) return;
        foreach (var id in wanted)
        {
            bool needAdd;
            lock (Gate)
            {
                needAdd = !CreatureTalkOffers.Contains(id) &&
                          (!CreatureTalkOfferRetryAt.TryGetValue(id, out var retryAt) || now >= retryAt);
            }
            if (!needAdd) continue;
            var entity = new EntityId(id);
            var (ok, reason) = TryAddCreatureOffer(entity);
            lock (Gate)
            {
                if (ok)
                {
                    CreatureTalkOffers.Add(id);
                    CreatureTalkOfferRetryAt.Remove(id);
                }
                else
                {
                    CreatureTalkOfferRetryAt[id] = now + CreatureTalkOfferBackoffMs;
                }
            }
            if (!ok && Interlocked.Increment(ref _warned) <= 5)
                ModLog.Info($"kiln.npcspeech: did not add Talk offer to creature {entity}: {reason}");
        }
    }

    private static OfferStatus GetCreatureOfferStatus(EntityId entity)
    {
        if (OfferStatusHook is { } hook) return hook(entity);
        if (AddOfferHook is not null) return OfferStatus.Active;
        try { return Offers.StatusAs(null, entity); }
        catch (Exception) { return OfferStatus.Active; }
    }

    private static (bool Ok, string Reason) TryAddCreatureOffer(EntityId entity)
    {
        if (AddOfferHook is { } hook) return hook(entity, OnCreatureTalkAccepted);
        try
        {
            var ok = Offers.TryAddYielding(entity, OfferVerbs.Talk, OnCreatureTalkAccepted,
                OnCreatureOfferYielded, CanPlayerUseCreatureTalk, out var reason,
                new OfferOptions { Sequence = OfferSequences.Touch, RangeMeters = CreatureTalkOfferRangeMeters });
            return (ok, reason);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static void OnCreatureOfferYielded(EntityId entity)
    {
        var now = Clock();
        lock (Gate)
        {
            CreatureTalkOffers.Remove(entity.Value);
            CreatureTalkOfferRetryAt[entity.Value] = now + CreatureTalkOfferBackoffMs;
        }
        CloseCreatureTalkEverywhere(entity.Value);
    }

    private static void RemoveCreatureOffer(EntityId entity)
    {
        if (RemoveOfferHook is { } hook)
        {
            hook(entity);
            return;
        }
        try { Offers.RemoveAs(entity.Value, null); }
        catch (Exception) { }
    }

    private static void CloseCreatureTalkEverywhere(uint entity)
    {
        lock (Gate)
        {
            if (ActiveCreatureTalks.Count > 0)
            {
                List<uint>? drop = null;
                foreach (var (playerId, s) in ActiveCreatureTalks)
                    if (s.Creature == entity) (drop ??= []).Add(playerId);
                if (drop is not null)
                    foreach (var playerId in drop) ActiveCreatureTalks.Remove(playerId);
            }
        }
        PostToClient(() => CreatureTalkWindow.CloseIfEntity(entity));
        var close = new CreatureTalkCloseMsg(entity);
        foreach (var peer in DialogPeers())
            if (peer.CreatureTalk) SendCreatureTalkToPeer(peer, close);
    }

    private static void CloseCreatureTalkForPlayer(EntityId player, uint entity)
    {
        if (LocalPlayer() is { IsNone: false } local && local == player)
        {
            PostToClient(() => CreatureTalkWindow.CloseIfEntity(entity));
            return;
        }
        foreach (var peer in DialogPeers())
        {
            if (peer.CreatureTalk && PlayerOf(peer) == player)
            {
                SendCreatureTalkToPeer(peer, new CreatureTalkCloseMsg(entity));
                return;
            }
        }
    }

    internal static void OnLocalCreatureTalkClosed(uint entity)
    {
        if (!IsHost) return;
        var local = LocalPlayer();
        if (local.IsNone) return;
        lock (Gate)
        {
            if (ActiveCreatureTalks.TryGetValue(local.Value, out var s) && s.Creature == entity)
                ActiveCreatureTalks.Remove(local.Value);
        }
    }

    internal static bool ValidateCreaturePickOnReceive(uint npc, SpeechPeer from)
    {
        if (!IsKnownCreature(npc)) return true;
        if (!from.CreatureTalk) return false;
        lock (Gate)
            return ActiveCreatureTalks.TryGetValue(from.Player.Value, out var s) && s.Creature == npc;
    }

    internal static bool ValidateAndAdvanceCreaturePickOnTick(uint npc, EntityId player, NpcTopic topic)
    {
        if (!IsKnownCreature(npc)) return true;
        lock (Gate)
        {
            if (!ActiveCreatureTalks.TryGetValue(player.Value, out var s) || s.Creature != npc)
                return false;
        }
        var entity = new EntityId(npc);
        var eligible = true;
        if (Npcs.CapabilitiesHook is not null || World.Available)
        {
            try { eligible = Npcs.SpeechCapabilitiesOf(entity).HasFlag(EntitySpeechCapabilities.CreatureTalkMenu); }
            catch (Exception) { eligible = false; }
        }
        if (!eligible || !IsWithinCreatureTalkRange(player, entity))
        {
            lock (Gate) ActiveCreatureTalks.Remove(player.Value);
            CloseCreatureTalkForPlayer(player, npc);
            return false;
        }
        if (topic.Close || topic.OpenScreen is not null)
        {
            lock (Gate) ActiveCreatureTalks.Remove(player.Value);
        }
        return true;
    }

    /// <summary>Host tick callback invoked when a player presses Talk (E) on a creature.</summary>
    internal static void OnCreatureTalkAccepted(OfferAccepted ev)
    {
        if (!IsHost || ev.Entity.IsNone || ev.Player.IsNone) return;
        if (!CanPlayerUseCreatureTalk(ev.Player)) return;
        if (!Within(ev.Player, pick: false)) return;
        if (!IsWithinCreatureTalkRange(ev.Player, ev.Entity)) return;

        if (Npcs.CapabilitiesHook is not null || World.Available)
        {
            try
            {
                var caps = Npcs.SpeechCapabilitiesOf(ev.Entity);
                RecordClassification(ev.Entity.Value, caps);
                if (!caps.HasFlag(EntitySpeechCapabilities.CreatureTalkMenu)) return;
            }
            catch (Exception) { return; }
        }

        var now = Clock();
        var topics = Book.EffectiveTopics(ev.Entity.Value, SpeechLayer.Local);
        var menuLineEff = Book.Effective(ev.Entity.Value, NpcLineKind.MenuLine, now);
        if (topics.Count == 0 && menuLineEff.Mode != SpeechMode.Replace) return;

        var farewellEff = Book.Effective(ev.Entity.Value, NpcLineKind.Farewell, now);
        var menuLine = PickCreatureLine(ev.Entity.Value, NpcLineKind.MenuLine, ev.Player, menuLineEff);
        var farewell = PickCreatureLine(ev.Entity.Value, NpcLineKind.Farewell, ev.Player, farewellEff);
        var speakerName = ClampUtf8(ResolveCreatureSpeakerName(ev.Entity), CreatureTalkSpeakerMaxBytes);

        var local = LocalPlayer();
        if (!local.IsNone && local == ev.Player)
        {
            lock (Gate) ActiveCreatureTalks[ev.Player.Value] = (ev.Entity.Value, now);
            var localTopics = topics.Select(e => new CreatureTalkTopic(
                e.Wire, e.Topic.Label, e.Topic.Reply, e.Topic.Hint, e.Topic.Close,
                e.Topic.OpenScreen, e.Topic.OpenScreenTarget)).ToArray();
            var session = new CreatureTalkSession(ev.Entity.Value, speakerName, menuLine, farewell, localTopics, IsRemote: false);
            PostToClient(() => CreatureTalkWindow.Open(session));
            return;
        }

        // Joined player: send ONLY to 1.0 peers announcing CreatureTalkProperty; 33.x and vanilla clients stay quiet.
        var peer = DialogPeers().FirstOrDefault(p => PlayerOf(p) == ev.Player);
        if (peer is null || !peer.CreatureTalk) return;

        lock (Gate) ActiveCreatureTalks[ev.Player.Value] = (ev.Entity.Value, now);
        var wireTopics = topics.Select(e => new CreatureTopicWire(
            e.Wire,
            SpeechText.Json(e.Topic.Label),
            e.Topic.Reply is { } r ? SpeechText.Json(r) : "",
            (byte)e.Topic.Hint,
            e.Topic.Close,
            e.Topic.OpenScreen is { } sc ? (byte)sc : (byte)0,
            e.Topic.OpenScreenTarget.Value)).ToArray();

        SendCreatureTalkToPeer(peer, new CreatureTalkOpenMsg(
            ev.Entity.Value,
            speakerName,
            menuLine is not null ? SpeechText.Json(menuLine) : "",
            farewell is not null ? SpeechText.Json(farewell) : "",
            wireTopics));
    }

    internal static string ClampUtf8(string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;
        var sb = new StringBuilder(value.Length);
        var used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var len = rune.Utf8SequenceLength;
            if (used + len > maxBytes) break;
            sb.Append(rune);
            used += len;
        }
        return sb.ToString();
    }

    private static bool IsWithinCreatureTalkRange(EntityId player, EntityId creature)
    {
        if (InTalkRangeHook is { } hook) return hook(player, creature);
        try
        {
            if (World.TryGetPosition(player, out var pp) && World.TryGetPosition(creature, out var cp))
                return pp.DistanceTo(cp) <= CreatureTalkMaxAcceptDistanceMeters;
        }
        catch (Exception) { }
        return true;
    }

    private static string ResolveCreatureSpeakerName(EntityId entity)
    {
        if (SpeakerNameHook is { } hook)
        {
            var n = hook(entity);
            if (!string.IsNullOrWhiteSpace(n)) return n;
        }
        try
        {
            if (Spawn.Inspect(entity) is { Template: { } guid } && Creatures.Template(guid) is { } tmpl &&
                !string.IsNullOrWhiteSpace(tmpl.DisplayName))
                return tmpl.DisplayName;
        }
        catch (Exception) { }
        return $"Creature #{entity.Value}";
    }

    private static UiText? PickCreatureLine(uint entity, NpcLineKind kind, EntityId player, SpeechEffect eff)
    {
        if (eff.Mode != SpeechMode.Replace || eff.Lines.Count == 0) return null;
        var n = eff.Lines.Count;
        var key = (entity, kind, player.Value);
        (int Opens, int Last) st;
        lock (Gate) st = CreatureLineOpens.TryGetValue(key, out var s) ? s : (0, -1);

        int idx;
        if (eff.Pick.Choose is { } choose)
        {
            var ctx = new NpcLineContext(new EntityId(entity), player, kind, st.Opens, st.Last, n);
            idx = Choose(choose, ctx);
        }
        else if (eff.Pick.Code == SpeechNative.PickOrder)
        {
            idx = (int)(((ulong)eff.Pick.Seed + (ulong)st.Opens) % (ulong)n);
        }
        else if (eff.Pick.Code == SpeechNative.PickSeeded)
        {
            idx = SeededIndex(eff.Pick.Seed, entity, (uint)st.Opens, (uint)n);
        }
        else
        {
            if (n == 1) idx = 0;
            else
            {
                var r = Random.Shared.Next(st.Last >= 0 && st.Last < n ? n - 1 : n);
                idx = st.Last >= 0 && st.Last < n && r >= st.Last ? r + 1 : r;
            }
        }

        lock (Gate) CreatureLineOpens[key] = (st.Opens + 1, idx >= 0 && idx < n ? idx : st.Last);
        return idx >= 0 && idx < n ? eff.Lines[idx] : null;
    }

    private static int SeededIndex(uint seed, uint entity, uint open, uint n)
    {
        if (n <= 1) return 0;
        var x = (((ulong)seed << 32) | entity) ^ ((ulong)open * 0x9e3779b97f4a7c15ul);
        x ^= x >> 30;
        x *= 0xbf58476d1ce4e5b9ul;
        x ^= x >> 27;
        x *= 0x94d049bb133111ebul;
        x ^= x >> 31;
        return (int)(x % n);
    }

    private static void PostToClient(Action work)
    {
        if (ClientPostHook is { } hook)
        {
            hook(work);
            return;
        }
        Client.Post(work);
    }

    internal static void OnCreatureTopicPicked(uint entity, uint wireId, bool isRemote)
    {
        if (!isRemote && IsHost)
        {
            if (LocalPlayer() is { IsNone: false } player) PickWork.Enqueue((entity, wireId, player));
        }
        else
        {
            Send(new PickedMsg(entity, wireId));
        }
    }

    internal static void Received(CreatureTalkOpenMsg m)
    {
        if (IsHost) return;
        try
        {
            var menuLine = m.MenuLine.Length > 0 ? SpeechText.FromJson(m.MenuLine) : null;
            var farewell = m.Farewell.Length > 0 ? SpeechText.FromJson(m.Farewell) : null;
            var topics = new CreatureTalkTopic[m.Topics.Length];
            for (var i = 0; i < m.Topics.Length; i++)
            {
                var w = m.Topics[i];
                EntityScreenKind? screen = w.OpenScreen != 0 && Enum.IsDefined((EntityScreenKind)w.OpenScreen)
                    ? (EntityScreenKind)w.OpenScreen
                    : null;
                topics[i] = new CreatureTalkTopic(
                    w.Id,
                    SpeechText.FromJson(w.Label),
                    w.Reply.Length > 0 ? SpeechText.FromJson(w.Reply) : null,
                    (NpcTopicHint)w.Hint,
                    w.Close,
                    screen,
                    new EntityId(w.OpenScreenTarget));
            }
            var speaker = string.IsNullOrWhiteSpace(m.SpeakerName) ? $"Creature #{m.Entity}" : m.SpeakerName;
            var session = new CreatureTalkSession(m.Entity, speaker, menuLine, farewell, topics, IsRemote: true);
            PostToClient(() => CreatureTalkWindow.Open(session));
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or ArgumentException) { }
    }

    internal static void Received(CreatureTalkCloseMsg m)
    {
        if (IsHost) return;
        PostToClient(() => CreatureTalkWindow.CloseIfEntity(m.Entity));
    }

    internal static void EncodeCreatureTalkOpen(CreatureTalkOpenMsg m, NetWriter w)
    {
        if (m.Topics.Length > NpcTopics.MaxTopics) throw new NetFormatException("too many creature topics");
        w.UInt32(m.Entity).String(ClampUtf8(m.SpeakerName, CreatureTalkSpeakerMaxBytes)).String(m.MenuLine).String(m.Farewell)
            .Byte((byte)m.Topics.Length);
        foreach (var t in m.Topics)
            w.UInt32(t.Id).String(t.Label).String(t.Reply).Byte(t.Hint).Bool(t.Close).Byte(t.OpenScreen).UInt32(t.OpenScreenTarget);
    }

    internal static CreatureTalkOpenMsg DecodeCreatureTalkOpen(ref NetReader r)
    {
        var entity = r.UInt32();
        var speaker = r.String(CreatureTalkSpeakerMaxBytes);
        var menuLine = r.String(MaxLineBytes);
        var farewell = r.String(MaxLineBytes);
        var n = r.Byte();
        if (n > NpcTopics.MaxTopics) throw new NetFormatException($"{n} creature topics");
        var topics = new CreatureTopicWire[n];
        for (var i = 0; i < n; i++)
        {
            var id = r.UInt32();
            var label = r.String(MaxLineBytes);
            var reply = r.String(MaxLineBytes);
            var hint = r.Byte();
            if (hint > (byte)NpcTopicHint.MainQuest) throw new NetFormatException($"topic hint {hint}");
            var close = r.Bool();
            var openScreen = r.Byte();
            var openTarget = r.UInt32();
            topics[i] = new CreatureTopicWire(id, label, reply, hint, close, openScreen, openTarget);
        }
        return new CreatureTalkOpenMsg(entity, speaker, menuLine, farewell, topics);
    }

    private static void ForgetCreatureTalk()
    {
        uint[] offers;
        lock (Gate)
        {
            offers = CreatureTalkOffers.ToArray();
            CreatureTalkOffers.Clear();
            CreatureTalkOfferRetryAt.Clear();
            KnownNativeNpcs.Clear();
            KnownCreatures.Clear();
            PendingClassify.Clear();
            PendingSay.Clear();
            ActiveCreatureTalks.Clear();
            CreatureLineOpens.Clear();
            _unknownLookAt = 0;
        }
        foreach (var id in offers) RemoveCreatureOffer(new EntityId(id));
        CreatureTalkWindow.CloseAll();
    }
}
