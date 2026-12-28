// SPDX-License-Identifier: MIT
// The kit's kiln.registry.view (INT3): RegistryViews' calls of the mod under test (All, Find, a view's Fields, Select,
// TryRead, Entry) answered from the entries a test adds (HarnessViews.Add), as the native table answers them: every view
// read-only, each member's type taken from its JSON, a member an entry lacks refused for that entry only. Not modelled: kinds of
// value (a variant's kinds), the registries' own values behind stable views (Registry reads its own fake), the advanced views'
// game members a test does not name.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Registry;

namespace Kiln.TestKit;

internal sealed class RegistryViewsFake : IKitFake
{
    public string Service => "kiln.registry.view";
    public void Register() { }
    public void Start(KilnHarness harness) { }
    public void BeforeStep(KilnHarness harness, ulong step) { }
    public void End(KilnHarness harness) => harness.ViewsIfUsed?.End();

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new CoverageRow("Kiln.Registry's RegistryViews (KilnHarness.Views)", CoverageKind.RecordingFake,
        ["kiln.registry.view"],
        "the views and entries a test adds: All, Find, Fields, Select (ids, globs), TryRead (dotted and indexed paths), Entry; read-only; no kinds of value"));
}

internal sealed class KitViews : RegistryViews.IBackend
{
    private readonly object _lock = new();
    private readonly SortedDictionary<string, (bool Stable, SortedDictionary<string, JsonObject> Entries)> _views = new(StringComparer.Ordinal);
    internal int Calls;

    internal void Add(string view, bool stable, string id, JsonObject members)
    {
        lock (_lock)
        {
            if (!_views.TryGetValue(view, out var v)) _views[view] = v = (stable, new SortedDictionary<string, JsonObject>(StringComparer.Ordinal));
            v.Entries[id] = members;
        }
    }

    internal void Clear()
    {
        lock (_lock) _views.Clear();
    }

    private static string TypeOf(JsonNode? n) => n switch
    {
        JsonObject => "struct",
        JsonArray => "list",
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => "bool",
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.ToJsonString().IndexOfAny(['.', 'e', 'E']) >= 0 ? "float" : "int",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => "text",
        _ => "unread",
    };

    // the member at a dotted, indexed path ("rewardItems[1].item"), or null
    private static JsonNode? At(JsonNode? node, string path)
    {
        foreach (var part in path.Split('.'))
        {
            var name = part;
            int? index = null;
            if (part.IndexOf('[') is var b and > 0 && part.EndsWith(']') && int.TryParse(part[(b + 1)..^1], out var i)) (name, index) = (part[..b], i);
            if (node is not JsonObject o || !o.TryGetPropertyValue(name, out node)) return null;
            if (index is { } at) node = node is JsonArray a && at >= 0 && at < a.Count ? a[at] : null;
        }
        return node;
    }

    public int Views(out string text)
    {
        Interlocked.Increment(ref Calls);
        lock (_lock)
        {
            var list = new JsonArray();
            foreach (var (name, v) in _views.OrderBy(p => p.Value.Stable ? 0 : 1).ThenBy(p => p.Key, StringComparer.Ordinal))
                list.Add(new JsonObject { ["name"] = name, ["tier"] = v.Stable ? "stable" : "advanced", ["fields"] = FieldList(v.Entries).Count });
            text = new JsonObject { ["format"] = 1, ["views"] = list }.ToJsonString();
        }
        return RegistryViews.Ok;
    }

    private static List<(string Path, string Type)> FieldList(SortedDictionary<string, JsonObject> entries)
    {
        var seen = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in entries.Values)
            foreach (var (k, v) in e)
                seen.TryAdd(k, TypeOf(v));
        return [.. seen.Select(p => (p.Key, p.Value))];
    }

    public int Fields(string view, out string text)
    {
        Interlocked.Increment(ref Calls);
        lock (_lock)
        {
            if (!_views.TryGetValue(view, out var v))
            {
                text = "there is no view " + view + " on this game build";
                return RegistryViews.NotFound;
            }
            var fields = new JsonArray();
            foreach (var (path, type) in FieldList(v.Entries))
                fields.Add(new JsonObject { ["path"] = path, ["type"] = type, ["readOnly"] = true, ["state"] = "readable" });
            text = new JsonObject { ["view"] = view, ["tier"] = v.Stable ? "stable" : "advanced", ["fields"] = fields }.ToJsonString();
        }
        return RegistryViews.Ok;
    }

    public int Read(string view, string id, string field, out string text)
    {
        Interlocked.Increment(ref Calls);
        lock (_lock)
        {
            if (!_views.TryGetValue(view, out var v))
            {
                text = "there is no view " + view + " on this game build";
                return RegistryViews.NotFound;
            }
            if (!v.Entries.TryGetValue(id, out var e))
            {
                text = view + " has no entry " + id + " on this game build";
                return RegistryViews.NotFound;
            }
            if (At(e, field) is not { } n)
            {
                text = $"{view}[{id}] has no field {field} (the test gave it none)";
                return RegistryViews.NotFound;
            }
            text = n.ToJsonString();
        }
        return RegistryViews.Ok;
    }

    public int Select(string view, string selector, out string text)
    {
        Interlocked.Increment(ref Calls);
        lock (_lock)
        {
            if (!_views.TryGetValue(view, out var v))
            {
                text = "there is no view " + view + " on this game build";
                return RegistryViews.NotFound;
            }
            var want = selector.Trim().ToLowerInvariant();
            var glob = "^" + System.Text.RegularExpressions.Regex.Escape(want).Replace("\\*", ".*") + "$";
            var ids = new JsonArray();
            foreach (var id in v.Entries.Keys)
                if (want == "*" || id == want || System.Text.RegularExpressions.Regex.IsMatch(id, glob)) ids.Add(id);
            text = ids.ToJsonString();
        }
        return RegistryViews.Ok;
    }

    public int Entry(string view, string id, out string text)
    {
        Interlocked.Increment(ref Calls);
        lock (_lock)
        {
            if (!_views.TryGetValue(view, out var v) || !v.Entries.TryGetValue(id, out var e))
            {
                text = view + " has no entry " + id + " on this game build";
                return RegistryViews.NotFound;
            }
            text = new JsonObject
            {
                ["view"] = view, ["id"] = id, ["tier"] = v.Stable ? "stable" : "advanced",
                ["fields"] = e.DeepClone(), ["refused"] = new JsonObject(),
            }.ToJsonString();
        }
        return RegistryViews.Ok;
    }
}
