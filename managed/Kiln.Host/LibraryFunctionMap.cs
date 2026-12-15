// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;

namespace Kiln.Host;

// A descriptor is evidence of a declaration, never evidence of a resolved physical site. These
// readers are shared with the final pack step. Revision 1 admits only a copied u32 server tick
// observation. The fragment contains descriptors only. No addresses or scanning instructions.
internal sealed record LibraryFunctionMap(FrozenDictionary<string, LibraryFunctionMap.Entry> Entries, string Digest)
{
    internal sealed record Entry(string Id, string Symbol, string Capability, string Display, string Units);
    private const string Registry = "gameFunctions.json", Fragment = "sigdb/server.json";
    private const int MaxLength = 256 * 1024;

    internal static LibraryFunctionMap Read(Manifest manifest, Func<string, Stream> open)
    {
        var file = Registry;
        InvalidDataException Bad(string why) => new($"libraries: {manifest.Id} {manifest.Version}: {file}: {why}. Check the private observation mapping.");
        try
        {
            using var functions = Load(file, out var registryDigest);
            var root = functions.RootElement;
            Fields(root, "registrySchema", "entries");
            if (Get(root, "registrySchema").GetRawText() != "1") throw Bad("unsupported registrySchema");
            var rows = Get(root, "entries");
            var members = manifest.Libraries!.Provides.Values.Where(m => m.Kind == "function").ToDictionary(m => m.Id);
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != members.Count || members.Count == 0)
                throw Bad("expected exactly one row for every declared function");
            var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var row in rows.EnumerateArray())
            {
                Fields(row, "id", "displayName", "side", "thread", "stability", "symbol", "capability",
                    "callingConvention", "modes", "params", "returns");
                var id = manifest.Id + ":" + Text(row, "id");
                if (!members.Remove(id, out var member)) throw Bad("duplicate or unadvertised function");
                var contract = member.Definition;
                var units = Text(contract, "units");
                var symbol = manifest.Id + "/" + Text(contract, "mapping");
                var capability = "sig/" + symbol;
                var named = row.TryGetProperty("displayName", out _);
                var display = named ? Text(row, "displayName") : id;
                if (named && (string.IsNullOrWhiteSpace(display) || display.Length > 128 || display.Any(char.IsControl)))
                    throw Bad("invalid displayName");
                if (Text(row, "id").Count(c => c == '.') != 1 || Text(contract, "input") != "u32"
                    || Text(contract, "role") != "authority" || Single(contract, "sides").GetString() != "server"
                    || Get(contract, "capabilities").GetArrayLength() != 1 || Text(row, "side") != "server"
                    || Text(row, "thread") != "serverTick" || Text(row, "stability") != "advanced"
                    || Text(row, "callingConvention") != "win64" || Text(row, "returns") != "void"
                    || Single(row, "modes").GetString() != "observe" || Text(row, "symbol") != symbol
                    || Text(row, "capability") != capability)
                    throw Bad($"{id} must agree with its own advanced server observation");
                var param = Single(row, "params");
                Fields(param, "name", "type", "reg");
                if (Text(param, "name") != units || Text(param, "type") != "u32" || Text(param, "reg") != "rcx")
                    throw Bad($"{id} needs one u32 parameter named for the public units");
                entries.Add(id, new(id, symbol, capability, display, units));
            }

            file = Fragment;
            using var fragment = Load(file, out var fragmentDigest);
            root = fragment.RootElement;
            Fields(root, "format", "side", "sigs");
            if (Get(root, "format").GetRawText() != "1" || Text(root, "side") != "server") throw Bad("unsupported format or side");
            var sigs = Get(root, "sigs");
            var symbols = entries.Values.Select(e => e.Symbol).Distinct(StringComparer.Ordinal).ToArray();
            Fields(sigs, symbols);
            foreach (var entry in entries.Values)
            {
                var sig = Get(sigs, entry.Symbol);
                Fields(sig, "conv", "ret", "invoke", "args", "abi");
                var arg = Single(sig, "args");
                Fields(arg, "type", "name");
                var abi = Get(sig, "abi");
                Fields(abi, "reads", "stack", "ret");
                if (Text(sig, "conv") != "win64" || Text(sig, "ret") != "void" || Text(sig, "invoke") != "none"
                    || Text(arg, "type") != "u32" || Text(arg, "name") != entry.Units || Single(abi, "reads").GetString() != "rcx"
                    || Get(abi, "stack").GetArrayLength() != 0 || Text(abi, "ret") != "none")
                    throw Bad($"{entry.Id} signature differs from its mapping");
            }
            return new(entries.ToFrozenDictionary(StringComparer.Ordinal), registryDigest + "/" + fragmentDigest);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            throw Bad("malformed descriptor");
        }

        JsonDocument Load(string name, out string digest)
        {
            using var input = open(name);
            var buffer = ArrayPool<byte>.Shared.Rent(MaxLength + 1);
            try
            {
                var n = input.ReadAtLeast(buffer.AsSpan(0, MaxLength + 1), MaxLength + 1, throwOnEndOfStream: false);
                if (n > MaxLength) throw Bad("file exceeds 256 KiB");
                digest = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, n)));
                var doc = JsonDocument.Parse(buffer.AsMemory(0, n).ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
                try { LibraryManifest.UniqueKeys(doc.RootElement); }
                catch (InvalidDataException) { doc.Dispose(); throw Bad("duplicate key"); }
                return doc;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        void Fields(JsonElement obj, params ReadOnlySpan<string> allowed)
        {
            if (obj.ValueKind != JsonValueKind.Object) throw Bad("expected an object");
            foreach (var prop in obj.EnumerateObject())
                if (!allowed.Contains(prop.Name)) throw Bad("unexpected private field");
        }

        JsonElement Get(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var found) ? found : throw Bad("missing required field or descriptor");

        JsonElement Single(JsonElement obj, string name)
        {
            var array = Get(obj, name);
            return array.GetArrayLength() == 1 ? array[0] : throw Bad($"expected one {name} entry");
        }

        string Text(JsonElement obj, string name) =>
            Get(obj, name).GetString() is { Length: > 0 and <= 256 } value ? value : throw Bad($"invalid {name}");
    }
}
