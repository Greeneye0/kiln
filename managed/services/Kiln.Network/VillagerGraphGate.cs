// SPDX-License-Identifier: MIT
// Client and server have to serve the same villager animation graph (since 0.2.0-dev.31.33, villager combat): a fighting villager's
// sequences, run on the server, send state ids every client's copy of the villager graph must enter the same way. Each side's
// kiln.playeranim merges the player's combat machines into the villager graph in a start with villager combat bodies or with mods'
// states for villagers (since 0.2.0-dev.33.33), and hashes what it serves (kiln_playeranim.h, villager_graph_hash). HELLO and WELCOME carry that hash; a server with the merge refuses a client
// without it or with another one, as PlayerGraphGate does for the player's graph. A server without it (the game's own villager graph)
// lets a client with it in: the server never sends a villager a combat state id, and the villager's own states are the same bytes in
// both graphs, so a player who has a villager combat mod for his own worlds is not kept off other servers (a log line says so). A side
// with no service, an older one, or the game's own villager graph sends sixteen zeros, and a peer that sends no key (an older Kiln)
// counts as that. Reads the table itself, so it needs no reference to Kiln.PlayerAnim.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class VillagerGraphGate
{
    public const string KeyHash = "kiln.playeranim.villager";
    internal const string FullHash = "kiln.playeranim.villager.full";
    internal const string Crafters = "kiln.playeranim.crafters";
    public const string GameHash = PlayerGraphGate.GameHash;

    [StructLayout(LayoutKind.Sequential)]
    private struct Str
    {
        public byte* Ptr;
        public nuint Len;
        public readonly string Text() => Ptr == null || Len == 0 ? "" : Encoding.UTF8.GetString(Ptr, (int)Len);
    }

    /// <summary>KilnPlayerAnimApi (v1) up to villager_graph_hash: the twelve functions before it are opaque here.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public uint Size, Version;
        public fixed ulong Before[12];
        public delegate* unmanaged[Cdecl]<int> VillagerState;
        public delegate* unmanaged[Cdecl]<Str> VillagerGraphHash;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Extended
    {
        public Table Head;
        public fixed ulong After[11];  // villager_enters through graph_enters
        public delegate* unmanaged[Cdecl]<Str> LegacyHash;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WithCrafters
    {
        public Extended Head;
        public delegate* unmanaged[Cdecl]<Str> CrafterHash;
    }

    private static string CrafterHash()
    {
        var t = (WithCrafters*)Native;
        return t == null || t->Head.Head.Size < sizeof(WithCrafters) || t->CrafterHash == null
            ? GameHash : PlayerGraphGate.Hash(t->CrafterHash().Text());
    }

    private static string Legacy()
    {
        var t = (Extended*)Native;
        return t == null || t->Head.Size < sizeof(Extended) || t->LegacyHash == null
            ? GameHash : PlayerGraphGate.Hash(t->LegacyHash().Text());
    }

    private static Table* Native => Services.Get<Table>("kiln.playeranim", 1);

    /// <summary>This side's villager graph hash: the game's own (zeros) without the service, on an older one, or unmerged.</summary>
    internal static string OwnHash()
    {
        var t = Native;
        if (t == null || t->Size < (uint)sizeof(Table)) return GameHash;
        return PlayerGraphGate.Hash(t->VillagerGraphHash().Text());
    }

    // A 33.x server compares only the original property. Send it the exact merge it
    // builds from the same resources and mods. New servers check the full graph too.
    public static Dictionary<string, string> Properties() => Properties(OwnHash(), Legacy(), CrafterHash());

    internal static Dictionary<string, string> Properties(string current, string legacy, string crafters = GameHash)
    {
        Dictionary<string, string> properties = new(StringComparer.Ordinal) { [KeyHash] = current };
        if (current != GameHash && legacy != GameHash && current != legacy)
        {
            properties[KeyHash] = legacy;
            properties[FullHash] = current;
        }
        if (crafters != GameHash) properties[Crafters] = crafters;
        return properties;
    }

    public static string? Difference(IReadOnlyDictionary<string, string> client, string version = "") =>
        Compare(OwnHash(), Legacy(), client, version, CrafterHash());

    internal static string? Compare(string current, string legacy, IReadOnlyDictionary<string, string> client, string version, string crafters = GameHash)
    {
        if (current == GameHash) return null;
        if (crafters != GameHash && crafters != PlayerGraphGate.Hash(client.GetValueOrDefault(Crafters, GameHash)))
            return "This server's crafter animations differ from yours. Use the same combat mods and restart the game.";
        var first = ClientHash(client);
        if (client.TryGetValue(FullHash, out var full))
            return Describe(current, PlayerGraphGate.Hash(full)) ?? Describe(legacy == GameHash ? current : legacy, first);
        if (legacy != GameHash && version.StartsWith("0.2.0-dev.33.", StringComparison.Ordinal))
            return Describe(legacy, first);
        return Describe(current, first);
    }

    /// <summary>The log line for a client let in with villager combat's moves on a server without them; else null.</summary>
    public static string? Note(IReadOnlyDictionary<string, string> client) => Note(OwnHash(), ClientHash(client));

    private static string ClientHash(IReadOnlyDictionary<string, string> client) => PlayerGraphGate.Hash(client.GetValueOrDefault(KeyHash, GameHash));

    /// <summary>The refusal in words, or null when the client may join: the same hashes, or a server serving the game's own villager
    /// graph (it never enters the merged states, so a client with them plays what the server's villagers do).</summary>
    internal static string? Describe(string server, string client)
    {
        if (server == client || server == GameHash) return null;
        var serverPart = server == GameHash ? "the server's villagers have the game's own animations" : "the server's villagers fight with the player's moves";
        var clientPart = client == GameHash ? "yours have the game's own" : server == GameHash ? "yours fight with the player's moves" : "yours have them merged differently";
        return $"This server's villager animations don't match your game's: {serverPart}, {clientPart} (a mod with villager combat " +
               "or villager animations, or another version of it or of the game). Join with the same mods, and restart if you just changed them.";
    }

    /// <summary>A client with the merge on a server without it (let in): what the log says; null otherwise.</summary>
    internal static string? Note(string server, string client) =>
        server == GameHash && client != GameHash
            ? $"its game has villager combat's moves or a mod's villager animations in the villager graph ({client}); this server's villagers don't use them, so it is let in"
            : null;
}
