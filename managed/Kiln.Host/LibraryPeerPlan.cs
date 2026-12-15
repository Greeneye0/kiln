// SPDX-License-Identifier: MIT
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;

namespace Kiln.Host;

/// <summary>
/// An offline agreement between two closed selections. Reconstruct it from the selected files before
/// publication. At admission, check the client pins against the loaded, configured packages again.
/// The revision covers the complete ZIP bytes, including all versions, member declarations and wire
/// requirements. Do not transmit the source manifests, machine paths or server implementation.
/// </summary>
internal sealed class LibraryPeerPlan
{
    internal FrozenDictionary<string, string> Server { get; }
    internal FrozenDictionary<string, string> Client { get; }
    internal FrozenDictionary<string, int> Protocols { get; }
    internal string Revision { get; }
    internal string ClientDigest { get; }
    internal LibraryPeerAgreement Agreement { get; }

    private LibraryPeerPlan(Dictionary<string, ModCandidate> server, Dictionary<string, ModCandidate> client,
        Dictionary<string, int> protocols)
    {
        Server = Pins(server);
        Client = Pins(client);
        Protocols = protocols.ToFrozenDictionary(StringComparer.Ordinal);
        ClientDigest = Digest([], Client);
        Revision = Digest(Server, Client);
        var clients = client.ToFrozenDictionary(p => p.Key, p => new LibraryPeerPackage(p.Value.Manifest!.Version,
            p.Value.Manifest.Side == ManifestSide.Client ? ModSide.Client : ModSide.Both, p.Value.Package!.Hash), StringComparer.Ordinal);
        var peer = server.Values.SelectMany(p => p.Manifest!.Libraries!.Peers.Values).OrderBy(p => p.Protocol, StringComparer.Ordinal).First();
        Agreement = new(Revision, ClientDigest, clients, Protocols,
            $"Install the selected client pack with {peer.Id} {clients[peer.Id].Version} and {peer.Members[0].Id} for {peer.Protocol} wire {peer.Wire}.");
    }

    private static FrozenDictionary<string, string> Pins(Dictionary<string, ModCandidate> selection) =>
        selection.ToFrozenDictionary(p => p.Key, p => p.Value.Package!.Hash, StringComparer.Ordinal);

    // The same bytes are produced by kiln-manage. Validated IDs are ASCII, hashes lowercase hex.
    internal static string Digest(IEnumerable<KeyValuePair<string, string>> server, IEnumerable<KeyValuePair<string, string>> client)
    {
        var text = new StringBuilder("kiln/peers/1\n");
        Add("s", server);
        Add("c", client);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(text.ToString())));

        void Add(string role, IEnumerable<KeyValuePair<string, string>> entries)
        {
            foreach (var (id, hash) in entries.OrderBy(p => p.Key, StringComparer.Ordinal))
                text.Append(role).Append('\t').Append(id).Append('\t').Append(hash).Append('\n');
        }
    }

    internal static LibraryPeerPlan Read(IEnumerable<string> serverFiles, IEnumerable<string> clientFiles)
    {
        var server = ReadSet(serverFiles, "dedicated server");
        var client = ReadSet(clientFiles, "joined client");
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), LibraryTarget.Fixture.Api, ManifestSide.Server,
            _ => false, ResolveEnvironment.NoneLoaded)
        {
            Libraries = LibraryTarget.Fixture with { AllowTestPeers = true },
        };
        Check("dedicated server", server.Values, env);

        var required = new HashSet<string>(StringComparer.Ordinal);
        var protocols = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, package) in server)
        {
            var m = package.Manifest!;
            if (m.Clients == ManifestClients.Mod)
            {
                if (m.Side == ManifestSide.Server || !client.TryGetValue(id, out var copy) || copy.Package!.Hash != package.Package!.Hash)
                    throw Bad($"{id} {m.Version} requires the same client-capable package on both sides. Keep this requirement alongside any companion.");
                required.Add(id);
            }
            foreach (var peer in m.Libraries!.Peers.Values)
            {
                if (peer.Mismatch(m, client.GetValueOrDefault(peer.Id)?.Manifest) is { } why) throw Bad(why);
                if (!protocols.TryAdd(peer.Protocol, peer.Wire)) throw Bad($"ambiguous protocol {peer.Protocol}");
                required.Add(peer.Id);
            }
        }
        if (protocols.Count is < 1 or > 16) throw Bad("select 1 to 16 mandatory protocols for a companion offer");

        // Resolve the actual clean join, including disabled or missing helpers, before considering
        // a host. Resolving only the combined set could let a server DLL satisfy a local client import.
        env = env with { Side = ManifestSide.Client, ShareHostedSources = true };
        Check("joined client", client.Values, env);
        var work = new Queue<string>(required);
        while (work.TryDequeue(out var id))
            foreach (var dep in client[id].Manifest!.Dependencies)
                if (client.TryGetValue(dep.Id, out var provider) && dep.Range.Satisfies(provider.Manifest!.ParsedVersion)
                    && required.Add(dep.Id)) work.Enqueue(dep.Id);
        foreach (var id in client.Keys)
            if (!required.Contains(id)) throw Bad($"{id} is outside the selected client closure. Keep personal mods separate.");

        var combined = new Dictionary<string, ModCandidate>(client, StringComparer.Ordinal);
        foreach (var (id, candidate) in server)
            if (!combined.TryAdd(id, candidate) && candidate.Package!.Hash != combined[id].Package!.Hash)
                throw Bad($"two sources for {id} change identity between menu and host. Pin one exact package.");
        var menu = Check("menu", combined.Values.Where(c => c.Manifest!.Side != ManifestSide.Server), env);
        var hosting = env with { Hosting = true };
        Check("hosted", combined.Values, hosting);
        var live = menu.ToDictionary(c => c.Id, c => c.Manifest!, StringComparer.Ordinal);
        // The menu packages persist across stop/retry. Do not attempt to reload their server side.
        Check("host activation", combined.Values.Where(c => !live.ContainsKey(c.Id)), hosting with { Loaded = live });
        return new(server, client, protocols);
    }

    private static Dictionary<string, ModCandidate> ReadSet(IEnumerable<string> files, string role)
    {
        var selected = new Dictionary<string, ModCandidate>(StringComparer.Ordinal);
        foreach (var path in files)
        {
            if (selected.Count >= 64 || !ModPackage.IsPackage(path) || !File.Exists(path))
                throw Bad($"{role} needs a closed selection of up to 64 installed .kiln files");
            var c = ModCandidate.Read(path);
            if (c.Package is null || c.Manifest?.Libraries is null || c.LibraryImage is null)
                throw Bad($"{role} needs verified binding 1 packages. Repair the selected file.");
            if (!selected.TryAdd(c.Id, c)) throw Bad($"duplicate {role} selection for {c.Id}. Choose one package.");
        }
        return selected;
    }

    private static List<ModCandidate> Check(string role, IEnumerable<ModCandidate> candidates, ResolveEnvironment env)
    {
        var result = Resolver.Resolve(candidates.OrderBy(c => c.Id, StringComparer.Ordinal).ToArray(), env);
        if (result.Rejected.FirstOrDefault() is { } rejected)
            throw Bad($"{role} cannot load {rejected.Candidate.Id}. {rejected.Reason}");
        return result.Order;
    }

    private static InvalidDataException Bad(string why) => new($"Library offer unavailable. {why}");
}
