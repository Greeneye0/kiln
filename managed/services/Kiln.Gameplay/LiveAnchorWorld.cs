// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

internal sealed class LiveAnchorWorld : IAnchorWorld
{
    private GrappleStages? _server, _host;
    private long _world;
    public bool Draining => _server != null;
    private static GrappleLayout? _layout;
    internal static GrappleLayout? Layout()
    {
        if (_layout != null || !GameTypes.Available) return _layout;
        try { return _layout = new(GrappleLayout.Shape.Of); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or OverflowException) { return null; }
    }

    public ulong Session(EntityId p)
    {
        if (!p.IsPlayer || !ServerWorldLinks.Here || Layout() == null || !Players.Available ||
            Players.Find(p) is not { InGame: true } player) return 0;
        if (Game.IsHostPlayer(p))
            return Capabilities.Is(Systems.PredictionCapability) ? PlayerIdentity.SessionValue(player) : 0;
        if (AnchorSync.Peer(p) is not { } peer) return 0;
        try { return GrappleNet.Assignment(peer, player, Players.Diagnostics.RawSlot(player.Slot)); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return 0; }
    }

    public bool? Knows(RideSlot slot) => BodySlots.Readable ? BodySlots.Number(slot.Name) != null : null;

    public AnchorPlace? Locate(EntityRef body, AnchorSpot spot, ref AttachmentOffset? last)
    {
        try { return body.IsNone || !body.HasSerial || EntityRef.Of(body.Id) != body ? null : Place(body.Id, spot, ref last); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return null; }
    }

    internal static AnchorPlace? Place(EntityId body, AnchorSpot spot, ref AttachmentOffset? last)
    {
        if (World.Transform(body) is not { } frame) return null;
        if (spot.Slot is { } chosen)
        {
            // The joint as it is now, never the model at rest. Until it can be read, the last place it was read at.
            var now = BodySlots.Number(chosen.Name) is { } number ? BodySlots.Place(body, number) : null;
            last = now ?? last;
            return new(last is { } at ? spot.At(frame.Position, frame.Rotation, at) : frame.Position, now != null);
        }
        var point = frame.Position.ToVector3();
        var live = true;
        if (spot.From.JointName is { } name)
        {
            if (OfferReach.Geometry?.Invoke(body, spot.From) is { } geometry)
            {
                if (geometry.Pose is not { Valid: true } pose) return null;
                point = pose.Center;
                live = !geometry.AtRest;
            }
            else
            {
                if (BodySlots.Number(name) is not { } slot || BodySlots.Place(body, slot) is not { } place) return null;
                point += Vector3.Transform(place.Position, frame.Rotation);
            }
        }
        return new(WorldPosition.From(point + Vector3.Transform(spot.Offset, frame.Rotation)), live);
    }

    // Use an existing, stationary id already visible in SlotSelection. No write to the
    // inventory, no spawned entity, no grid entry or collision. Never borrow an actor.
    private static uint Page(EntityId p, GrappleLayout layout)
    {
        Span<byte> bars = stackalloc byte[2 * sizeof(uint)];
        if (!World.TryReadAt(p, "SlotSelection", layout.Bars, bars)) return 0;
        foreach (var id in MemoryMarshal.Cast<byte, uint>(bars))
        {
            EntityId page = new(id);
            if (!page.IsNone && !page.IsPlayer && World.Has(page, "Inventory") &&
                !World.Has(page, "Velocity") && !World.Has(page, "ServerToggleState")) return id;
        }
        return 0;
    }

    private static byte? Travel(EntityId p)
    {
        Span<byte> value = stackalloc byte[1];
        return _layout != null && World.TryReadAt(p, "TeleportCount", _layout.Travel, value) ? value[0] : null;
    }

    private static bool Clear(WorldPosition from, WorldPosition to)
    {
        try
        {
            while (from.DistanceTo(to) is var length && length > .001)
            {
                var t = Math.Min(1, (Queries.MaxRayLength - .01) / length);
                var end = t == 1 ? to : new WorldPosition(from.X + t * (to.X - from.X),
                    from.Y + t * (to.Y - from.Y), from.Z + t * (to.Z - from.Z));
                if (Queries.LineOfSightBetween(from, end) is not { Ok: true, Visible: true }) return false;
                from = end;
            }
            return true;
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException) { return false; }
    }

    private static GrappleAnchor? Choose(IReadOnlyList<GrappleAnchor> points, EntityId p, ulong session)
    {
        if (World.Position(p) is not { } feet || PlayerStates.InputSessionOf(p) is not { } input) return null;
        var sample = PlayerStates.InputOf(input);
        if ((sample.Fields & PlayerInputFields.Look) == 0) return null;
        WorldPosition eyes = new(feet.X, feet.Y + 1.5, feet.Z);
        GrappleAnchor? best = null;
        var score = .9f;
        foreach (var a in points)
        {
            if (!a.Allows(p, session, feet)) continue;
            var direction = Vector3.Normalize(a.Position.ToVector3() - eyes.ToVector3());
            var dot = Vector3.Dot(direction, sample.Look);
            if (!(dot > score) || !Clear(eyes, a.Position)) continue;
            best = a;
            score = dot;
        }
        return best;
    }

    public bool Prepare(IReadOnlyList<GrappleAnchor> anchors)
    {
        if (_world != Lifecycle.ServerSession || !Lifecycle.IsServerRunning)
        {
            Stop();
            _world = Lifecycle.ServerSession;
        }
        if (anchors.Count == 0 && _server == null) return false;
        if (Layout() is not { } layout) return false;
        _server ??= new(WorldKind.Server, layout);
        var ready = _server.Ready();
        foreach (var (p, line) in _server.Lines)
        {
            if (line.Current == null)
            {
                // Give a retired Update the next run of the program to do Exit, and an offer the next one to go.
                if (!line.Shown && (line.Ended || !(line.Taken || line.Held)) || ++line.Draining > 2) Drop(p);
            }
            else if (Session(p) != line.Session) Drop(p);
        }
        if (anchors.Count == 0 && _server.Lines.IsEmpty)
        {
            Stop();
            return false;
        }
        if (anchors.Count > 0)
            foreach (var player in Players.All)
            {
                var p = player.Entity;
                if (!player.InGame || !p.IsPlayer) continue;
                var session = Session(p);
                if (session == 0) continue;
                _server.Lines.TryGetValue(p, out var old);
                if (old != null && old.Current == null) continue;
                var local = Game.IsHostPlayer(p);
                if (local) _host ??= new(WorldKind.Prediction, layout);
                var ok = ready && (!local || _host!.Ready()) && !player.IsDead && !Players.IsDowned(p);
                var page = ok ? Page(p, layout) : 0;
                var active = old is { Held: true } or { Taken: true };
                var a = page == 0 ? null : active ? anchors.FirstOrDefault(a => a.Id == old!.Id) : Choose(anchors, p, session);
                if (a == null || (old != null && old.Page != page))
                {
                    if (old != null) Release(p, old.Id);
                    continue;
                }

                var f = new GrappleFrame(p, AnchorSync.Next(), a.Id, page, a.ShowsRope ? a.Entity.Id.Value : 0, a.Position, a.Velocity,
                    PlayerStates.ServerTimeNs(p));
                if (old == null || old.Id != a.Id || old.Page != page)
                {
                    _server.Lines[p] = new(f, session) { Travel = Travel(p) };
                    if (local) _host!.Lines[p] = new(f, session);
                }
                else
                {
                    old.Follow(f, Travel(p));
                    if (local && _host!.Lines.TryGetValue(p, out var prediction)) prediction.Current = f;
                }
                if (!local) AnchorSync.Send(f);
                if (old is { Held: true } && Environment.TickCount64 - old.Told >= 100)
                {
                    (old.Told, old.Last) = (Environment.TickCount64, a.Position);
                    AnchorSync.Tell(GrappleNews.Of(a, p), a.Position);
                }
            }
        return true;
    }

    public IReadOnlyList<AnchorObservation> Observe(ulong id)
    {
        List<AnchorObservation> result = [];
        if (_server == null) return result;
        foreach (var (p, line) in _server.Lines)
        {
            if (line.Id != id || Session(p) != line.Session) continue;
            if (!line.Held)
            {
                if (line.Ended) Drop(p);
                continue;
            }
            var feet = World.Position(p);
            var lost = Players.Find(p)?.IsDead == true || Players.IsDowned(p) ? GrappleChangeKind.Died :
                feet == null || line.Travelled(Travel(p)) ? GrappleChangeKind.Travel :
                line.Current == null ? GrappleChangeKind.Cancelled : (GrappleChangeKind?)null;
            // An Update can enter and exit within the same step. Let the actual feet
            // decide arrival before classifying a short shot as cancelled.
            if (feet is { } at && lost == null) result.Add(new(p, line.Session, at, null));
            if (lost != null || line.Ended)
            {
                result.Add(new(p, line.Session, feet, lost ?? GrappleChangeKind.Cancelled));
                Release(p, id);
            }
        }
        return result;
    }

    public void Remove(ulong id)
    {
        if (_server == null) return;
        foreach (var p in _server.Lines.Keys) Release(p, id);
    }

    public void Release(EntityId player, ulong id)
    {
        if (_server == null || !_server.Lines.TryGetValue(player, out var line) || line.Id != id || line.Current == null) return;
        line.Current = null;
        Quiet(player, line);
        if (_host != null && _host.Lines.TryGetValue(player, out var prediction)) prediction.Current = null;
        else AnchorSync.Send(new(player, AnchorSync.Next(), 0, 0, 0, default, default, 0));
    }

    private static void Quiet(EntityId player, GrappleStages.Line line)
    {
        if (line.Told == 0) return;
        line.Told = 0;
        AnchorSync.Tell(GrappleNews.End(player), line.Last);
    }

    private void Drop(EntityId player)
    {
        if (_server != null && _server.Lines.TryRemove(player, out var line)) Quiet(player, line);
        _host?.Lines.TryRemove(player, out _);
    }

    private void Stop()
    {
        _server?.Dispose();
        _host?.Dispose();
        _server = _host = null;
    }
}
