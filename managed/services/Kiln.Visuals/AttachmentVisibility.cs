// SPDX-License-Identifier: MIT
// Server-owned visibility lifetimes. A single short-lived display snapshot
// per client composes all live requests without editing a game component.
using System.Reflection;
using Row = Kiln.VisualsNative.AttachmentHide;

namespace Kiln;

internal static unsafe partial class VisualsRuntime
{
    private sealed class HideRequest(ulong owner, CreatureAttachment attachment, long until) : IDisposable
    {
        public readonly ulong Owner = owner;
        public readonly CreatureAttachment Attachment = attachment;
        public readonly long Until = until;

        public void Dispose()
        {
            lock (StateLock)
            {
                if (!HiddenAttachments.Remove(this)) return;
                _attachmentDirty = true;
                if (HiddenAttachments.Count == 0 && _host.IsHosting && _attachmentServer == null)
                    ClearAttachmentDisplayLocked();
            }
        }
    }

    private static readonly HashSet<HideRequest> HiddenAttachments = [];
    private static readonly HashSet<ulong> RetiredAttachmentOwners = [];
    private static NetChannel? _attachmentChannel;
    private static bool _attachmentDirty;
    private static long _nextAttachmentRefresh;
    private static ulong _attachmentRevision;
    private static ulong _attachmentDisplayOwner;
    private static uint _attachmentClient;
    private static long _attachmentDeadline;
    private static bool _attachmentDisplayed;
    private static NetPeer? _attachmentServer;
    private static AttachmentWire.Receiver? _attachmentReceiver;

    internal static Func<long>? AttachmentClock;
    internal static Func<CreatureAttachment, int>? OfflineAttachmentCurrent;
    private static long AttachmentNow => AttachmentClock?.Invoke() ?? Environment.TickCount64;
    private static long SaturatingAdd(long a, long b) => a > 0 && b > long.MaxValue - a ? long.MaxValue : a + b;

    internal static IDisposable HideAttachment(CreatureAttachment attachment, TimeSpan duration, Assembly caller)
    {
        const string api = "CreatureAttachment.Hide";
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        RequireServerTick(api);
        if (!ServerWorldLinks.Here) throw new InvalidOperationException($"{api} requires a server world");
        EnsureStarted();
        var owner = RequireOwner(api, caller, out var mod);
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        WatchMod(mod);
        lock (StateLock)
        {
            if (mod is { Alive: false } || RetiredAttachmentOwners.Contains(owner))
            {
                if (mod is not null) WatchedMods.Remove(mod);
                throw new InvalidOperationException("the mod is unloading");
            }
            if (OfflineAttachmentCurrent == null && VisualsNative.TVisibility == null)
                throw VisualsCaps.Off(CreatureAttachments.VisibilityCapability, "kiln.visuals lacks timed attachment visibility");
            var rc = CheckCurrent(attachment);
            if (rc == VisualsNative.ErrUnavailable)
                throw VisualsCaps.Off(CreatureAttachments.VisibilityCapability, "kiln.visuals timed attachment visibility is unavailable");
            if (rc == VisualsNative.ErrWrongThread)
                throw new InvalidOperationException($"{api} runs on the tick thread");
            if (rc != VisualsNative.Ok)
                throw new InvalidOperationException($"{api} requires a live, independently drawn attachment on the same creature");
            var now = AttachmentNow;
            var until = SaturatingAdd(now, (long)Math.Ceiling(duration.TotalMilliseconds));
            var request = new HideRequest(owner, attachment, until);
            HiddenAttachments.Add(request);
            _attachmentDirty = true;
            return request;
        }
    }

    private static int CheckCurrent(CreatureAttachment attachment)
    {
        if (OfflineAttachmentCurrent is { } fake) return fake(attachment);
        var t = VisualsNative.TVisibility;
        if (t == null) return VisualsNative.ErrUnavailable;
        var row = attachment.Identity;
        return AttachmentWire.ValidIdentity(row) ? t->AttachmentCurrent(&row) : VisualsNative.ErrInvalidArgument;
    }

    private static bool IsCurrent(CreatureAttachment attachment) => CheckCurrent(attachment) == VisualsNative.Ok;

    internal static bool SameOfflineAttachment(CreatureAttachment a, CreatureAttachment b) =>
        a.Parent == b.Parent && a.Point == b.Point && a.TemplateName == b.TemplateName &&
        a.Identity.Child == b.Identity.Child && a.Identity.Incarnation == b.Identity.Incarnation &&
        a.Identity.Session == b.Identity.Session;

    internal static bool IsAttachmentHiddenOffline(CreatureAttachment attachment)
    {
        lock (StateLock)
            return OfflineAttachmentCurrent != null && IsCurrent(attachment) &&
                   HiddenAttachments.Any(h => SameOfflineAttachment(h.Attachment, attachment) && h.Until > AttachmentNow);
    }

    private static void OpenAttachmentChannel()
    {
        if (_attachmentChannel != null) return;
        var channel = Network.Channel(AttachmentWire.Channel, required: false, maxMessageBytes: VisualsWire.MaxMessageBytes);
        channel.OnRaw(OnAttachmentMessage);
        channel.Ready += peer =>
        {
            if (peer.IsServer || IsLocalHostPeer(peer, _host.IsHosting, _host.LocalPlayer)) return;
            lock (StateLock)
                if (HiddenAttachments.Count != 0) _attachmentDirty = true;
        };
        _attachmentChannel = channel;
    }

    private static void PumpAttachments()
    {
        Row[] snapshot;
        ulong revision;
        lock (StateLock)
        {
            if (HiddenAttachments.Count == 0 && !_attachmentDirty) return;
            var now = AttachmentNow;
            if (HiddenAttachments.RemoveWhere(h => h.Until <= now || !IsCurrent(h.Attachment)) != 0)
                _attachmentDirty = true;
            if (_host.IsHosting && _attachmentDisplayed && _host.ClientWorldSession != _attachmentClient)
                _attachmentDirty = true;
            if (!_attachmentDirty && now < _nextAttachmentRefresh) return;
            _attachmentDirty = false;
            _nextAttachmentRefresh = SaturatingAdd(now, AttachmentWire.LifetimeMs / 4);
            if (OfflineAttachmentCurrent != null) return;

            var byChild = new SortedDictionary<uint, Row>();
            foreach (var h in HiddenAttachments)
            {
                var a = h.Attachment.Identity;
                var remaining = (uint)Math.Min(h.Until - now, AttachmentWire.LifetimeMs);
                if (!byChild.TryGetValue(a.Child, out var previous) || previous.RemainingMs < remaining)
                    byChild[a.Child] = new Row { Attachment = a, RemainingMs = remaining };
            }
            snapshot = [.. byChild.Values];
            revision = ++_attachmentRevision;
            if (_host.IsHosting) DisplayAttachmentsLocked(_host.ClientWorldSession, snapshot);
            else if (_attachmentServer == null && _attachmentDisplayed) ClearAttachmentDisplayLocked();
        }
        if (_attachmentChannel is not { } channel || !Network.Available || (_host.IsClient && !_host.IsHosting)) return;
        List<byte[]>? chunks = null;
        foreach (var peer in Network.Peers)
        {
            if (peer.IsServer || peer.State != NetPeerState.Ready || !peer.HasChannel(AttachmentWire.Channel) ||
                IsLocalHostPeer(peer, _host.IsHosting, _host.LocalPlayer)) continue;
            chunks ??= AttachmentWire.Encode(revision, snapshot, channel.MaxMessageBytes);
            foreach (var bytes in chunks)
                if (!channel.SendRaw(peer, AttachmentWire.Snapshot, bytes)) break;
        }
    }

    private static void OnAttachmentMessage(NetContext ctx, ushort id, ReadOnlySpan<byte> body) =>
        ReceiveAttachments(ctx.Sender, Network.Server, ctx.Direction, id, body);

    internal static void ReceiveAttachments(NetPeer sender, NetPeer? server, NetDirection direction,
        ushort id, ReadOnlySpan<byte> body)
    {
        if (direction != NetDirection.ToClient || !sender.IsServer || sender.State != NetPeerState.Ready ||
            !ReferenceEquals(sender, server) || id != AttachmentWire.Snapshot ||
            !_host.IsClient || _host.IsHosting || !_host.InGame) return;
        lock (StateLock)
        {
            var client = _host.ClientWorldSession;
            if (client == 0) return;
            if (_attachmentClient != client || !ReferenceEquals(_attachmentServer, sender))
            {
                ResetAttachmentClientLocked();
                _attachmentClient = client;
                _attachmentServer = sender;
            }
            var receiver = _attachmentReceiver ??= new();
            if (receiver.Accept(body, AttachmentNow, out var snapshot) && snapshot != null)
                DisplayAttachmentsLocked(client, snapshot);
        }
    }

    private static void DisplayAttachmentsLocked(uint client, Row[] rows)
    {
        var t = VisualsNative.TVisibility;
        if (t == null) return;
        if (rows.Length == 0 || client == 0)
        {
            ClearAttachmentDisplayLocked();
            return;
        }
        if (_attachmentDisplayOwner == 0) _attachmentDisplayOwner = _host.CreateSyncOwner();
        if (_attachmentDisplayOwner == 0) return;
        fixed (Row* p = rows)
        {
            if (t->HideAttachments(_attachmentDisplayOwner, client, p, (uint)rows.Length) != VisualsNative.Ok)
            {
                ClearAttachmentDisplayLocked();
                return;
            }
        }
        _attachmentClient = client;
        _attachmentDeadline = SaturatingAdd(AttachmentNow, rows.Max(r => r.RemainingMs));
        _attachmentDisplayed = true;
    }

    private static void ClearAttachmentDisplayLocked()
    {
        if (_attachmentDisplayOwner != 0 && _attachmentDisplayed)
        {
            var t = VisualsNative.TVisibility;
            if (t != null) t->HideAttachments(_attachmentDisplayOwner, 0, null, 0);
        }
        _attachmentDeadline = 0;
        _attachmentDisplayed = false;
    }

    private static void PumpAttachmentClientLocked()
    {
        if (_attachmentClient == 0 && !_attachmentDisplayed) return;
        if (!_host.InGame || _attachmentClient != _host.ClientWorldSession ||
            (_attachmentServer != null
                ? (_host.IsHosting || !ReferenceEquals(_attachmentServer, Network.Server))
                : !_host.IsHosting))
            ResetAttachmentClientLocked();
        else if (_attachmentDisplayed && AttachmentNow >= _attachmentDeadline)
            ClearAttachmentDisplayLocked();
    }

    private static void OnAttachmentWorldResetLocked()
    {
        if (HiddenAttachments.Count != 0)
        {
            HiddenAttachments.Clear();
            _attachmentDirty = true;
        }
        if (_attachmentServer == null && _attachmentDisplayed)
            ClearAttachmentDisplayLocked();
    }

    private static void OnAttachmentOwnerRetiredLocked(ulong owner)
    {
        RetiredAttachmentOwners.Add(owner);
        if (HiddenAttachments.RemoveWhere(h => h.Owner == owner) != 0)
        {
            _attachmentDirty = true;
            if (HiddenAttachments.Count == 0 && _host.IsHosting && _attachmentServer == null)
                ClearAttachmentDisplayLocked();
        }
    }

    private static bool HasAttachmentClientStateLocked() => _attachmentClient != 0 || _attachmentDisplayed;

    private static void ResetAttachmentClientLocked()
    {
        ClearAttachmentDisplayLocked();
        _attachmentServer = null;
        _attachmentReceiver = null;
        _attachmentClient = 0;
    }

    private static void StopAttachmentsLocked()
    {
        HiddenAttachments.Clear();
        _attachmentDirty = false;
        _nextAttachmentRefresh = 0;
        ResetAttachmentClientLocked();
    }

    private static void ResetAttachmentsLocked()
    {
        StopAttachmentsLocked();
        RetiredAttachmentOwners.Clear();
        _attachmentDisplayOwner = _attachmentRevision = 0;
        try { _attachmentChannel?.Dispose(); } catch { /* closing on reset */ }
        _attachmentChannel = null;
        AttachmentClock = null;
        OfflineAttachmentCurrent = null;
    }
}
