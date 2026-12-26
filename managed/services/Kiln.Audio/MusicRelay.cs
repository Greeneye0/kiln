// SPDX-License-Identifier: MIT
namespace Kiln;

internal static partial class AudioRelay
{
    // Optional kiln:audio message 7. A negative timeout gives the request back.
    internal sealed record MusicMsg(uint Token, float Volume, long Down, long Up, long Timeout, string Owner, string Reason);
    internal static void EncodeMusic(MusicMsg m, NetWriter w) =>
        w.UInt32(m.Token).Single(m.Volume).Int64(m.Down).Int64(m.Up).Int64(m.Timeout).String(m.Owner).String(m.Reason);
    internal static MusicMsg DecodeMusic(ref NetReader r) =>
        new(r.UInt32(), r.Single(), r.Int64(), r.Int64(), r.Int64(), r.String(), r.String());

    private static readonly Dictionary<uint, MusicControl.Lease> ReceivedMusic = [];
    internal static void ReceiveMusic(MusicMsg m)
    {
        lock (ReceivedMusic)
        {
            foreach (var key in ReceivedMusic.Where(kv => !kv.Value.Live).Select(kv => kv.Key).ToArray())
                ReceivedMusic.Remove(key);
            if (ReceivedMusic.Remove(m.Token, out var old)) old.Dispose();
            if (m.Timeout < 0 || !float.IsFinite(m.Volume)) return;
            try
            {
                if (MusicControl.Hold(null, m.Volume, TimeSpan.FromTicks(m.Down / 100), TimeSpan.FromTicks(m.Up / 100),
                    m.Timeout > 0 ? TimeSpan.FromTicks(Math.Max(1, m.Timeout / 100)) : null, false,
                    m.Reason.Length == 0 ? null : m.Reason, "server/" + m.Owner) is MusicControl.Lease hold)
                    ReceivedMusic[m.Token] = hold;
            }
            catch (KilnUnavailableException e) { AudioLog.Warn(e.Message); }
        }
    }

    internal static IDisposable HoldMusic(ModContext? mod, EntityId player, float volume, TimeSpan down, TimeSpan up,
        TimeSpan? timeout, string? reason)
    {
        if (player.IsNone) throw new ArgumentException("Choose a player.", nameof(player));
        if (!float.IsFinite(volume)) throw new ArgumentOutOfRangeException(nameof(volume));
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        Services.RequireTickThread("Audio.HoldGameMusicFor");
        if (Client.IsHosting && player == Client.LocalPlayer)
            return MusicControl.Hold(mod, volume, down, up, timeout, false, reason);
        Start();
        if (_channel == null) throw new KilnUnavailableException("audio.relay", "The sound relay is unavailable.");
        var msg = new MusicMsg(NextToken(), Math.Clamp(volume, 0, 1), AudioCore.FadeNs(down), AudioCore.FadeNs(up),
            AudioCore.FadeNs(timeout.GetValueOrDefault()), mod?.Info.Id ?? "kiln", reason ?? "");
        var hold = new RemoteHold(mod, player, msg);
        hold.StartRequest();
        return hold;
    }

    private sealed class RemoteHold(ModContext? mod, EntityId player, MusicMsg msg) : IDisposable
    {
        private EventSubscription? _left, _stopping;
        private bool _ended;
        internal void StartRequest()
        {
            lock (this)
            {
                if (mod != null)
                {
                    if (!MusicControl.OnRetiring(mod, Dispose)) return;
                    mod.CallbackFaulted += Fault;
                }
                var outer = ModAttribution.Capture();
                outer.SwitchTo(null);  // Kiln's own handlers, not those of the mod whose call this is
                try
                {
                    _left = Events.On<PlayerLeftEvent>(e => { if (e.Player.Entity == player) End(false); });
                    _stopping = Events.On<ServerStoppingEvent>(_ => Dispose());
                    Send(msg, player);
                }
                catch { End(false); throw; }
                finally { outer.Restore(); }
            }
        }

        private void Fault(ModContext _) => Dispose();
        public void Dispose() => End(true);
        private void End(bool notify)
        {
            lock (this)
            {
                if (_ended) return;
                _ended = true;
                if (mod != null)
                {
                    mod.CallbackFaulted -= Fault;
                    mod.Retiring -= Dispose;
                }
                _left?.Dispose();
                _stopping?.Dispose();
                if (notify) Send(msg with { Timeout = -1 }, player);
            }
        }
    }
}
