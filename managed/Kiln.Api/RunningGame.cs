// SPDX-License-Identifier: MIT
// Which game this process runs, for data Kiln ships for one game data build (since 0.2.0-dev.32.37: Kiln.Vfx's catalog of
// the game's VFX parameter layouts) and for messages about a name the running game's data lacks (b-332). Kiln.Host says the
// exe's SHA-256 at its start (the core hashed it for KilnBuildInfo) and the build pack's root when one is active; Kiln's build
// record of that exe (<pack or kiln>/sigdb/builds/<side>/<sha256>.json, read where the core reads it) says its "svn", the
// game's data build, which a dedicated server and the game client of one game update share, and its "steam_build".
using System.Text.Json.Nodes;

namespace Kiln;

internal static class RunningGame
{
    /// <summary>What Kiln's record of an exe says: <see cref="Known"/> false when there is no record (or it does not read).</summary>
    internal readonly record struct BuildRecord(bool Known, int? Svn, long? SteamBuild);

    private const string Unverified = "an unverified game build";

    private static string? _exe;
    private static string? _pack;
    private static Lazy<BuildRecord> _record = new(Read);

    /// <summary>True in a game (Kiln.Host configured it); false in tests and tools, which take shipped data as it is.</summary>
    internal static bool Hosted { get; private set; }

    /// <summary>The game's data build (svn) from Kiln's record of the running exe; null when there is no record of it, or the
    /// record has no svn (an unverified or an old build). Read once, on first use (a small file).</summary>
    internal static int? DataBuild => _record.Value.Svn;

    /// <summary>The running game build in words, as the native messages name it: "game build &lt;Steam build id&gt;", "game exe
    /// &lt;first 12 hex digits&gt;" for a record without a Steam build id, else "an unverified game build"; null out of a game.</summary>
    internal static string? BuildName => !Hosted ? null
        : _record.Value is { SteamBuild: { } steam } ? $"game build {steam}"
        : _record.Value.Known && _exe is { } sha ? $"game exe {sha[..12]}"
        : Unverified;

    /// <summary>The one line for a name the running game's data lacks (a template, sequence, perk, item, status…). It names
    /// the running build and says another game build may have the name: the name is often right for another game update
    /// (b-332). One line, whatever the name holds. The same text as the native content service's (game_build.h no_named).</summary>
    internal static string NoNamed(string what, string name)
    {
        var flat = name.Replace('\n', ' ').Replace('\r', ' ');
        var build = BuildName is { } b ? b + "; " : "";
        return $"this game build's data has no {what} named \"{flat}\" ({build}a newer or older game build may have it)";
    }

    /// <summary>Kiln.Host, at its start: the running exe's SHA-256 (64 hex digits), or null when the core has none; and the
    /// active build pack's root (null: none), whose record of the exe stands in for the release one as the core's does.</summary>
    internal static void Configure(string? exeSha256, string? buildPack = null)
    {
        _exe = exeSha256 is { Length: 64 } s && s.All(char.IsAsciiHexDigit) ? s.ToLowerInvariant() : null;
        _pack = string.IsNullOrEmpty(buildPack) ? null : buildPack;
        _record = new Lazy<BuildRecord>(Read);
        Hosted = true;
    }

    /// <summary>Tests: as Kiln.Host would, with a data build (and a Steam build) given rather than read (null: none known);
    /// <paramref name="hosted"/> false is back to out of a game.</summary>
    internal static void SetForTests(bool hosted, int? dataBuild, long? steamBuild = null)
    {
        _exe = null;
        _pack = null;
        var given = new BuildRecord(dataBuild is not null || steamBuild is not null, dataBuild, steamBuild);
        _record = new Lazy<BuildRecord>(() => given);
        Hosted = hosted;
    }

    private static BuildRecord Read()
    {
        if (_exe is not { } sha) return default;
        if (_pack is { } pack && RecordOf(Path.Combine(pack, "sigdb", "builds"), sha) is { Known: true } packed) return packed;
        return RecordOf(Path.Combine(KilnPaths.Root, "sigdb", "builds"), sha);
    }

    /// <summary>The build record <c>&lt;builds&gt;/&lt;side&gt;/&lt;sha256&gt;.json</c> of either side; not Known when there is none.</summary>
    internal static BuildRecord RecordOf(string builds, string sha256)
    {
        foreach (var side in new[] { "server", "client" })
        {
            var path = Path.Combine(builds, side, sha256 + ".json");
            try
            {
                if (!File.Exists(path)) continue;
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) continue;
                int? svn = o["svn"] is JsonValue v && v.TryGetValue<int>(out var n) && n > 0 ? n : null;
                long? steam = o["steam_build"] is JsonValue sv && sv.TryGetValue<long>(out var sb) && sb > 0 ? sb : null;
                return new BuildRecord(true, svn, steam);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
        }
        return default;
    }
}
