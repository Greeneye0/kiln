// SPDX-License-Identifier: MIT
// What a creature needs for the game's foot solver to run: the solver is in its graph (the cook writes it from the animation's "feet"), and these
// fields of its template name it.
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>The foot solver's data of a creature template of a mod.</summary>
internal static class NpcFeetBody
{
    internal const string Component = "GenericFeetIKComponent";

    /// <summary>Writes into a template's fields what its graph's feet ask for. A value the block gives for the same field stands.</summary>
    /// <returns>The component, for a base that lacks it; nothing for a graph without feet.</returns>
    internal static IReadOnlyList<string> Lower(JsonObject fields, NpcCompiler.Graph graph)
    {
        if (graph.Feet is not { } feet) return [];
        void Set(string field, JsonNode value)
        {
            // a value of ai.tune stands, also when it names a part around this field
            for (var at = field; ; at = at[..at.LastIndexOf('.')])
            {
                if (fields.ContainsKey(at)) return;
                if (!at.Contains('.')) break;
            }
            fields[field] = value;
        }
        Set($"{Component}.genericAnimationNodeId.value", feet.Solver);
        Set($"{Component}.numGenericFeetIKCount", feet.Count);
        // the game runs a graph's finishing tree only for a body that says it has one, on a player's game and on the server
        Set("AnimationGraphComponent2.hasPostProcessGraph", true);
        Set("ServerAnimationGraphComponent2.hasPostProcessGraph", true);
        return [Component];
    }
}
