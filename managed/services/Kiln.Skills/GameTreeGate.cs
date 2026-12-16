// SPDX-License-Identifier: MIT
// kiln#236 review: a client and its server have to build the same skill tree. The game's unlock masks and level bytes go by tree
// index, and a client draws the server's from its own tree: a node hidden or added on one side only (a mod's code edit, which a
// dedicated server takes in from its next start; a shadow table one side lacks) puts every unlock after it on another node.
//  - A Kiln client sends the layout of the tree its next world loads (kiln.skills' resource report, "layout": every node's id by
//    index with its levels); the server refuses one whose layout is not its own (NetHandshakeChecks, the rule of WorldTablesGate).
//  - A client without Kiln has the game's own tree: the server lets it in only while its tree keeps the game's indices and level
//    slots (no hidden node, no native node a mod adds; "vanillaClients" of the report), whatever the mods' manifests say
//    (NetAdmission.Require). Edits that keep them (places, costs, links, effects, texts) and mod sections (shadow nodes, no mask
//    bit) keep it in; its screen shows the game's tree and the server decides.
// modSync off is the operator's call for both: the log says what it let in.
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

internal static unsafe class GameTreeGate
{
    public const string KeyLayout = "kiln.skilltree", KeyNodes = "kiln.skilltree.nodes", KeyBridges = "kiln.skilltree.bridges";

    private sealed record Layout(string Digest, int Nodes, string VanillaWhy);

    private static readonly object Lock = new();
    private static Layout? _own;
    private static (int Builds, int Defined, int Pending) _ownKey = (-1, -1, -1);
    private static IDisposable? _check, _admission;
    private static string _loggedWhy = "";

    /// <summary>kiln.skills' resource report of <paramref name="which"/> (3: the tree this process's next world loads), without
    /// its bytes. Null when kiln.skills or the game's tree is not there yet.</summary>
    internal static JsonObject? Report(int which)
    {
        var t = SkillsNative.T;
        if (t == null) return null;
        nuint len = 0;
        var rep = new byte[16384];
        int rc;
        fixed (byte* r = rep)
            rc = t->Resource((uint)which, null, 0, &len, r, (nuint)rep.Length);
        if (rc != SkillsNative.Ok) return null;
        return JsonNode.Parse(Encoding.UTF8.GetString(rep).TrimEnd('\0')) as JsonObject;
    }

    private static Layout? Read()
    {
        if (Report(3) is not { } r || r["layout"]?.GetValue<string>() is not { Length: 16 } digest) return null;
        return new Layout(digest, r["nodes"]?.GetValue<int>() ?? 0, r["vanillaClients"]?.GetValue<string>() ?? "");
    }

    /// <summary>This side's tree: read again when kiln.skills built one since, or its definitions changed.</summary>
    private static Layout? Own()
    {
        var st = GameTree.Status;
        var key = (st?.Builds ?? -1, st?.Defined ?? -1, st?.Pending ?? -1);
        lock (Lock)
            if (_own is not null && key == _ownKey && key.Item1 > 0) return _own;
        var own = Read();
        lock (Lock)
        {
            _own = own;
            _ownKey = key;
        }
        return own;
    }

    /// <summary>What goes into HELLO and WELCOME: the layout of the tree this side's next world loads (a client: what it builds
    /// when it joins; a server: what its world holds), plus whether bidirectional shadow-to-game bridges are active.</summary>
    internal static IReadOnlyDictionary<string, string> Properties()
    {
        var own = Own();
        var d = own is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { [KeyLayout] = own.Digest, [KeyNodes] = own.Nodes.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (SkillsNative.BridgesActive() is { } bridges) d[KeyBridges] = bridges ? "1" : "0";
        return d;
    }

    /// <summary>Null when a Kiln client with these handshake properties builds this server's tree (or can't say: an older Kiln);
    /// else what the player reads.</summary>
    internal static string? Difference(IReadOnlyDictionary<string, string> client)
    {
        if (!client.TryGetValue(KeyLayout, out var theirs) || theirs.Length != 16) return null;
        if (Own() is not { } own || own.Digest == theirs) return null;
        return Describe(own.Nodes, client.GetValueOrDefault(KeyNodes, ""));
    }

    /// <summary>The difference in words (plain text: the tests read it).</summary>
    internal static string Describe(int serverNodes, string clientNodes) =>
        $"This server's skill tree doesn't match your game's (the server's has {serverNodes} nodes, yours " +
        $"{(clientNodes.Length > 0 ? clientNodes : "another number")}, or the same nodes in another order): your SKILLS page would show " +
        "the server's unlocks on other nodes. Join with the same mods, and restart if you just changed them (a dedicated server takes a " +
        "mod's code edits of the game's tree in from its next start, unless the mod bakes them).";

    /// <summary>The handshake check, once per process (Skills.Start).</summary>
    internal static void Start()
    {
        lock (Lock)
            _check ??= NetHandshakeChecks.Register(new NetHandshakeChecks.Check("skill tree", Properties, Difference));
    }

    /// <summary>Server tick (about every second): the rule for clients without Kiln once this is a server, and a log line when
    /// what it says changes.</summary>
    internal static void Tick()
    {
        if (!Network.Status.ServerRole) return;
        if (_admission is null)
        {
            try
            {
                _admission = NetAdmission.Require("skills.gametree", static () => VanillaAllowed(),
                    "this server's skill tree puts the game's nodes at other places (a hidden game node, a node a mod adds, or a level " +
                    "slot of the game's that another node uses): a game without Kiln would show its unlocks on other nodes");
            }
            catch (Exception e)
            {
                _admission = NoRule.Instance;
                SkillsInternals.Warn($"game tree: the rule for clients without Kiln could not register: {e.Message}");
            }
        }
        var why = Own()?.VanillaWhy ?? "";
        if (why == _loggedWhy) return;
        _loggedWhy = why;
        if (why.Length > 0)
            SkillsInternals.Info($"game tree: clients without Kiln are refused ({why}){(NetEngine.Config.ModSync == ModSyncPolicy.Off ? "; modSync is off: they are let in" : "")}");
    }

    private static bool VanillaAllowed() => NetEngine.Config.ModSync == ModSyncPolicy.Off || (Own()?.VanillaWhy ?? "").Length == 0;

    private sealed class NoRule : IDisposable
    {
        public static readonly NoRule Instance = new();
        public void Dispose() { }
    }
}
