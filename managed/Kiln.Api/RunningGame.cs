// SPDX-License-Identifier: MIT
// Which game this process runs, for data Kiln ships for one game data build (since 0.2.0-dev.32.37: Kiln.Vfx's catalog of
// the game's VFX parameter layouts) and for messages about a name the running game's data lacks (b-332). Kiln.Host says the
// exe's SHA-256 at its start (the core hashed it for KilnBuildInfo) and the build pack's root when one is active; Kiln's build
// record of that exe (<pack or kiln>/sigdb/builds/<side>/<sha256>.json, read where the core reads it) says its "svn", the
// game's data build, which a dedicated server and the game client of one game update share, and its "steam_build". The same
// file the core reads (config.cpp build_record_file, build_verified) and the native services name the build from
// (native/services/game_build_name.h): with a build pack active only the pack's record, else Kiln's own; the running side's
// folder; a record whose "sha256" names this exe and whose "side", if given, is this side; comments allowed.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static class RunningGame
{
    /// <summary>What Kiln's record of an exe says: <see cref="Known"/> false when there is no record (or it does not read).</summary>
    internal readonly record struct BuildRecord(bool Known, long? Svn, long? SteamBuild);

    private const string Unverified = "an unverified game build";

    private static string? _exe;
    private static string? _pack;
    private static string? _side;
    private static Lazy<BuildRecord> _record = new(Read);

    /// <summary>True in a game (Kiln.Host configured it); false in tests and tools, which take shipped data as it is.</summary>
    internal static bool Hosted { get; private set; }

    /// <summary>The same side and executable that name this process's native registry id table.</summary>
    internal static (string Side, string Sha)? Identity => _side is { } side && _exe is { } sha ? (side, sha) : null;

    /// <summary>The game's data build (svn) from Kiln's record of the running exe; null when there is no record of it, or the
    /// record has no svn (an unverified or an old build). Read once, on first use (a small file).</summary>
    internal static int? DataBuild => Record.Svn is { } svn && svn <= int.MaxValue ? (int)svn : null;

    /// <summary>The same cached record for consumers that support the full unsigned build range.</summary>
    internal static BuildRecord Record => _record.Value;

    /// <summary>The running game build in words, as the native messages name it: "game build &lt;Steam build id&gt;", "game exe
    /// &lt;first 12 hex digits&gt;" for a record without a Steam build id, else "an unverified game build"; null out of a game.</summary>
    internal static string? BuildName => !Hosted ? null
        : _record.Value is { SteamBuild: { } steam } ? $"game build {steam}"
        : _record.Value.Known && _exe is { } sha ? $"game exe {sha[..12]}"
        : Unverified;

    /// <summary>The one line for a name the running game's data lacks (a template, sequence, perk, item, status…). It names
    /// the running build and says another game build may have the name: the name is often right for another game update
    /// (b-332). One line, whatever the name holds. The same text as the native services' (services/game_build_name.h no_named).</summary>
    internal static string NoNamed(string what, string name)
    {
        var flat = name.Replace('\n', ' ').Replace('\r', ' ');
        var build = BuildName is { } b ? b + "; " : "";
        return $"this game build's data has no {what} named \"{flat}\" ({build}a newer or older game build may have it)";
    }

    /// <summary>Kiln.Host, at its start: the running exe's SHA-256 (64 hex digits), or null when the core has none; the active
    /// build pack's root (null: none), whose record of the exe stands in for the release one as the core's does; and the side
    /// ("client" or "server"; null: either folder, for tools).</summary>
    internal static void Configure(string? exeSha256, string? buildPack = null, string? side = null)
    {
        _exe = exeSha256 is { Length: 64 } s && s.All(char.IsAsciiHexDigit) ? s.ToLowerInvariant() : null;
        _pack = string.IsNullOrEmpty(buildPack) ? null : buildPack;
        _side = side is "client" or "server" ? side : null;
        _record = new Lazy<BuildRecord>(Read);
        Hosted = true;
    }

    /// <summary>Tests: as Kiln.Host would, with a data build (and a Steam build) given rather than read (null: none known);
    /// <paramref name="hosted"/> false is back to out of a game.</summary>
    internal static void SetForTests(bool hosted, int? dataBuild, long? steamBuild = null)
    {
        _exe = null;
        _pack = null;
        _side = null;
        var given = new BuildRecord(dataBuild is not null || steamBuild is not null, dataBuild, steamBuild);
        _record = new Lazy<BuildRecord>(() => given);
        Hosted = hosted;
    }

    // As the core: a build pack that stands in has the exe's record (the core checks it is there before it chooses the pack),
    // and only that record counts while it stands in; Kiln's own is not read then.
    private static BuildRecord Read() =>
        _exe is not { } sha ? default : RecordOf(Path.Combine(_pack ?? KilnPaths.Root, "sigdb", "builds"), sha, _side);

    private static readonly JsonDocumentOptions RecordJson = new() { CommentHandling = JsonCommentHandling.Skip };

    /// <summary>The build record <c>&lt;builds&gt;/&lt;side&gt;/&lt;sha256&gt;.json</c> of <paramref name="side"/> ("client" or
    /// "server"; null: either); not Known when there is none, it does not read, or it is not a record of this exe on that side
    /// (its "sha256" another exe's, its "side" the other side), as the core reads one.</summary>
    internal static BuildRecord RecordOf(string builds, string sha256, string? side = null)
    {
        foreach (var folder in side is null ? new[] { "server", "client" } : new[] { side })
        {
            var path = Path.Combine(builds, folder, sha256 + ".json");
            try
            {
                if (!File.Exists(path)) continue;
                if (JsonNode.Parse(File.ReadAllText(path), documentOptions: RecordJson) is not JsonObject o) continue;
                if (o["sha256"] is not JsonValue named || !named.TryGetValue<string>(out var recorded)
                    || !string.Equals(recorded, sha256, StringComparison.OrdinalIgnoreCase)) continue;
                if (o.ContainsKey("side") && (o["side"] is not JsonValue sideValue || !sideValue.TryGetValue<string>(out var recordSide) || recordSide != folder)) continue;
                long? svn = o["svn"] is JsonValue v && v.TryGetValue<uint>(out var n) && n > 0 ? n : null;
                long? steam = o["steam_build"] is JsonValue sv && sv.TryGetValue<long>(out var sb) && sb > 0 ? sb : null;
                return new BuildRecord(true, svn, steam);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException) { }
        }
        return default;
    }
}
