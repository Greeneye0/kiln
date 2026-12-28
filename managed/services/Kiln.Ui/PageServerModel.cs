// SPDX-License-Identifier: MIT
// The Server page's model (lane C4, plate 04; DESIGN.md "Information architecture": "Show identity, players, latency, sync,
// and permissions first. Channel counters, replication details, and packet inspection belong in Tools."), without drawing:
// what Kiln's network knows (Network.Server, Network.Peers, the handshake's advert, content and config sync) as the words
// and rows the page shows. The facts are read by PageServer; the model is pure (the tests give facts of their own).

namespace Kiln;

/// <summary>How this game is in a world.</summary>
internal enum ServerKind
{
    /// <summary>Not in a world with others (the main menu, a world without a server link).</summary>
    None = 0,
    /// <summary>Joined a server (a dedicated server or another player's world).</summary>
    Joined = 1,
    /// <summary>This game hosts the world.</summary>
    Hosting = 2,
}

/// <summary>A connection as the page shows it (a player of a hosted world, from Network.Peers).</summary>
internal readonly record struct ServerPeerFact(string Name, NetPeerState State, bool Self, TimeSpan? RoundTrip, string? Kiln, int Mods);

/// <summary>What Kiln's network says now (PageServer reads it; the tests make it up).</summary>
internal sealed record ServerFacts
{
    public bool NetworkOn { get; init; }
    public bool ServerRole { get; init; }
    public bool ClientRole { get; init; }
    /// <summary>The server link's state (joined), null without one.</summary>
    public NetPeerState? Link { get; init; }
    public string? ServerName { get; init; }
    public string? ServerKiln { get; init; }
    /// <summary>This game's Kiln (a hosted world runs it).</summary>
    public string? OwnKiln { get; init; }
    public TimeSpan? RoundTrip { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>The server's mods from the handshake (id, version).</summary>
    public IReadOnlyList<(string Id, string Version)> ServerMods { get; init; } = [];
    public IReadOnlyList<ServerPeerFact> Peers { get; init; } = [];
    public ContentSyncState Content { get; init; }
    public int ContentApplied { get; init; }
    public int ContentErrors { get; init; }
    public string ContentDetail { get; init; } = "";
    /// <summary>Synced configs the server sent (null: none received), and how many are in use here.</summary>
    public int? ConfigsReceived { get; init; }
    public int ConfigsUsed { get; init; }
}

/// <summary>One player row.</summary>
internal readonly record struct ServerPlayerRow(string Name, string Role, string Latency, bool Self);

/// <summary>What the Server page's book shows.</summary>
internal sealed record ServerView
{
    public ServerKind Kind { get; init; }
    /// <summary>The counter at the head ("Dedicated server", "Your world", "Not connected").</summary>
    public string Counter { get; init; } = "";
    /// <summary>The small capitals over the world's name.</summary>
    public string Caption { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>The line under the name (the server's Kiln), or null.</summary>
    public string? Sub { get; init; }
    public string State { get; init; } = "";
    public UiTone StateTone { get; init; }
    /// <summary>The three numbers under the hero: (caption, value).</summary>
    public IReadOnlyList<(string Caption, string Value)> Stats { get; init; } = [];
    public IReadOnlyList<ServerPlayerRow> Players { get; init; } = [];
    /// <summary>The players' section is shown (hosting: the connections are known here).</summary>
    public bool PlayersKnown { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>The server's mods by name (joined), with their versions.</summary>
    public IReadOnlyList<(string Name, string Version)> Mods { get; init; } = [];
    /// <summary>The sync lines (key, value, tone).</summary>
    public IReadOnlyList<(string Key, string Value, UiTone Tone)> Sync { get; init; } = [];
}

/// <summary>The Server page's model.</summary>
internal static class ServerModel
{
    /// <summary>The page's view of <paramref name="f"/>; <paramref name="modName"/> names a mod id the catalog knows (null:
    /// the id in words).</summary>
    public static ServerView Build(ServerFacts f, Func<string, string?> modName)
    {
        var kind = f.ServerRole ? ServerKind.Hosting : f.Link is { } l && l != NetPeerState.Closed ? ServerKind.Joined : ServerKind.None;
        var (state, tone) = kind switch
        {
            ServerKind.Hosting => (KilnText.T("serverpage.state.hosting"), UiTone.Ok),
            ServerKind.Joined => f.Link switch
            {
                NetPeerState.Ready => (KilnText.T("serverpage.state.online"), UiTone.Ok),
                NetPeerState.Vanilla => (KilnText.T("serverpage.state.vanilla"), UiTone.Warn),
                NetPeerState.Rejected => (KilnText.T("serverpage.state.refused"), UiTone.Bad),
                _ => (KilnText.T("serverpage.state.joining"), UiTone.Neutral),
            },
            _ => (KilnText.T("serverpage.state.offline"), UiTone.Neutral),
        };
        var name = string.IsNullOrWhiteSpace(f.ServerName) ? null : f.ServerName.Trim();
        var title = kind switch
        {
            ServerKind.None => KilnText.T("serverpage.none_title"),
            _ => name ?? KilnText.T(kind == ServerKind.Hosting ? "serverpage.your_world" : "serverpage.unnamed"),
        };
        var players = Players(f);
        var known = kind == ServerKind.Hosting;
        var sync = SyncWord(f, kind);
        var stats = new List<(string, string)>();
        if (known) stats.Add((KilnText.T("serverpage.stat.players"), players.Count.ToString(System.Globalization.CultureInfo.CurrentCulture)));
        else stats.Add((KilnText.T("serverpage.stat.kiln"), kind == ServerKind.Joined && f.ServerKiln is { Length: > 0 } k ? Short(k) : Dash));
        stats.Add((KilnText.T("serverpage.stat.round_trip"), kind == ServerKind.Joined && f.RoundTrip is { } rtt ? Ms(rtt)
            : kind == ServerKind.Hosting ? KilnText.T("serverpage.local") : Dash));
        stats.Add((KilnText.T("serverpage.stat.sync"), sync.Word));
        return new ServerView
        {
            Kind = kind,
            Counter = KilnText.T(kind switch
            {
                ServerKind.Hosting => "serverpage.kind.hosting",
                ServerKind.Joined => "serverpage.kind.joined",
                _ => "serverpage.kind.none",
            }),
            Caption = KilnText.T(kind == ServerKind.Hosting ? "serverpage.caption.hosting" : kind == ServerKind.Joined ? "serverpage.caption.joined" : "serverpage.caption.none"),
            Title = title,
            Sub = kind == ServerKind.Joined && f.ServerKiln is { Length: > 0 } sk ? KilnText.T("serverpage.sub.kiln", ("version", Short(sk)))
                : kind == ServerKind.Hosting && f.OwnKiln is { Length: > 0 } ok ? KilnText.T("serverpage.sub.kiln", ("version", Short(ok)))
                : kind == ServerKind.None ? KilnText.T(f.NetworkOn ? "serverpage.sub.none" : "serverpage.sub.network_off") : null,
            State = state,
            StateTone = tone,
            Stats = stats,
            Players = players,
            PlayersKnown = known,
            Warnings = kind == ServerKind.Joined ? f.Warnings : [],
            Mods = kind == ServerKind.Joined
                ? f.ServerMods.Select(m => (modName(m.Id) ?? TextFit.Humanize(m.Id), m.Version)).OrderBy(m => m.Item1, StringComparer.CurrentCultureIgnoreCase).ToArray()
                : [],
            Sync = SyncRows(f, kind),
        };
    }

    private const string Dash = "—";

    /// <summary>A round trip in words ("24 ms").</summary>
    public static string Ms(TimeSpan t) => KilnText.T("serverpage.ms", ("ms", Math.Max(0, (int)Math.Round(t.TotalMilliseconds))));

    // "0.2.0-dev.32.1+20261130.edf39af" -> "0.2.0-dev.32.1": the build stamp is no player's business
    internal static string Short(string version)
    {
        var plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }

    /// <summary>The players of a hosted world: this game first ("Host", local), then the others as they joined.</summary>
    public static IReadOnlyList<ServerPlayerRow> Players(ServerFacts f)
    {
        if (!f.ServerRole) return [];
        var rows = new List<ServerPlayerRow>();
        // the host first, then the others in the order they joined (Network.Peers' order)
        foreach (var p in f.Peers.Where(p => p.State is not (NetPeerState.Closed or NetPeerState.Rejected)).OrderBy(p => p.Self ? 0 : 1))
        {
            var name = string.IsNullOrWhiteSpace(p.Name) ? KilnText.T("serverpage.someone") : p.Name.Trim();
            var role = p.Self ? KilnText.T("serverpage.role.host")
                : p.State switch
                {
                    NetPeerState.Connecting => KilnText.T("serverpage.role.joining"),
                    NetPeerState.Vanilla => KilnText.T("serverpage.role.vanilla"),
                    _ => KilnText.T("serverpage.role.member"),
                };
            var latency = p.Self ? KilnText.T("serverpage.local") : p.RoundTrip is { } r ? Ms(r) : Dash;
            rows.Add(new ServerPlayerRow(name, role, latency, p.Self));
        }
        return rows;
    }

    /// <summary>The mod sync in one word or two, and its tone.</summary>
    public static (string Word, UiTone Tone) SyncWord(ServerFacts f, ServerKind kind)
    {
        if (kind == ServerKind.Hosting) return (KilnText.T("serverpage.sync.hosting"), UiTone.Ok);
        if (kind == ServerKind.None) return (Dash, UiTone.Neutral);
        if (f.Link == NetPeerState.Vanilla) return (KilnText.T("serverpage.sync.vanilla"), UiTone.Neutral);
        return f.Content switch
        {
            ContentSyncState.Applied when f.ContentErrors > 0 => (KilnText.T("serverpage.sync.errors"), UiTone.Warn),
            ContentSyncState.Applied => (KilnText.T("serverpage.sync.up_to_date"), UiTone.Ok),
            ContentSyncState.Waiting => (KilnText.T("serverpage.sync.waiting"), UiTone.Info),
            ContentSyncState.Failed => (KilnText.T("serverpage.sync.failed"), UiTone.Bad),
            _ => f.Link == NetPeerState.Ready ? (KilnText.T("serverpage.sync.up_to_date"), UiTone.Ok) : (KilnText.T("serverpage.sync.waiting"), UiTone.Info),
        };
    }

    private static IReadOnlyList<(string, string, UiTone)> SyncRows(ServerFacts f, ServerKind kind)
    {
        if (kind != ServerKind.Joined || f.Link == NetPeerState.Vanilla) return [];
        var rows = new List<(string, string, UiTone)>();
        var content = f.Content switch
        {
            ContentSyncState.Applied => (KilnText.Plural("serverpage.sync.content_applied", f.ContentApplied), f.ContentErrors > 0 ? UiTone.Warn : UiTone.Ok),
            ContentSyncState.Waiting => (KilnText.T("serverpage.sync.waiting"), UiTone.Info),
            ContentSyncState.Failed => (KilnText.T("serverpage.sync.failed"), UiTone.Bad),
            _ => (KilnText.T("serverpage.sync.content_none"), UiTone.Neutral),
        };
        rows.Add((KilnText.T("serverpage.sync.content"), content.Item1, content.Item2));
        if (f.Content == ContentSyncState.Applied && f.ContentErrors > 0)
            rows.Add((KilnText.T("serverpage.sync.content_errors"), f.ContentErrors.ToString(System.Globalization.CultureInfo.CurrentCulture), UiTone.Warn));
        if (f.Content == ContentSyncState.Failed && f.ContentDetail.Length > 0)
            rows.Add((KilnText.T("serverpage.sync.why"), f.ContentDetail, UiTone.Bad));
        rows.Add((KilnText.T("serverpage.sync.configs"), f.ConfigsReceived is { } n
            ? KilnText.T("serverpage.sync.configs_line", ("count", n), ("used", f.ConfigsUsed))
            : KilnText.T("serverpage.sync.configs_none"), f.ConfigsReceived is null ? UiTone.Neutral : UiTone.Ok));
        return rows;
    }
}
