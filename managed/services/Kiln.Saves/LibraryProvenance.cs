// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kiln;

// Library data uses dedicated, ordinary save bundles. A missing provider executes no load,
// migration or staging callbacks. These records survive through the same confirmations,
// backup inventory and pruning as the rest of the selected world generation.
internal static class LibraryProvenance
{
    internal const string Prefix = "library/";
    internal const string Authority = "kiln:library";
    internal const string Hold = "quarantine";
    internal const string Intent = "intent.";
    internal sealed record Recovery(string World, uint Revision, uint Unix, string Match, uint ExpectedRevision,
        uint ExpectedUnix, string[] Operations, string Digest);

    internal static void Carry(WorldStore store, WorldStore.ManifestName source, DataMatch match, uint revision, uint unix)
    {
        if (match == DataMatch.Exact) return;
        foreach (var bundle in store.BundlesWithPrefix(Prefix))
        {
            // Never bless or replace an earlier unresolved record, including one from a
            // newer reader. Keep even unknown payloads and intent details byte for byte.
            if (bundle.Keys.ContainsKey(Hold)) continue;
            string[] operations = bundle.Keys.Keys.Where(k => k.StartsWith(Intent, StringComparison.Ordinal))
                .Select(k => k[Intent.Length..]).ToArray();
            var evidence = new Recovery(store.WorldId!, source.Revision, source.Unix, match.ToString(), revision, unix,
                operations, Digest(bundle));
            bundle.Keys.Add(Hold, new() { Json = JsonSerializer.Serialize(evidence) });
        }
    }

    // Length-delimited bytes include the full scope, intent ids and every unmodified
    // payload. The envelope itself is excluded so the same evidence can be rechecked.
    internal static string Digest(WorldStore.Bundle bundle)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Put(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        Put(bundle.Scope);
        foreach (var (key, value) in bundle.Keys)
            if (key != Hold) { Put(key); Put(value.Json ?? "null"); }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
