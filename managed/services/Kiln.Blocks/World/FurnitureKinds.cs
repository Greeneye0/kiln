// SPDX-License-Identifier: MIT
// What makes a chest, a seat or a bed, as changes to a template: any template, not only the one a block starts from. FurnitureKinds says what a
// game item's placed thing is and which parts its look has (a table made from the game's archive, for a block is made before the game can be asked).
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class FurnitureKinds
{
    /// <summary>What the thing a game item places is, and the parts of its look. None: not a shipped item that places something.</summary>
    internal static Parts Of(string? item)
    {
        if (string.IsNullOrEmpty(item) || StationModels.ShippedId(item) is not { } id) return Parts.None;
        var i = ItemIds.BinarySearch(id);
        return i >= 0 ? (Parts)ItemParts[i] : Parts.None;
    }

    /// <summary>The same of a template whose components are known (their short names) and its family, as the running game has it.</summary>
    internal static Parts Of(IEnumerable<string> components, string? family)
    {
        var parts = Parts.Known;
        foreach (var c in components)
        {
            parts |= PartOf(c);
            if (c == "InventorySetup") parts |= family == "Container" ? Parts.Inventory | Parts.Container : Parts.Inventory;
        }
        if (parts.HasFlag(Parts.InteractionAttachment)) parts |= parts.HasFlag(Parts.NpcBed) ? Parts.Bed : Parts.Seat;
        return parts;
    }

    /// <summary>The part a component is. None: one that nobody asks about.</summary>
    internal static Parts PartOf(string component) =>
        Enum.TryParse<Parts>(component, out var part) && part >= Parts.ModelResource ? part : Parts.None;
}

/// <summary>What a template needs to become a chest, a seat or a bed, in the terms of a clone: its base, the components it does without, those it
/// takes whole from another template, and fields after that.</summary>
/// <param name="Base">The template to clone.</param>
/// <param name="Is">What the clone is then.</param>
internal sealed record FurnitureChange(string Base, FurnitureKinds.Parts Is)
{
    public List<string> Remove { get; } = [];
    /// <summary>Component -> the template it comes from.</summary>
    public Dictionary<string, string> Copy { get; } = [];
    public JsonObject Fields { get; } = [];
}

internal static class FurnitureParts
{
    internal const string Chest = "item:Prop_Storage_24_T1_Box", Seat = "item:Prop_Decoration_Comfort1_T1_Chair", Bed = "item:Prop_Decoration_Comfort2_T1_Bed";

    // What shows a thing and what a player runs into. Not what fixes it to a wall or lets it break: a thing that breaks takes its contents along.
    private static readonly string[] Look =
    [
        "ModelResource", "ModelRenderHint", "ColliderResourceComponent", "CollisionFeedbackMaterialComponent", "AudioComponent", "AudioResourceComponent",
        "SubEntities", "ComfortProvider", "Comfort", "ScaleComponent", "AmbientHelper", "RequiredCraftingProp", "UiOffsets",
    ];
    private static readonly string[] Vfx = ["VfxComponent", "VfxComponentResource", "VfxParametersTemplateComponent"];
    // What a seat and a bed have in common, whatever the look had there: the place, the offer, and what may use it.
    private static readonly string[] Place = ["InteractionAttachment", "InteractionOfferRuntime", "InteractionLock", "IsInWaterCheck", "ActiveNpcTarget"];
    private static readonly string[] Offer = ["ClientInteractionOffer", "CheckPlayerInRange", "UiOffsets"];
    private static readonly string[] Sleeping = ["NpcBed", "ClientNpcBed"];

    /// <summary>A chest that looks like <paramref name="template"/>. Null: it is a chest already, or it has an inventory of another kind (a station's, a
    /// creature's), which the game keeps in its own way.
    /// The chest is the base and the look is what is copied, not the other way round: the game writes an inventory into the save only for a
    /// template of the family Container, and a clone's family is its base's.</summary>
    /// <param name="template">The template to look like, as a clone names one: <c>item:&lt;name&gt;</c>, a template's name or its GUID.</param>
    /// <param name="has">What it is and has, from <see cref="FurnitureKinds.Of(string)"/>.</param>
    /// <param name="vfx">Its effect comes along.</param>
    /// <param name="lid">The chest's lid animation stays, for a look with the chest's skeleton.</param>
    internal static FurnitureChange? ChestOf(string template, FurnitureKinds.Parts has, bool vfx = true, bool lid = false)
    {
        if (has == FurnitureKinds.Parts.None || (has & (FurnitureKinds.Parts.Container | FurnitureKinds.Parts.Inventory)) != 0) return null;
        var change = new FurnitureChange(Chest, FurnitureKinds.Of(Chest[5..]));
        foreach (var part in Look)
        {
            // the other places of a bench or a wide bed are helpers of their own beside the look: a chest has none to sit on
            if (part == "SubEntities" && has.HasFlag(FurnitureKinds.Parts.InteractionAttachment)) continue;
            if (has.HasFlag(FurnitureKinds.PartOf(part))) change.Copy[part] = template;
        }
        if (vfx && has.HasFlag(FurnitureKinds.Parts.VfxComponent))
        {
            foreach (var part in Vfx)
                if (has.HasFlag(FurnitureKinds.PartOf(part))) change.Copy[part] = template;
            // a chest is switched on while it is open, and an effect follows that
            change.Fields["VfxComponent.toggleModifier"] = new JsonArray("IgnoreToggle");
        }
        // the lid's skeleton is the chest's: a model without it would not be drawn
        if (!lid) change.Remove.AddRange(Compiler.StationAnimationComponents);
        return change;
    }

    /// <summary><paramref name="template"/> as something to sit on. Null: it is already.</summary>
    /// <param name="template">As in <see cref="ChestOf"/>.</param>
    /// <param name="has">What it is and has.</param>
    /// <param name="toggle">It keeps what switches it on and off.</param>
    internal static FurnitureChange? SeatOf(string template, FurnitureKinds.Parts has, bool toggle = false)
    {
        if (has == FurnitureKinds.Parts.None || has.HasFlag(FurnitureKinds.Parts.Seat)) return null;
        var change = PlaceOf(template, has, Seat, FurnitureKinds.Parts.Seat, toggle);
        if (has.HasFlag(FurnitureKinds.Parts.Bed))
            change.Remove.AddRange(has.HasFlag(FurnitureKinds.Parts.NpcBed) ? Sleeping : ["SubEntities"]);
        return change;
    }

    /// <summary><paramref name="template"/> as something to sleep in, for villagers too. Null: it is already.</summary>
    /// <param name="template">As in <see cref="ChestOf"/>.</param>
    /// <param name="has">What it is and has.</param>
    /// <param name="toggle">It keeps what switches it on and off.</param>
    internal static FurnitureChange? BedOf(string template, FurnitureKinds.Parts has, bool toggle = false)
    {
        if (has == FurnitureKinds.Parts.None || has.HasFlag(FurnitureKinds.Parts.Bed)) return null;
        var change = PlaceOf(template, has, Bed, FurnitureKinds.Parts.Bed, toggle);
        // A bench's extra seats are separate invisible helpers. They would still offer sitting beside the new sleep prompt.
        if (has.HasFlag(FurnitureKinds.Parts.Seat | FurnitureKinds.Parts.SubEntities)) change.Remove.Add("SubEntities");
        foreach (var part in Sleeping) change.Copy[part] = Bed;
        return change;
    }

    private static FurnitureChange PlaceOf(string template, FurnitureKinds.Parts has, string from, FurnitureKinds.Parts kind, bool toggle)
    {
        var change = new FurnitureChange(template, (has & ~(FurnitureKinds.Parts.Seat | FurnitureKinds.Parts.Bed)) | kind);
        foreach (var part in Place) change.Copy[part] = from;
        foreach (var part in Offer)
            if (!has.HasFlag(FurnitureKinds.PartOf(part))) change.Copy[part] = from;
        // a use that lights a lamp or opens a door would do so each time somebody sits down
        if (!toggle)
            foreach (var part in new[] { "InteractionToggle", "DirectionalInteraction" })
                if (has.HasFlag(FurnitureKinds.PartOf(part))) change.Remove.Add(part);
        return change;
    }
}
