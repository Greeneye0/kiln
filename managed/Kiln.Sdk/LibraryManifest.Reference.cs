// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln.Host;

// SDK-only projection over the manifest reader linked into Kiln.Sdk.Tasks.
// A reference describes the API. It cannot produce a loadable manifest or a grant.
internal sealed partial class LibraryManifest
{
    internal static (string Owner, Dictionary<string, LibraryMember> Members) ReadReference(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        });
        var root = doc.RootElement;
        UniqueKeys(root);
        Keys(root, "owner", "format", "binding", "members");
        var owner = Text(root, "owner");
        if (!ValidOwner(owner) || Number(root, "format") != 1 || Number(root, "binding") != 1)
            throw Bad($"invalid owner or unsupported public reference revision in {path}");
        var rows = Get(root, "members");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is < 1 or > MaxMembers)
            throw Bad($"a public reference needs 1 to {MaxMembers} members");
        var members = new Dictionary<string, LibraryMember>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            Keys(row, "version", "sha256", "shape");
            var shape = Get(row, "shape");
            var id = Text(shape, "id");
            if (!id.StartsWith(owner + ":", StringComparison.Ordinal)) throw Bad($"reference owner mismatch for {id}");
            var provision = JsonSerializer.SerializeToNode(shape)!.AsObject();
            provision.Remove("id");
            provision.Remove("major");
            provision["name"] = id[(owner.Length + 1)..];
            provision["version"] = Text(row, "version");
            // Public function shapes omit the private mapping. Reconstruct just
            // enough to run the provider grammar. No mapping or permission is issued.
            if (Text(shape, "kind") == "function") provision["mapping"] = "private";
            var member = Member(JsonSerializer.SerializeToElement(provision), owner, true, ManifestSide.Both, [],
                local: false, allowGameFunction: true);
            using var canonical = JsonDocument.Parse(member.Canonical);
            if (Number(shape, "major") != member.Major || member.Fingerprint != Text(row, "sha256") ||
                !JsonElement.DeepEquals(canonical.RootElement, shape))
                throw Bad($"reference shape changed for {id}. Regenerate it from the provider.");
            if (!members.TryAdd(id, member)) throw Bad($"duplicate public member {id}");
        }
        return (owner, members);
    }
}
