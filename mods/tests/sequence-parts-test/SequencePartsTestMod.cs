// SPDX-License-Identifier: MIT
using Kiln;

namespace SequencePartsTest;

/// <summary>Lab only: this server's own content state, applied the way a joining game applies it. The pack changes the first part of a copy of a
/// two-part sequence of the game where the second part has no such event, and the length of each part. Good: "SEQPARTS ok".</summary>
public sealed class SequencePartsTestMod : Mod
{
    private int _steps;
    private bool _done;

    public override void OnLoad() => Context.Tick.Post += Look;
    public override void OnUnload() => Context.Tick.Post -= Look;

    private void Look(in TickInfo tick)
    {
        if (_done || Content.Status() is not { Ready: true } || ++_steps < 100) return;
        _done = true;
        var before = Lengths();
        var trip = ContentSync.CheckRoundTrip();
        var after = Lengths();
        foreach (var problem in trip.Problems) Log.Warn($"SEQPARTS problem: {problem}");
        Log.Info($"SEQPARTS {(trip.Ok && before == "2.1 1.7" && after == before ? "ok" : "FAILED")}: round trip {(trip.Ok ? "clean" : "not clean")}, lengths {before}, then {after}");
        Log.Info("SEQPARTS END");
    }

    private static string Lengths() => FormattableString.Invariant(
        $"{Content.Sequences.Get("sequence-parts.move")?.GetNumber("length"):0.0#} {Content.Sequences.Get("sequence-parts.move#1")?.GetNumber("length"):0.0#}");
}
