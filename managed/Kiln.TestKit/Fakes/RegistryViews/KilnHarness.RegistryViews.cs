// SPDX-License-Identifier: MIT
// The test kit's registry views (INT3, the TestKit fake the round-3 lanes asked for): a mod's RegistryViews reads answered
// from the entries the test adds (RegistryViewsFake.cs).
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Registry;

namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessViews? _views;

    /// <summary>The fake of kiln.registry.view (created and installed on first use, gone with the harness): the views the mod
    /// under test reads through <c>RegistryViews</c>. Add the views before the mod first reads one.</summary>
    public HarnessViews Views => _views ??= new HarnessViews(this);

    internal HarnessViews? ViewsIfUsed => _views;
}

/// <summary>kiln.registry.view offline: views and their entries, each entry's members as JSON.</summary>
public sealed class HarnessViews
{
    private readonly KitViews _fake = new();

    internal HarnessViews(KilnHarness kiln)
    {
        _ = kiln;
        RegistryViews.Override = _fake;
    }

    internal void End()
    {
        _fake.Clear();
        if (ReferenceEquals(RegistryViews.Override, _fake)) RegistryViews.Override = null;
    }

    /// <summary>An entry of <paramref name="view"/> with its members (an object, serialized as JSON: <c>new { xpReward = 50 }</c>):
    /// a member reads as its JSON value, a dotted or indexed path (<c>"rewardItems[0].item"</c>) as the member it names.</summary>
    /// <param name="view">The view's Kiln name (<c>"quest"</c>).</param>
    /// <param name="id">The entry's Kiln id (<c>"game:quest_main"</c>).</param>
    /// <param name="members">The entry's members.</param>
    /// <param name="stable">A stable view (a registry's own), else an advanced one.</param>
    public HarnessViews Add(string view, string id, object members, bool stable = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(view);
        ArgumentException.ThrowIfNullOrEmpty(id);
        var node = members as JsonObject ?? JsonSerializer.SerializeToNode(members) as JsonObject
            ?? throw new ArgumentException("an entry's members are an object", nameof(members));
        _fake.Add(view, stable, id.Trim().ToLowerInvariant(), node);
        return this;
    }

    /// <summary>The calls the mod made of the views so far (views, fields, reads, selects, entries).</summary>
    public int Calls => Volatile.Read(ref _fake.Calls);
}
