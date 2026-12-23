// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json;
using Kiln;

namespace VfxCapacityTest;

/// <summary>Plays this mod's numbered effects on request (README.md). The effects are in blocks/vfx.json, written by
/// generate.py; effect N is <c>cap_N</c>. Nothing plays by itself and nothing is defined late. Host the world.</summary>
public sealed class VfxCapacityFixture : Mod
{
    private const string GameEffect = "Explosion_Player_Spell_Fireball_1";
    private const int Repeats = 200;
    private int _count;

    public override void OnLoad()
    {
        if (!Client.Available || !Client.IsClient) return; // a dedicated server only needs the same package
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Context.Info.Directory, "blocks", "vfx.json"))))
            _count = doc.RootElement.GetProperty("vfx").EnumerateObject().Count();
        KeyBindings.Register("vfx-cap.437", "Shift+F7", () => Client.Post(() => Play(437)), "VFX room test: effect 437 (red)");
        KeyBindings.Register("vfx-cap.438", "Shift+F8", () => Client.Post(() => Play(438)), "VFX room test: effect 438 (green)");
        KeyBindings.Register("vfx-cap.last", "Shift+F9", () => Client.Post(() => Play(_count)), "VFX room test: the last effect");
        KeyBindings.Register("vfx-cap.left-out", "Shift+F10", () => Client.Post(PlayLeftOut), $"VFX room test: a left-out effect {Repeats} times");
        KeyBindings.Register("vfx-cap.game", "Shift+F11", () => Client.Post(PlayGameEffect), "VFX room test: a game effect");
        Log.Info($"vfx-cap-test: {_count} effects; Shift+F7 plays 437, Shift+F8 438, Shift+F9 the last, Shift+F10 a left-out one {Repeats} times, Shift+F11 a game effect");
    }

    private VfxId Numbered(int number) => VfxId.Named(Context, $"cap_{number:0000}");

    private void Play(int number)
    {
        var budget = Vfx.ResourceBudget;
        var b = budget.Budget;
        Log.Info($"vfx-cap-test: budget ok={budget.Ok} {budget.Reason} capacity={b.Capacity} expanded={b.Expanded} game={b.GameUsed} kiln={b.KilnUsed} reserved={b.Reserved} available={b.Available}");
        Log.Info($"vfx-cap-test: {Capabilities.Why("vfx.expanded_room")}");
        if (number > _count) { Log.Warn($"vfx-cap-test: this package has {_count} effects, not {number}"); return; }
        var id = Numbered(number);
        if (!Vfx.IsKnown(id)) { Log.Warn($"vfx-cap-test: the game does not have effect {number}: it was left out"); return; }
        Ahead(at => Log.Info($"vfx-cap-test: play effect {number} ({id}): handle {Vfx.PlayAt(id, at, lifetime: TimeSpan.FromSeconds(3))}"));
    }

    // An effect the game was never given, the way data plays one: through the FxController, past Kiln's own check, so the
    // guard in the game's path has to stop it each time. The seam is Kiln's test one.
    private void PlayLeftOut()
    {
        var id = Numbered(_count);
        if (Vfx.IsKnown(id)) { Log.Warn("vfx-cap-test: the game has the last effect: this key is for a start that left it out"); return; }
        Ahead(at => _ = Repeat(id.Guid, at));
    }

    private async Task Repeat(Guid unknown, WorldPosition at)
    {
        var before = Vfx.Status().Refused;
        for (var i = 0; i < Repeats; ++i)
        {
            Client.Post(() => VfxTestSeams.GuardThroughFxController(unknown, at));
            await Task.Delay(20);
        }
        await Task.Delay(1000);
        Log.Info($"vfx-cap-test: played a left-out effect {Repeats} times: {Vfx.Status().Refused - before} refused by the guard");
    }

    private void PlayGameEffect() =>
        Ahead(at => Log.Info($"vfx-cap-test: play {GameEffect}: handle {Vfx.PlayAt(VfxId.Game(GameEffect), at)}"));

    // World.Transform belongs to the world's tick thread and playing to the client thread (as vfx-test does).
    private void Ahead(Action<WorldPosition> play)
    {
        if (!Client.IsHosting) { Log.Warn("vfx-cap-test: host a world first"); return; }
        Context.Scheduler.Post(() =>
        {
            if (World.Transform(Client.LocalPlayer) is not { } t) { Log.Warn("vfx-cap-test: the local player has no position"); return; }
            var forward = Vector3.Transform(Vector3.UnitZ, t.Rotation);
            var at = new WorldPosition(t.Position.X + forward.X * 5, t.Position.Y + 1.0, t.Position.Z + forward.Z * 5);
            Client.Post(() => play(at));
        });
    }
}
