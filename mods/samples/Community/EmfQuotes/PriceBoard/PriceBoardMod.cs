// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036 // Community library exports
using System.Text.Json;
using Kiln;

namespace Community;

public sealed class PriceBoardMod : Mod
{
    public override void OnLoad()
    {
        var quoted = Context.EmfLua.Hook("events.quoted", 1);
        Context.EmfLua.Provide("api.quote", 1, (scriptId, request) =>
        {
            if (request.ValueKind != JsonValueKind.Object ||
                !request.TryGetProperty("quantity", out var field) || field.ValueKind != JsonValueKind.Number ||
                !field.TryGetInt32(out var quantity) || quantity is < 1 or > 100)
                return JsonSerializer.SerializeToElement(new { error = "quantity_must_be_1_to_100" });

            // Only the caller gets the total. Every listener can see that a quote was made.
            int total = quantity * 5;
            quoted.Publish(JsonSerializer.SerializeToElement(new { shop = scriptId }));
            return JsonSerializer.SerializeToElement(new { total });
        });
    }
}
