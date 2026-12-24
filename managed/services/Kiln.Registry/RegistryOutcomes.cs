// SPDX-License-Identifier: MIT
// EMBER Q3 (dev.32 jace-b1): who won each registry field a mod edited, from C#. Kiln already records it in
// kiln/state/registry.json (the Conflicts page reads it); Registries.Outcomes() reads the same body through kiln.registry's
// report_json (native/core/abi/services/kiln_registry.h, any thread) and keeps the fields the calling mod wrote, with the
// winner, the mod's own value and the applied value, and the edits of the mod the stage refused, with their reason. A mod that
// gives its player the value it set can then say why another one is in force.
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln.Registry;

/// <summary>What became of one registry field the calling mod edited (<see cref="Registries.Outcomes"/>): who won it, the mod's
/// own value and the value in force; or, for an edit the stage refused, why. Since 0.2.0-dev.32.1.</summary>
public sealed class RegistryFieldOutcome
{
    internal RegistryFieldOutcome(string registry, RegistryId? id, string? field, string displayName)
    {
        Registry = registry;
        Id = id;
        Field = field;
        DisplayName = displayName;
    }

    /// <summary>The registry (<c>items</c>, <c>balance</c>).</summary>
    public string Registry { get; }

    /// <summary>The entry; null for a refused edit the stage could not place on one entry.</summary>
    public RegistryId? Id { get; }

    /// <summary>The field as registry.json names it (<c>maxStack</c>, <c>drops.entries</c>'s <c>entries</c>); null for a refused
    /// edit the stage could not place on one field.</summary>
    public string? Field { get; }

    /// <summary>The entry's name as players see it (its <see cref="IRegistryEntry.DisplayName"/>), never empty: show it instead
    /// of <see cref="Id"/>. Without an entry, the registry's own name in words.</summary>
    public string DisplayName { get; }

    /// <summary>The mod whose value is in force; null when none of the mods' is (the game's own value, or an older path's,
    /// stands).</summary>
    public string? Winner { get; internal init; }

    /// <summary>True when the calling mod's value is the one in force.</summary>
    public bool Won { get; internal init; }

    /// <summary>The value the calling mod's last edit of the field gave it (what its op made of the value beneath), as
    /// registry.json writes values: a number, a bool, a Kiln name or id, a list. Null for a refused edit.</summary>
    public JsonNode? Mine { get; internal init; }

    /// <summary>The field's value in force (the registry's result over every writer). Null for a refused edit.</summary>
    public JsonNode? Applied { get; internal init; }

    /// <summary>When the field takes an edit; null for a refused edit without a field.</summary>
    public RegistryApplies? Applies { get; internal init; }

    /// <summary>Why the stage refused the calling mod's edit (Kiln words, the reason registry.json and kiln.log give:
    /// <c>Unproven: ...</c>, <c>RestartRequired: ...</c>); null for a field it wrote.</summary>
    public string? Refused { get; internal init; }

    /// <summary>What this field's edit can do to existing saves (<c>registry.json</c>'s <c>saves</c> note, for both mapped
    /// and raw fields); null when the edit carries no save note or the report has no <c>saves</c> section. Since 1.0.0.</summary>
    public string? SaveNote { get; internal init; }

    /// <inheritdoc/>
    public override string ToString() =>
        Refused is not null ? $"{DisplayName} {Field}: refused ({Refused})" : $"{DisplayName} {Field}: {(Won ? "won" : "won by " + (Winner ?? "the game"))}";
}

public static partial class Registries
{
    /// <summary>What became of the registry fields the calling mod edited at this start and in the live passes since: each
    /// field its edits (a data pack's, C#'s, an older path's) wrote, with the mod whose value is in force, the calling mod's own
    /// value and the value applied; and each of its edits the stage refused, with the reason. The same data as
    /// <c>kiln/state/registry.json</c> (the launcher's Conflicts page), for this mod alone. Since 0.2.0-dev.32.1.</summary>
    /// <returns>The outcomes, fields first in the report's order, then the refusals; empty before the registry stage reported
    /// (or without the registry here).</returns>
    /// <exception cref="InvalidOperationException">Called by code that is no loaded mod's (outside a mod's callbacks, from a
    /// library of no mod).</exception>
    /// <remarks>Any thread: in a mod's callback the mod it runs for, elsewhere (the mod's own worker threads) the mod whose code
    /// calls it. Each call reads registry.json's body (a large text on a start with many edits): read it after
    /// <see cref="Ready"/>, not per frame. registry.json caps its rows: a field past the cap is not listed.</remarks>
    /// <example><code>
    /// Registries.Ready += _ =&gt;
    /// {
    ///     foreach (var o in Registries.Outcomes().Where(o =&gt; !o.Won))
    ///         Log.Info(o.Refused is { } why ? $"{o.DisplayName}: not applied ({why})" : $"{o.DisplayName}: {o.Winner ?? "the game"} sets {o.Applied}");
    /// };
    /// </code></example>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod's code that calls it
    public static IReadOnlyList<RegistryFieldOutcome> Outcomes() => OutcomesFor(Backend.Current, OutcomesCaller(Assembly.GetCallingAssembly()));

    /// <summary><see cref="Outcomes"/> through a given backend (tests: never the process-wide one).</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    internal static IReadOnlyList<RegistryFieldOutcome> OutcomesThrough(IKilnBackend backend) => OutcomesFor(backend, OutcomesCaller(Assembly.GetCallingAssembly()));

    // review of jace-b1: the mod context is the tick thread's alone (ModContext.CurrentMod); off it, the calling code's own load
    // context names the mod (ModContext.OwnerOfAssembly), so a mod's worker thread reads its outcomes too, as [AnyThread] promises
    private static string OutcomesCaller(Assembly caller) =>
        (ModContext.CurrentMod ?? ModAttribution.Calling("Registries.Outcomes", caller) ??
         throw new InvalidOperationException("registry outcomes belong to a loaded mod: call it from the mod's own code")).Info.Id;

    private static IReadOnlyList<RegistryFieldOutcome> OutcomesFor(IKilnBackend backend, string mod)
    {
        var text = RegistryReport.Read(backend);
        return text is null ? [] : RegistryReport.Outcomes(text, mod);
    }
}

/// <summary>kiln.registry's report_json (registry.json's body) and the outcomes of one mod in it.</summary>
internal static unsafe class RegistryReport
{
    private const int Ok = 0, ErrBufferTooSmall = 5;

    /// <summary>The body as kiln.registry has it now; null when there is none (no table, before the stage, an error).</summary>
    internal static string? Read(IKilnBackend backend)
    {
        try
        {
            var t = (RegistryReportNames.Table*)backend.Service(RegistryReportNames.Service, 1);
            if (t == null || t->Header.Size < (uint)(sizeof(ServiceHeader) + 8 * nint.Size) || t->ReportJson == 0) return null;
            var fn = (delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int>)t->ReportJson;
            var cap = 1 << 16;
            for (var tries = 0; tries < 6; ++tries)
            {
                var buf = (byte*)NativeMemory.Alloc((nuint)cap);
                try
                {
                    nuint len = 0;
                    var rc = fn(buf, (nuint)cap, &len);
                    if (rc == Ok) return Encoding.UTF8.GetString(buf, (int)Math.Min(len, (nuint)(cap - 1)));
                    if (rc != ErrBufferTooSmall || len + 1 <= (nuint)cap || len > int.MaxValue - 1) return null;
                    cap = (int)len + 1;  // the report grew past the buffer: once more at its size (it may grow again in between)
                }
                finally
                {
                    NativeMemory.Free(buf);
                }
            }
            return null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The outcomes of mod <paramref name="mod"/> in a report body; empty when it is not one.</summary>
    internal static IReadOnlyList<RegistryFieldOutcome> Outcomes(string json, string mod)
    {
        JsonObject? doc;
        try { doc = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return []; }
        if (doc is null) return [];
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        static RegistryApplies? AppliesOf(string? s) => s switch
        {
            "now" => RegistryApplies.Now, "worldLoad" => RegistryApplies.WorldLoad, "restart" => RegistryApplies.Restart, _ => null,
        };
        static RegistryId? IdOf(string? s) => RegistryId.TryParse(s, out var id) ? id : null;
        static string Name(string registry, string? id)
        {
            var name = string.IsNullOrEmpty(id) ? "" : RegistryDisplayNames.Of(registry, id).Name;
            return string.IsNullOrEmpty(name) ? DisplayNames.FromKilnName(registry) : name;
        }
        var saveNotes = new Dictionary<(string Registry, string Id, string Field), string>();
        foreach (var row in doc["saves"] as JsonArray ?? [])
        {
            if (row is not JsonObject s) continue;
            var reg = Text(s["registry"]);
            var id = Text(s["id"]);
            var full = Text(s["field"]);
            var text = Text(s["text"]);
            if (string.IsNullOrEmpty(reg) || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(full) || string.IsNullOrEmpty(text)) continue;
            var prefix = reg + "[" + id + "].";
            var field = full.StartsWith(prefix, StringComparison.Ordinal) ? full[prefix.Length..] : full;
            if (field.StartsWith("raw:", StringComparison.Ordinal)) field = field[4..];
            saveNotes.TryAdd((reg, id, field.ToLowerInvariant()), text);
        }
        var outcomes = new List<RegistryFieldOutcome>();
        foreach (var row in doc["fields"] as JsonArray ?? [])
        {
            if (row is not JsonObject r || Text(r["registry"]) is not { Length: > 0 } registry) continue;
            var writers = (r["writers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var mine = writers.LastOrDefault(w => Text(w["mod"]) == mod);
            if (mine is null) continue;
            var id = Text(r["id"]);
            var field = Text(r["field"]);
            // the winner is the writer whose row decided the result last (its "who", else its mod); its mod is the winner
            var winner = Text(r["winner"]);
            var by = winner is null ? null : writers.LastOrDefault(w => (Text(w["who"]) ?? Text(w["mod"])) == winner);
            var winnerMod = by is not null ? Text(by["mod"]) : winner?.Split('/')[0];
            string? saveNote = null;
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(field))
                saveNotes.TryGetValue((registry, id, field.ToLowerInvariant()), out saveNote);
            outcomes.Add(new RegistryFieldOutcome(registry, IdOf(id), field, Name(registry, id))
            {
                Winner = winnerMod, Won = winnerMod == mod, Mine = mine["value"]?.DeepClone(), Applied = r["result"]?.DeepClone(),
                Applies = AppliesOf(Text(r["applies"])), SaveNote = saveNote,
            });
        }
        foreach (var row in doc["refused"] as JsonArray ?? [])
        {
            if (row is not JsonObject r || Text(r["mod"]) != mod) continue;
            var registry = Text(r["registry"]) ?? "";
            var id = Text(r["id"]);
            outcomes.Add(new RegistryFieldOutcome(registry, IdOf(id), Text(r["field"]), registry.Length == 0 ? "Registry" : Name(registry, id))
            {
                Refused = Text(r["reason"]) ?? "refused",
            });
        }
        return outcomes;
    }
}
