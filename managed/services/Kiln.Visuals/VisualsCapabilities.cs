// SPDX-License-Identifier: MIT
// Capability registry wiring for Kiln.Visuals: visuals.equipment, visuals.glider, visuals.sync and visuals.colors (native
// kiln.visuals reports visuals.colors itself; this side lowers it when the service is missing or older than v2), and since
// 33.x visuals.creature_attachments (native reports it; this side lowers it when
// kiln.visuals is missing or older than its attachment members).
namespace Kiln;

internal static unsafe class VisualsCaps
{
    public const string Service = VisualsNative.Service;
    public const string Equipment = Visuals.EquipmentCapability;
    public const string Glider = Visuals.GliderCapability;
    public const string Sync = Visuals.SyncCapability;
    public const string Colors = Visuals.ColorsCapability;
    public const string HeldGlow = Visuals.HeldGlowCapability;
    public const string Overlay = Visuals.OverlayCapability;
    public const string ModelColors = Visuals.ModelColorsCapability;
    public const string Body = Visuals.BodyCapability;
    public const string BodyParts = Visuals.BodyPartsCapability;
    public const string BodyColors = Visuals.BodyColorsCapability;
    public const string HairColors = Visuals.HairColorsCapability;
    public const string LineWind = Visuals.LineWindCapability;
    public const string BodyPlaces = Kiln.BodyPlaces.Capability;
    public const string BodyRegions = Kiln.BodyRegions.Capability;

    internal static readonly ServiceCapRows Rows = new(Service, Report, everySteps: 300);

    internal static bool EquipmentOn => VisualsRuntime.IsEquipmentAvailable();
    internal static bool GliderOn => VisualsRuntime.IsGliderAvailable();
    internal static bool HeldGlowOn => VisualsRuntime.IsHeldGlowAvailable();

    internal static void Require(string capability)
    {
        Rows.Ensure();
        if (capability == Equipment && EquipmentOn) return;
        if (capability == Glider && GliderOn) return;
        if (capability == Sync && VisualsRuntime.IsSyncAvailable()) return;
        if (capability == Colors && VisualsRuntime.IsColorsAvailable()) return;
        if (capability == HeldGlow && HeldGlowOn) return;
        if (capability == Overlay && VisualsOverlayRuntime.IsAvailable()) return;
        if (capability == ModelColors && VisualsRuntime.IsModelColorsAvailable()) return;
        if (capability == Body && VisualsRuntime.IsBodyAvailable()) return;
        if (capability == BodyParts && VisualsRuntime.IsBodyPartsAvailable()) return;
        throw ServiceCaps.Unavailable(capability);
    }

    internal static KilnUnavailableException Off(string capability, string fallbackDetail)
    {
        Rows.Ensure();
        Report();
        return ServiceCaps.Unavailable(capability, fallbackDetail);
    }

    private static void Report()
    {
        var here = VisualsNative.T != null;
        if (!here)
        {
            ServiceCaps.LowerFeatures(Service, Equipment, Glider, Colors, Body, BodyParts, BodyColors, HairColors, LineWind,
                CreatureAttachments.ListCapability,
                CreatureAttachments.VisibilityCapability, "visuals.attachment_draw", "visuals.model_ref",
                CreatureModels.Capability, PropModels.Capability, BodyPlaces, BodyRegions,
                CharacterEditor.PreviewPartsCapability);
        }
        else if (VisualsNative.T2 == null)
        {
            ServiceCaps.LowerOff(Colors, CapabilityReason.ServiceOlder, "kiln.visuals is older than v2: no colour overrides");
        }
        if (CharacterEditorNative.T == null)
        {
            ServiceCaps.LowerFeatures(CharacterEditorNative.ServiceName,
                CharacterEditor.Capability,
                CharacterEditor.NativeTabsCapability,
                CharacterEditor.PreviewCapability,
                CharacterEditor.PresetTilesCapability);
        }
        else
        {
            ServiceCaps.TakeBackOff(CharacterEditor.Capability);
            ServiceCaps.TakeBackOff(CharacterEditor.NativeTabsCapability);
            ServiceCaps.TakeBackOff(CharacterEditor.PreviewCapability);
            if (CharacterEditorNative.OpenTable == null)
                ServiceCaps.LowerOff(CharacterEditor.PresetTilesCapability, CapabilityReason.ServiceOlder,
                    "kiln.character_editor is older than presets as tiles (0.2.0-dev.33.42)");
            else ServiceCaps.TakeBackOff(CharacterEditor.PresetTilesCapability);
        }
        switch (PlayerBonesNative.Served)
        {
            case (_, true):
                ServiceCaps.TakeBackOff(CharacterEditor.PreviewShapeCapability);
                break;
            case (true, _):
                ServiceCaps.LowerOff(CharacterEditor.PreviewShapeCapability, CapabilityReason.ServiceOlder,
                    "kiln.visuals is older than a body shape in the character preview (0.2.0-dev.33.42)");
                break;
            default:
                ServiceCaps.LowerFeatures(PlayerBonesNative.Service, CharacterEditor.PreviewShapeCapability);
                break;
        }
        if (here && CharacterEditorPartsNative.T == null)
            ServiceCaps.LowerOff(CharacterEditor.PreviewPartsCapability, CapabilityReason.ServiceOlder,
                "kiln.visuals is older than body parts in the character preview (0.2.0-dev.33.42)");
        else if (here) ServiceCaps.TakeBackOff(CharacterEditor.PreviewPartsCapability);
        if (here && VisualsNative.TAttach == null && CreatureAttachments.OfflineList == null)
        {
            const string older = "kiln.visuals is older than creature attachments (0.2.0-dev.33.3)";
            ServiceCaps.LowerOff(CreatureAttachments.ListCapability, CapabilityReason.ServiceOlder, older);
        }
        else if (here) ServiceCaps.TakeBackOff(CreatureAttachments.ListCapability);
        if (here && VisualsNative.TVisibility == null)
        {
            const string older = "kiln.visuals lacks timed attachment visibility";
            if (CreatureAttachments.OfflineList == null)
                ServiceCaps.LowerOff(CreatureAttachments.VisibilityCapability, CapabilityReason.ServiceOlder, older);
            else
                ServiceCaps.TakeBackOff(CreatureAttachments.VisibilityCapability);
            ServiceCaps.LowerOff("visuals.attachment_draw", CapabilityReason.ServiceOlder, older);
        }
        else if (here)
        {
            ServiceCaps.TakeBackOff(CreatureAttachments.VisibilityCapability);
            ServiceCaps.TakeBackOff("visuals.attachment_draw");
        }
        if (here && VisualsNative.TCreatures == null)
        {
            const string older = "kiln.visuals is older than creature models (0.2.0-dev.33.28)";
            ServiceCaps.LowerOff(CreatureModels.Capability, CapabilityReason.ServiceOlder, older);
            ServiceCaps.LowerOff(PropModels.Capability, CapabilityReason.ServiceOlder, older);
        }
        else if (here)
        {
            ServiceCaps.TakeBackOff(CreatureModels.Capability);
            ServiceCaps.TakeBackOff(PropModels.Capability);
        }
        if (here && VisualsNative.TPlaced == null)
        {
            const string older = "kiln.visuals is older than parts in mods' places (0.2.0-dev.33.34)";
            ServiceCaps.LowerOff(BodyPlaces, CapabilityReason.ServiceOlder, older);
            ServiceCaps.LowerOff(BodyRegions, CapabilityReason.ServiceOlder, older);
        }
        else if (here)
        {
            ServiceCaps.TakeBackOff(BodyPlaces);
            ServiceCaps.TakeBackOff(BodyRegions);
        }
        if (here && VisualsNative.TryStatus(out var st))
        {
            var detail = VisualsNative.DetailText(in st);
            if (st.EquipmentHookInstalled != 0)
            {
                ServiceCaps.TakeBackOff(Equipment);
            }
            else if (Capabilities.Is(Equipment))
            {
                ServiceCaps.LowerOff(Equipment, CapabilityReason.Faulted,
                    detail.Length > 0 ? detail : "kiln.visuals ResolveEquipmentVisuals hook is not active");
            }

            if (st.GliderHookInstalled != 0)
            {
                ServiceCaps.TakeBackOff(Glider);
            }
            else if (Capabilities.Is(Glider))
            {
                ServiceCaps.LowerOff(Glider, CapabilityReason.Faulted,
                    detail.Length > 0 ? detail : "kiln.visuals ResolveSpawnEntityMid hook is not active");
            }
        }

        ServiceCaps.Static(Sync, here && Network.Available, CapabilityReason.ServiceMissing,
            !here ? "kiln.visuals is not loaded" : "kiln.net is not available", Service, "kiln.net");

        var overlay = VisualsOverlayRuntime.Row();
        ServiceCaps.Static(Overlay, overlay.Available, overlay.Reason, overlay.Detail, VisualsGlowNative.RenderService);

        var isClient = Client.Available && Client.IsClient;
        if (!isClient)
        {
            ServiceCaps.Static(HeldGlow, here || Network.Available, CapabilityReason.ServiceMissing,
                "neither kiln.visuals nor kiln.net is loaded", Service, "kiln.net");
        }
        else if (VisualsGlowNative.Tail == null)
        {
            ServiceCaps.Static(HeldGlow, false, CapabilityReason.ServiceOlder,
                "kiln.render is missing or older than 0.2.0-dev.33.10 (held-weapon mesh glow)", VisualsGlowNative.RenderService);
        }
        else if (VisualsGlowNative.TryStatus(out var gst))
        {
            var gdetail = VisualsGlowNative.DetailText(in gst);
            ServiceCaps.Static(HeldGlow, gst.Available != 0, CapabilityReason.Faulted,
                gdetail.Length > 0 ? gdetail : "kiln.render held-weapon mesh glow is unavailable on this client",
                VisualsGlowNative.RenderService);
        }
        else
        {
            ServiceCaps.Static(HeldGlow, false, CapabilityReason.Faulted,
                "kiln.render glow status could not be queried", VisualsGlowNative.RenderService);
        }

        if (!isClient)
        {
            ServiceCaps.Static(ModelColors, here || Network.Available, CapabilityReason.ServiceMissing,
                "neither kiln.visuals nor kiln.net is loaded", Service, "kiln.net");
        }
        else
        {
            var why = ModelColorsNative.WhyOff();
            ServiceCaps.Static(ModelColors, why is null,
                ModelColorsNative.Table == null ? CapabilityReason.ServiceOlder : CapabilityReason.Faulted,
                why ?? "", VisualsGlowNative.RenderService);
        }
    }
}
