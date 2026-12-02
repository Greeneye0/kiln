// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Kiln;

namespace AttachmentObserver;

// Test fixture for the driver and observer logs. By default this samples the local player.
// A decimal entity ID in the fixture's data directory (subject.txt) selects another subject for this load.
// The stamp and complete component bytes let a server trace be compared without assuming a client layout.
public sealed class AttachmentObserverMod : Mod
{
    private uint subjectOverride;
    private uint pendingSession;
    private long lastSample;
    private KilnTask<string>? pending;

    public override void OnLoad()
    {
        var path = Path.Combine(Context.DataDirectory, "subject.txt");
        if (File.Exists(path) && !uint.TryParse(File.ReadAllText(path).Trim(), out subjectOverride))
        {
            Log.Warn("attachment-observer: invalid subject.txt");
            return;
        }
        Client.Tick += Tick;
    }

    public override void OnUnload()
    {
        Client.Tick -= Tick;
        pending?.Cancel();
        pending = null;
    }

    private void Tick(in TickInfo frame)
    {
        if (pending is not null)
        {
            if (!pending.GetAwaiter().IsCompleted) return;
            if (Client.InGame && Client.ClientWorldSession == pendingSession)
            {
                if (pending.State == KilnTaskState.Completed) Log.Info(pending.Result);
                else Log.Warn($"attachment-observer: read task {pending.State} {pending.Fault?.Message}");
            }
            pending = null;
        }
        if (!Client.InGame || Stopwatch.GetElapsedTime(lastSample).TotalMilliseconds < 500) return;
        var subject = subjectOverride == 0 ? Client.LocalPlayer : new EntityId(subjectOverride);
        if (subject.IsNone) return;
        lastSample = Stopwatch.GetTimestamp();
        var session = Client.ClientWorldSession;
        var step = frame.Step;
        var local = Client.LocalPlayer;
        pendingSession = session;
        pending = Context.Tasks.Run("attachment-observation", _ => Task.FromResult(
            $"attachment-observer session={session} frame={step} local={local} subject={subject} " +
            $"{ReadWorld(WorldKind.Client, subject)} {ReadWorld(WorldKind.Prediction, subject)}"));
    }

    private static string ReadWorld(WorldKind world, EntityId subject)
    {
        var opened = WorldConcurrent.Open(subject, world);
        if (!opened.IsOk) return $"{world}[open={opened.Status}, relations=unknown]";
        var entity = opened.Value;
        Span<byte> buffer = stackalloc byte[256];
        var current = WorldConcurrent.ReadBytes(entity, "CurrentTransform", buffer);
        var render = WorldConcurrent.ReadBytes(entity, "RenderTransform", buffer);
        var hasControl = current.Status == ReadStatus.Ok || render.Status == ReadStatus.Ok;
        var root = Read(entity, "EntityAttachment", buffer, hasControl);
        var serverSlot = Read(entity, "ServerSlotAttachment", buffer, hasControl);
        var slot = Read(entity, "SlotAttachment", buffer, hasControl);
        var valid = WorldConcurrent.Validate(entity);
        return valid != ReadStatus.Ok ? $"{world}[end={valid}, relations=unknown]" :
            $"{world}[session={entity.Session},generation={entity.Generation},current={current.Status}," +
            $"render={render.Status},root={root},serverSlot={serverSlot},slot={slot}]";
    }

    private static string Read(ConcurrentEntity entity, string name, Span<byte> buffer,
        bool hasControl)
    {
        var copy = WorldConcurrent.ReadBytes(entity, name, buffer);
        if (copy.Status == ReadStatus.Absent && !hasControl) return "unknown(Absent,control unreadable)";
        if (copy.Status != ReadStatus.Ok) return copy.Status.ToString();
        return $"present({Convert.ToHexString(buffer[..copy.Written])})";
    }
}
