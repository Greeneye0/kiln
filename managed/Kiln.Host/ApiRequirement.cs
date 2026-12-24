// SPDX-License-Identifier: MIT
// Whether a mod's apiVersion admits the running mod API (Kiln 1.0 compatibility). Resolver.cs asks it; kiln-manage's
// semver.rs ApiRequirement is the Rust port. Both run schema/fixtures/semver/api-requirement.json, whose "finalZeroApi" is the
// one recorded cutoff: FinalZeroApi here, FINAL_ZERO_API in semver.rs (ApiRequirementTests and parity.rs keep all three equal).
//
// The rule, on top of the manifest's own range (Manifest.ApiRange: a bare version reads as VersionRange.AtLeastSameMajor):
// a bare 0.x apiVersion ("0.2", "0.2.69") up to the last 0.x mod API also admits a stable 1.x mod API, so a 0.x mod loads
// on Kiln 1.x without a repack. Never 2.x. Only a bare version gets it: an explicit range, an exact pin and a wildcard keep
// their meaning. A pre-release runtime API (1.1.0-beta.1) is not stable and gets the same-major reading only; build metadata
// never counts. A floor is read as its release, as AtLeastSameMajor reads it. The kiln dependency, features, the side,
// library bindings (LibraryTarget.Refusal) and the Gate generation are checked as before, after this.
namespace Kiln.Host;

internal static class ApiRequirement
{
    /// <summary>The final 0.x mod API, recorded in the change that bumps Kiln's mod API to 1.0.0 (and never again). Null while
    /// the API is 0.x: the cutoff is then the API this Kiln was built with, so each patch train's bump-api moves it.</summary>
    public const string? FinalZeroApi = "0.2.76";

    /// <summary>The last 0.x mod API whose bare floor a stable 1.x API admits (<see cref="Cutoff"/> of
    /// <see cref="FinalZeroApi"/> and <see cref="Kiln.Mods.RuntimeApiVersion"/>). Null: no 0.x floor is carried.</summary>
    public static SemVersion? LastZeroApi { get; } = Cutoff(FinalZeroApi, Kiln.Mods.RuntimeApiVersion);

    /// <summary>This build's own mod API (what an update of Kiln brings).</summary>
    public static SemVersion? OwnApi { get; } = SemVersion.TryParse(Kiln.Mods.RuntimeApiVersion, out var own) ? own : null;

    /// <summary>The cutoff from the recorded final 0.x API and the API stamp: the recorded one when it is a 0.x release,
    /// else the stamp while it is 0.x. Null when neither: a 1.x stamp with nothing recorded (ApiRequirementTests fails
    /// first) or a recorded value that is not a 0.x release.</summary>
    public static SemVersion? Cutoff(string? finalZero, string stamp)
    {
        if (finalZero is not null)
            return SemVersion.TryParse(finalZero, out var f) && f.Major == 0 && !f.IsPrerelease && f.Build.Length == 0 ? f : null;
        return SemVersion.TryParse(stamp, out var s) && s.Major == 0 ? s : null;
    }

    /// <summary>Whether <paramref name="m"/>'s apiVersion admits <paramref name="runtime"/>, with this Kiln's cutoff.</summary>
    public static bool Admits(Manifest m, SemVersion runtime) => Admits(m, runtime, LastZeroApi);

    /// <summary>Whether <paramref name="m"/>'s apiVersion admits <paramref name="runtime"/>, with the cutoff
    /// <paramref name="lastZero"/>: its range as written, or the 0.x floor carried to a stable 1.x API.</summary>
    public static bool Admits(Manifest m, SemVersion runtime, SemVersion? lastZero) =>
        m.ApiRange.Satisfies(runtime) || (SemVersion.TryParse(m.ApiVersion, out var floor) && CarriesZeroFloor(floor, runtime, lastZero));

    /// <summary>Whether updating Kiln from <paramref name="runtime"/> to <paramref name="own"/> (or later) would load
    /// <paramref name="m"/> (parity with kiln-manage's <c>semver::update_helps</c>): a bounded 0.x range on an old 0.x
    /// game gets "Update Kiln" only when <paramref name="own"/> (or a later Kiln) would actually load it.</summary>
    public static bool UpdateHelps(Manifest m, SemVersion runtime, SemVersion? lastZero, SemVersion? own)
    {
        if (Admits(m, runtime, lastZero)) return false;
        if (own is { } o && o > runtime)
            return Admits(m, o, lastZero) || !m.ApiRange.EndsBelow(o);
        return !m.ApiRange.EndsBelow(runtime);
    }

    /// <summary>What to do about a refusal, to put after "needs Kiln API X; this Kiln provides API Y", using this build's
    /// <see cref="OwnApi"/>.</summary>
    public static string Advice(Manifest m, SemVersion runtime, SemVersion? lastZero) =>
        Advice(m, runtime, lastZero, OwnApi);

    /// <summary>What to do about a refusal, to put after "needs Kiln API X; this Kiln provides API Y"; empty when there is
    /// no one thing to say (a gap in the range, a range past 0.x that this Kiln is past, or a bounded 0.x range that an
    /// update to <paramref name="own"/> would jump past). The line the mod's author is asked to write is offered only where
    /// it loads: not on Kiln 2.x, nor on a pre-release 1.x API.</summary>
    public static string Advice(Manifest m, SemVersion runtime, SemVersion? lastZero, SemVersion? own)
    {
        if (Admits(m, runtime, lastZero)) return "";
        bool below = m.ApiRange.EndsBelow(runtime), above = m.ApiRange.StartsAbove(runtime);
        if (above && !below) return UpdateHelps(m, runtime, lastZero, own) ? ". Update Kiln" : "";
        var written = new SemVersion(0, 2, 0);  // "apiVersion": "0.2"
        return below && !above && m.ApiRange.EndsBelow(new SemVersion(1, 0, 0))
            && (VersionRange.AtLeastSameMajor(written).Satisfies(runtime) || CarriesZeroFloor(written, runtime, lastZero))
            ? ". Look for a newer version of this mod; its author fixes this with \"apiVersion\": \"0.2\" in kiln.mod.json"
            : "";
    }

    /// <summary>The 1.0 rule alone: a bare 0.x <paramref name="floor"/> at or below <paramref name="lastZero"/> on a stable
    /// 1.x <paramref name="runtime"/>.</summary>
    public static bool CarriesZeroFloor(SemVersion floor, SemVersion runtime, SemVersion? lastZero) =>
        floor.Major == 0 && lastZero is { } z && floor.Release <= z && runtime.Major == 1 && !runtime.IsPrerelease;
}
