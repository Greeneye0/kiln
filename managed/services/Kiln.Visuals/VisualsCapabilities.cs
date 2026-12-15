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

    internal static readonly ServiceCapRows Rows = new(Service, Report, everySteps: 300);

    internal static bool EquipmentOn => VisualsRuntime.IsEquipmentAvailable();
    internal static bool GliderOn => VisualsRuntime.IsGliderAvailable();

    internal static void Require(string capability)
    {
        Rows.Ensure();
        if (capability == Equipment && EquipmentOn) return;
        if (capability == Glider && GliderOn) return;
        if (capability == Sync && VisualsRuntime.IsSyncAvailable()) return;
        if (capability == Colors && VisualsRuntime.IsColorsAvailable()) return;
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
            ServiceCaps.LowerFeatures(Service, Equipment, Glider, Colors, CreatureAttachments.ListCapability,
                CreatureAttachments.VisibilityCapability, "visuals.attachment_draw", "visuals.model_ref");
        }
        else if (VisualsNative.T2 == null)
        {
            ServiceCaps.LowerOff(Colors, CapabilityReason.ServiceOlder, "kiln.visuals is older than v2: no colour overrides");
        }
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
    }
}
