// SPDX-License-Identifier: MIT
using System.Text.Json;
using Kiln;

public sealed class PlayerInputTestMod : Mod
{
    private readonly Dictionary<EntityId, PlayerInputSession> _sessions = [];
    private readonly Dictionary<(EntityId, string), PlayerInputSample> _last = [];

    public override void OnLoad()
    {
        Log.Info($"fields {(uint)PlayerStates.InputFields}");
        Context.Tick.Pre += (in TickInfo tick) => Read("Pre", tick.Step);
        Context.Tick.Post += (in TickInfo tick) => Read("Post", tick.Step);
    }

    private void Read(string phase, ulong step)
    {
        foreach (var player in Players.All)
        {
            if (PlayerStates.InputSessionOf(player.Entity) is not { } session) continue;
            if (_sessions.TryGetValue(player.Entity, out var old) && old != session)
                Write("Retired", step, player.Entity, PlayerStates.InputOf(old));
            _sessions[player.Entity] = session;
        }

        foreach (var (entity, session) in _sessions)
        {
            var sample = PlayerStates.InputOf(session);
            var key = (entity, phase);
            if (_last.TryGetValue(key, out var old) &&
                old with { ReadStep = sample.ReadStep, SampleStep = sample.SampleStep } == sample) continue;
            _last[key] = sample;
            Write(phase, step, entity, sample);
        }
    }

    private void Write(string phase, ulong step, EntityId entity, PlayerInputSample sample) =>
        Log.Info(JsonSerializer.Serialize(new
        {
            phase, step, entity = entity.Value, status = sample.Status.ToString(), source = sample.Source.ToString(),
            fields = (uint)sample.Fields, sample.SampleStep, sample.ReadStep, x = sample.Move.X, y = sample.Move.Y,
            lookX = sample.Look.X, lookY = sample.Look.Y, lookZ = sample.Look.Z,
            held = (uint)sample.Held, pressed = (uint)sample.Pressed, released = (uint)sample.Released,
        }));
}
